using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public sealed record UpdateU9ProcurementSettingsRequest(
    bool AutoSyncEnabled,
    int SyncIntervalMinutes,
    string QueryPath);
public sealed record ReadLiveProcurementListRequest(string[]? MaterialCodes);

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

        api.MapPost("/projects/{projectId:guid}/procurement-tracking/sync", async (
            Guid projectId, ReadLiveProcurementListRequest request, HttpContext context,
            U9ProcurementService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            try
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await service.ReadLiveListAsync(projectId, request.MaterialCodes, actor, role, ct));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Results.Problem(statusCode: StatusCodes.Status504GatewayTimeout,
                    title: "U9C 清单查询超时，已保留当前数据，请稍后重试。");
            }
            catch (HttpRequestException)
            {
                return Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                    title: "U9C 暂时无法连接，已保留当前数据，请稍后重试。");
            }
        });

        api.MapGet("/u9-procurement-sync/status", async (
            HttpContext context,
            U9ProcurementService service,
            IU9ProcurementRepository store,
            IU9SyncPolicyStore policies,
            TimeProvider clock,
            Upton.Pdm.Infrastructure.U9ScheduledSyncRuns runs,
            U9ProcurementSyncCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var settings = await service.GetSettingsAsync(actor, role, cancellationToken);
            var latestRun = await service.GetLatestRunAsync(cancellationToken);
            var recentRuns = await service.GetRecentRunsAsync(cancellationToken);
            var policy = await policies.ReadAsync("procurement", null, cancellationToken) ?? U9SyncPolicyDefaults.Procurement(settings);
            var now = clock.GetUtcNow();
            return Results.Ok(new
            {
                Settings = MapSettings(settings),
                LastSuccessAt = await runs.LastSuccessAsync(Upton.Pdm.Infrastructure.U9ScheduledSyncKind.Procurement, cancellationToken),
                LatestRun = latestRun is null ? null : MapRun(latestRun, coordinator.Progress(latestRun.Id)),
                RecentRuns = recentRuns.Select(run => MapRun(run, null)),
                NextActiveAt = settings.AutoSyncEnabled ? policy.Schedule.Next(
                    LastAttempt(await store.ListRunsAsync("ScheduledActive", 1, cancellationToken)), now) : null,
                NextOrdinaryAt = settings.AutoSyncEnabled ? policy.OrdinarySchedule.Next(
                    LastAttempt(await store.ListRunsAsync("ScheduledOrdinary", 1, cancellationToken)), now) : null
            });
        });

        api.MapGet("/u9-procurement-sync/scope", async (HttpContext context, U9ProcurementService service,
            IU9SyncPolicyStore policies, IPdmRepository repository, TimeProvider clock, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var settings = await service.GetSettingsAsync(actor, role, ct);
            var policy = await policies.ReadAsync("procurement", null, ct) ?? U9SyncPolicyDefaults.Procurement(settings);
            var headers = await repository.ListProjectHeadersAsync(ct);
            var now = clock.GetUtcNow();
            var active = ProcurementSyncScope.Select(headers, now, policy, "ScheduledActive", null).Length;
            var ordinary = ProcurementSyncScope.Select(headers, now, policy, "ScheduledOrdinary", null).Length;
            var all = ProcurementSyncScope.Select(headers, now, policy, "Full", null).Length;
            var dateEligible = ProcurementSyncScope.Select(headers, now, policy with { AutomaticStartProjectCode = null }, "Manual", null).Length;
            return Results.Ok(new
            {
                Active = active, Ordinary = ordinary, Historical = all - dateEligible,
                ExcludedByStartProject = dateEligible - active - ordinary, StartProjectCode = policy.AutomaticStartProjectCode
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
            IPdmRepository repository,
            IU9ProcurementRepository store,
            IU9SyncPolicyStore policies,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var settings = await service.GetSettingsAsync(actor, role, cancellationToken);
            var projectCode = context.Request.Query["projectCode"].ToString().Trim();
            var mode = context.Request.Query["mode"].ToString();
            var trigger = projectCode.Length > 0 ? "Project" : mode == "full" ? "Full" : "Manual";
            var documentBand = 0;
            int? documentDays = null;
            if (mode == "resume" && projectCode.Length == 0)
            {
                var latest = await service.GetLatestRunAsync(cancellationToken);
                if (latest is null || !CanResume(latest) || latest.Id.ToString() != context.Request.Query["runId"].ToString())
                    return Results.Conflict(new { Message = "可续跑的同步记录已变化，请刷新状态后再试。" });
                trigger = latest.TriggerKind;
                documentBand = latest.DocumentBand;
                if (documentBand > 0 && await store.LastDocumentCheckAsync(trigger, 3, cancellationToken) is not null)
                {
                    var policy = await policies.ReadAsync("procurement", null, cancellationToken) ?? U9SyncPolicyDefaults.Procurement(settings);
                    documentDays = policy.DocumentDays(documentBand);
                }
            }
            if (projectCode.Length > 0)
            {
                var headers = await repository.ListProjectHeadersAsync(cancellationToken);
                var projects = headers.Where(item =>
                    item.IsActive && string.Equals(item.Code, projectCode, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (projects.Length != 1 || projects[0].OrganizationId != TenantContext.CompanyId ||
                    !await repository.HasProjectReadAccessAsync(projects[0].Id, actor, role, cancellationToken))
                    throw new PdmNotFoundException("未找到当前公司中可查看的启用项目。");
                var selected = projects[0];
                var family = selected.RootProjectId ?? selected.ParentProjectId ?? selected.Id;
                foreach (var related in headers.Where(item => item.IsActive && item.Id != selected.Id &&
                    item.OrganizationId == selected.OrganizationId && (item.RootProjectId ?? item.ParentProjectId ?? item.Id) == family))
                    if (!await repository.HasProjectReadAccessAsync(related.Id, actor, role, cancellationToken))
                        throw new UnauthorizedAccessException("当前账号无法查看该项目组的全部启用项目，请由具备项目组权限的人员补查。");
            }
            if (!coordinator.TryStart(actor, trigger, projectCode, documentDays, documentBand))
                return Results.Conflict(new { Message = "项目采购与出入库同步正在运行，请稍后刷新状态。" });
            return Results.Accepted("/api/u9-procurement-sync/status", new { Message = "U9C 项目采购与出入库同步已在后台启动。" });
        });
    }

    private static DateTimeOffset? LastAttempt(IReadOnlyList<U9ProcurementSyncRun> runs) =>
        runs.FirstOrDefault() is { } run ? run.CompletedAt ?? run.StartedAt : null;

    private static bool CanResume(U9ProcurementSyncRun run) =>
        run.Status is U9InventorySyncStatus.Failed or U9InventorySyncStatus.Interrupted &&
        run.TriggerKind is "Manual" or "Full" or "ScheduledActive" or "ScheduledOrdinary";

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
        CanResume = CanResume(run),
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
