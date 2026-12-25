using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class PurchaseCostSyncHostedService(IServiceScopeFactory scopes, U9ScheduledSyncRuns runs,
    TimeProvider clock, ILogger<PurchaseCostSyncHostedService> logger) : BackgroundService
{
    private readonly SemaphoreSlim wake = new(0, 1);
    private const string ScheduledActor = "system:purchase-cost-sync";

    public void Wake()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        do
        {
            try
            {
                await using var check = scopes.CreateAsyncScope();
                var store = check.ServiceProvider.GetRequiredService<IPurchaseCostStore>();
                var candidates = await store.ListCandidatesAsync(stoppingToken);
                if (candidates.Count > 0)
                {
                    var repository = check.ServiceProvider.GetRequiredService<IPdmRepository>();
                    var active = (await repository.ListActiveProjectOrganizationsAsync(stoppingToken)).Select(company => company.Id).ToHashSet();
                    foreach (var company in candidates.Where(active.Contains))
                        await RunDueAsync(company, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning(error, "Scheduled purchase cost check failed"); }
        } while (await WaitForCheckAsync(stoppingToken));
    }

    private async Task<bool> WaitForCheckAsync(CancellationToken ct)
    {
        try { await wake.WaitAsync(TimeSpan.FromMinutes(1), ct); return true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
    }

    private async Task RunDueAsync(Guid company, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IPurchaseCostStore>();
        var service = scope.ServiceProvider.GetRequiredService<PurchaseCostService>();
        var last = await store.ReadRunAsync(company, ct);
        var settings = await service.SettingsAsync(company, ct);
        if (last?.Status != "Running" && !IsDue(last, settings)) return;
        await runs.WithRunAsync(U9ScheduledSyncKind.PurchaseCosts, async locked =>
        {
            last = await store.ReadRunAsync(company, locked);
            settings = await service.SettingsAsync(company, locked);
            if (!IsDue(last, settings)) return;
            var started = clock.GetUtcNow();
            var actor = last?.Status == "Queued" ? last.Actor : ScheduledActor;
            await store.StartAsync(company, settings, actor, started, locked);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(locked);
                timeout.CancelAfter(TimeSpan.FromMinutes(30));
                await service.SynchronizeAsync(company, settings.Normalize(), started, timeout.Token);
            }
            catch (Exception error) when (!locked.IsCancellationRequested)
            {
                logger.LogWarning(error, "Purchase cost synchronization failed for {CompanyId}; previous prices retained", company);
                var cause = error is OperationCanceledException ? "本轮采购价同步超时，保留上一次成功结果。"
                    : "本轮未能取得完整采购价，请核对 U9C 接口、采购组织及本位币。已保留上一次成功结果。";
                await store.FailAsync(company, started, clock.GetUtcNow(), cause, locked);
            }
        }, ct);
    }

    private bool IsDue(PurchaseCostRun? run, PurchaseCostSettings settings) => run?.Status == "Queued" ||
        (settings.AutoSyncEnabled && run?.Status != "Running" &&
            settings.NextRunAt(run?.SameSource(settings) == true ? run.StartedAt : null, clock.GetUtcNow()) <= clock.GetUtcNow());
}
