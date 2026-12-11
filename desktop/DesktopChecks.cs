using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;

namespace MinecraftSessionTool;

internal static class DesktopChecks
{
    // Renders every page and dialog to PNG so Windows and Linux output can be compared side by side.
    internal static async Task RenderAsync(MainWindow window, string directory)
    {
        Directory.CreateDirectory(directory);
        window.ExerciseEmptyInputs();
        Console.WriteLine("PASS: empty tag, proxy and import inputs handled without crashing.");
        var nfaImport = window.FindControl<Button>("AddAccountButton")!.ContextMenu!.Items.OfType<MenuItem>()
            .Single(item => Avalonia.Automation.AutomationProperties.GetName(item) == "Nhập NFA");
        nfaImport.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        if (!window.FindControl<Grid>("ImportOverlay")!.IsVisible ||
            window.FindControl<TextBlock>("ImportTitle")!.Text != "Nhập NFA" ||
            !window.FindControl<Button>("ImportFileButton")!.IsVisible)
            throw new Exception("NFA import did not open with the text file option.");
        var expiredCode = "e30.eyJleHAiOjF9.signature";
        window.FindControl<TextBox>("ImportInput")!.Text = $" {expiredCode}\r\n{expiredCode}\r\n\r\ninvalid";
        window.FindControl<Button>("ImportApplyButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var nfaNotice = window.FindControl<TextBlock>("NoticeText")!.Text;
        if (nfaNotice?.Contains("1 mã hết hạn") != true || !nfaNotice.Contains("1 mã sai"))
            throw new Exception("NFA import did not report duplicate, expired and invalid codes correctly.");
        var accountFilters = window.FindControl<StackPanel>("GalleryFilterChoices")!;
        var statusFilter = window.FindControl<ComboBox>("ProxyStatusFilter")!;
        if (!accountFilters.IsVisible || statusFilter.IsVisible)
            throw new Exception("The opening account tab contains proxy filters.");
        var gallery = window.FindControl<Avalonia.Controls.Primitives.UniformGrid>("AccountsListContainer")!;
        for (int attempt = 0; gallery.Children.Count == 0 && attempt < 40; attempt++)
            await Task.Delay(25);
        var tile = gallery.Children.OfType<AccountTile>().First();
        var copyLabel = tile.FindControl<TextBlock>("CopyLabel")!;
        var connectLabel = tile.FindControl<Button>("GameButton")!.GetLogicalDescendants().OfType<TextBlock>().Single();
        if (copyLabel.Text != "Copy Session" || connectLabel.Text != "Connect Client")
            throw new Exception("Account action labels are incorrect.");
        var accountBody = tile.FindControl<Button>("OpenButton")!;
        var bulkActions = window.FindControl<Border>("BulkActionsPanel")!;
        accountBody.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (!bulkActions.IsVisible || !accountBody.Classes.Contains("chosen")) throw new Exception("Clicking the account card did not select it.");
        accountBody.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (bulkActions.IsVisible) throw new Exception("Clicking the selected account card did not clear the selection.");
        var filters = window.FindControl<Button>("GalleryFilterToggle")!;
        if (filters.Flyout == null || !window.FindControl<StackPanel>("GalleryFilterChoices")!.IsVisible)
            throw new Exception("Account filters are missing from the shared search toolbar.");
        window.UpdateLayout();
        VerifyClickableChrome(window, window.FindControl<TextBox>("SearchBox")!);
        VerifyClickableChrome(window, filters);
        filters.Flyout.ShowAt(filters);
        if (!filters.Flyout.IsOpen) throw new Exception("Account filter menu did not open.");
        filters.Flyout.Hide();
        window.ShowPreview(1, null);
        if (accountFilters.IsVisible || !statusFilter.IsVisible)
            throw new Exception("The proxy tab contains account filters.");
        await window.ExerciseFailedProxyDeleteCancellationAsync();
        var proxySummary = window.FindControl<TextBlock>("ProxyPageSummaryText")!;
        var proxySearch = window.FindControl<TextBox>("SearchBox")!;
        var proxyCard = window.FindControl<Avalonia.Controls.Primitives.UniformGrid>("ProxyListContainer")!.Children.OfType<Border>().First();
        if (proxyCard.GetLogicalDescendants().OfType<CheckBox>().Any())
            throw new Exception("A proxy card still has its own checkbox.");
        var proxyBody = proxyCard.GetLogicalDescendants().OfType<Button>().Single(button => button.Classes.Contains("proxy-body"));
        var proxyActions = window.FindControl<WrapPanel>("ProxySelectionActions")!;
        proxyBody.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (!proxyActions.IsVisible || proxyCard.BorderThickness.Left != 2)
            throw new Exception("Clicking a proxy card body did not select it.");
        proxyBody.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (proxyActions.IsVisible || proxyCard.BorderThickness.Left != 1)
            throw new Exception("Clicking the same proxy card did not clear selection.");
        if (proxySummary.Text?.StartsWith("1–36 / 40") != true) throw new Exception("Proxy pagination mismatch.");
        statusFilter.SelectedIndex = 2;
        if (proxySummary.Text?.StartsWith("1–10 / 10") != true) throw new Exception("Proxy status filter mismatch.");
        proxySearch.Text = "192.0.2.40:";
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        if (proxySummary.Text?.StartsWith("1–1 / 1") != true) throw new Exception($"Proxy search mismatch: {proxySummary.Text}");
        window.ShowPreview(0, null);
        if (!string.IsNullOrEmpty(proxySearch.Text)) throw new Exception("Proxy search leaked into account gallery.");
        window.ShowPreview(1, null);
        if (proxySearch.Text != "192.0.2.40:" || proxySummary.Text?.StartsWith("1–1 / 1") != true)
            throw new Exception("Proxy search was not restored after switching tabs.");
        proxySearch.Clear();
        statusFilter.SelectedIndex = 0;
        var selectProxies = window.FindControl<CheckBox>("ProxySelectAll")!;
        var bulkToolbar = window.FindControl<WrapPanel>("ProxyBulkToolbar")!;
        var selectionActions = window.FindControl<WrapPanel>("ProxySelectionActions")!;
        window.UpdateLayout();
        var buttonPositions = bulkToolbar.Children.OfType<Button>().Select(button => button.Bounds).ToArray();
        selectProxies.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        window.ShowPreview(2, null);
        window.ShowRefreshFailurePreview();
        var logLabels = window.FindControl<StackPanel>("LogEntries")!.GetLogicalDescendants().OfType<TextBlock>().Select(label => label.Text).ToList();
        if (!logLabels.Contains("SamplePlayer") || !logLabels.Contains("Không tạo được đường hầm qua proxy"))
            throw new Exception("Refresh log did not list the account and failure reason.");
        window.UpdateLayout();
        if (!selectionActions.IsVisible || proxySummary.IsVisible ||
            !buttonPositions.SequenceEqual(bulkToolbar.Children.OfType<Button>().Select(button => button.Bounds)))
            throw new Exception("Proxy selection moved the top toolbar or did not show its own actions.");
        selectProxies.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Console.WriteLine("PASS: proxy pagination, search and status filter.");
        window.ShowPreview(0, "GameOverlay");
        var accountClient = window.FindControl<ComboBox>("GameClientBox")!;
        var accountConnect = window.FindControl<Button>("GameConnectButton")!;
        accountClient.SelectedIndex = -1;
        if (accountConnect.IsEnabled) throw new Exception("Connect Client is enabled without a selected client.");
        accountClient.SelectedIndex = 0;
        if (!accountConnect.IsEnabled) throw new Exception("Connect Client is disabled with a selected client.");
        window.UpdateLayout();
        var accountPositions = new[] { "GameClientBox", "GameRescanButton", "GameCloseButton", "GameConnectButton" }
            .Select(name => DialogControlBounds(window, name)).ToArray();
        window.ShowPreview(1, "GameProxyOverlay");
        window.UpdateLayout();
        var proxyPositions = new[] { "GameProxyClientBox", "GameProxyScanButton", "GameProxyCloseButton", "GameProxyApplyButton" }
            .Select(name => DialogControlBounds(window, name));
        if (!accountPositions.SequenceEqual(proxyPositions))
            throw new Exception("Account and proxy dialogs place their client controls in different positions.");
        var accountTitle = "SamplePlayer" + GameInjector.WindowTitleSuffix + " | Proxy: 192.0.2.2:1080";
        if (GameInjector.ProxyClientLabel(accountTitle, "26.2", "Test instance") != "SamplePlayer 26.2" ||
            GameInjector.ProxyClientLabel("", "1.21.11", "Prism Test") != "Prism Test")
            throw new Exception("Proxy client labels must distinguish accounts or launcher instances.");
        var views =new (string Name, Action Show)[]
        {
            ("accounts", () => window.ShowPreview(0, null)),
            ("proxy", () => window.ShowPreview(1, null)),
            ("logs", () => window.ShowPreview(2, null)),
            ("import", () => window.ShowPreview(0, "ImportOverlay")),
            ("author", () => window.ShowPreview(0, "AuthorOverlay")),
            ("proxy-add", () => window.ShowPreview(1, "ProxyAddOverlay")),
            ("game", () => window.ShowPreview(0, "GameOverlay")),
            ("game-proxy", () => window.ShowPreview(1, "GameProxyOverlay")),
            ("progress", () => { window.ShowPreview(1, null); window.ShowProgressPreview(); }),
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

        window.ShowPreview(0, null);
        var deleteTile = gallery.Children.OfType<AccountTile>().First();
        var deleteId = deleteTile.Account!.Id;
        var originalIds = CookieStore.LoadAll().Select(account => account.Id).ToArray();
        deleteTile.FindControl<Button>("OpenButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var deleteSelected = window.FindControl<Button>("BulkDeleteAccountsButton")!;
        var confirmation = window.FindControl<Grid>("ConfirmationOverlay")!;
        deleteSelected.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (!confirmation.IsVisible || window.FindControl<TextBlock>("ConfirmationMessage")!.Text?.StartsWith("1 tài khoản") != true)
            throw new Exception("Deleting selected accounts did not ask for confirmation.");
        window.FindControl<Button>("ConfirmationCancelButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        if (confirmation.IsVisible || !bulkActions.IsVisible ||
            !originalIds.SequenceEqual(CookieStore.LoadAll().Select(account => account.Id)))
            throw new Exception("Canceling deletion changed the accounts or their selection.");
        deleteSelected.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        window.FindControl<Button>("ConfirmationDeleteButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        if (confirmation.IsVisible || bulkActions.IsVisible ||
            !originalIds.Where(id => id != deleteId).SequenceEqual(CookieStore.LoadAll().Select(account => account.Id)))
            throw new Exception("Confirmation did not delete only the selected account and clear its selection.");
        Console.WriteLine("PASS: cancel and confirm deletion of selected accounts.");

        var addItems = window.FindControl<Button>("AddAccountButton")!.ContextMenu!.Items.OfType<MenuItem>().ToArray();
        if (addItems.Any(item => Avalonia.Automation.AutomationProperties.GetName(item) == "Nhập refresh token"))
            throw new Exception("The standalone refresh token entry still exists.");
        var microsoftImport = addItems.Single(item => Avalonia.Automation.AutomationProperties.GetName(item) == "Nhập cookie/refresh token");
        microsoftImport.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        if (!window.FindControl<Grid>("ImportOverlay")!.IsVisible ||
            window.FindControl<TextBlock>("ImportTitle")!.Text != "Nhập cookie/refresh token" ||
            !window.FindControl<Button>("ImportFileButton")!.IsEffectivelyVisible)
            throw new Exception("The combined import did not open from the account menu with the file option.");
        const string pair = "__Host-MSAAUTHP=sample-cookie";
        string normalized = MainWindow.StripMicrosoftCookieLabel("Nhãn phiên 01 " + pair);
        string cookieHeader = "Cookie: other=value; " + pair;
        if (normalized != pair || !MainWindow.IsCookieText(normalized) ||
            SessionService.ParseCookiesFromText(normalized).Count != 1 ||
            MainWindow.StripMicrosoftCookieLabel(cookieHeader) != cookieHeader ||
            MainWindow.IsCookieText("sample-opaque-refresh-token=="))
            throw new Exception("Microsoft import text was routed incorrectly.");
        var account = CookieStore.LoadAll().Single();
        CookieStore.UpdateStatus(account.Id, "Hoạt động", newRefreshToken: "sample-old");
        try
        {
            MicrosoftAuthService.ReadMicrosoftRefreshResponse("""{"refresh_token":"sample-new"}""", "sample-old",
                replacement => CookieStore.SaveRefreshReplacement(account.Id, "sample-old", replacement));
            throw new Exception("Microsoft response without an access token must fail.");
        }
        catch (System.Text.Json.JsonException) { }
        if (CookieStore.LoadAll().Single().RefreshToken != "sample-new")
            throw new Exception("Replacement was lost when the rest of the Microsoft response was unusable.");
        var response = MicrosoftAuthService.ReadMicrosoftRefreshResponse("""{"access_token":"sample-access"}""", "sample-new",
            _ => throw new Exception("Missing replacement must keep the current refresh token."));
        if (response != ("sample-access", "sample-new"))
            throw new Exception("Refresh response did not retain the current token.");
        Console.WriteLine("PASS: refresh token menu, rotation checkpoint, and missing replacement.");
    }

    private static (Point? Position, Size Size) DialogControlBounds(Window window, string name)
    {
        var control = window.FindControl<Control>(name)!;
        return (control.TranslatePoint(default, window), control.Bounds.Size);
    }

    private static void VerifyClickableChrome(Window window, Control control)
    {
        if (!OperatingSystem.IsWindows() || !window.IsExtendedIntoWindowDecorations) return;
        var handle = window.TryGetPlatformHandle()?.Handle ?? 0;
        if (handle == 0) throw new Exception("Native window handle is unavailable.");
        var point = control.PointToScreen(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2));
        int packedPoint = (point.X & 0xffff) | ((point.Y & 0xffff) << 16);
        const uint wmNcHitTest = 0x0084;
        const int htClient = 1;
        if (SendMessageW(handle, wmNcHitTest, 0, packedPoint) != htClient)
            throw new Exception($"{control.Name} is treated as a draggable region rather than an interactive control.");
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);

    internal static async Task<int> RunAsync()
    {
        using var cookieArchive = new MemoryStream();
        await MainWindow.WriteCookieArchiveAsync(cookieArchive,
            [new SavedAccount { Username = "../sample", RawCookies = "test=fake" },
             new SavedAccount { Username = "../sample", RawCookies = "[]" }]);
        cookieArchive.Position = 0;
        using (var zip = new System.IO.Compression.ZipArchive(cookieArchive, System.IO.Compression.ZipArchiveMode.Read))
        {
            if (zip.Entries.Count != 2 || zip.Entries.Any(entry => entry.Name != entry.FullName)
                || zip.Entries.Select(entry => entry.Name).Distinct().Count() != 2)
                throw new Exception("Cookie archive did not generate safe, unique file names.");
            using var first = new StreamReader(zip.Entries[0].Open());
            if (await first.ReadToEndAsync() != "test=fake") throw new Exception("Cookie archive changed the stored text.");
        }
        var now = DateTimeOffset.UtcNow;
        static string ExpiringAt(DateTimeOffset instant) => "test." + Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes($"{{\"exp\":{instant.ToUnixTimeSeconds()}}}")) + ".test";
        if (!MainWindow.IsExpiredAccount(new SavedAccount { AccessToken = ExpiringAt(now.AddMinutes(-1)) }, now)
            || MainWindow.IsExpiredAccount(new SavedAccount { AccessToken = ExpiringAt(now.AddMinutes(1)) }, now)
            || !MainWindow.IsExpiredAccount(new SavedAccount { Status = "Hết hạn" }, now)
            || MainWindow.IsExpiredAccount(new SavedAccount(), now))
            throw new Exception("Expired account selection mismatch.");
        Console.WriteLine("PASS: Expired-account refresh distinguishes expired, valid and unknown sessions.");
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
                new { name, digest, size = 12, browser_download_url = $"https://github.com/GauCandy/Minecraft_Acccout_Manager/releases/download/v1.0.6/{name}" } } });
        string checksum = "sha256:" + new string('a', 64);
        if (LinuxPackageUpdater.Parse(ReleaseJson("v1.0.6", "test_amd64.deb", checksum), new Version(1, 0, 5)) == null
            || LinuxPackageUpdater.Parse(ReleaseJson("v1.0.4", "test_amd64.deb", checksum), new Version(1, 0, 5)) != null
            || LinuxPackageUpdater.Parse(ReleaseJson("v1.0.6", "setup.exe", checksum), new Version(1, 0, 5)) != null
            || LinuxPackageUpdater.Parse(ReleaseJson("v1.0.6", "test_amd64.deb", "sha256:wrong"), new Version(1, 0, 5)) != null
            || LinuxPackageUpdater.Parse(ReleaseJson("v1.0.6", "test_amd64.deb", checksum, true), new Version(1, 0, 5)) != null)
            throw new Exception("Linux release selection mismatch.");
        Console.WriteLine("PASS: 20 proxies = 20 lanes; exclusive leases; duplicate proxies; every file once; direct lane; cancellation.");
        Console.WriteLine("PASS: Linux updater accepts valid packages; rejects downgrade, Windows assets, bad SHA256 and prereleases.");
        var archJson = ReleaseJson("v1.1.0", "minecraft-account-manager-1.1.0-1-x86_64.pkg.tar.zst", checksum);
        if (LinuxPackageUpdater.Parse(archJson, new Version(1, 0, 5), LinuxPackageFormat.Arch)?.Format != LinuxPackageFormat.Arch ||
            LinuxPackageUpdater.Parse(archJson, new Version(1, 0, 5)) != null ||
            LinuxPackageUpdater.Parse(ReleaseJson("v1.1.0", "test_amd64.deb", checksum), new Version(1, 0, 5), LinuxPackageFormat.Arch) != null)
            throw new Exception("The Arch and Debian updaters selected the wrong package formats.");
        byte[] compressed = [0x28, 0xb5, 0x2f, 0xfd, 0, 1];
        var archPackage = new LinuxRelease("v1.1.0", "", "https://github.com/GauCandy/Minecraft_Acccout_Manager/releases/download/v1.1.0/test-x86_64.pkg.tar.zst",
            compressed.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(compressed)), LinuxPackageFormat.Arch);
        using var archTransport = new HttpClient(new PackageTransport(compressed));
        string archDownload = await LinuxPackageUpdater.DownloadAsync(archPackage, archTransport, new Progress<string>(), CancellationToken.None);
        if (!archDownload.EndsWith(".pkg.tar.zst") || !(await File.ReadAllBytesAsync(archDownload)).SequenceEqual(compressed))
            throw new Exception("The Arch package download changed name or content.");
        File.Delete(archDownload);
        Directory.Delete(Path.GetDirectoryName(archDownload)!);
        Console.WriteLine("PASS: Arch updater selects and verifies the Arch package.");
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
            var log = new SessionActivityLog(Path.Combine(store, "logs"));
            var httpError = new HttpRequestException("SYNTHETIC_SECRET", null, System.Net.HttpStatusCode.TooManyRequests);
            log.Record(ActivityEvent.RefreshFailed, ActivityLevel.Error, SessionActivityLog.ClassifyFailure(httpError),
                SessionActivityLog.GetHttpStatus(httpError), itemCount: 3, step: ActivityEvent.ProfileReading);
            string report = log.ToReport();
            if (!report.Contains("HTTP 429") || !report.Contains("Đọc hồ sơ Minecraft") || !report.Contains("Số lượng: 3")
                || report.Contains("SYNTHETIC_SECRET")
                || SessionActivityLog.ClassifyFailure(new MinecraftProfileMissingException()) != ActivityFailure.NoGameLicense)
                throw new Exception("Refresh log did not preserve safe diagnostic details.");
            Console.WriteLine("PASS: Refresh log preserves HTTP status, step and count without exception text.");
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
