using System.Globalization;
using System.Text;

namespace Podstrap.Core;

/// <summary>FastFlag 的运行时类型。Unknown 表示扫描时没能解析出类型，应用时会按 JSON key 前缀再推断。</summary>
public enum FFlagKind
{
    Unknown = 0,
    Bool = 1,
    Int = 2,
    Float = 3,
    String = 4,
}

public enum FFlagWriteFailure
{
    None = 0,
    InvalidAddress,
    Uncommitted,
    ReadOnly,
    AccessDenied,
    ProcessExited,
    Other,
}

/// <summary>一次内存写入的结果；Ok 为 false 时 Message 是可直接展示的中文原因。</summary>
public readonly record struct FFlagWriteResult(bool Ok, FFlagWriteFailure Failure, string Message)
{
    public static FFlagWriteResult Success(string method = "") => new(true, FFlagWriteFailure.None, method);
    public static FFlagWriteResult Fail(FFlagWriteFailure failure, string message) => new(false, failure, message);
}

/// <summary>从目标进程读回的标量值。</summary>
public readonly struct FFlagValue
{
    public FFlagKind Kind { get; }
    public bool Bool { get; }
    public int Int { get; }
    public float Float { get; }
    public string String { get; }

    FFlagValue(FFlagKind kind, bool b, int i, float f, string s)
    {
        Kind = kind; Bool = b; Int = i; Float = f; String = s;
    }

    public static FFlagValue FromBool(bool v) => new(FFlagKind.Bool, v, 0, 0, "");
    public static FFlagValue FromInt(int v) => new(FFlagKind.Int, false, v, 0, "");
    public static FFlagValue FromFloat(float v) => new(FFlagKind.Float, false, 0, v, "");
    public static FFlagValue FromString(string v) => new(FFlagKind.String, false, 0, 0, v);

    public override string ToString() => Kind switch
    {
        FFlagKind.Bool => Bool ? "True" : "False",
        FFlagKind.Int => Int.ToString(CultureInfo.InvariantCulture),
        FFlagKind.Float => Float.ToString("R", CultureInfo.InvariantCulture),
        FFlagKind.String => String,
        _ => "",
    };
}

/// <summary>
/// FastFlag 类型/名字/值编解码。只做纯计算，不碰内存。
/// 包含前缀表、类型 tag 编码和 MSVC x64 std::string 布局。
/// </summary>
public static class FFlagTypes
{
    /// <summary>MSVC std::string（x64）对象大小：16 字节 inline 缓冲 + u64 size + u64 capacity。</summary>
    public const int StringObjectSize = 32;
    /// <summary>只支持 SSO：内联缓冲 16 字节，最多放 15 字节内容 + NUL。</summary>
    public const int MaxInlineStringBytes = 15;
    public const int MaxStringLength = 15000;

    // 前缀：bool / int(log) / float / string，另含 DFFlag 里出现的 GFFlag。
    static readonly (string Prefix, FFlagKind Kind)[] PrefixTable =
    {
        ("DFFlag", FFlagKind.Bool), ("SFFlag", FFlagKind.Bool), ("FFlag", FFlagKind.Bool), ("GFFlag", FFlagKind.Bool),
        ("DFInt", FFlagKind.Int), ("SFInt", FFlagKind.Int), ("FInt", FFlagKind.Int),
        ("DFLog", FFlagKind.Int), ("FLog", FFlagKind.Int),
        ("DFFloat", FFlagKind.Float), ("SFFloat", FFlagKind.Float), ("FFloat", FFlagKind.Float),
        ("DFString", FFlagKind.String), ("SFString", FFlagKind.String), ("FString", FFlagKind.String),
    };

    // 按长度降序，避免短前缀抢先匹配（DFFlag 先于 FFlag）。
    static readonly (string Prefix, FFlagKind Kind)[] PrefixesByLength =
        PrefixTable.OrderByDescending(p => p.Prefix.Length).ThenByDescending(p => p.Prefix, StringComparer.Ordinal).ToArray();

    // descriptor 里 packed tag 的低 dword（scope），高 dword 是 kind。
    static readonly (uint Scope, string Prefix)[] ScopeTable = { (1, "F"), (2, "DF"), (4, "SF") };

    /// <summary>kind 1=int、2=string、3=int、4=bool、5=float 对应的名字词。</summary>
    static readonly Dictionary<int, (FFlagKind Kind, string Word)> TagKinds = new()
    {
        [1] = (FFlagKind.Int, "Log"),
        [2] = (FFlagKind.String, "String"),
        [3] = (FFlagKind.Int, "Int"),
        [4] = (FFlagKind.Bool, "Flag"),
        [5] = (FFlagKind.Float, "Float"),
    };

    public static string KindName(FFlagKind kind) => kind switch
    {
        FFlagKind.Bool => "bool",
        FFlagKind.Int => "int",
        FFlagKind.Float => "float",
        FFlagKind.String => "string",
        _ => "unknown",
    };

    /// <summary>按名字前缀推断类型；没有可识别前缀返回 Unknown。</summary>
    public static FFlagKind InferKindFromName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return FFlagKind.Unknown;
        foreach (var (prefix, kind) in PrefixesByLength)
            if (name.StartsWith(prefix, StringComparison.Ordinal)) return kind;
        return FFlagKind.Unknown;
    }

    /// <summary>按 JSON 标量文本推断类型。</summary>
    public static FFlagKind InferKindFromValue(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return FFlagKind.Unknown;
        var lower = text.ToLowerInvariant();
        if (lower is "true" or "false" or "yes" or "no") return FFlagKind.Bool;
        if (text.Contains('.') && float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            return FFlagKind.Float;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return FFlagKind.Int;
        return FFlagKind.String;
    }

    /// <summary>去掉一个合法类型前缀，得到裸名；无前缀返回原名。</summary>
    public static string CleanName(string name)
    {
        if (string.IsNullOrEmpty(name)) return name ?? "";
        foreach (var (prefix, _) in PrefixesByLength)
            if (name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal))
                return name[prefix.Length..];
        return name;
    }

    /// <summary>取名字的类型前缀；无前缀返回 null。</summary>
    public static string? GetPrefix(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        foreach (var (prefix, _) in PrefixesByLength)
            if (name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal))
                return prefix;
        return null;
    }

    /// <summary>把误写的 "DFlagXxx" 当作 "Xxx"。</summary>
    public static string StripBogusDFlagPrefix(string name)
    {
        if (name.Length > 5 && name.StartsWith("DFlag", StringComparison.Ordinal) && GetPrefix(name) == null)
            return name[5..];
        return name;
    }

    /// <summary>解析 descriptor 里的 packed type tag：高 dword kind、低 dword scope。</summary>
    public static bool TryParseTypeTag(ulong tag, out FFlagKind kind, out string prefix, out string word)
    {
        kind = FFlagKind.Unknown;
        prefix = "";
        word = "";
        var rawKind = (int)(tag >> 32);
        var scope = (uint)(tag & 0xFFFFFFFF);
        if (!TagKinds.TryGetValue(rawKind, out var info)) return false;
        string? scopePrefix = null;
        foreach (var (s, p) in ScopeTable)
            if (s == scope) { scopePrefix = p; break; }
        if (scopePrefix == null) return false;
        kind = info.Kind;
        word = info.Word;
        prefix = scopePrefix;
        return true;
    }

    /// <summary>拼 full name，例如 FFlagDebugSkyGray、DFIntTextureQualityOverride、FIntDebugForceMSAASamples。</summary>
    public static string ComposeFullName(string prefix, string word, string bareName) => prefix + word + bareName;

    /// <summary>把描述符里读到的名字字节规范化成标识符（ASCII 字母数字保留，其余变 '_'，首字符数字前补 '_'）。</summary>
    public static string? NormaliseName(ReadOnlySpan<byte> raw)
    {
        if (raw.Length == 0) return null;
        var sb = new StringBuilder(raw.Length + 1);
        foreach (var b in raw)
        {
            if (b is >= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z')
                sb.Append((char)b);
            else
                sb.Append('_');
        }
        if (sb.Length == 0) return null;
        if (sb[0] is >= '0' and <= '9') sb.Insert(0, '_');
        return sb.ToString();
    }

    /// <summary>某个类型在线性内存里占用的字节数；String 固定 32 字节对象。</summary>
    public static int RawSize(FFlagKind kind) => kind switch
    {
        FFlagKind.Bool => 1,
        FFlagKind.Int => 4,
        FFlagKind.Float => 4,
        FFlagKind.String => StringObjectSize,
        _ => 0,
    };

    /// <summary>按目标类型把 JSON 标量文本编码成内存字节。Bool/Int/Float 小端；String 写整 32 字节 SSO 对象。</summary>
    public static bool TryEncode(FFlagKind kind, string? raw, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        error = "";
        var text = raw ?? "";
        switch (kind)
        {
            case FFlagKind.Bool:
                // 约定：True/true/1（忽略首尾空白和大小写）→ 1，其余一律 0。
                {
                    var t = text.Trim();
                    var b = t.Equals("true", StringComparison.OrdinalIgnoreCase) || t == "1" ? (byte)1 : (byte)0;
                    bytes = new[] { b };
                    return true;
                }
            case FFlagKind.Int:
                {
                    if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    {
                        bytes = BitConverter.GetBytes(v);
                        return true;
                    }
                    error = $"整数格式无效（\"{TrimForMessage(text)}\"），未实时写入";
                    return false;
                }
            case FFlagKind.Float:
                {
                    if (float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && float.IsFinite(f))
                    {
                        bytes = BitConverter.GetBytes(f);
                        return true;
                    }
                    error = $"浮点数格式无效（\"{TrimForMessage(text)}\"），未实时写入";
                    return false;
                }
            case FFlagKind.String:
                {
                    var utf8 = Encoding.UTF8.GetBytes(text);
                    if (utf8.Length > MaxInlineStringBytes)
                    {
                        error = $"字符串为 {utf8.Length} 字节，超过 SSO 上限 {MaxInlineStringBytes} 字节，仅通过 JSON 生效";
                        return false;
                    }
                    var obj = new byte[StringObjectSize];
                    utf8.CopyTo(obj, 0);
                    BitConverter.TryWriteBytes(obj.AsSpan(16, 8), (ulong)utf8.Length);
                    BitConverter.TryWriteBytes(obj.AsSpan(24, 8), (ulong)MaxInlineStringBytes);
                    bytes = obj;
                    return true;
                }
            default:
                error = "类型未知，未实时写入";
                return false;
        }
    }

    static string TrimForMessage(string text)
    {
        var t = text.Length > 32 ? text[..32] + "…" : text;
        return t.Replace("\r", " ").Replace("\n", " ");
    }

    /// <summary>解码 bool/int/float 的原始字节；字符串请用带内存的 TryDecodeString 或 LiveFlag.TryRead。</summary>
    public static bool TryDecodeScalar(FFlagKind kind, ReadOnlySpan<byte> raw, out FFlagValue value)
    {
        value = default;
        switch (kind)
        {
            case FFlagKind.Bool:
                if (raw.Length < 1) return false;
                value = FFlagValue.FromBool(raw[0] != 0);
                return true;
            case FFlagKind.Int:
                if (raw.Length < 4) return false;
                value = FFlagValue.FromInt(BitConverter.ToInt32(raw[..4]));
                return true;
            case FFlagKind.Float:
                if (raw.Length < 4) return false;
                value = FFlagValue.FromFloat(BitConverter.ToSingle(raw[..4]));
                return true;
            default:
                return false;
        }
    }

    /// <summary>解一个 MSVC std::string 的 32 字节 SSO 内联对象；只接受内联形态（capacity&lt;16）。</summary>
    public static bool TryDecodeInlineString(ReadOnlySpan<byte> raw, out string value)
    {
        value = "";
        if (raw.Length < StringObjectSize) return false;
        var len = BitConverter.ToUInt64(raw.Slice(16, 8));
        var cap = BitConverter.ToUInt64(raw.Slice(24, 8));
        if (len > MaxStringLength || len > cap) return false;
        if (cap < 16)
        {
            if (cap != MaxInlineStringBytes || len >= 16 || raw[(int)len] != 0) return false;
            value = Encoding.UTF8.GetString(raw[..(int)len]);
            return true;
        }
        return false;
    }

    /// <summary>按 MSVC std::string 布局读回字符串（内联和堆字符串都支持）。</summary>
    public static bool TryDecodeString(FFlagMemory? memory, ReadOnlySpan<byte> raw, out string value)
    {
        value = "";
        if (raw.Length < StringObjectSize) return false;
        var len = BitConverter.ToUInt64(raw.Slice(16, 8));
        var cap = BitConverter.ToUInt64(raw.Slice(24, 8));
        if (len > MaxStringLength || len > cap) return false;
        if (cap < 16)
        {
            if (cap != MaxInlineStringBytes || len >= 16 || raw[(int)len] != 0) return false;
            value = Encoding.UTF8.GetString(raw[..(int)len]);
            return true;
        }
        if (memory == null) return false;
        var dataAddr = BitConverter.ToUInt64(raw[..8]);
        if (!FFlagMemory.IsValidAddress(dataAddr)) return false;
        var buf = new byte[(int)len + 1];
        if (!memory.TryReadExact(dataAddr, buf, buf.Length)) return false;
        if (buf[buf.Length - 1] != 0) return false;
        value = Encoding.UTF8.GetString(buf, 0, (int)len);
        return true;
    }
}

/// <summary>扫描得到的一个 FastFlag：名字、值地址和类型。ValueAddress 是目标进程里的绝对地址。</summary>
public sealed class LiveFlag
{
    /// <summary>裸名（无 F/DF/SF 前缀），如 DebugSkyGray。</summary>
    public string Name { get; init; } = "";
    /// <summary>完整名（如 FFlagDebugSkyGray）；类型未知时退回裸名。</summary>
    public string FullName { get; init; } = "";
    /// <summary>值所在绝对地址。Int/Float 4 字节、Bool 1 字节、String 32 字节 std::string 对象。</summary>
    public ulong ValueAddress { get; init; }
    public FFlagKind Kind { get; init; } = FFlagKind.Unknown;
    /// <summary>ToFlag getter 的地址（descriptor 起点），调试/重扫用。</summary>
    public ulong GetterAddress { get; init; }
    /// <summary>类型解析来源：tag / vtable / none。</summary>
    public string TypeSource { get; init; } = "none";

    public string KindName => FFlagTypes.KindName(Kind);
    public string DisplayName => string.IsNullOrEmpty(FullName) ? Name : FullName;
    public bool HasType => Kind != FFlagKind.Unknown;

    /// <summary>按 Kind 读回当前值；String 会按 std::string 布局解（含堆字符串）。</summary>
    public bool TryRead(FFlagMemory memory, out FFlagValue value)
    {
        value = default;
        if (memory == null || Kind == FFlagKind.Unknown) return false;
        var buf = new byte[FFlagTypes.RawSize(Kind)];
        if (!memory.TryReadExact(ValueAddress, buf, buf.Length)) return false;
        if (Kind == FFlagKind.String)
        {
            if (!FFlagTypes.TryDecodeString(memory, buf, out var s)) return false;
            value = FFlagValue.FromString(s);
            return true;
        }
        return FFlagTypes.TryDecodeScalar(Kind, buf, out value);
    }

    /// <summary>按 Kind 把 JSON 文本写到 ValueAddress；只编码+写入，不校验读回。</summary>
    public bool TryWrite(FFlagMemory memory, string? raw, out FFlagWriteResult result)
    {
        if (memory == null)
        {
            result = FFlagWriteResult.Fail(FFlagWriteFailure.Other, "内存句柄不可用");
            return false;
        }
        if (!FFlagTypes.TryEncode(Kind, raw, out var bytes, out var error))
        {
            result = FFlagWriteResult.Fail(FFlagWriteFailure.Other, error);
            return false;
        }
        result = memory.WriteRaw(ValueAddress, bytes);
        return result.Ok;
    }

    /// <summary>读回原始字节（首次覆盖前保存原值用）。Kind 未知时返回 null。</summary>
    public byte[]? TryReadRaw(FFlagMemory memory)
    {
        var size = FFlagTypes.RawSize(Kind);
        if (memory == null || size == 0) return null;
        return memory.ReadBytes(ValueAddress, size);
    }

    /// <summary>把原始字节原样写回（恢复原值用）。</summary>
    public FFlagWriteResult WriteRaw(FFlagMemory memory, ReadOnlySpan<byte> raw) => memory.WriteRaw(ValueAddress, raw);

    public override string ToString() => $"{DisplayName} @ 0x{ValueAddress:X} ({KindName})";
}
