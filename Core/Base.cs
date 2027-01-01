using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
namespace Podstrap.Core;

/// <summary>所有目录。PODSTRAP_HOME / PODSTRAP_ROBLOX 只用于测试，让测试不碰真实数据。</summary>
public static class Paths
{
    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string? TestRoblox = Environment.GetEnvironmentVariable("PODSTRAP_ROBLOX");
    public static bool Testing => TestRoblox != null;
    public static string Root { get; } = Environment.GetEnvironmentVariable("PODSTRAP_HOME") ?? Path.Combine(Local, "Podstrap");
    public static string RobloxRoot { get; } = TestRoblox ?? Path.Combine(Local, "Roblox");
    public static string BloxstrapRoot { get; } = TestRoblox == null ? Path.Combine(Local, "Bloxstrap") : Path.Combine(Root, "none");
    public static string OldAccounts { get; } = TestRoblox == null ? Path.Combine(Local, "RobloxMulti", "accounts.dat") : Path.Combine(Root, "old-accounts.dat");
    public static string Versions => Path.Combine(Root, "Versions");
    public static string Slots => Path.Combine(Root, "Slots");
    public static string Downloads => Path.Combine(Root, "Downloads");
    public static string FontDir => Path.Combine(Root, "Font");
    public static string CursorDir => Path.Combine(Root, "Cursor");
    public static string AvatarDir => Path.Combine(Root, "Avatars");
    public static string WebView => Path.Combine(Root, "WebView");
    public static string WebLogin => Path.Combine(Root, "WebLogin");
    public static string AccountsFile => Path.Combine(Root, "accounts.json");
    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string FlagsFile => Path.Combine(Root, "fastflags.json");
    public static string LoginBackup => Path.Combine(Root, "login-backup.dat");
    public static string LoginBackupNone => Path.Combine(Root, "login-backup.none");
    public static string CookieFile => Path.Combine(RobloxRoot, "LocalStorage", "RobloxCookies.dat");
    public static string Logs => Path.Combine(RobloxRoot, "logs");

    /// <summary>先写临时文件再替换，避免写到一半断电损坏。</summary>
    public static void AtomicWrite(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, true);
    }
}

public class KnownVersion
{
    public string Hash { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>发布时间（UTC），没查到是 null。</summary>
    public DateTime? Released { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public string Id => Hash.Replace("version-", "");
}

public class Settings
{
    /// <summary>选中的版本目录；空 = 自动用最新的。</summary>
    public string ActiveDir { get; set; } = "";
    public string LastGame { get; set; } = "";
    public bool Protocol { get; set; }
    /// <summary>掉线后自动重进。</summary>
    public bool AutoRejoin { get; set; }
    /// <summary>内存占用超过 CleanPercent 就自动清理。</summary>
    public bool AutoClean { get; set; }
    public int CleanPercent { get; set; } = 80;
    /// <summary>有新版极光时自动下载换上。</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>接管网页启动前，系统里原来的值（null 表示原来没有）。</summary>
    public Dictionary<string, string?> OldProtocol { get; set; } = new();
    /// <summary>见过的版本编号。Roblox 不再公开旧编号，所以极光自己记下来，方便以后降级。</summary>
    public List<KnownVersion> Known { get; set; } = new();

    /// <summary>启动前写进 Roblox 的画质（0 自动，1~10 手动）和最高帧率；-1 = 不改（画质 10，最高帧率 240）。</summary>
    public int Quality { get; set; } = GameSettings.Keep;
    public int Fps { get; set; } = GameSettings.Keep;
    /// <summary>字体：空 = 原来的，否则是 FontChoice.Key。FontCustom 记住导入过的那个，换成别的以后还能换回来。</summary>
    public string Font { get; set; } = "";
    public string FontCustom { get; set; } = "";
    /// <summary>鼠标指针：空 = 原来的，custom = 自己选的图，其它是内置图案的名字。</summary>
    public string Cursor { get; set; } = "";
    /// <summary>指针大小的百分比，100 = 原图大小。</summary>
    public int CursorPercent { get; set; } = 100;
    /// <summary>自己选的图：点击位置在正中间，还是在最上面的尖。</summary>
    public bool CursorCenter { get; set; }
    /// <summary>窗口启动后实时写入 FastFlag。关掉后只在启动时写 JSON，不再实时注入。</summary>
    public bool LiveInject { get; set; } = true;
    /// <summary>阻止 Roblox 往截图目录（图片\Roblox）写新文件。不删除已有截图，关掉就恢复。</summary>
    public bool BlockScreenshots { get; set; }
    /// <summary>阻止 Roblox 往录像目录（视频\Roblox）写新文件。不删除已有录像，关掉就恢复。</summary>
    public bool BlockVideos { get; set; }
    /// <summary>截图目录原来不存在，是打开阻止时建的。</summary>
    public bool BlockScreenshotsCreated { get; set; }
    /// <summary>录像目录原来不存在，是打开阻止时建的。</summary>
    public bool BlockVideosCreated { get; set; }
    public static Settings Load()
    {
        try { if (File.Exists(Paths.SettingsFile)) return JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(Paths.SettingsFile)) ?? new(); } catch { }
        return new();
    }
    public void Save() => Paths.AtomicWrite(Paths.SettingsFile, JsonSerializer.SerializeToUtf8Bytes(this));
    /// <summary>official=true 表示来自 Roblox 官方接口，以它为准。</summary>
    public void Remember(string hash, string version, bool official = false)
    {
        var k = Known.FirstOrDefault(x => x.Hash == hash);
        if (k == null) Known.Add(new KnownVersion { Hash = hash, Version = version });
        else if (k.Version == "" || official) k.Version = version;
    }
}

public record RobloxWindow(int Pid, string Path, string Title, bool HasWindow, DateTime Start, long Memory);

public static class RobloxProcesses
{
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint a, bool i, int p);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int f, StringBuilder s, ref int n);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int c);

    /// <summary>
    /// 窗口是从哪个路径启动的。要用 MainModule：QueryFullProcessImageName 会把联接目录还原成真实目录，
    /// 这样所有槽位看起来都一样，分不清哪个在用。
    /// </summary>
    public static string LaunchPath(Process p)
    {
        try { if (p.MainModule?.FileName is { Length: > 0 } f) return f; } catch { }
        return RealPath(p.Id);
    }
    static string RealPath(int pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return "";
        try { var sb = new StringBuilder(1024); int n = sb.Capacity; return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : ""; }
        finally { CloseHandle(h); }
    }

    public static List<RobloxWindow> List()
    {
        var r = new List<RobloxWindow>();
        if (Paths.Testing) return r; // 测试时看不见真实窗口
        foreach (var p in Process.GetProcessesByName("RobloxPlayerBeta"))
            using (p)
                try { r.Add(new(p.Id, LaunchPath(p), p.MainWindowTitle, p.MainWindowHandle != IntPtr.Zero, p.StartTime, p.WorkingSet64)); } catch { }
        return r.OrderBy(x => x.Start).ToList();
    }

    /// <summary>只结束指定的进程；核对启动时间，防止编号被别的程序复用。</summary>
    public static void Kill(int pid, DateTime start)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.ProcessName == "RobloxPlayerBeta" && p.StartTime == start) { p.Kill(); p.WaitForExit(3000); }
        }
        catch { }
    }

    public static void Focus(int pid)
    {
        try { using var p = Process.GetProcessById(pid); ShowWindow(p.MainWindowHandle, 9); SetForegroundWindow(p.MainWindowHandle); } catch { }
    }
}

/// <summary>
/// 占住 ROBLOX_singletonEvent 这个名字：Roblox 创建同名 Event 会失败，于是跳过“让旧窗口退出”这一步。
/// 如果它已经是 Mutex，说明别的多开程序占着，效果相同；如果是 Event，说明 Roblox 先启动了。
/// </summary>
public static class MultiLock
{
    static Mutex? held;
    public static string Name { get; set; } = "ROBLOX_singletonEvent";
    public static bool Active => held != null;
    public static bool Acquire()
    {
        if (held != null) return true;
        try { held = new Mutex(false, Name); return true; }
        catch { return false; }
    }
    public static void Release() { held?.Dispose(); held = null; }
}
