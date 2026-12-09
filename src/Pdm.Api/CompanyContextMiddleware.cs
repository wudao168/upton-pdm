using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

internal sealed record VerifiedRequestAccount(UserAccount Account);
internal sealed class CompanyScopeUnavailableException(MySqlException inner)
    : Exception("暂时无法读取当前公司的权限范围，请稍后重试。", inner);

public sealed class CompanyContextMiddleware(RequestDelegate next)
{
    private static readonly HashSet<string> ProjectCodes = RolePermissionCatalog.Permissions.Where(p => p.Scope == "project").Select(p => p.Code).ToHashSet();

    public async Task InvokeAsync(HttpContext context, IPdmRepository repository, CompanySessionService companySessions)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }

        try
        {
            var username = context.User.Identity.Name ?? throw new UnauthorizedAccessException("登录信息无效。");
            var verified = context.Features.Get<VerifiedRequestAccount>()?.Account;
            var account = verified is not null && string.Equals(verified.Username, username, StringComparison.OrdinalIgnoreCase)
                ? verified : await repository.FindUserAsync(username, context.RequestAborted);
            if (account is null || !account.IsActive)
            {
                throw new UnauthorizedAccessException("账号不存在。");
            }
            AuthorizationSettings authorization;
            ResolvedCompanySession company;
            try
            {
                authorization = await repository.GetAuthorizationSettingsAsync(context.RequestAborted);
                company = await companySessions.ResolveAsync(account, context.Request.Headers["X-Company-Id"].FirstOrDefault(), context.RequestAborted, authorization);
            }
            catch (MySqlException error) when (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            {
                context.RequestAborted.ThrowIfCancellationRequested();
                if (!LoginSecurityStore.IsTransientReadFailure(error)) throw;
                throw new CompanyScopeUnavailableException(error);
            }
            var permissions = AuthorizationPolicy.PotentialPermissions(authorization, account, company.ActiveCompanyId);
            var tenant = new CurrentTenant(account.Id, company.ActiveCompanyId, company.PrimaryCompanyId, account.Username,
                account.EffectiveRoleCode, company.CrossCompanyView, permissions, account.EffectiveRoleCodes) { UserDisplayName = account.DisplayName, Authorization = authorization };
            context.Features.Set(company);
            TenantContext.Set(tenant);
        await ArchiveBatchPayloadLimit.ApplyAsync(context, repository);
            if (await AuthorizationResource.ProjectAsync(context, repository) is Guid projectId)
            {
                var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, account, authorization, context.RequestAborted);
                var isRead = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
                TenantContext.Set(tenant with
                {
                    ResourceProjectId = projectId, ReadResourceAuthorization = isRead ? grant : null, ResourceAuthorizationComputedForRead = isRead,
                    Permissions = permissions.Where(p => !ProjectCodes.Contains(p)).Concat(grant?.Permissions.Where(ProjectCodes.Contains) ?? []).ToHashSet()
                });
            }
        }
        catch (UnauthorizedAccessException exception)
        {
            TenantContext.Clear();
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { success = false, message = exception.Message }, context.RequestAborted);
            return;
        }

        try
        {
            await next(context);
        }
        finally
        {
            TenantContext.Clear();
        }
    }

}
