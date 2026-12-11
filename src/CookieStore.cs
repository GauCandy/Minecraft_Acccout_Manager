using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MinecraftSessionTool;

// Shared by the account and proxy stores so a crash, full disk or brief file lock never wipes saved data.
internal static class StorageFile
{
    private static readonly HashSet<string> Preserved = new(StringComparer.OrdinalIgnoreCase);

    // Returns null when the file does not exist. Retries briefly when another program holds the file.
    public static string? Read(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (IOException) when (attempt < 4) { System.Threading.Thread.Sleep(60); }
        }
    }

    // Write a temp file first and swap it in, so the real file is never left half-written.
    public static void WriteAtomic(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true);
    }

    // The caller is about to start from an empty list; keep the unreadable file so the next save cannot erase it.
    public static void PreserveUnreadable(string path)
    {
        lock (Preserved)
        {
            if (!Preserved.Add(path)) return;
            try { if (File.Exists(path)) File.Copy(path, $"{path}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.bak", overwrite: true); }
            catch { }
        }
    }
}

public class SavedAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Username { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string RawCookies { get; set; } = "";
    public string? AccessToken { get; set; }
    public DateTime? LastRefreshed { get; set; }
    public string Status { get; set; } = "Hoạt động";
    public string SourceName { get; set; } = "";
    public string? LastProxyUsed { get; set; }
    /// <summary>Refresh token Microsoft (khi thêm bằng "Đăng nhập Microsoft").</summary>
    public string? RefreshToken { get; set; }
    /// <summary>Nhãn phân loại tài khoản (dùng cho bộ lọc).</summary>
    public List<string> Tags { get; set; } = new();

    [JsonIgnore]
    public bool CanRefresh => !string.IsNullOrEmpty(RefreshToken) || !string.IsNullOrEmpty(RawCookies);

    public string FormattedUuid => !string.IsNullOrEmpty(Uuid) && Uuid.Length == 32
        ? Regex.Replace(Uuid, @"(.{8})(.{4})(.{4})(.{4})(.{12})", "$1-$2-$3-$4-$5")
        : Uuid;

    public string ShortUuid => !string.IsNullOrEmpty(Uuid) && Uuid.Length >= 8
        ? Uuid.Substring(0, 8) + "…"
        : Uuid;

    public string InitialLetter => !string.IsNullOrEmpty(Username)
        ? Username.Substring(0, 1).ToUpperInvariant()
        : "✦";

    public string LastRefreshedText => LastRefreshed.HasValue
        ? LastRefreshed.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
        : "Chưa làm mới";

    public string StatusColor => Status switch
    {
        "Hoạt động" => "#6E8A61",
        "Hết hạn" => "#D35400",
        _ => "#81768F"
    };

    public string StatusBgColor => Status switch
    {
        "Hoạt động" => "#EDF4E8",
        "Hết hạn" => "#FFF1E5",
        _ => "#F1EBF8"
    };
}

public static class CookieStore
{
    public static readonly string StorageDir = AppContext.GetData("MinecraftAccountManager.PreviewDirectory") as string ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "minecraft_cookie_manager"
    );

    private static readonly string AccountsFile = Path.Combine(StorageDir, "accounts.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    // Làm mới song song nhiều tài khoản cùng ghi accounts.json — mọi read-modify-write phải qua khóa này.
    private static readonly object Gate = new();

    public static List<SavedAccount> LoadAll()
    {
        lock (Gate) return LoadUnsafe();
    }

    private static List<SavedAccount> LoadUnsafe()
    {
        try
        {
            string? json = StorageFile.Read(AccountsFile);
            if (string.IsNullOrWhiteSpace(json)) return new List<SavedAccount>();
            return JsonSerializer.Deserialize<List<SavedAccount>>(json, JsonOptions) ?? new List<SavedAccount>();
        }
        catch
        {
            StorageFile.PreserveUnreadable(AccountsFile);
            return new List<SavedAccount>();
        }
    }

    public static void SaveAll(List<SavedAccount> accounts)
    {
        lock (Gate) SaveUnsafe(accounts);
    }

    private static bool SaveUnsafe(List<SavedAccount> accounts)
    {
        try
        {
            Directory.CreateDirectory(StorageDir);
            string json = JsonSerializer.Serialize(accounts, JsonOptions);
            StorageFile.WriteAtomic(AccountsFile, json);
            return true;
        }
        catch { return false; }
    }

    public static SavedAccount Upsert(string username, string uuid, string rawCookies, string accessToken, string sourceName, string? proxyUsed = null, string? refreshToken = null, bool preserveSource = false, bool requireSave = false)
    {
        lock (Gate)
        {
        var list = LoadAll();
        var existing = list.FirstOrDefault(a =>
            (!string.IsNullOrEmpty(uuid) && a.Uuid.Equals(uuid, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(username) && a.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
        );

        if (existing != null)
        {
            existing.Username = username;
            existing.Uuid = uuid;
            if (!string.IsNullOrEmpty(rawCookies)) existing.RawCookies = rawCookies;
            if (!string.IsNullOrEmpty(refreshToken)) existing.RefreshToken = refreshToken;
            existing.AccessToken = accessToken;
            existing.LastRefreshed = DateTime.UtcNow;
            existing.Status = "Hoạt động";
            if (!string.IsNullOrEmpty(sourceName) && (!preserveSource || string.IsNullOrEmpty(existing.SourceName)))
                existing.SourceName = sourceName;
            if (!string.IsNullOrEmpty(proxyUsed)) existing.LastProxyUsed = proxyUsed;
            if (!SaveUnsafe(list) && requireSave) throw new IOException("Không lưu được tài khoản.");
            return existing;
        }

        var newAcc = new SavedAccount
        {
            Username = username,
            Uuid = uuid,
            RawCookies = rawCookies,
            AccessToken = accessToken,
            LastRefreshed = DateTime.UtcNow,
            Status = "Hoạt động",
            SourceName = sourceName,
            LastProxyUsed = proxyUsed,
            RefreshToken = refreshToken
        };

        list.Insert(0, newAcc);
        if (!SaveUnsafe(list) && requireSave) throw new IOException("Không lưu được tài khoản.");
        return newAcc;
        }
    }

    public static void Delete(string id) => TryDeleteMany(new[] { id }, out _);

    internal static void SaveRefreshReplacement(string id, string previous, string replacement)
    {
        lock (Gate)
        {
            var accounts = LoadUnsafe();
            var account = accounts.FirstOrDefault(item => item.Id == id);
            if (account == null || account.RefreshToken != previous)
                throw new IOException("Phiên Microsoft đã thay đổi trong lúc làm mới.");
            account.RefreshToken = replacement;
            if (!SaveUnsafe(accounts)) throw new IOException("Không lưu được refresh token mới.");
        }
    }

    internal static bool TryDeleteMany(IEnumerable<string> ids, out int removed)
    {
        var targets = new HashSet<string>(ids, StringComparer.Ordinal);
        lock (Gate)
        {
            var list = LoadUnsafe();
            removed = list.RemoveAll(account => targets.Contains(account.Id));
            return removed == 0 || SaveUnsafe(list);
        }
    }

    public static string? NormalizeTag(string? raw)
    {
        var tag = (raw ?? "").Replace(",", " ").Replace(";", " ").Trim();
        tag = string.Join(' ', tag.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (tag.Length == 0) return null;
        return tag.Length > 24 ? tag[..24] : tag;
    }

    /// <summary>Thêm/gỡ tag cho nhiều tài khoản trong một lần ghi.</summary>
    public static void UpdateTags(IEnumerable<string> ids, IEnumerable<string> add, IEnumerable<string> remove)
    {
        var idSet = new HashSet<string>(ids);
        var toAdd = add.Select(NormalizeTag).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var toRemove = remove.Select(NormalizeTag).OfType<string>().ToList();
        lock (Gate)
        {
            var list = LoadAll();
            foreach (var acc in list.Where(a => idSet.Contains(a.Id)))
            {
                acc.Tags ??= new();
                acc.Tags.RemoveAll(t => toRemove.Contains(t, StringComparer.OrdinalIgnoreCase));
                foreach (var tag in toAdd)
                    if (!acc.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) acc.Tags.Add(tag);
            }
            SaveAll(list);
        }
    }

    public static void UpdateStatus(string id, string status, string? newAccessToken = null, string? proxyUsed = null, string? newRefreshToken = null)
    {
        lock (Gate)
        {
        var list = LoadAll();
        var item = list.FirstOrDefault(a => a.Id == id);
        if (item != null)
        {
            item.Status = status;
            if (!string.IsNullOrEmpty(newRefreshToken)) item.RefreshToken = newRefreshToken;
            if (newAccessToken != null)
            {
                item.AccessToken = newAccessToken;
                item.LastRefreshed = DateTime.UtcNow;
            }
            if (!string.IsNullOrEmpty(proxyUsed)) item.LastProxyUsed = proxyUsed;
            SaveAll(list);
        }
        }
    }

    public static void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(StorageDir);
            Process.Start(new ProcessStartInfo(StorageDir) { UseShellExecute = true });
        }
        catch { }
    }
}
