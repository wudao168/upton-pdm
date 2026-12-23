using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record UserDeletionMembership(Guid UnitId, string Name);
public sealed record UserOrganizationReference(Guid UnitId, string Name, Guid CompanyId, bool IsManager, bool IsPrimary);
public sealed record UserDeletionReadiness(string? Reason, IReadOnlyList<UserDeletionMembership> Memberships, bool NeedsReferenceCheck = false)
{
    public static UserDeletionReadiness Blocked(string reason) => new(reason, []);
}
public sealed record UserAccountOperations(bool CanDeactivate, string? DeactivateReason, bool CanDelete, string? DeleteReason,
    IReadOnlyList<UserDeletionMembership>? DeleteMemberships = null, bool CanCheckDelete = false);
public sealed record ManagedAccountCompanyScope(Guid CompanyId, bool CrossCompanyView, IReadOnlyList<Guid> AccessibleCompanyIds);
public sealed record ManagedUserEditActor(string Username, Guid? CompanyId)
{
    public ManagedAccountCompanyScope? Scope { get; init; }
}

public static class UserAccountAdministration
{
    public static Guid? ManagedCompanyId => TenantContext.CompanyId;

    public static string? OrganizationClearBlocker(Guid? companyId, IReadOnlyList<UserOrganizationReference> references)
    {
        if (references.Any(reference => reference.CompanyId != companyId))
            return "该账号仍被其他公司的组织关系引用，请先核对人员归属。";
        var manager = references.FirstOrDefault(reference => reference.IsManager);
        return manager is null ? null : $"该账号仍是「{manager.Name}」的{(manager.IsPrimary ? "主负责人" : "协同负责人")}，请先在组织关系中完成交接。";
    }

    public static UserDeletionReadiness OrganizationDeletionReadiness(UserAccount target, bool canClearMemberships,
        IReadOnlyList<UserOrganizationReference> references, bool checkMembershipReferences = true)
    {
        if (OrganizationClearBlocker(target.CompanyId, references) is { } blocker) return UserDeletionReadiness.Blocked(blocker);
        if (!canClearMemberships && references.Count > 0)
            return UserDeletionReadiness.Blocked("该账号仍有部门归属，请由有权限的人员先清除部门归属。");
        if (!checkMembershipReferences && references.Count > 0) return new(null, [], NeedsReferenceCheck: true);
        return new(null, references.Select(reference => new UserDeletionMembership(reference.UnitId, reference.Name)).ToArray());
    }

    public static void RequireConfirmedMemberships(UserDeletionReadiness readiness, IReadOnlyList<Guid>? confirmedUnitIds)
    {
        if (readiness.Reason is { } blocker) throw new PdmRuleException(blocker);
        if (confirmedUnitIds is null || confirmedUnitIds.Count == 0)
        {
            if (readiness.Memberships.Count > 0) throw new PdmRuleException("确认解除部门归属后才能删除此账号。");
        }
        else if (!readiness.Memberships.Select(membership => membership.UnitId).ToHashSet().SetEquals(confirmedUnitIds))
            throw new PdmConflictException("部门归属已变化，请刷新并重新确认。");
    }

    public static bool Allows(AuthorizationSettings settings, UserAccount actor, Guid? companyId, string permission) =>
        companyId is Guid company
        && (actor.CompanyId == company || CanManagePlatform(settings, actor))
        && AuthorizationPolicy.GlobalAllows(settings, actor, company, permission);

    private static string? GetBlockReason(AuthorizationSettings settings, IReadOnlyList<UserAccount> accounts, UserAccount actor, UserAccount target,
        bool delete, bool allowAlreadyInactive = false)
    {
        if (actor.Id == target.Id) return delete ? "不能删除当前登录账号。" : "不能停用当前登录账号。";
        if (CanManagePlatform(settings, target with { IsActive = true }) && !Allows(settings, actor, target.CompanyId, AuthorizationActions.PlatformManage))
            return "该账号具有平台管理权限，请由具备平台管理权限的管理员操作。";
        if (!delete && !target.IsActive && !allowAlreadyInactive) return "该账号已停用。";
        if (CanManagePermissions(settings, target) && !accounts.Any(user => user.Id != target.Id && CanManagePermissions(settings, user)))
            return "至少保留一位启用且能管理权限的人员。";
        if (delete && settings.Assignments.Any(item => string.Equals(item.Username, target.Username, StringComparison.OrdinalIgnoreCase)))
            return "该账号仍有权限中心的个人授权，请先核对授权范围。";
        return null;
    }

    public static UserAccount RequireOperation(AuthorizationSettings settings, IReadOnlyList<UserAccount> accounts,
        string actorName, string username, Guid? companyId, bool delete)
    {
        var permission = delete ? PermissionCodes.UserDelete : PermissionCodes.UserDeactivate;
        var actor = accounts.FirstOrDefault(user => string.Equals(user.Username, actorName, StringComparison.OrdinalIgnoreCase));
        if (actor is null || !Allows(settings, actor, companyId, permission))
            throw new UnauthorizedAccessException(delete ? "当前账号没有删除用户的权限。" : "当前账号没有停用用户的权限。");
        var target = accounts.FirstOrDefault(user => user.CompanyId == companyId && string.Equals(user.Username, username.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new PdmNotFoundException("当前公司内没有该账号。");
        if (GetBlockReason(settings, accounts, actor, target, delete, allowAlreadyInactive: true) is { } reason)
            throw new PdmRuleException(reason);
        return target;
    }

    public static bool RequireEdit(AuthorizationSettings settings, IReadOnlyList<UserAccount> accounts, ManagedUserEditActor actor,
        string username, UserRole role, string roleCode, IReadOnlyList<string> roleCodes, bool isActive, IReadOnlyCollection<Guid>? previousScope)
    {
        var current = accounts.FirstOrDefault(user => string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase))
            ?? throw new PdmNotFoundException("用户不存在。");
        if (current.IsActive && !isActive) RequireOperation(settings, accounts, actor.Username, username, actor.CompanyId, false);
        var candidate = current with { Role = role, RoleCode = roleCode, RoleCodes = roleCodes, IsActive = isActive, CompanyId = actor.Scope?.CompanyId ?? current.CompanyId };
        var access = new ManagedAccountAccess(settings, accounts, actor.Username, actor.CompanyId);
        var writeScope = access.RequireSave(current, candidate, actor.Scope, previousScope);
        if (!accounts.Select(user => user.Id == current.Id ? candidate : user).Any(user => CanManagePermissions(settings, user)))
            throw new PdmRuleException("至少保留一位启用且能管理权限的人员。");
        return writeScope;
    }

    public static async Task<IReadOnlyDictionary<string, UserAccountOperations>> ListOperationsAsync(IPdmRepository repository,
        AuthorizationSettings settings, IReadOnlyList<UserAccount> accounts, UserAccount actor, Guid? companyId,
        bool checkDeleteReferences, CancellationToken ct, string? deletionUsername = null)
    {
        var canDeactivate = Allows(settings, actor, companyId, PermissionCodes.UserDeactivate);
        var canDelete = Allows(settings, actor, companyId, PermissionCodes.UserDelete);
        var canClearMemberships = Allows(settings, actor, companyId, PermissionCodes.OrganizationSettingsManage);
        if (!canDeactivate && !canDelete) return new Dictionary<string, UserAccountOperations>();

        var users = accounts.Where(user => user.CompanyId == companyId
            && (deletionUsername is null || string.Equals(deletionUsername, user.Username, StringComparison.OrdinalIgnoreCase))).ToArray();
        var deleteReasons = canDelete ? users.ToDictionary(user => user.Username, user => GetBlockReason(settings, accounts, actor, user, true), StringComparer.OrdinalIgnoreCase) : null;
        var readiness = checkDeleteReferences && deleteReasons is not null
            ? await repository.GetUserDeletionReadinessAsync(users.Where(user => deleteReasons[user.Username] is null).ToArray(),
                canClearMemberships, deletionUsername is not null, ct)
            : new Dictionary<string, UserDeletionReadiness>();
        return users.ToDictionary(user => user.Username, user =>
        {
            var deactivateReason = canDeactivate ? GetBlockReason(settings, accounts, actor, user, false) : null;
            var userReadiness = readiness.GetValueOrDefault(user.Username);
            var deleteReason = deleteReasons?.GetValueOrDefault(user.Username) ?? userReadiness?.Reason;
            var needsCheck = userReadiness?.NeedsReferenceCheck == true && deleteReason is null;
            return new UserAccountOperations(canDeactivate && deactivateReason is null, deactivateReason,
                canDelete && userReadiness is not null && deleteReason is null && !needsCheck, deleteReason,
                needsCheck ? null : userReadiness?.Memberships, needsCheck);
        }, StringComparer.OrdinalIgnoreCase);
    }

    private static bool CanManagePermissions(AuthorizationSettings settings, UserAccount user) =>
        AuthorizationPolicy.GlobalAllows(settings, user, user.CompanyId, PermissionCodes.RoleSettingsView)
        && AuthorizationPolicy.GlobalAllows(settings, user, user.CompanyId, PermissionCodes.RoleSettingsEdit);

    private static bool CanManagePlatform(AuthorizationSettings settings, UserAccount user) =>
        AuthorizationPolicy.GlobalAllows(settings, user, user.CompanyId, AuthorizationActions.PlatformManage);
}
