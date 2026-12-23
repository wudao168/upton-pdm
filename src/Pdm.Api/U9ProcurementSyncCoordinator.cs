using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class U9ProcurementSyncCoordinator(
    IServiceScopeFactory scopeFactory,
    ILogger<U9ProcurementSyncCoordinator> logger,
    IHostApplicationLifetime applicationLifetime,
    U9ScheduledSyncRuns runs)
{
    private static readonly TimeSpan MaximumRunDuration = TimeSpan.FromMinutes(15);
    private readonly object gate = new();
    private Task? activeRun;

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
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(applicationLifetime.ApplicationStopping);
            timeout.CancelAfter(MaximumRunDuration);
            await runs.WithRunAsync(U9ScheduledSyncKind.Procurement, async ct =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<U9ProcurementService>();
                var run = await service.SynchronizeAsync(actor, triggerKind, ct);
                logger.LogInformation(
                    "U9C procurement synchronization completed: {Status}; source rows {SourceRows}; stored rows {StoredRows}; projects {Projects}.",
                    run.Status, run.SourceRowCount, run.StoredRowCount, run.ProjectCount);
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            logger.LogInformation("U9C procurement synchronization stopped with the application.");
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("U9C procurement synchronization exceeded the fifteen-minute timeout and was stopped.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "U9C 采购同步或审计发生异常，请按同步记录核对快照状态。");
        }
    }
}
