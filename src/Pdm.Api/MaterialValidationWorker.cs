using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

public sealed class MaterialValidationWorker(IServiceScopeFactory scopes, ILogger<MaterialValidationWorker> logger,
    IConfiguration configuration) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MaterialValidation:PollSeconds", 3),1,60));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var store = (IMaterialValidationRepository)scope.ServiceProvider.GetRequiredService<IValidationPlanRepository>();
                foreach (var project in await store.ListPendingProjectsAsync(stoppingToken))
                {
                    try { await store.SynchronizeAsync(project, stoppingToken); }
                    catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                    { logger.LogWarning(error,"项目 {ProjectId} 的 BOM 验证内容同步失败，将重试。",project); }
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            { logger.LogWarning(error,"读取待同步的项目验证计划失败，将重试。"); }
            await Task.Delay(delay,stoppingToken);
        }
    }
}
