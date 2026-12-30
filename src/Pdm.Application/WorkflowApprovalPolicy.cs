using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class WorkflowApprovalPolicy
{
    // 流程指定的是单据级临时授权。只能与当前未签节点一起使用，不能并入全局或项目权限集合。
    public static bool Eligible(UserAccount? user, Project project) =>
        project.IsActive && EligibleInCompany(user, project.OrganizationId);

    public static bool EligibleInCompany(UserAccount? user, Guid? companyId) =>
        user is { IsActive: true } &&
        (companyId is not Guid company
            ? TenantContext.CompanyId is null
            : (TenantContext.CompanyId is null || TenantContext.CompanyId == company)
              && user.CompanyId == company);

    public static async Task<bool> EligibleAsync(IPdmRepository repository, Guid projectId, string actor, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(projectId, ct);
        return project is not null && Eligible(await repository.FindUserAsync(actor, ct), project);
    }

    // 已有通用签批继续适用于料号和发布。费用审批始终要求独立的费用权限。
    public static bool Allows(IReadOnlySet<string> permissions, string operation) =>
        permissions.Contains(operation)
        || (operation is PermissionCodes.MaterialCodeApprove or PermissionCodes.ReleaseNodeApprove)
            && permissions.Contains(PermissionCodes.ApprovalDecide);

    public static async Task<bool> CanAsync(IPdmRepository repository, Guid projectId, string actor, string operation, CancellationToken ct)
    {
        var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        return grant is not null && Allows(grant.Permissions, operation);
    }
}
