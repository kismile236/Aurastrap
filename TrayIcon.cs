using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Podstrap;

/// <summary>系统托盘图标：缩小到托盘时显示，双击或菜单“显示极光”恢复窗口，菜单“退出”走正常关闭。</summary>
sealed class TrayIcon : IDisposable
{
    const int NIM_ADD = 0, NIM_DELETE = 2;
    const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    const int WM_TRAY = 0x8000 + 42;
    const int WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;
    const uint TPM_RETURNCMD = 0x0100, TPM_RIGHTBUTTON = 0x0002;
    const uint MF_STRING = 0;
    const int CmdShow = 1, CmdExit = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr ExtractIcon(IntPtr inst, string file, int index);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] static extern IntPtr LoadIcon(IntPtr inst, IntPtr name);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string text);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string name);

    readonly Window window;
    readonly Action show, exit;
    readonly int taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    HwndSource? source;
    IntPtr icon;
    bool added, visible, disposed;

    public TrayIcon(Window window, Action show, Action exit)
    {
        this.window = window;
        this.show = show;
        this.exit = exit;
    }

    public bool Visible
    {
        get => visible;
        set
        {
            if (disposed || value == visible) return;
            visible = value;
            if (value) Add(); else Remove();
        }
    }

    /// <summary>窗口句柄可能因为 ShowInTaskbar 改变而重建，所以每次显示时重新挂钩。</summary>
    void Attach()
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        var s = HwndSource.FromHwnd(hwnd);
        if (s == null || s == source) return;
        source?.RemoveHook(Hook);
        source = s;
        source.AddHook(Hook);
    }

    void Add()
    {
        Attach();
        if (source == null) return;
        if (icon == IntPtr.Zero)
        {
            try { icon = ExtractIcon(IntPtr.Zero, Environment.ProcessPath!, 0); } catch { }
            if (icon == IntPtr.Zero || icon == new IntPtr(1)) icon = LoadIcon(IntPtr.Zero, new IntPtr(32512));
        }
        var data = Data();
        added = Shell_NotifyIcon(NIM_ADD, ref data);
    }

    void Remove()
    {
        if (!added) return;
        var data = Data();
        Shell_NotifyIcon(NIM_DELETE, ref data);
        added = false;
    }

    NOTIFYICONDATA Data() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = source?.Handle ?? IntPtr.Zero,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAY,
        hIcon = icon,
        szTip = "极光 Aurastrap",
        szInfo = "",
        szInfoTitle = "",
    };

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == taskbarCreated && visible) { added = false; Add(); return IntPtr.Zero; }
        if (msg != WM_TRAY) return IntPtr.Zero;
        switch (lParam.ToInt32() & 0xFFFF)
        {
            case WM_LBUTTONDBLCLK: show(); break;
            case WM_RBUTTONUP:
            case WM_CONTEXTMENU: Menu(hwnd); break;
        }
        return IntPtr.Zero;
    }

    void Menu(IntPtr hwnd)
    {
        var menu = CreatePopupMenu();
        try
        {
            AppendMenu(menu, MF_STRING, new UIntPtr(CmdShow), "显示极光");
            AppendMenu(menu, MF_STRING, new UIntPtr(CmdExit), "退出");
            GetCursorPos(out var p);
            SetForegroundWindow(hwnd); // 不然点别处时菜单不会消失
            int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, p.X, p.Y, 0, hwnd, IntPtr.Zero);
            PostMessage(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            if (cmd == CmdShow) show();
            else if (cmd == CmdExit) exit();
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (disposed) return;
        Remove();
        disposed = true;
        source?.RemoveHook(Hook);
        source = null;
        if (icon != IntPtr.Zero && icon != LoadIcon(IntPtr.Zero, new IntPtr(32512))) DestroyIcon(icon);
        icon = IntPtr.Zero;
    }
}
