using System.Collections.Concurrent;
using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

public sealed class PurchaseAnalysisSyncCoordinator(IServiceScopeFactory scopes, ILogger<PurchaseAnalysisSyncCoordinator> logger,
    IHostApplicationLifetime lifetime, TimeProvider clock)
{
    private readonly ConcurrentDictionary<Guid, byte> active = new();
    public bool Running(Guid company) => active.ContainsKey(company);
    public bool TryStart(Guid company, string actor)
    {
        if (!active.TryAdd(company, 0)) return false;
        _ = Task.Run(async () => {
            TenantContext.Clear();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
                timeout.CancelAfter(TimeSpan.FromHours(2));
                await using var scope = scopes.CreateAsyncScope();
                var status = await scope.ServiceProvider.GetRequiredService<PurchaseAnalysisService>().SynchronizeAsync(company, timeout.Token);
                try
                {
                    await scope.ServiceProvider.GetRequiredService<IPdmRepository>().AppendAuditAsync(new(
                        Guid.NewGuid(), status.LastSuccess ?? clock.GetUtcNow(), actor, "purchase-analysis.synchronize",
                        "PurchaseAnalysis", company.ToString(),
                        $"只读采集{status.SourceCount}行采购记录，范围{status.From:yyyy-MM-dd}至{status.Through:yyyy-MM-dd}。"),
                        timeout.Token);
                }
                catch (Exception auditError)
                {
                    logger.LogError(auditError, "Could not audit successful purchase synchronization for {Company}", company);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Purchase analysis synchronization failed for {Company}", company);
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    using var statusTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await scope.ServiceProvider.GetRequiredService<IPurchaseAnalysisStore>().FailureAsync(company, clock.GetUtcNow(),
                        $"采购采集未完成。{FailureReason(ex)} 已保留上次完整快照。", statusTimeout.Token);
                }
                catch (Exception statusError) { logger.LogError(statusError, "Could not save purchase synchronization status"); }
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
    ILogger<PurchaseAnalysisSyncHostedService> logger, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(ct)) {
            try {
                await using var scope = scopes.CreateAsyncScope(); var store = scope.ServiceProvider.GetRequiredService<IPurchaseAnalysisStore>();
                foreach (var company in await store.CompaniesAsync(ct)) {
                    var settings = await store.SettingsAsync(company, ct);
                    if (!settings.AutoSync || settings.Organizations.Length == 0 || sync.Running(company)) continue;
                    var status = await store.ReadStatusAsync(company, ct);
                    if (status.LastAttempt is { } last && clock.GetUtcNow() - last < TimeSpan.FromMinutes(settings.IntervalMinutes)) continue;
                    sync.TryStart(company, "system:purchase-analysis");
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Purchase analysis schedule check failed"); }
        }
    }
}
