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
    private static readonly TimeSpan MaximumRunDuration = TimeSpan.FromHours(2);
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

    private async Task RunAsync(string actor, string triggerKind, U9MaterialFullSyncSettings? settings)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(applicationLifetime.ApplicationStopping);
            timeout.CancelAfter(MaximumRunDuration);
            await runs.WithRunAsync(U9ScheduledSyncKind.Materials, async ct =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var synchronization = scope.ServiceProvider.GetRequiredService<U9MaterialFullSyncService>();
                var run = await synchronization.SynchronizeAsync(actor, triggerKind, ct, settings);
                logger.LogInformation(
                    "U9C material full synchronization completed: {Status}; categories {Completed}/{Total}; created {Created}; refreshed {Refreshed}; skipped {Skipped}.",
                    run.Status, run.CompletedCategoryCount, run.CategoryCount, run.CreatedCount, run.RefreshedCount, run.SkippedCount);
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            logger.LogInformation("U9C material full synchronization stopped with the application.");
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("U9C material full synchronization exceeded the two-hour timeout and was stopped.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "U9C material full synchronization failed.");
        }
    }
}
