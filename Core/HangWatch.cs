using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
namespace Podstrap.Core;

/// <summary>
/// 盯着一个窗口，“未响应”时记下它卡了多久、是在忙还是在等、在等哪个程序。
/// 只记程序名和时间，不看窗口内容、按键和账号。
/// </summary>
public static class HangWatch
{
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint f, uint ms, out IntPtr r);
    /// <summary>发一条空消息，1.5 秒没人理就算卡住。空消息对窗口没有任何影响。</summary>
    static bool Hung(IntPtr h) => SendMessageTimeout(h, 0, IntPtr.Zero, IntPtr.Zero, 0, 1500, out _) == IntPtr.Zero && Marshal.GetLastPInvokeError() != 1400;
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern IntPtr OpenThreadWaitChainSession(uint flags, IntPtr cb);
    [DllImport("advapi32.dll")] static extern void CloseThreadWaitChainSession(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetThreadWaitChain(IntPtr s, IntPtr ctx, uint flags, uint tid, ref int count, IntPtr nodes, out bool cycle);

    public static string LogFile => Path.Combine(Paths.Root, "hang-log.txt");
    const int NodeSize = 280; // WAITCHAIN_NODE_INFO：类型 4 + 状态 4 + 联合体 272
    static readonly string[] Types = { "?", "临界区", "窗口消息", "互斥体", "跨进程调用", "COM", "等线程", "等进程", "线程", "COM激活", "未知", "套接字", "SMB" };

    public static string WaitChain(uint tid)
    {
        var s = OpenThreadWaitChainSession(0, IntPtr.Zero);
        if (s == IntPtr.Zero) return "查不到";
        var buf = Marshal.AllocHGlobal(NodeSize * 16);
        try
        {
            int n = 16;
            if (!GetThreadWaitChain(s, IntPtr.Zero, 7, tid, ref n, buf, out var cycle)) return "查不到";
            var parts = new List<string>();
            for (int i = 0; i < Math.Min(n, 16); i++)
            {
                var p = buf + i * NodeSize;
                int type = Marshal.ReadInt32(p);
                var name = type >= 0 && type < Types.Length ? Types[type] : "?";
                if (type == 8) // 线程节点：状态后面依次是进程号、线程号
                {
                    int pid = Marshal.ReadInt32(p, 8);
                    string pn; try { using var pr = Process.GetProcessById(pid); pn = pr.ProcessName; } catch { pn = "?"; }
                    parts.Add($"{pn}({pid})");
                }
                else parts.Add(name);
            }
            return string.Join(" → ", parts) + (cycle ? "（互相等，死锁）" : "");
        }
        finally { Marshal.FreeHGlobal(buf); CloseThreadWaitChainSession(s); }
    }

    /// <summary>一直盯到进程结束或取消。stage 说明当前进行到哪一步。</summary>
    public static Task Run(int pid, Func<string> stage, CancellationToken ct) => Task.Run(async () =>
    {
        var hungAt = DateTime.MinValue;
        TimeSpan cpu0 = default;
        var chains = new List<string>();
        try
        {
            using var p = Process.GetProcessById(pid);
            while (!ct.IsCancellationRequested && !p.HasExited)
            {
                p.Refresh();
                var h = p.MainWindowHandle;
                bool hung = h != IntPtr.Zero && Hung(h);
                if (hung)
                {
                    if (hungAt == DateTime.MinValue) { hungAt = DateTime.Now.AddSeconds(-1.5); cpu0 = p.TotalProcessorTime; chains.Clear(); }
                    if (chains.Count < 6) { var c = WaitChain(GetWindowThreadProcessId(h, out _)); if (!chains.Contains(c)) chains.Add(c); }
                }
                else if (hungAt != DateTime.MinValue) { Save(); hungAt = DateTime.MinValue; }
                await Task.Delay(500, ct);
            }
        }
        catch { }
        if (hungAt != DateTime.MinValue) Save();

        void Save()
        {
            try
            {
                var sec = (DateTime.Now - hungAt).TotalSeconds;
                double busy = 0;
                try { using var p = Process.GetProcessById(pid); busy = (p.TotalProcessorTime - cpu0).TotalSeconds / Math.Max(0.1, sec); } catch { }
                Directory.CreateDirectory(Paths.Root);
                File.AppendAllText(LogFile, $"{hungAt:yyyy-MM-dd HH:mm:ss} 未响应约 {sec:F0} 秒  阶段：{stage()}  占用 {busy:F1} 个处理器核心  等待：{string.Join(" ； ", chains)}\r\n", Encoding.UTF8);
            }
            catch { }
        }
    });
}
