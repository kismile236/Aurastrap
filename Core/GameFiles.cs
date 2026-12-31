using System.IO;
using System.Security.Cryptography;
using System.Text;
namespace Podstrap.Core;

/// <summary>
/// 换掉某个版本里的几个文件，可以是极光、官方或 Bloxstrap 的版本。
/// 改之前先备份原文件，并记下自己写过的每份内容：文件被别的程序改过时，能认出那不是自己写的。
/// </summary>
public static class GameFiles
{
    static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b));

    /// <summary>
    /// make 拿到原来的内容，返回要换成的内容；返回 null 表示这个文件保持原样。
    /// 写不进去时抛 IOException 或 UnauthorizedAccessException，已经改好的不受影响，再调一次会接着做。
    /// </summary>
    public static void Replace(string folder, string backup, IEnumerable<string> names, Func<string, byte[], byte[]?> make)
    {
        foreach (var name in names)
        {
            string file = Path.Combine(folder, name), orig = Path.Combine(backup, name), mine = orig + ".mine";
            if (!File.Exists(file)) continue;
            var now = File.ReadAllBytes(file);
            var ours = File.Exists(orig) && File.Exists(mine) && File.ReadAllLines(mine).Contains(Hash(now));
            var source = ours ? File.ReadAllBytes(orig) : now;
            var want = make(name, source);
            if (want == null)
            {
                if (ours) Paths.AtomicWrite(file, source); // 别的程序后来改过的就不动
                continue;
            }
            if (now.AsSpan().SequenceEqual(want)) continue;
            if (!ours) { Paths.AtomicWrite(orig, now); File.Delete(mine); }
            File.AppendAllLines(mine, [Hash(want)], Encoding.ASCII); // 先记后写，中途断电也认得出来
            Paths.AtomicWrite(file, want);
        }
    }

    /// <summary>全部换回原来的，然后删掉备份。</summary>
    public static void Restore(string folder, string backup)
    {
        if (!Directory.Exists(backup)) return;
        Replace(folder, backup, Directory.GetFiles(backup).Where(f => !f.EndsWith(".mine") && !f.EndsWith(".tmp")).Select(f => Path.GetFileName(f)!).ToList(), (_, _) => null);
        Directory.Delete(backup, true);
    }
}
