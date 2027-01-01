using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public sealed class U9MaterialFullSyncCoordinator(
    IServiceScopeFactory scopeFactory,
    ILogger<U9MaterialFullSyncCoordinator> logger,
    IHostApplicationLifetime applicationLifetime,
    U9ScheduledSyncRuns runs)
{
    private readonly object gate = new();
    private Task? activeRun;

    public bool TryStart(string actor, string triggerKind, U9MaterialFullSyncSettings? settings = null, U9SyncDue? due = null)
    {
        lock (gate)
        {
            if (activeRun is { IsCompleted: false }) return false;
            activeRun = RunAsync(actor, triggerKind, settings, due);
            return true;
        }
    }

    public Task<IReadOnlyList<U9MaterialCodeSyncRow>?> SynchronizeCodesAsync(
        IReadOnlyList<string>? codes, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (activeRun is { IsCompleted: false }) return Task.FromResult<IReadOnlyList<U9MaterialCodeSyncRow>?>(null);
            var task = RunCodesAsync(codes, actor, cancellationToken);
            activeRun = task;
            return task;
        }
    }

    private async Task<IReadOnlyList<U9MaterialCodeSyncRow>?> RunCodesAsync(
        IReadOnlyList<string>? codes, string actor, CancellationToken cancellationToken)
    {
        IReadOnlyList<U9MaterialCodeSyncRow>? result = null;
        await runs.WithRunAsync(U9ScheduledSyncKind.Materials, async ct =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var policy = await scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>().ReadAsync("materials", null, ct) ?? new();
            await scope.ServiceProvider.GetRequiredService<U9SyncExecution>().RunAsync(new("materials", Lane: "按料号"),
                policy, null, async token =>
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(policy.TimeoutMinutes));
                    using var requestTimeout = new U9SyncRequestTimeout(policy);
                    result = await scope.ServiceProvider.GetRequiredService<U9MaterialFullSyncService>()
                        .SynchronizeCodesAsync(codes, actor, deadline.Token);
                    return true;
                }, ct);
        }, cancellationToken);
        return result;
    }

    private async Task RunAsync(string actor, string triggerKind, U9MaterialFullSyncSettings? settings, U9SyncDue? due)
    {
        try
        {
            await runs.WithRunAsync(U9ScheduledSyncKind.Materials, async ct =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var policy = await scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>()
                    .ReadAsync("materials", null, ct) ?? new();
                var synchronization = scope.ServiceProvider.GetRequiredService<U9MaterialFullSyncService>();
                await scope.ServiceProvider.GetRequiredService<U9SyncExecution>().RunAsync(new("materials"), policy, due,
                    async token =>
                    {
                        var run = await synchronization.SynchronizeAsync(actor, triggerKind, token, settings);
                        return run.Status == U9MaterialFullSyncStatus.Succeeded && run.SkippedCount == 0;
                    }, ct);
            }, applicationLifetime.ApplicationStopping);
        }
        catch (OperationCanceledException) when (applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            logger.LogInformation("U9C material full synchronization stopped with the application.");
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("U9C material full synchronization was interrupted. Check the latest run for details.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "U9C material full synchronization failed.");
        }
    }
}
