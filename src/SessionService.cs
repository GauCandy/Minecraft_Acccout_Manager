using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MinecraftSessionTool;

internal sealed record SessionResult(string Username, string Uuid, string AccessToken)
{
    public string FormattedUuid => Regex.Replace(Uuid, @"(.{8})(.{4})(.{4})(.{4})(.{12})", "$1-$2-$3-$4-$5");
    public string LaunchArguments => $"--username {Username} --uuid {Uuid} --accessToken {AccessToken} --userType mojang";
}

internal sealed class MinecraftProfileMissingException()
    : HttpRequestException("Không tìm thấy hồ sơ Minecraft Java.", null, HttpStatusCode.NotFound);

internal static class SessionService
{
    internal static async Task<SessionResult> CreateAsync(string cookieFile,
        IProgress<string> progress, CancellationToken cancellationToken, string? proxyAddress = null)
    {
        progress.Report("Đọc file cookie");
        string text = await File.ReadAllTextAsync(cookieFile, cancellationToken);
        return await CreateFromTextAsync(text, progress, cancellationToken, proxyAddress);
    }

    internal static async Task<SessionResult> CreateFromTextAsync(string cookieText,
        IProgress<string> progress, CancellationToken cancellationToken, string? proxyAddress = null,
        bool retryOnRateLimit = true)
    {
        var jar = ParseCookiesFromText(cookieText);
        if (jar.Count == 0)
            throw new InvalidDataException("Dữ liệu chưa có cookie đăng nhập Microsoft hợp lệ (hỗ trợ Netscape .txt, JSON .json và chuỗi Cookie dạng name=value). Hãy kiểm tra lại file cookie nhé.");

        if (!string.IsNullOrEmpty(proxyAddress))
        {
            progress.Report($"Định tuyến qua Proxy: {ProxyStore.GetDisplayAddress(proxyAddress)}");
        }

        int[] retryDelaysSeconds = retryOnRateLimit ? [10, 20, 35] : [];
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                progress.Report("Kết nối Microsoft OAuth");
                var callback = await ResolveSisuOAuthAsync(jar, cancellationToken, proxyAddress);
                progress.Report("Xác nhận phiên Xbox");
                var (userHash, xstsToken) = ExtractXstsBundle(callback);
                progress.Report("Lấy phiên Minecraft Java");
                var accessToken = await ExchangeMinecraftTokenAsync(userHash, xstsToken, cancellationToken, proxyAddress);
                progress.Report("Đọc hồ sơ người chơi");
                var (username, uuid) = await GetMinecraftProfileAsync(accessToken, cancellationToken, proxyAddress);
                cancellationToken.ThrowIfCancellationRequested();

                return new SessionResult(username, uuid, accessToken);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests && attempt < retryDelaysSeconds.Length)
            {
                int delay = retryDelaysSeconds[attempt];
                progress.Report($"IP bị rate limit (HTTP 429) — chờ {delay}s rồi thử lại ({attempt + 1}/{retryDelaysSeconds.Length})...");
                await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken);
            }
        }
    }

    private static readonly HashSet<string> AuthDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "live.com", "login.live.com", "login.microsoft.com", "login.microsoftonline.com",
        "microsoftonline.com", "minecraft.net", "www.minecraft.net", "xbox.com",
        "account.xbox.com", "sisu.xboxlive.com", "xboxlive.com"
    };

    public static CookieContainer ParseNetscapeCookiesFromText(string text) => ParseCookiesFromText(text);

    public static CookieContainer ParseCookiesFromText(string text)
    {
        var container = new CookieContainer();
        if (string.IsNullOrWhiteSpace(text)) return container;

        string trimmed = text.Trim();

        // 1. Hỗ trợ định dạng JSON (Cookie-Editor, EditThisCookie, Puppeteer, v.v.)
        if (trimmed.StartsWith("[") || trimmed.StartsWith("{"))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;

                var cookieList = new List<JsonElement>();
                if (root.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in root.EnumerateArray()) cookieList.Add(el);
                }
                else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("cookies", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray()) cookieList.Add(el);
                }

                foreach (var el in cookieList)
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;

                    string name = "";
                    string value = "";
                    string domain = "";

                    if (el.TryGetProperty("name", out var nProp)) name = nProp.GetString() ?? "";
                    if (el.TryGetProperty("value", out var vProp)) value = vProp.GetString() ?? "";
                    if (el.TryGetProperty("domain", out var dProp)) domain = dProp.GetString() ?? "";

                    domain = domain.TrimStart('.');
                    if (AuthDomains.Contains(domain) && !string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(value))
                    {
                        try
                        {
                            container.Add(new Cookie(name, value, "/", "." + domain));
                        }
                        catch { }
                    }
                }

                if (container.Count > 0) return container;
            }
            catch
            {
                // Nếu JSON parse lỗi, tiếp tục thử parse dạng Netscape
            }
        }

        // 2. Định dạng Netscape chuẩn tab-separated (cookies.txt)
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string clean = line.Trim();
            if (string.IsNullOrEmpty(clean)) continue;
            if (clean.StartsWith("#HttpOnly_")) clean = clean.Substring(10);
            else if (clean.StartsWith("#")) continue;

            var parts = clean.Split('\t');
            if (parts.Length < 7) continue;

            string domain = parts[0].TrimStart('.');
            string name = parts[5].Trim();
            string val = parts[6].Trim();

            if (AuthDomains.Contains(domain) && !string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(val))
            {
                try
                {
                    container.Add(new Cookie(name, val, "/", "." + domain));
                }
                catch { }
            }
        }

        // 3. Định dạng chuỗi Cookie thô (name=value hoặc name1=val1; name2=val2, ví dụ __Host-MSAAUTHP=...)
        if (container.Count == 0)
        {
            string raw = trimmed;
            if (raw.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                raw = raw.Substring(7).Trim();

            var pairs = raw.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var pair in pairs)
            {
                string item = pair.Trim();
                int eq = item.IndexOf('=');
                if (eq <= 0) continue;

                string name = item.Substring(0, eq).Trim();
                string val = item.Substring(eq + 1).Trim();
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(val) || name.Any(char.IsWhiteSpace))
                    continue;

                try
                {
                    container.Add(new Cookie(name, val, "/", "login.live.com"));
                }
                catch { }
            }
        }

        return container;
    }

    private static async Task<string> ResolveSisuOAuthAsync(CookieContainer jar, CancellationToken cancellationToken, string? proxyAddress = null)
    {
        var handler = new SocketsHttpHandler
        {
            CookieContainer = jar,
            AllowAutoRedirect = false,
            MaxResponseHeadersLength = 128 * 1024
        };

        if (!string.IsNullOrEmpty(proxyAddress))
        {
            var webProxy = ProxyStore.CreateWebProxy(proxyAddress);
            if (webProxy != null)
            {
                handler.Proxy = webProxy;
                handler.UseProxy = true;
            }
        }

        using var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Add("Referer", "https://www.minecraft.net/");

        string currentUrl = "https://sisu.xboxlive.com/connect/XboxLive/?state=login&cobrandId=8058f65d-ce06-4c30-9559-473c9275a65d&tid=896928775&ru=https%3A%2F%2Fwww.minecraft.net%2Fen-us%2Flogin&aid=1142970254&as=1";

        for (int i = 0; i < 8; i++)
        {
            using var response = await client.GetAsync(currentUrl, cancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new HttpRequestException("Rate limit (HTTP 429)", null, response.StatusCode);
            var loc = response.Headers.Location;
            if (loc == null) break;

            string target = loc.IsAbsoluteUri ? loc.AbsoluteUri : new Uri(new Uri(currentUrl), loc).AbsoluteUri;
            if (target.Contains("minecraft.net/en-us/login#"))
            {
                return target;
            }
            currentUrl = target;
        }

        throw new Exception("Cookie đã hết hạn hoặc Microsoft yêu cầu xác minh tài khoản (2FA/OTP).");
    }

    private static (string userHash, string token) ExtractXstsBundle(string callbackUrl)
    {
        int hashIdx = callbackUrl.IndexOf('#');
        if (hashIdx == -1) throw new Exception("Không tìm thấy dữ liệu phân đoạn (fragment) trong phản hồi.");

        string fragment = callbackUrl.Substring(hashIdx + 1);
        string? encoded = null;

        foreach (var pair in fragment.Split('&'))
        {
            var kv = pair.Split('=');
            if (kv.Length >= 2 && kv[0] == "accessToken")
            {
                string safeValue = kv[1].Replace("+", "%2B");
                encoded = Uri.UnescapeDataString(safeValue);
                break;
            }
        }

        if (string.IsNullOrEmpty(encoded)) throw new Exception("Không tìm thấy accessToken trong URL callback.");

        int pad = (4 - encoded.Length % 4) % 4;
        if (pad > 0 && pad < 4) encoded += new string('=', pad);

        byte[] bytes = Convert.FromBase64String(encoded);
        using var doc = JsonDocument.Parse(bytes);

        foreach (var element in doc.RootElement.EnumerateArray())
        {
            if (element.TryGetProperty("Item1", out var item1) && item1.GetString() == "rp://api.minecraftservices.com/")
            {
                var item2 = element.GetProperty("Item2");
                string token = item2.GetProperty("Token").GetString()!;
                string uhs = item2.GetProperty("DisplayClaims").GetProperty("xui")[0].GetProperty("uhs").GetString()!;
                return (uhs, token);
            }
        }

        throw new Exception("Gói đăng nhập không chứa dịch vụ Minecraft.");
    }

    private static async Task<string> ExchangeMinecraftTokenAsync(string userHash, string xstsToken, CancellationToken cancellationToken, string? proxyAddress = null)
    {
        SocketsHttpHandler? handler = null;
        if (!string.IsNullOrEmpty(proxyAddress))
        {
            var webProxy = ProxyStore.CreateWebProxy(proxyAddress);
            if (webProxy != null)
            {
                handler = new SocketsHttpHandler { Proxy = webProxy, UseProxy = true };
            }
        }

        using var client = handler != null ? new HttpClient(handler) : new HttpClient();
        var payload = JsonSerializer.Serialize(new
        {
            identityToken = $"XBL3.0 x={userHash};{xstsToken}"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var res = await client.PostAsync("https://api.minecraftservices.com/authentication/login_with_xbox", content, cancellationToken);

        if (!res.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Đổi token Minecraft thất bại: HTTP {(int)res.StatusCode}", null, res.StatusCode);
        }

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        return doc.RootElement.GetProperty("access_token").GetString()!;
    }

    private static async Task<(string ign, string uuid)> GetMinecraftProfileAsync(string accessToken, CancellationToken cancellationToken, string? proxyAddress = null)
    {
        SocketsHttpHandler? handler = null;
        if (!string.IsNullOrEmpty(proxyAddress))
        {
            var webProxy = ProxyStore.CreateWebProxy(proxyAddress);
            if (webProxy != null)
            {
                handler = new SocketsHttpHandler { Proxy = webProxy, UseProxy = true };
            }
        }

        using var client = handler != null ? new HttpClient(handler) : new HttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var res = await client.GetAsync("https://api.minecraftservices.com/minecraft/profile", cancellationToken);
        if (res.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("Rate limit (HTTP 429)", null, res.StatusCode);
        if (res.StatusCode == HttpStatusCode.NotFound) throw new MinecraftProfileMissingException();
        res.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        string ign = doc.RootElement.GetProperty("name").GetString()!;
        string uuid = doc.RootElement.GetProperty("id").GetString()!;
        return (ign, uuid);
    }
}
