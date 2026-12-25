using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

/// <summary>目录注册的操作自动接入接口校验；原业务、目录和流程校验继续执行。</summary>
public sealed class FunctionPermissionMiddleware(RequestDelegate next)
{
    private static readonly (PermissionDefinition Permission, FunctionRoute Route, Regex Pattern)[] Operations = RolePermissionCatalog.Permissions
        .SelectMany(permission => permission.Routes.Select(route => (permission, route, new Regex("^" + string.Join("/", route.Path.Split('/').Select(segment => segment.StartsWith('{') ? "[^/]+" : Regex.Escape(segment))) + "/?$", RegexOptions.Compiled | RegexOptions.IgnoreCase))))
        .ToArray();
    private static readonly (PermissionDefinition Permission, FunctionRoute Route, Regex Pattern)[] HandlerAuthorizedOperations =
        Operations.Where(item => item.Route.ProjectAuthorizedByHandler).ToArray();

    internal static bool ProjectAuthorizedByHandler(HttpRequest request) =>
        HandlerAuthorizedOperations.Any(item => item.Route.Method == request.Method && item.Pattern.IsMatch(request.Path.Value ?? ""));

    public async Task InvokeAsync(HttpContext context, IPdmRepository repository)
    {
        var permission = context.GetEndpoint()?.Metadata.GetMetadata<PermissionDefinition>()
            ?? Operations.FirstOrDefault(item => item.Route.Method == context.Request.Method && item.Pattern.IsMatch(context.Request.Path.Value ?? "")).Permission;
        if (permission is not null)
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (permission.Code == "project.opl.download" && context.Request.Query["preview"] == "true") { await next(context); return; }
            var actor = context.User.Identity.Name ?? "";
            if (string.IsNullOrWhiteSpace(actor) || !Enum.TryParse<UserRole>(context.User.FindFirstValue(ClaimTypes.Role), out var role))
                throw new UnauthorizedAccessException("当前登录身份不能执行此功能，请使用有效的业务账号登录。");
            if (permission.Code == PermissionCodes.ReleaseNodeApprove)
            {
                if (await AuthorizationResource.ProjectAsync(context, repository) is not Guid releaseProject
                    || !await WorkflowApprovalPolicy.CanAsync(repository, releaseProject, actor, permission.Code, context.RequestAborted))
                    throw new UnauthorizedAccessException("当前账号没有该项目的发布节点审批权限。");
                await next(context);
                return;
            }
            // 仅在现有发布包的实际类别为计划外购买时，使用独立操作授权。业务层复核项目范围和本人身份。
            if (permission.Code is "release.submit" or "release.withdraw" or "release.delete"
                && Guid.TryParse(context.Request.RouteValues["releasePackageId"]?.ToString(), out var id)
                && (await repository.FindReleasePackageAsync(id, context.RequestAborted))?.Scope == ReleaseScope.PlannedOutsidePurchase)
            {
                await next(context);
                return;
            }
            // 电气专用授权仅复用发布列表及五个草稿流程入口，其他通用发布接口仍要求原权限。
            if (ElectricalReleasePermissions.ForOperation(permission.Code) is { } electrical
                && (electrical != ElectricalReleasePermissions.View
                    || (HttpMethods.IsGet(context.Request.Method)
                        && context.Request.Path.Value?.TrimEnd('/').EndsWith("/release-packages", StringComparison.OrdinalIgnoreCase) == true))
                && await AuthorizationResource.ProjectAsync(context, repository) is Guid packageProject
                && (await AuthorizationPolicy.ReadProjectGrantAsync(repository, packageProject, actor, context.RequestAborted))?.Allows(electrical) == true)
            {
                // 业务服务按实际项目、包类别和当前状态复核操作，列表按包类别过滤。
                await next(context);
                return;
            }
            if (!await repository.HasUserPermissionAsync(actor, role, permission.Code, context.RequestAborted)) throw new UnauthorizedAccessException("当前角色未授权此功能操作，请联系管理员核对功能权限。");
            var projectId = permission.Scope == "project" ? await AuthorizationResource.ProjectAsync(context, repository) : null;
            if (projectId is Guid target) await ProjectPermissionPolicy.RequireAsync(repository, target, actor, role, permission.Code, context.RequestAborted);
        }
        await next(context);
    }
}
