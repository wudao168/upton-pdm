using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class U9ProcurementSyncCoordinator(
    IServiceScopeFactory scopeFactory,
    ILogger<U9ProcurementSyncCoordinator> logger,
    IHostApplicationLifetime applicationLifetime,
    U9ScheduledSyncRuns runs)
{
    private readonly object gate = new();
    private Task? activeRun;
    private volatile U9ProcurementTimings? latest;

    public U9ProcurementProgress? Progress(Guid runId) => latest?.Progress(runId);

    public bool TryStart(string actor, string triggerKind, string? projectCode = null,
        int? documentDays = null, int documentBand = 0, U9SyncDue? due = null)
    {
        lock (gate)
        {
            if (activeRun is { IsCompleted: false }) return false;
            activeRun = RunAsync(actor, triggerKind, projectCode, documentDays, documentBand, due);
            return true;
        }
    }

    private async Task RunAsync(string actor, string triggerKind, string? projectCode, int? documentDays, int documentBand, U9SyncDue? due)
    {
        try
        {
            await runs.WithRunAsync(U9ScheduledSyncKind.Procurement, async ct =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var policy = await scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>()
                    .ReadAsync("procurement", null, ct) ?? new();
                if (triggerKind == "ScheduledOrdinary") policy = policy with { Schedule = policy.OrdinarySchedule };
                var service = scope.ServiceProvider.GetRequiredService<U9ProcurementService>();
                var timings = new U9ProcurementTimings();
                latest = timings;
                await scope.ServiceProvider.GetRequiredService<U9SyncExecution>().RunAsync(
                    new("procurement", Lane: triggerKind), policy, due, async token =>
                {
                    try
                    {
                        var run = await service.SynchronizeAsync(actor, triggerKind, token, timings, projectCode, documentDays, documentBand);
                        return run.Status == U9InventorySyncStatus.Succeeded;
                    }
                    finally
                    {
                        logger.LogInformation("U9C采购同步计时 批次={RunId} 触发={Trigger} 已提交={Committed} 阶段={Timing}",
                            timings.RunId, triggerKind, timings.Committed, timings.Summary());
                    }
                }, ct);
            }, applicationLifetime.ApplicationStopping);
        }
        catch (OperationCanceledException) when (applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            logger.LogInformation("U9C procurement synchronization stopped with the application.");
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("U9C 采购同步已中断，请核对本轮进度及最近成功时间。");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "U9C 采购同步或审计发生异常，请按同步记录核对快照状态。");
        }
    }
}
