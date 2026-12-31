using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Podstrap.Core;

/// <summary>一个选项：每个选择对应几条 FastFlag，第 0 个总是“不写”。只有两个选择的显示成开关。</summary>
public record FlagOption(string Name, params (string Label, (string Key, string Value)[] Flags)[] Choices)
{
    public bool IsSwitch => Choices.Length == 2;
    public IEnumerable<string> Keys => Choices.SelectMany(c => c.Flags).Select(f => f.Key).Distinct();
    /// <summary>选项旁边问号里的说明；留空则不显示。</summary>
    public string? Hint { get; init; }
}

/// <summary>
/// FastFlag 页上的常用选项。大部分来自 Roblox 官方白名单（启动时 JSON 也认）：
/// https://devforum.roblox.com/t/allowlist-for-local-client-configuration-via-fast-flags/3966569
/// 贴图质量使用当前客户端仍存在的 FIntDebugTextureManagerSkipMips，由实时注入生效。
/// </summary>
public static class FlagOptions
{
    static readonly (string, string)[] None = [];
    static (string, (string, string)[]) Lod(string label, string v) => (label, new[] { "", "L12", "L23", "L34" }.Select(s => ("DFIntCSGLevelOfDetailSwitchingDistance" + s, v)).ToArray());
    static (string, (string, string)[]) Texture(string label, string v) => (label, [("FIntDebugTextureManagerSkipMips", v)]);
    static FlagOption Switch(string name, params (string, string)[] flags) => new(name, ("", None), ("", flags));

    public static readonly FlagOption[] All =
    [
        new("图形接口", ("默认", None), ("D3D11", [("FFlagDebugGraphicsPreferD3D11", "True")]), ("Vulkan", [("FFlagDebugGraphicsPreferVulkan", "True")]), ("OpenGL", [("FFlagDebugGraphicsPreferOpenGL", "True")]))
        {
            Hint = "决定 Roblox 用哪套图形 API 渲染，不影响画质。日常保持“默认”最稳；黑屏、闪退可试 D3D11；Vulkan 可能更快但更看驱动；OpenGL 仅用于排错。改后建议重启由极光启动的窗口。",
        },
        new("抗锯齿", [("默认", None), .. new[] { "1", "2", "4", "8" }.Select(n => (n + "x", new[] { ("FIntDebugForceMSAASamples", n) }))])
        {
            Hint = "设置 MSAA（多重采样抗锯齿）的采样数。数字越大，画面边缘越平滑，但越吃显卡；低配机器选 1x 或保持“默认”即可。",
        },
        new("贴图质量", ("默认", None), Texture("最低", "4"), Texture("低", "2"), Texture("中", "1"), Texture("高", "0"))
        {
            Hint = "控制贴图清晰度。最低和低档会省显存、提升帧率，但画面更糊；高档保留完整细节。此项依赖实时注入，未被极光接管的窗口可能不生效。",
        },
        new("模型细节", ("默认", None), Lod("最低", "0"), Lod("最高", "10000"))
        {
            Hint = "调整模型细节等级（LOD）的切换距离。最低会更快切到低细节模型，帧率更高但模型更粗糙；最高则尽量保留精细模型。",
        },
        new("强制渲染等级", [("默认", None), .. new[] { "1", "3", "6", "10", "14", "21" }.Select(n => (n, new[] { ("DFIntDebugFRMQualityLevelOverride", n) }))])
        {
            Hint = "覆盖 Roblox 的渲染质量等级（FRM）。数字越小越省性能、画面越简；数字越大画面越精细、越吃显卡。不确定就保持“默认”。",
        },
        Switch("去掉草", ("FIntFRMMaxGrassDistance", "0"), ("FIntFRMMinGrassDistance", "0")) with
        {
            Hint = "把草丛的绘制距离设为 0，不再渲染草。能减轻显卡负担，但部分地图会显得空。",
        },
        Switch("草不摆动", ("FIntGrassMovementReducedMotionFactor", "0")) with
        {
            Hint = "把草的摆动幅度设为 0：草还在，只是不再摇动。能减少一点动画开销，常和“去掉草”一起开。",
        },
        Switch("灰色天空", ("FFlagDebugSkyGray", "True")) with
        {
            Hint = "让天空强制显示为灰色，不再着色天空盒。能省一点绘制开销，但画面会比较单调。",
        },
        Switch("暂停光影更新", ("DFFlagDebugPauseVoxelizer", "True")) with
        {
            Hint = "暂停体素光影的更新计算。能提高帧率，但场景光照会停在当前状态，移动后可能不刷新。",
        },
        Switch("忽略系统缩放", ("DFFlagDisableDPIScale", "True")) with
        {
            Hint = "关闭 Roblox 对 Windows 显示缩放的适配，按 100% 比例渲染。高分屏上画面可能更锐利，但界面会变小。",
        },
        Switch("Alt+Enter 独占全屏", ("FFlagHandleAltEnterFullscreenManually", "False")) with
        {
            Hint = "开启后，游戏中按 Alt+Enter 可切换独占全屏（Direct3D）。可能降低输入延迟，但切窗、录屏或叠加层可能受影响；遇到问题关掉即可。",
        },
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
