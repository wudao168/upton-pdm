using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class U9InventorySyncCoordinator(
    IServiceScopeFactory scopeFactory,
    ILogger<U9InventorySyncCoordinator> logger,
    IHostApplicationLifetime applicationLifetime,
    U9ScheduledSyncRuns runs)
{
    private readonly object gate = new();
    private Task? activeRun;

    public bool TryStart(string actor, string triggerKind, U9SyncDue? due = null)
    {
        lock (gate)
        {
            if (activeRun is { IsCompleted: false }) return false;
            activeRun = RunAsync(actor, triggerKind, due);
            return true;
        }
    }

    private async Task RunAsync(string actor, string triggerKind, U9SyncDue? due)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(applicationLifetime.ApplicationStopping);
            await runs.WithRunAsync(U9ScheduledSyncKind.Inventory, async ct =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var policy = await scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>().ReadAsync("inventory", null, ct) ?? new();
                using var requestTimeout = new U9SyncRequestTimeout(policy);
                var service = scope.ServiceProvider.GetRequiredService<U9InventoryService>();
                await scope.ServiceProvider.GetRequiredService<U9SyncExecution>().RunAsync(new("inventory"), policy, due, async token =>
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(policy.TimeoutMinutes));
                    var run = await service.SynchronizeAsync(actor, triggerKind, deadline.Token);
                    return run.Status == U9InventorySyncStatus.Succeeded;
                }, ct);
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            logger.LogInformation("U9C inventory synchronization stopped with the application.");
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("U9C 库存同步超过配置的超时限制，已停止本轮任务。");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "U9C inventory synchronization failed; the previous complete snapshot remains active.");
        }
    }
}
