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

    public bool TryStart(string actor, string triggerKind)
    {
        lock (gate)
        {
            if (activeRun is { IsCompleted: false }) return false;
            activeRun = RunAsync(actor, triggerKind);
            return true;
        }
    }

    private async Task RunAsync(string actor, string triggerKind)
    {
        try
        {
            await runs.WithRunAsync(U9ScheduledSyncKind.Procurement, async ct =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<U9ProcurementService>();
                var timings = new U9ProcurementTimings();
                latest = timings;
                U9ProcurementSyncRun run;
                try
                {
                    run = await service.SynchronizeAsync(actor, triggerKind, ct, timings);
                }
                finally
                {
                    logger.LogInformation("U9C采购同步计时 批次={RunId} 触发={Trigger} 已提交={Committed} 阶段={Timing}",
                        timings.RunId, triggerKind, timings.Committed, timings.Summary());
                }
                logger.LogInformation(
                    "U9C procurement synchronization completed: {Status}; source rows {SourceRows}; stored rows {StoredRows}; projects {Projects}.",
                    run.Status, run.SourceRowCount, run.StoredRowCount, run.ProjectCount);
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
