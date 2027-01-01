using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

internal sealed class U9SyncExecution(IU9SyncAttemptStore store, TimeProvider clock, U9SyncDispatch dispatch,
    ILogger<U9SyncExecution> logger, U9ScheduledSyncRuns locks)
{
    public async Task<U9SyncDue?> NextAsync(U9SyncJob job, U9SyncTimingPolicy policy, DateTimeOffset? legacyLast,
        Func<DateTimeOffset?, DateTimeOffset?> regular, CancellationToken ct)
    {
        var last = (await store.ListAsync(job, 1, ct, automaticOnly: true)).FirstOrDefault();
        if (last?.Status == "Running")
        {
            var kind = job.Name switch
            {
                "materials" => U9ScheduledSyncKind.Materials,
                "inventory" => U9ScheduledSyncKind.Inventory,
                "procurement" => U9ScheduledSyncKind.Procurement,
                "purchase-cost" => U9ScheduledSyncKind.PurchaseCosts,
                "purchase-analysis" => U9ScheduledSyncKind.PurchaseAnalysis,
                _ => throw new ArgumentOutOfRangeException(nameof(job))
            };
            if (!await locks.WithRunAsync(kind, null, ct,
                    kind == U9ScheduledSyncKind.PurchaseAnalysis ? job.Company : null)) return null;
            last = (await store.ListAsync(job, 1, ct, automaticOnly: true)).FirstOrDefault();
            if (last?.Status == "Running") return null;
        }
        return U9SyncDue.Plan(last, legacyLast, clock.GetUtcNow(), policy, regular);
    }

    // Called within the existing database execution lock. The initial check prevents two workers
    // from executing the same scheduled attempt after one has already released that lock.
    public async Task RunAsync(U9SyncJob job, U9SyncTimingPolicy policy, U9SyncDue? due,
        Func<CancellationToken, Task<bool>> execute, CancellationToken ct)
    {
        if (due is not null)
        {
            if (policy.Schedule.Mode == "Manual") return;
            var last = (await store.ListAsync(job, 1, ct, automaticOnly: true)).FirstOrDefault();
            if (last?.Id != due.PriorAttemptId) return;
        }
        using var lease = due is null ? null : dispatch.TryEnter(policy.StaggerMinutes);
        if (due is not null && lease is null) return;
        var now = clock.GetUtcNow();
        var run = new U9SyncAttempt(Guid.NewGuid(), job, now, null, "Running", due is not null,
            due?.RetryNumber ?? 0, due?.ScheduledAt ?? now, null, []);
        await store.StartAsync(run, ct);
        using var trace = new U9SyncTrace(policy);
        using var progressStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = SaveProgressAsync(run.Id, trace, policy.ProgressSeconds, progressStop.Token);
        var status = "Failed";
        string? error = null;
        try
        {
            if (await execute(ct)) status = "Succeeded";
            else error = "本轮未完成，请查看此同步任务的详细记录。";
        }
        catch (OperationCanceledException)
        {
            status = "Interrupted";
            error = "本轮已中断或超时。";
            throw;
        }
        catch
        {
            error = "本轮同步失败，请核对本页状态及服务日志。";
            throw;
        }
        finally
        {
            await progressStop.CancelAsync();
            await progress;
            if (trace.Committed) { status = "Succeeded"; error = null; }
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(policy.StatusWriteSeconds));
                await store.CompleteAsync(run with { FinishedAt = clock.GetUtcNow(), Status = status,
                    Error = error, Stages = trace.Snapshot() }, timeout.Token);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "无法保存 U9C 同步 {Job}/{Run} 的最终记录。", job.Name, run.Id);
            }
        }
    }

    private async Task SaveProgressAsync(Guid id, U9SyncTrace trace, int seconds, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await store.ProgressAsync(id, trace.Snapshot(), ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { logger.LogWarning(ex, "无法保存 U9C 同步 {Run} 的阶段进度。", id); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
