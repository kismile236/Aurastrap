using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace Podstrap.Core;

/// <summary>一种指针图案。Hot 是真正点下去的位置；Draw 在大约 100x100 的格子里画。</summary>
public record CursorArt(string Key, string Name, Point Hot, Size Box, Action<DrawingContext> Draw)
{
    /// <summary>图片做的指针有原图，缩小时单独处理，这样才清楚。</summary>
    public BitmapSource? Image { get; init; }
}

/// <summary>画指针图片。要在界面线程里用。</summary>
public static class CursorDesign
{
    public const string Custom = "custom";
    /// <summary>
    /// 画布至少 64（和原图一样），图案大就跟着变大。Roblox 文档：图多大指针就多大，最大 256，点击位置在图的正中间。
    /// </summary>
    public const int MinCanvas = 64;
    public const int MaxCanvas = 256;
    public const int MinPercent = 50, MaxPercent = 200;
    const int Usual = 24;    // Roblox 原来的箭头差不多这么高，现成图案的 100% 就用它
    const int BigImage = 64; // 比这还大的多半是照片或头像，不是做好的指针
    const int BigAs = 32;    // 大图的 100% 按这个大小算，和 Windows 的指针一样
    /// <summary>自己的图太大，没有按原图大小算 100%。</summary>
    public static bool TooBig(CursorArt a) => a.Image != null && Long(a) > BigImage;
    static double Long(CursorArt a) => Math.Max(a.Box.Width, a.Box.Height);
    /// <summary>缩放倍数。自己的图 100% 就是原图大小，一个像素也不变。</summary>
    static double Scale(CursorArt a, int percent)
    {
        var k = Math.Clamp(percent, MinPercent, MaxPercent) / 100.0;
        return a.Image == null ? k * Usual / Long(a) : TooBig(a) ? k * BigAs / Long(a) : k;
    }
    /// <summary>图案长边实际有多少像素。</summary>
    public static int Pixels(CursorArt a, int percent) => (int)Math.Round(Long(a) * Scale(a, percent));
    static string CustomFile => Path.Combine(Paths.CursorDir, "custom.png");

    static Brush B(string s) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(s)); b.Freeze(); return b; }
    static Brush Grad(string a, string b) { var g = new LinearGradientBrush((Color)ColorConverter.ConvertFromString(a), (Color)ColorConverter.ConvertFromString(b), 60); g.Freeze(); return g; }
    static CursorArt Arrow(string key, string name, Brush fill, string edge) => new(key, name, new(6, 2), new(76, 100), d =>
        d.DrawGeometry(fill, new Pen(B(edge), 7) { LineJoin = PenLineJoin.Round }, Geometry.Parse("M8,6 L8,80 L25,64 L37,92 L51,86 L39,59 L63,59 Z")));
    static void Outlined(DrawingContext d, Geometry g, string color, double w)
    {
        d.DrawGeometry(null, new Pen(B("#C0000000"), w + 9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
        d.DrawGeometry(null, new Pen(B(color), w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
    }
    static readonly Point Mid = new(50, 50);
    static readonly Size Full = new(100, 100);
    public static readonly CursorArt Original = Arrow("", "默认", Brushes.White, "#111111");
    public static readonly CursorArt[] BuiltIn =
    {
        Arrow("aurora", "极光", Grad("#3DDCC4", "#9884FF"), "#FFFFFF"),
        Arrow("black", "黑色", B("#15181F"), "#FFFFFF"),
        Arrow("pink", "粉色", B("#FF8FC0"), "#FFFFFF"),
        new("dot", "圆点", Mid, Full, d => { d.DrawEllipse(B("#C0000000"), null, Mid, 34, 34); d.DrawEllipse(Brushes.White, null, Mid, 25, 25); }),
        new("cross", "准星", Mid, Full, d => Outlined(d, Geometry.Parse("M50,10 L50,34 M50,66 L50,90 M10,50 L34,50 M66,50 L90,50"), "#3DFFB0", 9)),
        new("ring", "圆环", Mid, Full, d => { Outlined(d, new EllipseGeometry(Mid, 38, 38), "#FFFFFF", 8); d.DrawEllipse(B("#FF5B73"), null, Mid, 9, 9); }),
    };

    public static bool HasCustom => File.Exists(CustomFile);

    /// <summary>导入一张图：去掉四周的透明边，存一份自己的。原图以后删了也没关系。</summary>
    public static void Import(string file)
    {
        if (new FileInfo(file).Length > 20 << 20) throw new InvalidDataException("图片太大了，请选 20 MB 以内的。");
        BitmapSource src;
        try { using var s = File.OpenRead(file); src = BitmapDecoder.Create(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0]; }
        catch (Exception e) when (e is not (IOException or UnauthorizedAccessException)) { throw new InvalidDataException("这个文件打不开，请选 PNG、JPG、BMP 或 GIF 图片。"); }
        if (src.PixelWidth > 4096 || src.PixelHeight > 4096) throw new InvalidDataException("图片太大了，长和宽都要在 4096 以内。");
        var (px, w, h) = Raw(src);
        int l = w, t = h, r = -1, b = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (px[(y * w + x) * 4 + 3] > 40) { l = Math.Min(l, x); r = Math.Max(r, x); t = Math.Min(t, y); b = Math.Max(b, y); }
        if (r < 0) throw new InvalidDataException("这张图是全透明的，看不见。");
        BitmapSource cut = new CroppedBitmap(new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0), new Int32Rect(l, t, r - l + 1, b - t + 1));
        var k = 512.0 / Math.Max(cut.PixelWidth, cut.PixelHeight);
        if (k < 1)
            cut = Resize(cut, Math.Max(1, (int)Math.Round(cut.PixelWidth * k)), Math.Max(1, (int)Math.Round(cut.PixelHeight * k)));
        Paths.AtomicWrite(CustomFile, Png(cut));
    }

    /// <summary>自己导入的图。center=false 时，点击位置是图案最上面那个尖（箭头、手指都适用）。</summary>
    public static CursorArt? LoadCustom(bool center)
    {
        if (!HasCustom) return null;
        try
        {
            using var m = new MemoryStream(File.ReadAllBytes(CustomFile));
            var img = BitmapDecoder.Create(m, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var (px, w, h) = Raw(img);
            var hot = new Point(w / 2.0, h / 2.0);
            for (int y = 0; !center && y < h; y++)
            {
                var row = Enumerable.Range(0, w).Where(x => px[(y * w + x) * 4 + 3] > 128).ToList();
                if (row.Count == 0) continue;
                // 顶上是一整条平边（比如方图），就用左上角；否则用这个尖的中间
                hot = new Point(row.Count > w / 2 ? row[0] : row.Average() + 0.5, y);
                break;
            }
            return new(Custom, "自己的图", hot, new(w, h), d => d.DrawImage(img, new Rect(0, 0, w, h))) { Image = img };
        }
        catch { return null; }
    }

    /// <summary>画在 at 处（图案里 hot 这一点落在 at），按 k 缩放。图片按整像素摆放，不会再糊一次。</summary>
    static void Paint(DrawingContext d, CursorArt a, double k, Point hot, double at)
    {
        double x = at - hot.X * k, y = at - hot.Y * k;
        if (a.Image != null)
        {
            var img = Resize(a.Image, Math.Max(1, (int)Math.Round(a.Box.Width * k)), Math.Max(1, (int)Math.Round(a.Box.Height * k)));
            d.DrawImage(img, new Rect(Math.Round(x), Math.Round(y), img.PixelWidth, img.PixelHeight));
            return;
        }
        d.PushTransform(new MatrixTransform(k, 0, 0, k, x, y));
        a.Draw(d);
        d.Pop();
    }

    /// <summary>给 Roblox 用的图：点击位置正好在画布正中间。</summary>
    public static byte[] Render(CursorArt a, int percent)
    {
        var k = Scale(a, percent);
        var reach = Math.Max(Math.Max(a.Hot.X, a.Box.Width - a.Hot.X), Math.Max(a.Hot.Y, a.Box.Height - a.Hot.Y)) * k;
        if (reach > MaxCanvas / 2 - 1) { k *= (MaxCanvas / 2 - 1) / reach; reach = MaxCanvas / 2 - 1; }
        var canvas = Math.Max(MinCanvas, 2 * (int)Math.Ceiling(reach) + 2);
        return Png(Shot(canvas, canvas, d => Paint(d, a, k, a.Hot, canvas / 2)));
    }
    /// <summary>界面上的小图：图案长边 pixels，放在 box 大小的格子正中。</summary>
    public static ImageSource Preview(CursorArt a, int pixels, int box)
        => Shot(box, box, d => Paint(d, a, pixels / Long(a), new Point(a.Box.Width / 2, a.Box.Height / 2), box / 2.0));

    /// <summary>
    /// 缩放图片（Lanczos，先横后竖）。WPF 自带的缩放在缩小很多倍时会跳过大部分像素，细线会断，所以自己算。
    /// 用预乘透明度的颜色来算，透明边不会发黑发白。
    /// </summary>
    static BitmapSource Resize(BitmapSource src, int nw, int nh)
    {
        var p = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
        int w = p.PixelWidth, h = p.PixelHeight;
        var raw = new byte[w * h * 4];
        p.CopyPixels(raw, w * 4, 0);
        if (w == nw && h == nh) return BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, raw, w * 4);
        static (int from, double[] k)[] Weights(int n, int m)
        {
            double ratio = (double)n / m, wide = Math.Max(1, ratio), r = 3 * wide;
            double L(double x) { x = Math.Abs(x) * Math.PI; return x < 1e-9 ? 1 : x >= 3 * Math.PI ? 0 : 3 * Math.Sin(x) * Math.Sin(x / 3) / (x * x); }
            return Enumerable.Range(0, m).Select(i =>
            {
                var c = (i + 0.5) * ratio - 0.5;
                int a = Math.Max(0, (int)Math.Ceiling(c - r)), b = Math.Min(n - 1, (int)Math.Floor(c + r));
                var k = Enumerable.Range(a, b - a + 1).Select(j => L((j - c) / wide)).ToArray();
                var sum = k.Sum();
                return (a, k.Select(v => v / sum).ToArray());
            }).ToArray();
        }
        var wx = Weights(w, nw);
        var wy = Weights(h, nh);
        var mid = new double[nw * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < nw; x++)
                for (int c = 0; c < 4; c++)
                {
                    double v = 0;
                    for (int i = 0; i < wx[x].k.Length; i++) v += raw[(y * w + wx[x].from + i) * 4 + c] * wx[x].k[i];
                    mid[(y * nw + x) * 4 + c] = v;
                }
        var o = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
                for (int c = 3; c >= 0; c--)
                {
                    double v = 0;
                    for (int i = 0; i < wy[y].k.Length; i++) v += mid[((wy[y].from + i) * nw + x) * 4 + c] * wy[y].k[i];
                    var max = c == 3 ? 255 : o[(y * nw + x) * 4 + 3]; // 预乘的颜色不能超过透明度
                    o[(y * nw + x) * 4 + c] = (byte)Math.Clamp(Math.Round(v), 0, max);
                }
        var res = BitmapSource.Create(nw, nh, 96, 96, PixelFormats.Pbgra32, null, o, nw * 4);
        res.Freeze();
        return res;
    }

    static BitmapSource Shot(int w, int h, Action<DrawingContext> draw)
    {
        var v = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.NearestNeighbor); // 图片已经缩好，原样贴上去
        using (var d = v.RenderOpen()) draw(d);
        var r = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        r.Render(v);
        r.Freeze();
        return r;
    }
    static byte[] Png(BitmapSource s)
    {
        var e = new PngBitmapEncoder();
        e.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(s, PixelFormats.Bgra32, null, 0)));
        using var m = new MemoryStream();
        e.Save(m);
        return m.ToArray();
    }
    static (byte[] px, int w, int h) Raw(BitmapSource s)
    {
        var c = new FormatConvertedBitmap(s, PixelFormats.Bgra32, null, 0);
        var px = new byte[c.PixelWidth * c.PixelHeight * 4];
        c.CopyPixels(px, c.PixelWidth * 4, 0);
        return (px, c.PixelWidth, c.PixelHeight);
    }
}

/// <summary>把指针图片放进某个版本的文件夹。</summary>
public static class CursorFiles
{
    /// <summary>平时的箭头，和指到能点的东西时的小手。</summary>
    public static readonly string[] Names = { "ArrowFarCursor.png", "ArrowCursor.png" };
    static readonly object gate = new();
    static string Folder(string dir) => Path.Combine(dir, "content", "textures", "Cursors", "KeyboardMouse");
    static string Backup(string dir) => Path.Combine(Paths.CursorDir, "Backup", Launcher.DirId(dir));

    /// <summary>png 为 null 表示换回原来的。成功返回 null，否则返回给用户看的原因。</summary>
    public static string? Apply(string dir, byte[]? png)
    {
        lock (gate)
            try
            {
                if (png == null) { GameFiles.Restore(Folder(dir), Backup(dir)); return null; }
                if (Names.Any(n => !File.Exists(Path.Combine(Folder(dir), n)))) return "这个版本里没找到指针图片";
                GameFiles.Replace(Folder(dir), Backup(dir), Names, (_, _) => png);
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "指针图片写不进去，可能正被 Roblox 占用"; }
    }

    /// <summary>所有改过的版本都换回原来的。返回有没有全部成功。</summary>
    public static bool RestoreAll() => VersionStore.Installed().Select(v => Apply(v.Dir, null)).ToList().All(x => x == null);
}
