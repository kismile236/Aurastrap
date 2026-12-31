using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Podstrap.Core;

/// <summary>实时内存注入的生命周期阶段。</summary>
public enum FFlagLivePhase
{
    Waiting,   // 已开始跟踪，等待进程可打开 / 可写
    Scanning,  // 正在自发现 FFlag 列表（有 60 秒总期限，期间可重试）
    Active,    // 至少一个配置项已写入实时内存，Watchdog 正在值守
    JsonOnly,  // 仅通过 ClientAppSettings.json 生效（无启用项 / 超时未发现 / 只读 / 全部失败）
    Failed,    // 无法读取配置或无法打开进程等硬错误
    Stopped,   // 进程已退出 / PID 被复用，任务已停止（保留快照直到 Forget）
}

/// <summary>单个 Roblox 进程的实时注入状态快照（不可变）。</summary>
public sealed class FFlagLiveStatus
{
    public int Pid { get; init; }
    public DateTime StartedAt { get; init; }
    public FFlagLivePhase Phase { get; init; }
    /// <summary>已成功写入实时内存的配置项数。</summary>
    public int Applied { get; init; }
    /// <summary>当前 fastflags.json 中启用的标量项总数。</summary>
    public int Total { get; init; }
    /// <summary>自发现到的全部 flag 数（扫描成功后）。</summary>
    public int Discovered { get; init; }
    /// <summary>Discovered 的别名（UI 用）。</summary>
    public int DiscoveredFlags => Discovered;
    public string Message { get; init; } = "";
    public bool IsLive => Phase is FFlagLivePhase.Active;
    public DateTime UpdatedAt { get; init; }
}

/// <summary>
/// FastFlag 实时内存注入引擎（纯自发现，无静态 offset）。
/// Watch 后后台任务：等进程可用 → 自发现 FFlag 列表 → 按 fastflags.json 写入 → 锁定动态 flag 属性 + Watchdog 重施。
/// 每个 pid 一个独立后台任务；同一 pid 的读写全部串行在该任务里。所有异常都在任务内消化，不会形成未观察异常。
/// </summary>
public sealed class FFlagLiveManager : IDisposable
{
    /// <summary>启动后等待“进程可打开 + 自发现成功”的总期限。</summary>
    public const int DiscoveryDeadlineSeconds = 60;
    /// <summary>等待/自发现失败后的重试间隔。</summary>
    public const int RetryIntervalMs = 700;
    /// <summary>Watchdog 读回校验间隔。</summary>
    public const int WatchdogIntervalMs = 350;
    /// <summary>属性锁扫描的时间预算。</summary>
    public const int LockBudgetSeconds = 5;
    /// <summary>日志缓冲区上限（只保留最近这么多行）。</summary>
    public const int MaxLogLines = 500;
    /// <summary>Watch 传入的启动时间与真实 StartTime 的首次核对容差。</summary>
    const double StartTimeToleranceSeconds = 15.0;

    readonly object _gate = new();
    readonly List<LiveSession> _sessions = new();
    readonly List<string> _logs = new();
    bool _disposed;

    /// <summary>状态快照或日志有变化时触发；可能在任意线程触发，调用方自行 Dispatcher 派发。单次回调异常不影响引擎。</summary>
    public event Action? Changed;

    /// <summary>线程安全快照副本（按 Watch 顺序）；遍历期间不会被修改。</summary>
    public IReadOnlyList<FFlagLiveStatus> Snapshots
    {
        get
        {
            lock (_gate)
            {
                var list = new List<FFlagLiveStatus>(_sessions.Count);
                foreach (var s in _sessions)
                {
                    lock (s.Gate) list.Add(s.Status);
                }
                return list;
            }
        }
    }

    /// <summary>带时间戳的日志副本（按时间顺序，最多 MaxLogLines 条）。</summary>
    public IReadOnlyList<string> Logs
    {
        get { lock (_gate) return _logs.ToArray(); }
    }

    /// <summary>日志拼接文本（换行分隔）。</summary>
    public string LogText
    {
        get { lock (_gate) return string.Join(Environment.NewLine, _logs); }
    }

    public bool IsDisposed
    {
        get { lock (_gate) return _disposed; }
    }

    /// <summary>该 pid 当前的状态快照；没有跟踪时返回 null。</summary>
    public FFlagLiveStatus? ForPid(int pid)
    {
        lock (_gate)
        {
            foreach (var s in _sessions)
            {
                if (s.Pid != pid) continue;
                lock (s.Gate) return s.Status;
            }
            return null;
        }
    }

    /// <summary>
    /// 开始（或幂等地保持）跟踪 pid。立即返回，不阻塞。
    /// startedAt 建议传进程 StartTime（或首次启动时刻）；首次核对容差 15 秒，之后按实际 StartTime 精确校验 PID 是否被复用。
    /// </summary>
    public void Watch(int pid, DateTime startedAt)
    {
        if (pid <= 0) return;
        if (startedAt.Kind == DateTimeKind.Utc) startedAt = startedAt.ToLocalTime();
        else if (startedAt.Kind == DateTimeKind.Unspecified) startedAt = DateTime.SpecifyKind(startedAt, DateTimeKind.Local);

        DateTime actual = TryGetProcessStartTime(pid, out var st) ? st : default;
        LiveSession? created;
        lock (_gate)
        {
            if (_disposed) return;
            var existing = _sessions.FirstOrDefault(s => s.Pid == pid);
            if (existing != null)
            {
                if (existing.MatchesStart(startedAt, actual)) return; // 幂等
                existing.Removed = true;
                _sessions.Remove(existing);
                try { existing.Stop(); } catch { }
                AppendLogLocked($"PID {pid} 的跟踪目标已变化，重新开始跟踪");
            }
            created = new LiveSession(this, pid, startedAt);
            _sessions.Add(created);
            AppendLogLocked($"开始跟踪 PID {pid}（启动时间 {(startedAt == default ? "未知" : startedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture))}）");
        }
        try { created.Start(); } catch { }
        RaiseChanged();
    }

    /// <summary>重新读取 fastflags.json 并把最新配置推给所有已跟踪进程；任意线程可调用，无活动窗口也安全。</summary>
    public void Reapply()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var s in _sessions)
            {
                if (s.Removed) continue;
                s.RequestReapply();
            }
        }
    }

    /// <summary>停止并移除对 pid 的跟踪与状态（窗口关闭/消失时调用）。</summary>
    public void Forget(int pid)
    {
        bool changed = false;
        lock (_gate)
        {
            var s = _sessions.FirstOrDefault(x => x.Pid == pid);
            if (s != null)
            {
                s.Removed = true;
                _sessions.Remove(s);
                try { s.Stop(); } catch { }
                AppendLogLocked($"已停止跟踪 PID {pid}");
                changed = true;
            }
        }
        if (changed) RaiseChanged();
    }

    /// <summary>取消全部后台任务并释放资源；幂等，不抛异常。关闭窗口时同步调用。</summary>
    public void Dispose()
    {
        List<LiveSession> sessions;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            sessions = _sessions.ToList();
            _sessions.Clear();
            foreach (var s in sessions) s.Removed = true;
            AppendLogLocked("正在停止实时注入引擎…");
        }
        foreach (var s in sessions)
        {
            try { s.Stop(); } catch { }
        }
        try { RaiseChanged(); } catch { }

        // 给后台任务最多 500ms 收尾，避免关闭窗口时还握着进程句柄。
        long until = Environment.TickCount64 + 500;
        foreach (var s in sessions)
        {
            try
            {
                int left = (int)Math.Max(0, until - Environment.TickCount64);
                if (left <= 0) break;
                s.Wait(left);
            }
            catch { }
        }
    }

    // ---------- 内部：状态 / 日志 / 通知 ----------

    void AppendLogLocked(string line)
    {
        var text = $"[{DateTime.Now:HH:mm:ss.fff}] {line}";
        _logs.Add(text);
        if (_logs.Count > MaxLogLines) _logs.RemoveRange(0, _logs.Count - MaxLogLines);
    }

    /// <summary>追加一行日志（带时间戳）；会话已被移除或引擎已释放时忽略。返回是否追加成功。</summary>
    internal bool AppendLog(LiveSession s, string line)
    {
        lock (_gate)
        {
            if (s.Removed || _disposed) return false;
            AppendLogLocked(line);
            return true;
        }
    }

    /// <summary>追加一行日志并触发 Changed。</summary>
    internal void Log(LiveSession s, string line)
    {
        if (AppendLog(s, line) && !s.Removed) RaiseChanged();
    }

    /// <summary>更新状态快照（仅字段变化才替换），可同时追加一条/多条日志；有变化才触发 Changed。</summary>
    internal bool UpdateStatus(LiveSession s, FFlagLivePhase phase, int applied, int total, int discovered, string message,
        string? log = null, IReadOnlyList<string>? logs = null)
    {
        if (s.Removed) return false;
        bool changed = false;
        lock (s.Gate)
        {
            var o = s.Status;
            if (o.Phase != phase || o.Applied != applied || o.Total != total || o.Discovered != discovered || o.Message != message)
            {
                s.Status = new FFlagLiveStatus
                {
                    Pid = s.Pid,
                    StartedAt = s.StartedAt,
                    Phase = phase,
                    Applied = applied,
                    Total = total,
                    Discovered = discovered,
                    Message = message,
                    UpdatedAt = DateTime.Now,
                };
                changed = true;
            }
        }
        bool logged = false;
        if (log != null) logged = AppendLog(s, log);
        if (logs != null)
        {
            foreach (var line in logs) logged |= AppendLog(s, line);
        }
        if ((changed || logged) && !s.Removed)
        {
            RaiseChanged();
            return true;
        }
        return false;
    }

    void RaiseChanged()
    {
        var h = Changed;
        if (h == null) return;
        foreach (var d in h.GetInvocationList())
        {
            try { ((Action)d)(); }
            catch { /* 调用方异常不能拖垮后台任务 */ }
        }
    }

    // ---------- 内部：进程身份 ----------

    internal static bool TryGetProcessStartTime(int pid, out DateTime start)
    {
        start = default;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            start = p.StartTime;
            if (start.Kind == DateTimeKind.Utc) start = start.ToLocalTime();
            return true;
        }
        catch (ArgumentException) { return false; }       // 进程不存在
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return false; }          // 已退出 / 无权限
        catch (NotSupportedException) { return false; }
        catch { return false; }
    }

    enum IdentityState { Ok, ProcessGone, PidReused }

    // ---------- 内部：fastflags.json ----------

    sealed class FlagConfig
    {
        public string Key = "";
        public string Text = "";
    }

    /// <summary>读取 Launcher.ReadFlags() 的原始 JSON，返回启用的标量项（bool/number/string/null）。</summary>
    static List<FlagConfig> ReadConfig(out string? error)
    {
        error = null;
        var list = new List<FlagConfig>();
        string text;
        try { text = Launcher.ReadFlags(); }
        catch (Exception ex) { error = ex.Message; return list; }
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "顶层不是 JSON 对象";
                return list;
            }
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var v = p.Value;
                if (v.ValueKind is JsonValueKind.Object or JsonValueKind.Array) continue;
                var val = v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString() ?? "",
                    JsonValueKind.True => "True",
                    JsonValueKind.False => "False",
                    JsonValueKind.Null => "",
                    _ => v.GetRawText(),
                };
                list.Add(new FlagConfig { Key = p.Name, Text = val });
            }
        }
        catch (JsonException ex) { error = "JSON 解析失败：" + ex.Message; list.Clear(); }
        catch (Exception ex) { error = ex.Message; list.Clear(); }
        return list;
    }

    sealed class Plan
    {
        public string Key = "";
        public LiveFlag Flag = null!;
        public FFlagKind Kind;
        public byte[] Bytes = Array.Empty<byte>();
        public string Text = "";
    }

    sealed class AppliedFlag
    {
        public string ConfigKey = "";
        public LiveFlag Flag = null!;
        public FFlagKind Kind;
        public ulong ValueAddress;
        public byte[] TargetBytes = Array.Empty<byte>();
        public string TargetText = "";
        /// <summary>首次覆盖前读到的原值（会话内保留，不因 Reapply 重置）；读不到为 null。</summary>
        public byte[]? OriginalBytes;
        public ulong AttrAddress;
        public byte AttrOriginal;
    }

    // =====================================================================
    //  单个 PID 的后台任务
    // =====================================================================

    internal sealed class LiveSession
    {
        static readonly byte[] OneByte = { 1 };
        static readonly byte[] ZeroByte = { 0 };

        readonly FFlagLiveManager _manager;
        public readonly int Pid;
        public readonly DateTime StartedAt;
        readonly CancellationTokenSource _cts = new();
        readonly AutoResetEvent _wake = new(false);
        Task? _task;

        public readonly object Gate = new();
        public FFlagLiveStatus Status;
        public FFlagMemory? Memory;
        public bool Removed;
        DateTime? _recordedStart;

        int _reapply;
        int _handlesDisposed;

        // 以下仅后台工作线程访问（Memory 字段例外，见 Gate 保护）。
        FFlagMemory? _memory;
        Dictionary<string, LiveFlag>? _byFull;
        Dictionary<string, LiveFlag>? _byBare;
        readonly Dictionary<string, AppliedFlag> _applied = new(StringComparer.Ordinal);
        /// <summary>value 地址 → 首次覆盖前的原值；不因 Reapply/移除而重置。</summary>
        readonly Dictionary<ulong, byte[]> _originals = new();
        /// <summary>已经尝试过属性锁扫描的 value 地址（找不到引用的静态 flag 不重复全扫）。</summary>
        readonly HashSet<ulong> _lockAttempted = new();
        FFlagDiscoveryResult? _discovery;
        List<FlagConfig> _config = new();
        string? _configError;
        bool _configLoaded;
        bool _pendingApply;
        int _total;
        int _discovered;
        DateTime _deadline = DateTime.MaxValue;
        string _lastLoggedFail = "";

        public LiveSession(FFlagLiveManager manager, int pid, DateTime startedAt)
        {
            _manager = manager;
            Pid = pid;
            StartedAt = startedAt;
            Status = new FFlagLiveStatus
            {
                Pid = pid,
                StartedAt = startedAt,
                Phase = FFlagLivePhase.Waiting,
                Message = "等待 Roblox 进程就绪…",
                UpdatedAt = DateTime.Now,
            };
        }

        public void Start()
        {
            _task = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public void Wait(int ms)
        {
            try { _task?.Wait(ms); } catch { }
        }

        public void RequestReapply()
        {
            Interlocked.Exchange(ref _reapply, 1);
            Wake();
        }

        public void Wake()
        {
            try { _wake.Set(); } catch { }
        }

        public void Stop()
        {
            Removed = true;
            try { _cts.Cancel(); } catch { }
            Wake();
            FFlagMemory? m;
            lock (Gate) { m = Memory; Memory = null; }
            try { m?.Dispose(); } catch { }
        }

        void DisposeHandles()
        {
            if (Interlocked.Exchange(ref _handlesDisposed, 1) != 0) return;
            try { _cts.Dispose(); } catch { }
            try { _wake.Dispose(); } catch { }
        }

        /// <summary>Watch 幂等判定：同一进程的重复 Watch 保持现有会话；PID 被复用/换了新进程则替换。</summary>
        public bool MatchesStart(DateTime startedAt, DateTime actualStart)
        {
            if (Removed) return false;
            if (startedAt == default) return true;
            if (StartedAt != default && Math.Abs((startedAt - StartedAt).TotalSeconds) <= StartTimeToleranceSeconds) return true;
            if (_recordedStart is { } rec && Math.Abs((startedAt - rec).TotalSeconds) <= StartTimeToleranceSeconds) return true;
            if (actualStart != default)
            {
                if (_recordedStart is { } rec2 && Math.Abs((actualStart - rec2).TotalSeconds) <= 1.5) return true;
                if (StartedAt != default && Math.Abs((actualStart - StartedAt).TotalSeconds) <= StartTimeToleranceSeconds) return true;
            }
            return false;
        }

        // -------------------- 身份 / 内存句柄 --------------------

        IdentityState CheckIdentity()
        {
            if (!TryGetProcessStartTime(Pid, out var start)) return IdentityState.ProcessGone;
            if (_recordedStart is { } rec)
                return Math.Abs((start - rec).TotalSeconds) > 1.5 ? IdentityState.PidReused : IdentityState.Ok;
            if (StartedAt != default && Math.Abs((start - StartedAt).TotalSeconds) > StartTimeToleranceSeconds)
                return IdentityState.PidReused; // startedAt 与真实进程启动时间不符：不是我们 Watch 的那个进程
            _recordedStart = start;
            return IdentityState.Ok;
        }

        void AttachMemory(FFlagMemory memory)
        {
            _memory = memory;
            lock (Gate) { Memory = memory; }
        }

        void CloseMemory(ref FFlagMemory? memory)
        {
            var m = memory;
            memory = null;
            _memory = null;
            lock (Gate) { if (ReferenceEquals(Memory, m)) Memory = null; }
            try { m?.Dispose(); } catch { }
        }

        void WaitAny(int ms, CancellationToken ct)
        {
            try
            {
                WaitHandle.WaitAny(new WaitHandle[] { _wake, ct.WaitHandle }, ms);
            }
            catch (ObjectDisposedException) { }
            ct.ThrowIfCancellationRequested();
        }

        bool ConsumeReapply() => Interlocked.Exchange(ref _reapply, 0) != 0;

        // ==================== 后台主循环 ====================

        void Run()
        {
            var ct = _cts.Token;
            FFlagMemory? memory = null;
            int driftCount = 0, relockCount = 0;
            DateTime lastDriftLog = DateTime.MinValue;
            int attempts = 0;

            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    var id = CheckIdentity();
                    if (id != IdentityState.Ok)
                    {
                        FinishStopped(id, ref memory);
                        return;
                    }

                    bool reapply = ConsumeReapply();
                    if (reapply && memory != null && !memory.CanWrite)
                    {
                        // 上次只读打开；Reapply 时重新尝试完整权限
                        CloseMemory(ref memory);
                    }

                    if (!_configLoaded || reapply)
                    {
                        _config = ReadConfig(out _configError);
                        _configLoaded = true;
                        _total = _config.Count;
                        if (reapply)
                        {
                            _pendingApply = true;
                            attempts = 0;
                            _lastLoggedFail = "";
                            _manager.Log(this, "收到 Reapply：重新读取 fastflags.json");
                            if (_discovery == null) _deadline = DateTime.Now.AddSeconds(DiscoveryDeadlineSeconds);
                        }
                    }

                    // --- 配置错误 ---
                    if (_configError != null)
                    {
                        _manager.UpdateStatus(this, FFlagLivePhase.Failed, _applied.Count, _total, _discovered,
                            "读取 fastflags.json 失败：" + _configError,
                            log: "读取 fastflags.json 失败：" + _configError);
                        WaitAny(RetryIntervalMs, ct);
                        continue;
                    }

                    // --- 没有启用的 flag：不扫描 ---
                    if (_total == 0)
                    {
                        var logs = new List<string>();
                        if (_applied.Count > 0)
                        {
                            RestoreAll(memory, logs);
                            _applied.Clear();
                            _lockAttempted.Clear();
                            _pendingApply = false;
                            logs.Insert(0, "配置中没有启用的 FastFlag：已停止实时注入并恢复原值");
                        }
                        _manager.UpdateStatus(this, FFlagLivePhase.JsonOnly, 0, 0, _discovered,
                            "没有启用的 FastFlag，无需实时注入", logs: logs.Count > 0 ? logs : null);
                        WaitAny(RetryIntervalMs, ct);
                        continue;
                    }

                    if (_discovery == null && _deadline == DateTime.MaxValue)
                        _deadline = DateTime.Now.AddSeconds(DiscoveryDeadlineSeconds);

                    // --- 打开进程 ---
                    if (memory == null)
                    {
                        FFlagMemory? opened = null;
                        string openError = "";
                        try { opened = FFlagMemory.TryOpen(Pid, out openError); }
                        catch (Exception ex) { openError = ex.Message; }
                        if (opened == null)
                        {
                            if (DateTime.Now >= _deadline)
                            {
                                _manager.UpdateStatus(this, FFlagLivePhase.Failed, 0, _total, 0,
                                    $"无法打开 Roblox 进程：{openError}",
                                    log: $"打开 PID {Pid} 失败且已到 {DiscoveryDeadlineSeconds} 秒期限：{openError}");
                                WaitAny(RetryIntervalMs, ct);
                                continue;
                            }
                            _manager.UpdateStatus(this, FFlagLivePhase.Waiting, 0, _total, 0,
                                "等待 Roblox 进程可访问（" + openError + "）");
                            WaitAny(RetryIntervalMs, ct);
                            continue;
                        }
                        memory = opened;
                        AttachMemory(memory);
                        if (CheckIdentity() != IdentityState.Ok)
                        {
                            CloseMemory(ref memory);
                            FinishStopped(IdentityState.PidReused, ref memory);
                            return;
                        }
                        string note = $"已打开 PID {Pid}：{(memory.CanWrite ? "可读可写" : "只读")}，模块 0x{memory.BaseAddress:X}+0x{memory.ModuleSize:X}";
                        if (!string.IsNullOrEmpty(memory.OpenNote)) note += "；" + memory.OpenNote;
                        _manager.Log(this, note);
                    }

                    if (!memory.CanQuery)
                    {
                        if (memory.CanWrite)
                            _manager.UpdateStatus(this, FFlagLivePhase.Failed, 0, _total, 0,
                                "无法查询进程内存区域（VirtualQueryEx 不可用），无法自发现，已回退 JSON 模式");
                        else
                            _manager.UpdateStatus(this, FFlagLivePhase.JsonOnly, 0, _total, 0,
                                (string.IsNullOrEmpty(memory.OpenNote) ? "进程只读打开" : memory.OpenNote) + "，已回退 JSON 模式");
                        WaitAny(RetryIntervalMs, ct);
                        continue;
                    }

                    if (!memory.CanWrite)
                    {
                        string why = string.IsNullOrEmpty(memory.OpenNote) ? "无法写入进程内存" : memory.OpenNote;
                        _manager.UpdateStatus(this, FFlagLivePhase.JsonOnly, 0, _total, 0, why + "，已回退 JSON 模式");
                        WaitAny(RetryIntervalMs, ct);
                        continue;
                    }

                    // --- 自发现（60 秒期限，约 0.7 秒重试一次） ---
                    if (_discovery == null)
                    {
                        if (DateTime.Now >= _deadline)
                        {
                            _manager.UpdateStatus(this, FFlagLivePhase.JsonOnly, 0, _total, 0,
                                $"{DiscoveryDeadlineSeconds} 秒内未能自发现 FastFlag 列表，已回退 JSON 模式（修改配置后可重试）",
                                log: $"自发现超时（{DiscoveryDeadlineSeconds}s，尝试 {attempts} 次，最后一次失败：{_lastLoggedFail}）");
                            WaitAny(RetryIntervalMs, ct);
                            continue;
                        }

                        attempts++;
                        _manager.UpdateStatus(this, FFlagLivePhase.Scanning, 0, _total, 0, "正在自发现 FastFlag 内存布局…",
                            log: attempts == 1 ? "开始自发现：扫描模块候选指针 → 校验 map 布局 → 遍历 FFlag 链表 → 解析类型" : null);

                        var remaining = _deadline - DateTime.Now;
                        if (remaining > TimeSpan.FromSeconds(DiscoveryDeadlineSeconds)) remaining = TimeSpan.FromSeconds(DiscoveryDeadlineSeconds);
                        if (remaining < TimeSpan.FromMilliseconds(200)) remaining = TimeSpan.FromMilliseconds(200);

                        FFlagDiscoveryResult res;
                        try { res = FFlagDiscovery.Discover(memory, remaining, ct); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            res = new FFlagDiscoveryResult
                            {
                                Success = false,
                                Stage = "exception",
                                Message = ex.GetType().Name + ": " + ex.Message,
                            };
                        }
                        ct.ThrowIfCancellationRequested();

                        if (res.Success)
                        {
                            _discovery = res;
                            _discovered = res.Count;
                            _byFull = res.Flags;
                            _byBare = BuildBareIndex(res.Flags);
                            _pendingApply = true;
                            attempts = 0;
                            _lastLoggedFail = "";
                            _manager.Log(this,
                                $"自发现成功：{res.Count} 个 flag（有类型 {res.TypedCount}；ToFlag 0x{res.ToFlag:X}/ToValue 0x{res.ToValue:X}；map RVA 0x{res.MapPointerRva:X}；类型来源 {res.TypeSource}；耗时 {res.Elapsed.TotalSeconds:F2}s，候选 {res.CandidatesTested}，节点 {res.WalkNodes}）");
                        }
                        else
                        {
                            _lastLoggedFail = string.IsNullOrEmpty(res.Message) ? "未知原因" : res.Message;
                            if (res.TimedOut || DateTime.Now >= _deadline)
                            {
                                _manager.UpdateStatus(this, FFlagLivePhase.JsonOnly, 0, _total, 0,
                                    $"{DiscoveryDeadlineSeconds} 秒内未能自发现 FastFlag 列表，已回退 JSON 模式（修改配置后可重试）",
                                    log: $"自发现超时（{DiscoveryDeadlineSeconds}s，尝试 {attempts} 次，阶段 {res.Stage}）：{_lastLoggedFail}");
                            }
                            else
                            {
                                bool logIt = attempts == 1 || attempts % 5 == 0 || _lastLoggedFail != res.Message;
                                if (logIt)
                                {
                                    _manager.AppendLog(this, $"第 {attempts} 次自发现未成功（{res.Elapsed.TotalSeconds:F1}s，阶段 {res.Stage}）：{_lastLoggedFail}");
                                }
                                _manager.UpdateStatus(this, FFlagLivePhase.Scanning, 0, _total, 0, "正在自发现 FastFlag 内存布局…");
                            }
                            WaitAny(RetryIntervalMs, ct);
                            continue;
                        }
                    }

                    // --- 应用配置（首次 / Reapply） ---
                    if (_pendingApply)
                    {
                        _pendingApply = false;
                        ApplyPending(memory, ct);
                        EnsureAttrLocks(memory, ct);
                        driftCount = 0;
                        relockCount = 0;
                        lastDriftLog = DateTime.Now;
                    }

                    // --- Watchdog ---
                    if (_applied.Count > 0)
                    {
                        WatchdogTick(memory, ct, ref driftCount, ref relockCount, ref lastDriftLog);
                        WaitAny(WatchdogIntervalMs, ct);
                    }
                    else
                    {
                        WaitAny(RetryIntervalMs, ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Forget / Dispose 的正常退出路径
            }
            catch (Exception ex)
            {
                try
                {
                    string brief = (ex.GetType().Name + ": " + ex.Message).Replace("\r", " ").Replace("\n", " ");
                    string detail = ex.ToString().Replace("\r", " ").Replace("\n", " | ");
                    if (detail.Length > 900) detail = detail[..900] + "…";
                    _manager.UpdateStatus(this, FFlagLivePhase.Failed, _applied.Count, _total, _discovered,
                        "实时注入后台任务异常：" + brief, log: "后台任务异常：" + detail);
                }
                catch { }
            }
            finally
            {
                try { CloseMemory(ref memory); } catch { }
                try { DisposeHandles(); } catch { }
            }
        }

        void FinishStopped(IdentityState id, ref FFlagMemory? memory)
        {
            CloseMemory(ref memory);
            string msg = id == IdentityState.PidReused
                ? "PID 已被其他进程复用，已停止（未触碰该进程）"
                : "Roblox 进程已退出，已停止实时注入";
            int applied = _applied.Count;
            _applied.Clear();
            _manager.UpdateStatus(this, FFlagLivePhase.Stopped, applied, _total, _discovered, msg, log: msg);
        }

        // -------------------- 查找 / 类型 --------------------

        static Dictionary<string, LiveFlag> BuildBareIndex(Dictionary<string, LiveFlag> flags)
        {
            var index = new Dictionary<string, LiveFlag>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in flags.Values)
            {
                var bare = f.Name;
                if (string.IsNullOrEmpty(bare) || ambiguous.Contains(bare)) continue;
                if (index.TryGetValue(bare, out var existing) && !ReferenceEquals(existing, f))
                {
                    ambiguous.Add(bare);
                    index.Remove(bare);
                    continue;
                }
                index[bare] = f;
            }
            return index;
        }

        bool TryLookup(string key, out LiveFlag? flag)
        {
            flag = null;
            if (string.IsNullOrEmpty(key)) return false;
            if (_byFull != null && _byFull.TryGetValue(key, out flag)) return true;
            flag = null;
            if (_byBare != null && _byBare.TryGetValue(key, out flag)) return true;
            flag = null;
            var clean = FFlagTypes.CleanName(key);
            if (!string.Equals(clean, key, StringComparison.Ordinal))
            {
                if (_byFull != null && _byFull.TryGetValue(clean, out flag)) return true;
                flag = null;
                if (_byBare != null && _byBare.TryGetValue(clean, out flag)) return true;
            }
            flag = null;
            return false;
        }

        static FFlagKind ResolveKind(LiveFlag flag, FlagConfig c)
        {
            if (flag.Kind != FFlagKind.Unknown) return flag.Kind;
            var k = FFlagTypes.InferKindFromName(c.Key);
            if (k == FFlagKind.Unknown) k = FFlagTypes.InferKindFromName(flag.FullName);
            if (k == FFlagKind.Unknown) k = FFlagTypes.InferKindFromName(flag.Name);
            if (k == FFlagKind.Unknown) k = FFlagTypes.InferKindFromValue(c.Text);
            return k;
        }

        static string Show(string text)
        {
            var t = (text ?? "").Replace("\r", " ").Replace("\n", " ");
            return t.Length > 48 ? t[..48] + "…" : t;
        }

        // -------------------- 应用配置（diff） --------------------

        void ApplyPending(FFlagMemory memory, CancellationToken ct)
        {
            var logs = new List<string>();
            var plans = new List<Plan>();
            var notApplied = new List<(string Key, string Reason)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var c in _config)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(c.Key)) continue;
                if (!TryLookup(c.Key, out var lf) || lf == null)
                {
                    notApplied.Add((c.Key, "未发现该 flag"));
                    continue;
                }
                var kind = ResolveKind(lf, c);
                if (kind == FFlagKind.Unknown)
                {
                    notApplied.Add((c.Key, "类型未知"));
                    continue;
                }
                if (!FFlagTypes.TryEncode(kind, c.Text, out var bytes, out var err))
                {
                    notApplied.Add((c.Key, err));
                    continue;
                }
                plans.Add(new Plan { Key = c.Key, Flag = lf, Kind = kind, Bytes = bytes, Text = c.Text });
            }

            bool touched = false;

            // 1) 已移除的配置项：恢复原值并停止值守
            var wanted = new HashSet<string>(plans.Select(p => p.Key), StringComparer.Ordinal);
            foreach (var key in _applied.Keys.Where(k => !wanted.Contains(k)).ToList())
            {
                var a = _applied[key];
                _applied.Remove(key);
                if (_applied.Values.Any(x => x.ValueAddress == a.ValueAddress))
                {
                    logs.Add($"已移除 {key}（同一内存地址仍由其它配置项使用，保留原值记录）");
                    touched = true;
                    continue;
                }
                RestoreApplied(memory, a, KeyNorm(key), logs);
                _lockAttempted.Remove(a.ValueAddress);
                touched = true;
            }

            // 2) 新增 / 改值
            foreach (var p in plans)
            {
                ct.ThrowIfCancellationRequested();

                if (_applied.TryGetValue(p.Key, out var old))
                {
                    if (old.ValueAddress != p.Flag.ValueAddress)
                    {
                        // 地址变了（理论上同一进程内不会）：先恢复旧地址
                        _applied.Remove(p.Key);
                        if (!_applied.Values.Any(x => x.ValueAddress == old.ValueAddress))
                        {
                            RestoreApplied(memory, old, old.ConfigKey, logs);
                            _lockAttempted.Remove(old.ValueAddress);
                        }
                        old = null;
                    }
                }

                if (old != null)
                {
                    if (old.TargetBytes.AsSpan().SequenceEqual(p.Bytes)) continue;
                    var w = memory.WriteRaw(old.ValueAddress, p.Bytes);
                    if (w.Ok)
                    {
                        old.TargetBytes = p.Bytes;
                        old.TargetText = p.Text;
                        old.Kind = p.Kind;
                        logs.Add($"已更新 {p.Key} = {Show(p.Text)} @ 0x{p.Flag.ValueAddress:X}（{FFlagTypes.KindName(p.Kind)}）");
                        touched = true;
                        continue;
                    }
                    logs.Add($"更新 {p.Key} 失败：{w.Message}；停止该项值守并尝试恢复原值");
                    _applied.Remove(p.Key);
                    if (!_applied.Values.Any(x => x.ValueAddress == old.ValueAddress))
                    {
                        RestoreApplied(memory, old, p.Key, logs);
                        _lockAttempted.Remove(old.ValueAddress);
                    }
                    notApplied.Add((p.Key, w.Message));
                    touched = true;
                    continue;
                }

                // 新应用：首次覆盖前尽量保存原值
                int size = p.Bytes.Length;
                if (!_originals.TryGetValue(p.Flag.ValueAddress, out var orig) || orig.Length != size)
                {
                    orig = memory.ReadBytes(p.Flag.ValueAddress, size);
                    if (orig != null) _originals[p.Flag.ValueAddress] = orig;
                }
                var wr = memory.WriteRaw(p.Flag.ValueAddress, p.Bytes);
                if (!wr.Ok)
                {
                    logs.Add($"未实时写入 {p.Key}：{wr.Message}");
                    notApplied.Add((p.Key, wr.Message));
                    touched = true;
                    continue;
                }
                _applied[p.Key] = new AppliedFlag
                {
                    ConfigKey = p.Key,
                    Flag = p.Flag,
                    Kind = p.Kind,
                    ValueAddress = p.Flag.ValueAddress,
                    TargetBytes = p.Bytes,
                    TargetText = p.Text,
                    OriginalBytes = orig,
                };
                logs.Add($"已实时注入 {p.Key} = {Show(p.Text)} @ 0x{p.Flag.ValueAddress:X}（{FFlagTypes.KindName(p.Kind)}）");
                touched = true;
            }

            int appliedCount = _applied.Count;
            int missing = Math.Max(0, _total - appliedCount);
            var phase = appliedCount > 0 ? FFlagLivePhase.Active : FFlagLivePhase.JsonOnly;
            string msg;
            if (appliedCount == 0)
                msg = $"已扫描到 {_discovered} 个 FastFlag，但没有可实时写入的启用项（共 {_total} 项，全部仅通过 JSON 生效）";
            else if (missing == 0)
                msg = $"已实时注入 {appliedCount}/{_total} 项（Watchdog 值守中）";
            else
                msg = $"已实时注入 {appliedCount}/{_total} 项，{missing} 项仅通过 JSON 生效（详见日志）";

            if (missing > 0)
            {
                var reasons = notApplied
                    .GroupBy(x => x.Reason)
                    .Select(g => $"{g.Count()} 项：{g.Key}")
                    .ToList();
                if (reasons.Count > 0) msg += "；仅 JSON：" + string.Join("；", reasons);
            }
            logs.Add($"注入汇总：{appliedCount}/{_total} 项已实时生效" + (missing > 0 ? $"，{missing} 项仅通过 JSON 生效" : ""));
            if (!touched) logs.Add("Reapply：配置无变化，保持现有实时值");

            _manager.UpdateStatus(this, phase, appliedCount, _total, _discovered, msg, logs: logs);
        }

        static string KeyNorm(string key) => string.IsNullOrEmpty(key) ? "(空)" : key;

        void RestoreApplied(FFlagMemory? memory, AppliedFlag a, string label, List<string> logs)
        {
            if (memory == null || !memory.IsOpen)
            {
                logs.Add($"未恢复 {label}：进程句柄已关闭");
                return;
            }
            try
            {
                if (a.OriginalBytes != null && a.OriginalBytes.Length == a.TargetBytes.Length)
                {
                    var w = memory.WriteRaw(a.ValueAddress, a.OriginalBytes);
                    logs.Add(w.Ok
                        ? $"已恢复 {label} 的原始内存值 @ 0x{a.ValueAddress:X}"
                        : $"恢复 {label} 原值失败：{w.Message}");
                }
                else
                {
                    logs.Add($"没有 {label} 的原值记录，仅停止 Watchdog 值守");
                }
            }
            catch (Exception ex)
            {
                logs.Add($"恢复 {label} 原值异常：{ex.Message}");
            }

            // 只回滚我们自己从 0x00 改成 0x01 的锁定属性字节
            if (a.AttrAddress != 0 && a.AttrOriginal == 0x00)
            {
                try
                {
                    if (memory.TryReadU8(a.AttrAddress, out var cur) && cur == 0x01)
                    {
                        var w = memory.WriteRaw(a.AttrAddress, ZeroByte);
                        if (!w.Ok) logs.Add($"恢复 {label} 锁定属性失败：{w.Message}");
                    }
                }
                catch { }
            }
        }

        void RestoreAll(FFlagMemory? memory, List<string> logs)
        {
            foreach (var a in _applied.Values.ToList())
            {
                RestoreApplied(memory, a, a.ConfigKey, logs);
                _lockAttempted.Remove(a.ValueAddress);
            }
        }

        // -------------------- 防回写属性锁 --------------------

        void EnsureAttrLocks(FFlagMemory memory, CancellationToken ct)
        {
            var targets = _applied.Values
                .Select(a => a.ValueAddress)
                .Distinct()
                .Where(addr => !_lockAttempted.Contains(addr))
                .ToList();
            if (targets.Count == 0) return;

            ct.ThrowIfCancellationRequested();
            FFlagAttrLock.Result? res = null;
            try
            {
                res = FFlagAttrLock.Run(memory, targets, ct, TimeSpan.FromSeconds(LockBudgetSeconds));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _manager.Log(this, "防回写锁定扫描异常：" + ex.Message);
            }
            foreach (var addr in targets) _lockAttempted.Add(addr);
            if (res == null) return;

            foreach (var a in _applied.Values)
            {
                if (res.Locks.TryGetValue(a.ValueAddress, out var info))
                {
                    a.AttrAddress = info.AttrAddress;
                    a.AttrOriginal = info.Original;
                }
            }
            string tail = res.TimedOut ? "，时间预算用尽（未找到引用的项仅由 Watchdog 值守）" : "（未找到引用的多为静态 flag，由 Watchdog 值守）";
            _manager.Log(this,
                $"防回写锁定：{res.Covered}/{targets.Count} 个地址已锁定（新锁 {res.NewlyLocked}，原已锁 {res.AlreadyLocked}，未找到引用 {res.Missing}{tail}；{res.Elapsed.TotalSeconds:F1}s）");
        }

        // -------------------- Watchdog --------------------

        static void TryRelock(FFlagMemory memory, AppliedFlag a, ref int relockCount)
        {
            if (a.AttrAddress == 0) return;
            if (!memory.TryReadU8(a.AttrAddress, out var cur)) return;
            if (cur != 0x00) return; // 已锁 / 未知值一律不乱写
            var w = memory.WriteRaw(a.AttrAddress, OneByte);
            if (w.Ok) relockCount++;
        }

        void WatchdogTick(FFlagMemory memory, CancellationToken ct, ref int driftCount, ref int relockCount, ref DateTime lastDriftLog)
        {
            foreach (var a in _applied.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (a.TargetBytes.Length == 0) continue;

                var cur = memory.ReadBytes(a.ValueAddress, a.TargetBytes.Length);
                if (cur == null) continue; // 读失败：可能进程已退出，下一轮身份校验会收尾

                bool mismatch = !cur.AsSpan().SequenceEqual(a.TargetBytes);
                if (mismatch)
                {
                    var w = memory.WriteRaw(a.ValueAddress, a.TargetBytes);
                    if (!w.Ok) continue;
                    driftCount++;
                    TryRelock(memory, a, ref relockCount);
                }
                else if (a.AttrAddress != 0)
                {
                    TryRelock(memory, a, ref relockCount);
                }
            }

            if ((driftCount > 0 || relockCount > 0) && (DateTime.Now - lastDriftLog).TotalSeconds >= 5)
            {
                _manager.Log(this, $"Watchdog：已重写 {driftCount} 个被游戏还原的 flag，重锁 {relockCount} 个属性");
                driftCount = 0;
                relockCount = 0;
                lastDriftLog = DateTime.Now;
            }
        }
    }
}

/// <summary>
/// 属性字节锁定：在进程的可写私有内存里找“值等于某 flag value 地址”的 qword，
/// 该 qword 地址 - 0x10 处就是引用它的 descriptor 的 attr 字节；0x00 → 0x01 可阻止动态 flag 被游戏回写。
/// 只对已确认 0x00/0x01 的属性字节动笔；2MB chunk、32 chunk/区域、64KB..256MB 区域、5 秒预算。
/// </summary>
internal static class FFlagAttrLock
{
    const int Chunk = 2 * 1024 * 1024;
    const int MinRegion = 64 * 1024;
    const int MaxRegion = 256 * 1024 * 1024;
    const int MaxChunksPerRegion = 32;

    internal readonly record struct AttrLockInfo(ulong AttrAddress, byte Original, bool WeSet);

    internal sealed class Result
    {
        public Dictionary<ulong, AttrLockInfo> Locks { get; } = new();
        public int Covered => Locks.Count;
        public int NewlyLocked;
        public int AlreadyLocked;
        public int Missing;
        public int FoundRefs;
        public bool TimedOut;
        public TimeSpan Elapsed;
    }

    internal static Result Run(FFlagMemory memory, IReadOnlyCollection<ulong> targets, CancellationToken ct, TimeSpan budget)
    {
        var result = new Result();
        var pending = new HashSet<ulong>(targets);
        if (pending.Count == 0) return result;

        var sw = Stopwatch.StartNew();
        var regions = memory.QueryRegions(ct);
        var buf = new byte[Chunk];

        foreach (var r in regions)
        {
            ct.ThrowIfCancellationRequested();
            if (pending.Count == 0) break;
            if (!r.IsWritablePrivate) continue;
            if (r.Size < MinRegion || r.Size > MaxRegion) continue;
            if (sw.Elapsed >= budget) { result.TimedOut = true; break; }

            ulong off = 0;
            int chunks = 0;
            while (off < r.Size && chunks < MaxChunksPerRegion && pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.Elapsed >= budget) { result.TimedOut = true; break; }

                int want = (int)Math.Min((ulong)Chunk, r.Size - off);
                ulong chunkAddr = r.BaseAddress + off;
                int n = memory.ReadPartial(chunkAddr, buf, want);
                if (n < 8)
                {
                    // 不可读 / 只读了一点点：整块跳过，避免逐页 syscall
                    off += (ulong)want;
                    chunks++;
                    continue;
                }

                int usable = n & ~7;
                for (int i = 0; i < usable; i += 8)
                {
                    ulong q = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(i, 8));
                    if (!pending.Contains(q)) continue;
                    result.FoundRefs++;

                    ulong qAddr = chunkAddr + (ulong)i;
                    if (qAddr < 0x10010) continue;
                    ulong attrAddr = qAddr - 0x10;

                    byte cur;
                    if (i >= 0x10) cur = buf[i - 0x10];
                    else if (!memory.TryReadU8(attrAddr, out cur)) continue;

                    if (cur == 0x01)
                    {
                        result.Locks[q] = new AttrLockInfo(attrAddr, 0x01, false);
                        result.AlreadyLocked++;
                        pending.Remove(q);
                    }
                    else if (cur == 0x00)
                    {
                        var w = memory.WriteRaw(attrAddr, new byte[] { 0x01 });
                        if (w.Ok)
                        {
                            result.Locks[q] = new AttrLockInfo(attrAddr, 0x00, true);
                            result.NewlyLocked++;
                            pending.Remove(q);
                        }
                    }
                    // 其它值：不像“锁定属性字节”，不碰，继续找其它引用
                }

                off += (ulong)n;
                chunks++;
                if (n < want && pending.Count > 0)
                {
                    // 该 chunk 后半段不可读：跳过剩余部分，避免逐页重试
                    off += (ulong)(want - n);
                }
            }
            if (result.TimedOut) break;
        }

        result.Missing = pending.Count;
        result.Elapsed = sw.Elapsed;
        return result;
    }
}
