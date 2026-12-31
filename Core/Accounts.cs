using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Podstrap.Core;

public class Account
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>用 Windows DPAPI 加密后的登录凭证，磁盘上只存这一份。</summary>
    public string Secret { get; set; } = "";

    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Podstrap-accounts-v1");
    public string Cookie() => Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Secret), Entropy, DataProtectionScope.CurrentUser));
    public void SetCookie(string c) => Secret = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(c), Entropy, DataProtectionScope.CurrentUser));
}

public static class AccountStore
{
    public static List<Account> Load()
    {
        if (!File.Exists(Paths.AccountsFile)) return new();
        try { return JsonSerializer.Deserialize<List<Account>>(File.ReadAllBytes(Paths.AccountsFile)) ?? new(); }
        catch { File.Copy(Paths.AccountsFile, Paths.AccountsFile + ".bad", true); return new(); } // 文件坏了先留一份，不直接覆盖
    }
    public static void Save(IEnumerable<Account> l) => Paths.AtomicWrite(Paths.AccountsFile, JsonSerializer.SerializeToUtf8Bytes(l.ToList()));

    /// <summary>从旧版“Roblox多开器”读账号（只在用户点按钮时调用）。</summary>
    public static List<Account> ReadOld()
    {
        var r = new List<Account>();
        if (!File.Exists(Paths.OldAccounts)) return r;
        foreach (var line in File.ReadAllLines(Paths.OldAccounts, Encoding.UTF8))
        {
            var f = line.Split('\t');
            if (f.Length < 4) continue;
            try
            {
                var c = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(f[3]), Encoding.UTF8.GetBytes("RobloxMulti-accounts-v1"), DataProtectionScope.CurrentUser));
                var a = new Account { Id = long.Parse(f[0]), Name = f[1], DisplayName = f[2] };
                a.SetCookie(c);
                r.Add(a);
            }
            catch { }
        }
        return r;
    }
}

/// <summary>
/// 管理 Roblox 共用的登录文件。按账号开窗口时：备份原文件 → 依次换成每个号 → 最后换成空登录并锁住。
/// 所有 Roblox 关闭后还原。备份写在磁盘上，程序意外退出后下次启动能恢复。
/// </summary>
public static class LoginFile
{
    static FileStream? hold;
    static readonly object gate = new();
    public static bool HasBackup => File.Exists(Paths.LoginBackup) || File.Exists(Paths.LoginBackupNone);

    static byte[] Build(string? cookie)
    {
        var plain = cookie == null ? "" : "#HttpOnly_.roblox.com\tTRUE\t/\tTRUE\t0\t.ROBLOSECURITY\t" + cookie;
        var data = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
        return Encoding.UTF8.GetBytes("{\"CookiesVersion\":\"1\",\"CookiesData\":\"" + data + "\"}");
    }

    public static string? ReadCookie()
    {
        try
        {
            if (!File.Exists(Paths.CookieFile)) return null;
            // 一次读进内存就马上关掉，尽量少占着文件
            byte[] raw;
            using (var fs = new FileStream(Paths.CookieFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                raw = new byte[fs.Length];
                fs.ReadExactly(raw);
            }
            using var doc = JsonDocument.Parse(raw);
            var enc = Convert.FromBase64String(doc.RootElement.GetProperty("CookiesData").GetString()!);
            var f = Encoding.UTF8.GetString(ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser)).Split('\t');
            for (int i = 0; i < f.Length - 1; i++)
                if (f[i] == ".ROBLOSECURITY")
                    return f[i + 1].Split(new[] { ';', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        }
        catch { }
        return null;
    }

    /// <summary>只看修改时间和大小，不打开文件，不会挡住 Roblox 写入。</summary>
    public static (DateTime, long) Stamp()
    {
        try { var f = new FileInfo(Paths.CookieFile); return f.Exists ? (f.LastWriteTimeUtc, f.Length) : default; }
        catch { return default; }
    }

    /// <summary>等 Roblox 改完登录文件：变了，并且安静了一会儿，才返回新的标记。</summary>
    public static async Task<(DateTime, long)> WaitQuietChange((DateTime, long) last, int quietMs, CancellationToken ct)
    {
        var seen = last;
        var since = DateTime.UtcNow;
        while (true)
        {
            await Task.Delay(400, ct);
            var now = Stamp();
            if (now != seen) { seen = now; since = DateTime.UtcNow; continue; }
            if (seen != last && seen != default && (DateTime.UtcNow - since).TotalMilliseconds >= quietMs) return seen;
        }
    }

    static void Write(byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Paths.CookieFile)!);
        for (int i = 0; ; i++)
            try { File.WriteAllBytes(Paths.CookieFile, data); return; }
            catch (IOException) when (i < 15) { Thread.Sleep(100); } // Roblox 可能正在读写
    }
    static void Unlock() { hold?.Dispose(); hold = null; }

    /// <summary>换成指定账号（null = 空登录）。locked=false 时允许 Roblox 写入，只在添加账号时用。</summary>
    public static void Set(string? cookie, bool locked = true)
    {
        lock (gate)
        {
            if (!HasBackup) // 只备份一次，绝不会用空登录覆盖已有备份
            {
                if (File.Exists(Paths.CookieFile)) Paths.AtomicWrite(Paths.LoginBackup, File.ReadAllBytes(Paths.CookieFile));
                else Paths.AtomicWrite(Paths.LoginBackupNone, Array.Empty<byte>());
            }
            Unlock();
            Write(Build(cookie));
            if (locked) hold = new FileStream(Paths.CookieFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
    }

    /// <summary>还原原来的登录。</summary>
    public static void Restore()
    {
        lock (gate)
        {
            Unlock();
            if (File.Exists(Paths.LoginBackup)) { Write(File.ReadAllBytes(Paths.LoginBackup)); File.Delete(Paths.LoginBackup); }
            else if (File.Exists(Paths.LoginBackupNone)) { File.Delete(Paths.CookieFile); File.Delete(Paths.LoginBackupNone); }
        }
    }

    /// <summary>上次没来得及还原：没有 Roblox 在跑就立刻还原，否则先锁住，等窗口都关了再还原。</summary>
    public static void Recover(bool robloxRunning)
    {
        if (!HasBackup) return;
        if (robloxRunning) Set(null); else Restore();
    }
    public static void Release() { lock (gate) Unlock(); }
}

public class GameTarget
{
    public string? PlaceId, LinkCode, ShareCode;
    public static GameTarget? Parse(string? text)
    {
        text = (text ?? "").Trim();
        var share = Regex.Match(text, @"share(?:-links)?\?[^ ]*?\bcode=([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase);
        if (share.Success) return new() { ShareCode = share.Groups[1].Value };
        var place = Regex.Match(text, @"(?:games/|placeId=)(\d+)", RegexOptions.IgnoreCase);
        if (!place.Success) place = Regex.Match(text, @"^(\d{3,})$");
        if (!place.Success) return null;
        var link = Regex.Match(text, @"(?:privateServerLinkCode|linkCode)=([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase);
        return new() { PlaceId = place.Groups[1].Value, LinkCode = link.Success ? link.Groups[1].Value : null };
    }
    public string DeepLink => ShareCode != null
        ? $"roblox://navigation/share_links?code={ShareCode}&type=Server"
        : $"roblox://experiences/start?placeId={PlaceId}" + (LinkCode != null ? "&linkCode=" + LinkCode : "");
}

public static class RobloxApi
{
    static readonly HttpClient http = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(12) };

    /// <summary>凭证有效返回账号信息，失效返回 null，网络问题抛异常。</summary>
    public static async Task<Account?> VerifyAsync(string cookie)
    {
        using var m = new HttpRequestMessage(HttpMethod.Get, "https://users.roblox.com/v1/users/authenticated");
        m.Headers.TryAddWithoutValidation("Cookie", ".ROBLOSECURITY=" + cookie);
        using var r = await http.SendAsync(m);
        if (r.StatusCode == HttpStatusCode.Unauthorized) return null;
        r.EnsureSuccessStatusCode();
        using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        var e = d.RootElement;
        var a = new Account { Id = e.GetProperty("id").GetInt64(), Name = e.GetProperty("name").GetString() ?? "", DisplayName = e.GetProperty("displayName").GetString() ?? "" };
        a.SetCookie(cookie);
        return a;
    }

    public static async Task<(string version, string hash)> LatestAsync()
    {
        using var d = JsonDocument.Parse(await http.GetStringAsync("https://clientsettingscdn.roblox.com/v2/client-version/WindowsPlayer"));
        return (d.RootElement.GetProperty("version").GetString()!, d.RootElement.GetProperty("clientVersionUpload").GetString()!);
    }
}
