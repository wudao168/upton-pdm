using System.Collections.Concurrent;
using System.Text.Json;
using Upton.Pdm.Domain;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public static class PreviewAgentPool
{
    private static readonly ConcurrentDictionary<string, string> Active = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Cooling = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, long> LastUse = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<Guid, string> Waiting = new();
    private static TaskCompletionSource available = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static long sequence;
    public static bool IsCooling(string url) => Cooling.TryGetValue(url.TrimEnd('/'), out var until) && until > DateTimeOffset.UtcNow;
    internal static void ReportFault(string url, int seconds = 120) =>
        Cooling[url.TrimEnd('/')] = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(seconds, 1, 600));

    public static object Snapshot() => new { executing = Active.Select(pair => new { server = pair.Key, task = pair.Value }).ToArray(), queued = Waiting.Values.ToArray() };

    public static async Task<Lease> AcquireAsync(PreviewConversionSettings settings, string task,
        HttpClient client, CancellationToken cancellationToken, bool waitForServer = true, IReadOnlySet<string>? excluded = null)
    {
        var servers = settings.GetConfiguredServers().Where(s => !s.Disabled)
            .Select(s => s with { AgentUrl = s.AgentUrl.Trim().TrimEnd('/') })
            .DistinctBy(s => s.AgentUrl, StringComparer.OrdinalIgnoreCase).ToArray();
        if (servers.Length == 0) throw new PreviewServerUnavailableException("暂时没有已启用的远程转图服务器，等待启用后重试。");
        var requestId = Guid.NewGuid();
        Waiting[requestId] = task;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var signal = Volatile.Read(ref available).Task;
                // 空闲最长者优先。只有健康查询阻塞时才并行探测第二台，绝不并发发送图纸。
                var candidates = servers.Where(s => excluded?.Contains(s.AgentUrl) != true && !IsCooling(s.AgentUrl))
                    .OrderBy(s => LastUse.GetValueOrDefault(s.AgentUrl)).ToArray();
                using var probes = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var pending = new List<Task<Lease?>>(2);
                var index = 0;
                try
                {
                    while (index < candidates.Length || pending.Count > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (index < candidates.Length && pending.Count < 2)
                        {
                            var server = candidates[index++];
                            if (!Active.TryAdd(server.AgentUrl, task)) continue;
                            pending.Add(ProbeAsync(server, settings, client, probes.Token));
                        }
                        if (pending.Count == 1 && !pending[0].IsCompleted && index < candidates.Length &&
                            await Task.WhenAny(pending[0], Task.Delay(100, probes.Token)) != pending[0]) continue;
                        var done = await Task.WhenAny(pending);
                        pending.Remove(done);
                        if (await done is not { } lease) continue;
                        if (cancellationToken.IsCancellationRequested) { lease.Dispose(); cancellationToken.ThrowIfCancellationRequested(); }
                        LastUse[lease.Settings.AgentUrl] = Interlocked.Increment(ref sequence);
                        return lease;
                    }
                }
                finally
                {
                    probes.Cancel();
                    foreach (var other in pending) (await other)?.Dispose();
                }
                if (!waitForServer) throw new PreviewServerUnavailableException("转图服务器离线、忙碌或转换程序尚未就绪，等待恢复后自动重试。");
                try { await signal.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
                catch (TimeoutException) { }
            }
        }
        finally { Waiting.TryRemove(requestId, out _); }
    }

    private static async Task<Lease?> ProbeAsync(PreviewAgentServer server, PreviewConversionSettings settings, HttpClient client, CancellationToken ct)
    {
        var url = server.AgentUrl;
        var leased = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await client.GetAsync($"{url}/health", timeout.Token);
            response.EnsureSuccessStatusCode();
            using var health = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = health.RootElement;
            bool Flag(string key, bool fallback = false) => root.TryGetProperty(key, out var f) ? f.ValueKind == JsonValueKind.True : fallback;
            if (!Flag("workerExists") || !Flag("accepting", true) || Flag("busy") || Flag("processing")
                || root.TryGetProperty("queued", out var q) && q.TryGetInt32(out var count) && count > 0) return null;
            string? Field(string key) => root.TryGetProperty(key, out var value) ? value.GetString() : null;
            if (!string.IsNullOrEmpty(server.AgentId) &&
                !string.Equals(server.AgentId, Field("agentId"), StringComparison.OrdinalIgnoreCase)) return null;
            var lease = new Lease(server.Name, url, settings with { AgentUrl = url, AgentToken = server.AgentToken, TimeoutMinutes = server.TimeoutMinutes })
            {
                AgentId = Field("agentId"), Machine = Field("machine"), WorkerVersion = Field("workerVersion")
            };
            leased = true;
            return lease;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or IOException)
        {
            if (!ct.IsCancellationRequested && settings.GetConfiguredServers().Count > 1) ReportFault(url, 15);
            return null;
        }
        finally { if (!leased) Active.TryRemove(url, out _); }
    }

    public sealed class Lease(string name, string url, PreviewConversionSettings settings) : IDisposable
    {
        public string Name { get; } = name;
        public PreviewConversionSettings Settings { get; } = settings;
        public string? AgentId { get; init; }
        public string? Machine { get; init; }
        public string? WorkerVersion { get; init; }
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            Active.TryRemove(url, out _);
            Interlocked.Exchange(ref available, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }
}
