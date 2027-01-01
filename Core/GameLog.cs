using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
namespace Podstrap.Core;

/// <summary>
/// 跟着看一个窗口的 Roblox 日志，判断它是不是掉线了。
/// 换服（传送）和自己退出也会断开连接，要分清楚：
/// - 每进一个服务器有一条 Joining，每离开一个有一条 Time to disconnect，换服时两者一样多，新的 Joining 会马上跟上；
/// - 自己退出时，断开之前会先出现 leaveUGCGameInternal 或 shutDown。
/// 所以：连接都断了、不是自己退出、过了一会儿也没进新服务器，才算掉线。
/// </summary>
public class GameLog
{
    /// <summary>断开后等这么久，没有进新服务器才算掉线。</summary>
    public const int WaitSeconds = 15;
    /// <summary>刚换到新服务器时，旧服务器的断开记录可能晚到几秒（实测最多 3.7 秒），这段时间里的不算。</summary>
    const int LateSeconds = 10;

    int joins, ends;
    bool left;
    DateTime joinAt, dropAt;

    /// <summary>这次玩的游戏（最先进的那个地图；传送后的子地图不能直接进）。</summary>
    public string? Place { get; private set; }
    /// <summary>在这个窗口里换过游戏，不再是打开时选的那个。</summary>
    public bool Moved { get; private set; }
    int games;
    /// <summary>掉线原因的编号，0 = 日志里没写。</summary>
    public int Code { get; private set; }
    bool otherDevice;
    /// <summary>自己退出或关掉窗口（日志里出现 leaveUGCGameInternal / shutDown）。</summary>
    public bool Left => left;
    /// <summary>同一个号在别处进了游戏。这时重进会把那边踢掉，所以不能自动重进。</summary>
    public bool OtherDevice => otherDevice || Code is 264 or 273;
    /// <summary>掉线前在服务器里待了多久。</summary>
    public TimeSpan Played => dropAt == default || joinAt == default ? default : dropAt - joinAt;
    public bool Dropped(DateTime utcNow) => dropAt != default && (utcNow - dropAt).TotalSeconds >= WaitSeconds;

    static readonly Regex Joining = new(@"! Joining game '[^']*' place (\d+)", RegexOptions.Compiled);
    static readonly Regex WithCode = new(@"\[FLog::Network\] (?:Sending disconnect with reason|Disconnect reason received|Disconnection Notification\. Reason): (-?\d+)", RegexOptions.Compiled);
    static readonly Regex WithText = new(@"\[FLog::Network\] (?:Lost connection with reason :|Client has been disconnected with reason:|Connection lost:|Lost connection to .*ID_CONNECTION_LOST)(.*)", RegexOptions.Compiled);

    public void Feed(string line, DateTime utcNow)
    {
        if (!line.Contains("[FLog::")) return;
        var comma = line.IndexOf(',');
        var at = comma > 0 && DateTime.TryParse(line.AsSpan(0, comma), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : utcNow;

        if (line.Contains("launchUGCGameInternal")) { games++; Moved = games > 1; Place = null; joins = ends = 0; left = false; Reset(); return; }
        if (Joining.Match(line) is { Success: true } j)
        {
            joins++;
            Place ??= j.Groups[1].Value;
            joinAt = at;
            left = false;
            Reset();
            return;
        }
        if (line.Contains("leaveUGCGameInternal") || line.Contains("[FLog::SingleSurfaceApp] shutDown:")) { left = true; Reset(); return; }
        if (joins == 0 || left) return;

        if (line.Contains("[FLog::Network] Time to disconnect replication data:")) { if (++ends >= joins) Drop(at); return; }
        if (joins > 1 && (at - joinAt).TotalSeconds < LateSeconds) return;
        if (WithCode.Match(line) is { Success: true } c)
        {
            if (int.TryParse(c.Groups[1].Value, out var n) && n > 0) Code = n;
            Drop(at);
        }
        else if (WithText.Match(line) is { Success: true } x)
        {
            if (Regex.IsMatch(x.Groups[1].Value, "different device|another device|same account", RegexOptions.IgnoreCase)) otherDevice = true;
            Drop(at);
        }
    }
    void Drop(DateTime at) { if (dropAt == default) dropAt = at; }
    void Reset() { dropAt = default; Code = 0; otherDevice = false; }

    // ---- 从文件里接着往下读 ----
    readonly string slot = "";
    readonly DateTime start;
    string? file;
    long pos;
    readonly StringBuilder rest = new();

    public GameLog() { }
    /// <summary>slot = 窗口从哪个文件夹启动的。每个窗口都不一样，日志开头会写，用它认出哪份日志是哪个窗口的。</summary>
    public GameLog(string slot, DateTime start) { this.slot = slot.TrimEnd('\\') + "\\"; this.start = start; }

    static FileStream Open(string f) => new(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    string? Find()
    {
        foreach (var f in Launcher.LogFiles().Where(f => File.GetCreationTime(f) >= start.AddSeconds(-10)).OrderBy(File.GetCreationTime))
            try
            {
                using var fs = Open(f);
                var b = new byte[65536];
                var n = fs.ReadAtLeast(b, b.Length, false);
                if (Encoding.UTF8.GetString(b, 0, n).Contains(slot, StringComparison.OrdinalIgnoreCase)) return f;
            }
            catch (IOException) { }
        return null;
    }

    public void Update(DateTime utcNow)
    {
        try
        {
            if ((file ??= Find()) is not { } f) return;
            using var fs = Open(f);
            fs.Position = Math.Min(pos, fs.Length);
            using var sr = new StreamReader(fs, Encoding.UTF8, false);
            var buf = new char[65536];
            int n;
            while ((n = sr.Read(buf)) > 0) rest.Append(buf, 0, n);
            pos = fs.Position;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        var s = rest.ToString();
        var end = s.LastIndexOf('\n');
        if (end < 0) return;
        rest.Clear().Append(s, end + 1, s.Length - end - 1); // 最后一行可能还没写完，留到下次
        foreach (var l in s[..end].Split('\n')) Feed(l, utcNow);
    }

    /// <summary>重进哪里。优先用打开时选的游戏或私服；在窗口里换过游戏，就进后来那个。null = 不知道，只打开主页。</summary>
    public GameTarget? RejoinTarget(GameTarget? opened, GameTarget? box)
    {
        if (opened != null && !Moved || Place == null) return opened;
        return box?.PlaceId == Place ? box : new GameTarget { PlaceId = Place }; // 输入框里填的是同一个游戏时，可能带着私服
    }
}
