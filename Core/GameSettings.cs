using System.IO;
using System.Text;
using System.Text.RegularExpressions;
namespace Podstrap.Core;

/// <summary>
/// 改 Roblox 自己的设置文件，和在游戏菜单里改是同一个地方。
/// 游戏菜单加载时读 SavedQualityLevel（0 = 自动，1~10 = 手动那 10 格）和 FramerateCap，所以要在启动前写好。
/// </summary>
public static class GameSettings
{
    public const int Keep = -1; // 不改：画质 10，最高帧率 240
    public const int DefaultQuality = 10;
    public const int DefaultFps = 240;
    /// <summary>游戏菜单里有 60~240；30 和 999 菜单里没有，但文件里可以写。</summary>
    public static readonly int[] FpsChoices = { 30, 60, 120, 144, 240, 999 };
    static readonly object gate = new();

    /// <summary>文件名里的数字以后可能会变，用最大的那个；不碰 Studio 的。</summary>
    public static string? FindFile() => !Directory.Exists(Paths.RobloxRoot) ? null : Directory.GetFiles(Paths.RobloxRoot, "GlobalBasicSettings_*.xml")
        .Select(f => (f, m: Regex.Match(Path.GetFileName(f), @"^GlobalBasicSettings_(\d{1,6})\.xml$"))).Where(x => x.m.Success)
        .OrderByDescending(x => int.Parse(x.m.Groups[1].Value)).Select(x => x.f).FirstOrDefault();

    /// <summary>写入画质和帧率。成功返回 null，不成功返回给用户看的原因。</summary>
    public static string? Apply(int quality, int fps)
    {
        if (quality == Keep) quality = DefaultQuality;
        if (fps == Keep) fps = DefaultFps;
        var want = new List<(string name, int value)>();
        if (quality is >= 0 and <= 10) want.Add(("SavedQualityLevel", quality));
        if (FpsChoices.Contains(fps)) want.Add(("FramerateCap", fps));
        if (want.Count == 0) return null;
        lock (gate)
            try
            {
                if (FindFile() is not { } file) return "还没有 Roblox 的设置文件，先进一次游戏再试";
                var old = File.ReadAllText(file, Encoding.Latin1); // 按字节原样读写，别的内容一个字也不变
                var text = old;
                foreach (var (name, value) in want)
                {
                    var re = new Regex($@"(<(int|token) name=""{name}"">)\s*-?\d+\s*(</\2>)");
                    if (re.Matches(text).Count != 1) return "Roblox 的设置文件格式变了";
                    text = re.Replace(text, m => m.Groups[1].Value + value + m.Groups[3].Value);
                }
                if (text != old) Write(file, text);
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "Roblox 的设置文件写不进去"; }
    }

    static void Write(string file, string text)
    {
        var backup = Path.Combine(Paths.Root, Path.GetFileName(file) + ".bak");
        if (!File.Exists(backup)) { Directory.CreateDirectory(Paths.Root); File.Copy(file, backup); File.SetAttributes(backup, FileAttributes.Normal); }
        var attr = File.GetAttributes(file);
        var tmp = file + ".aurora.tmp";
        try
        {
            File.WriteAllText(tmp, text, Encoding.Latin1);
            if (attr.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, attr & ~FileAttributes.ReadOnly);
            for (int i = 0; ; i++)
                try { File.Move(tmp, file, true); break; }
                catch (Exception e) when (i < 5 && (e is IOException or UnauthorizedAccessException)) { Thread.Sleep(100); } // Roblox 可能正好在读
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
            File.SetAttributes(file, attr); // 原来是只读的，改完还是只读
        }
    }
}
