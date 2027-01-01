using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

/// <summary>项目中心入口、只读及文件输出的统一边界；原有业务授权继续执行。</summary>
public sealed class ProjectCenterPermissionMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IPdmRepository repository)
    {
        var path = context.Request.Path.Value?.ToLowerInvariant() ?? "";
        var read = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
        var projectResource = Regex.Match(path, @"^/api/projects/[0-9a-f-]{36}/(.*)$");
        var resource = projectResource.Success ? projectResource.Groups[1].Value : "";
        var tab = projectResource.Success ? TabFor(resource) : TabForGlobal(path, read);
        // Release preflight is scoped to the requested package. The overview
        // and its independent read-only history remain under the BOM tab.
        if (resource.TrimEnd('/') == "u9-sync-blockers"
            && Guid.TryParse(context.Request.Query["releasePackageId"], out _)) tab = "release";
        var projectApi = projectResource.Success || tab is not null || path is "/api/release-packages" or "/api/documents/version-verifications"
            || path.StartsWith("/api/uploads/") || path.StartsWith("/api/project-file-uploads/");
        if (!projectApi || context.User.Identity?.IsAuthenticated != true) { await next(context); return; }
        var actor = context.User.Identity.Name ?? "";
        if (!Enum.TryParse<UserRole>(context.User.FindFirstValue(ClaimTypes.Role), out var role))
            throw new UnauthorizedAccessException("登录信息无效，请重新登录。");
        var permissions = string.Equals(TenantContext.Current?.Username, actor, StringComparison.OrdinalIgnoreCase)
            ? TenantContext.Current!.Permissions
            : await repository.GetUserPermissionsAsync(actor, role, context.RequestAborted);
        var projectId = await AuthorizationResource.ProjectAsync(context, repository);
        if (projectId is Guid target)
        {
            if (AuthorizationPolicy.TryGetRequestProjectGrant(target, actor, out var grant)) permissions = grant?.Permissions ?? new HashSet<string>();
            else
            {
                var resourceContext = await AuthorizationPolicy.CreateContextAsync(repository, target, actor, context.RequestAborted);
                permissions = resourceContext is null ? new HashSet<string>() : AuthorizationPolicy.Decisions(await repository.GetAuthorizationSettingsAsync(context.RequestAborted), resourceContext).Where(d => d.Allowed).Select(d => d.Permission).ToHashSet();
            }
        }
        bool Allows(string code) => permissions.Contains(code);
        void Require(string code, string message) { if (!Allows(code)) throw new UnauthorizedAccessException(message); }

        var useProductionFlowGrant = tab == "procurement" && projectId.HasValue
            && (!Allows(ProjectCenterPermissions.Tab(tab)) || !read && !Allows(ProjectCenterPermissions.Write))
            && Allows(PermissionCodes.ProjectContentView)
            && AuthorizationResource.TryProductionFlowRelease(context.Request, out _, out var productionAction)
            && (Allows(PermissionCodes.ProductionFlowControl) || productionAction is "control" or "control-preview" or ""
                && (Allows(PermissionCodes.ProductionTrackingManage) || Allows(PermissionCodes.ProductionPackageCancel)))
            && (productionAction != "movements" || await IsProductionFlowMovementAsync(context.Request));
        // 该专用授权只用于已核实所属项目的制造流程和所需的发布包读取。
        if (tab is not null && !useProductionFlowGrant)
            Require(ProjectCenterPermissions.Tab(tab), "当前账号无权查看此项目页签，请联系管理员核对权限中心配置。");

        // 查看标记与版本校验仅记录查阅状态，不修改业务内容。
        var readPost = HttpMethods.IsPost(context.Request.Method) && (resource.TrimEnd('/') == "procurement-tracking/sync"
            || Regex.IsMatch(resource, @"^opl/[0-9a-f-]{36}/view$") || path == "/api/documents/version-verifications"
            || Regex.IsMatch(path, @"^/api/release-packages/[0-9a-f-]{36}/drawing-review/[0-9a-f-]{36}/preview$"));
        var archive = resource == "release-preview-items/archive";
        var preview = context.Request.Query["preview"] == "true";
        var inlinePreview = preview && (resource.StartsWith("bom-files/") || resource.StartsWith("procurement-files/")
            || Regex.IsMatch(resource, @"^opl/[^/]+/attachments/[^/]+$") || path.StartsWith("/api/quality-inspections/"));
        var download = archive || context.Request.Query["download"] == "true"
            || !inlinePreview && (path.EndsWith("/download") || path.EndsWith("/content")
                || path.EndsWith("/file") && !resource.StartsWith("release-preview-items/")
                || Regex.IsMatch(resource, @"^opl/[^/]+/attachments/[^/]+$"));
        if (download) Require(ProjectCenterPermissions.Download, "当前账号仅允许在线查看，未开放文件下载。");
        if (path.EndsWith("/export") || resource == "export-metadata")
            Require(ProjectCenterPermissions.Export, "当前账号未开放数据导出。");
        // 钉钉绑定服务按所选项目和主项目核验独立权限，无需额外授予项目全部编辑权限。
        var projectDingTalkBinding = HttpMethods.IsPut(context.Request.Method) && resource.TrimEnd('/') == "dingtalk"
            || HttpMethods.IsPost(context.Request.Method) && resource.TrimEnd('/') is "dingtalk/binding-command" or "dingtalk/entry";
        // 批量编辑以主项目定位范围，计划服务对每个实际写入的子项目校验编辑权限。
        var childPlanBatch = HttpMethods.IsPost(context.Request.Method) && resource.TrimEnd('/') == "plan/child-schedules/preview"
            || HttpMethods.IsPut(context.Request.Method) && resource.TrimEnd('/') == "plan/child-schedules";
        if (!read && !readPost && !archive && !useProductionFlowGrant && !projectDingTalkBinding && !childPlanBatch)
        {
            if (HttpMethods.IsPost(context.Request.Method) && Regex.IsMatch(resource, @"^expense-requests/[0-9a-f-]{36}/decision/?$"))
                Require(PermissionCodes.ProjectExpenseApprove, "当前账号没有该项目的费用审批权限。");
            else if (HttpMethods.IsPost(context.Request.Method) && resource.TrimEnd('/') is "gallery/pin" or "gallery/unpin")
                Require(PermissionCodes.ProjectGalleryPin, "当前账号没有该项目的图库置顶权限。");
            else
                Require(ProjectCenterPermissions.Write, "当前账号仅允许查看项目资料，不能执行编辑或业务处理操作。");
        }
        await next(context);
    }

    private static async Task<bool> IsProductionFlowMovementAsync(HttpRequest request)
    {
        if (!request.HasJsonContentType()) return false;
        request.EnableBuffering();
        try
        {
            var movement = await request.ReadFromJsonAsync<RecordProductionMovement>(request.HttpContext.RequestAborted);
            return movement is not null && ProductionFlowRules.BatchControlKinds.Contains(movement.Kind);
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    private static string? TabFor(string resource)
    {
        var first = resource.Split('/')[0];
        return first switch
        {
            "risk-overview" or "short-term-goal" or "member-workload" => "overview",
            "contact-information" or "nameplate" or "position-members" or "dingtalk" or "work-control" => "information",
            "files" or "folders" => "files",
            "plan" => "project-plan", "opl" => "opl", "budget" => "budget", ProjectCenterPermissions.GalleryKey => ProjectCenterPermissions.GalleryKey,
            "validation-plan" or "quality-acceptance" or "quality-inspections" or "quality-upload-access" or "quality-inspection-uploads" => "validation-plan",
            "documents" or "folder-documents" or "document-relations" or "reference-tree" or "drawing-reviews" or "release-drawing-reviews" => "documents",
            "boms" or "bom-release-locks" or "bom-files" or "bom-source-data" or "bom-classification-check" or "bom-versions" or "bom-headers" or "u9-sync-blockers" or "u9-sync-history" => "bom",
            "release-packages" or "planned-outside-purchases" or "bom-finalizations" or "release-preview-items" or "manufacturing-bom-baselines" or "electrical-drawing-releases" => "release",
            "procurement-tracking" or "procurement-files" => "procurement",
            "audit" or "overview-records" or "record-audits" => "records",
            _ => null
        };
    }

    private static string? TabForGlobal(string path, bool read)
    {
        // 个人待办列表由业务通知权限和任务的实际项目、审批人范围控制。
        if (read && path is "/api/validation-plan-approval-tasks/mine" or "/api/validation-plan-approval-tasks/mine/") return null;
        if (Regex.IsMatch(path, @"^/api/release-packages/[0-9a-f-]{36}/drawing-review(?:/|$)")) return "documents";
        if (path.StartsWith("/api/documents/") || path.StartsWith("/api/drawing-reviews/")) return "documents";
        if (path.StartsWith("/api/release-packages/") || path.StartsWith("/api/approval-tasks/") && !path.EndsWith("/mine")) return "release";
        if (path.StartsWith("/api/validation-plan") || path.StartsWith("/api/quality-inspections/") || path.StartsWith("/api/quality-acceptance")) return "validation-plan";
        if (path.StartsWith("/api/production-tracking/releases/")) return "procurement";
        if (path.StartsWith("/api/browser-archives/")) return "documents";
        return null;
    }

    public static string PreviewContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif",
        _ => throw new UnauthorizedAccessException("此文件暂不支持在线预览，当前账号未开放下载，请联系资料负责人提供PDF或图片。")
    };
}
