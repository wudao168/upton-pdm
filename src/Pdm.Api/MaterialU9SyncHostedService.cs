using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class MaterialU9SyncHostedService(
    IServiceProvider serviceProvider,
    U9MaterialFullSyncCoordinator coordinator,
    U9ScheduledSyncRuns runs,
    ILogger<MaterialU9SyncHostedService> logger,
    TimeProvider timeProvider, U9SyncWorkerTiming? timing = null) : BackgroundService
{
    internal const int CheckIntervalMinutes = 1;
    private const string SystemActor = "system:u9-material-full-sync";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var worker = timing ?? new();
        await Task.Delay(worker.StartupDelay, stoppingToken);
        using var timer = new PeriodicTimer(worker.Poll, timeProvider);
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
        var policy = await scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>().ReadAsync("materials", null, cancellationToken);
        var due = await scope.ServiceProvider.GetRequiredService<U9SyncExecution>().NextAsync(new("materials"),
            policy ?? new(), latest?.StartedAt, last => policy is null
                ? LegacySchedule(settings, last, now) : policy.Schedule.Next(last, now), cancellationToken);
        if (due is null || due.At > now) return;

        if (!coordinator.TryStart(SystemActor, "Scheduled", settings, due))
            logger.LogInformation("Scheduled U9C material full synchronization was skipped because another run is active.");
    }

    private static DateTimeOffset? LegacySchedule(U9MaterialFullSyncSettings settings, DateTimeOffset? last, DateTimeOffset now)
    {
        var local = now.ToOffset(U9SyncSchedule.BeijingOffset);
        var first = new DateTimeOffset(local.Date.Add(settings.ScheduleTime.ToTimeSpan()), local.Offset);
        var start = local < first ? first.AddDays(-1) : first;
        var interval = TimeSpan.FromHours(settings.SyncIntervalHours);
        var slot = start.AddTicks((local - start).Ticks / interval.Ticks * interval.Ticks);
        return slot.Date < local.Date || last >= slot ? slot + interval : slot;
    }
}
