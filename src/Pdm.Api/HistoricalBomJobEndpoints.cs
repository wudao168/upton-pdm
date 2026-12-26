using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

public static class HistoricalBomJobEndpoints
{
    public static void MapHistoricalBomJobs(this WebApplication app)
    {
        var api = app.MapGroup("/api/materials/bom-headers/history/jobs").RequireAuthorization();
        api.MapPost("", async (HistoricalBomStart request, HistoricalBomJobs jobs, HistoricalBomJobWorker worker, CancellationToken ct) =>
        {
            var job = await jobs.StartAsync(request, ct);
            worker.Notify();
            return Results.Ok(new { job });
        });
        api.MapPost("/latest", async (HistoricalBomQuery request, HistoricalBomJobs jobs, CancellationToken ct) =>
            Results.Ok(new { job = await jobs.QueryAsync(request, null, null, ct) }));
        api.MapPost("/{id:guid}", async (Guid id, HistoricalBomQuery request, HistoricalBomJobs jobs, CancellationToken ct) =>
            Results.Ok(new { job = await jobs.QueryAsync(request, id, null, ct) }));
        foreach (var command in new[] { "pause", "resume", "retry" })
            api.MapPost("/{id:guid}/" + command, async (Guid id, HistoricalBomQuery request, HistoricalBomJobs jobs,
                HistoricalBomJobWorker worker, CancellationToken ct) =>
            {
                var job = await jobs.QueryAsync(request, id, command, ct);
                if (job?.Status == "queued") worker.Notify();
                return Results.Ok(new { job });
            });
    }
}

// 每个服务实例串行处理一个批次。队列以数据库为准，应用内信号只用于唤醒空闲服务。
public sealed class HistoricalBomJobWorker(IServiceScopeFactory factory, ILogger<HistoricalBomJobWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim signal = new(0, 1);

    public void Notify()
    {
        try { signal.Release(); }
        catch (SemaphoreFullException) { /* 已有待处理信号。 */ }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = factory.CreateAsyncScope();
                var sessions = scope.ServiceProvider.GetRequiredService<CompanySessionService>();
                var jobs = scope.ServiceProvider.GetRequiredService<HistoricalBomJobs>();
                var worked = await jobs.ProcessNextAsync(async (user, companyId, ct) =>
                {
                    var company = await sessions.ResolveAsync(user, companyId.ToString(), ct);
                    return new CurrentTenant(user.Id, company.ActiveCompanyId, company.PrimaryCompanyId, user.Username,
                        user.EffectiveRoleCode, company.CrossCompanyView, new HashSet<string>(), user.EffectiveRoleCodes);
                }, stoppingToken);
                if (worked) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "历史 BOM 任务队列读取或保存失败，稍后从上次已完成的批次恢复。");
            }
            await signal.WaitAsync(TimeSpan.FromSeconds(20), stoppingToken);
        }
    }
}
