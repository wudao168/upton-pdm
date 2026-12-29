using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class MaterialWatchEndpoints
{
    private static CurrentTenant Tenant() => TenantContext.Current ?? throw new UnauthorizedAccessException("请登录并选择所属公司。");

    public static void MapMaterialWatch(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/projects/{projectId:guid}/boms/{kind}/set-quantities", async (Guid projectId, string kind,
            PdmWorkflowService workflow, CancellationToken ct) =>
        {
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind) || !UnreleasedMaterials.Kinds.Contains(bomKind))
                return Results.BadRequest(new { message = "请选择标准件、非标件或电气件 BOM。" });
            return Results.Ok(await workflow.ReadBomSetQuantitiesAsync(projectId, bomKind, Tenant(), ct));
        });
        api.MapGet("/projects/{projectId:guid}/unreleased-materials", async (Guid projectId, MaterialWatchService service, CancellationToken ct) =>
            Results.Ok(await service.ProjectAsync(projectId, Tenant(), ct)));
        api.MapPost("/projects/{projectId:guid}/unreleased-materials/defer", async (Guid projectId, MaterialDeferral input, MaterialWatchService service, CancellationToken ct) =>
        {
            await service.DelayAsync(projectId, input, Tenant(), ct);
            return Results.NoContent();
        });
        api.MapGet("/project-reports/unreleased-materials", async (HttpContext context, ProjectReportingService reports, MaterialWatchService service, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            return Results.Ok(await service.ReportAsync(await reports.ReadScopeAsync(actor, role, ct), Tenant(), ct));
        });
        api.MapGet("/notification-reminders/unreleased-materials", async (MaterialWatchService service, CancellationToken ct) =>
        {
            var user = Tenant();
            if (!user.HasPermission(PermissionCodes.NotificationRemindersManage)) return Results.Forbid();
            return Results.Ok(await service.PolicyAsync(user.CompanyId, ct));
        });
        api.MapPut("/notification-reminders/unreleased-materials", async (MaterialReminderSetup input, MaterialWatchService service, CancellationToken ct) =>
            Results.Ok(await service.SavePolicyAsync(input, Tenant(), ct)));
    }
}

internal sealed class MaterialWatchWorker(IServiceScopeFactory scopes, ILogger<MaterialWatchWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try { await RefreshAsync(ct); }
            catch (Exception error) when (!ct.IsCancellationRequested)
            { logger.LogError(error, "未发布物料扫描未完成，下一轮将重试。"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal async Task RefreshAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IPdmRepository>();
        if (repository is not IMaterialWatchStore store) return;
        var service = services.GetRequiredService<MaterialWatchService>();
        var activated = await service.ActivationAsync(ct);
        var sources = (await store.SourcesAsync(ct, ids: null)).ToDictionary(s => s.ProjectId);
        var saved = (await store.LoadWatchAsync("project", null, ct)).ToDictionary(d => d.Id);
        foreach (var ids in sources.Keys.Union(saved.Keys).Chunk(128))
        {
            var projects = (await repository.FindProjectsAsync(ids, ct)).Where(p => p.IsActive).ToArray();
            var stopped = await services.GetRequiredService<ProjectWorkGate>().ReadAsync(projects, ct);
            foreach (var project in projects)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await service.RefreshAsync(project, stopped.ContainsKey(project.Id), saved.GetValueOrDefault(project.Id),
                        sources.GetValueOrDefault(project.Id)?.Stamp ?? "empty", activated, ct);
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                { logger.LogWarning(error, "项目 {ProjectId} 未发布物料刷新未完成，保留上一次清单。", project.Id); }
            }
        }
    }
}
