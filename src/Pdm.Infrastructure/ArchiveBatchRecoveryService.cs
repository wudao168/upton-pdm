using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed class ArchiveBatchRecoveryService(IServiceScopeFactory scopeFactory, ILogger<ArchiveBatchRecoveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
                var workflow = scope.ServiceProvider.GetRequiredService<PdmWorkflowService>();
                var due = await repository.ListArchiveBatchFollowupsAsync(10, stoppingToken);
                foreach (var group in due.GroupBy(w => (w.Receipt.ProjectId, w.Receipt.Actor)))
                {
                    try
                    {
                        var waiting = await workflow.CompleteArchiveBatchFollowupsAsync(group.ToArray(), stoppingToken,
                            message => logger.LogInformation("项目 {ProjectId} 的 {Count} 个存档批次等待来源修正。{Message}",
                                group.Key.ProjectId, group.Count(), message));
                        if (waiting is not null)
                            logger.LogInformation("项目 {ProjectId} 的 {Count} 个存档批次等待发布包 {Release} 审批结束后更新工作 BOM。",
                                group.Key.ProjectId, group.Count(), waiting.Number);
                    }
                    catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                    { logger.LogWarning(error, "存档已成功，后续 BOM 或通知将在后台重试。批次 {BatchIds}", string.Join(",", group.Select(w => w.Receipt.BatchId))); }
                }
                await scope.ServiceProvider.GetRequiredService<IFileStorage>().CleanupExpiredArchiveUploadsAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            { logger.LogWarning(error, "存档后续任务暂时无法读取，将自动重试。"); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
