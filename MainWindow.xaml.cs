using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Podstrap.Core;
namespace Podstrap;

public partial class MainWindow : Window
{
    readonly Settings settings = Settings.Load();
    readonly ObservableCollection<AccVm> accounts = new();
    readonly Dictionary<int, Owned> owners = new(); // 从极光打开的窗口
    readonly FFlagLiveManager fflags = new();
    bool fflagUiQueued;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    List<RobloxWindow> windows = new();
    List<RobloxVersion> versions = new();
    string latestHash = "", latestVersion = "", winKey = "";
    bool busy, refreshing;
    CancellationTokenSource? download;

    public MainWindow()
    {
        InitializeComponent();
        fflags.Changed += FFlags_Changed;
        AccList.ItemsSource = HomeList.ItemsSource = accounts;
        GameBox.Text = settings.LastGame;
        BuildFlags();
        FlagsBox.Text = Launcher.ReadFlags();
        UpdateFFlagState();
        RejoinSwitch.IsChecked = settings.AutoRejoin;
        LiveInjectSwitch.IsChecked = settings.LiveInject;
        UpdateFFlagState();
        PageSet.IsVisibleChanged += (_, _) => ShowMemory();
        CleanSwitch.IsChecked = settings.AutoClean;
        Segments(CleanSeg, [60, 70, 80, 90], settings.CleanPercent, n => $"{n}%", n => settings.CleanPercent = n);
        ProtoSwitch.IsChecked = settings.Protocol;
        BlockShotSwitch.IsChecked = settings.BlockScreenshots;
        BlockVideoSwitch.IsChecked = settings.BlockVideos;
        ShowCaptureFolders();
        UpdateSwitch.IsChecked = settings.AutoUpdate;
        Segments(QualitySeg, Enumerable.Range(-1, 12), settings.Quality, n => n < 0 ? "不改" : n == 0 ? "自动" : $"{n}", n => settings.Quality = n, new Thickness(12, 7, 12, 7));
        Segments(FpsSeg, GameSettings.FpsChoices.Prepend(GameSettings.Keep), settings.Fps, n => n < 0 ? "不改" : $"{n}", n => settings.Fps = n);
        CursorSlider.Value = settings.CursorPercent = Math.Clamp(settings.CursorPercent, CursorDesign.MinPercent, CursorDesign.MaxPercent);
        CursorSlider.ValueChanged += CursorSize_Changed;
        Segments(CursorHotSeg, [0, 1], settings.CursorCenter ? 1 : 0, n => n == 0 ? "最上面的尖" : "正中间", n => { settings.CursorCenter = n == 1; ShowCursors(); });
        ShowCursors();
        ShowFonts();
        foreach (var a in AccountStore.Load()) AddVm(a);
        ShowEmpty();
        LoadVersions();
        UpdateSummary();
        timer.Tick += async (_, _) => { await RefreshAsync(); CleanTick(); await CheckDrops(); KeepCaptureFolders(); };
        Loaded += async (_, _) =>
        {
            MultiLock.Acquire();
            windows = await Task.Run(RobloxProcesses.List);
            try { LoginFile.Recover(windows.Count > 0); } catch (Exception e) { Toast("没能还原上次的登录：" + e.Message, true); }
            try { await Task.Run(() => CaptureFolders.Ensure(settings)); settings.Save(); } catch { }
            ShowCaptureFolders();
            await RefreshAsync();
            timer.Start();
            _ = CheckAccounts(accounts.ToList());
            _ = CheckLatest();
            _ = UpdateLoop();
            _ = UpdateFaces(accounts);
            if (settings.AutoClean && !await StartCleaner()) CleanSwitch.IsChecked = false; // 这次没给权限，下次打开再问
        };
    }

    // ================= 刷新 =================
    async Task RefreshAsync()
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
            MultiLock.Acquire();
            windows = await Task.Run(RobloxProcesses.List);
            // 进程没了先别从 owners 里删：CheckDrops 要靠它区分闪退和自己退出。
            foreach (var pid in owners.Keys.ToList())
                if (!windows.Any(w => w.Pid == pid && w.Start == owners[pid].Start)) fflags.Forget(pid);
            if (!busy && windows.Count == 0 && LoginFile.HasBackup)
                try { await Task.Run(LoginFile.Restore); } catch { } // 下一轮再试
            foreach (var a in accounts)
            {
                var run = owners.Any(kv => kv.Value.Acc == a && windows.Any(w => w.Pid == kv.Key && w.Start == kv.Value.Start));
                if (run != a.Running) { a.Running = run; a.Refresh(); }
            }
            LockDot.Fill = MultiLock.Active ? Pal.Good : Pal.Bad;
            LockText.Text = MultiLock.Active ? "多开已开启" : "多开没开启";
            LockSub.Text = MultiLock.Active ? $"{windows.Count} 个窗口" : "先关掉所有 Roblox";
            ShowVersion(NewerOnDisk());
            var key = string.Join("|", windows.Select(w => $"{w.Pid},{w.HasWindow},{OwnerOf(w)},{OwnedBy(w)?.Acc?.Face != null},{OwnedBy(w)?.Rejoins}"));
            if (key != winKey) { winKey = key; WinList.ItemsSource = windows.Select(w => new WinVm(w, OwnerOf(w), OwnedBy(w)?.Acc, OwnedBy(w)?.Rejoins ?? 0)).ToList(); }
            WinEmpty.Visibility = windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            KillAllBtn.IsEnabled = windows.Count > 0;
        }
        finally { refreshing = false; }
    }
    /// <summary>一排互斥的选项，点了就保存。</summary>
    void Segments(Panel host, IEnumerable<int> values, int now, Func<int, string> text, Action<int> pick, Thickness? pad = null)
    {
        foreach (var n in values)
        {
            var r = new RadioButton { Style = (Style)FindResource("Seg"), Content = text(n), IsChecked = n == now };
            if (pad != null) r.Padding = pad.Value;
            r.Checked += (_, _) => { pick(n); settings.Save(); };
            host.Children.Add(r);
        }
    }

    /// <summary>按设置改好画质、帧率、指针和字体再启动。改不了也照样启动，只是提醒一下。</summary>
    async Task<(int pid, DateTime start)> StartGame(RobloxVersion v, string arg, string? webview)
    {
        var (q, f) = (settings.Quality, settings.Fps);
        var (png, font) = (cursorPng, FontDesign.Find(settings.Font)?.File);
        gameSetError = await Task.Run(() =>
        {
            var bad = new List<string>();
            if (GameSettings.Apply(q, f) is { } a) bad.Add("画质和帧率没改成：" + a);
            if (CursorFiles.Apply(v.Dir, png) is { } b) bad.Add("鼠标指针没换成：" + b);
            if (FontFiles.Apply(v.Dir, font) is { } c) bad.Add("字体没换成：" + c);
            if (Launcher.ApplyFlags(v.Dir, v.Managed) is { } d) bad.Add("FastFlag 没写进去：" + d);
            return bad.Count == 0 ? null : string.Join("；", bad);
        });
        return await Task.Run(() => Launcher.Start(v, arg, webview));
    }
    string? gameSetError;
    void Started(string text) => Toast(gameSetError == null ? text : $"{text}。但{gameSetError}。", gameSetError != null);

    // ================= 字体 =================
    void ShowFonts()
    {
        var own = settings.FontCustom == "" ? null : FontDesign.Find(settings.FontCustom);
        var list = FontDesign.BuiltIn();
        if (own != null) list.Add(own);
        var now = list.FirstOrDefault(f => f.Key == settings.Font);
        FontTiles.Children.Clear();
        foreach (var f in list.Prepend(null))
        {
            var r = new RadioButton { Style = (Style)FindResource("Tile"), Content = f?.Name ?? "默认", Tag = FontDesign.Preview(f?.File, f == null ? "Aa" : null), IsChecked = f == now, Margin = new Thickness(0, 0, 10, 10) };
            r.Checked += (_, _) => PickFont(f?.Key ?? "");
            FontTiles.Children.Add(r);
        }
        if (own == null)
        {
            var add = new Button { Content = "选字体…", Margin = new Thickness(0, 0, 10, 10) };
            add.Click += PickFont_Click;
            FontTiles.Children.Add(add);
        }
        FontOptions.Visibility = now == null ? Visibility.Collapsed : Visibility.Visible;
        FontAgain.Visibility = now != null && now == own ? Visibility.Visible : Visibility.Collapsed;
        var chinese = now == null || FontDesign.HasChinese(now.File);
        FontReal.Source = now == null ? null : FontDesign.Preview(now.File, chinese ? "一起来玩游戏 Roblox 123" : "Hello Roblox 123", 24, 340, 40);
    }
    async void PickFont(string key)
    {
        settings.Font = key;
        settings.Save();
        ShowFonts();
        if (FontDesign.Find(key) is { } f && !FontDesign.HasChinese(f.File)) Toast("这个字体没有中文，中文会用原来的字体");
        if (key == "" && !await Task.Run(FontFiles.RestoreAll)) Toast("有的版本还没换回原来的字体，下次打开它时会再换。");
    }
    void PickFont_Click(object s, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = "选一个字体文件", Filter = "字体|*.ttf;*.otf;*.ttc" };
        if (d.ShowDialog(this) != true) return;
        try { settings.FontCustom = FontDesign.Import(d.FileName); PickFont(settings.FontCustom); }
        catch (Exception ex) { Toast(ex.Message, true); }
    }

    // ================= 鼠标指针 =================
    byte[]? cursorPng; // 要放进 Roblox 的图；null = 用原来的
    /// <summary>按现在的设置重画所有选项，并准备好要用的图。</summary>
    void ShowCursors()
    {
        var custom = CursorDesign.LoadCustom(settings.CursorCenter);
        var arts = CursorDesign.BuiltIn.Prepend(CursorDesign.Original).ToList();
        if (custom != null) arts.Add(custom);
        var now = arts.FirstOrDefault(a => a.Key == settings.Cursor) ?? CursorDesign.Original;
        cursorNow = now;
        SizeCursor();
        CursorTiles.Children.Clear();
        foreach (var a in arts)
        {
            var r = new RadioButton { Style = (Style)FindResource("Tile"), Content = a.Name, Tag = CursorDesign.Preview(a, Math.Min(32, CursorDesign.Pixels(a, 100)), 36), IsChecked = a == now, Margin = new Thickness(0, 0, 10, 10) };
            r.Checked += (_, _) => PickCursor(a.Key);
            CursorTiles.Children.Add(r);
        }
        if (custom == null)
        {
            var add = new Button { Content = "选图片…", Margin = new Thickness(0, 0, 10, 10) };
            add.Click += PickCursor_Click;
            CursorTiles.Children.Add(add);
        }
        CursorOptions.Visibility = now.Key == "" ? Visibility.Collapsed : Visibility.Visible;
        CursorCustom.Visibility = CursorAgain.Visibility = now.Key == CursorDesign.Custom ? Visibility.Visible : Visibility.Collapsed;
    }
    CursorArt cursorNow = CursorDesign.Original;
    /// <summary>只改大小：拖动时会连续调用，不重画所有选项。</summary>
    void SizeCursor()
    {
        cursorPng = cursorNow.Key == "" ? null : CursorDesign.Render(cursorNow, settings.CursorPercent);
        var px = CursorDesign.Pixels(cursorNow, settings.CursorPercent);
        CursorReal.Source = CursorDesign.Preview(cursorNow, px, 128);
        CursorSizeText.Text = $"大小 {settings.CursorPercent}%（{px} 像素）";
    }
    void CursorSize_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        var p = (int)Math.Round(e.NewValue);
        if (p == settings.CursorPercent) return;
        settings.CursorPercent = p;
        settings.Save();
        SizeCursor();
    }
    void CursorSizeReset_Click(object s, RoutedEventArgs e) => CursorSlider.Value = 100;
    async void PickCursor(string key)
    {
        settings.Cursor = key;
        settings.Save();
        ShowCursors();
        if (key == "" && !await Task.Run(CursorFiles.RestoreAll)) Toast("有的版本还没换回原来的指针，下次打开它时会再换。");
    }
    void PickCursor_Click(object s, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = "选一张指针图片（最好是背景透明的 PNG）", Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif" };
        if (d.ShowDialog(this) != true) return;
        try { CursorDesign.Import(d.FileName); PickCursor(CursorDesign.Custom); if (CursorDesign.TooBig(cursorNow)) Toast("原图太大，100% 按 32 像素算"); }
        catch (Exception ex) { Toast(ex.Message, true); }
    }

    Owned? OwnedBy(RobloxWindow w) => owners.TryGetValue(w.Pid, out var o) && o.Start == w.Start ? o : null;
    string OwnerOf(RobloxWindow w) => OwnedBy(w)?.Acc?.A.Name ?? "Roblox";
    void ShowEmpty() => HomeEmpty.Visibility = AccEmpty.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    void HomeGrid_SizeChanged(object s, SizeChangedEventArgs e) => ((System.Windows.Controls.Primitives.UniformGrid)s).Columns = Math.Max(1, (int)(e.NewSize.Width / 245));

    /// <summary>先显示存好的头像，再去下载新的。</summary>
    async Task UpdateFaces(IEnumerable<AccVm> list)
    {
        var l = list.ToList();
        foreach (var a in l) a.LoadFace();
        UpdateSummary();
        if (Paths.Testing) return;
        await Avatars.UpdateAsync(l.Select(a => a.A.Id), id => { accounts.FirstOrDefault(a => a.A.Id == id)?.LoadFace(); UpdateSummary(); });
    }

    void AddVm(Account a)
    {
        var old = accounts.FirstOrDefault(x => x.A.Id == a.Id);
        if (old != null) { old.A.Secret = a.Secret; old.A.Name = a.Name; old.A.DisplayName = a.DisplayName; old.Valid = null; old.Refresh(); }
        else accounts.Add(new AccVm(a) { SelectionChanged = UpdateSummary });
        ShowEmpty();
    }
    void SaveAccounts() => AccountStore.Save(accounts.Select(x => x.A));

    async Task CheckAccounts(List<AccVm> list)
    {
        if (Paths.Testing) return;
        foreach (var a in list)
        {
            try { a.Valid = await RobloxApi.VerifyAsync(a.A.Cookie()) != null; a.NetError = false; }
            catch { a.NetError = true; }
            a.Refresh();
        }
    }

    async Task CheckLatest()
    {
        if (Paths.Testing) return;
        try
        {
            (latestVersion, latestHash) = await RobloxApi.LatestAsync();
            settings.Remember(latestHash, latestVersion, official: true);
            settings.Save();
        }
        catch { }
        LoadVersions();
        await LoadDates();
    }
    /// <summary>补上各版本的发布日期。查到的会存下来，以后不用再查。</summary>
    async Task LoadDates()
    {
        var none = settings.Known.Where(k => k.Released == null).ToList();
        if (Paths.Testing || none.Count == 0) return;
        foreach (var part in none.Chunk(3))
            await Task.WhenAll(part.Select(async k => k.Released = await Installer.ReleasedAsync(k.Hash)));
        settings.Save();
        LoadVersions();
    }

    void LoadVersions()
    {
        versions = VersionStore.Installed();
        foreach (var v in versions) settings.Remember(v.Hash, v.Version);
        var act = ActiveVersion();
        VerList.ItemsSource = versions.Select(v => new VerVm(v, v == act, latestHash, VersionStore.Mixed(v, settings.Known), settings.Known.FirstOrDefault(k => k.Hash == v.Hash)?.Released)).ToList();
        KnownList.ItemsSource = settings.Known.Where(k => !versions.Any(v => v.Hash == k.Hash && v.Managed)).OrderByDescending(k => k.Hash == latestHash).ThenByDescending(k => k.Released).Select(k => new KnownVm(k)).ToList();
        var have = latestHash != "" && versions.Any(v => v.Managed && v.Hash == latestHash);
        LatestBtn.Content = have ? "已下载最新版" : "下载最新版";
        LatestBtn.IsEnabled = latestHash != "" && download == null && !have;
        VersionText.Text = act == null ? "还没有可用的 Roblox" : $"{act.Id}  {act.Source}";
        VersionDot.Fill = act == null ? Pal.Bad : Pal.Good;
    }
    /// <summary>文件混装的版本一律不用；选中的那个混装了，就改用最新的正常版本。</summary>
    RobloxVersion? ActiveVersion()
    {
        var good = versions.Where(v => !VersionStore.Mixed(v, settings.Known)).ToList();
        return good.FirstOrDefault(v => v.Dir.Equals(settings.ActiveDir, StringComparison.OrdinalIgnoreCase)) ?? good.FirstOrDefault();
    }

    void UpdateSummary()
    {
        var n = accounts.Count(a => a.Selected);
        PickBar.Visibility = accounts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        LaunchFaces.ItemsSource = accounts.Where(a => a.Selected).Take(4).ToList();
        LaunchFaces.Margin = new Thickness(0, 0, n == 0 ? 0 : 24, 0);
        LaunchSummary.Text = n == 0 ? "打开 1 个窗口，用当前登录的号" : $"打开 {n} 个窗口";
    }

    // ================= 启动 =================
    async void Launch_Click(object s, RoutedEventArgs e) => await LaunchSelection(accounts.Where(a => a.Selected).ToList());

    /// <summary>读启动页里填的游戏，然后打开这些账号。账号页的“启动”也走这里。</summary>
    async Task LaunchSelection(List<AccVm> sel)
    {
        if (busy) return;
        GameTarget? game = null;
        if (!string.IsNullOrWhiteSpace(GameBox.Text) && (game = GameTarget.Parse(GameBox.Text)) == null)
        { Toast("没认出这个游戏。请填数字 ID，或粘贴游戏链接、私服链接。", true); return; }
        settings.LastGame = GameBox.Text.Trim();
        settings.Save();
        await Run(() => LaunchAll(sel, game));
    }

    void SelectAll_Click(object s, RoutedEventArgs e) { foreach (var a in accounts) a.Selected = true; }
    void SelectNone_Click(object s, RoutedEventArgs e) { foreach (var a in accounts) a.Selected = false; }
    /// <summary>只选中现在没有窗口的账号，已经开着的号不会被重复启动。</summary>
    void SelectIdle_Click(object s, RoutedEventArgs e) { foreach (var a in accounts) a.Selected = !a.Running; }

    /// <summary>账号页：只启动这一个账号，不改启动页上的勾选。</summary>
    async void LaunchAccount_Click(object s, RoutedEventArgs e) => await LaunchSelection([Vm<AccVm>(s)]);

    /// <summary>统一处理“忙碌中”状态和错误提示。</summary>
    async Task Run(Func<Task> work)
    {
        if (busy) return;
        busy = true;
        LaunchBtn.IsEnabled = false;
        LaunchBtn.Content = "正在打开…";
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Toast(ex.Message, true); }
        finally { busy = false; LaunchBtn.IsEnabled = true; LaunchBtn.Content = "启动"; await RefreshAsync(); }
    }

    async Task<bool> Ready()
    {
        if (!MultiLock.Acquire())
        {
            if (!await CloseAllFirst("Roblox 比极光先打开了，要先关掉它才能多开。")) return false;
            for (int i = 0; i < 10 && !MultiLock.Acquire(); i++) await Task.Delay(300);
            if (!MultiLock.Acquire()) { Toast("多开还是没开启，请稍等几秒再试。", true); return false; }
        }
        return true;
    }

    /// <summary>征得同意后关掉列出来的窗口。没有窗口时直接通过。</summary>
    async Task<bool> CloseAllFirst(string why, Func<RobloxWindow, bool>? which = null)
    {
        var list = (await Task.Run(RobloxProcesses.List)).Where(which ?? (_ => true)).ToList();
        if (list.Count == 0) return true;
        if (!await Ask("需要先关闭 Roblox", $"{why}\n会关闭 {list.Count} 个（包括在后台的），没保存的游戏进度可能会丢。", "关闭并继续")) return false;
        foreach (var w in list)
            if (owners.TryGetValue(w.Pid, out var o) && o.Start == w.Start) o.GaveUp = true;
        retries.RemoveAll(r => list.Any(w => w.Pid == r.Pid));
        await Task.Run(() => { foreach (var w in list) RobloxProcesses.Kill(w.Pid, w.Start); });
        await Task.Delay(600);
        return true;
    }

    static string MyVersion => typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
    /// <summary>硬盘上的极光比正在运行的新，就返回新版本号。</summary>
    static string? NewerOnDisk()
    {
        var d = Updater.OnDisk(Environment.ProcessPath!);
        return d > Updater.Running ? d.ToString(3) : null;
    }

    // ================= 更新 =================
    /// <summary>点了“重启更新”，退出以后要再打开。</summary>
    public static bool Restarting { get; private set; }
    bool updating;
    void ShowVersion(string? ready)
    {
        VerLabel.Text = ready != null ? $"新版 {ready} 已就绪" : $"版本 {MyVersion}";
        VerLabel.Foreground = ready != null ? Pal.Accent : Pal.Dim;
        UpdateBtn.Visibility = ready != null ? Visibility.Visible : Visibility.Collapsed;
    }
    async Task UpdateLoop()
    {
        await Updater.CleanAsync(Environment.ProcessPath!);
        while (true)
        {
            if (settings.AutoUpdate) await UpdateNow(false);
            await Task.Delay(TimeSpan.FromHours(2));
        }
    }
    /// <summary>查有没有新版，有就下载换上。自动查的时候没连上不打扰，两小时后再试。</summary>
    async Task UpdateNow(bool byHand)
    {
        if (updating || !Updater.Enabled) return;
        updating = true;
        CheckBtn.IsEnabled = false;
        try
        {
            var exe = Environment.ProcessPath!;
            var disk = Updater.OnDisk(exe);
            var u = await Updater.CheckAsync(disk > Updater.Running ? disk : Updater.Running);
            if (u == null) { if (byHand) Toast(NewerOnDisk() is { } r ? $"新版 {r} 已就绪" : "已经是最新版"); return; }
            if (byHand) Toast($"正在下载新版 {u.Version}");
            await Updater.InstallAsync(u, exe);
            ShowVersion(NewerOnDisk());
            Toast($"新版 {u.Version} 已就绪，点左下角“重启更新”");
        }
        catch (HttpRequestException) { if (byHand) Toast("没连上更新服务器，请检查网络或加速器", true); }
        catch (OperationCanceledException) { if (byHand) Toast("没连上更新服务器，请检查网络或加速器", true); }
        catch (Exception e) { Toast("更新没装上：" + e.Message, true); }
        finally { updating = false; CheckBtn.IsEnabled = true; }
    }
    void AutoUpdate_Click(object s, RoutedEventArgs e)
    {
        settings.AutoUpdate = UpdateSwitch.IsChecked == true;
        settings.Save();
        if (settings.AutoUpdate) _ = UpdateNow(false);
    }
    async void CheckUpdate_Click(object s, RoutedEventArgs e) => await UpdateNow(true);
    async void Restart_Click(object s, RoutedEventArgs e)
    {
        if (windows.Count > 0 && !await Ask("重启极光？", "Roblox 窗口会留着，但重启以后，它们掉线了不会自动重进。", "重启")) return;
        if (busy) { Toast("还在忙，请等它做完再重启。", true); return; }
        sure = Restarting = true;
        Close();
    }
    void Discord_Click(object s, RoutedEventArgs e) { try { Process.Start(new ProcessStartInfo("https://discord.gg/rjrhub") { UseShellExecute = true }); } catch (Exception ex) { Toast(ex.Message, true); } }


    static bool OldToolRunning() => !Paths.Testing && Process.GetProcessesByName("Roblox多开器").Length > 0;

    async Task LaunchAll(List<AccVm> sel, GameTarget? game)
    {
        LoadVersions(); // 别的程序可能刚改过文件，启动前重新看一遍
        var v = ActiveVersion() ?? throw new InvalidOperationException("没有可用的 Roblox，请先到“版本”页下载一个。");
        if (!await Ready()) return;
        if (sel.Count == 0)
        {
            var arg = game?.DeepLink ?? "roblox-player:";
            if (LoginFile.HasBackup) { Toast("正在用账号窗口，请选一个账号再开。", true); return; }
            await Track(null, game, () => StartGame(v, arg, null));
            Started("正在打开");
            return;
        }
        if (OldToolRunning()) { Toast("旧的“Roblox多开器”还开着，两个一起用会串号。请先退出它（右下角托盘图标右键退出）。", true); return; }
        var dup = sel.Where(a => owners.Values.Any(o => o.Acc == a)).ToList();
        retries.RemoveAll(r => r.Pid == 0 && sel.Contains(r.Acc!));
        sel = sel.Except(dup).ToList();
        if (sel.Count == 0) { Toast("选中的号都已经开着了。同一个号开两个会互相踢。", true); return; }
        if (!LoginFile.HasBackup && !await CloseAllFirst("已经开着的窗口会和账号窗口串号。", w => OwnedBy(w)?.Acc == null)) return;

        var bad = new List<string>();
        gameSetError = null;
        var ok = 0;
        try
        {
            foreach (var a in sel)
            {
                LaunchBtn.Content = $"{ok + bad.Count + 1} / {sel.Count}";
                try
                {
                    switch (await LaunchOne(v, a, game))
                    {
                        case "ok": ok++; break;
                        case "expired": bad.Add($"{a.Title}：登录失效，请重新添加"); break;
                        case "failed": bad.Add($"{a.Title}：Roblox 登录失败"); break;
                        case "merged": bad.Add($"{a.Title}：Roblox 把它并进了另一个窗口。请关掉所有 Roblox，再重开极光试试"); break;
                        case "exited": bad.Add($"{a.Title}：窗口自己关了"); break;
                        default: bad.Add($"{a.Title}：等了 40 秒还没登录好，请看一下那个窗口"); break;
                    }
                }
                catch (Exception ex) { bad.Add($"{a.Title}：{ex.Message}"); }
            }
        }
        finally { try { await Task.Run(() => LoginFile.Set(null)); } catch (Exception ex) { bad.Add("没能锁住登录文件：" + ex.Message); } }
        if (dup.Count > 0) bad.Add($"{string.Join("、", dup.Select(d => d.Title))}：已经开着，跳过了");
        if (bad.Count > 0 && gameSetError != null) bad.Add(gameSetError);
        if (bad.Count > 0) await Ask("有的窗口没开好", string.Join("\n", bad), "知道了", null);
        else Started($"{ok} 个窗口都登录好了");
    }

    /// <summary>用一个账号开窗口，等它登录好。结束后要由调用的人把登录文件锁回空的。</summary>
    async Task<string> LaunchOne(RobloxVersion v, AccVm a, GameTarget? game, int rejoins = 0, int fails = 0)
    {
        var cookie = a.A.Cookie();
        try { a.Valid = await RobloxApi.VerifyAsync(cookie) != null; a.NetError = false; a.Refresh(); } catch { } // 网络不通时交给 Roblox 自己登录
        if (a.Valid == false) return "expired";
        await Task.Run(() => LoginFile.Set(cookie));
        var before = Launcher.LogFiles().ToHashSet();
        var pid = await Track(a, game, () => StartGame(v, game?.DeepLink ?? "roblox-player:", Path.Combine(Paths.WebView, a.A.Id.ToString())), rejoins, fails);
        return await Launcher.WaitLoginAsync(before, pid, 40000, default);
    }

    // ================= 掉线自动重进 =================
    /// <summary>从极光打开的一个窗口。Acc 为 null 表示用的是 Roblox 当前登录的号。</summary>
    class Owned
    {
        public DateTime Start;
        public AccVm? Acc;
        public GameTarget? Game;
        public GameLog Log = new();
        public int Rejoins, Fails;
        public bool GaveUp;
        public string Title => Acc?.Title ?? "Roblox";
        /// <summary>自动重进以后三分钟都没进到游戏里，也算没成功。</summary>
        public bool Stuck(DateTime utcNow) => Rejoins > 0 && Log.Place == null && utcNow - Start.ToUniversalTime() > TimeSpan.FromMinutes(3);
        public bool Down(DateTime utcNow) => Log.Dropped(utcNow) || Stuck(utcNow);
    }
    /// <summary>排队等着重进的。Pid = 掉线的那个窗口，0 = 已经关掉了。</summary>
    class Retry
    {
        public int Pid, Rejoins, Fails;
        public AccVm? Acc;
        public GameTarget? Game;
        public DateTime At;
        public string Title => Acc?.Title ?? "Roblox";
    }
    readonly List<Retry> retries = new();
    bool checkingDrops;
    const int MaxFails = 10;
    /// <summary>一直进不去就越等越久。</summary>
    static TimeSpan RetryWait(int fails) => TimeSpan.FromSeconds(new[] { 0, 15, 30, 60, 120, 300 }[Math.Min(fails, 5)]);

    async Task<int> Track(AccVm? acc, GameTarget? game, Func<Task<(int pid, DateTime start)>> start, int rejoins = 0, int fails = 0)
    {
        var (pid, at) = await start();
        owners[pid] = new Owned { Start = at, Acc = acc, Game = game, Log = new GameLog(Launcher.SlotOf(pid), at), Rejoins = rejoins, Fails = fails };
        if (settings.LiveInject) fflags.Watch(pid, at);
        return pid;
    }
    /// <summary>实时注入开关：关掉就停止已接管窗口的实时注入，打开就重新接管极光启动的、还开着的窗口。</summary>
    void LiveInject_Click(object s, RoutedEventArgs e)
    {
        settings.LiveInject = LiveInjectSwitch.IsChecked == true;
        settings.Save();
        if (!settings.LiveInject)
        {
            foreach (var pid in fflags.Snapshots.Select(x => x.Pid).ToList()) fflags.Forget(pid);
        }
        else
        {
            foreach (var (pid, o) in owners)
                if (windows.Any(w => w.Pid == pid && w.Start == o.Start)) fflags.Watch(pid, o.Start);
        }
        UpdateFFlagState();
    }
    void Rejoin_Click(object s, RoutedEventArgs e)
    {
        settings.AutoRejoin = RejoinSwitch.IsChecked == true;
        settings.Save();
        if (!settings.AutoRejoin) retries.Clear();
    }
    void GiveUp(Retry r, string why)
    {
        retries.Remove(r);
        if (owners.TryGetValue(r.Pid, out var o)) o.GaveUp = true;
        Toast($"{r.Title}：{why}", true);
    }

    async Task CheckDrops()
    {
        if (checkingDrops) return;
        checkingDrops = true;
        try
        {
            foreach (var (pid, o) in owners.ToList())
            {
                await Task.Run(() => o.Log.Update(DateTime.UtcNow));
                var t = DateTime.UtcNow;
                var alive = windows.Any(w => w.Pid == pid && w.Start == o.Start);
                if (!alive)
                {
                    // 窗口进程已经没了：先读完日志，再决定是闪退重进还是自己关掉。
                    owners.Remove(pid);
                    fflags.Forget(pid);
                    if (o.GaveUp || o.Log.Left) continue;
                    if (!settings.AutoRejoin || retries.Any(x => x.Pid == pid || (x.Pid == 0 && x.Acc == o.Acc))) continue;
                    var crashFails = o.Log.Place != null || o.Log.Played > TimeSpan.FromMinutes(3) ? 0 : o.Fails;
                    var crash = new Retry { Pid = 0, Acc = o.Acc, Game = o.Log.RejoinTarget(o.Game, GameTarget.Parse(settings.LastGame)), Rejoins = o.Rejoins, Fails = crashFails, At = t + RetryWait(crashFails) };
                    if (o.Log.OtherDevice) { GiveUp(crash, "这个号在别的设备上进了游戏，不自动重进"); continue; }
                    if (crashFails >= MaxFails) { GiveUp(crash, "连着 10 次都没进去，先不试了"); continue; }
                    retries.Add(crash);
                    continue;
                }
                if (!settings.AutoRejoin || o.GaveUp || !o.Down(t) || retries.Any(x => x.Pid == pid)) continue;
                var fails = o.Log.Played > TimeSpan.FromMinutes(3) ? 0 : o.Fails; // 玩了一阵才掉的，重新算
                var n = new Retry { Pid = pid, Acc = o.Acc, Game = o.Log.RejoinTarget(o.Game, GameTarget.Parse(settings.LastGame)), Rejoins = o.Rejoins, Fails = fails, At = t + RetryWait(fails) };
                if (o.Log.OtherDevice) { GiveUp(n, "这个号在别的设备上进了游戏，不自动重进"); continue; }
                if (fails >= MaxFails) { GiveUp(n, "连着 10 次都没进去，先不试了"); continue; }
                retries.Add(n);
            }
            if (!settings.AutoRejoin) return;
            var now = DateTime.UtcNow;
            if (busy || Overlay.Visibility == Visibility.Visible || retries.Where(x => x.At <= now).MinBy(x => x.At) is not { } r) return;
            // 等的时候窗口被关掉了，或者自己连回去了，就不用管了
            if (r.Pid != 0 && !(owners.TryGetValue(r.Pid, out var old) && old.Down(now))) { retries.Remove(r); return; }
            if (owners.Any(x => x.Key != r.Pid && r.Acc != null && x.Value.Acc == r.Acc)) { retries.Remove(r); return; }
            if (r.Acc != null && !accounts.Contains(r.Acc)) { retries.Remove(r); return; }
            try
            {   // 先看网络通不通，不通就等，不算次数
                if (r.Acc == null) await RobloxApi.LatestAsync();
                else if (await RobloxApi.VerifyAsync(r.Acc.A.Cookie()) == null) { r.Acc.Valid = false; r.Acc.Refresh(); GiveUp(r, "登录失效，请重新添加"); return; }
            }
            catch { r.At = now.AddSeconds(15); return; }
            if (settings.AutoRejoin && !busy) await Run(() => Rejoin(r));
        }
        finally { checkingDrops = false; }
    }

    async Task Rejoin(Retry r)
    {
        LoadVersions();
        var v = ActiveVersion();
        if (v == null || !MultiLock.Acquire()) { r.At = DateTime.UtcNow.AddSeconds(30); return; }
        var others = await Task.Run(RobloxProcesses.List);
        if (r.Acc == null ? LoginFile.HasBackup : !LoginFile.HasBackup && others.Any(w => w.Pid != r.Pid && OwnedBy(w)?.Acc == null))
        { GiveUp(r, "还开着别的窗口，自动重进会串号"); return; }
        retries.Remove(r);
        if (r.Pid != 0 && owners.TryGetValue(r.Pid, out var old))
        {
            await Task.Run(() => RobloxProcesses.Kill(r.Pid, old.Start));
            owners.Remove(r.Pid);
            fflags.Forget(r.Pid);
            await Task.Delay(1000);
        }
        gameSetError = null;
        string result;
        try
        {
            if (r.Acc == null) { await Track(null, r.Game, () => StartGame(v, r.Game?.DeepLink ?? "roblox-player:", null), r.Rejoins + 1, r.Fails + 1); result = "ok"; }
            else
                try { result = await LaunchOne(v, r.Acc, r.Game, r.Rejoins + 1, r.Fails + 1); }
                finally { await Task.Run(() => LoginFile.Set(null)); }
        }
        catch (Exception e) when (e is not OperationCanceledException) { result = "exited"; }
        if (result is "expired" or "failed") { GiveUp(r, "登录失效，请重新添加"); return; }
        if (result is "ok" or "timeout") { Toast($"{r.Title} 掉线或闪退了，已重新打开"); return; } // 有没有进到游戏里，接着看日志
        if (r.Fails + 1 >= MaxFails) { GiveUp(r, "连着 10 次都没进去，先不试了"); return; }
        retries.Add(new Retry { Acc = r.Acc, Game = r.Game, Rejoins = r.Rejoins + 1, Fails = r.Fails + 1, At = DateTime.UtcNow + RetryWait(r.Fails + 1) });
    }

    // ================= 清理内存 =================
    CleanHelper? cleaner;
    readonly CleanSchedule cleanPlan = new();
    DateTime cleanAt;
    bool cleaning, asking;

    /// <summary>开一个有管理员权限的小进程，Windows 会弹窗确认。</summary>
    async Task<bool> StartCleaner()
    {
        if (cleaner?.Running == true) return true;
        if (Paths.Testing || asking) return false;
        asking = true;
        cleaner?.Dispose();
        var c = cleaner = new CleanHelper();
        var ok = await Task.Run(c.Start);
        asking = false;
        if (ok) return true;
        c.Dispose();
        if (cleaner == c) cleaner = null;
        Toast("没有管理员权限，清理不了内存", true);
        return false;
    }
    async void Clean_Click(object s, RoutedEventArgs e)
    {
        settings.AutoClean = CleanSwitch.IsChecked == true;
        if (settings.AutoClean && !await StartCleaner()) CleanSwitch.IsChecked = settings.AutoClean = false;
        if (!settings.AutoClean) { cleaner?.Dispose(); cleaner = null; }
        settings.Save();
    }
    async void CleanNow_Click(object s, RoutedEventArgs e)
    {
        if (cleaning || !await StartCleaner()) return;
        await CleanMemory(true);
        if (!settings.AutoClean) { cleaner?.Dispose(); cleaner = null; }
    }
    void ShowMemory() => MemText.Text = $"现在占用 {MemClean.Status().percent}%";
    void CleanTick()
    {
        if (PageSet.IsVisible) ShowMemory();
        var now = DateTime.UtcNow;
        if (!settings.AutoClean || cleaning || cleaner?.Running != true || (now - cleanAt).TotalSeconds < CleanSchedule.EverySeconds) return;
        cleanAt = now;
        if (cleanPlan.Due(now, MemClean.Status().percent, settings.CleanPercent)) _ = CleanMemory(false);
    }
    async Task CleanMemory(bool byHand)
    {
        if (cleaning || cleaner is not { } c) return;
        cleaning = true;
        CleanBtn.IsEnabled = false;
        try
        {
            var before = MemClean.Status();
            var ok = await Task.Run(() => c.Clean());
            var after = MemClean.Status();
            var gain = Math.Max(0, after.free - before.free);
            if (!byHand) cleanPlan.Done(DateTime.UtcNow, ok, before.percent, after.percent, gain);
            if (ok) Toast(gain >= 64L << 20 ? $"内存清理好了，腾出 {gain / 1073741824.0:0.0} GB" : "内存清理好了，没多少可以腾的");
            else if (byHand) Toast("内存没清理成功", true);
        }
        catch (ObjectDisposedException) { }
        finally { cleaning = false; CleanBtn.IsEnabled = true; }
    }

    /// <summary>网页上点“开始”传来的启动请求。</summary>
    public Task LaunchFromWeb(string arg) => Run(async () =>
    {
        var v = ActiveVersion() ?? throw new InvalidOperationException("没有可用的 Roblox，请先到“版本”页下载一个。");
        if (!await Ready()) return;
        await Track(null, null, () => StartGame(v, arg, null));
        Started("正在打开网页选的游戏");
    });

    // ================= 账号 =================
    void AddMenu_Click(object s, RoutedEventArgs e) => AddMenu.IsOpen = true;
    void AddMenu_Close(object s, RoutedEventArgs e) => AddMenu.IsOpen = false;
    void WebLogin_Click(object s, RoutedEventArgs e)
    {
        AddMenu.IsOpen = false;
        var w = new WebLogin { Owner = this };
        if (w.ShowDialog() == true && w.Result is { } a) SaveNew(a);
    }
    /// <summary>添加或更新一个刚核对过的账号。</summary>
    void SaveNew(Account a)
    {
        var isNew = !accounts.Any(x => x.A.Id == a.Id);
        AddVm(a);
        var vm = accounts.First(x => x.A.Id == a.Id);
        vm.Valid = true;
        vm.Refresh();
        SaveAccounts();
        _ = UpdateFaces([vm]);
        Toast(isNew ? $"已添加 {a.Name}。别在 Roblox 里退出登录，不然要重新添加" : $"{a.Name} 的登录已更新");
    }
    async void AddAccount_Click(object s, RoutedEventArgs e) => await Run(async () =>
    {
        var v = ActiveVersion() ?? throw new InvalidOperationException("没有可用的 Roblox，请先到“版本”页下载一个。");
        if (OldToolRunning()) { Toast("请先退出旧的“Roblox多开器”。", true); return; }
        if (!await CloseAllFirst("添加账号时要用没登录的 Roblox。")) return;
        if (!await Ready()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        (int pid, DateTime start) win = default;
        try
        {
            await Task.Run(() => LoginFile.Set(null, locked: false));
            win = await Task.Run(() => Launcher.Start(v, "roblox-player:", null));
            addStage = "等你登录";
            _ = HangWatch.Run(win.pid, () => addStage, cts.Token);
            var ask = Ask("请在 Roblox 里登录", "Roblox 正在打开。登录你要添加的号，登录好会自动保存，不用点别的。", null, "取消");
            _ = ask.ContinueWith(_ => cts.Cancel(), TaskScheduler.FromCurrentSynchronizationContext());
            var acc = await WaitNewLogin(cts.Token);
            SaveNew(acc);
        }
        finally
        {
            CloseDialog(false);
            if (win.pid != 0) { await Task.Delay(1200); await Task.Run(() => RobloxProcesses.Kill(win.pid, win.start)); }
            await Task.Delay(500);
            try { await Task.Run(LoginFile.Restore); } catch { } // 失败的话，定时器会在没有窗口时再试
        }
    });

    async Task<Account> WaitNewLogin(CancellationToken ct)
    {
        var stamp = LoginFile.Stamp();
        while (true)
        {
            stamp = await LoginFile.WaitQuietChange(stamp, 1500, ct); // 等 Roblox 写完，不和它抢文件
            var c = await Task.Run(LoginFile.ReadCookie, ct);
            if (string.IsNullOrEmpty(c)) continue;
            addStage = "登录后确认账号";
            while (true)
                try
                {
                    if (await RobloxApi.VerifyAsync(c) is { } a) return a;
                    break; // 这份登录无效，等下一次变化
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    DlgBody.Text = "已检测到登录，正在确认是哪个号…（网络有点慢，会自动重试）";
                    await Task.Delay(1500, ct);
                }
            addStage = "等你登录";
        }
    }
    volatile string addStage = "";

    async void ImportCurrent_Click(object s, RoutedEventArgs e) => await Run(async () =>
    {
        if (LoginFile.HasBackup) { Toast("正在用账号窗口，请先关掉所有 Roblox。", true); return; }
        var c = await Task.Run(LoginFile.ReadCookie);
        if (string.IsNullOrEmpty(c)) { Toast("Roblox 里现在没有登录账号。", true); return; }
        Account? a;
        try { a = await RobloxApi.VerifyAsync(c); } catch { Toast("网络不通，请稍后再试。", true); return; }
        if (a == null) { Toast("Roblox 当前的登录已经失效，请重新登录。", true); return; }
        SaveNew(a);
    });

    async void ImportOld_Click(object s, RoutedEventArgs e)
    {
        var l = await Task.Run(AccountStore.ReadOld);
        if (l.Count == 0) { Toast("没找到旧多开器的账号。", true); return; }
        var add = l.Where(a => !accounts.Any(x => x.A.Id == a.Id)).ToList();
        foreach (var a in add) AddVm(a);
        SaveAccounts();
        Toast(add.Count == 0 ? "这些账号都已经有了" : $"导入了 {add.Count} 个账号");
        _ = CheckAccounts(accounts.Where(x => add.Contains(x.A)).ToList());
        _ = UpdateFaces(accounts.Where(x => add.Contains(x.A)));
    }

    async void EditNote_Click(object s, RoutedEventArgs e)
    {
        var vm = Vm<AccVm>(s);
        if (!await Ask("改备注", "", "保存", input: vm.A.Note, hint: vm.A.Name)) return;
        vm.A.Note = DlgInput.Text.Trim();
        vm.Refresh();
        SaveAccounts();
    }

    async void DeleteAccount_Click(object s, RoutedEventArgs e)
    {
        var vm = Vm<AccVm>(s);
        if (!await Ask($"删除 {vm.Title}？", "只从极光里删除，不影响 Roblox 账号本身。以后要用得重新添加。", "删除")) return;
        accounts.Remove(vm);
        SaveAccounts();
        Avatars.Remove(vm.A.Id);
        ShowEmpty();
        UpdateSummary();
    }

    // ================= 版本 =================
    void UseVersion_Click(object s, RoutedEventArgs e)
    {
        var v = Vm<VerVm>(s).V;
        settings.ActiveDir = v.Dir;
        settings.Save();
        LoadVersions();
        Toast($"以后打开的窗口用 {v.Id}，已经开着的不变");
    }
    async void DeleteVersion_Click(object s, RoutedEventArgs e)
    {
        var v = Vm<VerVm>(s).V;
        if (!await Ask($"删除 {v.Id}？", "以后要用得重新下载。", "删除")) return;
        try { await Task.Run(() => VersionStore.Delete(v)); Toast("已删除"); } catch (Exception ex) { Toast(ex.Message, true); }
        LoadVersions();
    }
    void PickKnown_Click(object s, RoutedEventArgs e) => HashBox.Text = Vm<KnownVm>(s).K.Id;
    async void DownloadLatest_Click(object s, RoutedEventArgs e) => await Download(latestHash);
    async void DownloadHash_Click(object s, RoutedEventArgs e)
    {
        var h = VersionStore.NormalizeHash(HashBox.Text);
        if (h == null) { Toast("编号不对。它是 version- 加 16 位数字和字母。", true); return; }
        await Download(h);
    }
    async Task Download(string hash)
    {
        if (download != null) return;
        download = new CancellationTokenSource();
        DlPanel.Visibility = Visibility.Visible;
        DlBar.Value = 0;
        HashBtn.IsEnabled = LatestBtn.IsEnabled = false;
        try
        {
            var p = new Progress<InstallProgress>(x => { DlBar.Value = x.Fraction; DlText.Text = $"{x.Stage}  {x.Detail}"; });
            var v = await Installer.InstallAsync(hash, p, download.Token);
            settings.Remember(v.Hash, v.Version);
            settings.Save();
            Toast($"{v.Id} 下载好了，点“使用”就能切换");
        }
        catch (OperationCanceledException) { Toast("已取消。下好的部分会保留，下次接着下。"); }
        catch (Exception ex) { Toast(ex.Message, true); }
        finally { download.Dispose(); download = null; DlPanel.Visibility = Visibility.Collapsed; HashBtn.IsEnabled = true; LoadVersions(); _ = LoadDates(); }
    }
    void CancelDownload_Click(object s, RoutedEventArgs e) => download?.Cancel();

    // ================= 窗口 =================
    void FocusWin_Click(object s, RoutedEventArgs e) => RobloxProcesses.Focus(Vm<WinVm>(s).W.Pid);
    async void KillWin_Click(object s, RoutedEventArgs e)
    {
        var w = Vm<WinVm>(s).W;
        if (owners.TryGetValue(w.Pid, out var o) && o.Start == w.Start) o.GaveUp = true;
        retries.RemoveAll(r => r.Pid == w.Pid);
        await Task.Run(() => RobloxProcesses.Kill(w.Pid, w.Start));
        await RefreshAsync();
    }
    async void KillAll_Click(object s, RoutedEventArgs e) { if (!await CloseAllFirst("你点了“全部关闭”。")) return; retries.Clear(); await RefreshAsync(); }

    // ================= 设置 =================
    async void Proto_Click(object s, RoutedEventArgs e)
    {
        try
        {
            if (ProtoSwitch.IsChecked == true)
            {
                if (await Ask("让极光接管网页启动？", "会改一项系统设置：在网页上点“开始”时用极光打开。随时可以关掉恢复。\nRoblox 或 Bloxstrap 更新后可能会抢回去，到时重新打开这个开关就行。", "打开")) Protocol.Enable(settings, Environment.ProcessPath!);
            }
            else Protocol.Disable(settings);
        }
        catch (Exception ex) { Toast(ex.Message, true); }
        ProtoSwitch.IsChecked = settings.Protocol;
    }
    readonly List<Action<string>> flagViews = new();
    readonly List<Action<string>> presetViews = new();
    bool flagSync, presetSync;
    void BuildFlags()
    {
        foreach (var o in FlagOptions.All)
        {
            var row = new DockPanel { Margin = o.IsSwitch ? new Thickness(0, 8, 24, 8) : new Thickness(0, 5, 0, 5) };
            var buttons = new List<RadioButton>();
            if (o.IsSwitch)
            {
                var c = new CheckBox { Style = (Style)FindResource("Switch"), VerticalAlignment = VerticalAlignment.Center };
                System.Windows.Automation.AutomationProperties.SetName(c, o.Name);
                c.Checked += (_, _) => { if (!flagSync) PickFlag(o, 1); }; c.Unchecked += (_, _) => { if (!flagSync) PickFlag(o, 0); };
                flagViews.Add(json => c.IsChecked = FlagOptions.Current(o, json) == 1);
                DockPanel.SetDock(c, Dock.Right); row.Children.Add(c); FlagSwitches.Children.Add(row);
            }
            else
            {
                var bar = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (var (label, i) in o.Choices.Select((c, i) => (c.Label, i)))
                {
                    var r = new RadioButton { Style = (Style)FindResource("Seg"), Content = label };
                    r.Checked += (_, _) => { if (!flagSync) PickFlag(o, i); };
                    bar.Children.Add(r); buttons.Add(r);
                }
                flagViews.Add(json => { var now = FlagOptions.Current(o, json); for (var i = 0; i < buttons.Count; i++) buttons[i].IsChecked = i == now; });
                var box = new Border { Style = (Style)FindResource("SegBox"), Child = bar };
                DockPanel.SetDock(box, Dock.Right); row.Children.Add(box); FlagSegs.Children.Add(row);
            }
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nameRow.Children.Add(new TextBlock { Text = o.Name, VerticalAlignment = VerticalAlignment.Center });
            if (!string.IsNullOrEmpty(o.Hint)) nameRow.Children.Add(HelpIcon(o.Name, o.Hint!));
            row.Children.Add(nameRow);
        }
        BuildPresets();
    }
    Button HelpIcon(string name, string hint)
    {
        var tip = new ToolTip
        {
            Style = (Style)FindResource("HelpTip"),
            Placement = PlacementMode.Bottom,
            Content = new TextBlock
            {
                Text = hint,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 320,
                Foreground = (Brush)FindResource("Ink"),
                FontFamily = (FontFamily)FindResource("Ui"),
                FontSize = 12,
                LineHeight = 18,
            },
        };
        var help = new Button { Style = (Style)FindResource("HelpBtn"), Content = "?", ToolTip = tip };
        System.Windows.Automation.AutomationProperties.SetName(help, name + " ?");
        System.Windows.Automation.AutomationProperties.SetHelpText(help, hint);
        ToolTipService.SetInitialShowDelay(help, 300);
        ToolTipService.SetShowDuration(help, 30000);
        help.Click += (_, _) => { tip.PlacementTarget = help; tip.IsOpen = true; };
        return help;
    }
    /// <summary>三张一键预设卡片；正在用的那张会亮起来。</summary>
    void BuildPresets()
    {
        foreach (var p in FlagPresets.All)
        {
            var badge = new TextBlock { Text = "使用中", Foreground = (Brush)FindResource("Accent"), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            var titleRow = new DockPanel();
            DockPanel.SetDock(badge, Dock.Right);
            titleRow.Children.Add(badge);
            titleRow.Children.Add(new TextBlock { Text = p.Name, FontSize = 14.5, FontWeight = FontWeights.SemiBold });
            var desc = new TextBlock { Text = p.Description, Style = (Style)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 5, 0, 0) };
            var card = new RadioButton
            {
                Style = (Style)FindResource("PresetCard"),
                GroupName = "FlagPresets",
                Margin = new Thickness(0, 0, 10, 0),
                Content = new StackPanel { Children = { titleRow, desc } },
            };
            System.Windows.Automation.AutomationProperties.SetName(card, "套用" + p.Name + "预设");
            card.Checked += (_, _) => { if (!presetSync) PickPreset(p); };
            presetViews.Add(json =>
            {
                var active = FlagPresets.CurrentIndex(json) is var now && now >= 0 && FlagPresets.All[now].Id == p.Id;
                badge.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                card.IsChecked = active;
            });
            PresetCards.Children.Add(card);
        }
    }
    string goodFlags = "{}";
    /// <summary>选项和下面的文字是同一份内容，改哪边另一边都跟着变。点选项马上保存。</summary>
    void PickFlag(FlagOption o, int i)
    {
        if (Launcher.CheckFlags(FlagsBox.Text) is { } err) { Toast(err, true); ShowFlags(goodFlags); return; }
        FlagsBox.Text = FlagOptions.Set(o, FlagsBox.Text, i);
        SaveFlags();
    }
    void PickPreset(FlagPreset p)
    {
        if (Launcher.CheckFlags(FlagsBox.Text) is { } err) { Toast(err, true); ShowFlags(goodFlags); return; }
        FlagsBox.Text = FlagPresets.Apply(FlagsBox.Text, p.Id);
        SaveFlags();
        Toast($"已套用「{p.Name}」");
    }
    void ResetPreset_Click(object s, RoutedEventArgs e)
    {
        if (Launcher.CheckFlags(FlagsBox.Text) is { } err) { Toast(err, true); ShowFlags(goodFlags); return; }
        if (FlagPresets.IsDefault(FlagsBox.Text)) { Toast("画质项已经是默认"); return; }
        FlagsBox.Text = FlagPresets.Reset(FlagsBox.Text);
        SaveFlags();
        Toast("画质相关项已恢复默认，其他 FastFlag 保留");
    }
    void Flags_Changed(object s, TextChangedEventArgs e) { if (Launcher.CheckFlags(FlagsBox.Text) == null) ShowFlags(goodFlags = FlagsBox.Text); }
    void ShowFlags(string json)
    {
        flagSync = presetSync = true;
        foreach (var v in flagViews) v(json);
        foreach (var v in presetViews) v(json);
        flagSync = presetSync = false;
        var idx = FlagPresets.CurrentIndex(json);
        var now = idx >= 0 ? "当前：" + FlagPresets.All[idx].Name : FlagPresets.IsDefault(json) ? "当前：默认画质" : "当前：自定义画质";
        PresetState.Text = now + " · 只改画质相关项，其他手写 FastFlag 保留";
    }
    void SaveFlags()
    {
        Paths.AtomicWrite(Paths.FlagsFile, System.Text.Encoding.UTF8.GetBytes(FlagsBox.Text));
        ReapplyFlags();
    }
    void ReapplyFlags() => fflags.Reapply();
    void ReapplyFlags_Click(object s, RoutedEventArgs e)
    {
        ReapplyFlags();
        Toast("已用当前 FastFlag 重新注入");
    }
    void FFlags_Changed()
    {
        if (fflagUiQueued) return;
        fflagUiQueued = true;
        Dispatcher.BeginInvoke(new Action(() => { fflagUiQueued = false; try { UpdateFFlagState(); } catch { } }), DispatcherPriority.Background);
    }
    /// <summary>把引擎快照汇总成一行状态；详细日志放在整条的 ToolTip 里。</summary>
    void UpdateFFlagState()
    {
        var snaps = fflags.Snapshots;
        var active = snaps.Where(x => x.Phase == FFlagLivePhase.Active).ToList();
        var scanning = snaps.Count(x => x.Phase is FFlagLivePhase.Waiting or FFlagLivePhase.Scanning);
        var failed = snaps.Where(x => x.Phase == FFlagLivePhase.Failed).ToList();
        var jsonOnly = snaps.Where(x => x.Phase == FFlagLivePhase.JsonOnly).ToList();
        var stopped = snaps.Count(x => x.Phase == FFlagLivePhase.Stopped);
        string state, detail;
        Brush dot = Pal.Dim;
        if (!settings.LiveInject)
        {
            FFlagDot.Fill = Pal.Dim;
            FFlagState.Text = "实时注入已关闭";
            FFlagDetail.Text = "不会实时写入开着的窗口；启动窗口时仍会通过 JSON 写入 FastFlag";
            FFlagRescanBtn.IsEnabled = false;
            FFlagStatusBar.ToolTip = null;
            return;
        }
        var applied = active.Sum(x => x.Applied);
        var total = active.Sum(x => x.Total);
        var discovered = active.Sum(x => x.DiscoveredFlags);
        var missing = active.Sum(x => Math.Max(0, x.Total - x.Applied));
        var activeText = $"{active.Count} 个窗口 · 已写入 {applied}/{total} 项" + (missing > 0 ? $"（{missing} 项仅 JSON）" : "") + $" · 发现 {discovered} 个 Flag";
        var fallback = failed.Count + jsonOnly.Count;
        if (snaps.Count == 0)
        {
            state = "实时注入待命";
            detail = "启动极光窗口后自动扫描并写入 FastFlag，JSON 仍会在启动时照常写入";
        }
        else if (active.Count > 0 && fallback == 0 && scanning == 0)
        {
            state = "实时注入已生效";
            detail = activeText;
            dot = Pal.Good;
        }
        else if (active.Count > 0)
        {
            state = fallback > 0 ? "实时注入部分生效" : "实时注入运行中";
            detail = activeText + (scanning > 0 ? $" · {scanning} 个正在定位" : "") + (fallback > 0 ? $" · {fallback} 个回退 JSON" : "");
            dot = fallback > 0 ? Pal.Accent : Pal.Good;
        }
        else if (scanning > 0)
        {
            state = "正在定位 FastFlag…";
            detail = $"{scanning} 个窗口 · 自动扫描内存，请稍候";
            dot = Pal.Accent;
        }
        else if (failed.Count > 0)
        {
            state = "实时注入未生效，已回退 JSON";
            var why = failed[0].Message;
            detail = (why.Length > 0 ? why : "无法扫描这个窗口的 FastFlag") + " · 启动时仍会通过 JSON 生效";
            dot = Pal.Bad;
        }
        else if (jsonOnly.Count > 0)
        {
            state = "实时注入已回退 JSON";
            var why = jsonOnly[0].Message;
            detail = (why.Length > 0 ? why : "这个窗口暂不支持实时写入") + " · 启动时仍会通过 JSON 生效";
            dot = Pal.Accent;
        }
        else
        {
            state = stopped > 0 ? "窗口已结束" : "实时注入待命";
            detail = stopped > 0 ? "实时注入已停止；新窗口启动时会自动接管" : "启动极光窗口后自动扫描并写入 FastFlag";
        }
        FFlagDot.Fill = dot;
        FFlagState.Text = state;
        FFlagDetail.Text = detail;
        FFlagRescanBtn.IsEnabled = snaps.Any(x => x.Phase is FFlagLivePhase.Active or FFlagLivePhase.Scanning or FFlagLivePhase.Waiting);
        var tip = string.Join("\n", snaps.Select(x => $"PID {x.Pid} · {PhaseText(x.Phase)} · {x.Applied}/{x.Total} 项 · {x.Message}"));
        if (fflags.Logs.Count > 0) tip += "\n\n" + string.Join("\n", fflags.Logs.TakeLast(24));
        FFlagStatusBar.ToolTip = tip.Length > 0 ? tip : null;
    }
    static string PhaseText(FFlagLivePhase phase) => phase switch
    {
        FFlagLivePhase.Waiting => "等待进程就绪",
        FFlagLivePhase.Scanning => "正在扫描",
        FFlagLivePhase.Active => "已生效",
        FFlagLivePhase.JsonOnly => "仅 JSON",
        FFlagLivePhase.Failed => "失败",
        FFlagLivePhase.Stopped => "已停止",
        _ => phase.ToString(),
    };
    void SaveFlags_Click(object s, RoutedEventArgs e)
    {
        if (Launcher.CheckFlags(FlagsBox.Text) is { } err) { Toast(err, true); return; }
        SaveFlags();
        var live = fflags.Snapshots.Any(x => x.Phase == FFlagLivePhase.Active);
        Toast(live ? "已保存，正在同步到开着的窗口" : "已保存，启动窗口时生效");
    }
    void ImportFlags_Click(object s, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = "选一个 FastFlag 文件", Filter = "FastFlag|*.json;*.txt" };
        if (d.ShowDialog(this) != true) return;
        try
        {
            if (new FileInfo(d.FileName).Length > 1 << 20) { Toast("这个文件太大，不像 FastFlag", true); return; }
            var t = File.ReadAllText(d.FileName);
            if (Launcher.CheckFlags(t) is { } err) { Toast(err, true); return; }
            FlagsBox.Text = t;
            Toast("导入好了，点“保存”才会生效");
        }
        catch (Exception ex) { Toast(ex.Message, true); }
    }
    // ================= 阻止 Roblox 截图 / 录像目录 =================
    int captureTick;
    /// <summary>开关开着时，每隔约 10 秒确认一次阻止还在（Roblox 或别的程序可能删掉目录再重建）。</summary>
    void KeepCaptureFolders()
    {
        if (!settings.BlockScreenshots && !settings.BlockVideos) return;
        if (++captureTick % 5 != 0) return;
        try { CaptureFolders.Ensure(settings); } catch { }
        ShowCaptureFolders();
    }
    void ShowCaptureFolders()
    {
        BlockShotText.Text = CaptureText(CaptureFolders.Kind.Screenshots, settings.BlockScreenshots);
        BlockVideoText.Text = CaptureText(CaptureFolders.Kind.Videos, settings.BlockVideos);
    }
    static string CaptureText(CaptureFolders.Kind k, bool on)
    {
        var dir = CaptureFolders.PathOf(k);
        if (!on) return dir + "\n没有阻止";
        return dir + (CaptureFolders.IsBlocked(k) ? "\n已阻止写入新文件" : "\n阻止没有生效");
    }
    void BlockShot_Click(object s, RoutedEventArgs e) => SetCaptureBlock(CaptureFolders.Kind.Screenshots, BlockShotSwitch.IsChecked == true);
    void BlockVideo_Click(object s, RoutedEventArgs e) => SetCaptureBlock(CaptureFolders.Kind.Videos, BlockVideoSwitch.IsChecked == true);
    void SetCaptureBlock(CaptureFolders.Kind k, bool on)
    {
        var shot = k == CaptureFolders.Kind.Screenshots;
        string? err;
        if (shot) { var created = settings.BlockScreenshotsCreated; err = CaptureFolders.Apply(k, on, ref created); settings.BlockScreenshotsCreated = created; }
        else { var created = settings.BlockVideosCreated; err = CaptureFolders.Apply(k, on, ref created); settings.BlockVideosCreated = created; }
        var done = err == null;
        if (shot) settings.BlockScreenshots = done ? on : !on; else settings.BlockVideos = done ? on : !on;
        if (!done)
        {
            if (shot) BlockShotSwitch.IsChecked = !on; else BlockVideoSwitch.IsChecked = !on;
        }
        settings.Save();
        ShowCaptureFolders();
        var name = shot ? "截图目录" : "录像目录";
        if (!done) Toast($"{name}没改成：{err}", true);
        else Toast(on ? $"已阻止 Roblox {name}，已有的文件没有删除" : $"已恢复 Roblox {name}");
    }

    void OpenFolder_Click(object s, RoutedEventArgs e) { Directory.CreateDirectory(Paths.Root); Process.Start("explorer.exe", $"\"{Paths.Root}\""); }

    // ================= 通用 =================
    static T Vm<T>(object s) => (T)((FrameworkElement)s).DataContext;
    void Nav_Checked(object s, RoutedEventArgs e)
    {
        if (PageHome == null || PageSet == null) return;
        foreach (var (nav, page) in new (RadioButton, FrameworkElement)[] { (NavHome, PageHome), (NavAcc, PageAcc), (NavVer, PageVer), (NavFlag, PageFlag), (NavWin, PageWin), (NavSet, PageSet) })
            page.Visibility = nav.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavVer.IsChecked == true) LoadVersions();
    }
    void GoAccounts_Click(object s, RoutedEventArgs e) => NavAcc.IsChecked = true;
    void GoVersions_Click(object s, RoutedEventArgs e) => NavVer.IsChecked = true;
    void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    // ================= 缩小到系统托盘 =================
    TrayIcon? tray;
    bool inTray;
    WindowState stateBeforeTray = WindowState.Normal;
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized) HideToTray();
        else if (!inTray) stateBeforeTray = WindowState;
    }
    /// <summary>缩小后从任务栏隐藏，只在托盘留一个图标。</summary>
    void HideToTray()
    {
        if (inTray) return;
        inTray = true;
        tray ??= new TrayIcon(this, RestoreFromTray, ExitFromTray);
        ShowInTaskbar = false;
        Hide();
        tray.Visible = true;
    }
    void RestoreFromTray()
    {
        if (inTray)
        {
            inTray = false;
            if (tray != null) tray.Visible = false;
            ShowInTaskbar = true;
            Show();
            WindowState = stateBeforeTray == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
    }
    /// <summary>托盘里退出：先把窗口显示出来，再用和关闭按钮相同的关闭流程（开着 Roblox 窗口时会确认）。</summary>
    void ExitFromTray()
    {
        RestoreFromTray();
        Close();
    }
    void Max_Click(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void CloseBtn_Click(object s, RoutedEventArgs e) => Close();
    public void BringUp()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(BringUp); return; }
        RestoreFromTray();
    }

    bool sure;
    protected override async void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!sure && windows.Count > 0 && Overlay.Visibility != Visibility.Visible)
        {
            e.Cancel = true;
            if (await Ask("退出极光？", "Roblox 窗口还开着。退出后新开的窗口会互相顶掉。只是不想看到它的话，最小化就行。", "退出")) { sure = true; Close(); }
            return;
        }
        if (busy) { e.Cancel = true; Toast("还在忙，请等它做完再退出。", true); return; }
        timer.Stop();
        download?.Cancel();
        try { if (windows.Count == 0) LoginFile.Restore(); else LoginFile.Release(); } catch { }
        MultiLock.Release();
        cleaner?.Dispose();
        fflags.Dispose();
        tray?.Dispose();
        tray = null;
    }

    CancellationTokenSource? toastTimer;
    public async void Toast(string text, bool bad = false)
    {
        toastTimer?.Cancel();
        var t = toastTimer = new();
        ToastText.Text = text;
        ToastBox.BorderBrush = bad ? Pal.Bad : Pal.Line;
        ToastBox.Visibility = Visibility.Visible;
        try { await Task.Delay(bad ? 6000 : 3500, t.Token); ToastBox.Visibility = Visibility.Collapsed; } catch (OperationCanceledException) { }
    }

    TaskCompletionSource<bool>? dialog;
    Task<bool> Ask(string title, string body, string? yes, string? no = "取消", string? input = null, string? hint = null)
    {
        dialog?.TrySetResult(false);
        dialog = new();
        DlgTitle.Text = title;
        DlgBody.Text = body;
        DlgBody.Visibility = body == "" ? Visibility.Collapsed : Visibility.Visible;
        DlgInput.Tag = hint;
        DlgYes.Content = yes; DlgYes.Visibility = yes == null ? Visibility.Collapsed : Visibility.Visible;
        DlgNo.Content = no; DlgNo.Visibility = no == null ? Visibility.Collapsed : Visibility.Visible;
        DlgInput.Visibility = input == null ? Visibility.Collapsed : Visibility.Visible;
        DlgInput.Text = input ?? "";
        Overlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() => (input != null ? (UIElement)DlgInput : yes != null ? DlgYes : DlgNo).Focus());
        return dialog.Task;
    }
    void CloseDialog(bool r) { Overlay.Visibility = Visibility.Collapsed; var d = dialog; dialog = null; d?.TrySetResult(r); }
    void DlgYes_Click(object s, RoutedEventArgs e) => CloseDialog(true);
    void DlgNo_Click(object s, RoutedEventArgs e) => CloseDialog(false);
    void Overlay_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) CloseDialog(false);
        else if (e.Key == Key.Enter && DlgInput.IsKeyboardFocused) CloseDialog(true);
    }

#if DEBUG
    /// <summary>把每一页画成图片，只用来检查界面。</summary>
    public async Task RenderPages(string dir)
    {
        Directory.CreateDirectory(dir);
        Left = -5000; Top = 0; WindowStartupLocation = WindowStartupLocation.Manual; ShowInTaskbar = false;
        Show();
        async Task Shot(string name)
        {
            await Task.Delay(250);
            var r = new RenderTargetBitmap((int)Root.ActualWidth, (int)Root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            r.Render(Root);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(r));
            using var f = File.Create(Path.Combine(dir, name + ".png")); enc.Save(f);
        }
        await Task.Delay(800);
        timer.Stop();
        await Shot("0-empty");
        (string, string, bool?)[] demo = { ("demo_one", "主号", true), ("demo_two", "小号一", true), ("demo_three", "", null), ("a_very_long_demo_username", "", false), ("demo_five", "挂机用的号，备注特别特别长", true) };
        int i = 0;
        if (Environment.GetEnvironmentVariable("PODSTRAP_FACES") is { } fd) { Directory.CreateDirectory(Paths.AvatarDir); foreach (var p in Directory.GetFiles(fd, "*.png")) File.Copy(p, Path.Combine(Paths.AvatarDir, Path.GetFileName(p)), true); }
        foreach (var (n, note, ok) in demo)
        {
            AddVm(new Account { Id = ++i, Name = n, DisplayName = "昵称" + i, Note = note });
            accounts[^1].Valid = ok; accounts[^1].Refresh(); accounts[^1].LoadFace();
        }
        accounts[0].Selected = accounts[1].Selected = true; accounts[4].Running = true; accounts[4].Refresh();
        await Shot("1-home");
        NavAcc.IsChecked = true; await Shot("2-accounts");
        AddMenu.IsOpen = true; await Task.Delay(500);
        { var r = new RenderTargetBitmap(292, 260, 96, 96, PixelFormats.Pbgra32); r.Render(AddMenuBox); var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(r)); using var f = File.Create(Path.Combine(dir, "2b-menu.png")); enc.Save(f); }
        AddMenu.IsOpen = false;
        latestHash = "version-dad5a61e875c45b3"; latestVersion = "0.749.0.7491426";
        settings.Remember("version-7f3b91c04de2a865", "0.747.0.7471481"); settings.Known[^1].Released = new DateTime(2026, 11, 30, 23, 1, 13);
        settings.Remember("version-70bb79661b974de9", "0.750.0.7502041"); settings.Known[^1].Released = new DateTime(2026, 12, 7, 23, 27, 9);
        settings.Remember("version-c1f9d027352b4852", "0.751.0.7511602");
        settings.Remember(latestHash, "0.751.0.7511608"); settings.Known[^1].Released = new DateTime(2026, 12, 29, 9, 17, 7);
        NavVer.IsChecked = true;
        VerList.ItemsSource = new[] { new VerVm(new("version-dad5a61e875c45b3", "0.749.0.7491426", "官方", "x"), false, latestHash, false, new DateTime(2026, 12, 29)), new VerVm(new("version-2c6fd5e09aaf4cfa", "0.748.0.7481526", "极光", "y"), true, latestHash, false, new DateTime(2026, 12, 7)), new VerVm(new("version-2c6fd5e09aaf4cfa", "0.748.0.7481526", "Bloxstrap", "z"), false, latestHash, true, new DateTime(2026, 12, 7)) };
        DlPanel.Visibility = Visibility.Visible; DlBar.Value = 0.46; DlText.Text = "正在下载  104 / 229 MB";
        await Shot("3-versions");
        NavWin.IsChecked = true; WinEmpty.Visibility = Visibility.Collapsed;
        WinList.ItemsSource = new[] { new WinVm(new(1234, "", "", true, DateTime.Now, 900L << 20), "demo_one", accounts[0], 2), new WinVm(new(2345, "", "", false, DateTime.Now, 120L << 20), "Roblox") };
        await Shot("4-windows");
        NavFlag.IsChecked = true; PickFlag(FlagOptions.All[2], 1); PickFlag(FlagOptions.All[3], 1); PickFlag(FlagOptions.All[5], 1); await Shot("4b-flags"); FlagScroll.ScrollToEnd(); await Shot("4c-flags-end");
        FlagScroll.ScrollToHome(); Height = 940; await Shot("4d-flags-quality");
        Width = 900; Height = 840; await Shot("4e-flags-small");
        Width = 1080; Height = 720;
        NavSet.IsChecked = true; await Shot("5-settings");
        PageSet.ScrollToVerticalOffset(330); await Shot("5b-cursor"); PageSet.ScrollToEnd(); ShowVersion("9.9.9"); await Shot("5g-end"); ShowVersion(null); PageSet.ScrollToVerticalOffset(330);
        PickFont("simkai.ttf"); await Shot("5e-font");
        settings.FontCustom = FontDesign.Import(@"C:\Windows\Fonts\comic.ttf"); PickFont(settings.FontCustom); await Shot("5f-font"); PageSet.ScrollToVerticalOffset(520);
        if (Environment.GetEnvironmentVariable("PODSTRAP_CURSOR") is { } cf) { CursorDesign.Import(cf); PickCursor(CursorDesign.Custom); CursorSlider.Value = 150; await Shot("5c-custom"); }
        Width = 900; await Shot("5d-small"); Width = 1080;
        _ = Ask("需要先关闭 Roblox", "已经开着的窗口会和账号窗口串号。\n会关闭 2 个（包括在后台的），没保存的游戏进度可能会丢。", "关闭并继续"); await Shot("6-dialog");
        CloseDialog(false); NavHome.IsChecked = true; Toast("没认出这个游戏。请填数字 ID，或粘贴游戏链接、私服链接。", true);
        Width = 900; Height = 600; await Shot("7-small");
        windows = new();
    }
#endif
}
