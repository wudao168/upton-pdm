using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class PurchaseCostSyncHostedService(IServiceScopeFactory scopes, U9ScheduledSyncRuns runs,
    TimeProvider clock, ILogger<PurchaseCostSyncHostedService> logger, U9SyncWorkerTiming? workerTiming = null) : BackgroundService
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
        await Task.Delay((workerTiming ?? new()).StartupDelay, stoppingToken);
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
        try { await wake.WaitAsync((workerTiming ?? new()).Poll, ct); return true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
    }

    private async Task RunDueAsync(Guid company, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IPurchaseCostStore>();
        var service = scope.ServiceProvider.GetRequiredService<PurchaseCostService>();
        var timing = await scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>().ReadAsync("purchase-cost", company, ct);
        var policy = timing ?? new() { TimeoutMinutes = 30 };
        var execution = scope.ServiceProvider.GetRequiredService<U9SyncExecution>();
        var job = new U9SyncJob("purchase-cost", company);
        var last = await store.ReadRunAsync(company, ct);
        var settings = await service.SettingsAsync(company, ct);
        U9SyncDue? due = null;
        if (last?.Status is not ("Running" or "Queued"))
        {
            due = await NextAsync(last, settings, timing, clock.GetUtcNow(), execution, job, ct);
            if ((due is null || due.At > clock.GetUtcNow()) && !await store.HasPendingSparesAsync(company, ct)) return;
        }
        await runs.WithRunAsync(U9ScheduledSyncKind.PurchaseCosts, async locked =>
        {
            await RunCostsAsync(due, locked);
            await RunSparesAsync(locked);
            // Requests queued during the first read can reuse its committed prices in either direction.
            await RunCostsAsync(null, locked);
            await RunSparesAsync(locked);
        }, ct);

        async Task RunCostsAsync(U9SyncDue? scheduled, CancellationToken token)
        {
            var current = await store.ReadRunAsync(company, token);
            var automatic = current?.Status != "Queued";
            if (automatic && (scheduled is null || scheduled.At > clock.GetUtcNow())) return;
            var currentSettings = await service.SettingsAsync(company, token);
            if (automatic && !currentSettings.AutoSyncEnabled) return;
            await execution.RunAsync(job, policy, automatic ? scheduled : null, async executionToken =>
            {
                var started = clock.GetUtcNow();
                var actor = current?.Status == "Queued" ? current.Actor : ScheduledActor;
                await store.StartAsync(company, currentSettings, actor, started, executionToken);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(executionToken);
                    using var requestTimeout = new U9SyncRequestTimeout(policy);
                    timeout.CancelAfter(TimeSpan.FromMinutes(policy.TimeoutMinutes));
                    await service.SynchronizeAsync(company, currentSettings.Normalize(), started, timeout.Token, automatic ? policy : null);
                    return true;
                }
                catch (Exception error) when (!executionToken.IsCancellationRequested)
                {
                    var cause = error is OperationCanceledException ? "本轮采购价同步超时，保留上一次成功结果。"
                        : "本轮未能取得完整采购价，请核对 U9C 接口、采购组织及本位币。已保留上一次成功结果。";
                    await store.FailAsync(company, started, clock.GetUtcNow(), cause, executionToken);
                    throw;
                }
            }, token);
        }

        async Task RunSparesAsync(CancellationToken locked)
        {
            var pending = await store.ListPendingSparesAsync(company, locked);
            foreach (var group in pending.GroupBy(request => (request.Organization, request.Currency)))
            {
                var requests = group.ToArray();
                var ids = requests.Select(request => request.Id).ToArray();
                await execution.RunAsync(job with { Lane = "spare-parts" }, policy, null, async token =>
                {
                    await store.StartSparesAsync(company, ids, token);
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        using var requestTimeout = new U9SyncRequestTimeout(policy);
                        timeout.CancelAfter(TimeSpan.FromMinutes(policy.TimeoutMinutes));
                        await service.SynchronizeSparesAsync(company, requests, timeout.Token);
                        return true;
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        var cause = error switch
                        {
                            PdmRuleException rule => rule.Message,
                            OperationCanceledException => "备件采购价同步超时，已保留上一次结果。",
                            _ => "未能同步备件采购价。请核对 U9C 接口、采购组织及本位币后重试。"
                        };
                        await store.FailSparesAsync(company, ids, cause, clock.GetUtcNow(), token);
                        throw;
                    }
                }, locked);
            }
        }
    }

    private static Task<U9SyncDue?> NextAsync(PurchaseCostRun? run, PurchaseCostSettings settings, U9SyncTimingPolicy? timing,
        DateTimeOffset now, U9SyncExecution execution, U9SyncJob job, CancellationToken ct)
    {
        if (!settings.AutoSyncEnabled || run?.Status == "Running") return Task.FromResult<U9SyncDue?>(null);
        var last = run?.SameSource(settings) == true ? run.StartedAt : null;
        return execution.NextAsync(job, timing ?? new(), last,
            at => timing is null ? settings.NextRunAt(at, now) : timing.Schedule.Next(at, now), ct);
    }
}
