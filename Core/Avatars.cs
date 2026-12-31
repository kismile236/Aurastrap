using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace Podstrap.Core;

/// <summary>Roblox 头像。用的是公开接口，只发账号编号，不发登录凭证。图片存在本机，没网时也能显示。</summary>
public static class Avatars
{
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(12) };
    public static string FileOf(long id) => Path.Combine(Paths.AvatarDir, id + ".png");

    public static ImageSource? Cached(long id)
    {
        try
        {
            if (!File.Exists(FileOf(id))) return null;
            var b = new BitmapImage();
            b.BeginInit();
            b.CacheOption = BitmapCacheOption.OnLoad;
            b.StreamSource = new MemoryStream(File.ReadAllBytes(FileOf(id)));
            b.EndInit();
            b.Freeze();
            return b;
        }
        catch { return null; }
    }

    /// <summary>从接口的回答里挑出已经画好的头像地址。没画好的（Pending）等会儿再问。</summary>
    public static List<(long id, string url)> Parse(string json)
    {
        var r = new List<(long, string)>();
        using var d = JsonDocument.Parse(json);
        foreach (var e in d.RootElement.GetProperty("data").EnumerateArray())
            if (e.GetProperty("state").GetString() == "Completed" && Uri.TryCreate(e.GetProperty("imageUrl").GetString(), UriKind.Absolute, out var u) &&
                u.Scheme == "https" && u.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase))
                r.Add((e.GetProperty("targetId").GetInt64(), u.ToString()));
        return r;
    }

    /// <summary>下载头像，每下好一张就通知一次。网络不通就算了，继续用旧的。</summary>
    public static async Task UpdateAsync(IEnumerable<long> ids, Action<long> updated)
    {
        var left = ids.Distinct().ToList();
        for (int round = 0; round < 3 && left.Count > 0; round++)
        {
            if (round > 0) await Task.Delay(3000);
            foreach (var part in left.ToList().Chunk(100))
                try
                {
                    var json = await http.GetStringAsync($"https://thumbnails.roblox.com/v1/users/avatar-headshot?userIds={string.Join(",", part)}&size=150x150&format=Png&isCircular=false");
                    foreach (var (id, url) in Parse(json))
                    {
                        var data = await http.GetByteArrayAsync(url);
                        await Task.Run(() => Paths.AtomicWrite(FileOf(id), data));
                        left.Remove(id);
                        updated(id);
                    }
                }
                catch { }
        }
    }
    public static void Remove(long id) { try { File.Delete(FileOf(id)); } catch { } }
}
