using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Podstrap.Core;

/// <summary>VirtualQueryEx 得到的内存区域（x64 布局）。</summary>
public readonly record struct MemoryRegion(
    ulong BaseAddress, ulong Size, uint State, uint Protect, uint Type, ulong AllocationBase)
{
    public ulong End => BaseAddress + Size;
    public bool IsCommitted => State == 0x1000;
    /// <summary>已提交且不是 NOACCESS/GUARD。</summary>
    public bool IsReadable => IsCommitted && (Protect & 0x101) == 0;
    public bool IsImage => Type == 0x1000000;
    public bool IsMapped => Type == 0x40000;
    public bool IsPrivate => Type == 0x20000;
    /// <summary>判断“可写镜像页”的位掩码（RW/WC/ERW/EWC）。</summary>
    public bool IsWritableImage => IsImage && (Protect & 0xCC) != 0;
    public bool IsWritablePrivate => IsPrivate && IsCommitted && (Protect & 0x100) == 0 &&
                                     (Protect & 0xFF) is 0x04 or 0x08 or 0x40 or 0x80;
}

/// <summary>
/// 目标进程内存的原生读写封装（NtReadVirtualMemory / NtWriteVirtualMemory + VirtualProtectEx 回退）。
/// 地址一律用 ulong；句柄只以最小权限打开，Dispose 时可靠关闭；所有操作对并发的 Dispose 安全。
/// </summary>
public sealed class FFlagMemory : IDisposable
{
    public const ulong MinAddress = 0x10000;
    public const ulong MaxAddress = 0x00007FFFFFFFFFFF;
    public const ulong FallbackModuleSize = 300UL * 1024 * 1024;
    public const uint ProcessVmOperation = 0x0008;
    public const uint ProcessVmRead = 0x0010;
    public const uint ProcessVmWrite = 0x0020;
    public const uint ProcessQueryLimitedInformation = 0x1000;

    const uint PAGE_NOACCESS = 0x01;
    const uint PAGE_GUARD = 0x100;
    const uint MEM_COMMIT = 0x1000;
    const uint WRITE_BITS = 0x04 | 0x08 | 0x40 | 0x80;

    readonly object _gate = new();
    IntPtr _handle;
    bool _disposed;
    readonly bool _canWrite;
    readonly bool _canQuery;
    readonly byte[] _scratch1 = new byte[1];
    readonly byte[] _scratch4 = new byte[4];
    readonly byte[] _scratch8 = new byte[8];

    public int Pid { get; }
    public ulong BaseAddress { get; }
    public ulong ModuleSize { get; }
    public bool CanWrite => _canWrite;
    public bool CanQuery => _canQuery;
    /// <summary>打开后附加说明（例如只能只读打开的原因）；正常为空。</summary>
    public string OpenNote { get; }
    public bool IsOpen
    {
        get { lock (_gate) return _handle != IntPtr.Zero; }
    }

    FFlagMemory(int pid, IntPtr handle, bool canWrite, bool canQuery, ulong baseAddress, ulong moduleSize, string note)
    {
        Pid = pid;
        _handle = handle;
        _canWrite = canWrite;
        _canQuery = canQuery;
        BaseAddress = baseAddress;
        ModuleSize = moduleSize;
        OpenNote = note;
    }

    public static bool IsValidAddress(ulong addr) => addr >= MinAddress && addr <= MaxAddress;

    /// <summary>打开进程并定位主模块。0x38（VM_OPERATION|VM_READ|VM_WRITE）失败时降级只读并给出原因。</summary>
    public static FFlagMemory? TryOpen(int pid, out string error)
    {
        error = "";
        if (pid <= 0)
        {
            error = "无效的进程 PID";
            return null;
        }

        bool canWrite = true;
        IntPtr handle = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite, false, pid);
        if (handle == IntPtr.Zero)
        {
            int writeErr = Marshal.GetLastWin32Error();
            canWrite = false;
            handle = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero)
                handle = OpenProcess(ProcessVmRead, false, pid);
            if (handle == IntPtr.Zero)
                handle = OpenProcess(ProcessVmRead | ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                error = $"无法打开 Roblox 进程（WinError {writeErr}：{DescribeWin32(writeErr, "OpenProcess 被拒绝，可能受反作弊保护")}）";
                return null;
            }
        }

        bool canQuery = false;
        string note = "";
        try
        {
            if (!TryResolveModule(pid, handle, out var baseAddr, out var moduleSize, out var moduleError))
            {
                CloseHandle(handle);
                error = moduleError;
                return null;
            }

            // 0x38 通常已能 VirtualQueryEx；个别系统上查询需要 QUERY_LIMITED_INFORMATION，失败则重开一次。
            canQuery = VirtualQueryEx(handle, ToPtr(baseAddr), out _, (IntPtr)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>()) != IntPtr.Zero;
            if (!canQuery)
            {
                IntPtr h2 = OpenProcess((canWrite ? ProcessVmOperation | ProcessVmRead | ProcessVmWrite : ProcessVmRead) | ProcessQueryLimitedInformation, false, pid);
                if (h2 != IntPtr.Zero)
                {
                    if (VirtualQueryEx(h2, ToPtr(baseAddr), out _, (IntPtr)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>()) != IntPtr.Zero)
                    {
                        CloseHandle(handle);
                        handle = h2;
                        canQuery = true;
                    }
                    else
                    {
                        CloseHandle(h2);
                    }
                }
            }
            if (!canWrite) note = "只能只读打开进程（0x38 写权限被拒绝），实时内存注入不可用";
            return new FFlagMemory(pid, handle, canWrite, canQuery, baseAddr, moduleSize, note);
        }
        catch
        {
            CloseHandle(handle);
            throw;
        }
    }

    static string DescribeWin32(int code, string fallback)
    {
        if (code == 5) return "拒绝访问";
        if (code is 87 or 1168) return "进程不存在";
        try { return new Win32Exception(code).Message; } catch { return fallback; }
    }

    static IntPtr ToPtr(ulong addr) => (IntPtr)(long)addr;

    // ---------- 读取 ----------

    /// <summary>读最多 count 字节；允许部分读取（NtReadVirtualMemory 跨页失败时返回已读字节数）。</summary>
    public int ReadPartial(ulong addr, byte[] buffer, int count)
    {
        if (buffer == null || count <= 0 || count > buffer.Length) return 0;
        if (addr < MinAddress || addr > MaxAddress) return 0;
        if ((ulong)count - 1 > MaxAddress - addr) count = (int)Math.Min((ulong)count, MaxAddress - addr + 1);
        if (count <= 0) return 0;
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return 0;
            uint status = NtReadVirtualMemory(_handle, ToPtr(addr), buffer, (IntPtr)count, out var read);
            long n = read.ToInt64();
            if (n < 0) n = 0;
            if (n > count) n = count;
            return (int)n;
        }
    }

    /// <summary>严格读取 count 字节：必须 NTSTATUS 成功且字节数完整。</summary>
    public bool TryReadExact(ulong addr, byte[] buffer, int count)
    {
        if (buffer == null || count < 0 || count > buffer.Length) return false;
        if (count == 0) return true;
        if (addr < MinAddress || addr > MaxAddress) return false;
        if ((ulong)count - 1 > MaxAddress - addr) return false;
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return false;
            uint status = NtReadVirtualMemory(_handle, ToPtr(addr), buffer, (IntPtr)count, out var read);
            return status == 0 && read.ToInt64() == count;
        }
    }

    /// <summary>读一段字节（严格）；失败返回 null。</summary>
    public byte[]? ReadBytes(ulong addr, int count)
    {
        if (count <= 0 || count > 16 * 1024 * 1024) return null;
        var buf = new byte[count];
        return TryReadExact(addr, buf, count) ? buf : null;
    }

    /// <summary>Span 版本严格读。</summary>
    public bool TryRead(ulong addr, Span<byte> destination)
    {
        if (destination.Length == 0) return true;
        if (addr < MinAddress || addr > MaxAddress || (ulong)destination.Length - 1 > MaxAddress - addr) return false;
        var rented = ArrayPool<byte>.Shared.Rent(destination.Length);
        try
        {
            if (!TryReadExact(addr, rented, destination.Length)) return false;
            rented.AsSpan(0, destination.Length).CopyTo(destination);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    public bool TryReadU8(ulong addr, out byte value)
    {
        value = 0;
        if (addr < MinAddress || addr > MaxAddress) return false;
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return false;
            uint status = NtReadVirtualMemory(_handle, ToPtr(addr), _scratch1, (IntPtr)1, out var read);
            if (status != 0 || read.ToInt64() != 1) return false;
            value = _scratch1[0];
            return true;
        }
    }

    public bool TryReadU32(ulong addr, out uint value)
    {
        value = 0;
        if (addr < MinAddress || addr > MaxAddress || MaxAddress - addr < 3) return false;
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return false;
            uint status = NtReadVirtualMemory(_handle, ToPtr(addr), _scratch4, (IntPtr)4, out var read);
            if (status != 0 || read.ToInt64() != 4) return false;
            value = BitConverter.ToUInt32(_scratch4, 0);
            return true;
        }
    }

    public bool TryReadI32(ulong addr, out int value)
    {
        value = 0;
        if (addr < MinAddress || addr > MaxAddress || MaxAddress - addr < 3) return false;
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return false;
            uint status = NtReadVirtualMemory(_handle, ToPtr(addr), _scratch4, (IntPtr)4, out var read);
            if (status != 0 || read.ToInt64() != 4) return false;
            value = BitConverter.ToInt32(_scratch4, 0);
            return true;
        }
    }

    public bool TryReadU64(ulong addr, out ulong value)
    {
        value = 0;
        if (addr < MinAddress || addr > MaxAddress || MaxAddress - addr < 7) return false;
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return false;
            uint status = NtReadVirtualMemory(_handle, ToPtr(addr), _scratch8, (IntPtr)8, out var read);
            if (status != 0 || read.ToInt64() != 8) return false;
            value = BitConverter.ToUInt64(_scratch8, 0);
            return true;
        }
    }

    // ---------- 写入 ----------

    /// <summary>
    /// 写原始字节。顺序：NtWriteVirtualMemory → VirtualProtectEx(RW)+WriteProcessMemory → VirtualProtectEx(ERW)+WriteProcessMemory；
    /// 每次改保护都在 finally 里恢复旧值。失败按 VirtualQueryEx 分类并给出中文原因。
    /// </summary>
    public FFlagWriteResult WriteRaw(ulong addr, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return FFlagWriteResult.Success("empty");
        if (addr < MinAddress || addr > MaxAddress || (ulong)data.Length - 1 > MaxAddress - addr)
            return FFlagWriteResult.Fail(FFlagWriteFailure.InvalidAddress, "写入地址无效（超出允许范围）");
        var len = data.Length;
        var rented = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            data.CopyTo(rented.AsSpan(0, len));
            lock (_gate)
            {
                if (_handle == IntPtr.Zero)
                    return FFlagWriteResult.Fail(FFlagWriteFailure.ProcessExited, "进程句柄已关闭，未写入");
                if (!_canWrite)
                    return FFlagWriteResult.Fail(FFlagWriteFailure.AccessDenied, "进程为只读打开（缺少写入权限），无法实时写入");
                return WriteRawLocked(addr, rented, len);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    /// <summary>简化布尔接口；失败原因放 error。</summary>
    public bool TryWrite(ulong addr, ReadOnlySpan<byte> data, out string error)
    {
        var result = WriteRaw(addr, data);
        error = result.Message;
        return result.Ok;
    }

    FFlagWriteResult WriteRawLocked(ulong addr, byte[] buffer, int len)
    {
        var ptr = ToPtr(addr);
        uint ntStatus = NtWriteVirtualMemory(_handle, ptr, buffer, (IntPtr)len, out var written);
        if (ntStatus == 0 && written.ToInt64() == len)
            return FFlagWriteResult.Success("NtWriteVirtualMemory");

        uint winErr = 0;
        ReadOnlySpan<uint> protections = stackalloc uint[] { 0x04, 0x40 }; // PAGE_READWRITE / PAGE_EXECUTE_READWRITE
        foreach (var prot in protections)
        {
            if (!VirtualProtectEx(_handle, ptr, (IntPtr)len, prot, out var oldProtect))
            {
                winErr = (uint)Marshal.GetLastWin32Error();
                continue;
            }
            bool ok = false;
            IntPtr wrote = IntPtr.Zero;
            try
            {
                ok = WriteProcessMemory(_handle, ptr, buffer, (IntPtr)len, out wrote);
                if (!ok) winErr = (uint)Marshal.GetLastWin32Error();
            }
            finally
            {
                // 无论写入成功与否都恢复保护；恢复失败不覆盖已有结果。
                VirtualProtectEx(_handle, ptr, (IntPtr)len, oldProtect, out _);
            }
            if (ok && wrote.ToInt64() == len)
                return FFlagWriteResult.Success("VirtualProtectEx+WriteProcessMemory");
        }
        return ClassifyWriteFailure(addr, ntStatus, winErr);
    }

    FFlagWriteResult ClassifyWriteFailure(ulong addr, uint ntStatus, uint winErr)
    {
        var region = QueryRegionLocked(addr);
        if (region == null)
        {
            if (!IsProcessAliveLocked())
                return FFlagWriteResult.Fail(FFlagWriteFailure.ProcessExited, "目标进程已退出，未写入");
            return FFlagWriteResult.Fail(FFlagWriteFailure.Other,
                $"写入失败：地址 0x{addr:X} 未映射或无法查询（NTSTATUS 0x{ntStatus:X8}）");
        }
        var r = region.Value;
        if (r.State != MEM_COMMIT || (r.Protect & (PAGE_NOACCESS | PAGE_GUARD)) != 0)
            return FFlagWriteResult.Fail(FFlagWriteFailure.Uncommitted,
                $"写入失败：地址 0x{addr:X} 所在页面未提交或不可访问（State 0x{r.State:X}，Protect 0x{r.Protect:X}）");
        if ((r.Protect & WRITE_BITS) == 0)
        {
            string where = r.IsImage ? "只读镜像页（如 .rdata，通常受完整性/反作弊保护）"
                : r.IsPrivate ? "只读私有页"
                : r.IsMapped ? "只读映射页（可能被反作弊锁定）"
                : "只读页";
            return FFlagWriteResult.Fail(FFlagWriteFailure.ReadOnly, $"写入被拒绝：flag 位于{where}");
        }
        if (!IsProcessAliveLocked())
            return FFlagWriteResult.Fail(FFlagWriteFailure.ProcessExited, "目标进程已退出，未写入");
        string detail = winErr != 0 ? $"WinError {winErr}" : $"NTSTATUS 0x{ntStatus:X8}";
        return FFlagWriteResult.Fail(FFlagWriteFailure.Other,
            $"写入失败（{detail}，页面保护 0x{r.Protect:X}，类型 0x{r.Type:X}，可能被反作弊锁定）");
    }

    bool IsProcessAliveLocked()
    {
        try
        {
            using var p = Process.GetProcessById(Pid);
            return !p.HasExited;
        }
        catch { return false; }
    }

    // ---------- 区域查询 / 模块 ----------

    /// <summary>查询某个地址所在的内存区域；失败返回 null。</summary>
    public MemoryRegion? QueryRegion(ulong addr)
    {
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return null;
            return QueryRegionLocked(addr);
        }
    }

    MemoryRegion? QueryRegionLocked(ulong addr)
    {
        if (addr > MaxAddress) return null;
        IntPtr got = VirtualQueryEx(_handle, ToPtr(addr), out var mbi, (IntPtr)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>());
        if (got == IntPtr.Zero) return null;
        return new MemoryRegion(mbi.BaseAddress, mbi.RegionSize, mbi.State, mbi.Protect, mbi.Type, mbi.AllocationBase);
    }

    /// <summary>从 MIN_ADDR 到 MAX_ADDR 枚举所有区域（含空闲区域；调用方自行筛选 State/Protect）。</summary>
    public List<MemoryRegion> QueryRegions(CancellationToken ct = default)
    {
        var list = new List<MemoryRegion>(512);
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return list;
            ulong cursor = MinAddress;
            for (int i = 0; i < 1_000_000 && cursor <= MaxAddress; i++)
            {
                if ((i & 0x3F) == 0) ct.ThrowIfCancellationRequested();
                if (!QueryRegionLocked(cursor, out var r)) break;
                list.Add(r);
                ulong next = r.BaseAddress + r.Size;
                if (next <= cursor) next = cursor + 0x1000;
                cursor = next;
            }
        }
        return list;
    }

    bool QueryRegionLocked(ulong addr, out MemoryRegion region)
    {
        region = default;
        if (addr > MaxAddress) return false;
        IntPtr got = VirtualQueryEx(_handle, ToPtr(addr), out var mbi, (IntPtr)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>());
        if (got == IntPtr.Zero) return false;
        region = new MemoryRegion(mbi.BaseAddress, mbi.RegionSize, mbi.State, mbi.Protect, mbi.Type, mbi.AllocationBase);
        return true;
    }

    // ---------- 模块定位 ----------

    static bool TryResolveModule(int pid, IntPtr handle, out ulong baseAddr, out ulong size, out string error)
    {
        baseAddr = 0;
        size = 0;
        error = "";
        try
        {
            using var p = Process.GetProcessById(pid);
            try
            {
                var m = p.MainModule;
                if (m != null)
                {
                    var b = (ulong)m.BaseAddress.ToInt64();
                    var s = (ulong)m.ModuleMemorySize;
                    if (b != 0 && s != 0)
                    {
                        baseAddr = b;
                        size = s;
                        return true;
                    }
                }
            }
            catch { /* 受保护进程读不到 MainModule，走 Toolhelp/PEB */ }
        }
        catch { }

        if (TryToolhelpModule(pid, out baseAddr, out size) && baseAddr != 0 && size != 0) return true;
        if (TryPebImage(pid, handle, out baseAddr, out size) && baseAddr != 0)
        {
            if (size == 0) size = FallbackModuleSize;
            return true;
        }
        error = "无法定位 Roblox 主模块基址（MainModule / Toolhelp32 / PEB 均失败）";
        return false;
    }

    static bool TryToolhelpModule(int pid, out ulong baseAddr, out ulong size)
    {
        baseAddr = 0;
        size = 0;
        IntPtr snap = CreateToolhelp32Snapshot(0x00000008 | 0x00000010, (uint)pid);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return false;
        try
        {
            string wanted = "";
            try { using var p = Process.GetProcessById(pid); wanted = p.ProcessName + ".exe"; } catch { }
            var me = new MODULEENTRY32W { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32W>() };
            if (!Module32FirstW(snap, ref me)) return false;
            bool first = true;
            ulong firstBase = 0, firstSize = 0;
            do
            {
                var b = (ulong)me.modBaseAddr.ToInt64();
                var s = (ulong)me.modBaseSize;
                if (b == 0) continue;
                if (first) { first = false; firstBase = b; firstSize = s; }
                if (wanted.Length > 0 && string.Equals(me.szModule ?? "", wanted, StringComparison.OrdinalIgnoreCase))
                {
                    baseAddr = b;
                    size = s;
                    return true;
                }
            } while (Module32NextW(snap, ref me));
            if (firstBase != 0)
            {
                baseAddr = firstBase;
                size = firstSize;
                return true;
            }
            return false;
        }
        finally { CloseHandle(snap); }
    }

    static bool TryPebImage(int pid, IntPtr handle, out ulong baseAddr, out ulong size)
    {
        baseAddr = 0;
        size = 0;
        try
        {
            var pbi = new PROCESS_BASIC_INFORMATION();
            uint st = NtQueryInformationProcess(handle, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
            if (st != 0) return false;
            ulong peb = (ulong)pbi.PebBaseAddress.ToInt64();
            if (!IsValidAddress(peb)) return false;
            var buf = new byte[8];
            if (!ReadRawStatic(handle, peb + 0x10, buf, 8)) return false;
            baseAddr = BitConverter.ToUInt64(buf, 0);
            if (!IsValidAddress(baseAddr)) { baseAddr = 0; return false; }

            // 尝试从 PEB->Ldr 的 InMemoryOrderModuleList 读主模块 SizeOfImage；失败则让调用方用兜底大小。
            if (ReadRawStatic(handle, peb + 0x18, buf, 8)
                && BitConverter.ToUInt64(buf, 0) is { } ldr && IsValidAddress(ldr))
            {
                ulong link = 0;
                if (ReadRawStatic(handle, ldr + 0x20, buf, 8)) link = BitConverter.ToUInt64(buf, 0);
                for (int i = 0; i < 16 && IsValidAddress(link); i++)
                {
                    var tmp = new byte[8];
                    if (!ReadRawStatic(handle, link + 0x20, tmp, 8)) break; // DllBase
                    ulong dllBase = BitConverter.ToUInt64(tmp, 0);
                    if (!ReadRawStatic(handle, link + 0x30, tmp, 8)) break; // SizeOfImage
                    uint imageSize = BitConverter.ToUInt32(tmp, 0);
                    if (dllBase == baseAddr && imageSize >= 0x10000 && imageSize <= 0x80000000u)
                    {
                        size = imageSize;
                        break;
                    }
                    ulong next = 0;
                    if (ReadRawStatic(handle, link, tmp, 8)) next = BitConverter.ToUInt64(tmp, 0);
                    if (next == link) break;
                    link = next;
                }
            }
            if (size == 0) size = FallbackModuleSize;
            return true;
        }
        catch { return false; }
    }

    static bool ReadRawStatic(IntPtr handle, ulong addr, byte[] buffer, int count)
    {
        if (addr < MinAddress || addr > MaxAddress || (ulong)count - 1 > MaxAddress - addr) return false;
        uint st = NtReadVirtualMemory(handle, ToPtr(addr), buffer, (IntPtr)count, out var n);
        return st == 0 && n.ToInt64() == count;
    }

    // ---------- 生命周期 ----------

    /// <summary>关闭句柄（幂等、线程安全）；此后所有读写立即失败而不会抛异常。</summary>
    public void Dispose()
    {
        IntPtr h;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            h = _handle;
            _handle = IntPtr.Zero;
        }
        if (h != IntPtr.Zero)
        {
            try { CloseHandle(h); } catch { /* 退出时忽略 */ }
        }
    }

    // ---------- P/Invoke ----------

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORY_BASIC_INFORMATION
    {
        public ulong BaseAddress;
        public ulong AllocationBase;
        public uint AllocationProtect;
        public uint PartitionId;
        public ulong RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MODULEENTRY32W
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? szExePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, IntPtr dwLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualProtectEx(IntPtr hProcess, IntPtr lpAddress, IntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, IntPtr nSize, out IntPtr lpNumberOfBytesWritten);

    [DllImport("ntdll.dll")]
    static extern uint NtReadVirtualMemory(IntPtr ProcessHandle, IntPtr BaseAddress, [Out] byte[] Buffer, IntPtr NumberOfBytesToRead, out IntPtr NumberOfBytesRead);

    [DllImport("ntdll.dll")]
    static extern uint NtWriteVirtualMemory(IntPtr ProcessHandle, IntPtr BaseAddress, byte[] Buffer, IntPtr NumberOfBytesToWrite, out IntPtr NumberOfBytesWritten);

    [DllImport("ntdll.dll")]
    static extern uint NtQueryInformationProcess(IntPtr ProcessHandle, int ProcessInformationClass, ref PROCESS_BASIC_INFORMATION ProcessInformation, int ProcessInformationLength, out int ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);
}
