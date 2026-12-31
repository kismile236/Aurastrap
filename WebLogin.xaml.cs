using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Podstrap.Core;
namespace Podstrap;

/// <summary>
/// 在 Roblox 官网登录来添加账号。账号密码只输入到官网，极光只在登录成功后取登录凭证。
/// 用无痕模式：每次打开都是没登录的状态，关掉后不留记录，也不影响正在玩的窗口。
/// </summary>
public partial class WebLogin : Window
{
    const string Page = "https://www.roblox.com/login";
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(1) };
    bool checking, closed;
    string rejected = "";
    /// <summary>登录好的账号；没登录就关掉了是 null。</summary>
    public Account? Result { get; private set; }
    /// <summary>核对登录凭证是哪个号的，测试时会换掉。</summary>
    public Func<string, Task<Account?>> Verify = RobloxApi.VerifyAsync;

    public WebLogin()
    {
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 20);
        poll.Tick += async (_, _) => await Check();
        Loaded += async (_, _) => await Open();
        Closed += (_, _) => { closed = true; poll.Stop(); Web.Dispose(); };
    }

    async Task Open()
    {
        RetryBtn.Visibility = Visibility.Collapsed;
        StatusText.Text = "正在打开登录网页…";
        try
        {
            if (Web.CoreWebView2 == null)
            {
                Directory.CreateDirectory(Paths.WebLogin);
                var env = await CoreWebView2Environment.CreateAsync(null, Paths.WebLogin);
                var o = env.CreateCoreWebView2ControllerOptions();
                o.IsInPrivateModeEnabled = true;
                await Web.EnsureCoreWebView2Async(env, o);
                if (closed) return;
                var c = Web.CoreWebView2!;
                c.Settings.AreDevToolsEnabled = false;
                c.Settings.IsPasswordAutosaveEnabled = false;
                c.Settings.IsGeneralAutofillEnabled = false;
                c.SourceChanged += (_, _) => HostText.Text = Uri.TryCreate(c.Source, UriKind.Absolute, out var u) ? u.Host : "";
                c.NavigationCompleted += (_, e) =>
                {
                    if (e.IsSuccess) { Web.Visibility = Visibility.Visible; poll.Start(); }
                    else if (Web.Visibility != Visibility.Visible) Fail("网页打不开，请检查网络或加速器。");
                };
            }
            Web.CoreWebView2!.Navigate(Page);
        }
        catch (WebView2RuntimeNotFoundException) { Fail("这台电脑没有 Edge WebView2 组件，请先从微软官网安装，或者改用“在 Roblox 里登录”。"); }
        catch (Exception e) when (!closed) { Fail("网页打不开：" + e.Message); }
        catch (Exception) { } // 还没打开就关掉了
    }
    void Fail(string why) { StatusText.Text = why; RetryBtn.Visibility = Visibility.Visible; }

    async Task Check()
    {
        if (checking || closed) return;
        checking = true;
        try
        {
            var all = await Web.CoreWebView2.CookieManager.GetCookiesAsync("https://www.roblox.com/");
            var c = all.FirstOrDefault(x => x.Name == ".ROBLOSECURITY")?.Value;
            if (string.IsNullOrEmpty(c) || c == rejected) return;
            var a = await Verify(c);
            if (closed) return;
            if (a == null) { rejected = c; return; } // 还没登录完
            Result = a;
            DialogResult = true;
        }
        catch { } // 网络断了一下，下一秒再试
        finally { checking = false; }
    }
    async void Retry_Click(object s, RoutedEventArgs e) => await Open();
    void Close_Click(object s, RoutedEventArgs e) => Close();

#if DEBUG
    /// <summary>检查用：打开真的登录网页，再放一个假凭证，看能不能取到。不登录任何账号。</summary>
    public static string SelfTest(string dir)
    {
        Directory.CreateDirectory(dir);
        string got = "";
        var w = new WebLogin { WindowStartupLocation = WindowStartupLocation.Manual, Left = -3000, Top = 0, ShowActivated = false };
        w.Verify = c => { got = c; return Task.FromResult<Account?>(new Account { Id = 1, Name = "test" }); };
        var log = "";
        _ = w.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                for (int i = 0; i < 80 && w.Web.Visibility != Visibility.Visible; i++) await Task.Delay(500);
                await Task.Delay(3500);
                log = $"{w.HostText.Text} | {w.StatusText.Text} | shown={w.Web.Visibility} | early={got != ""}";
                using (var f = File.Create(Path.Combine(dir, "web.png"))) await w.Web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, f);
                var m = w.Web.CoreWebView2.CookieManager;
                var k = m.CreateCookie(".ROBLOSECURITY", "FAKE-TEST", ".roblox.com", "/");
                k.IsHttpOnly = k.IsSecure = true;
                m.AddOrUpdateCookie(k);
                await Task.Delay(4000);
                if (!w.closed) w.Close();
            }
            catch (Exception e) { log += " ERR " + e.Message; if (!w.closed) w.Close(); }
        });
        w.ShowDialog();
        return $"{log} | cookie={got} | result={w.Result?.Name}";
    }
#endif
}
