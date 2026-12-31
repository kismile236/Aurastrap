using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace Podstrap.Core;

public record RobloxVersion(string Hash, string Version, string Source, string Dir)
{
    public bool Managed => Source == "极光";
    /// <summary>界面上显示的编号，不带 version- 前缀。</summary>
    public string Id => Hash.Replace("version-", "");
}
public record Package(string Name, string Md5, long Packed, long Size);
public record InstallProgress(string Stage, double Fraction, string Detail);

public static class VersionStore
{
    public static readonly Regex HashRx = new("^version-[0-9a-f]{16}$");

    /// <summary>接受 version-xxxx，或只有后面 16 位。</summary>
    public static string? NormalizeHash(string? s)
    {
        s = (s ?? "").Trim().ToLowerInvariant();
        if (Regex.IsMatch(s, "^[0-9a-f]{16}$")) s = "version-" + s;
        return HashRx.IsMatch(s) ? s : null;
    }

    static bool Complete(string d) => File.Exists(Path.Combine(d, "RobloxPlayerBeta.exe")) && File.Exists(Path.Combine(d, "RobloxPlayerBeta.dll"))
        && File.Exists(Path.Combine(d, "AppSettings.xml")) && Directory.Exists(Path.Combine(d, "content"));

    public static List<RobloxVersion> Installed()
    {
        var r = new List<RobloxVersion>();
        foreach (var (root, src) in new[] { (Paths.Versions, "极光"), (Path.Combine(Paths.RobloxRoot, "Versions"), "官方"), (Path.Combine(Paths.BloxstrapRoot, "Versions"), "Bloxstrap") })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var d in Directory.GetDirectories(root))
                if (HashRx.IsMatch(Path.GetFileName(d)) && Complete(d))
                    r.Add(new(Path.GetFileName(d), FileVer(Path.Combine(d, "RobloxPlayerBeta.exe")), src, d));
        }
        return r.OrderByDescending(v => System.Version.TryParse(v.Version, out var x) ? x : new Version(0, 0)).ToList();
    }

    /// <summary>编号对应的版本和里面主程序的版本对不上，说明新旧文件混在一起了，开出来会白屏或出错。</summary>
    public static bool Mixed(RobloxVersion v, IEnumerable<KnownVersion> known)
        => v.Version != "" && known.FirstOrDefault(k => k.Hash == v.Hash) is { Version: not "" } k && k.Version != v.Version;

    static string FileVer(string exe)
    {
        try { return (FileVersionInfo.GetVersionInfo(exe).FileVersion ?? "").Replace(", ", "."); } // 末段超过 65535，数字字段会被截断，只能用文字字段
        catch { return ""; }
    }

    /// <summary>只允许删除极光自己下载的版本；先删指向它的联接，再删目录。</summary>
    public static void Delete(RobloxVersion v)
    {
        var root = Path.GetFullPath(Paths.Versions) + Path.DirectorySeparatorChar;
        if (!v.Managed || !Path.GetFullPath(v.Dir).StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("只能删除极光自己下载的版本。");
        if (RobloxProcesses.List().Any(p => p.Path.Contains(v.Hash, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("这个版本正在运行，请先关掉对应的窗口。");
        Launcher.RemoveSlots(v.Dir);
        Directory.Delete(v.Dir, true);
    }
}

public static class Installer
{
    static readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
    // PODSTRAP_CDN 只接受本机地址，仅供测试
    static string Cdn => Environment.GetEnvironmentVariable("PODSTRAP_CDN") is string s && s.StartsWith("http://127.0.0.1:") ? s : "https://setup.rbxcdn.com";

    /// <summary>这个版本什么时候放到 Roblox 服务器上的；查不到返回 null。</summary>
    public static async Task<DateTime?> ReleasedAsync(string hash)
    {
        if (!VersionStore.HashRx.IsMatch(hash)) return null;
        for (int i = 0; i < 2; i++)
            try
            {
                using var stop = new CancellationTokenSource(12000);
                using var r = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{Cdn}/{hash}-rbxPkgManifest.txt"), stop.Token);
                return r.IsSuccessStatusCode ? r.Content.Headers.LastModified?.UtcDateTime : null;
            }
            catch { }
        return null;
    }

    public static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RobloxApp.zip"] = "", ["WebView2.zip"] = "", ["shaders.zip"] = "shaders", ["ssl.zip"] = "ssl", ["WebView2RuntimeInstaller.zip"] = "WebView2RuntimeInstaller",
        ["content-avatar.zip"] = @"content\avatar", ["content-configs.zip"] = @"content\configs", ["content-fonts.zip"] = @"content\fonts", ["content-sky.zip"] = @"content\sky",
        ["content-sounds.zip"] = @"content\sounds", ["content-textures2.zip"] = @"content\textures", ["content-models.zip"] = @"content\models",
        ["content-textures3.zip"] = @"PlatformContent\pc\textures", ["content-terrain.zip"] = @"PlatformContent\pc\terrain", ["content-platform-fonts.zip"] = @"PlatformContent\pc\fonts",
        ["content-platform-dictionaries.zip"] = @"PlatformContent\pc\shared_compression_dictionaries",
        ["extracontent-luapackages.zip"] = @"ExtraContent\LuaPackages", ["extracontent-translations.zip"] = @"ExtraContent\translations", ["extracontent-models.zip"] = @"ExtraContent\models",
        ["extracontent-textures.zip"] = @"ExtraContent\textures", ["extracontent-places.zip"] = @"ExtraContent\places",
    };
    // 安装器和启动器用不到，装了反而会自动升级
    static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { "RobloxPlayerInstaller.exe", "RobloxPlayerLauncher.exe" };

    public static List<Package> ParseManifest(string text)
    {
        var l = text.Split('\n').Select(x => x.Trim()).Where(x => x != "").ToList();
        if (l.Count == 0 || l[0] != "v0" || (l.Count - 1) % 4 != 0) throw new InvalidDataException("安装清单的格式不认识。");
        var r = new List<Package>();
        for (int i = 1; i < l.Count; i += 4)
        {
            if (!Regex.IsMatch(l[i], @"^[A-Za-z0-9._-]+$") || !Regex.IsMatch(l[i + 1], "^[0-9a-fA-F]{32}$")) throw new InvalidDataException("安装清单内容异常：" + l[i]);
            r.Add(new(l[i], l[i + 1].ToLowerInvariant(), long.Parse(l[i + 2]), long.Parse(l[i + 3])));
        }
        return r;
    }

    public static async Task<RobloxVersion> InstallAsync(string hash, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        if (!VersionStore.HashRx.IsMatch(hash)) throw new ArgumentException("版本编号不对。");
        var final = Path.Combine(Paths.Versions, hash);
        if (Directory.Exists(final)) throw new InvalidOperationException("这个版本已经下载过了。");
        progress.Report(new("正在查询版本", 0, hash));
        using var mr = await http.GetAsync($"{Cdn}/{hash}-rbxPkgManifest.txt", ct);
        if (mr.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) throw new InvalidOperationException("Roblox 服务器上没有这个版本，请检查编号（要填 Windows 玩家版的）。");
        mr.EnsureSuccessStatusCode();
        var pk = ParseManifest(await mr.Content.ReadAsStringAsync(ct)).Where(p => !Skip.Contains(p.Name)).ToList();
        if (!pk.Any(p => p.Name == "RobloxApp.zip")) throw new InvalidOperationException("这个编号不是 Windows 玩家版。");
        if (pk.FirstOrDefault(p => !Map.ContainsKey(p.Name)) is { } unknown) throw new InvalidOperationException($"这个版本里有不认识的组件 {unknown.Name}，装出来可能打不开，已停止。");
        long total = pk.Sum(p => p.Packed), need = total + pk.Sum(p => p.Size);
        Directory.CreateDirectory(Paths.Root);
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Paths.Root))!).AvailableFreeSpace < need + (200L << 20)) throw new IOException($"磁盘空间不够，至少需要 {(need >> 20) + 200} MB。");

        var dl = Path.Combine(Paths.Downloads, hash);
        Directory.CreateDirectory(dl);
        long done = 0, last = 0;
        var gate = new SemaphoreSlim(4);
        var sw = Stopwatch.StartNew();
        void Tick(long n)
        {
            var d = Interlocked.Add(ref done, n);
            var now = sw.ElapsedMilliseconds;
            var prev = Interlocked.Read(ref last);
            if (n == 0 || now - prev > 100 && Interlocked.CompareExchange(ref last, now, prev) == prev)
                progress.Report(new("正在下载", 0.85 * d / Math.Max(1, total), $"{d >> 20} / {total >> 20} MB"));
        }
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var tasks = pk.Select(async p =>
            {
                await gate.WaitAsync(linked.Token);
                try { await FetchAsync(hash, p, Path.Combine(dl, p.Name), Tick, linked.Token); }
                catch { linked.Cancel(); throw; }
                finally { gate.Release(); }
            }).ToList();
            try { await Task.WhenAll(tasks); }
            catch
            {
                ct.ThrowIfCancellationRequested();
                // 报第一个真正的错误，而不是因它而起的取消
                if (tasks.Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException!).FirstOrDefault() is { } real) throw real;
                throw;
            }
        }
        Tick(0);

        var partial = final + ".partial";
        await Task.Run(() =>
        {
            if (Directory.Exists(partial)) Directory.Delete(partial, true);
            int i = 0;
            foreach (var p in pk)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report(new("正在解压", 0.85 + 0.15 * i++ / pk.Count, p.Name));
                Extract(Path.Combine(dl, p.Name), Path.Combine(partial, Map[p.Name]), ct);
            }
            File.WriteAllText(Path.Combine(partial, "AppSettings.xml"), "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<Settings>\r\n\t<ContentFolder>content</ContentFolder>\r\n\t<BaseUrl>http://www.roblox.com</BaseUrl>\r\n</Settings>\r\n");
            if (!Complete(partial)) throw new InvalidDataException("解压后缺少必要文件，这个版本用不了。");
            Directory.Move(partial, final);
            Directory.Delete(dl, true);
        }, ct);
        progress.Report(new("完成", 1, hash));
        return VersionStore.Installed().First(v => v.Dir.Equals(final, StringComparison.OrdinalIgnoreCase));
    }

    static bool Complete(string d) => File.Exists(Path.Combine(d, "RobloxPlayerBeta.exe")) && File.Exists(Path.Combine(d, "RobloxPlayerBeta.dll")) && Directory.Exists(Path.Combine(d, "content"));

    static bool Md5Ok(string f, Package p)
    {
        if (!File.Exists(f) || new FileInfo(f).Length != p.Packed) return false;
        using var s = File.OpenRead(f);
        return Convert.ToHexString(MD5.HashData(s)).Equals(p.Md5, StringComparison.OrdinalIgnoreCase);
    }

    static async Task FetchAsync(string hash, Package p, string file, Action<long> tick, CancellationToken ct)
    {
        if (Md5Ok(file, p)) { tick(p.Packed); return; } // 上次已经下好的不重复下载
        for (int attempt = 1; ; attempt++)
        {
            long got = 0;
            try
            {
                using var r = await http.GetAsync($"{Cdn}/{hash}-{p.Name}", HttpCompletionOption.ResponseHeadersRead, ct);
                r.EnsureSuccessStatusCode();
                await using (var src = await r.Content.ReadAsStreamAsync(ct))
                await using (var dst = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
                {
                    var buf = new byte[1 << 16];
                    while (true)
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        idle.CancelAfter(30000); // 30 秒没收到数据算断线
                        int n;
                        try { n = await src.ReadAsync(buf, idle.Token); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("下载超时"); }
                        if (n == 0) break;
                        got += n;
                        if (got > p.Packed) throw new InvalidDataException("大小不符");
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        tick(n);
                    }
                }
                if (Md5Ok(file, p)) return;
                throw new InvalidDataException("校验不通过");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (got > 0) tick(-got);
                try { File.Delete(file); } catch { }
                if (attempt >= 3) throw new IOException($"{p.Name} 下载失败：{e.Message}");
                await Task.Delay(800 * attempt, ct);
            }
        }
    }

    static void Extract(string zip, string dest, CancellationToken ct)
    {
        var baseDir = Path.GetFullPath(dest).TrimEnd('\\') + "\\";
        Directory.CreateDirectory(baseDir);
        using var z = ZipFile.OpenRead(zip);
        foreach (var e in z.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var rel = e.FullName.Replace('/', '\\').TrimStart('\\');
            if (rel == "") continue;
            var target = Path.GetFullPath(Path.Combine(baseDir, rel));
            if (!target.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("压缩包里有越界路径，已停止。");
            if (rel.EndsWith('\\')) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            e.ExtractToFile(target, true);
        }
    }
}
