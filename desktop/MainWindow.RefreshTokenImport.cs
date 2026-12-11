using System.Security.Cryptography;
using System.Text;

namespace MinecraftSessionTool;

public partial class MainWindow
{
    internal static string StripMicrosoftCookieLabel(string text)
    {
        var content = text.AsSpan().TrimStart();
        int cookieStart = content.IndexOf("__Host-MSAAUTHP=", StringComparison.Ordinal);
        if (cookieStart <= 0) return text;

        var prefix = content[..cookieStart];
        if (prefix.IndexOfAny("=;\t\r\n") >= 0 || prefix[0] is '[' or '{' or '#' ||
            prefix.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) return text;
        return content[cookieStart..].ToString();
    }

    internal static bool IsCookieText(string text)
    {
        var content = text.AsSpan().TrimStart();
        if (content.StartsWith("[") || content.StartsWith("{") || content.StartsWith("#") ||
            content.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) return true;
        int newline = content.IndexOfAny('\r', '\n');
        var firstLine = newline < 0 ? content : content[..newline];
        if (firstLine.Contains('\t')) return true;
        int equals = firstLine.IndexOf('=');
        return equals > 0 && !firstLine[(equals + 1)..].Trim('=').Trim().IsEmpty;
    }

    private static string[] ReadRefreshImportTokens(string text) => text
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(token => token.Length >= 20 && !token.Any(char.IsWhiteSpace))
        .Distinct(StringComparer.Ordinal).ToArray();

    private static async Task<SavedAccount> ImportRefreshTokenAsync(string enteredToken, string? proxy,
        IProgress<string> progress, CancellationToken ct)
    {
        // A pasted token may rotate before the profile is known. Keep its replacement
        // under a hash of the original so retrying the same entry uses the current token.
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(enteredToken)));
        string directory = Path.Combine(CookieStore.StorageDir, "pending-refresh-imports");
        string checkpoint = Path.Combine(directory, key);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string token = StorageFile.Read(checkpoint) ?? enteredToken;
        var existing = CookieStore.LoadAll().FirstOrDefault(account => account.RefreshToken == token);

        var result = await MicrosoftAuthService.RefreshSessionAsync(token, progress, ct, proxy, replacement =>
        {
            StorageFile.WriteAtomic(checkpoint, replacement);
            if (existing != null) CookieStore.SaveRefreshReplacement(existing.Id, token, replacement);
        });
        var session = result.Session;
        var saved = CookieStore.Upsert(session.Username, session.FormattedUuid, "", session.AccessToken,
            "Refresh token", proxy, result.RefreshToken, preserveSource: true, requireSave: true);
        try { File.Delete(checkpoint); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return saved;
    }
}
