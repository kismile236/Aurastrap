using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Podstrap.Core;

public record UpdateInfo(Version Version, string Name, string Sha256, long Size);

/// <summary>
/// 自动更新。先看 update.json 里的版本号，有新的就下载 exe，核对后换掉硬盘上的，重开后生效。
/// update.json 带签名，私钥只在作者电脑上：就算下载的地方被人动了手脚，不是作者签的也装不上。
/// </summary>
public static class Updater
{
    /// <summary>中文版和英文版各更新各的。</summary>
    public const string Edition = "zh";
    const string Repo = "https://github.com/kismile236/Aurastrap/releases/";
    const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEzx/mgloDj4oxT0VMrLspC7lngCyazUxIZSd4VAvqln/0c5+ZDQ42q96LSpM6e/dscluFNkKU5KM3P0o2oGNYBg==";
    const long MaxSize = 200L << 20;
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(10), MaxResponseContentBufferSize = MaxSize };

    /// <summary>测试时换成本机的地址；签名照样要对。</summary>
    static readonly string? TestBase = Paths.Testing ? Environment.GetEnvironmentVariable("PODSTRAP_UPDATE") : null;
    public static bool Enabled => !Paths.Testing || TestBase != null;
    static string Latest(string f) => TestBase != null ? TestBase + f : Repo + "latest/download/" + f;
    static string Of(Version v, string f) => TestBase != null ? TestBase + f : $"{Repo}download/v{v}/{f}";

    public static Version Running => typeof(Updater).Assembly.GetName().Version!;
    /// <summary>硬盘上的极光是哪个版本。更新过还没重开时，会比正在运行的新。</summary>
    public static Version OnDisk(string exe)
    {
        try
        {
            var f = new FileInfo(exe);
            var key = (exe, f.LastWriteTimeUtc, f.Length);
            if (disk.key == key) return disk.version;
            // 不能直接查：exe 正在运行时，Windows 按路径给出的是内存里旧的那个。复制一份再查
            var copy = Path.Combine(Directory.CreateDirectory(Path.Combine(Paths.Root, "Update")).FullName, $"check-{Guid.NewGuid():N}.exe");
            try
            {
                File.Copy(exe, copy);
                var i = FileVersionInfo.GetVersionInfo(copy);
                disk = (key, new(i.FileMajorPart, i.FileMinorPart, i.FileBuildPart, i.FilePrivatePart));
            }
            finally { try { File.Delete(copy); } catch { } }
            return disk.version;
        }
        catch { return new(); }
    }
    static ((string, DateTime, long) key, Version version) disk;

    public static bool Signed(byte[] data, byte[] sig, string publicKey = PublicKey)
    {
        try
        {
            using var k = ECDsa.Create();
            k.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return k.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch { return false; }
    }

    /// <summary>读签过名的 update.json。内容不对就报错。</summary>
    public static UpdateInfo Parse(byte[] json, string edition = Edition)
    {
        using var d = JsonDocument.Parse(json);
        var f = d.RootElement.GetProperty(edition);
        var v = Version.Parse(d.RootElement.GetProperty("version").GetString()!);
        var r = new UpdateInfo(v, f.GetProperty("name").GetString()!, f.GetProperty("sha256").GetString()!, f.GetProperty("size").GetInt64());
        if (v.Build < 0 || v.Revision >= 0 || r.Size is <= 0 or > MaxSize || !Regex.IsMatch(r.Name, @"^[A-Za-z0-9][A-Za-z0-9._-]*\.exe$") || !Regex.IsMatch(r.Sha256, "^[0-9A-Fa-f]{64}$"))
            throw new InvalidDataException("更新信息不对");
        return r;
    }

    /// <summary>有比 have 新的就返回，没有返回 null。连不上或签名不对会报错。</summary>
    public static async Task<UpdateInfo?> CheckAsync(Version have)
    {
        var json = await http.GetByteArrayAsync(Latest("update.json"));
        var sig = await http.GetByteArrayAsync(Latest("update.sig"));
        if (!Signed(json, sig)) throw new InvalidDataException("更新的签名不对，没有安装");
        var u = Parse(json);
        return u.Version > new Version(have.Major, have.Minor, Math.Max(0, have.Build)) ? u : null;
    }

    static bool Matches(string file, UpdateInfo u)
    {
        if (!File.Exists(file) || new FileInfo(file).Length != u.Size) return false;
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s)).Equals(u.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>下载并换掉 exe。下好的先留着，换不了时下次不用重新下载。</summary>
    public static async Task InstallAsync(UpdateInfo u, string exe)
    {
        var file = Path.Combine(Paths.Root, "Update", $"{u.Version}-{Edition}.exe");
        if (!await Task.Run(() => Matches(file, u)))
        {
            var data = await http.GetByteArrayAsync(Of(u.Version, u.Name));
            await Task.Run(() => Paths.AtomicWrite(file, data));
            if (!await Task.Run(() => Matches(file, u))) { File.Delete(file); throw new InvalidDataException("更新文件不完整，没有安装"); }
        }
        await Task.Run(() => Replace(file, exe));
        try { File.Delete(file); } catch { }
    }

    /// <summary>正在运行的 exe 不能覆盖，但可以改名：旧的改成 .old，再把新的放到原来的位置。</summary>
    public static void Replace(string file, string exe)
    {
        var fresh = exe + ".new";
        File.Copy(file, fresh, true); // 先放到同一个文件夹，最后一步改名就不会只换到一半
        try
        {
            try { File.Move(fresh, exe, true); return; } // 更新过还没重开时，原位置的 exe 没在运行，可以直接换
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var old = exe + ".old";
            File.Move(exe, old, true);
            try { File.Move(fresh, exe); }
            catch { File.Move(old, exe); throw; }
        }
        finally { try { File.Delete(fresh); } catch { } }
    }

    /// <summary>重开以后删掉旧的 exe。上一个进程可能还没退完，多试几次。</summary>
    public static async Task CleanAsync(string exe)
    {
        for (int i = 0; i < 5 && File.Exists(exe + ".old"); i++)
        {
            try { File.Delete(exe + ".old"); } catch { }
            await Task.Delay(3000);
        }
    }
}
