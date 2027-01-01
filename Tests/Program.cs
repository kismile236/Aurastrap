// 离线测试：只用临时目录、假账号和本机假服务器，不碰真实 Roblox、登录和注册表里的真实项。
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Podstrap.Core;

if (Environment.GetEnvironmentVariable("PODSTRAP_HOME") == null || !Paths.Testing) { Console.WriteLine("必须设置测试目录"); return 2; }
if (args.Length == 1) { foreach (var f in Directory.GetFiles(args[0], "*_Player_*_last.log").Where(f => !f.Contains("Crash")).OrderByDescending(File.GetCreationTime).Take(12)) { using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var sr = new StreamReader(fs); Console.WriteLine($"  {Path.GetFileName(f)[^14..^9]} {File.GetCreationTime(f):MM-dd HH:mm} -> {Launcher.ReadLogin(sr.ReadToEnd()) ?? "不能确定"}"); } return 0; }
if (args.Length == 2 && args[0] == "drops") // 用真实日志检查会不会误判掉线，只读
{
    foreach (var f in Directory.GetFiles(args[1], "*_Player_*_last.log").Where(f => !f.Contains("Crash")))
    {
        using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var sr = new StreamReader(fs);
        var glog = new GameLog(); var hit = 0; var t = DateTime.MinValue;
        while (sr.ReadLine() is { } l)
        {
            if (l.IndexOf(',') is > 15 and < 40 and var c && DateTime.TryParse(l[..c], null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var at)) { t = at; if (glog.Dropped(t)) hit++; }
            glog.Feed(l, t);
        }
        Console.WriteLine($"{Path.GetFileName(f)[20..45]} 误判 {hit}，结尾算掉线 {glog.Dropped(t.AddHours(1))}，地图 {glog.Place}，换过游戏 {glog.Moved}");
    }
    return 0;
}
int pass = 0, fail = 0;
void Ok(bool c, string name) { if (c) pass++; else { fail++; Console.WriteLine("FAIL " + name); } }
async Task Throws(Func<Task> f, string part, string name)
{
    try { await f(); Ok(false, name + "（没有报错）"); }
    catch (Exception e) { Ok(e.Message.Contains(part), $"{name}：{e.GetType().Name} {e.Message}"); }
}

// ---- 假安装服务器 ----
var files = new Dictionary<string, byte[]>(); var hits = new Dictionary<string, int>(); var failFirst = new HashSet<string>(); var slow = false;
var srv = new HttpListener(); int port = 0;
for (port = 18650; ; port++) try { srv = new HttpListener(); srv.Prefixes.Add($"http://127.0.0.1:{port}/"); srv.Start(); break; } catch when (port < 18700) { }
Environment.SetEnvironmentVariable("PODSTRAP_CDN", $"http://127.0.0.1:{port}");
_ = Task.Run(async () =>
{
    while (true)
    {
        var c = await srv.GetContextAsync();
        _ = Task.Run(async () =>
        {
            var k = c.Request.Url!.AbsolutePath.TrimStart('/');
            lock (hits) hits[k] = hits.GetValueOrDefault(k) + 1;
            try
            {
                bool bad; lock (failFirst) bad = failFirst.Remove(k);
                if (bad) c.Response.StatusCode = 500;
                else if (files.TryGetValue(k, out var b)) { c.Response.AddHeader("Last-Modified", "Mon, 07 Dec 2026 23:27:09 GMT"); if (c.Request.HttpMethod == "HEAD") { c.Response.Close(); return; } if (slow && k.EndsWith(".zip")) await Task.Delay(4000); await c.Response.OutputStream.WriteAsync(b); }
                else c.Response.StatusCode = 404;
                c.Response.Close();
            }
            catch { }
        });
    }
});
byte[] Zip(params (string, string)[] es) { var m = new MemoryStream(); using (var z = new ZipArchive(m, ZipArchiveMode.Create, true)) foreach (var (n, t) in es) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(t); } return m.ToArray(); }
byte[] ZipBytes(params (string, byte[])[] es) { var m = new MemoryStream(); using (var z = new ZipArchive(m, ZipArchiveMode.Create, true)) foreach (var (n, t) in es) { using var w = z.CreateEntry(n).Open(); w.Write(t); } return m.ToArray(); }
void Publish(string hash, Dictionary<string, byte[]> pk, string? corrupt = null)
{
    var sb = new StringBuilder("v0\r\n");
    foreach (var (n, b) in pk) { files[$"{hash}-{n}"] = n == corrupt ? b.Select(x => (byte)(x ^ 1)).ToArray() : b; sb.Append($"{n}\r\n{Convert.ToHexString(MD5.HashData(b)).ToLower()}\r\n{b.Length}\r\n{b.Length * 2}\r\n"); }
    files[$"{hash}-rbxPkgManifest.txt"] = Encoding.UTF8.GetBytes(sb.ToString());
}
Dictionary<string, byte[]> Good() => new() { ["RobloxApp.zip"] = Zip(("RobloxPlayerBeta.exe", "fake"), ("RobloxPlayerBeta.dll", "fake")), ["content-fonts.zip"] = Zip(("a\\b.ttf", "x"), ("sub\\", "")), ["content-textures3.zip"] = Zip(("t.dds", "x")), ["RobloxPlayerInstaller.exe"] = new byte[] { 1 } };
var prog = new Progress<InstallProgress>(); var none = CancellationToken.None;

// ---- 安装 ----
var h1 = "version-" + new string('1', 16);
Publish(h1, Good()); failFirst.Add($"{h1}-content-fonts.zip");
var v1 = await Installer.InstallAsync(h1, prog, none);
Ok(File.Exists(Path.Combine(v1.Dir, "RobloxPlayerBeta.exe")), "装好主程序");
Ok(File.Exists(Path.Combine(v1.Dir, @"content\fonts\a\b.ttf")), "反斜杠路径解到正确位置");
Ok(File.Exists(Path.Combine(v1.Dir, @"PlatformContent\pc\textures\t.dds")), "平台材质解到正确位置");
Ok(File.Exists(Path.Combine(v1.Dir, "AppSettings.xml")), "写入 AppSettings");
Ok(!File.Exists(Path.Combine(v1.Dir, "RobloxPlayerInstaller.exe")) && !hits.ContainsKey($"{h1}-RobloxPlayerInstaller.exe"), "不下载安装器");
Ok(hits[$"{h1}-content-fonts.zip"] == 2, "失败一次会自动重试");
Ok(!Directory.Exists(Path.Combine(Paths.Downloads, h1)) && !Directory.Exists(v1.Dir + ".partial"), "装完清理临时文件");
Ok(v1.Managed && VersionStore.Installed().Any(x => x.Hash == h1), "出现在版本列表");
await Throws(() => Installer.InstallAsync(h1, prog, none), "已经下载过", "重复安装会拒绝");
await Throws(() => Installer.InstallAsync("version-" + new string('2', 16), prog, none), "没有这个版本", "不存在的版本");
var h3 = "version-" + new string('3', 16); var g3 = Good(); Publish(h3, g3, "content-fonts.zip");
await Throws(() => Installer.InstallAsync(h3, prog, none), "校验不通过", "文件被篡改会停止");
Ok(!Directory.Exists(Path.Combine(Paths.Versions, h3)), "失败不留半成品");
Publish(h3, g3); var b3 = hits[$"{h3}-RobloxApp.zip"]; await Installer.InstallAsync(h3, prog, none);
Ok(hits[$"{h3}-RobloxApp.zip"] == b3, "续传不重复下载已完成的");
var h4 = "version-" + new string('4', 16); var evil = Good(); evil["shaders.zip"] = Zip((@"..\..\..\evil.txt", "x")); Publish(h4, evil);
await Throws(() => Installer.InstallAsync(h4, prog, none), "越界", "压缩包越界会停止");
Ok(!Directory.EnumerateFiles(Paths.Root, "evil.txt", SearchOption.AllDirectories).Any() && !File.Exists(Path.Combine(Path.GetDirectoryName(Paths.Root)!, "evil.txt")), "越界文件没写出来");
var h5 = "version-" + new string('5', 16); var unk = Good(); unk["new-thing.zip"] = Zip(("x", "x")); Publish(h5, unk);
await Throws(() => Installer.InstallAsync(h5, prog, none), "不认识的组件", "未知组件会停止");
var h6 = "version-" + new string('6', 16); Publish(h6, new() { ["RobloxStudio.zip"] = Zip(("x", "x")) });
await Throws(() => Installer.InstallAsync(h6, prog, none), "不是 Windows 玩家版", "Studio 编号会拒绝");
await Throws(() => Installer.InstallAsync(@"..\x", prog, none), "编号不对", "非法编号");
var h7 = "version-" + new string('7', 16); Publish(h7, Good()); slow = true; var cts = new CancellationTokenSource(600);
try { await Installer.InstallAsync(h7, prog, cts.Token); Ok(false, "取消下载"); } catch (OperationCanceledException) { Ok(true, "取消下载"); }
slow = false; Ok(!Directory.Exists(Path.Combine(Paths.Versions, h7)), "取消不留半成品");
Ok(Installer.ParseManifest("v0\nA.zip\n" + new string('a', 32) + "\n1\n2\n").Count == 1, "清单解析");
await Throws(() => Task.Run(() => Installer.ParseManifest("<html>")), "不认识", "错误清单");
await Throws(() => Task.Run(() => Installer.ParseManifest("v0\n..\\x.zip\n" + new string('a', 32) + "\n1\n2")), "异常", "清单里的恶意文件名");
// 真实清单（编译时的 0.749）里的包名都要认识
foreach (var n in "RobloxApp.zip content-avatar.zip content-configs.zip content-fonts.zip content-models.zip content-sky.zip content-sounds.zip shaders.zip ssl.zip content-textures2.zip content-textures3.zip content-terrain.zip content-platform-fonts.zip content-platform-dictionaries.zip extracontent-places.zip extracontent-luapackages.zip extracontent-translations.zip extracontent-models.zip extracontent-textures.zip WebView2.zip WebView2RuntimeInstaller.zip".Split(' ')) Ok(Installer.Map.ContainsKey(n), "认识 " + n);

// ---- 多开槽位 ----
var s1 = Launcher.FreeSlot(v1.Dir, Array.Empty<string>());
var s2 = Launcher.FreeSlot(v1.Dir, new[] { Path.Combine(s1, "RobloxPlayerBeta.exe") });
Ok(s1 != s2 && File.Exists(Path.Combine(s2, "RobloxPlayerBeta.exe")), "每个窗口路径不同");
Ok(Launcher.FreeSlot(v1.Dir, Array.Empty<string>()) == s1, "空闲槽位会复用");
// 用真的进程从联接目录启动：必须认出启动路径，而不是真实路径（1.0.1 在这里出过错）
var jr = Path.Combine(Paths.Root, "jt", "real"); var jl = Path.Combine(Paths.Root, "jt", "link"); Directory.CreateDirectory(jr);
File.Copy(@"C:\Windows\System32\PING.EXE", Path.Combine(jr, "RobloxPlayerBeta.exe")); Launcher.EnsureJunction(jl, jr);
using (var pg = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(jl, "RobloxPlayerBeta.exe"), "-n 5 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!)
{
    await Task.Delay(600); var lp = RobloxProcesses.LaunchPath(pg);
    Ok(lp.Equals(Path.Combine(jl, "RobloxPlayerBeta.exe"), StringComparison.OrdinalIgnoreCase), "认出真实进程的启动路径：" + lp); pg.Kill();
}
Ok(Launcher.RobloxMutexName(@"C:\Users\A\x\RobloxPlayerBeta.exe") == "C:_Users_A_x_RobloxPlayerBeta.exe.mtx", "锁的名字和 Roblox 一致");
using (var rm = new Mutex(false, Launcher.RobloxMutexName(Path.Combine(s1, "RobloxPlayerBeta.exe")))) Ok(Launcher.FreeSlot(v1.Dir, Array.Empty<string>()) == s2, "Roblox 占着锁的槽位会跳过");
// 新旧文件混装
var h8 = "version-" + new string('8', 16); var g8 = Good(); g8["RobloxApp.zip"] = ZipBytes(("RobloxPlayerBeta.exe", File.ReadAllBytes(@"C:\Windows\System32\timeout.exe")), ("RobloxPlayerBeta.dll", new byte[] { 1 }));
Publish(h8, g8); var v8 = await Installer.InstallAsync(h8, prog, none);
Ok(!VersionStore.Mixed(v8, new[] { new KnownVersion { Hash = h8, Version = v8.Version } }) && VersionStore.Mixed(v8, new[] { new KnownVersion { Hash = h8, Version = "0.1.2.3" } }) && !VersionStore.Mixed(v8, Array.Empty<KnownVersion>()), "认出新旧混装");
Ok(await Installer.ReleasedAsync(h8) == new DateTime(2026, 12, 7, 23, 27, 9) && await Installer.ReleasedAsync("version-0000000000000000") == null && await Installer.ReleasedAsync("../x") == null, "查得到发布时间，没有的返回空"); Ok(v8.Id.Length == 16 && VersionStore.NormalizeHash(v8.Id) == h8, "显示的 ID 能直接拿来下载");
var k8 = new Settings(); k8.Remember(h8, "错的"); k8.Remember(h8, "0.1", official: true); Ok(k8.Known.Single().Version == "0.1", "以官方版本号为准");
var h3v = VersionStore.Installed().First(x => x.Hash == h3);
Launcher.EnsureJunction(s2, h3v.Dir); Ok(new DirectoryInfo(s2).ResolveLinkTarget(true)!.FullName.TrimEnd('\\') == h3v.Dir, "联接会改指向");
Ok(File.Exists(Path.Combine(v1.Dir, "RobloxPlayerBeta.exe")), "改联接不动原文件");
VersionStore.Delete(v1); Ok(!Directory.Exists(v1.Dir) && !Directory.Exists(s1), "删除版本和它的联接");
Ok(File.Exists(Path.Combine(h3v.Dir, "RobloxPlayerBeta.exe")), "删除不影响别的版本");
await Throws(() => Task.Run(() => VersionStore.Delete(h3v with { Source = "官方" })), "只能删除", "不能删官方版本");
await Throws(() => Task.Run(() => VersionStore.Delete(h3v with { Dir = Paths.RobloxRoot })), "只能删除", "不能删别的目录");
Ok(Launcher.ValidArg("roblox-player:1+x") && Launcher.ValidArg("roblox://experiences/start?placeId=1") && !Launcher.ValidArg("calc.exe") && !Launcher.ValidArg("roblox:\" --x"), "启动参数检查");
MultiLock.Name = "Podstrap_test_" + Environment.ProcessId;
using (var ev = new EventWaitHandle(false, EventResetMode.ManualReset, MultiLock.Name)) Ok(!MultiLock.Acquire(), "Roblox 先占锁时识别出来");
using (var mu = new Mutex(false, MultiLock.Name)) { Ok(MultiLock.Acquire(), "别的多开程序占锁时照常可用"); MultiLock.Release(); }
Ok(MultiLock.Acquire() && MultiLock.Active, "正常占锁"); MultiLock.Release();

// ---- 登录文件 ----
var orig = Encoding.UTF8.GetBytes("{\"original\":true}");
Directory.CreateDirectory(Path.GetDirectoryName(Paths.CookieFile)!); File.WriteAllBytes(Paths.CookieFile, orig);
LoginFile.Set("FAKE_ONE"); Ok(LoginFile.ReadCookie() == "FAKE_ONE", "换成第一个号");
bool blocked; try { File.WriteAllText(Paths.CookieFile, "x"); blocked = false; } catch (IOException) { blocked = true; } Ok(blocked, "锁住时写不进去");
LoginFile.Set("FAKE_TWO"); Ok(LoginFile.ReadCookie() == "FAKE_TWO", "换成第二个号");
LoginFile.Set(null); Ok(LoginFile.ReadCookie() == null, "空登录");
Ok(File.ReadAllBytes(Paths.LoginBackup).SequenceEqual(orig), "备份始终是原来的登录");
LoginFile.Release(); LoginFile.Recover(true); Ok(LoginFile.HasBackup && File.ReadAllBytes(Paths.LoginBackup).SequenceEqual(orig), "崩溃后有窗口：保留备份");
LoginFile.Release(); LoginFile.Recover(false); Ok(File.ReadAllBytes(Paths.CookieFile).SequenceEqual(orig) && !LoginFile.HasBackup, "崩溃后没窗口：自动还原");
File.Delete(Paths.CookieFile); LoginFile.Set("FAKE"); LoginFile.Restore(); Ok(!File.Exists(Paths.CookieFile) && !LoginFile.HasBackup, "原来没登录：还原成没有");
LoginFile.Set(null, false); File.WriteAllText(Paths.CookieFile, "ok"); Ok(true, "添加账号时允许写入"); LoginFile.Restore();

// ---- 登录检测 ----
File.WriteAllText(Paths.CookieFile, "a"); var s0 = LoginFile.Stamp();
using (var ex = new FileStream(Paths.CookieFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Ok(LoginFile.Stamp() == s0, "Roblox 独占文件时也能看修改时间");
var wt = LoginFile.WaitQuietChange(s0, 900, none); int blockedWrites = 0; var lastWrite = DateTime.UtcNow;
for (int i = 0; i < 12; i++) { await Task.Delay(150); try { using var w = new FileStream(Paths.CookieFile, FileMode.Create, FileAccess.Write, FileShare.None); w.Write(new byte[i + 2]); } catch (IOException) { blockedWrites++; } lastWrite = DateTime.UtcNow; }
Ok(!wt.IsCompleted, "还在写的时候不读"); await wt;
Ok(blockedWrites == 0, "等待期间从不挡住 Roblox 写入"); Ok((DateTime.UtcNow - lastWrite).TotalMilliseconds >= 800, "安静下来才读");
var wc = new CancellationTokenSource(500); try { await LoginFile.WaitQuietChange(LoginFile.Stamp(), 900, wc.Token); Ok(false, "没变化时一直等"); } catch (OperationCanceledException) { Ok(true, "没变化时一直等"); }
string L(double t, string m) => $"2026-12-02T10:00:00.000Z,{t.ToString(System.Globalization.CultureInfo.InvariantCulture)},535c,6 {m}\n";
Ok(Launcher.ReadLogin(L(1, "x")) == null, "还没到登录");
Ok(Launcher.ReadLogin(L(2.4, "userDidLogin") + L(3, "y")) == null, "刚出现标志先不下结论");
Ok(Launcher.ReadLogin(L(2.4, "userDidLogin") + L(7, "y")) == "ok", "登录成功");
Ok(Launcher.ReadLogin(L(2.4, "userDidLogin") + L(2.6, "status:401") + L(2.7, "status:401") + L(2.8, "status:401")) == "failed", "没登录时不当成功");
Ok(Launcher.ReadLogin(L(0.2, "NoReload Detector: App NoReload!")) == "merged", "认出被并进别的窗口");
Ok(Launcher.ReadLogin("WebLogin authentication is failed") == "failed", "登录失败");

// ---- 卡顿记录 ----
Ok(HangWatch.WaitChain((uint)System.Diagnostics.Process.GetCurrentProcess().Threads[0].Id).Contains("Tests"), "能查出在等谁");
var ui = new Thread(() => { var f = new System.Windows.Window { Width = 200, Height = 100, ShowActivated = false, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -3000, Title = "hang test" }; f.Loaded += (_, _) => f.Dispatcher.BeginInvoke(() => Thread.Sleep(9000), System.Windows.Threading.DispatcherPriority.ApplicationIdle); f.Show(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
ui.SetApartmentState(ApartmentState.STA); ui.Start(); var hc = new CancellationTokenSource(13000);
await HangWatch.Run(Environment.ProcessId, () => "测试阶段", hc.Token);
Ok(File.Exists(HangWatch.LogFile) && File.ReadAllText(HangWatch.LogFile).Contains("测试阶段"), "未响应会记下来"); if (File.Exists(HangWatch.LogFile)) Console.WriteLine(File.ReadAllText(HangWatch.LogFile).Trim());

// ---- 掉线判断 ----
var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); DateTime T(double sec) => t0.AddSeconds(sec);
GameLog G(params (double t, string m)[] e) { var g = new GameLog(); foreach (var (t, m) in e) g.Feed($"{T(t):yyyy-MM-ddTHH:mm:ss.fffZ},{t:0.000000},1a2b,6 {m}", T(t)); return g; }
const string Go = "[FLog::SingleSurfaceApp] launchUGCGameInternal", End = "[FLog::Network] Time to disconnect replication data: 1.5", Leave = "[FLog::SingleSurfaceApp] leaveUGCGameInternal";
string Jn(string p) => $"[FLog::Output] ! Joining game '0a0a0a0a-0a0a-0a0a-0a0a-0a0a0a0a0a0a' place {p} at 1.2.3.4";
var gl1 = G((10, Go), (12, Jn("100")), (500, "[FLog::Network] Disconnect reason received: 277"), (500.1, End)); Ok(!gl1.Dropped(T(510)) && gl1.Dropped(T(516)) && gl1.Code == 277 && !gl1.OtherDevice && gl1.Played.TotalSeconds == 488 && gl1.Place == "100", "掉线，等 15 秒才算");
Ok(G((10, Go), (12, Jn("100")), (500, End)).Dropped(T(520)), "没写原因也能认出掉线");
Ok(G((10, Go), (12, Jn("100")), (500, "[FLog::Network] Lost connection with reason : Lost connection to the game server")).Dropped(T(520)), "只有文字原因也能认出");
var gl2 = G((10, Go), (12, Jn("100")), (26, End), (26.2, Jn("200")), (28.7, "[DFLog::NetworkClient] Client:Disconnect")); Ok(!gl2.Dropped(T(900)) && gl2.Place == "100" && !gl2.Moved, "传送不算掉线，记住的是主地图");
Ok(!G((10, Go), (12, Jn("100")), (37.9, Jn("200")), (38.2, End), (40, "[FLog::Network] Sending disconnect with reason: 288")).Dropped(T(900)), "旧服务器的断开晚到，不算掉线");
Ok(G((10, Go), (12, Jn("100")), (37.9, Jn("200")), (38.2, End), (300, End)).Dropped(T(320)), "传送以后再掉线能认出");
Ok(!G((10, Go), (12, Jn("100")), (500, Leave), (500.1, End)).Dropped(T(900)), "自己退出不算");
Ok(G((10, Go), (12, Jn("100")), (500, Leave), (500.1, End)).Left, "自己退出会记下 Left");
Ok(!G((10, Go), (12, Jn("100")), (500, "[FLog::SingleSurfaceApp] shutDown: (stage:UGCGame)."), (500.1, End)).Dropped(T(900)), "关窗口不算");
Ok(G((10, Go), (12, Jn("100")), (500, "[FLog::SingleSurfaceApp] shutDown: (stage:UGCGame)."), (500.1, End)).Left, "关窗口会记下 Left");
Ok(!G((10, Go), (12, Jn("100")), (500, "[FLog::Network] Disconnect reason received: 277"), (500.1, End)).Left, "掉线不算自己退出");
Ok(!G((10, Go), (12, Jn("100"))).Left, "还在玩时不算自己退出");
Ok(!G((10, Go), (12, Jn("100")), (500, End), (505, Leave)).Dropped(T(900)) && !G((10, Go), (12, Jn("100")), (500, End), (505, Jn("100"))).Dropped(T(900)), "掉线后自己点了退出或重连，就不管了");
Ok(!G((2, "[FLog::SingleSurfaceApp] leaveUGCGame: ... no-op, not in-game"), (3, End)).Dropped(T(900)), "没进游戏不算");
Ok(G((10, Go), (12, Jn("100")), (500, "[FLog::Network] Disconnect reason received: 273"), (500.1, End)).OtherDevice && G((10, Go), (12, Jn("100")), (500, "[FLog::Network] Client has been disconnected with reason: Same account launched game from different device")).OtherDevice, "别的设备顶号要认出来");
var gl3 = G((10, Go), (12, Jn("100")), (50, Leave), (50.1, End), (60, Go), (61, Jn("300"))); var open1 = GameTarget.Parse("https://www.roblox.com/games/100/x?privateServerLinkCode=abc");
Ok(gl3.Moved && gl3.RejoinTarget(open1, null)!.DeepLink.EndsWith("placeId=300") && gl2.RejoinTarget(open1, null) == open1 && gl2.RejoinTarget(null, open1) == open1 && gl2.RejoinTarget(null, GameTarget.Parse("999"))!.DeepLink.EndsWith("placeId=100") && new GameLog().RejoinTarget(null, open1) == null, "重进的地方选得对");
var slotA = @"C:\x\Slots\v-1\1"; Directory.CreateDirectory(Paths.Logs); var lf = Path.Combine(Paths.Logs, "0.1_20260101T000000Z_Player_AAAAA_last.log"); var lf2 = Path.Combine(Paths.Logs, "0.1_20260101T000001Z_Player_BBBBB_last.log");
File.WriteAllText(lf2, @"updaterFullPath: C:\x\Slots\v-1\11\RobloxPlayerInstaller.exe" + "\n"); File.WriteAllText(lf, $@"updaterFullPath: {slotA}\RobloxPlayerInstaller.exe" + $"\n{T(10):O},10,1,6 {Go}\n{T(12):O},12,1,6 {Jn("100")}\n{T(500):O},500,1,6 [FLog::Network] Time to disc");
var gl4 = new GameLog(slotA, DateTime.Now); using (var hold2 = new FileStream(lf, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { gl4.Update(T(501)); Ok(gl4.Place == "100" && !gl4.Dropped(T(900)), "边写边读，半行先不处理"); hold2.Seek(0, SeekOrigin.End); hold2.Write(Encoding.UTF8.GetBytes("onnect replication data: 1\n")); hold2.Flush(); gl4.Update(T(502)); } Ok(gl4.Dropped(T(520)), "接着读到掉线"); File.Delete(lf); File.Delete(lf2);

// ---- 头像 ----
var av = Avatars.Parse("""{"data":[{"targetId":1,"state":"Completed","imageUrl":"https://tr.rbxcdn.com/a/Png"},{"targetId":2,"state":"Pending","imageUrl":""},{"targetId":3,"state":"Completed","imageUrl":"https://evil.example/a.png"},{"targetId":4,"state":"Completed","imageUrl":"http://tr.rbxcdn.com/a"}]}""");
Ok(av.Count == 1 && av[0].id == 1, "只下载画好的、Roblox 自己的图片"); Ok(Avatars.Cached(1) == null, "没有头像时不出错"); Paths.AtomicWrite(Avatars.FileOf(2), [1, 2, 3]); Ok(Avatars.Cached(2) == null, "坏图片不出错"); Paths.AtomicWrite(Avatars.FileOf(3), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==")); Ok(Avatars.Cached(3) != null, "好图片能读出来"); Avatars.Remove(2); Ok(!File.Exists(Avatars.FileOf(2)), "删除账号时删掉头像");

// ---- 清理内存 ----
var (mp, mf) = MemClean.Status(); Ok(mp is > 0 and < 101 && mf > 0, "能读到内存占用");
Ok(System.Runtime.InteropServices.Marshal.SizeOf<MemClean.FileCacheInfo>() == 64 && System.Runtime.InteropServices.Marshal.SizeOf<MemClean.CombineInfo>() == 24, "传给系统的结构大小对");
var cs = new CleanSchedule(); Ok(!cs.Due(T(0), 85, 80) && !cs.Due(T(5), 70, 80) && !cs.Due(T(10), 85, 80) && cs.Due(T(15), 85, 80), "连续两次超过才清理"); cs.Done(T(16), true, 85, 60, 1L << 30);
Ok(!cs.Due(T(20), 85, 80) && !cs.Due(T(25), 85, 80) && !cs.Due(T(600), 85, 80) && !cs.Due(T(610), 85, 80) && cs.Due(T(617), 85, 80), "清理后至少隔 10 分钟"); cs.Done(T(617), true, 85, 85, 0); cs.Done(T(1300), true, 85, 85, 0); cs.Due(T(2400), 85, 80); Ok(!cs.Due(T(2405), 85, 80), "清了没用就隔更久"); cs.Due(T(2500), 85, 80); Ok(cs.Due(T(2505), 85, 80), "隔够了再清"); cs.Done(T(2505), false, 85, 85, 0); cs.Due(T(2530), 85, 80); Ok(cs.Due(T(2536), 85, 80), "失败了 30 秒后再试");
using (var ch = new CleanHelper()) { var times = 0; var sv = Task.Run(() => CleanHelper.Serve(ch.Name, Environment.ProcessId, () => ++times == 1 ? 4 : 0)); await Task.Delay(300); Ok(ch.Clean(5000) && times == 1, "小进程收到就清理"); Ok(!ch.Clean(5000) && times == 2, "清理失败会说"); ch.Dispose(); Ok(sv.Wait(5000), "不用了就退出"); }
CleanHelper.Serve("bad name", 1, () => { fail++; return 0; }); Ok(true, "名字不对就不理");

// ---- 自动更新 ----
string Man(string v, string name = "Aurastrap-9.exe", string? sha = null, long size = 5) => $$$"""{"version":"{{{v}}}","zh":{"name":"{{{name}}}","sha256":"{{{sha ?? new string('a', 64)}}}","size":{{{size}}}},"en":{"name":"E.exe","sha256":"{{{new string('b', 64)}}}","size":6}}""";
var um = Encoding.UTF8.GetBytes(Man("9.0.1")); using (var ec = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
{
    var pk = Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()); var sg = ec.SignData(um, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
    Ok(Updater.Signed(um, sg, pk), "签名对的能认出"); Ok(!Updater.Signed(um, sg), "别人签的不认"); Ok(!Updater.Signed(Encoding.UTF8.GetBytes(Man("9.0.2")), sg, pk), "内容改过不认"); Ok(!Updater.Signed(um, [], pk) && !Updater.Signed(um, [1, 2, 3], pk), "坏签名不出错");
}
var uf = Updater.Parse(um, "zh"); Ok(uf.Version == new Version(9, 0, 1) && uf.Size == 5 && uf.Name == "Aurastrap-9.exe" && Updater.Parse(um, "en").Size == 6, "读得出版本和文件");
foreach (var (m, why) in new[] { (Man("9.0.1", "../a.exe"), "名字带路径"), (Man("9.0.1", "a.zip"), "不是 exe"), (Man("9.0.1", sha: "12"), "校验值不对"), (Man("9.0.1", size: 1L << 40), "大得离谱"), (Man("9.0"), "版本号不全") }) { var threw = false; try { Updater.Parse(Encoding.UTF8.GetBytes(m), "zh"); } catch { threw = true; } Ok(threw, "更新信息要拒绝：" + why); }
{
    var ud = Directory.CreateDirectory(Path.Combine(Paths.Root, "upd")).FullName; var ux = Path.Combine(ud, "app.exe"); var un = Path.Combine(ud, "n.bin"); File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), ux, true); File.WriteAllText(un, "new1");
    var up = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ux, "-n 30 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true })!; await Task.Delay(300);
    Updater.Replace(un, ux); Ok(File.ReadAllText(ux) == "new1" && File.Exists(ux + ".old") && !up.HasExited, "正在运行的 exe 也能换"); File.WriteAllText(un, "new2"); Updater.Replace(un, ux); Ok(File.ReadAllText(ux) == "new2" && !File.Exists(ux + ".new"), "没重开又来一个新版也能换");
    up.Kill(); up.WaitForExit(); await Task.Delay(200); await Updater.CleanAsync(ux); Ok(!File.Exists(ux + ".old"), "重开后删掉旧的");
}

{ // 自己运行中把 exe 换掉，要认出硬盘上的是另一个版本
    var me = Environment.ProcessPath!; var mv = Updater.OnDisk(me); File.Move(me, me + ".bak", true); try { File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), me); Ok(Updater.OnDisk(me).Major >= 10 && mv.Major == 1, "运行中的 exe 被换掉能认出新版本"); } finally { File.Delete(me); File.Move(me + ".bak", me); }
    Ok(Updater.OnDisk("no-such.exe") == new Version(), "没有文件不出错");
}

// ---- FastFlag 选项 ----
{
    FlagOption Opt(string key) => FlagOptions.All.Single(o => o.Keys.Contains(key));
    var tex = Opt("FIntDebugTextureManagerSkipMips"); var grass = Opt("FIntFRMMaxGrassDistance"); const string mineJ = "{ \"DFIntX\": 5, \"FFlagY\": true, \"S\": \"a+b\" }";
    Ok(FlagOptions.All.All(o => FlagOptions.Current(o, "{}") == 0 && FlagOptions.Current(o, mineJ) == 0), "没写就是默认");
    Ok(FlagOptions.All.All(o => Enumerable.Range(0, o.Choices.Length).All(i => { var j = FlagOptions.Set(o, mineJ, i); return Launcher.CheckFlags(j) == null && FlagOptions.Current(o, j) == i && FlagOptions.All.Where(x => x != o).All(x => FlagOptions.Current(x, j) == 0); })), "每个选项选了都认得出来，互不影响");
    Ok(FlagOptions.All.All(o => !string.IsNullOrWhiteSpace(o.Hint)), "每个选项都有问号说明");
    Ok(FlagOptions.All.SelectMany(o => o.Keys).GroupBy(k => k).All(g => g.Count() == 1), "没有两个选项管同一条");
    Ok(!FlagOptions.All.SelectMany(o => o.Keys).Contains("DFIntTextureQualityOverride") && !FlagOptions.All.SelectMany(o => o.Keys).Contains("DFFlagTextureQualityOverrideEnabled"), "不再使用当前版本已消失的旧贴图 flag");
    var j2 = FlagOptions.Set(tex, FlagOptions.Set(grass, mineJ, 1), 3); Ok(j2.Contains("\"DFIntX\": 5") && j2.Contains("\"FFlagY\": true") && j2.Contains("a+b") && FlagOptions.Current(tex, j2) == 3 && FlagOptions.Current(grass, j2) == 1, "手写的内容原样留着");
    Ok(FlagOptions.Set(tex, FlagOptions.Set(grass, j2, 0), 0).Split('\n').Length == 5 && Launcher.CheckFlags(FlagOptions.Set(tex, FlagOptions.Set(tex, "{}", 1), 0)) == null, "选回默认就删干净");
    Ok(FlagOptions.Current(tex, "{\"FIntDebugTextureManagerSkipMips\":\"7\"}") == -1 && FlagOptions.Current(grass, "{\"FIntFRMMaxGrassDistance\":0,\"FIntFRMMinGrassDistance\":0}") == 1, "手写别的值不乱认，写成数字也认");
    Ok(FlagOptions.Current(tex, FlagOptions.Set(tex, "{\"FIntDebugTextureManagerSkipMips\":\"1\",\"FIntDebugTextureManagerSkipMips\":\"2\"}", 2)) == 2, "重复写的也能换");
}

// ---- 画质预设 ----
{
    const string custom = "{\"DFIntX\":5,\"FFlagY\":true,\"FFlagDebugGraphicsPreferD3D11\":\"True\",\"FIntGrassMovementReducedMotionFactor\":\"50\"}";
    Ok(FlagPresets.All.All(p => FlagPresets.ManagedKeys.All(k => p.Flags.Any(f => f.Key == k))) && FlagPresets.ManagedKeys.All(k => FlagPresets.All.All(p => p.Flags.Count(f => f.Key == k) == 1)), "每个预设都完整接管同一组画质项");
    Ok(FlagPresets.All.Select(p => p.Id).Distinct().Count() == FlagPresets.All.Length && FlagPresets.All.Select(p => p.Name).Distinct().Count() == FlagPresets.All.Length, "预设编号和名字不重复");
    Ok(FlagPresets.IsDefault("{}") && FlagPresets.CurrentIndex("{}") == -1, "空配置就是默认画质");
    foreach (var p in FlagPresets.All)
    {
        var j = FlagPresets.Apply(custom, p.Id);
        Ok(Launcher.CheckFlags(j) == null && FlagPresets.CurrentIndex(j) == Array.IndexOf(FlagPresets.All, p) && !FlagPresets.IsDefault(j), "套用后认得出来：" + p.Name);
        Ok(j.Contains("\"DFIntX\": 5") && j.Contains("\"FFlagY\": true") && j.Contains("\"FFlagDebugGraphicsPreferD3D11\": \"True\""), "预设保留其他手写项：" + p.Name);
        Ok(FlagPresets.ManagedKeys.All(k => j.Contains($"\"{k}\":")), "预设项齐全：" + p.Name);
        Ok(FlagPresets.Reset(FlagPresets.Apply("{}", p.Id)) == "{\r\n}", "清掉画质项后没有手写项就回到空配置：" + p.Name);
        var back = FlagPresets.Reset(FlagPresets.Apply(custom, p.Id));
        Ok(FlagPresets.ManagedKeys.All(k => !back.Contains($"\"{k}\"") && back.Contains("DFIntX") && back.Contains("FFlagY")), "恢复默认只删画质项：" + p.Name);
    }
    var low = FlagPresets.Apply(custom, "low"); var extreme = FlagPresets.Apply(low, "extreme");
    Ok(FlagPresets.CurrentIndex(extreme) == 2 && extreme.Contains("\"FFlagDebugSkyGray\": \"True\"") && !extreme.Contains("\"FFlagDebugSkyGray\": \"False\""), "切换预设会换掉上一组的值");
    Ok(low.Contains("\"FIntDebugTextureManagerSkipMips\": \"2\"") && FlagPresets.Apply(custom, "extreme").Contains("\"FIntDebugTextureManagerSkipMips\": \"4\"") && FlagPresets.Apply(custom, "balanced").Contains("\"FIntDebugTextureManagerSkipMips\": \"1\"") && FlagPresets.ManagedKeys.Contains("FIntDebugTextureManagerSkipMips"), "预设用当前版本存在的 flag 降贴图质量");
Ok(FlagPresets.Apply(custom, "extreme").Contains("\"FFlagRenderParticlesSimulateNonVisible\": \"False\"") && FlagPresets.Apply(custom, "low").Contains("\"FFlagRenderParticlesSimulateNonVisible\": \"True\"") && FlagPresets.Apply(custom, "balanced").Contains("\"FIntFRMMaxGrassDistance\": \"100\""), "极限性能关掉看不见的粒子模拟，均衡流畅保留草");
    Ok(FlagPresets.CurrentIndex("{\"FIntDebugForceMSAASamples\":\"1\"}") == -1 && !FlagPresets.IsDefault("{\"FIntDebugForceMSAASamples\":\"1\"}"), "只写一部分不算套了预设");
    Ok(FlagPresets.CurrentIndex(low.Replace("\"FIntDebugForceMSAASamples\": \"1\"", "\"FIntDebugForceMSAASamples\": \"4\"")) == -1, "改掉一个值就变成自定义");
    var threw = false; try { FlagPresets.Apply("{}", "nope"); } catch (ArgumentException) { threw = true; } Ok(threw, "未知预设会说明");
    Ok(Array.IndexOf(FlagOptions.All.SelectMany(o => o.Keys).ToArray(), "FIntGrassMovementReducedMotionFactor") >= 0, "画质预设里的草摆动项也有单独开关");
}

// ---- FastFlag 类型编解码 ----
{
    Ok(FFlagTypes.InferKindFromName("FFlagDebugSkyGray") == FFlagKind.Bool && FFlagTypes.InferKindFromName("GFFlagX") == FFlagKind.Bool
        && FFlagTypes.InferKindFromName("DFIntX") == FFlagKind.Int && FFlagTypes.InferKindFromName("DFLogX") == FFlagKind.Int && FFlagTypes.InferKindFromName("FLogX") == FFlagKind.Int
        && FFlagTypes.InferKindFromName("SFFloatX") == FFlagKind.Float && FFlagTypes.InferKindFromName("DFStringX") == FFlagKind.String
        && FFlagTypes.InferKindFromName("RandomFlag") == FFlagKind.Unknown && FFlagTypes.InferKindFromName(null) == FFlagKind.Unknown, "按前缀表推断类型");
    Ok(FFlagTypes.CleanName("DFIntTextureQualityOverride") == "TextureQualityOverride" && FFlagTypes.CleanName("FFlagDebugSkyGray") == "DebugSkyGray"
        && FFlagTypes.CleanName("FFlag") == "FFlag" && FFlagTypes.CleanName("TextureQualityOverride") == "TextureQualityOverride", "去掉已知前缀得到裸名");
    Ok(FFlagTypes.GetPrefix("DFIntX") == "DFInt" && FFlagTypes.GetPrefix("XDFInt") == null && FFlagTypes.GetPrefix("FFlag") == null && FFlagTypes.GetPrefix("") == null, "只认开头且必须有裸名");
    Ok(FFlagTypes.StripBogusDFlagPrefix("DFlagX") == "X" && FFlagTypes.StripBogusDFlagPrefix("DFlag") == "DFlag" && FFlagTypes.StripBogusDFlagPrefix("DFIntX") == "DFIntX", "误写的 DFlag 前缀处理");
    Ok(FFlagTypes.TryParseTypeTag((4UL << 32) | 1, out var tk, out var tp, out var tw) && tk == FFlagKind.Bool && tp == "F" && tw == "Flag"
        && FFlagTypes.ComposeFullName(tp, tw, "DebugSkyGray") == "FFlagDebugSkyGray", "descriptor tag 解析为 FFlag");
    Ok(FFlagTypes.TryParseTypeTag((3UL << 32) | 2, out tk, out tp, out tw) && tk == FFlagKind.Int && tp == "DF" && tw == "Int"
        && FFlagTypes.ComposeFullName(tp, tw, "TextureQualityOverride") == "DFIntTextureQualityOverride", "descriptor tag 解析为 DFInt");
    Ok(FFlagTypes.TryParseTypeTag((2UL << 32) | 4, out tk, out tp, out tw) && tk == FFlagKind.String && tp == "SF" && tw == "String", "descriptor tag 解析为 SFString");
    Ok(!FFlagTypes.TryParseTypeTag((99UL << 32) | 1, out _, out _, out _) && !FFlagTypes.TryParseTypeTag((4UL << 32) | 3, out _, out _, out _), "未知 tag 不认");
    string? N(string s) => FFlagTypes.NormaliseName(Encoding.UTF8.GetBytes(s));
    Ok(N("Hello-World 1") == "Hello_World_1" && N("123") == "_123" && N("a.b/c") == "a_b_c" && FFlagTypes.NormaliseName(ReadOnlySpan<byte>.Empty) == null, "描述符名字规范化");
    Ok(FFlagTypes.InferKindFromValue("True") == FFlagKind.Bool && FFlagTypes.InferKindFromValue(" yes ") == FFlagKind.Bool && FFlagTypes.InferKindFromValue("1") == FFlagKind.Int
        && FFlagTypes.InferKindFromValue("-2") == FFlagKind.Int && FFlagTypes.InferKindFromValue("1.5") == FFlagKind.Float && FFlagTypes.InferKindFromValue("abc") == FFlagKind.String
        && FFlagTypes.InferKindFromValue("  ") == FFlagKind.Unknown, "按 JSON 值推断类型");
    Ok(FFlagTypes.TryEncode(FFlagKind.Bool, "TRUE", out var eb, out _) && eb.Length == 1 && eb[0] == 1 && FFlagTypes.TryEncode(FFlagKind.Bool, "1", out eb, out _) && eb[0] == 1
        && FFlagTypes.TryEncode(FFlagKind.Bool, "false", out eb, out _) && eb[0] == 0 && FFlagTypes.TryEncode(FFlagKind.Bool, "0", out eb, out _) && eb[0] == 0, "布尔编码");
    Ok(!FFlagTypes.TryEncode(FFlagKind.Int, "1.5", out _, out var ee) && ee.Length > 0 && !FFlagTypes.TryEncode(FFlagKind.Int, "", out _, out _)
        && FFlagTypes.TryEncode(FFlagKind.Int, " -7 ", out eb, out _) && BitConverter.ToInt32(eb) == -7, "整数编码与报错");
    Ok(FFlagTypes.TryEncode(FFlagKind.Float, "1.25", out eb, out _) && BitConverter.ToSingle(eb) == 1.25f && !FFlagTypes.TryEncode(FFlagKind.Float, "NaN", out _, out ee) && ee.Length > 0, "浮点编码与报错");
    Ok(FFlagTypes.TryEncode(FFlagKind.String, "abc", out eb, out _) && eb.Length == 32 && BitConverter.ToInt64(eb, 16) == 3 && BitConverter.ToInt64(eb, 24) == 15
        && FFlagTypes.TryDecodeInlineString(eb, out var ds) && ds == "abc", "短字符串 SSO 编码定位");
    Ok(FFlagTypes.TryEncode(FFlagKind.String, "", out eb, out _) && FFlagTypes.TryDecodeInlineString(eb, out ds) && ds == "", "空串按 SSO 写入");
    Ok(FFlagTypes.TryEncode(FFlagKind.String, "abcdefghijklmno", out _, out _) && !FFlagTypes.TryEncode(FFlagKind.String, "abcdefghijklmnop", out _, out ee) && ee.Contains("SSO"), "15 字节是内联上限，超长只回退 JSON");
    Ok(!FFlagTypes.TryEncode(FFlagKind.Unknown, "x", out _, out ee) && ee.Length > 0, "未知类型不会写内存");
    Ok(FFlagTypes.RawSize(FFlagKind.Bool) == 1 && FFlagTypes.RawSize(FFlagKind.Int) == 4 && FFlagTypes.RawSize(FFlagKind.Float) == 4 && FFlagTypes.RawSize(FFlagKind.String) == 32 && FFlagTypes.RawSize(FFlagKind.Unknown) == 0, "类型宽度");
    Ok(FFlagTypes.TryDecodeScalar(FFlagKind.Bool, new byte[] { 2 }, out var dv) && dv.Bool && FFlagTypes.TryDecodeScalar(FFlagKind.Int, new byte[4], out dv) && dv.Int == 0
        && FFlagTypes.TryDecodeScalar(FFlagKind.Float, new byte[4], out dv) && dv.Float == 0f && !FFlagTypes.TryDecodeScalar(FFlagKind.Bool, ReadOnlySpan<byte>.Empty, out _)
        && !FFlagTypes.TryDecodeScalar(FFlagKind.Int, new byte[3], out _) && !FFlagTypes.TryDecodeScalar(FFlagKind.String, new byte[32], out _), "标量解码与短缓冲");
    Ok(FFlagValue.FromBool(true).ToString() == "True" && FFlagValue.FromBool(false).ToString() == "False" && FFlagValue.FromInt(42).ToString() == "42"
        && FFlagValue.FromFloat(1.25f).ToString() == "1.25" && FFlagValue.FromString("x").ToString() == "x", "值转显示文本");
    var bad = new byte[32]; "abc"u8.CopyTo(bad); BitConverter.TryWriteBytes(bad.AsSpan(16, 8), 3UL); BitConverter.TryWriteBytes(bad.AsSpan(24, 8), 16UL);
    Ok(!FFlagTypes.TryDecodeInlineString(bad, out _) && !FFlagTypes.TryDecodeString(null, bad, out _), "非 SSO 容量不会被当作内联串");
    BitConverter.TryWriteBytes(bad.AsSpan(24, 8), 15UL); bad[3] = (byte)'x';
    Ok(!FFlagTypes.TryDecodeInlineString(bad, out _), "长度后缺 NUL 的内联串拒绝");
}

// ---- 画质和帧率 ----
Ok(GameSettings.Apply(5, 60) != null, "没有设置文件时说明原因");
var gf = Path.Combine(Paths.RobloxRoot, "GlobalBasicSettings_13.xml"); var gs = Path.Combine(Paths.RobloxRoot, "GlobalBasicSettings_13_Studio.xml"); Directory.CreateDirectory(Paths.RobloxRoot);
string Gx(int f, int q, string nl = "\r\n") => $"<roblox>{nl}\t<int name=\"FramerateCap\">{f}</int>{nl}\t<int name=\"GraphicsQualityLevel\">0</int>{nl}\t<string name=\"x\">中文 é</string>{nl}\t<token name=\"SavedQualityLevel\">{q}</token>{nl}</roblox>";
File.WriteAllText(gf, Gx(9999, 0)); File.WriteAllText(gs, Gx(-1, 0)); File.WriteAllText(Path.Combine(Paths.RobloxRoot, "GlobalBasicSettings_9.xml"), Gx(1, 1)); File.SetAttributes(gf, FileAttributes.ReadOnly);
Ok(GameSettings.FindFile() == gf, "用编号最大的，不用 Studio 的");
Ok(GameSettings.Apply(-1, -1) == null && File.ReadAllText(gf) == Gx(240, 10), "选不改就写入画质 10 和 240 帧");
Ok(File.GetAttributes(gf).HasFlag(FileAttributes.ReadOnly) && File.ReadAllText(Path.Combine(Paths.Root, "GlobalBasicSettings_13.xml.bak")) == Gx(9999, 0), "默认值写入后仍只读，原文件已备份");
var gt = File.GetLastWriteTimeUtc(gf); Ok(GameSettings.Apply(-1, -1) == null && File.ReadAllText(gf) == Gx(240, 10) && File.GetLastWriteTimeUtc(gf) == gt, "已经是默认值就不重复写文件");
Ok(GameSettings.Apply(3, 30) == null && File.ReadAllText(gf) == Gx(30, 3), "只改这两项，别的原样");
Ok(File.GetAttributes(gf).HasFlag(FileAttributes.ReadOnly) && File.ReadAllText(gs) == Gx(-1, 0), "只读还是只读，Studio 的没动");
Ok(GameSettings.Apply(0, -1) == null && File.ReadAllText(gf) == Gx(240, 0) && GameSettings.Apply(-1, 144) == null && File.ReadAllText(gf) == Gx(144, 10) && GameSettings.Apply(10, 240) == null && File.ReadAllText(gf) == Gx(240, 10), "可以单独选不改，也能改回自动");
Ok(GameSettings.Apply(11, 7) == null && File.ReadAllText(gf) == Gx(240, 10), "不认识的数值不写");
Ok(File.ReadAllText(Path.Combine(Paths.Root, "GlobalBasicSettings_13.xml.bak")) == Gx(9999, 0), "第一次改之前留备份");
using (var gl = new FileStream(gf, FileMode.Open, FileAccess.Read, FileShare.Read)) Ok(GameSettings.Apply(1, 60) != null, "文件被占用时不报错退出"); Ok(File.ReadAllText(gf) == Gx(240, 10) && File.GetAttributes(gf).HasFlag(FileAttributes.ReadOnly) && !File.Exists(gf + ".aurora.tmp"), "写不进去时原文件完好");
File.SetAttributes(gf, FileAttributes.Normal); Ok(GameSettings.Apply(2, 60) == null && !File.GetAttributes(gf).HasFlag(FileAttributes.ReadOnly), "原来能写的不变成只读");
File.WriteAllText(gf, Gx(60, 3));
Ok(GameSettings.Apply(-1, -1) == null && File.ReadAllText(gf) == Gx(240, 10), "两项不改分别写入画质 10 和 240 帧");
File.WriteAllText(gf, Gx(120, 3));
Ok(GameSettings.Apply(-1, 120) == null && File.ReadAllText(gf) == Gx(120, 10), "只有画质选不改，帧率保持所选值");
Ok(GameSettings.Apply(-1, 144) == null && File.ReadAllText(gf) == Gx(144, 10), "画质不改为 10，帧率 144");
File.WriteAllText(gf, Gx(60, 5));
Ok(GameSettings.Apply(5, -1) == null && File.ReadAllText(gf) == Gx(240, 5), "只有帧率选不改，画质保持所选值");
Ok(Enumerable.Range(0, 11).All(v => { File.WriteAllText(gf, Gx(60, 10)); return GameSettings.Apply(v, -1) == null && File.ReadAllText(gf) == Gx(240, v); }), "自动和 1~10 画质都保留明确选择");
Ok(new[] {30, 60, 120, 144, 240, 999}.All(v => { File.WriteAllText(gf, Gx(9999, 0)); return GameSettings.Apply(-1, v) == null && File.ReadAllText(gf) == Gx(v, 10); }), "所有明确选择的帧率都保留");
foreach (var oldJson in new[] {"{}", "{\"Quality\":-1,\"Fps\":-1}", "{\"Quality\":0,\"Fps\":-1}", "{\"Quality\":-1,\"Fps\":60}"})
{
    File.WriteAllText(Paths.SettingsFile, oldJson);
    var oldSettings = Settings.Load(); File.WriteAllText(gf, Gx(30, 2));
    var wantQ = oldJson.Contains("\"Quality\":0") ? 0 : 10;
    var wantF = oldJson.Contains("\"Fps\":60") ? 60 : 240;
    Ok(GameSettings.Apply(oldSettings.Quality, oldSettings.Fps) == null && File.ReadAllText(gf) == Gx(wantF, wantQ), "旧设置按新默认值写入：" + oldJson);
}
File.Delete(Paths.SettingsFile);
File.WriteAllText(gf, Gx(240, 10));
File.WriteAllText(gf, "<roblox/>"); Ok(GameSettings.Apply(1, 60) != null && File.ReadAllText(gf) == "<roblox/>", "格式不认识就不动");
Ok(System.Text.Json.JsonSerializer.Deserialize<Settings>("{}") is { Quality: -1, Fps: -1 }, "旧设置默认不改");
File.WriteAllText(gf, "<roblox/>"); Ok(GameSettings.Apply(-1, -1) != null && File.ReadAllText(gf) == "<roblox/>", "选不改时格式不认识也不动");
Ok(System.Text.Json.JsonSerializer.Deserialize<Settings>("{}") is { LiveInject: true } && new Settings().LiveInject, "旧设置和默认都开着实时注入");
{ var li = new Settings { LiveInject = false }; li.Save(); Ok(!Settings.Load().LiveInject, "关掉实时注入后重启还是关着"); li.LiveInject = true; li.Save(); Ok(Settings.Load().LiveInject, "重新打开实时注入会保存"); }

// ---- 阻止 Roblox 截图 / 录像目录（测试目录在 PODSTRAP_HOME 下，不碰真实的图片和视频文件夹）----
{
    Ok(CaptureFolders.Screenshots.StartsWith(Paths.Root) && CaptureFolders.Videos.StartsWith(Paths.Root), "测试时截图和录像目录在测试目录里");
    Ok(System.Text.Json.JsonSerializer.Deserialize<Settings>("{}") is { BlockScreenshots: false, BlockVideos: false }, "旧设置默认不阻止截图和录像目录");
    foreach (var k in new[] { CaptureFolders.Kind.Screenshots, CaptureFolders.Kind.Videos })
    {
        var dir = CaptureFolders.PathOf(k);
        Directory.CreateDirectory(dir);
        var oldFile = Path.Combine(dir, "old.bin");
        File.WriteAllText(oldFile, "keep me");
        bool created = false;
        Ok(CaptureFolders.Apply(k, true, ref created) == null && CaptureFolders.IsBlocked(k) && !created, "打开阻止：" + k);
        var denied = false;
        try { File.WriteAllText(Path.Combine(dir, "new.bin"), "x"); } catch (UnauthorizedAccessException) { denied = true; }
        Ok(denied && !File.Exists(Path.Combine(dir, "new.bin")), "阻止后不能写入新文件：" + k);
        Ok(File.ReadAllText(oldFile) == "keep me", "阻止后已有文件还在，也能读取：" + k);
        Ok(CaptureFolders.Apply(k, true, ref created) == null && CaptureFolders.IsBlocked(k), "重复打开阻止不出错：" + k);
        Ok(CaptureFolders.Apply(k, false, ref created) == null && !CaptureFolders.IsBlocked(k), "关闭阻止：" + k);
        File.WriteAllText(Path.Combine(dir, "new.bin"), "x");
        Ok(File.Exists(Path.Combine(dir, "new.bin")) && File.ReadAllText(oldFile) == "keep me", "关闭后又能写入，已有文件仍在：" + k);
        // 目录被删掉重建后，开关开着就重新阻止
        Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var capSt = new Settings();
        if (k == CaptureFolders.Kind.Screenshots) capSt.BlockScreenshots = true; else capSt.BlockVideos = true;
        CaptureFolders.Ensure(capSt);
        Ok(CaptureFolders.IsBlocked(k), "目录重建后会重新阻止：" + k);
        if (k == CaptureFolders.Kind.Screenshots) capSt.BlockScreenshots = false; else capSt.BlockVideos = false;
        CaptureFolders.Ensure(capSt);
        Ok(!CaptureFolders.IsBlocked(k), "开关关着时会去掉残留的阻止：" + k);
    }
    // 原来没有目录：打开时建一个，关闭时如果还是空的就删掉
    {
        var dir = CaptureFolders.Videos;
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        bool created = false;
        Ok(CaptureFolders.Apply(CaptureFolders.Kind.Videos, true, ref created) == null && created && CaptureFolders.IsBlocked(CaptureFolders.Kind.Videos), "目录不存在时打开阻止会建目录并阻止");
        Ok(CaptureFolders.Apply(CaptureFolders.Kind.Videos, false, ref created) == null && !created && !Directory.Exists(dir), "关闭后删掉我们建的空目录");
    }
    var bs = new Settings { BlockScreenshots = true, BlockVideos = true }; bs.Save();
    Ok(Settings.Load() is { BlockScreenshots: true, BlockVideos: true }, "阻止开关会保存");
    bs.BlockScreenshots = bs.BlockVideos = false; bs.Save();
}


// ---- 鼠标指针 ----
Exception? ce = null; var ct1 = new Thread(() => { try { CursorTests(); } catch (Exception e) { ce = e; } }); ct1.SetApartmentState(ApartmentState.STA); ct1.Start(); ct1.Join(); Ok(ce == null, "指针测试出错：" + ce);
void CursorTests()
{
    (byte a, byte r, byte g, byte b) At(byte[] png, int x, int y)
    {
        var f = new System.Windows.Media.Imaging.FormatConvertedBitmap(System.Windows.Media.Imaging.BitmapFrame.Create(new MemoryStream(png)), System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var p = new byte[4]; if (x < 0) return ((byte)Math.Min(255, f.PixelWidth), 0, 0, 0); f.CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), p, 4, 0); return (p[3], p[2], p[1], p[0]);
    }
    string Img(string name, int w, int h, Func<int, int, bool> on)
    {
        var px = new byte[w * h * 4]; for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) if (on(x, y)) { px[(y * w + x) * 4 + 2] = 255; px[(y * w + x) * 4 + 3] = 255; }
        var e = new System.Windows.Media.Imaging.PngBitmapEncoder(); e.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, w * 4)));
        var f = Path.Combine(Paths.Root, name); using var s = File.Create(f); e.Save(s); return f;
    }
    foreach (var a in CursorDesign.BuiltIn) foreach (var z in new[] { 50, 100, 150, 200 })
        {
            var p = CursorDesign.Render(a, z); var tip = a.Hot.X < 40; int n = At(p, -1, 0).a, m = n / 2; Ok(n >= 64 && n <= 255 && n % 2 == 0, $"{a.Name} {z}：画布 {n}");
            Ok(tip ? At(p, m + 1, m + 3).a > 100 && At(p, m - 4, m - 4).a == 0 : At(p, m, m).a > 100 || a.Key == "cross", $"{a.Name} {z}：点击位置在画布正中");
            Ok(Enumerable.Range(0, n).All(i => At(p, i, n - 1).a < 60 && At(p, n - 1, i).a < 60 && At(p, i, 0).a == 0 && At(p, 0, i).a == 0), $"{a.Name} {z}：没画出边");
        }
    Ok(CursorDesign.LoadCustom(false) == null, "没导入时没有自己的图");
    // 网上常见的做法：64x64，箭头的尖在正中间
    CursorDesign.Import(Img("c1.png", 64, 64, (x, y) => x >= 32 && y >= 32 && y < 56 && x - 32 <= (y - 32) / 2)); var c = CursorDesign.LoadCustom(false)!; var cp = CursorDesign.Render(c, 100);
    Ok(c.Box.Height == 24 && c.Hot.Y == 0 && c.Hot.X < 1 && At(cp, 32, 36).r > 200 && At(cp, 30, 36).a == 0 && At(cp, 33, 30).a == 0, "去掉透明边，尖对准正中");
    // 100% = 原图大小，每个像素都一样；50% 和 200% 是一半和两倍
    bool Same() { for (int y = 0; y < 24; y++) for (int x = 0; x < 13; x++) if ((At(cp, 32 + x, 32 + y).a == 255) != (x <= y / 2)) return false; return true; }
    Ok(Same() && CursorDesign.Pixels(c, 100) == 24 && CursorDesign.Pixels(c, 50) == 12 && CursorDesign.Pixels(c, 200) == 48 && CursorDesign.Pixels(c, 999) == 48 && !CursorDesign.TooBig(c), "100% 和原图一模一样，可以调到 50% 和 200%");
    CursorDesign.Import(Img("c6.png", 64, 64, (x, y) => true)); var c6 = CursorDesign.LoadCustom(false)!; Ok(CursorDesign.Pixels(c6, 100) == 64 && At(CursorDesign.Render(c6, 200), -1, 0).a == 255, "最大的图放到 200% 也不超过 256");
    CursorDesign.Import(Img("c2.png", 1000, 500, (x, y) => true)); Ok(CursorDesign.LoadCustom(true) is { Box: { Width: 512, Height: 256 }, Hot: { X: 256, Y: 128 } } && CursorDesign.LoadCustom(false)!.Hot == new System.Windows.Point(0, 0), "大图会缩小，方图用左上角或正中"); Ok(CursorDesign.TooBig(CursorDesign.LoadCustom(true)!) && CursorDesign.Pixels(CursorDesign.LoadCustom(true)!, 100) == 32, "太大的图按 32 像素算 100%");
    // 细边框的大方块：缩到很小时，四条边都要还在、深浅一致（以前会断掉）
    CursorDesign.Import(Img("c5.png", 500, 500, (x, y) => x < 14 || y < 14 || x >= 486 || y >= 486)); var th = CursorDesign.Render(CursorDesign.LoadCustom(true)!, 100); var side = Enumerable.Range(18, 28).SelectMany(i => new[] { At(th, i, 16).a, At(th, i, 47).a, At(th, 16, i).a, At(th, 47, i).a }).ToList();
    Ok(side.Min() > 150 && side.Max() - side.Min() < 12 && At(th, 32, 32).a == 0, $"细线缩小后不断：{side.Min()}~{side.Max()}");
    string Bad(string f) { try { CursorDesign.Import(f); return ""; } catch (InvalidDataException e) { return e.Message; } }
    File.WriteAllText(Path.Combine(Paths.Root, "c3.png"), "不是图片"); Ok(Bad(Path.Combine(Paths.Root, "c3.png")).Contains("打不开") && Bad(Img("c4.png", 9, 9, (_, _) => false)).Contains("透明") && CursorDesign.LoadCustom(true)!.Box.Width == 500, "坏图片会说明原因，不影响已有的");

    var kd = Path.Combine(h3v.Dir, @"content\textures\Cursors\KeyboardMouse"); string fa = Path.Combine(kd, "ArrowFarCursor.png"), ha = Path.Combine(kd, "ArrowCursor.png"), ib = Path.Combine(kd, "IBeamCursor.png");
    byte[] A = { 1 }, H = { 2 }, X = { 7 }, Y = { 8 }, O = { 9 }; bool Is(string f, byte[] b) => File.ReadAllBytes(f).SequenceEqual(b);
    Ok(CursorFiles.Apply(h3v.Dir, X) != null && CursorFiles.Apply(h3v.Dir, null) == null, "没有指针文件时说明原因");
    Directory.CreateDirectory(kd); File.WriteAllBytes(fa, A); File.WriteAllBytes(ha, H); File.WriteAllBytes(ib, O);
    Ok(CursorFiles.Apply(h3v.Dir, X) == null && Is(fa, X) && Is(ha, X) && Is(ib, O), "换箭头和小手，输入光标不动");
    Ok(CursorFiles.Apply(h3v.Dir, Y) == null && CursorFiles.Apply(h3v.Dir, X) == null && CursorFiles.RestoreAll() && Is(fa, A) && Is(ha, H), "换几次以后还能还原成最初的");
    CursorFiles.Apply(h3v.Dir, X); File.WriteAllBytes(fa, O); CursorFiles.Apply(h3v.Dir, null); Ok(Is(fa, O) && Is(ha, H), "别的程序后来改过的不动");
    CursorFiles.Apply(h3v.Dir, X); File.WriteAllBytes(fa, A); CursorFiles.Apply(h3v.Dir, Y); CursorFiles.Apply(h3v.Dir, null); Ok(Is(fa, A) && Is(ha, H), "被改过再换，还原成改过的那张");
    CursorFiles.Apply(h3v.Dir, X); using (new FileStream(ha, FileMode.Open, FileAccess.Read, FileShare.None)) Ok(CursorFiles.Apply(h3v.Dir, null) != null, "文件被占用时说明原因"); Ok(CursorFiles.Apply(h3v.Dir, null) == null && Is(fa, A) && Is(ha, H), "占用结束后还能还原");
}

// ---- 字体 ----
{
    string W(string n) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), n);
    var fm = Path.Combine(h3v.Dir, @"content\fonts\families"); var ff0 = Path.Combine(h3v.Dir, @"content\fonts"); var fbk = "NotoSansCJKFallback.json";
    string J(string n, params string[] a) => "{\r\n\t\"name\": \"" + n + "\",\r\n\t\"faces\": [" + string.Join(",", a.Select(x => "{ \"weight\": 400, \"assetId\": \"" + x + "\" }")) + "]\r\n}";
    string jA = J("A é", "rbxassetid://1", "rbxasset://fonts/A.ttf"), jC = J("CJK", "rbxassetid://9"); string Rd(string n) => File.ReadAllText(Path.Combine(fm, n)); string[] Mine() => Directory.GetFiles(ff0, "AurastrapFont-*").Select(f => Path.GetFileName(f)!).ToArray();
    if (Directory.Exists(fm)) Directory.Delete(fm, true); Ok(FontFiles.Apply(h3v.Dir, W("simkai.ttf")) != null && FontFiles.Apply(h3v.Dir, null) == null, "没有字体清单时说明原因");
    Directory.CreateDirectory(fm); File.WriteAllText(Path.Combine(fm, "A.json"), jA); File.WriteAllText(Path.Combine(fm, fbk), jC);
    Ok(FontDesign.HasChinese(W("simkai.ttf")) && FontDesign.HasChinese(W("msyh.ttc")) && !FontDesign.HasChinese(W("comic.ttf")), "认出有没有中文");
    Ok(FontFiles.Apply(h3v.Dir, W("simkai.ttf")) == null && Mine().Length == 1, "放进字体"); var u = "rbxasset://fonts/" + Mine()[0];
    Ok(Rd("A.json") == J("A é", u, u) && Rd(fbk) == J("CJK", u) && File.ReadAllBytes(Path.Combine(ff0, Mine()[0])).SequenceEqual(File.ReadAllBytes(W("simkai.ttf"))), "所有字重都指向新字体，别的内容不变");
    Ok(FontFiles.Apply(h3v.Dir, W("comic.ttf")) == null && Mine().Length == 1 && Rd("A.json") == J("A é", "rbxasset://fonts/" + Mine()[0], "rbxasset://fonts/" + Mine()[0]) && Rd(fbk) == jC, "没有中文的字体：中文备用字体保持原样");
    var one = FontDesign.Single(File.ReadAllBytes(W("msyh.ttc"))); var op = Path.Combine(Paths.Root, "one.ttf"); File.WriteAllBytes(op, one);
    Ok(one[0] == 0 && one[1] == 1 && one.Length < new FileInfo(W("msyh.ttc")).Length && FontDesign.HasChinese(op) && new System.Windows.Media.GlyphTypeface(new Uri(op)).GlyphCount == new System.Windows.Media.GlyphTypeface(new Uri(W("msyh.ttc"))).GlyphCount, "从 ttc 里取出一种字体");
    Ok(FontFiles.Apply(h3v.Dir, W("msyh.ttc")) == null && File.ReadAllBytes(Path.Combine(ff0, Mine()[0])).SequenceEqual(one), "ttc 放进去的是普通字体");
    using (new FileStream(Path.Combine(fm, "A.json"), FileMode.Open, FileAccess.Read, FileShare.None)) Ok(FontFiles.Apply(h3v.Dir, null) != null, "清单被占用时说明原因");
    Ok(FontFiles.RestoreAll() && Rd("A.json") == jA && Rd(fbk) == jC && Mine().Length == 0, "换回原来的，放进去的字体也删掉");
    var key = FontDesign.Import(W("comic.ttf")); var key2 = FontDesign.Import(W("msyh.ttc")); Ok(FontDesign.Preview(FontDesign.Find(key2)!.File) != null && FontDesign.HasChinese(FontDesign.Find(key2)!.File), "连着导入几个字体都能用"); Ok(FontDesign.Find(key2) is { } fc && File.Exists(fc.File) && FontDesign.Find("custom:..\\..\\x") == null && FontDesign.Find("没有.ttf") == null && FontDesign.Find("") == null, "导入字体，找不到的当成没选");
    string Bad(byte[] b) { var f = Path.Combine(Paths.Root, "bad.ttf"); File.WriteAllBytes(f, b); try { FontDesign.Import(f); return ""; } catch (InvalidDataException e) { return e.Message; } }
    Ok(Bad(Encoding.UTF8.GetBytes("不是字体文件")).Contains("不是能用的") && Bad([1]).Contains("不是能用的") && Bad([0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]).Contains("打不开") && Bad([0x74, 0x74, 0x63, 0x66, 0, 1, 0, 0, 0, 0, 0, 1, 255, 255, 255, 255]).Contains("不是能用的") && FontDesign.Find(key2) != null, "坏字体会说明原因，不影响已有的");
}

// ---- 账号 ----
var acc = new Account { Id = 7, Name = "测试", Note = "备注" }; acc.SetCookie("FAKE_SECRET"); AccountStore.Save(new[] { acc });
Ok(!File.ReadAllText(Paths.AccountsFile).Contains("FAKE_SECRET"), "磁盘上没有明文凭证");
Ok(AccountStore.Load().Single().Cookie() == "FAKE_SECRET", "能读回来");
File.WriteAllText(Paths.AccountsFile, "坏文件"); Ok(AccountStore.Load().Count == 0 && File.Exists(Paths.AccountsFile + ".bad"), "文件损坏会留一份");
var g = GameTarget.Parse("https://www.roblox.com/games/123456/x?privateServerLinkCode=abc"); Ok(g!.DeepLink == "roblox://experiences/start?placeId=123456&linkCode=abc", "私服链接");
Ok(GameTarget.Parse("https://www.roblox.com/share?code=ab12&type=Server")!.DeepLink.Contains("code=ab12") && GameTarget.Parse("你好") == null, "分享链接");

// ---- FastFlag ----
Ok(Launcher.CheckFlags("{\"a\":1}") == null && Launcher.CheckFlags("{") != null && Launcher.CheckFlags("[]") != null && Launcher.CheckFlags("{\"a\":{}}") != null, "FastFlag 检查");
Paths.AtomicWrite(Paths.FlagsFile, Encoding.UTF8.GetBytes("{\"FFlagX\":\"True\"}")); Launcher.ApplyFlags(h3v.Dir); var ff = Path.Combine(h3v.Dir, @"ClientSettings\ClientAppSettings.json");
Ok(File.Exists(ff), "写入 FastFlag"); Paths.AtomicWrite(Paths.FlagsFile, Encoding.UTF8.GetBytes("{}")); Launcher.ApplyFlags(h3v.Dir); Ok(!File.Exists(ff), "清空 FastFlag");
{
    var od = Directory.CreateDirectory(Path.Combine(Paths.Root, "other-ver")).FullName; var of = Path.Combine(od, @"ClientSettings\ClientAppSettings.json"); const string was = "{\n  \"FFlagOld\": \"False\",\n  \"FFlagX\": \"False\"\n}";
    void Flags(string s) => Paths.AtomicWrite(Paths.FlagsFile, Encoding.UTF8.GetBytes(s)); string At(string k) => System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(of))![k]?.ToString() ?? "-";
    Paths.AtomicWrite(of, Encoding.UTF8.GetBytes(was)); Flags("{}"); Ok(Launcher.ApplyFlags(od, false) == null && File.ReadAllText(of) == was, "没填 FastFlag 时不动 Bloxstrap 的");
    Flags("{\"FFlagX\":true,\"DFIntY\":60}"); Ok(Launcher.ApplyFlags(od, false) == null && At("FFlagOld") == "False" && At("FFlagX") == "True" && At("DFIntY") == "60", "和原来的合并，都写成文字");
    Flags("{\"DFIntY\":\"7\"}"); Launcher.ApplyFlags(od, false); Ok(At("FFlagX") == "False" && At("DFIntY") == "7", "删掉一项后变回原来的值"); Flags("{}"); Launcher.ApplyFlags(od, false); Ok(File.ReadAllText(of) == was, "清空后恢复原样");
    File.Delete(of); Flags("{\"A\":\"1\"}"); Launcher.ApplyFlags(od, false); Ok(At("A") == "1", "原来没有文件也能写"); Flags("{}"); Launcher.ApplyFlags(od, false); Ok(!File.Exists(of), "清空后删掉");
    Flags("{\"A\":\"1\"}"); Launcher.ApplyFlags(od, false); File.WriteAllText(of, was); Flags("{}"); Launcher.ApplyFlags(od, false); Ok(File.ReadAllText(of) == was, "别的程序后来改过的不动");
    Flags("{\"A\":\"1\"}"); File.SetAttributes(of, FileAttributes.ReadOnly); Ok(Launcher.ApplyFlags(od, false) != null, "写不进去会说"); File.SetAttributes(of, FileAttributes.Normal); Flags("{}");
}

// ---- 网页接管（用测试专用的注册表路径）----
Protocol.Base = @"Software\PodstrapTest_" + Environment.ProcessId; var st = new Settings(); var pk1 = Protocol.Base + @"\roblox-player\shell\open\command";
using (var k = Registry.CurrentUser.CreateSubKey(pk1)) k.SetValue("", "OLD");
string? Val() { using var k = Registry.CurrentUser.OpenSubKey(pk1); return k?.GetValue("") as string; }
Protocol.Enable(st, @"C:\x\Podstrap.exe"); Ok(Val()!.Contains("Podstrap.exe"), "接管"); Protocol.Enable(st, @"C:xAurastrap.exe"); Ok(st.OldProtocol["roblox-player"] == "OLD", "改名后不把旧程序当成原值"); Protocol.Enable(st, @"C:\x\Podstrap.exe"); Ok(st.OldProtocol["roblox-player"] == "OLD", "重复接管不丢原值");
Protocol.Disable(Settings.Load()); Ok(Val() == "OLD", "重启后也能还原");
Protocol.Enable(st, @"C:\x\Podstrap.exe"); using (var k = Registry.CurrentUser.CreateSubKey(pk1)) k.SetValue("", "OTHER"); Protocol.Disable(st); Ok(Val() == "OTHER", "被别人改走就不动");
Registry.CurrentUser.DeleteSubKeyTree(Protocol.Base);

Console.WriteLine($"通过 {pass}，失败 {fail}");
return fail == 0 ? 0 : 1;
