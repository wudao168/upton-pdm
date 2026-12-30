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

    public bool TryStart(string actor, string triggerKind, U9MaterialFullSyncSettings? settings = null)
    {
        lock (gate)
        {
            if (activeRun is { IsCompleted: false }) return false;
            activeRun = RunAsync(actor, triggerKind, settings);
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
            result = await scope.ServiceProvider.GetRequiredService<U9MaterialFullSyncService>()
                .SynchronizeCodesAsync(codes, actor, ct);
        }, cancellationToken);
        return result;
    }

    private async Task RunAsync(string actor, string triggerKind, U9MaterialFullSyncSettings? settings)
    {
        try
        {
            await runs.WithRunAsync(U9ScheduledSyncKind.Materials, async ct =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var synchronization = scope.ServiceProvider.GetRequiredService<U9MaterialFullSyncService>();
                var run = await synchronization.SynchronizeAsync(actor, triggerKind, ct, settings);
                logger.LogInformation(
                    "U9C material full synchronization completed: {Status}; categories {Completed}/{Total}; created {Created}; refreshed {Refreshed}; skipped {Skipped}.",
                    run.Status, run.CompletedCategoryCount, run.CategoryCount, run.CreatedCount, run.RefreshedCount, run.SkippedCount);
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
