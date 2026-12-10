using System.Collections.Concurrent;

namespace MinecraftSessionTool;

internal static class DesktopChecks
{
    // Renders every page and dialog to PNG so Windows and Linux output can be compared side by side.
    internal static async Task RenderAsync(MainWindow window, string directory)
    {
        Directory.CreateDirectory(directory);
        window.ExerciseEmptyInputs();
        Console.WriteLine("PASS: empty tag, proxy and import inputs handled without crashing.");
        var views =new (string Name, Action Show)[]
        {
            ("accounts", () => window.ShowPreview(0, null)),
            ("proxy", () => window.ShowPreview(1, null)),
            ("logs", () => window.ShowPreview(2, null)),
            ("import", () => window.ShowPreview(0, "ImportOverlay")),
            ("author", () => window.ShowPreview(0, "AuthorOverlay")),
            ("proxy-add", () => window.ShowPreview(1, "ProxyAddOverlay")),
            ("game", () => window.ShowPreview(0, "GameOverlay")),
        };
        foreach (var (name, show) in views)
        {
            show();
            await Task.Delay(500);
            window.UpdateLayout();
            if (window.Bounds.Width < 600 || window.Bounds.Height < 480) throw new Exception("Window layout invalid.");
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                new Avalonia.PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height));
            bitmap.Render(window);
            bitmap.Save(Path.Combine(directory, $"{name}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        Console.WriteLine($"PASS: desktop UI rendered {views.Length} views.");
    }

    internal static async Task<int> RunAsync()
    {
        var active = new ConcurrentDictionary<string, int>();
        var processed = new ConcurrentDictionary<int, int>();
        var used = new ConcurrentDictionary<string, bool>();
        int concurrent = 0, peak = 0;
        await ProxyBatch.RunAsync(Enumerable.Range(0, 100),
            Enumerable.Range(0, 20).Select(i => $"proxy-{i}").Append("proxy-0"),
            async (item, proxy, ct) =>
            {
                if (proxy == null || active.AddOrUpdate(proxy, 1, (_, value) => value + 1) != 1)
                    throw new Exception("Proxy used by multiple workers.");
                used[proxy] = true;
                int count = Interlocked.Increment(ref concurrent);
                peak = Math.Max(peak, count);
                await Task.Delay(20, ct);
                processed.AddOrUpdate(item, 1, (_, value) => value + 1);
                Interlocked.Decrement(ref concurrent);
                active.AddOrUpdate(proxy, 0, (_, value) => value - 1);
            }, CancellationToken.None);
        if (peak != 20 || used.Count != 20 || processed.Count != 100 || processed.Values.Any(v => v != 1))
            throw new Exception("Batch concurrency mismatch.");
        int direct = 0;
        await ProxyBatch.RunAsync(new[] { 1, 2, 3 }, Array.Empty<string>(), async (_, proxy, ct) =>
        {
            if (proxy != null || Interlocked.Increment(ref direct) != 1) throw new Exception("Direct lane mismatch.");
            await Task.Delay(10, ct);
            Interlocked.Decrement(ref direct);
        }, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        int started = 0;
        await ProxyBatch.RunAsync(Enumerable.Range(0, 100), new[] { "one" }, (_, _, _) =>
        {
            started++;
            cancellation.Cancel();
            return Task.CompletedTask;
        }, cancellation.Token);
        if (started != 1) throw new Exception("Cancellation did not stop queue.");
        string ReleaseJson(string tag, string name, string digest, bool prerelease = false) =>
            System.Text.Json.JsonSerializer.Serialize(new { draft = false, prerelease, tag_name = tag, body = "test", assets = new[] {
                new { name, digest, size = 12, browser_download_url = "https://github.com/GauCandy/Minecraft_Acccout_Manager/releases/download/v1.0.6/test_amd64.deb" } } });
        string checksum = "sha256:" + new string('a', 64);
        if (LinuxPackageUpdater.Parse(ReleaseJson("v1.0.6", "test_amd64.deb", checksum), new Version(1, 0, 5)) == null
            || LinuxPackageUpdater.Parse(ReleaseJson("v1.0.4", "test_amd64.deb", checksum), new Version(1, 0, 5)) != null
            || LinuxPackageUpdater.Parse(ReleaseJson("v1.0.6", "setup.exe", checksum), new Version(1, 0, 5)) != null
            || LinuxPackageUpdater.Parse(ReleaseJson("v1.0.6", "test_amd64.deb", "sha256:wrong"), new Version(1, 0, 5)) != null
            || LinuxPackageUpdater.Parse(ReleaseJson("v1.0.6", "test_amd64.deb", checksum, true), new Version(1, 0, 5)) != null)
            throw new Exception("Linux release selection mismatch.");
        Console.WriteLine("PASS: 20 proxies = 20 lanes; exclusive leases; duplicate proxies; every file once; direct lane; cancellation.");
        Console.WriteLine("PASS: Linux updater accepts valid packages; rejects downgrade, Windows assets, bad SHA256 and prereleases.");
        byte[] payload = System.Text.Encoding.ASCII.GetBytes("!<arch>\nTEST");
        var package = new LinuxRelease("v1.0.6", "", "https://github.com/GauCandy/Minecraft_Acccout_Manager/releases/download/v1.0.6/test_amd64.deb",
            payload.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)));
        using var client = new System.Net.Http.HttpClient(new PackageTransport(payload));
        string downloaded = await LinuxPackageUpdater.DownloadAsync(package, client, new Progress<string>(_ => { }), CancellationToken.None);
        if (!(await File.ReadAllBytesAsync(downloaded)).SequenceEqual(payload)) throw new Exception("Package bytes changed.");
        File.Delete(downloaded); Directory.Delete(Path.GetDirectoryName(downloaded)!);
        bool rejected = false;
        try { await LinuxPackageUpdater.DownloadAsync(package with { Sha256 = new string('0', 64) }, client, new Progress<string>(_ => { }), CancellationToken.None); }
        catch (InvalidDataException) { rejected = true; }
        if (!rejected) throw new Exception("Invalid package digest accepted.");
        rejected = false;
        try { await LinuxPackageUpdater.DownloadAsync(package with { Size = payload.Length + 1 }, client, new Progress<string>(_ => { }), CancellationToken.None); }
        catch (InvalidDataException) { rejected = true; }
        if (!rejected) throw new Exception("Truncated package accepted.");
        Console.WriteLine("PASS: Package download validates exact bytes, SHA256 and length with simulated transport.");
        string store = Path.Combine(Path.GetTempPath(), "mam-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(store);
        try
        {
            string file = Path.Combine(store, "accounts.json");
            if (StorageFile.Read(file) != null) throw new Exception("Missing store file should read as null.");
            StorageFile.WriteAtomic(file, "[1]");
            StorageFile.WriteAtomic(file, "[2]");
            if (StorageFile.Read(file) != "[2]" || File.Exists(file + ".tmp")) throw new Exception("Atomic store write mismatch.");
            File.WriteAllText(file, "{broken");
            StorageFile.PreserveUnreadable(file);
            var backup = Directory.GetFiles(store, "accounts.json.unreadable-*.bak").SingleOrDefault();
            if (backup == null || File.ReadAllText(backup) != "{broken") throw new Exception("Unreadable store was not preserved.");
            Console.WriteLine("PASS: Store writes are atomic; an unreadable store is backed up before it can be overwritten.");
        }
        finally { Directory.Delete(store, true); }
        return 0;
    }

    private sealed class PackageTransport(byte[] bytes) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new System.Net.Http.ByteArrayContent(bytes) });
    }
}
