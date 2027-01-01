using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public sealed record UpdateU9ProcurementSettingsRequest(
    bool AutoSyncEnabled,
    int SyncIntervalMinutes,
    string QueryPath);

public static class ProcurementEndpointExtensions
{
    public static void MapPdmProcurementEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/projects/{projectId:guid}/procurement-tracking", async (
            Guid projectId,
            HttpContext context,
            U9ProcurementService service,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (context.Request.Query["manufacturingVersionOnly"] == "true")
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(new { ManufacturingVersion = await service.ReadManufacturingVersionAsync(projectId, actor, role, cancellationToken) });
            }
            return Results.Ok(await service.ListProjectAsync(projectId, actor, role, cancellationToken));
        });

        api.MapPut("/projects/{projectId:guid}/procurement-tracking/returns", async (
            Guid projectId, ProcurementReturnReviewRequest request, HttpContext context,
            U9ProcurementService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await service.SaveReturnReviewAsync(projectId, request, actor, role, ct);
            return Results.NoContent();
        });

        api.MapGet("/projects/{projectId:guid}/procurement-files", async (Guid projectId, string materialCode, HttpContext context, U9ProcurementService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ListPublishedFilesAsync(projectId, materialCode, actor, role, ct));
        });

        api.MapGet("/projects/{projectId:guid}/procurement-files/{fileId:guid}/file", async (Guid projectId, Guid fileId, string materialCode, HttpContext context, U9ProcurementService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var download = await service.DownloadPublishedFileAsync(projectId, materialCode, fileId, actor, role, ct);
            var preview = context.Request.Query["preview"] == "true";
            return Results.File(download.Content, preview ? ProjectCenterPermissionMiddleware.PreviewContentType(download.Attachment.OriginalFileName) : Path.GetExtension(download.Attachment.OriginalFileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "application/octet-stream", preview ? null : download.Attachment.OriginalFileName, enableRangeProcessing: true);
        });

        // 旧客户端收到地址后会重查项目备料明细，继续支持该调用顺序。
        api.MapPost("/projects/{projectId:guid}/procurement-tracking/refresh", async (
            Guid projectId,
            HttpContext context,
            U9ProcurementService service,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await service.DemandProjectViewAsync(projectId, actor, role, cancellationToken);
            return Results.Accepted($"/api/projects/{projectId}/procurement-tracking", new { Message = "正在重新读取当前项目备料状态。" });
        });

        api.MapGet("/u9-procurement-sync/status", async (
            HttpContext context,
            U9ProcurementService service,
            Upton.Pdm.Infrastructure.U9ScheduledSyncRuns runs,
            U9ProcurementSyncCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var settings = await service.GetSettingsAsync(actor, role, cancellationToken);
            var latestRun = await service.GetLatestRunAsync(cancellationToken);
            return Results.Ok(new
            {
                Settings = MapSettings(settings),
                LastSuccessAt = await runs.LastSuccessAsync(Upton.Pdm.Infrastructure.U9ScheduledSyncKind.Procurement, cancellationToken),
                LatestRun = latestRun is null ? null : MapRun(latestRun, coordinator.Progress(latestRun.Id))
            });
        });

        api.MapPut("/u9-procurement-sync/settings", async (
            UpdateU9ProcurementSettingsRequest request,
            HttpContext context,
            U9ProcurementService service,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapSettings(await service.UpdateSettingsAsync(
                request.AutoSyncEnabled, request.SyncIntervalMinutes, request.QueryPath,
                actor, role, cancellationToken)));
        });

        api.MapPost("/u9-procurement-sync/run", async (
            HttpContext context,
            U9ProcurementService service,
            U9ProcurementSyncCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            _ = await service.GetSettingsAsync(actor, role, cancellationToken);
            if (!coordinator.TryStart(actor, "Manual"))
                return Results.Conflict(new { Message = "项目采购与出入库同步正在运行，请稍后刷新状态。" });
            return Results.Accepted("/api/u9-procurement-sync/status", new { Message = "U9C 项目采购与出入库同步已在后台启动。" });
        });
    }

    private static object MapSettings(U9ProcurementSyncSettings settings) => new
    {
        settings.AutoSyncEnabled,
        settings.SyncIntervalMinutes,
        settings.QueryPath,
        settings.UpdatedBy,
        settings.UpdatedAt
    };

    private static object MapRun(U9ProcurementSyncRun run, U9ProcurementProgress? progress) => new
    {
        Progress = progress ?? run.SavedProgress,
        run.Id,
        run.TriggerKind,
        Status = run.Status.ToString(),
        run.SourceRowCount,
        run.StoredRowCount,
        run.ProjectCount,
        run.LastError,
        run.StartedAt,
        run.CompletedAt
    };

    private static (string Actor, UserRole Role) CurrentUser(ClaimsPrincipal principal)
    {
        var actor = principal.Identity?.Name ?? throw new UnauthorizedAccessException("登录信息无效。 ");
        var roleValue = principal.FindFirstValue(ClaimTypes.Role) ?? throw new UnauthorizedAccessException("角色信息无效。 ");
        return (actor, Enum.Parse<UserRole>(roleValue));
    }
}
