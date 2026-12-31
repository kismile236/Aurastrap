using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace Podstrap.Core;

/// <summary>一次自发现扫描的结果。Flags 以完整名（或类型未知时的裸名）为 key。</summary>
public sealed class FFlagDiscoveryResult
{
    public bool Success { get; init; }
    public bool Cancelled { get; init; }
    public bool TimedOut { get; init; }
    /// <summary>失败阶段：regions / map / walk / types / done。</summary>
    public string Stage { get; init; } = "";
    public string Message { get; init; } = "";
    public Dictionary<string, LiveFlag> Flags { get; init; } = new(StringComparer.Ordinal);
    public int Count => Flags.Count;
    public int TypedCount { get; init; }
    public TimeSpan Elapsed { get; init; }
    public ulong BaseAddress { get; init; }
    public ulong ModuleSize { get; init; }
    public long MapPointerRva { get; init; } = -1;
    public int ToFlag { get; init; }
    public int ToValue { get; init; }
    public int TypeTagOffset { get; init; } = -1;
    /// <summary>类型来源：tag / vtable / none。</summary>
    public string TypeSource { get; init; } = "none";
    public int RegionsScanned { get; init; }
    public int CandidatesTested { get; init; }
    public int WalkNodes { get; init; }
    public int WalkAttempts { get; init; }

    public override string ToString() =>
        $"{(Success ? "OK" : "FAIL")} count={Count} typed={TypedCount} rva=0x{MapPointerRva:X} " +
        $"ToFlag=0x{ToFlag:X} ToValue=0x{ToValue:X} type={TypeSource} {Elapsed.TotalMilliseconds:F0}ms {Message}";
}

/// <summary>纯自发现 FastFlag：从进程内存里的 map marker 定位 FFlagList，不依赖任何静态 offset/文件/服务。</summary>
public static class FFlagDiscovery
{
    public const int DefaultTimeoutSeconds = 60;
    public const int MaxNodes = 1 << 18;
    public const int ChunkSize = 4 * 1024 * 1024;
    const int Page = 0x1000;
    const int MaxTested = 2_000_000;
    const int WalkAttempts = 3;

    const int GetterOffStart = 0x20;
    const int GetterOffEnd = 0x100;   // 不含
    const int ValueOffEnd = 0x300;    // 不含
    // 描述符里的 packed tag：当前版本的 descriptor 是 0x80 字节一段，tag 在 +0x10（实测 100% 可解码，
    // 且与 vtable 推断出的类型 14441/14441 完全一致）。上游旧版把搜索范围写死为 0x80..0xC0，
    // 在当前版本会漏掉；这里先试 +0x10，再按上游范围，最后补扫低偏移，仍以“可解码 + 与已知样本零冲突”为准。
    static readonly int[] TagOffsets = BuildTagOffsets();
    const int TypeTagEnd = 0xC8;      // 不含（描述符缓存读取上限）
    const int NodeNext = 0x00;
    const int NodePrev = 0x08;
    const int NodeName = 0x10;
    const ulong MapMarker = 0x3F800000; // float 1.0f 的位模式，按 qword 比较

    /// <summary>默认探针：flag 名 → 已发布 int32 值。至少两个 probe 的布局多数票一致才认。</summary>
    public static readonly IReadOnlyList<(string Name, int Value)> DefaultProbes = new (string, int)[]
    {
        ("BatchThumbnailMinWaitMs", 15),
        ("VideoCaptureMaxLongSide", 9999999),
        ("MaxClients", 1023),
        ("SendGameServerDataMaxLen", 8092),
        ("MaxPlayers", 700),
        ("MaxParallelSchemaVersions", 100),
        ("LuaAppChatMaxMessageLength", 200),
        ("CacheMinTTLSeconds", 300),
    };

    static readonly int[] OrderedValueOffs = BuildOrderedValueOffs();

    static int[] BuildTagOffsets()
    {
        var list = new List<int> { 0x10 };
        for (int o = 0x80; o < TypeTagEnd; o += 8) list.Add(o);
        for (int o = 0x08; o < 0x80; o += 8) if (o != 0x10) list.Add(o);
        return list.ToArray();
    }

    static int[] BuildOrderedValueOffs()
    {
        var list = new List<int>(ValueOffEnd / 8);
        for (int v = 0; v < ValueOffEnd; v += 8) if (v < 0x40) list.Add(v);
        for (int v = 0; v < ValueOffEnd; v += 8) if (v >= 0x40) list.Add(v);
        return list.ToArray();
    }

    // 内置类型样本（仅用于 vtable 分组贴标签 / 校验 tag 是否可靠）。
    static readonly string[] BoolSamples =
    {
        "ACSDeserializeSkipRobloxSerializable", "ACSDeserializeWithUnpublished", "ACSGuardEmptyBatchTokenDetails",
        "ACSSerializeWithUnpublished", "AEGIS2ActivateEnableChatButtonTelemetry", "AESAddCreatorIdToSearch3",
        "AESAvatarSaveV4ValidationField", "AESGetItemDetailsBatchingInExperienceOnly", "AESSaveClearedEmotes",
        "AESUseSupersetForATCSaveFailures2", "AESV4CreateOutfitTypeEnabled", "AJUDeathPreservesSubmodelJoints",
        "AJUFixBuildRigFromAttachmentsDoubleScaling", "AJUHasNeckCached",
    };

    static readonly string[] IntSamples =
    {
        "AECRingBufferSizeTenthsMs", "AMCDesiredFramesPerSecond", "AMPVerifiedTelemetryHundredthsPercentage",
        "APCompressionLowEndRAMinMegaBytesThreshold", "APDecompressChunkSize",
        "APMinBytesToMMapUncompressedAssetLowEnd", "APMinBytesToMMapUncompressedAssetRegular",
        "AbdmDefaultBaseRetryTimeMs", "AbdmDefaultCleanupThreshold", "AbdmDefaultMaxBackoffTimeMs",
        "AbuseReport", "AbuseReportMaxChatMessages", "AbuseReportV2Percentage", "AccErrorDrainedThousandth",
        "LuauRecursionLimit", "LuauCodeGenBlockSize", "LuauJitInlineTooLongFunSize", "S2PhysicsSenderRate",
    };

    static readonly string[] StringSamples =
    {
        "AccountSwitcherFalsyVariantId", "AccountSwitcherTruthyVariantId", "ActivityHistoryVersionHistoryTestURL",
        "AdEndpointConnectivityProbeUrl", "AdGuiCloseButtonImage", "AdGuiHorizontalRobloxFallbackImageAssetId",
        "AdGuiHorizontalStudioWarningImageAssetId", "AdGuiPauseButtonImage", "AdGuiPlayButtonImage",
        "AdSubdomain", "AdUnitDefaultNames", "AdditionalBlacklistHeaders", "AdsEnterFullscreenImage",
        "AdsEudsaPromptActiveImage",
    };

    static readonly Dictionary<string, FFlagKind> BuiltinKnownTypes = BuildBuiltinKnownTypes();

    static Dictionary<string, FFlagKind> BuildBuiltinKnownTypes()
    {
        var d = new Dictionary<string, FFlagKind>(StringComparer.Ordinal);
        foreach (var s in BoolSamples) d[s] = FFlagKind.Bool;
        foreach (var s in IntSamples) d[s] = FFlagKind.Int;
        foreach (var s in StringSamples) d[s] = FFlagKind.String;
        return d;
    }

    static void Guard(CancellationToken ct) => ct.ThrowIfCancellationRequested();

    /// <summary>一次自发现扫描（单轮）。失败可能只是游戏还没初始化完，由调用方决定是否重试。</summary>
    public static FFlagDiscoveryResult Discover(FFlagMemory memory, TimeSpan? timeout = null, CancellationToken ct = default)
        => Discover(memory, DefaultProbes, timeout ?? TimeSpan.FromSeconds(DefaultTimeoutSeconds), ct);

    public static FFlagDiscoveryResult Discover(FFlagMemory memory, IReadOnlyList<(string Name, int Value)> probes,
        TimeSpan timeout, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (memory == null) return new FFlagDiscoveryResult { Stage = "regions", Message = "内存句柄不可用", Elapsed = sw.Elapsed };
        if (!memory.IsOpen)
            return new FFlagDiscoveryResult { Stage = "regions", Message = "进程已退出或内存句柄已关闭", Elapsed = sw.Elapsed };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            var ms = (long)Math.Min(timeout.TotalMilliseconds, 0xFFFFFFFE);
            linked.CancelAfter((int)Math.Max(1, ms));
        }
        var ctx = new ScanContext(memory, linked.Token, sw, probes);
        try
        {
            return ctx.Run();
        }
        catch (OperationCanceledException)
        {
            bool external = ct.IsCancellationRequested;
            return new FFlagDiscoveryResult
            {
                Cancelled = external,
                TimedOut = !external,
                Stage = ctx.Stage,
                Message = external ? "自发现已取消" : $"自发现超时（{timeout.TotalSeconds:F0}s）",
                Elapsed = sw.Elapsed,
                BaseAddress = memory.BaseAddress,
                ModuleSize = memory.ModuleSize,
                RegionsScanned = ctx.RegionsScanned,
                CandidatesTested = ctx.CandidatesTested,
                WalkNodes = ctx.WalkNodes,
            };
        }
        catch (Exception ex)
        {
            return new FFlagDiscoveryResult
            {
                Stage = ctx.Stage,
                Message = $"自发现异常：{ex.GetType().Name}: {ex.Message}",
                Elapsed = sw.Elapsed,
                BaseAddress = memory.BaseAddress,
                ModuleSize = memory.ModuleSize,
                RegionsScanned = ctx.RegionsScanned,
                CandidatesTested = ctx.CandidatesTested,
                WalkNodes = ctx.WalkNodes,
            };
        }
    }

    readonly record struct RawFlag(string Ident, ulong ValueAddress, ulong Getter);

    readonly record struct ResolvedFlag(string Ident, ulong ValueAddress, ulong Getter, FFlagKind Kind, string FullName);

    sealed class ScanContext
    {
        readonly FFlagMemory _memory;
        readonly CancellationToken _ct;
        readonly Stopwatch _sw;
        readonly Dictionary<string, int> _probes = new(StringComparer.Ordinal);
        ulong _base;
        ulong _moduleEnd;
        ulong _moduleEndMinus4;
        List<(ulong Start, ulong End)> _spans = new();
        ulong[] _spanStarts = Array.Empty<ulong>();

        public string Stage { get; private set; } = "regions";
        public int RegionsScanned;
        public int CandidatesTested;
        public int WalkNodes;

        public ScanContext(FFlagMemory memory, CancellationToken ct, Stopwatch sw, IReadOnlyList<(string Name, int Value)> probes)
        {
            _memory = memory;
            _ct = ct;
            _sw = sw;
            foreach (var (name, value) in probes)
                if (!string.IsNullOrEmpty(name)) _probes[name] = value;
        }

        FFlagDiscoveryResult Fail(string stage, string message)
        {
            Stage = stage;
            return new FFlagDiscoveryResult
            {
                Stage = stage,
                Message = message,
                Elapsed = _sw.Elapsed,
                BaseAddress = _base,
                ModuleSize = _moduleEnd > _base ? _moduleEnd - _base : 0,
                RegionsScanned = RegionsScanned,
                CandidatesTested = CandidatesTested,
                WalkNodes = WalkNodes,
            };
        }

        public FFlagDiscoveryResult Run()
        {
            Guard(_ct);
            _base = _memory.BaseAddress;
            var moduleSize = _memory.ModuleSize;
            if (_base == 0 || _base < FFlagMemory.MinAddress || moduleSize == 0 || moduleSize > 0x80000000UL)
                moduleSize = FFlagMemory.FallbackModuleSize;
            _moduleEnd = Math.Min(_base + moduleSize, FFlagMemory.MaxAddress + 1);
            if (_moduleEnd <= _base) return Fail("regions", "主模块地址范围无效");
            _moduleEndMinus4 = _moduleEnd - 4;

            var allRegions = _memory.QueryRegions(_ct);
            if (allRegions.Count == 0) return Fail("regions", "无法枚举进程内存区域（VirtualQueryEx 失败）");

            // 全进程可读区间：候选指针只需二分查表即可否定，避免百万次 syscall。
            var spans = new List<(ulong Start, ulong End)>();
            foreach (var r in allRegions)
            {
                if (!r.IsReadable || r.Size == 0) continue;
                ulong start = r.BaseAddress;
                ulong end = Math.Min(r.BaseAddress + r.Size, FFlagMemory.MaxAddress + 1);
                if (end > start) spans.Add((start, end));
            }
            if (spans.Count == 0) return Fail("regions", "进程没有可读内存区域，无法扫描");
            spans.Sort((a, b) => a.Start.CompareTo(b.Start));
            _spans = spans;
            _spanStarts = spans.Select(s => s.Start).ToArray();

            // 模块内可读区域；可写的镜像页优先（map 指针槽位通常在 .data）。
            var moduleRegions = new List<MemoryRegion>();
            foreach (var r in allRegions)
            {
                if (!r.IsReadable || r.Size == 0) continue;
                if (r.BaseAddress + r.Size <= _base || r.BaseAddress >= _moduleEnd) continue;
                moduleRegions.Add(r);
            }
            if (moduleRegions.Count == 0) return Fail("regions", "主模块内没有可读内存区域");
            moduleRegions.Sort((a, b) =>
            {
                int wa = a.IsWritableImage ? 0 : 1, wb = b.IsWritableImage ? 0 : 1;
                int c = wa.CompareTo(wb);
                return c != 0 ? c : a.BaseAddress.CompareTo(b.BaseAddress);
            });
            RegionsScanned = moduleRegions.Count;

            Stage = "map";
            bool hit = false;
            int toFlag = 0, toValue = 0;
            long pointerRva = -1;
            ulong head = 0;
            var tested = new HashSet<ulong>();
            var chunk = new byte[ChunkSize];
            foreach (var region in moduleRegions)
            {
                Guard(_ct);
                ulong rBase = Math.Max(region.BaseAddress, _base);
                ulong rEnd = Math.Min(region.BaseAddress + region.Size, _moduleEnd);
                if (rEnd <= rBase) continue;
                ulong total = rEnd - rBase;
                ulong off = 0;
                while (off < total)
                {
                    Guard(_ct);
                    int want = (int)Math.Min((ulong)ChunkSize, total - off);
                    int n = _memory.ReadPartial(rBase + off, chunk, want);
                    if (n <= 0)
                    {
                        off += Page;
                        continue;
                    }
                    int usable = n - (n % 8);
                    ulong chunkAddr = rBase + off;
                    for (int idx = 0; idx < usable / 8; idx++)
                    {
                        if ((idx & 0x3FF) == 0) Guard(_ct);
                        ulong cand = BinaryPrimitives.ReadUInt64LittleEndian(chunk.AsSpan(idx * 8, 8));
                        if (cand < FFlagMemory.MinAddress || cand > FFlagMemory.MaxAddress) continue;
                        if (tested.Count >= MaxTested) tested.Clear();
                        if (!tested.Add(cand)) continue;
                        CandidatesTested++;
                        if (!SpanContains(cand, 16)) continue;
                        if (TryDiscoverMap(cand, out var g, out var v, out var h))
                        {
                            pointerRva = (long)(chunkAddr + (ulong)idx * 8 - _base);
                            toFlag = g;
                            toValue = v;
                            head = h;
                            hit = true;
                            break;
                        }
                    }
                    if (hit) break;
                    off += (ulong)n;
                }
                if (hit) break;
            }
            if (!hit) return Fail("map", "未找到 FFlag registry（地图结构/probe 未匹配，可能游戏尚未加载完成或版本布局已变）");

            Stage = "walk";
            List<RawFlag>? found = null;
            var descCache = new Dictionary<ulong, byte[]>();
            int attempts = 0;
            for (int attempt = 1; attempt <= WalkAttempts; attempt++)
            {
                attempts = attempt;
                descCache.Clear();
                found = TryWalkList(head, toFlag, toValue, descCache);
                if (found != null) break;
                if (attempt < WalkAttempts)
                {
                    if (_ct.WaitHandle.WaitOne(60)) _ct.ThrowIfCancellationRequested();
                }
            }
            if (found == null || found.Count == 0)
                return Fail("walk", "FFlag 列表校验失败（扫描时可能被游戏修改），未发布任何地址");

            Stage = "types";
            var sampleGetters = new List<ulong>(Math.Min(found.Count, 400));
            for (int i = 0; i < found.Count && i < 400; i++) sampleGetters.Add(found[i].Getter);
            int tagOff = DetectTypeTag(sampleGetters, descCache);
            List<ResolvedFlag> resolved;
            string typeSource;
            if (tagOff >= 0)
            {
                resolved = ResolveByTag(found, tagOff, descCache, out int disputed);
                if (disputed > 0)
                {
                    resolved = ResolveByVtable(found, descCache);
                    typeSource = "vtable";
                    tagOff = -1;
                }
                else typeSource = "tag";
            }
            else
            {
                resolved = ResolveByVtable(found, descCache);
                typeSource = "vtable";
            }

            Stage = "done";
            var flags = new Dictionary<string, LiveFlag>(StringComparer.Ordinal);
            int typedCount = 0;
            foreach (var r in resolved)
            {
                var key = string.IsNullOrEmpty(r.FullName) ? r.Ident : r.FullName;
                if (flags.ContainsKey(key)) continue;
                if (r.Kind != FFlagKind.Unknown) typedCount++;
                flags[key] = new LiveFlag
                {
                    Name = r.Ident,
                    FullName = key,
                    ValueAddress = r.ValueAddress,
                    Kind = r.Kind,
                    GetterAddress = r.Getter,
                    TypeSource = r.Kind != FFlagKind.Unknown ? typeSource : "none",
                };
            }
            var kindNote = typeSource == "tag"
                ? $"type tag @+0x{tagOff:X}"
                : "type tag 未找到，按 vtable 分组推断";
            var result = new FFlagDiscoveryResult
            {
                Success = flags.Count > 0,
                Stage = "done",
                Message = flags.Count > 0
                    ? $"已自发现 {flags.Count} 个 FastFlag（识别类型 {typedCount} 个；ToFlag=0x{toFlag:X}，ToValue=0x{toValue:X}，{kindNote}）"
                    : "FFlag 列表为空，未发布任何地址",
                Flags = flags,
                TypedCount = typedCount,
                Elapsed = _sw.Elapsed,
                BaseAddress = _base,
                ModuleSize = _moduleEnd - _base,
                MapPointerRva = pointerRva,
                ToFlag = toFlag,
                ToValue = toValue,
                TypeSource = typeSource,
                TypeTagOffset = typeSource == "tag" ? tagOff : -1,
                RegionsScanned = RegionsScanned,
                CandidatesTested = CandidatesTested,
                WalkNodes = WalkNodes,
                WalkAttempts = attempts,
            };
            return result;
        }

        bool SpanContains(ulong addr, int size)
        {
            int idx = Array.BinarySearch(_spanStarts, addr);
            if (idx < 0) idx = ~idx - 1;
            if (idx < 0 || idx >= _spans.Count) return false;
            var (start, end) = _spans[idx];
            return start <= addr && addr <= end && (ulong)size <= end - addr;
        }

        // ---------- map discovery ----------

        bool TryDiscoverMap(ulong mapAddr, out int getterOff, out int valueOff, out ulong head)
        {
            getterOff = 0;
            valueOff = 0;
            head = 0;
            if (!_memory.TryReadU64(mapAddr, out var marker) || marker != MapMarker) return false;
            if (!_memory.TryReadU64(mapAddr + 8, out head) || !FFlagMemory.IsValidAddress(head)) return false;
            Guard(_ct);
            if (!_memory.TryReadU64(head, out var node)) return false;

            var visited = new HashSet<ulong>();
            var seenProbes = new HashSet<string>(StringComparer.Ordinal);
            var matched = new HashSet<string>(StringComparer.Ordinal);
            var votes = new Dictionary<(int Getter, int Value), int>();
            const int nodeReadSize = 0x100; // max(NODE_NAME+32, max(GETTER_OFF_RANGE)+8)
            var nodeBuf = new byte[nodeReadSize];

            for (int i = 0; i < MaxNodes; i++)
            {
                Guard(_ct);
                if (node == head) break;
                if (!FFlagMemory.IsValidAddress(node) || !visited.Add(node)) return false;
                int n = _memory.ReadPartial(node, nodeBuf, nodeReadSize);
                ulong nxt;
                byte[]? nb = null;
                int nbLen = 0;
                string? name;
                if (n >= NodeName + 32)
                {
                    nxt = BinaryPrimitives.ReadUInt64LittleEndian(nodeBuf.AsSpan(NodeNext, 8));
                    var rawName = DecodeStdStringSlice(nodeBuf, NodeName, n);
                    name = rawName == null ? null : Encoding.Latin1.GetString(rawName);
                    nb = nodeBuf;
                    nbLen = n;
                }
                else
                {
                    if (!_memory.TryReadU64(node, out nxt)) return false;
                    var rawName = ReadStdStringRaw(node + NodeName);
                    name = rawName == null ? null : Encoding.Latin1.GetString(rawName);
                }

                if (name != null && _probes.TryGetValue(name, out var expected) && seenProbes.Add(name))
                {
                    var hits = CandidateLayoutHits(node, expected, nb, nbLen);
                    if (hits.Count > 0)
                    {
                        matched.Add(name);
                        foreach (var h in hits) votes[h] = votes.GetValueOrDefault(h) + 1;
                        if (matched.Count >= 2)
                        {
                            var top = PickBest(votes);
                            if (votes[top] >= 2)
                            {
                                getterOff = top.Getter;
                                valueOff = top.Value;
                                return true;
                            }
                        }
                    }
                }
                node = nxt;
            }

            if (votes.Count == 0) return false;
            if (matched.Count >= 2)
            {
                var consensus = new Dictionary<(int Getter, int Value), int>();
                foreach (var kv in votes) if (kv.Value >= 2) consensus[kv.Key] = kv.Value;
                if (consensus.Count > 0) votes = consensus;
            }
            var best = PickBest(votes);
            getterOff = best.Getter;
            valueOff = best.Value;
            return true;
        }

        static (int Getter, int Value) PickBest(Dictionary<(int Getter, int Value), int> votes)
        {
            // 排序键：票数多 > value_off<0x40 > value_off 小 > getter_off 小。
            (int Getter, int Value) best = default;
            int bestVotes = -1;
            bool bestLow = false;
            bool first = true;
            foreach (var kv in votes)
            {
                var (g, v) = kv.Key;
                int count = kv.Value;
                bool low = v < 0x40;
                bool better;
                if (first) better = true;
                else if (count != bestVotes) better = count > bestVotes;
                else if (low != bestLow) better = low;
                else if (v != best.Value) better = v < best.Value;
                else better = g < best.Getter;
                if (better)
                {
                    first = false;
                    best = kv.Key;
                    bestVotes = count;
                    bestLow = low;
                }
            }
            return best;
        }

        List<(int Getter, int Value)> CandidateLayoutHits(ulong node, int expected, byte[]? nodeBuf, int nodeLen)
        {
            var hits = new List<(int, int)>();
            for (int getterOff = GetterOffStart; getterOff < GetterOffEnd; getterOff += 8)
            {
                Guard(_ct);
                ulong getter;
                if (nodeBuf != null && getterOff + 8 <= nodeLen)
                    getter = BinaryPrimitives.ReadUInt64LittleEndian(nodeBuf.AsSpan(getterOff, 8));
                else if (!_memory.TryReadU64(node + (ulong)getterOff, out getter))
                    continue;
                if (!FFlagMemory.IsValidAddress(getter)) continue;

                var gbuf = ReadWindow(getter, 0x300, 0x40);
                if (gbuf != null && gbuf.Length >= 8)
                {
                    foreach (int valueOff in OrderedValueOffs)
                    {
                        if (valueOff + 8 > gbuf.Length) continue;
                        ulong vp = BinaryPrimitives.ReadUInt64LittleEndian(gbuf.AsSpan(valueOff, 8));
                        if (vp < _base || vp > _moduleEndMinus4) continue;
                        if (_memory.TryReadI32(vp, out var val) && val == expected) hits.Add((getterOff, valueOff));
                    }
                }
                else
                {
                    foreach (int valueOff in OrderedValueOffs)
                    {
                        if (!_memory.TryReadU64(getter + (ulong)valueOff, out var vp)) continue;
                        if (vp < _base || vp > _moduleEndMinus4) continue;
                        if (_memory.TryReadI32(vp, out var val) && val == expected) hits.Add((getterOff, valueOff));
                    }
                }
            }
            return hits;
        }

        /// <summary>读从 addr 开始的最大可读前缀；先试大窗口，读不出 8 字节再试小窗口。</summary>
        byte[]? ReadWindow(ulong addr, int bigSize, int fallbackSize)
        {
            if (!FFlagMemory.IsValidAddress(addr)) return null;
            foreach (var size in new[] { bigSize, fallbackSize })
            {
                if (size < 8) continue;
                var buf = new byte[size];
                int n = _memory.ReadPartial(addr, buf, size);
                if (n >= 8) return n == size ? buf : buf.AsSpan(0, n).ToArray();
                if (size == fallbackSize) break;
            }
            return null;
        }

        // ---------- list walk ----------

        List<RawFlag>? TryWalkList(ulong head, int getterOff, int valueOff, Dictionary<ulong, byte[]> descCache)
        {
            if (!FFlagMemory.IsValidAddress(head)) return null;
            if (!_memory.TryReadU64(head, out var current)) return null;
            var visited = new HashSet<ulong>();
            var found = new List<RawFlag>();
            var identifiers = new HashSet<string>(StringComparer.Ordinal);
            ulong previous = head;
            int nodeReadLen = Math.Max(NodeName + 32, getterOff + 8);
            var nodeBuf = new byte[nodeReadLen];
            bool closed = false;

            for (int i = 0; i <= MaxNodes; i++)
            {
                Guard(_ct);
                if (current == head)
                {
                    closed = true;
                    break;
                }
                if (!FFlagMemory.IsValidAddress(current) || !visited.Add(current)) return null;
                int n = _memory.ReadPartial(current, nodeBuf, nodeReadLen);
                ulong nxt, prev;
                if (n >= NodePrev + 8)
                {
                    nxt = BinaryPrimitives.ReadUInt64LittleEndian(nodeBuf.AsSpan(NodeNext, 8));
                    prev = BinaryPrimitives.ReadUInt64LittleEndian(nodeBuf.AsSpan(NodePrev, 8));
                }
                else
                {
                    if (!_memory.TryReadU64(current + NodeNext, out nxt)) return null;
                    if (!_memory.TryReadU64(current + NodePrev, out prev)) return null;
                }
                if (prev != previous) return null;

                byte[]? nb = n >= NodeName + 32 ? nodeBuf : null;
                CollectNode(current, nb, n, getterOff, valueOff, identifiers, found, descCache);
                WalkNodes++;
                previous = current;
                current = nxt;
            }
            if (!closed) return null;
            if (!_memory.TryReadU64(head + NodePrev, out var headPrev) || headPrev != previous) return null;
            return found.Count == 0 ? null : found;
        }

        void CollectNode(ulong node, byte[]? nodeBuf, int nodeLen, int getterOff, int valueOff,
            HashSet<string> identifiers, List<RawFlag> found, Dictionary<ulong, byte[]> descCache)
        {
            byte[]? nameBytes;
            if (nodeBuf != null && nodeLen >= NodeName + 32)
                nameBytes = DecodeStdStringSlice(nodeBuf, NodeName, nodeLen);
            else
                nameBytes = ReadStdStringRaw(node + NodeName);
            if (nameBytes == null || nameBytes.Length == 0) return;

            ulong getter;
            if (nodeBuf != null && getterOff + 8 <= nodeLen)
                getter = BinaryPrimitives.ReadUInt64LittleEndian(nodeBuf.AsSpan(getterOff, 8));
            else if (!_memory.TryReadU64(node + (ulong)getterOff, out getter))
                return;
            if (!FFlagMemory.IsValidAddress(getter)) return;

            int descLen = Math.Max(valueOff + 32, TypeTagEnd);
            var gbuf = ReadWindow(getter, descLen, Math.Max(valueOff + 8, 0x40));
            ulong valuePtr;
            if (gbuf != null && gbuf.Length >= valueOff + 8)
            {
                valuePtr = BinaryPrimitives.ReadUInt64LittleEndian(gbuf.AsSpan(valueOff, 8));
                // 内联 bool（"True"/"False" 文本）或位于模块外的值没有模块相对地址，跳过。
                if (!FFlagMemory.IsValidAddress(valuePtr) || valuePtr < _base || valuePtr >= _moduleEnd) return;
            }
            else
            {
                if (!_memory.TryReadU64(getter + (ulong)valueOff, out valuePtr)) return;
                if (!FFlagMemory.IsValidAddress(valuePtr) || valuePtr < _base || valuePtr >= _moduleEnd) return;
            }

            var ident = FFlagTypes.NormaliseName(nameBytes);
            if (ident == null) return;
            if (identifiers.Add(ident))
            {
                found.Add(new RawFlag(ident, valuePtr, getter));
                if (gbuf != null) descCache[getter] = gbuf;
            }
        }

        byte[]? ReadStdStringRaw(ulong strAddr)
        {
            var raw = _memory.ReadBytes(strAddr, 32);
            return raw == null ? null : DecodeStdStringBuf(raw, 0);
        }

        byte[]? DecodeStdStringSlice(byte[] buf, int offset, int len)
        {
            if (len < offset + 32) return null;
            return DecodeStdStringBuf(buf, offset);
        }

        /// <summary>解 MSVC x64 std::string 的 32 字节对象；容量 &lt; 16 为 SSO，否则跟堆指针。</summary>
        byte[]? DecodeStdStringBuf(byte[] buf, int offset)
        {
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(offset + 0x10, 8));
            ulong capacity = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(offset + 0x18, 8));
            if (length > FFlagTypes.MaxStringLength || length > capacity) return null;
            if (capacity < 16)
            {
                if (capacity != 15 || length >= 16 || buf[offset + (int)length] != 0) return null;
                return buf.AsSpan(offset, (int)length).ToArray();
            }
            ulong dataAddr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(offset, 8));
            if (!FFlagMemory.IsValidAddress(dataAddr)) return null;
            int want = (int)length + 1;
            if (want > 0x10000) return null;
            var heap = new byte[want];
            if (!_memory.TryReadExact(dataAddr, heap, want) || heap[want - 1] != 0) return null;
            return heap.AsSpan(0, (int)length).ToArray();
        }

        // ---------- type resolution ----------

        bool TryReadDescU64(ulong getter, int off, Dictionary<ulong, byte[]> descCache, out ulong value)
        {
            value = 0;
            if (descCache.TryGetValue(getter, out var buf) && off + 8 <= buf.Length)
            {
                value = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
                return true;
            }
            return _memory.TryReadU64(getter + (ulong)off, out value);
        }

        int DetectTypeTag(List<ulong> getters, Dictionary<ulong, byte[]> descCache)
        {
            if (getters.Count == 0) return -1;
            foreach (int off in TagOffsets)
            {
                int good = 0;
                foreach (var getter in getters)
                {
                    if (!TryReadDescU64(getter, off, descCache, out var tag)) continue;
                    if (FFlagTypes.TryParseTypeTag(tag, out _, out _, out _)) good++;
                }
                if (good >= getters.Count * 0.95) return off;
            }
            return -1;
        }

        List<ResolvedFlag> ResolveByTag(List<RawFlag> found, int tagOff, Dictionary<ulong, byte[]> descCache, out int disputed)
        {
            disputed = 0;
            var list = new List<ResolvedFlag>(found.Count);
            foreach (var f in found)
            {
                var kind = FFlagKind.Unknown;
                string full = f.Ident;
                if (TryReadDescU64(f.Getter, tagOff, descCache, out var tag)
                    && FFlagTypes.TryParseTypeTag(tag, out var k, out var prefix, out var word))
                {
                    kind = k;
                    full = FFlagTypes.ComposeFullName(prefix, word, f.Ident);
                    if (BuiltinKnownTypes.TryGetValue(f.Ident, out var known) && known != k) disputed++;
                }
                list.Add(new ResolvedFlag(f.Ident, f.ValueAddress, f.Getter, kind, full));
            }
            return list;
        }

        List<ResolvedFlag> ResolveByVtable(List<RawFlag> found, Dictionary<ulong, byte[]> descCache)
        {
            // 描述符的第一 qword 是 vtable 指针；按 vtable 分组，用内置已知类型给整组贴标签。
            var hasVt = new bool[found.Count];
            var vtables = new ulong[found.Count];
            var tally = new Dictionary<ulong, Dictionary<FFlagKind, int>>();
            for (int i = 0; i < found.Count; i++)
            {
                if (!TryReadDescU64(found[i].Getter, 0, descCache, out var vt) || vt == 0) continue;
                hasVt[i] = true;
                vtables[i] = vt;
                if (BuiltinKnownTypes.TryGetValue(found[i].Ident, out var knownKind))
                {
                    if (!tally.TryGetValue(vt, out var t))
                    {
                        t = new Dictionary<FFlagKind, int>();
                        tally[vt] = t;
                    }
                    t[knownKind] = t.GetValueOrDefault(knownKind) + 1;
                }
            }
            var labels = new Dictionary<ulong, FFlagKind>();
            foreach (var (vt, t) in tally)
            {
                int total = 0, topVotes = 0;
                FFlagKind top = FFlagKind.Unknown;
                foreach (var (k, c) in t)
                {
                    total += c;
                    if (c > topVotes) { topVotes = c; top = k; }
                }
                if (topVotes >= 2 && topVotes >= total * 0.8) labels[vt] = top;
            }
            var list = new List<ResolvedFlag>(found.Count);
            for (int i = 0; i < found.Count; i++)
            {
                var kind = hasVt[i] && labels.TryGetValue(vtables[i], out var k) ? k : FFlagKind.Unknown;
                list.Add(new ResolvedFlag(found[i].Ident, found[i].ValueAddress, found[i].Getter, kind, found[i].Ident));
            }
            return list;
        }
    }
}
