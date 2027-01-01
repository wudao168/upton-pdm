using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class U9ProcurementSyncHostedService(
    IServiceProvider serviceProvider,
    U9ProcurementSyncCoordinator coordinator,
    U9ScheduledSyncRuns runs,
    ILogger<U9ProcurementSyncHostedService> logger,
    TimeProvider timeProvider, U9SyncWorkerTiming? timing = null) : BackgroundService
{
    private const string SystemActor = "system:u9-procurement-sync";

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
        var now = timeProvider.GetUtcNow();
        var policy = await scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>().ReadAsync("procurement", null, cancellationToken)
            ?? U9SyncPolicyDefaults.Procurement(settings);
        IReadOnlyList<Upton.Pdm.Domain.Project>? projects = null;
        foreach (var (trigger, schedule) in new[] { ("ScheduledOrdinary", policy.OrdinarySchedule), ("ScheduledActive", policy.Schedule) })
        {
            var history = await repository.ListRunsAsync(trigger, 1, cancellationToken);
            var latest = history.FirstOrDefault();
            if (latest?.Status == U9InventorySyncStatus.Running)
            {
                await runs.WithRunAsync(U9ScheduledSyncKind.Procurement, null, cancellationToken);
                continue;
            }
            var attempt = latest?.CompletedAt ?? latest?.StartedAt;
            var execution = scope.ServiceProvider.GetRequiredService<U9SyncExecution>();
            var due = await execution.NextAsync(new("procurement", Lane: trigger), policy with { Schedule = schedule },
                attempt, last => schedule.Next(last, now), cancellationToken);
            if (due is null || due.At > now) continue;
            projects ??= await scope.ServiceProvider.GetRequiredService<IPdmRepository>().ListProjectHeadersAsync(cancellationToken);
            if (ProcurementSyncScope.Select(projects, now, policy, trigger, null).Length == 0) continue;
            var wide = await repository.LastDocumentCheckAsync(trigger, 3, cancellationToken);
            var normal = await repository.LastDocumentCheckAsync(trigger, 2, cancellationToken);
            var band = wide is null || policy.HistoricalDocumentSchedule.Next(wide, now) <= now ? 3
                : policy.OrdinaryDocumentSchedule.Next(normal, now) <= now ? 2 : 1;
            var days = wide is null ? (int?)null : band switch
            {
                3 => policy.HistoricalDocumentDays, 2 => policy.OrdinaryDocumentDays, _ => policy.RecentDocumentDays
            };
            coordinator.TryStart(SystemActor, trigger, documentDays: days, documentBand: band, due: due);
            return;
        }
    }
}
