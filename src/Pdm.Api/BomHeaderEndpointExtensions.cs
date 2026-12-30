using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class BomHeaderEndpointExtensions
{
    public static void MapPdmBomHeaderEndpoints(this WebApplication app)
    {
        var history = app.MapGroup("/api/materials/bom-headers/history").RequireAuthorization();
        history.MapPost("/targets", async (HistoryScope scope, HistoricalBomService service, HttpContext ctx, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(ctx.User);
            return Results.Ok(new { batchSize = HistoricalBomService.BatchSize,
                projects = await service.TargetsAsync(scope.CompanyId, scope.ProjectId, actor, role, ct) });
        });
        foreach (var action in new[] { "preview", "confirm" })
            history.MapPost("/" + action, async (HistoricalBomRequest body, HistoricalBomService service, HttpContext ctx, CancellationToken ct) =>
            {
                var (actor, role) = CurrentUser(ctx.User);
                return Results.Ok(await service.RunAsync(body, action == "confirm", actor, role, ct));
            });
        var api = app.MapGroup("/api/projects/{projectId:guid}/bom-headers").RequireAuthorization();
        api.MapGet("/overview", async (Guid projectId, HttpContext context, BomHeaderService service, ILogger<BomHeaderService> logger, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var rows = await service.ReadHierarchyAsync(projectId, actor, role, ct);
            foreach (var row in rows.Where(row => row.DiagnosticError is not null)) logger.LogError(row.DiagnosticError, "BOM层级摘要读取失败，项目 {ProjectId}", row.ProjectId);
            return Results.Ok(rows);
        });
        api.MapGet("", async (Guid projectId, HttpContext context, BomHeaderService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ListAsync(projectId, actor, role, cancellationToken));
        });
        api.MapPut("/{kind}/material", async (Guid projectId, string kind, BindBomHeaderMaterialRequest request, HttpContext context, BomHeaderService service, CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse<ProjectBomHeaderKind>(kind, true, out var parsed)) return Results.BadRequest(new { message = "BOM层级类型无效。" });
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.BindMaterialAsync(projectId, parsed, request.MaterialId, request.ExpectedRowVersion, actor, role, cancellationToken));
        });
        api.MapPost("/apply-master", async (Guid projectId, ApplyMasterRequest request, HttpContext context, BomHeaderService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ApplyMasterAsync(projectId, request.IncludeChildren, actor, role, ct));
        });
        // 原整树接口会提前申请三类料号，旧客户端须刷新后明确选择申请范围。
        api.MapPost("/generate-hierarchy", () => Results.Json(new { message = "请刷新页面，使用多级总览中的一级料号申请。" }, statusCode: StatusCodes.Status410Gone));
        api.MapPost("/{kind}/retry-automatic", async (Guid projectId, string kind, RetryBomHeaderRequest request, HttpContext context, BomHeaderService service, CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse<ProjectBomHeaderKind>(kind, true, out var parsed) || !Enum.IsDefined(parsed)) return Results.BadRequest(new { message = "BOM层级类型无效。" });
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.RetryAutomaticAsync(projectId, parsed, request.ApplicationId,
                request.ExpectedRowVersion, request.Confirmation, actor, role, cancellationToken));
        });
        api.MapPost("/{kind}/u9-preview", async (Guid projectId, string kind, HttpContext context, ProjectBomU9SyncService service, CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse<ProjectBomHeaderKind>(kind, true, out var parsed)) return Results.BadRequest(new { message = "BOM层级类型无效。" });
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.PreviewAsync(projectId, parsed, actor, role, cancellationToken));
        });
        api.MapPost("/{kind}/u9-execute", async (Guid projectId, string kind, ProjectBomU9ExecuteRequest request, HttpContext context, ProjectBomU9SyncService service, CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse<ProjectBomHeaderKind>(kind, true, out var parsed)) return Results.BadRequest(new { message = "BOM层级类型无效。" });
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ExecuteAsync(
                projectId, parsed, request.RequestSha256, request.Confirmation,
                actor, role, cancellationToken));
        });
        api.MapPost("/electrical/historical-create-preview", async (Guid projectId, HistoricalElectricalBomCreationRequest request,
            HttpContext context, ProjectBomU9SyncService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.PreviewHistoricalElectricalCreationAsync(projectId, request, actor, role, ct));
        });
        api.MapPost("/electrical/historical-create-execute", async (Guid projectId, HistoricalElectricalCreationExecution request,
            HttpContext context, ProjectBomU9SyncService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ExecuteHistoricalElectricalCreationAsync(projectId, request.Command,
                request.RequestSha256, request.Confirmation, actor, role, ct));
        });
    }

    internal static (string Actor, UserRole Role) CurrentUser(ClaimsPrincipal principal)
    {
        var actor = principal.Identity?.Name ?? throw new UnauthorizedAccessException("未登录。");
        var roleText = principal.FindFirst(ClaimTypes.Role)?.Value ?? principal.FindFirst("role")?.Value;
        var role = Enum.TryParse<UserRole>(roleText, true, out var parsed) ? parsed : UserRole.Engineer;
        return (actor, role);
    }

    private sealed record HistoryScope(Guid CompanyId, Guid? ProjectId);
    private sealed record ApplyMasterRequest(bool IncludeChildren);
    private sealed record BindBomHeaderMaterialRequest(Guid MaterialId, long ExpectedRowVersion);
    private sealed record RetryBomHeaderRequest(Guid ApplicationId, long ExpectedRowVersion, string Confirmation);
    private sealed record ProjectBomU9ExecuteRequest(string RequestSha256, string Confirmation);
    private sealed record HistoricalElectricalCreationExecution(HistoricalElectricalBomCreationRequest Command,
        string RequestSha256, string Confirmation);
}
