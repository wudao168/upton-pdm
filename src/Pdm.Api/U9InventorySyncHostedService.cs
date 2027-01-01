using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class U9InventorySyncHostedService(
    IServiceProvider serviceProvider,
    U9InventorySyncCoordinator coordinator,
    U9ScheduledSyncRuns runs,
    ILogger<U9InventorySyncHostedService> logger,
    TimeProvider timeProvider, U9SyncWorkerTiming? timing = null) : BackgroundService
{
    private const string SystemActor = "system:u9-inventory-sync";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var worker = timing ?? new();
        await Task.Delay(worker.StartupDelay, stoppingToken);
        var recovered = false;
        using var timer = new PeriodicTimer(worker.Poll, timeProvider);
        do
        {
            try
            {
                if (!recovered)
                    recovered = await runs.WithRunAsync(U9ScheduledSyncKind.Inventory, null, stoppingToken);
                await RunIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Scheduled U9C inventory synchronization check failed; the next cycle will continue.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunIfDueAsync(CancellationToken cancellationToken)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IU9InventoryRepository>();
        var settings = await repository.GetSettingsAsync(cancellationToken);
        if (!settings.AutoSyncEnabled) return;
        var latest = await repository.GetLatestRunAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var lastAttempt = latest?.CompletedAt ?? latest?.StartedAt;
        var policy = await scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>().ReadAsync("inventory", null, cancellationToken);
        if (latest?.Status == U9InventorySyncStatus.Running)
        {
            await runs.WithRunAsync(U9ScheduledSyncKind.Inventory, null, cancellationToken);
            return;
        }
        policy ??= new() { Schedule = new(Every: settings.SyncIntervalMinutes) };
        var due = await scope.ServiceProvider.GetRequiredService<U9SyncExecution>().NextAsync(new("inventory"), policy,
            lastAttempt, last => policy.Schedule.Next(last, now), cancellationToken);
        if (due is null || due.At > now) return;
        if (!coordinator.TryStart(SystemActor, "Scheduled", due))
            logger.LogInformation("Scheduled U9C inventory synchronization was skipped because another run is active.");
    }
}
