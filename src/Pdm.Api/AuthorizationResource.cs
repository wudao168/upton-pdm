using System.Text.Json;
using System.Text.RegularExpressions;
using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

internal static class AuthorizationResource
{
    private static readonly Regex ProductionFlowReleasePath = new(
        @"^/api/production-tracking/releases/([0-9a-f-]{36})(?:/([^/]+))?/?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static bool TryProductionFlowRelease(HttpRequest request, out Guid releaseId, out string action)
    {
        var match = ProductionFlowReleasePath.Match(request.Path.Value ?? "");
        action = match.Groups[2].Value.ToLowerInvariant();
        if (!Guid.TryParse(match.Groups[1].Value, out releaseId)) return false;
        return HttpMethods.IsGet(request.Method) && action is "" or "actions" or "batch-control-actions"
            || HttpMethods.IsPost(request.Method) && action is "batch-controls" or "cancel-unassigned-demand" or "movements" or "control-preview" or "control";
    }

    public static async Task<Guid?> ProjectAsync(HttpContext http, IPdmRepository repository)
    {
        const string key = "authorization.resource.project";
        if (http.Items.TryGetValue(key, out var cached)) return cached as Guid?;
        if (TryProductionFlowRelease(http.Request, out var flowRelease, out _))
        {
            var project = (await repository.FindReleasePackageAsync(flowRelease, http.RequestAborted))?.ProjectId;
            http.Items[key] = project;
            return project;
        }
        // 这类操作由业务入口从实际资源读取归属。项目查询参数和表单字段无法确定资源归属。
        if (FunctionPermissionMiddleware.ProjectAuthorizedByHandler(http.Request))
        {
            http.Items[key] = null;
            return null;
        }
        var ct = http.RequestAborted;
        var path = http.Request.Path.Value ?? "";
        Guid? id = null;
        Guid? Route(string name) => Guid.TryParse(http.Request.RouteValues.GetValueOrDefault(name)?.ToString(), out var value) ? value : null;
        id = Route("projectId");
        var match = Regex.Match(path, @"^/api/(projects|documents|drawing-reviews|release-packages|approval-tasks)/([0-9a-f-]{36})(/|$)", RegexOptions.IgnoreCase);
        if (id is null && match.Success && Guid.TryParse(match.Groups[2].Value, out var value))
            id = match.Groups[1].Value.ToLowerInvariant() switch
            {
                "projects" => value,
                "documents" => (await repository.FindDocumentIncludingDeletedAsync(value, ct))?.ProjectId,
                "drawing-reviews" => (await repository.FindDrawingReviewPackageAsync(value, ct))?.ProjectId,
                "release-packages" => (await repository.FindReleasePackageAsync(value, ct))?.ProjectId,
                "approval-tasks" => (await repository.FindReleasePackageByApprovalTaskAsync(value, ct))?.ProjectId,
                _ => null
            };
        if (id is null && Route("documentId") is Guid document) id = (await repository.FindDocumentIncludingDeletedAsync(document, ct))?.ProjectId;
        if (id is null && Route("releasePackageId") is Guid package) id = (await repository.FindReleasePackageAsync(package, ct))?.ProjectId;
        if (id is null && Guid.TryParse(http.Request.Query["projectId"], out var query)) id = query;
        if (id is null && http.Request.ContentLength != 0 && http.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            http.Request.EnableBuffering();
            try
            {
                using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
                if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("projectId", out var field) && field.ValueKind == JsonValueKind.String && Guid.TryParse(field.GetString(), out var bodyProject)) id = bodyProject;
            }
            catch (JsonException) { throw new PdmRuleException("请求内容格式无效，请刷新页面后重试。"); }
            finally { http.Request.Body.Position = 0; }
        }
        http.Items[key] = id;
        return id;
    }
}
