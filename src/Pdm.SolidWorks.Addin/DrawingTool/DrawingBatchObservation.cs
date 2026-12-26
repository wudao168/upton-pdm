using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Upton.Pdm.SolidWorks.Drawing;

// 整批共用。后台只采样 Windows 窗口归属和计数器，不触碰 COM、输入或窗口状态。
internal sealed class DrawingBatchObservation : IDisposable
{
    private const int ForegroundIntervalMs = 250;
    private const int ResourceIntervalMs = 10000;
    [ThreadStatic] private static DrawingBatchObservation current;
    private readonly IntPtr frame, progress;
    private readonly uint processId;
    private readonly Timer timer;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly object gate = new();
    private volatile string stage = "批次准备", operation;
    private volatile bool disposed;
    private string lastWindow;
    private IntPtr lastHandle;
    private int sampling;
    private long nextSample, lastTime, lastProcess, lastTotal, lastIdle;
    private bool hasBaseline;

    internal DrawingBatchObservation(IntPtr frame, IntPtr progress)
    {
        this.frame = frame;
        this.progress = progress;
        processId = GetCurrentProcessId();
        Observe();
        timer = new Timer(Sample, null, 0, ForegroundIntervalMs);
    }

    internal void SetStage(int number, string name)
    {
        Observe();
        stage = "第 " + number + " 件 · " + name;
    }

    // 只在同步 RunOnHost 回调中绑定，离开 STA 前归还，不跨 await 传递。
    internal IDisposable Bind()
    {
        var previous = current;
        current = this;
        return new Restore(() => { Observe(); current = previous; });
    }

    internal static IDisposable During(string name)
    {
        var batch = current;
        if (batch == null) return null;
        batch.Observe();
        var previous = batch.operation;
        batch.operation = name;
        return new Restore(() => { batch.Observe(); batch.operation = previous; });
    }

    internal static IDisposable Measure(string name)
    {
        var trace = During(name);
        var started = Stopwatch.StartNew();
        return new Restore(() =>
        {
            var ms = started.ElapsedMilliseconds;
            trace?.Dispose();
            PluginDiagnosticLog.Record("工程图阶段细分", name + " " + ms + " 毫秒");
        });
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private string Context => stage + (operation is string detail ? " · " + detail : "");

    private void Observe()
    {
        try
        {
            string message;
            lock (gate)
            {
                if (disposed) return;
                var handle = GetForegroundWindow();
                if (lastWindow != null && lastHandle == handle) return;
                var name = Classify(handle);
                lastHandle = handle;
                if (name == lastWindow) return;
                message = Context + " · " + (lastWindow ?? "开始") + " → " + name;
                lastWindow = name;
            }
            PluginDiagnosticLog.Record("工程图前台变化", message);
        }
        catch (Exception) { /* 采样失败不得改变放置或保存结果。 */ }
    }

    private string Classify(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return "切换中";
        if (handle == frame) return "CAD 主窗口";
        if (handle == progress) return "出图进度窗";
        GetWindowThreadProcessId(handle, out var owner);
        if (owner != processId) return "其他程序";
        var type = new StringBuilder(128);
        GetClassName(handle, type, type.Capacity);
        return type.ToString() == "#32770" ? "CAD 原生对话框" :
            GetWindow(handle, 4 /* GW_OWNER */) != IntPtr.Zero ? "CAD 附属窗口" : "CAD 其他窗口";
    }

    private void Sample(object state)
    {
        if (disposed || Interlocked.Exchange(ref sampling, 1) != 0) return;
        try
        {
            Observe();
            var now = elapsed.ElapsedMilliseconds;
            if (now < nextSample || disposed) return;
            nextSample = now + ResourceIntervalMs;
            if (!GetSystemTimes(out var idle, out var kernel, out var user)) return;
            var total = kernel + user; // kernel 已含空闲时间
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime.Ticks;
            if (hasBaseline && now > lastTime && total > lastTotal)
            {
                var systemPercent = 100.0 * (1 - (double)(idle - lastIdle) / (total - lastTotal));
                var cadPercent = 100.0 * (cpu - lastProcess) / TimeSpan.TicksPerMillisecond /
                    (now - lastTime) / Environment.ProcessorCount;
                const int mib = 1024 * 1024;
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
                var available = GlobalMemoryStatusEx(ref memory) ? " · 系统可用 " + memory.AvailablePhysical / mib + " MiB" : "";
                var report = $"{Context} · 间隔 {now-lastTime} 毫秒 · 整机 CPU {systemPercent:F1}% · " +
                    $"SOLIDWORKS CPU {cadPercent:F1}% · 工作集 {process.WorkingSet64/mib} MiB · " +
                    $"专用内存 {process.PrivateMemorySize64/mib} MiB · 句柄 {process.HandleCount}" + available;
                if (!disposed) PluginDiagnosticLog.Record("工程图负载", report);
            }
            hasBaseline = true;
            lastTime = now;
            lastTotal = total;
            lastIdle = idle;
            lastProcess = cpu;
        }
        catch (Exception) { hasBaseline = false; }
        finally { Volatile.Write(ref sampling, 0); }
    }

    public void Dispose()
    {
        Observe();
        disposed = true;
        timer.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Physical, AvailablePhysical, PageFile, AvailablePageFile, Virtual, AvailableVirtual, Extended;
    }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint process);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr handle, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder text, int size);
}
