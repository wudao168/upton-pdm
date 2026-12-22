using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class ProjectWorkbenchEndpointExtensions
{
    public static void MapProjectWorkbenchEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/project-report", async (HttpContext context, ProjectReportingService service, ProjectReportingSnapshots snapshots, bool? refresh, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var report = await snapshots.ReadAsync(service, Actor(context), Role(context), refresh == true, context.Response, ct);
            return report is null ? Results.Json(new { message = "项目报表暂时无法生成，请稍后刷新重试。" }, statusCode: StatusCodes.Status503ServiceUnavailable) : Results.Ok(report);
        });
        api.MapGet("/project-report/boards", async (HttpContext context, ProjectReportingService service,
            ProjectReportingSnapshots snapshots, TimeProvider clock, bool? refresh, string? period, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (period is not (null or "current" or "previous"))
                return Results.BadRequest(new { message = "请选择本周或上周。" });
            var report = await snapshots.ReadAsync(service, Actor(context), Role(context), refresh == true, context.Response, ct);
            return report is null
                ? Results.Json(new { message = "看板数据暂时无法生成，请稍后刷新重试。" }, statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(ProjectReportBoards.Build(report, clock.GetUtcNow(), period == "previous"));
        }).WithMetadata(RolePermissionCatalog.Permissions.Single(permission => permission.Code == AuthorizationActions.ProjectReporting));
        api.MapGet("/project-calendar", async (HttpContext context, ProjectWorkbenchService service, CancellationToken ct) =>
            Results.Ok(await service.GetAsync(null, Actor(context), Role(context), ct, calendarOnly: true)));
        api.MapGet("/workbench", async (string? view, string? scope, bool? summaryOnly, Guid? projectId, HttpContext context, ProjectWorkbenchService service, CancellationToken ct) =>
            Results.Ok(await service.GetAsync(view, Actor(context), Role(context), ct, scope, summaryOnly ?? false, projectId)));
        api.MapGet("/projects/{projectId:guid}/short-term-goal", ProjectShortTermGoalEndpoints.ReadAsync);
        api.MapPut("/projects/{projectId:guid}/short-term-goal", ProjectShortTermGoalEndpoints.SaveAsync);
        api.MapGet("/projects/{projectId:guid}/risk-overview", async (Guid projectId, HttpContext context, ProjectWorkbenchService service, CancellationToken ct) =>
            Results.Ok(await service.GetRiskOverviewAsync(projectId, Actor(context), Role(context), ct)));
        api.MapGet("/projects/{projectId:guid}/member-workload", async (Guid projectId, HttpContext context,
            IPdmRepository repository, IProjectPlanningRepository plans, IProjectOplRepository opl, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await new ProjectMemberWorkload(repository, plans, opl).ReadAsync(projectId, Actor(context), ct));
        });
        api.MapGet("/projects/{projectId:guid}/release-packages/change-overview", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
            Results.Ok(await new ProjectReleaseChangeOverview(repository).ReadAsync(projectId, Actor(context), Role(context), ct)));
    }
    private static string Actor(HttpContext context) => context.User.Identity?.Name ?? throw new UnauthorizedAccessException("登录信息无效。");
    private static UserRole Role(HttpContext context) => Enum.Parse<UserRole>(context.User.FindFirstValue(ClaimTypes.Role) ?? throw new UnauthorizedAccessException("角色信息无效。"));
}
