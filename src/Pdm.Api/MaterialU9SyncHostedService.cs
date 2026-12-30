using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class MaterialU9SyncHostedService(
    IServiceProvider serviceProvider,
    U9MaterialFullSyncCoordinator coordinator,
    U9ScheduledSyncRuns runs,
    ILogger<MaterialU9SyncHostedService> logger,
    TimeProvider timeProvider) : BackgroundService
{
    internal const int CheckIntervalMinutes = 1;
    private const string SystemActor = "system:u9-material-full-sync";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(CheckIntervalMinutes), timeProvider);
        do
        {
            try
            {
                await RunScheduledFullSyncAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Scheduled U9C material full synchronization failed; the next cycle will continue.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunScheduledFullSyncAsync(CancellationToken cancellationToken)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var synchronization = scope.ServiceProvider.GetRequiredService<U9MaterialFullSyncService>();
        var latest = await synchronization.GetLatestRunAsync(cancellationToken);
        // A database outage can outlast the final status save. Recover only when no worker owns the lock.
        if (latest?.Status == U9MaterialFullSyncStatus.Running)
        {
            if (!await runs.WithRunAsync(U9ScheduledSyncKind.Materials, null, cancellationToken)) return;
            latest = await synchronization.GetLatestRunAsync(cancellationToken);
        }
        var settings = await synchronization.GetSettingsAsync(cancellationToken);
        if (!settings.AutoSyncEnabled || settings.CategoryCodes is { Count: 0 }) return;

        var now = timeProvider.GetUtcNow();
        if (settings.NextRunAt(latest, now) is not { } next || next > now) return;

        if (!coordinator.TryStart(SystemActor, "Scheduled", settings))
            logger.LogInformation("Scheduled U9C material full synchronization was skipped because another run is active.");
    }
}
