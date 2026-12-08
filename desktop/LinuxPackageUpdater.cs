using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace MinecraftSessionTool;

internal sealed record LinuxRelease(string Tag, string Notes, string Url, long Size, string Sha256);

internal static class LinuxPackageUpdater
{
    internal static LinuxRelease? Parse(string json, Version current)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version) || version <= current) return null;
        var packages = root.GetProperty("assets").EnumerateArray().Where(a =>
            (a.GetProperty("name").GetString() ?? "").EndsWith("_amd64.deb", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (packages.Length != 1) return null;
        var asset = packages[0];
        string url = asset.GetProperty("browser_download_url").GetString() ?? "";
        string digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
        long size = asset.GetProperty("size").GetInt64();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "github.com"
            || !uri.AbsolutePath.StartsWith("/GauCandy/Minecraft_Acccout_Manager/releases/download/", StringComparison.Ordinal)
            || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || digest.Length != 71
            || !digest[7..].All(Uri.IsHexDigit) || size is <= 0 or > 1073741824) return null;
        var notes = root.GetProperty("body").GetString() ?? "";
        return new(tag, notes[..Math.Min(notes.Length, 8000)], url, size, digest[7..]);
    }

    internal static async Task<string> DownloadAsync(LinuxRelease release, HttpClient client,
        IProgress<string> progress, CancellationToken token)
    {
        string directory = Path.Combine(Path.GetTempPath(), "minecraft-account-manager-updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "minecraft-account-manager_amd64.deb");
        try
        {
            using var response = await client.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != release.Size) throw new InvalidDataException("Package size mismatch.");
            await using var input = await response.Content.ReadAsStreamAsync(token);
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[65536]; long received = 0;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                int count;
                while ((count = await input.ReadAsync(buffer, token)) > 0)
                {
                    received += count;
                    if (received > release.Size) throw new InvalidDataException("Package too large.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    if (timer.ElapsedMilliseconds > 150 || received == release.Size)
                    {
                        progress.Report($"Đang tải bộ cài Linux… {100 * received / release.Size}%"); timer.Restart();
                    }
                }
                if (received != release.Size) throw new InvalidDataException("Incomplete package.");
            }
            await using var downloaded = File.OpenRead(file);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(downloaded, token));
            if (!hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Package checksum mismatch.");
            downloaded.Position = 0;
            byte[] magic = new byte[8];
            await downloaded.ReadExactlyAsync(magic, token);
            if (System.Text.Encoding.ASCII.GetString(magic) != "!<arch>\n") throw new InvalidDataException("Invalid Debian package.");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            return file;
        }
        catch { if (File.Exists(file)) File.Delete(file); throw; }
    }
}
