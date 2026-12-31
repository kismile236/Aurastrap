using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Podstrap.Core;
namespace Podstrap;

static class Pal
{
    public static readonly Brush Good = B("#4ADE9A"), Bad = B("#FF6B81"), Dim = B("#8C97AE"), Accent = B("#3DDCC4"), Line = B("#222B3D"), Card = B("#1A2232");
    static readonly string[] Tiles = { "#7BE3D0", "#A99BFF", "#8CC8FF", "#F7B7D2", "#F5D48A", "#9EE59B", "#C5A3FF", "#7FD6F2" };
    public static Brush B(string s) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(s)); b.Freeze(); return b; }
    public static Brush Tile(long id) => B(Tiles[(int)(Math.Abs(id) % Tiles.Length)]);
}

public class AccVm(Account a) : INotifyPropertyChanged
{
    public Account A { get; } = a;
    public string Title => A.Note != "" ? A.Note : A.Name;
    public string Sub => A.Note != "" ? $"@{A.Name}" : A.DisplayName;
    /// <summary>Roblox 头像；还没下载到时是 null，先显示名字的第一个字母。</summary>
    public Brush? Face { get; private set; }
    public void LoadFace()
    {
        if (Avatars.Cached(A.Id) is not { } img) return;
        var b = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
        b.Freeze();
        Face = b;
        Raise(nameof(Face));
        Raise(nameof(Initial));
    }
    public string Initial => Face != null ? "" : A.Name.Length > 0 ? A.Name[..1].ToUpperInvariant() : "?";
    public Brush Color => Pal.Tile(A.Id);

    bool selected;
    public bool Selected { get => selected; set { selected = value; Raise(nameof(Selected)); SelectionChanged?.Invoke(); } }
    public Action? SelectionChanged;

    /// <summary>null = 还在检查；true = 能用；false = 失效</summary>
    public bool? Valid;
    public bool NetError, Running;
    public string StateText => Running ? "正在运行" : Valid == true ? "可以用" : Valid == false ? "请重新登录" : NetError ? "网络不通，没查到" : "正在检查…";
    public Brush StateColor => Running ? Pal.Accent : Valid == true ? Pal.Good : Valid == false ? Pal.Bad : Pal.Dim;

    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise(string n) => PropertyChanged?.Invoke(this, new(n));
    public void Refresh() { foreach (var n in new[] { nameof(Title), nameof(Sub), nameof(StateText), nameof(StateColor) }) Raise(n); }
}

public class VerVm(RobloxVersion v, bool active, string latestHash, bool mixed, DateTime? released = null)
{
    public RobloxVersion V { get; } = v;
    public string Title => V.Id;
    public string Number => V.Version;
    public string Date => KnownVm.Day(released) is { } d ? $"{d} 发布" : "";
    public Visibility HasDate => released == null ? Visibility.Collapsed : Visibility.Visible;
    public string Source => V.Source;
    public string Tag => mixed ? "新旧文件混装，不能用" : latestHash == "" ? "" : V.Hash == latestHash ? "最新" : "旧版";
    public Brush TagColor => mixed ? Pal.Bad : V.Hash == latestHash ? Pal.Good : Pal.Dim;
    public string UseText => active ? "使用中" : "使用";
    public bool CanUse => !active && !mixed;
    public Brush Edge => active ? Pal.Accent : Pal.Line;
    public Visibility DeleteVisible => V.Managed && !active ? Visibility.Visible : Visibility.Collapsed;
}

public class KnownVm(KnownVersion k)
{
    public KnownVersion K { get; } = k;
    public string Label => K.Id;
    public string Date => Day(K.Released) ?? "";
    public Visibility HasDate => K.Released == null ? Visibility.Collapsed : Visibility.Visible;
    public static string? Day(DateTime? utc) => utc is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd") : null;
}

public class WinVm(RobloxWindow w, string who, AccVm? acc = null, int rejoins = 0)
{
    public RobloxWindow W { get; } = w;
    public bool HasWindow => W.HasWindow;
    public string Title => who;
    public string Sub => $"{W.Start:HH:mm} 打开  ·  {W.Memory >> 20} MB" + (W.HasWindow ? "" : "  ·  后台") + (rejoins > 0 ? $"  ·  重进过 {rejoins} 次" : "");
    public Brush? Face => acc?.Face;
    public Brush Color => acc?.Face != null ? acc.Color : Pal.Card;
    public Visibility NoFace => acc?.Face != null ? Visibility.Collapsed : Visibility.Visible;
}
