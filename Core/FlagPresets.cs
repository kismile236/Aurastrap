using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Podstrap.Core;

/// <summary>一键画质预设：只改画质相关的 FastFlag，图形接口和其他手写项原样留着。</summary>
public record FlagPreset(string Id, string Name, string Description, (string Key, string Value)[] Flags);

public static class FlagPresets
{
    /// <summary>预设会接管、也会被“恢复画质默认”清掉的项。</summary>
    public static readonly string[] ManagedKeys =
    [
        "FIntDebugForceMSAASamples",
        "FIntDebugTextureManagerSkipMips",
        "DFIntCSGLevelOfDetailSwitchingDistance",
        "DFIntCSGLevelOfDetailSwitchingDistanceL12",
        "DFIntCSGLevelOfDetailSwitchingDistanceL23",
        "DFIntCSGLevelOfDetailSwitchingDistanceL34",
        "DFIntDebugFRMQualityLevelOverride",
        "FIntFRMMaxGrassDistance",
        "FIntFRMMinGrassDistance",
        "FIntGrassMovementReducedMotionFactor",
        "FFlagDebugSkyGray",
        "DFFlagDebugPauseVoxelizer",
        "FFlagRenderParticlesSimulateNonVisible",
    ];

    static readonly HashSet<string> Managed = new(ManagedKeys, StringComparer.Ordinal);

    static (string, string)[] Lod(string v) => [("DFIntCSGLevelOfDetailSwitchingDistance", v), ("DFIntCSGLevelOfDetailSwitchingDistanceL12", v), ("DFIntCSGLevelOfDetailSwitchingDistanceL23", v), ("DFIntCSGLevelOfDetailSwitchingDistanceL34", v)];
    static (string, string)[] Texture(string v) => [("FIntDebugTextureManagerSkipMips", v)];
    static (string, string)[] NoGrass(bool low) => [("FIntFRMMaxGrassDistance", low ? "0" : "100"), ("FIntFRMMinGrassDistance", low ? "0" : "25"), ("FIntGrassMovementReducedMotionFactor", low ? "0" : "50")];

    static (string, string)[] LowFlags() => [.. Texture("2"), .. Lod("0"), ("DFIntDebugFRMQualityLevelOverride", "3"), ("FIntDebugForceMSAASamples", "1"), .. NoGrass(true), ("FFlagDebugSkyGray", "False"), ("DFFlagDebugPauseVoxelizer", "False"), ("FFlagRenderParticlesSimulateNonVisible", "True")];
    static (string, string)[] BalancedFlags() => [.. Texture("1"), .. Lod("10000"), ("DFIntDebugFRMQualityLevelOverride", "6"), ("FIntDebugForceMSAASamples", "2"), .. NoGrass(false), ("FFlagDebugSkyGray", "False"), ("DFFlagDebugPauseVoxelizer", "False"), ("FFlagRenderParticlesSimulateNonVisible", "True")];
    static (string, string)[] ExtremeFlags() => [.. Texture("4"), .. Lod("0"), ("DFIntDebugFRMQualityLevelOverride", "1"), ("FIntDebugForceMSAASamples", "1"), .. NoGrass(true), ("FFlagDebugSkyGray", "True"), ("DFFlagDebugPauseVoxelizer", "True"), ("FFlagRenderParticlesSimulateNonVisible", "False")];

    public static readonly FlagPreset[] All =
    [
        new("low", "低画质", "贴图降到低档、模型细节最低，关掉草，渲染 3 级、抗锯齿 1x，保留天空和光影。", LowFlags()),
        new("balanced", "均衡流畅", "贴图略降、渲染 6 级、2x 抗锯齿，保留全部模型细节和草。", BalancedFlags()),
        new("extreme", "极限性能", "贴图和模型细节都降到最低，渲染 1 级，关掉草，再关掉光影更新、天空着色和看不见的粒子模拟，降低 CPU 占用。", ExtremeFlags()),
    ];

    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static Dictionary<string, string> Read(string json)
    {
        var r = new Dictionary<string, string>();
        using var d = JsonDocument.Parse(json);
        foreach (var p in d.RootElement.EnumerateObject()) r[p.Name] = p.Value.ToString();
        return r;
    }

    static string Rewrite(string json, IEnumerable<(string Key, string Value)> flags)
    {
        var all = new JsonObject();
        using var d = JsonDocument.Parse(json);
        foreach (var p in d.RootElement.EnumerateObject()) all[p.Name] = JsonNode.Parse(p.Value.GetRawText()); // 重复写的以后面那条为准
        foreach (var k in ManagedKeys) all.Remove(k);
        foreach (var (k, v) in flags) all[k] = v;
        return all.Count == 0 ? "{\r\n}" : all.ToJsonString(Pretty);
    }

    public static bool IsManagedKey(string key) => Managed.Contains(key);

    /// <summary>现在画质项全是默认（一项都没写）。</summary>
    public static bool IsDefault(string json)
    {
        var now = Read(json);
        return !ManagedKeys.Any(now.ContainsKey);
    }

    /// <summary>套的是第几个预设，-1 表示手写了别的值或者用了一部分。</summary>
    public static int CurrentIndex(string json)
    {
        var now = Read(json);
        var present = ManagedKeys.Where(now.ContainsKey).ToHashSet();
        for (var i = 0; i < All.Length; i++)
        {
            var f = All[i].Flags;
            if (present.SetEquals(f.Select(x => x.Key)) && f.All(x => string.Equals(now[x.Key], x.Value, StringComparison.OrdinalIgnoreCase))) return i;
        }
        return -1;
    }

    /// <summary>套用预设：清掉全部画质项，再写入这组值。其他 FastFlag 原样留着。</summary>
    public static string Apply(string json, string id)
    {
        var p = All.FirstOrDefault(x => x.Id == id) ?? throw new ArgumentException("没有这个预设：" + id, nameof(id));
        return Rewrite(json, p.Flags);
    }

    /// <summary>恢复画质默认：只清掉预设接管的那几项，其他手写 FastFlag 不动。</summary>
    public static string Reset(string json) => Rewrite(json, []);
}
