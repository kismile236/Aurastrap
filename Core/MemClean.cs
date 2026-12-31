// 清理方法移植自 MemoryCleaner（https://github.com/Y-ASLant/MemoryCleaner），MIT 许可，Copyright (c) 2026 ASLant。
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
namespace Podstrap.Core;

/// <summary>清理内存的四个步骤，和 MemoryCleaner 默认勾选的一样，都不写硬盘。要管理员权限。</summary>
public static class MemClean
{
    [StructLayout(LayoutKind.Sequential)] struct MemoryStatusEx { public uint Length, Load; public ulong Total, Available, TotalPage, AvailPage, TotalVirtual, AvailVirtual, Extended; }
    [StructLayout(LayoutKind.Sequential)] public struct FileCacheInfo { public nint Current, Peak; public uint Faults, Pad; public nint Min, Max, CurrentPages, PeakPages; public uint Transition, Flags; }
    [StructLayout(LayoutKind.Sequential)] public struct CombineInfo { public nint Handle, Combined; public uint Flags; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct TokenPrivilege { public uint Count; public long Luid; public uint Attributes; }

    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx s);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetSystemFileCacheSize(nint min, nint max, uint flags);
    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);
    [DllImport("ntdll.dll")] static extern int NtSetSystemInformation(int cls, ref int info, int len);
    [DllImport("ntdll.dll")] static extern int NtSetSystemInformation(int cls, ref FileCacheInfo info, int len);
    [DllImport("ntdll.dll")] static extern int NtSetSystemInformation(int cls, ref CombineInfo info, int len);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(nint p, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool LookupPrivilegeValue(string? sys, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(nint token, bool off, ref TokenPrivilege p, int len, nint old, nint oldLen);

    /// <summary>内存占用百分比，和还剩多少字节。</summary>
    public static (int percent, long free) Status()
    {
        var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref s) ? ((int)s.Load, (long)s.Available) : (0, 0);
    }

    static bool Enable(string privilege)
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x28, out var t)) return false;
        try
        {
            if (!LookupPrivilegeValue(null, privilege, out var luid)) return false;
            var p = new TokenPrivilege { Count = 1, Luid = luid, Attributes = 2 };
            return AdjustTokenPrivileges(t, false, ref p, 0, 0, 0) && Marshal.GetLastWin32Error() == 0; // 没有这个权限时也返回 true，要看错误码
        }
        finally { CloseHandle(t); }
    }
    static bool List(int command) => Enable("SeProfileSingleProcessPrivilege") && NtSetSystemInformation(80, ref command, 4) == 0;
    static bool FileCache()
    {
        if (!Enable("SeIncreaseQuotaPrivilege")) return false;
        var i = new FileCacheInfo { Min = -1, Max = -1 };
        return NtSetSystemInformation(21, ref i, Marshal.SizeOf<FileCacheInfo>()) == 0 && SetSystemFileCacheSize(-1, -1, 0);
    }
    static bool Combine()
    {
        var i = new CombineInfo();
        return Enable("SeProfileSingleProcessPrivilege") && NtSetSystemInformation(130, ref i, Marshal.SizeOf<CombineInfo>()) == 0;
    }

    /// <summary>依次清理：工作集、系统文件缓存、待机列表、合并页面。返回成功了几步。</summary>
    public static int Run() => new Func<bool>[] { () => List(2), FileCache, () => List(4), Combine }.Count(f => f());
}

/// <summary>什么时候自动清理。规则和 MemoryCleaner 一样：连续两次（隔 5 秒）超过才清；清完至少隔 10 分钟；清了没用就隔更久。</summary>
public class CleanSchedule
{
    public const int EverySeconds = 5;
    static readonly int[] Cooldown = { 10, 10, 20, 40, 60 }, Retry = { 30, 60, 120, 300, 600 };
    DateTime lastHigh, notBefore;
    int high, useless, failed;

    public bool Due(DateTime now, int percent, int limit)
    {
        if (percent < limit) { high = 0; return false; }
        if (high > 0 && (now - lastHigh).TotalSeconds >= EverySeconds * 2 + 2) high = 0; // 中间断过，重新数
        lastHigh = now;
        if (++high < 2 || now < notBefore) return false;
        high = 0;
        return true;
    }
    public void Done(DateTime now, bool ok, int before, int after, long gain)
    {
        high = 0;
        if (!ok) { notBefore = now.AddSeconds(Retry[Math.Min(failed++, Retry.Length - 1)]); return; }
        failed = 0;
        useless = after < before || gain >= 64L << 20 ? 0 : useless + 1;
        notBefore = now.AddMinutes(Cooldown[Math.Min(useless, Cooldown.Length - 1)]);
    }
}

/// <summary>
/// 有管理员权限的小进程，只做清理这一件事。极光自己不能用管理员运行，不然它打开的 Roblox 也会变成管理员。
/// 两边用几个系统事件说话，小进程不接收别的内容；极光关了它就跟着退出。
/// </summary>
public sealed class CleanHelper : IDisposable
{
    public const string Arg = "--clean-memory";
    readonly string name = "Podstrap-clean-" + Guid.NewGuid().ToString("N");
    readonly EventWaitHandle go, ok, bad, quit, ready;
    Process? process;

    public CleanHelper()
    {
        EventWaitHandle New(string k) => new(false, EventResetMode.AutoReset, @"Local\" + name + k);
        (go, ok, bad, quit, ready) = (New("-go"), New("-ok"), New("-bad"), New("-quit"), New("-ready"));
    }
    public string Name => name;
    public bool Running { get { try { return process is { HasExited: false }; } catch { return false; } } }

    /// <summary>弹出 Windows 的管理员确认。用户点“否”返回 false。会等用户点，别在界面线程调用。</summary>
    public bool Start()
    {
        if (Running) return true;
        try
        {
            process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{Arg} {name} {Environment.ProcessId}") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            return process != null && ready.WaitOne(15000);
        }
        catch (Win32Exception) { return false; }
    }

    /// <summary>清理一次。会等它做完，别在界面线程调用。</summary>
    public bool Clean(int timeoutMs = 60000)
    {
        ok.Reset(); bad.Reset();
        go.Set();
        return WaitHandle.WaitAny(new WaitHandle[] { ok, bad }, timeoutMs) == 0;
    }
    bool disposed;
    public void Dispose() { if (disposed) return; disposed = true; quit.Set(); foreach (var h in new[] { go, ok, bad, quit, ready }) h.Dispose(); process?.Dispose(); }

    /// <summary>小进程里跑的部分。</summary>
    public static void Serve(string name, int parent, Func<int> clean)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^Podstrap-clean-[0-9a-f]{32}$")) return;
        EventWaitHandle Open(string k) => EventWaitHandle.OpenExisting(@"Local\" + name + k);
        using EventWaitHandle go = Open("-go"), ok = Open("-ok"), bad = Open("-bad"), quit = Open("-quit"), ready = Open("-ready");
        using var p = Process.GetProcessById(parent);
        using var gone = new ManualResetEvent(false) { SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(p.Handle, false) };
        ready.Set();
        while (WaitHandle.WaitAny(new WaitHandle[] { quit, gone, go }) == 2)
            if (clean() > 0) ok.Set(); else bad.Set();
    }
}
