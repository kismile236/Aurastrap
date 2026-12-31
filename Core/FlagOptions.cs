using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Podstrap.Core;

/// <summary>一个选项：每个选择对应几条 FastFlag，第 0 个总是“不写”。只有两个选择的显示成开关。</summary>
public record FlagOption(string Name, params (string Label, (string Key, string Value)[] Flags)[] Choices)
{
    public bool IsSwitch => Choices.Length == 2;
    public IEnumerable<string> Keys => Choices.SelectMany(c => c.Flags).Select(f => f.Key).Distinct();
}

/// <summary>
/// FastFlag 页上的选项。只放 Roblox 官方白名单里的，别的它不认：
/// https://devforum.roblox.com/t/allowlist-for-local-client-configuration-via-fast-flags/3966569
/// </summary>
public static class FlagOptions
{
    static readonly (string, string)[] None = [];
    static (string, (string, string)[]) Lod(string label, string v) => (label, new[] { "", "L12", "L23", "L34" }.Select(s => ("DFIntCSGLevelOfDetailSwitchingDistance" + s, v)).ToArray());
    static (string, (string, string)[]) Texture(string label, string v) => (label, [("DFFlagTextureQualityOverrideEnabled", "True"), ("DFIntTextureQualityOverride", v)]);
    static FlagOption Switch(string name, params (string, string)[] flags) => new(name, ("", None), ("", flags));

    public static readonly FlagOption[] All =
    [
        new("图形接口", ("默认", None), ("D3D11", [("FFlagDebugGraphicsPreferD3D11", "True")]), ("Vulkan", [("FFlagDebugGraphicsPreferVulkan", "True")]), ("OpenGL", [("FFlagDebugGraphicsPreferOpenGL", "True")])),
        new("抗锯齿", [("默认", None), .. new[] { "1", "2", "4", "8" }.Select(n => (n + "x", new[] { ("FIntDebugForceMSAASamples", n) }))]),
        new("贴图质量", ("默认", None), Texture("最低", "0"), Texture("低", "1"), Texture("中", "2"), Texture("高", "3")),
        new("模型细节", ("默认", None), Lod("最低", "0"), Lod("最高", "10000")),
        new("强制渲染等级", [("默认", None), .. new[] { "1", "3", "6", "10", "14", "21" }.Select(n => (n, new[] { ("DFIntDebugFRMQualityLevelOverride", n) }))]),
        Switch("去掉草", ("FIntFRMMaxGrassDistance", "0"), ("FIntFRMMinGrassDistance", "0")),
        Switch("灰色天空", ("FFlagDebugSkyGray", "True")),
        Switch("暂停光影更新", ("DFFlagDebugPauseVoxelizer", "True")),
        Switch("忽略系统缩放", ("DFFlagDisableDPIScale", "True")),
        Switch("Alt+Enter 独占全屏", ("FFlagHandleAltEnterFullscreenManually", "False")),
    ];

    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>现在选的是第几个。0 是没写，-1 是手写了别的值。json 要先用 Launcher.CheckFlags 查过。</summary>
    public static int Current(FlagOption o, string json)
    {
        var now = Read(json);
        var mine = o.Keys.Where(now.ContainsKey).ToHashSet();
        if (mine.Count == 0) return 0;
        for (var i = 1; i < o.Choices.Length; i++)
        {
            var f = o.Choices[i].Flags;
            if (mine.SetEquals(f.Select(x => x.Key)) && f.All(x => string.Equals(now[x.Key], x.Value, StringComparison.OrdinalIgnoreCase))) return i;
        }
        return -1;
    }

    /// <summary>换成第 i 个选择，别的 FastFlag 原样留着。</summary>
    public static string Set(FlagOption o, string json, int i)
    {
        var all = new JsonObject();
        using var d = JsonDocument.Parse(json);
        foreach (var p in d.RootElement.EnumerateObject()) all[p.Name] = JsonNode.Parse(p.Value.GetRawText()); // 重复写的以后面那条为准
        foreach (var k in o.Keys) all.Remove(k);
        foreach (var (k, v) in o.Choices[i].Flags) all[k] = v;
        return all.Count == 0 ? "{\r\n}" : all.ToJsonString(Pretty);
    }

    static Dictionary<string, string> Read(string json)
    {
        var r = new Dictionary<string, string>();
        using var d = JsonDocument.Parse(json);
        foreach (var p in d.RootElement.EnumerateObject()) r[p.Name] = p.Value.ToString();
        return r;
    }
}
