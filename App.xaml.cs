using System.IO;
using System.IO.Pipes;
using System.Windows;
using Podstrap.Core;
namespace Podstrap;

public partial class App : Application
{
    static readonly string Id = "Podstrap-" + Environment.UserName + (Paths.Testing ? "-test" : "");
    Mutex? single;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 3 && e.Args[0] == CleanHelper.Arg && int.TryParse(e.Args[2], out var parent))
        {   // 只负责清理内存的小进程，不显示窗口
            try { CleanHelper.Serve(e.Args[1], parent, MemClean.Run); } catch { }
            Shutdown();
            return;
        }
#if DEBUG
        if (e.Args.Length == 2 && e.Args[0] == "--weblogin-test") { File.WriteAllText(Path.Combine(Directory.CreateDirectory(e.Args[1]).FullName, "web.txt"), WebLogin.SelfTest(e.Args[1])); Shutdown(); return; }
#endif
        var arg = e.Args.FirstOrDefault(Launcher.ValidArg);
        single = new Mutex(true, @"Local\" + Id, out var first);
        if (!first)
        {   // 已经开着：把网页传来的启动请求交给它，自己退出
            try
            {
                using var c = new NamedPipeClientStream(".", Id, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                c.Connect(3000);
                using var w = new StreamWriter(c);
                w.WriteLine(arg ?? "show");
            }
            catch { }
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, x) => { x.Handled = true; (MainWindow as MainWindow)?.Toast("出错了：" + x.Exception.Message, true); };
        var win = new MainWindow();
        MainWindow = win;
#if DEBUG
        if (e.Args.Length == 2 && e.Args[0] == "--render") { await win.RenderPages(e.Args[1]); Shutdown(); return; }
#endif
        win.Show();
        _ = Listen(win);
        if (arg != null) await win.LaunchFromWeb(arg);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        base.OnExit(e);
        if (!Podstrap.MainWindow.Restarting) return; // 这时窗口已经关了，所以标记是静态的
        single?.Dispose(); // 先放开，不然新开的会以为极光还开着
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false }); } catch { }
    }

    static async Task Listen(MainWindow win)
    {
        while (true)
            try
            {
                using var s = new NamedPipeServerStream(Id, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await s.WaitForConnectionAsync();
                using var r = new StreamReader(s);
                var line = await r.ReadLineAsync();
                win.BringUp();
                if (line != null && Launcher.ValidArg(line)) _ = win.LaunchFromWeb(line);
            }
            catch { await Task.Delay(500); }
    }
}
