using System.Collections.Concurrent;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class PurchaseAnalysisSyncCoordinator(IServiceScopeFactory scopes, ILogger<PurchaseAnalysisSyncCoordinator> logger,
    IHostApplicationLifetime lifetime, TimeProvider clock, U9ScheduledSyncRuns runs)
{
    private readonly ConcurrentDictionary<Guid, byte> active = new();
    public bool Running(Guid company) => active.ContainsKey(company);
    public bool TryStart(Guid company, string actor, U9SyncDue? due = null)
    {
        if (!active.TryAdd(company, 0)) return false;
        _ = Task.Run(async () => {
            TenantContext.Clear();
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var policy = await scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>()
                    .ReadAsync("purchase-analysis", company, lifetime.ApplicationStopping) ?? U9SyncPolicyDefaults.PurchaseAnalysis;
                using var requestTimeout = new U9SyncRequestTimeout(policy);
                await runs.WithRunAsync(U9ScheduledSyncKind.PurchaseAnalysis, locked =>
                    scope.ServiceProvider.GetRequiredService<U9SyncExecution>().RunAsync(new("purchase-analysis", company), policy,
                        due, async token =>
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                            timeout.CancelAfter(TimeSpan.FromMinutes(policy.TimeoutMinutes));
                            try
                            {
                                var status = await scope.ServiceProvider.GetRequiredService<PurchaseAnalysisService>()
                                    .SynchronizeAsync(company, timeout.Token);
                                using var audit = U9SyncTrace.Stage("记录审计");
                                await scope.ServiceProvider.GetRequiredService<IPdmRepository>().AppendAuditAsync(new(
                                    Guid.NewGuid(), status.LastSuccess ?? clock.GetUtcNow(), actor, "purchase-analysis.synchronize",
                                    "PurchaseAnalysis", company.ToString(), $"只读采集{status.SourceCount}行采购记录。"), timeout.Token);
                                return true;
                            }
                            catch (Exception failure)
                            {
                                if (!token.IsCancellationRequested && !U9SyncTrace.HasCommitted)
                                {
                                    using var statusTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(policy.StatusWriteSeconds));
                                    await scope.ServiceProvider.GetRequiredService<IPurchaseAnalysisStore>().FailureAsync(company, clock.GetUtcNow(),
                                        $"采购采集未完成。{FailureReason(failure)} 已保留上次完整快照。", statusTimeout.Token);
                                }
                                throw;
                            }
                        }, locked), lifetime.ApplicationStopping, company);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Purchase analysis synchronization failed for {Company}", company);
            }
            finally { active.TryRemove(company, out _); }
        });
        return true;
    }

    private string FailureReason(Exception error) => error switch
    {
        OperationCanceledException when lifetime.ApplicationStopping.IsCancellationRequested => "服务正在停止，采集已中断，请在服务恢复后重试。",
        OperationCanceledException => "采集超时，请检查U9C响应速度和采集范围后重试。",
        HttpRequestException => "无法连接U9C，请检查服务器网络和U9C服务状态。",
        PdmConflictException => "采集期间设置有变化，请使用最新保存的设置重新采集。",
        PdmRuleException rule => rule.Message switch
        {
            PurchaseAnalysisService.MissingOrganizationSettingsMessage => PurchaseAnalysisService.MissingOrganizationSettingsMessage,
            PurchaseAnalysisService.MissingConnectionSettingsMessage => "尚未配置U9C连接凭据，请在基础设置中保存并测试连接。",
            var message when message.Contains("无法连接到已配置的U9C地址", StringComparison.Ordinal) => "无法连接U9C，请检查服务器网络和U9C服务状态。",
            var message when message.Contains("请求超时", StringComparison.Ordinal) => "U9C请求超时，请检查服务响应速度后重试。",
            var message when message.Contains("令牌续期后仍然过期", StringComparison.Ordinal) => "U9C认证在续期后仍已过期，请核对连接账号和令牌有效期。",
            var message when message.StartsWith("U9C认证", StringComparison.Ordinal) => "U9C认证失败，请检查连接配置和账号状态。",
            var message when message.StartsWith("U9C采购实体", StringComparison.Ordinal) => "U9C采购明细查询失败，请核对采集组织、接口权限和返回字段。",
            _ => "采购明细的字段、日期或范围校验失败，请核对U9C源数据并查阅采集日志。"
        },
        _ => "后台处理异常，请联系管理员查看采购采集日志。"
    };
}

public sealed class PurchaseAnalysisSyncHostedService(IServiceScopeFactory scopes, PurchaseAnalysisSyncCoordinator sync,
    ILogger<PurchaseAnalysisSyncHostedService> logger, TimeProvider clock, U9SyncWorkerTiming? timing = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var worker = timing ?? new();
        await Task.Delay(worker.StartupDelay, ct);
        using var timer = new PeriodicTimer(worker.Poll, clock);
        while (await timer.WaitForNextTickAsync(ct)) {
            try {
                await using var scope = scopes.CreateAsyncScope(); var store = scope.ServiceProvider.GetRequiredService<IPurchaseAnalysisStore>();
                var policies = scope.ServiceProvider.GetRequiredService<IU9SyncPolicyStore>();
                foreach (var company in await store.CompaniesAsync(ct)) {
                    var settings = await store.SettingsAsync(company, ct);
                    if (!settings.AutoSync || settings.Organizations.Length == 0 || sync.Running(company)) continue;
                    var status = await store.ReadStatusAsync(company, ct);
                    var policy = await policies.ReadAsync("purchase-analysis", company, ct) ?? U9SyncPolicyDefaults.PurchaseAnalysis;
                    var now = clock.GetUtcNow();
                    var due = await scope.ServiceProvider.GetRequiredService<U9SyncExecution>().NextAsync(new("purchase-analysis", company),
                        policy, status.LastAttempt, last => policy.Schedule.Next(last, now), ct);
                    if (due is null || due.At > now) continue;
                    sync.TryStart(company, "system:purchase-analysis", due);
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Purchase analysis schedule check failed"); }
        }
    }
}
