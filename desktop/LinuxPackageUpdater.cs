using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace MinecraftSessionTool;

internal enum LinuxPackageFormat { Debian, Arch }

internal sealed record LinuxRelease(string Tag, string Notes, string Url, long Size, string Sha256,
    LinuxPackageFormat Format = LinuxPackageFormat.Debian);

internal static class LinuxPackageUpdater
{
    internal static LinuxPackageFormat? DetectFormat()
    {
        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64)
            return null;
        if (!File.Exists("/etc/os-release")) return null;
        var distroIds = File.ReadLines("/etc/os-release")
            .Where(line => line.StartsWith("ID=", StringComparison.Ordinal) || line.StartsWith("ID_LIKE=", StringComparison.Ordinal))
            .SelectMany(line => line[(line.IndexOf('=') + 1)..].Trim().Trim('"', '\'').Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (distroIds.Contains("arch")) return LinuxPackageFormat.Arch;
        if (distroIds.Overlaps(["debian", "ubuntu", "linuxmint"])) return LinuxPackageFormat.Debian;
        return null;
    }

    internal static LinuxRelease? Parse(string json, Version current, LinuxPackageFormat format = LinuxPackageFormat.Debian)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version) || version <= current) return null;
        string suffix = format == LinuxPackageFormat.Arch ? "-x86_64.pkg.tar.zst" : "_amd64.deb";
        var packages = root.GetProperty("assets").EnumerateArray().Where(a =>
            (a.GetProperty("name").GetString() ?? "").EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).ToArray();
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
        return new(tag, notes[..Math.Min(notes.Length, 8000)], url, size, digest[7..], format);
    }

    internal static async Task<string> DownloadAsync(LinuxRelease release, HttpClient client,
        IProgress<string> progress, CancellationToken token)
    {
        string directory = Path.Combine(Path.GetTempPath(), "minecraft-account-manager-updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        bool arch = release.Format == LinuxPackageFormat.Arch;
        string file = Path.Combine(directory, arch ? "minecraft-account-manager-x86_64.pkg.tar.zst" : "minecraft-account-manager_amd64.deb");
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
            byte[] expectedMagic = arch ? [0x28, 0xb5, 0x2f, 0xfd] : "!<arch>\n"u8.ToArray();
            byte[] magic = new byte[expectedMagic.Length];
            await downloaded.ReadExactlyAsync(magic, token);
            if (!magic.SequenceEqual(expectedMagic)) throw new InvalidDataException("Invalid Linux package format.");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            return file;
        }
        catch { if (File.Exists(file)) File.Delete(file); throw; }
    }
}
