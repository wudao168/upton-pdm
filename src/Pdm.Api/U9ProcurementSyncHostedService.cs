using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class U9ProcurementSyncHostedService(
    IServiceProvider serviceProvider,
    U9ProcurementSyncCoordinator coordinator,
    U9ScheduledSyncRuns runs,
    ILogger<U9ProcurementSyncHostedService> logger,
    TimeProvider timeProvider) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private const string SystemActor = "system:u9-procurement-sync";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(35), stoppingToken);
        var recovered = false;
        using var timer = new PeriodicTimer(CheckInterval);
        do
        {
            try
            {
                if (!recovered)
                    recovered = await runs.WithRunAsync(U9ScheduledSyncKind.Procurement, null, stoppingToken);
                await RunIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Scheduled U9C procurement synchronization check failed; the next cycle will continue.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunIfDueAsync(CancellationToken cancellationToken)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IU9ProcurementRepository>();
        var settings = await repository.GetSettingsAsync(cancellationToken);
        if (!settings.AutoSyncEnabled) return;
        var latest = await repository.GetLatestRunAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var lastAttempt = latest?.CompletedAt ?? latest?.StartedAt;
        if (latest?.Status == U9InventorySyncStatus.Running && lastAttempt.HasValue && now - lastAttempt.Value < TimeSpan.FromMinutes(15)) return;
        if (lastAttempt.HasValue && now - lastAttempt.Value < TimeSpan.FromMinutes(settings.SyncIntervalMinutes)) return;
        if (!coordinator.TryStart(SystemActor, "Scheduled"))
            logger.LogInformation("Scheduled U9C procurement synchronization was skipped because another run is active.");
    }
}
