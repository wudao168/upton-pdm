using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Upton.Pdm.Protocol;

namespace Upton.Pdm.PreviewAgent;

internal static partial class Program
{
    private static string AgentId;
    internal static string HostId => AgentId;
    private static volatile bool Updating;
    private static DateTime LastFinished = DateTime.UtcNow;

    internal static string LoadAgentId(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "agent-id");
        if (!File.Exists(path))
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, Guid.NewGuid().ToString("N"));
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { File.Delete(temporary); }
        }
        if (!Guid.TryParseExact(File.ReadAllText(path), "N", out var id) || id == Guid.Empty)
            throw new InvalidDataException("主机标识损坏，请从原机备份恢复。");
        return id.ToString("N");
    }

    private static long workerProgress;
    private static void MarkWorkerProgress() => Interlocked.Exchange(ref workerProgress, Stopwatch.GetTimestamp());

    internal static PreviewHostMetrics LocalMetrics()
    {
        var options = Options;
        var available = ReadSpace(options, out var free);
        return HostMetrics(options, available, free);
    }

    private static PreviewHostMetrics HostMetrics(AgentOptions options, bool available, long? free)
    {
        var stats = Journal.Statistics();
        stats.FreeMb = free;
        stats.DiskBlocked = !available;
        stats.DiskLow = available && free < options.WarningFreeSpaceMb;
        var start = Interlocked.Read(ref workerProgress);
        stats.Stalled = start > 0 && (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency >= Math.Max(1, options.StallWarningMinutes) * 60d;
        return stats;
    }

    private static bool SpaceAvailable(AgentOptions options) => ReadSpace(options, out _);

    private static bool ReadSpace(AgentOptions options, out long? free)
    {
        free = null;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(options.WorkRoot));
            if (root.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            free = new DriveInfo(root).AvailableFreeSpace / 1048576L;
            return free >= Math.Max(0, options.MinimumFreeSpaceMb);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { return false; }
    }

    private static string Receipt(AgentOptions options, Guid id) =>
        Path.Combine(options.WorkRoot, "receipts", id.ToString("N") + ".zip");

    internal static string RetainResult(AgentOptions options, Guid id, string source)
    {
        if (string.IsNullOrWhiteSpace(options.Token)) return source;
        var target = Receipt(options, id);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Move(source, target);
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
            Interlocked.Add(ref cacheGrowth, new FileInfo(target).Length);
            return target;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            Journal?.Diagnostic(ex.ToString());
            return File.Exists(source) ? source : target;
        }
    }

    internal static async Task<bool> ReplayAsync(Stream destination, AgentOptions options, Guid id)
    {
        var path = Receipt(options, id);
        if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddMinutes(-Math.Max(1, options.ResultRetentionMinutes))) return false;
        using var file = File.OpenRead(path);
        await AgentHttpRequest.WriteResponseAsync(destination, 200, "application/zip", file.Length, file, options.TransferIdleSeconds);
        return true;
    }

    internal static string ActiveJob;
    internal static volatile CacheReport LastCache;
    private static volatile bool inspectingCache;
    private static long cacheGrowth;

    internal static CacheReport InspectCache(AgentOptions options, bool clean, bool automatic = false)
    {
        lock (RuntimeGate)
        {
            if (ExitRequested || Updating || inspectingCache || Volatile.Read(ref checking) != 0 ||
                options != Options || SettingsPending) return null;
            inspectingCache = true;
        }
        try
        {
            var growth = Interlocked.Read(ref cacheGrowth);
            ReadSpace(options, out var free);
            var cache = new AgentCache(options, AgentId, Path.GetDirectoryName(typeof(Program).Assembly.Location), clean,
                DateTime.UtcNow, Journal.Diagnostic);
            var result = cache.Run(Journal, free);
            result.LastAutomatic = automatic ? DateTime.UtcNow : LastCache?.LastAutomatic ?? default;
            if (clean && (!automatic || result.Removed > 0 || result.Pressure != (LastCache?.Pressure ?? false)))
                Journal.Log(result.Pressure ? "提醒" : "信息", (automatic ? "自动" : "手动") +
                    "清理缓存，释放 " + CacheReport.Size(result.Released) + "，跳过 " + result.Skipped +
                    " 项，保留 " + CacheReport.Size(result.Total) + (result.Pressure ? "，请核对工作盘空间和保留期限。" : "。"));
            Interlocked.Add(ref cacheGrowth, -growth);
            LastCache = result;
            return result;
        }
        finally { inspectingCache = false; }
    }

    internal static bool CleanupDue(AgentOptions options, DateTime next, DateTime earliest, DateTime now, long? free)
    {
        if (now >= next) return true;
        if (now < earliest) return false;
        return free < options.CleanupFreeSpaceMb ||
            (LastCache?.Total ?? 0) + Interlocked.Read(ref cacheGrowth) >= options.CacheLimitGb * 1073741824L;
    }

    private static bool ShouldRecycle(AgentOptions options)
    {
        if (!Worker.IsRunning) return false;
        if (DateTime.UtcNow - LastFinished >= TimeSpan.FromMinutes(Math.Max(1, options.WorkerIdleMinutes))) return true;
        if (Worker.SolidWorksPid <= 0) return false;
        try
        {
            using var cad = Process.GetProcessById(Worker.SolidWorksPid);
            return cad.HasExited || cad.PrivateMemorySize64 >= Math.Max(512, options.MaxWorkerMemoryMb) * 1048576L;
        }
        catch (ArgumentException) { return true; }
    }

    private static async Task MaintainAsync()
    {
        var cleanup = DateTime.UtcNow;
        var earliest = cleanup;
        var update = DateTime.UtcNow.AddSeconds(30);
        var observed = Options;
        while (!ExitRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
            try
            {
                if (ExitRequested || Updating) continue;
                var options = Options;
                lock (RuntimeGate)
                {
                    if (server == null && !ExitRequested && !SettingsPending) StartServer(Options);
                }
                var now = DateTime.UtcNow;
                if (observed != options) cleanup = earliest = now;
                if (now >= earliest)
                {
                    ReadSpace(options, out var free);
                    if (CleanupDue(options, cleanup, earliest, now, free) && InspectCache(options, true, true) != null)
                    {
                        cleanup = DateTime.UtcNow.AddMinutes(options.CleanupMinutes);
                        earliest = DateTime.UtcNow.AddMinutes(1);
                    }
                }
                if (ShouldRecycle(options) && await ConversionGate.WaitAsync(0))
                {
                    try
                    {
                        if (ShouldRecycle(options))
                        {
                            Worker.Close();
                            Journal.Log("信息", "已在空闲时释放专用转换会话，下次接单时自动创建。");
                        }
                    }
                    finally { ConversionGate.Release(); }
                }
                if (observed != options)
                {
                    observed = options;
                    update = DateTime.UtcNow.AddSeconds(10);
                }
                if (update <= DateTime.UtcNow && SupportsUpdates(options) && !Busy && !Paused && !SettingsPending)
                {
                    update = DateTime.UtcNow.AddMinutes(Math.Max(1, Math.Min(1440, options.UpdateCheckMinutes)));
                    _ = Task.Run(() => CheckForUpdateAsync(options));
                }
            }
            catch (Exception error) { Journal.Diagnostic(error.ToString()); }
        }
    }
}
