using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
namespace Podstrap.Core;

public static class Launcher
{
    public const int MaxSlots = 30;

    static string SlotRoot(string versionDir) => Path.Combine(Paths.Slots, DirId(versionDir));
    /// <summary>同一编号可能来自官方、Bloxstrap 或极光，用目录的短哈希区分。</summary>
    public static string DirId(string versionDir)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(versionDir).ToLowerInvariant())))[..8];
        return Path.GetFileName(versionDir) + "-" + id;
    }

    /// <summary>Roblox 自己用来认“这个路径开过没有”的锁，名字就是路径把反斜杠换成下划线。</summary>
    public static string RobloxMutexName(string exe) => exe.Replace('\\', '_') + ".mtx";
    static bool MutexExists(string name)
    {
        try { if (!Mutex.TryOpenExisting(name, out var m)) return false; m.Dispose(); return true; }
        catch (UnauthorizedAccessException) { return true; }
        catch { return false; }
    }

    // 本程序刚启动、Roblox 可能还没来得及建锁的槽位
    static readonly Dictionary<string, (int pid, DateTime start)> started = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>这个窗口是从哪个槽位启动的。</summary>
    public static string SlotOf(int pid) => started.FirstOrDefault(x => x.Value.pid == pid).Key ?? "";
    static bool StillRunning(string slot)
    {
        if (!started.TryGetValue(slot, out var s)) return false;
        try { using var p = Process.GetProcessById(s.pid); if (p.StartTime == s.start) return true; } catch { }
        started.Remove(slot);
        return false;
    }

    /// <summary>找一个没在用的联接目录。每个窗口从不同路径启动，Roblox 就认不出已经开过一个。</summary>
    public static string FreeSlot(string versionDir, IEnumerable<string> runningPaths)
    {
        var used = new HashSet<string>(runningPaths, StringComparer.OrdinalIgnoreCase);
        for (int n = 1; n <= MaxSlots; n++)
        {
            var dir = Path.Combine(SlotRoot(versionDir), n.ToString());
            var exe = Path.Combine(dir, "RobloxPlayerBeta.exe");
            if (used.Contains(exe) || MutexExists(RobloxMutexName(exe)) || StillRunning(dir)) continue;
            EnsureJunction(dir, versionDir);
            return dir;
        }
        throw new InvalidOperationException($"最多同时开 {MaxSlots} 个窗口。");
    }

    public static void EnsureJunction(string link, string target)
    {
        if (Directory.Exists(link))
        {
            var di = new DirectoryInfo(link);
            if (!di.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException(link + " 不是联接目录。");
            if (string.Equals(di.ResolveLinkTarget(true)?.FullName.TrimEnd('\\'), Path.GetFullPath(target).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            Directory.Delete(link, false);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (link.Contains('"') || target.Contains('"')) throw new IOException("路径里有非法字符。");
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        p.WaitForExit(10000);
        if (!File.Exists(Path.Combine(link, "RobloxPlayerBeta.exe"))) throw new IOException("创建联接目录失败：" + link);
    }

    public static void RemoveSlots(string versionDir)
    {
        var r = SlotRoot(versionDir);
        if (!Directory.Exists(r)) return;
        foreach (var d in Directory.GetDirectories(r))
            if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(d, false); // 只删联接本身
        if (!Directory.EnumerateFileSystemEntries(r).Any()) Directory.Delete(r);
    }

    /// <summary>只接受 Roblox 自己的协议参数。</summary>
    public static bool ValidArg(string a) => a.Length < 8000 && !a.Any(c => c == '"' || char.IsControl(c)) &&
        (a.StartsWith("roblox-player:", StringComparison.OrdinalIgnoreCase) || a.StartsWith("roblox:", StringComparison.OrdinalIgnoreCase));

    public static (int pid, DateTime start) Start(RobloxVersion v, string arg, string? webview)
    {
        if (!ValidArg(arg)) throw new ArgumentException("启动参数不对。");
        var slot = FreeSlot(v.Dir, RobloxProcesses.List().Select(p => p.Path));
        var psi = new ProcessStartInfo(Path.Combine(slot, "RobloxPlayerBeta.exe")) { WorkingDirectory = slot, UseShellExecute = false };
        psi.ArgumentList.Add(arg);
        if (webview != null) { Directory.CreateDirectory(webview); psi.Environment["WEBVIEW2_USER_DATA_FOLDER"] = webview; }
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("启动失败。");
        started[slot] = (p.Id, p.StartTime);
        return (p.Id, p.StartTime);
    }

    public static IEnumerable<string> LogFiles() => Directory.Exists(Paths.Logs)
        ? Directory.GetFiles(Paths.Logs, "*_Player_*_last.log").Where(f => !f.Contains("CrashHandler")) : Array.Empty<string>();

    /// <summary>
    /// 判断日志里的登录结果。userDidLogin 没登录时也会出现，不能单独当成功；
    /// 没登录的窗口紧接着会有一大串 401（实测 6 秒内 20 多个，登录好的是 0 个）。
    /// 返回 ok / failed / merged / null（还不能确定）
    /// </summary>
    public static string? ReadLogin(string log)
    {
        if (log.Contains("NoReload Detector: App NoReload!")) return "merged"; // 被并进了另一个窗口
        if (log.Contains("WebLogin authentication is failed")) return "failed";
        double At(string line) { var m = System.Text.RegularExpressions.Regex.Match(line, @"Z,([\d.]+),"); return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : -1; }
        double login = -1, last = -1;
        int denied = 0;
        foreach (var line in log.Split('\n'))
        {
            var t = At(line);
            if (t < 0) continue;
            last = Math.Max(last, t);
            if (login < 0 && line.Contains("userDidLogin")) login = t;
            if (login >= 0 && t <= login + 6 && line.Contains("status:401")) denied++;
        }
        if (login < 0) return null;
        if (denied >= 3) return "failed";
        return last >= login + 4 ? "ok" : null;
    }

    /// <summary>看启动后新出现的日志，等登录结果：ok / failed / merged / exited / timeout</summary>
    public static async Task<string> WaitLoginAsync(HashSet<string> before, int pid, int timeoutMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(500, ct);
            var found = await Task.Run(() =>
            {
                foreach (var f in LogFiles().Where(x => !before.Contains(x)))
                    try
                    {
                        using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var sr = new StreamReader(fs);
                        var t = sr.ReadToEnd();
                        if (ReadLogin(t) is { } result) return result;
                    }
                    catch { }
                return null;
            }, ct);
            if (found != null) return found;
            try { using var p = Process.GetProcessById(pid); if (p.HasExited) return "exited"; } catch { return "exited"; }
        }
        return "timeout";
    }

    // ---- FastFlag ----
    public static string ReadFlags() => File.Exists(Paths.FlagsFile) ? File.ReadAllText(Paths.FlagsFile) : "{\r\n}";

    /// <summary>必须是一层的 JSON。返回错误说明，null 表示没问题。</summary>
    public static string? CheckFlags(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.ValueKind != JsonValueKind.Object) return "最外层必须是 { }。";
            foreach (var p in d.RootElement.EnumerateObject())
                if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return $"“{p.Name}”的值不能是列表或对象。";
            return null;
        }
        catch (JsonException e) { return $"第 {e.LineNumber + 1} 行格式不对。"; }
    }

    /// <summary>
    /// 把 FastFlag 写进这个版本的 ClientAppSettings.json。不是极光下载的版本先备份原来的内容，再和它合并；清空以后恢复原样。
    /// 返回错误说明，null 表示没问题。
    /// </summary>
    public static string? ApplyFlags(string dir, bool managed = true)
    {
        string file = Path.Combine(dir, "ClientSettings", "ClientAppSettings.json"), backup = Path.Combine(Paths.Root, "Flags", DirId(dir)), orig = Path.Combine(backup, "orig.json"), mine = Path.Combine(backup, "mine.txt");
        string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
        try
        {
            var json = ReadFlags();
            if (CheckFlags(json) is { } wrong) return wrong;
            var flags = JsonNode.Parse(json)!.AsObject();
            var now = File.Exists(file) ? File.ReadAllBytes(file) : null;
            var ours = now != null && File.Exists(mine) && File.ReadAllText(mine) == Hash(now); // 别的程序后来改过就不算
            var source = managed ? null : !ours ? now : File.Exists(orig) ? File.ReadAllBytes(orig) : null;
            if (flags.Count == 0)
            {
                if (!ours && !managed) return null;
                if (source != null) Paths.AtomicWrite(file, source); else if (now != null) File.Delete(file);
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
                return null;
            }
            var all = new JsonObject();
            try { if (source != null) foreach (var (k, v) in JsonNode.Parse(source)!.AsObject()) all[k] = v?.DeepClone(); } catch (Exception e) when (e is JsonException or InvalidOperationException) { all.Clear(); }
            foreach (var (k, v) in flags) // Roblox 要的都是文字："True"、"60"
                all[k] = v == null ? "" : v.GetValueKind() switch { JsonValueKind.String => v.GetValue<string>(), JsonValueKind.True => "True", JsonValueKind.False => "False", _ => v.ToJsonString() };
            var want = Encoding.UTF8.GetBytes(all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            if (now == null || !now.AsSpan().SequenceEqual(want))
            {
                Directory.CreateDirectory(backup);
                if (!ours && !managed) { if (now != null) Paths.AtomicWrite(orig, now); else File.Delete(orig); }
                Paths.AtomicWrite(mine, Encoding.ASCII.GetBytes(Hash(want))); // 先记后写，中途断电也认得出来
                Paths.AtomicWrite(file, want);
            }
            return File.ReadAllBytes(file).AsSpan().SequenceEqual(want) ? null : "写完又被别的程序改了";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
    }
}

/// <summary>让网页上的“开始”按钮用极光打开。改之前记下原值，关闭时还原。</summary>
public static class Protocol
{
    static readonly string[] Keys = { "roblox-player", "roblox" };
    public static string Base { get; set; } = @"Software\Classes";
    static string Sub(string k) => $@"{Base}\{k}\shell\open\command";
    static bool Ours(string? v) => v != null && (v.Contains("Aurastrap.exe", StringComparison.OrdinalIgnoreCase) || v.Contains("Podstrap.exe", StringComparison.OrdinalIgnoreCase));

    public static void Enable(Settings s, string exe)
    {
        foreach (var k in Keys)
        {
            using var key = Registry.CurrentUser.OpenSubKey(Sub(k));
            var cur = key?.GetValue("") as string;
            if (!Ours(cur)) s.OldProtocol[k] = cur;
        }
        s.Protocol = true;
        s.Save(); // 先把原值存好，再改系统
        foreach (var k in Keys) { using var key = Registry.CurrentUser.CreateSubKey(Sub(k)); key.SetValue("", $"\"{exe}\" \"%1\""); }
    }

    public static void Disable(Settings s)
    {
        foreach (var k in Keys)
        {
            using var key = Registry.CurrentUser.OpenSubKey(Sub(k), true);
            if (key == null || !Ours(key.GetValue("") as string)) continue; // 已经被别的程序改走就不动
            if (s.OldProtocol.TryGetValue(k, out var old) && old != null) key.SetValue("", old); else key.DeleteValue("", false);
        }
        s.Protocol = false;
        s.OldProtocol.Clear();
        s.Save();
    }
}
