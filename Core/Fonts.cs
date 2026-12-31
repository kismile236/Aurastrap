using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace Podstrap.Core;

/// <summary>一种字体。Key 存在设置里；File 是字体文件。</summary>
public record FontChoice(string Key, string Name, string File);

/// <summary>可以选的字体，以及导入和预览。</summary>
public static class FontDesign
{
    public const string Custom = "custom:"; // 后面跟着自己存的文件夹名
    static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
    static readonly (string file, string name)[] Known = { ("msyh.ttc", "微软雅黑"), ("msyhbd.ttc", "雅黑粗体"), ("simhei.ttf", "黑体"), ("simkai.ttf", "楷体"), ("simfang.ttf", "仿宋"), ("simsun.ttc", "宋体") };

    /// <summary>电脑里现成的字体。没装的不列出来。</summary>
    public static List<FontChoice> BuiltIn() => Known.Select(k => new FontChoice(k.file, k.name, Path.Combine(Windows, k.file))).Where(k => File.Exists(k.File)).ToList();

    /// <summary>按设置找字体；空或者找不到时返回 null，也就是用原来的。</summary>
    public static FontChoice? Find(string key)
    {
        if (!key.StartsWith(Custom)) return BuiltIn().FirstOrDefault(f => f.Key == key);
        var file = Path.Combine(Paths.FontDir, Path.GetFileName(key[Custom.Length..]), FontFile);
        return File.Exists(file) ? new(key, "自己的字体", file) : null;
    }

    /// <summary>导入字体文件，存一份自己的。返回设置里要存的 Key。</summary>
    public static string Import(string file)
    {
        if (new FileInfo(file).Length > 80 << 20) throw new InvalidDataException("字体文件太大了，请选 80 MB 以内的。");
        var data = Single(File.ReadAllBytes(file));
        // 每个字体单独一个文件夹：WPF 会记住文件夹里第一次看到的字体，后来放进去的它打不开（实测）
        var name = "custom-" + Convert.ToHexString(SHA256.HashData(data))[..12];
        var home = Path.Combine(Paths.FontDir, name);
        var target = Path.Combine(home, FontFile);
        if (!File.Exists(target)) Paths.AtomicWrite(target, data);
        try { _ = Open(target).GlyphCount; }
        catch (Exception e) when (e is not OutOfMemoryException) { Drop(home); throw new InvalidDataException("这个字体文件打不开，请换一个 TTF 或 OTF 字体。"); }
        foreach (var old in Directory.GetDirectories(Paths.FontDir, "custom-*")) if (old != home) Drop(old); // 还在用的删不掉，下次再删
        return Custom + name;
    }

    const string FontFile = "font.ttf";
    static void Drop(string dir) { try { File.Delete(Path.Combine(dir, FontFile)); Directory.Delete(dir); } catch { } }
    static GlyphTypeface Open(string file) => new(new Uri(file));

    /// <summary>有没有常用的中文字。没有的话，中文要继续用 Roblox 自己的备用字体，不然会变成方块。</summary>
    public static bool HasChinese(string file)
    {
        try { var map = Open(file).CharacterToGlyphMap; return "的一是中国你我人在有游戏设置".All(c => map.ContainsKey(c)); }
        catch { return false; }
    }

    /// <summary>
    /// 一个 .ttc 里装着好几种字体，不确定 Roblox 认不认，所以只取出第一种，变成普通的字体文件。
    /// 本来就是单个字体的，原样返回。
    /// </summary>
    public static byte[] Single(byte[] d)
    {
        InvalidDataException Bad() => new("这不是能用的字体文件，请选 TTF、OTF 或 TTC。");
        uint U32(int at) => at >= 0 && at + 4 <= d.Length ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at)) : throw Bad();
        var magic = U32(0);
        if (magic is 0x00010000 or 0x4F54544F) return d; // TTF、OTF
        if (magic != 0x74746366) throw Bad();            // ttcf
        var at = checked((int)Math.Min(U32(12), int.MaxValue - 16));
        int n = (int)(U32(at + 4) >> 16);
        if (n is 0 or > 200) throw Bad();
        var tables = Enumerable.Range(0, n).Select(i => at + 12 + i * 16).Select(p => (tag: U32(p), sum: U32(p + 4), off: U32(p + 8), len: U32(p + 12))).ToList();
        if (tables.Any(t => (long)t.off + t.len > d.Length)) throw Bad();
        using var o = new MemoryStream();
        void Put(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); o.Write(b); }
        o.Write(d, at, 12);
        var pos = (uint)(12 + n * 16);
        foreach (var t in tables) { Put(t.tag); Put(t.sum); Put(pos); Put(t.len); pos += (t.len + 3) & ~3u; }
        foreach (var t in tables) { o.Write(d, (int)t.off, (int)t.len); while (o.Length % 4 != 0) o.WriteByte(0); }
        return o.ToArray();
    }

    /// <summary>界面上的小图：有中文就画“永”，没有就画“Aa”。file 为 null 时用界面自己的字体。</summary>
    public static ImageSource? Preview(string? file, string? text = null, double size = 30, int w = 36, int h = 36)
    {
        try
        {
            var tf = file == null ? null : Open(file);
            if (tf == null && !new Typeface("Microsoft YaHei UI").TryGetGlyphTypeface(out tf)) return null;
            var chinese = tf!.CharacterToGlyphMap.ContainsKey('永');
            text ??= chinese ? "永" : "Aa";
            var all = new GeometryGroup { FillRule = FillRule.Nonzero };
            double x = 0;
            foreach (var c in text)
            {
                if (!tf.CharacterToGlyphMap.TryGetValue(c, out var g)) continue;
                var one = tf.GetGlyphOutline(g, size, size).Clone();
                one.Transform = new TranslateTransform(x, 0);
                all.Children.Add(one);
                x += tf.AdvanceWidths[g] * size;
            }
            if (all.Bounds.IsEmpty) return null;
            var k = Math.Min(1, Math.Min((w - 2) / all.Bounds.Width, (h - 2) / all.Bounds.Height));
            var v = new DrawingVisual();
            using (var d = v.RenderOpen())
            {
                d.PushTransform(new MatrixTransform(k, 0, 0, k, w / 2.0 - (all.Bounds.X + all.Bounds.Width / 2) * k, h / 2.0 - (all.Bounds.Y + all.Bounds.Height / 2) * k));
                d.DrawGeometry(Brushes.White, null, all);
                d.Pop();
            }
            var r = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            r.Render(v);
            r.Freeze();
            return r;
        }
        catch { return null; }
    }
}

/// <summary>
/// 改字体：把字体放进 content/fonts，再让每个字体清单（families/*.json）里的所有字重都指向它。
/// 原来的字体文件不动，只备份和改清单，所以很容易还原。
/// </summary>
public static class FontFiles
{
    const string Prefix = "AurastrapFont-";
    static readonly object gate = new();
    static string Folder(string dir) => Path.Combine(dir, "content", "fonts");
    static string Families(string dir) => Path.Combine(Folder(dir), "families");
    static string Backup(string dir) => Path.Combine(Paths.FontDir, "Backup", Launcher.DirId(dir));

    /// <summary>font 为 null 表示换回原来的。成功返回 null，否则返回给用户看的原因。</summary>
    public static string? Apply(string dir, string? font)
    {
        lock (gate)
            try
            {
                if (font == null)
                {
                    if (!Directory.Exists(Backup(dir))) return null;
                    GameFiles.Restore(Families(dir), Backup(dir));
                    Clean(dir, "");
                    return null;
                }
                if (!Directory.Exists(Families(dir))) return "这个版本里没找到字体清单";
                if (!File.Exists(font)) return "字体文件不见了，请重新选";
                var data = FontDesign.Single(File.ReadAllBytes(font));
                var name = Prefix + Convert.ToHexString(SHA256.HashData(data))[..12] + ".ttf"; // 内容不同名字就不同，不会覆盖正在用的
                var target = Path.Combine(Folder(dir), name);
                if (!File.Exists(target) || new FileInfo(target).Length != data.Length) Paths.AtomicWrite(target, data);
                var chinese = FontDesign.HasChinese(font);
                GameFiles.Replace(Families(dir), Backup(dir), Directory.GetFiles(Families(dir), "*.json").Select(f => Path.GetFileName(f)!).ToList(),
                    (file, old) => !chinese && file.Contains("Fallback", StringComparison.OrdinalIgnoreCase) ? null : Point(old, "rbxasset://fonts/" + name));
                Clean(dir, name);
                return null;
            }
            catch (InvalidDataException e) { return e.Message.TrimEnd('。'); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "字体写不进去，可能正被 Roblox 占用"; }
    }

    /// <summary>只换 assetId，清单里别的内容一个字也不变。</summary>
    static byte[]? Point(byte[] json, string asset)
    {
        var old = Encoding.Latin1.GetString(json);
        var now = Regex.Replace(old, @"(""assetId""\s*:\s*"")[^""]*("")", m => m.Groups[1].Value + asset + m.Groups[2].Value);
        return now == old ? null : Encoding.Latin1.GetBytes(now);
    }

    /// <summary>删掉以前放进去的字体。正在用的删不掉，下次再删。</summary>
    static void Clean(string dir, string keep)
    {
        foreach (var f in Directory.GetFiles(Folder(dir), Prefix + "*.ttf"))
            if (Path.GetFileName(f) != keep) try { File.Delete(f); } catch { }
    }

    /// <summary>所有改过的版本都换回原来的。返回有没有全部成功。</summary>
    public static bool RestoreAll() => VersionStore.Installed().Select(v => Apply(v.Dir, null)).ToList().All(x => x == null);
}
