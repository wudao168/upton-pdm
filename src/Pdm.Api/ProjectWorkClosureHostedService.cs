using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

internal sealed class ProjectWorkClosureHostedService(IServiceScopeFactory scopes, ILogger<ProjectWorkClosureHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var interval = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await interval.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var repository = scope.ServiceProvider.GetRequiredService<IProjectPlanningRepository>();
                var service = scope.ServiceProvider.GetRequiredService<ProjectPlanningService>();
                var workflow = scope.ServiceProvider.GetRequiredService<PdmWorkflowService>();
                foreach (var plan in await repository.ListPendingWorkClosuresAsync(stoppingToken))
                {
                    try { await service.CompleteWorkClosureAsync(plan, workflow, stoppingToken); }
                    catch (PdmConflictException) { }
                    catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                    { logger.LogWarning(error, "项目 {ProjectId} 的取消收尾未完成，稍后重试。", plan.ProjectId); }
                }
                foreach (var control in await repository.ListPendingWorkControlsAsync(stoppingToken))
                {
                    try { await service.CompleteWorkControlAsync(control, workflow, stoppingToken); }
                    catch (PdmConflictException) { }
                    catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                    { logger.LogWarning(error, "项目 {ProjectId} 的停办收尾未完成，稍后重试。", control.ProjectId); }
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            { logger.LogError(error, "项目取消收尾扫描失败。"); }
        }
    }
}
