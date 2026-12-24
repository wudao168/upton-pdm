using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ManagedAccountAccessRow(string Username, bool CanViewAccount, bool CanEditAccount, bool CanResetPassword, bool CanEditMemberships)
{
    public IReadOnlyList<string>? RoleNames { get; init; }
    public bool CanClearMemberships { get; init; }
}
public sealed record ManagedAccountAccessDirectory(Guid CompanyId, bool CanCreateAccount, IReadOnlyList<string> AssignableRoleCodes,
    IReadOnlyList<ManagedAccountAccessRow> Accounts, IReadOnlyList<Guid> ManageableCompanyIds, IReadOnlyList<Guid> AdjustableScopeCompanyIds)
{
    public CompanyPasswordChangeSchedule? PasswordChangeSchedule { get; init; }
}

public sealed record CompanyPasswordChangeSchedule(long Version, long AccountCount, long PendingCount)
{
    public bool ShouldUpdate(bool enabled, long expectedVersion)
    {
        if (Version != expectedVersion) throw new PdmConflictException("改密要求已变化，请核对后重试。");
        return AccountCount > 0 && enabled != (PendingCount > 0);
    }
}

public sealed class ManagedAccountAccess
{
    private readonly AuthorizationSettings settings;
    private readonly UserAccount actor;
    private readonly Guid company;
    private readonly bool platform;
    private readonly bool view;
    private readonly bool organization;
    private readonly bool edit;

    public bool CanCreateAccount => edit;
    public bool CanManagePlatform => platform;

    public static UserAccount FindTarget(IReadOnlyList<UserAccount> accounts, string username) =>
        accounts.FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
        ?? throw new PdmNotFoundException("用户不存在。");

    public ManagedAccountAccess(AuthorizationSettings settings, IReadOnlyList<UserAccount> accounts, string actorName, Guid? companyId)
    {
        this.settings = settings;
        actor = accounts.FirstOrDefault(a => a.IsActive && a.Username.Equals(actorName, StringComparison.OrdinalIgnoreCase))
            ?? throw new UnauthorizedAccessException("当前账号已失效，请重新登录。");
        company = companyId ?? actor.CompanyId ?? throw new UnauthorizedAccessException("无法确认当前公司，请重新选择公司。");
        var homePlatform = AuthorizationPolicy.GlobalAllows(settings, actor, actor.CompanyId, AuthorizationActions.PlatformManage);
        if (actor.CompanyId != company && !homePlatform)
            throw new UnauthorizedAccessException("当前账号无权维护此公司的用户。");
        bool Allows(string code) => AuthorizationPolicy.GlobalAllows(settings, actor, company, code);
        platform = homePlatform && Allows(AuthorizationActions.PlatformManage);
        organization = Allows(PermissionCodes.OrganizationSettingsManage);
        edit = organization && Allows(PermissionCodes.RoleSettingsEdit);
        view = organization || Allows(PermissionCodes.RoleSettingsView) || Allows(PermissionCodes.UserDeactivate) || Allows(PermissionCodes.UserDelete);
    }

    private bool Protected(UserAccount target) =>
        AuthorizationPolicy.GlobalAllows(settings, target.EffectiveRoleCodes, target.Username, target.CompanyId, AuthorizationActions.PlatformManage);

    public bool CanManageCompany(Guid destination) => edit && (destination == company || platform
        && AuthorizationPolicy.GlobalAllows(settings, actor, destination, AuthorizationActions.PlatformManage)
        && AuthorizationPolicy.GlobalAllows(settings, actor, destination, PermissionCodes.OrganizationSettingsManage)
        && AuthorizationPolicy.GlobalAllows(settings, actor, destination, PermissionCodes.RoleSettingsEdit));

    public bool CanSchedulePasswordChange(IReadOnlyList<UserAccount> accounts) =>
        edit && accounts.Where(account => account.CompanyId == company).All(account => For(account).CanEditAccount);

    public void RequirePasswordChangeSchedule(IReadOnlyList<UserAccount> accounts)
    {
        if (!CanSchedulePasswordChange(accounts))
            throw new UnauthorizedAccessException("当前账号无权设置公司全员下次登录改密。");
    }

    public ManagedAccountAccessRow For(UserAccount target)
    {
        var visible = view && target.CompanyId == company && (platform || !Protected(target));
        var editable = visible && edit;
        return new(target.Username, visible, editable, editable && actor.Id != target.Id, visible && organization && target.IsActive);
    }

    public ManagedAccountAccessDirectory Directory(IReadOnlyList<UserAccount> accounts, IReadOnlyList<RolePermissionSettings> roles,
        bool rolesOnly = false, IReadOnlyList<Guid>? activeCompanies = null)
    {
        if (!view) throw new UnauthorizedAccessException("当前账号无权查看用户目录。");
        var assignable = edit ? roles.Where(r => platform || !AuthorizationPolicy.GlobalAllows(settings, [r.Role], null, company, AuthorizationActions.PlatformManage))
            .Select(r => r.Role).ToArray() : [];
        var manageable = (activeCompanies ?? [company]).Where(CanManageCompany).ToArray();
        return new(company, edit, assignable, rolesOnly ? [] : VisibleAccounts(accounts, roles),
            manageable, platform ? manageable : []);
    }

    private ManagedAccountAccessRow[] VisibleAccounts(IReadOnlyList<UserAccount> accounts, IReadOnlyList<RolePermissionSettings> roles)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var template in settings.Templates)
            if (template.RoleCode is { Length: > 0 } code && !string.IsNullOrWhiteSpace(template.Name))
                names.TryAdd(code, template.Name);
        foreach (var role in roles)
            if (!string.IsNullOrWhiteSpace(role.Name))
                names.TryAdd(role.Role, role.Name);
        foreach (var role in RolePermissionCatalog.Roles)
            names.TryAdd(role.RoleCode, role.Name);

        return accounts.Where(account => account.CompanyId == company)
            .Select(account => (Account: account, Access: For(account)))
            .Where(row => row.Access.CanViewAccount)
            .Select(row => row.Access with
            {
                RoleNames = row.Account.EffectiveRoleCodes.Select(code => names.GetValueOrDefault(code, "角色名称待补充")).ToArray(),
                CanClearMemberships = organization
            })
            .ToArray();
    }

    public bool RequireSave(UserAccount? current, UserAccount proposed, ManagedAccountCompanyScope? scope, IReadOnlyCollection<Guid>? previousScope = null)
    {
        if (!edit || current is not null && !For(current).CanEditAccount)
            throw new UnauthorizedAccessException("无权维护此账号，请核对公司及账号维护权限。");
        if (proposed.CompanyId is not Guid assignedCompany || !CanManageCompany(assignedCompany))
            throw new UnauthorizedAccessException("无权为此账号调整公司。");
        if (current?.Id == actor.Id && (!proposed.IsActive || !current.EffectiveRoleCodes.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(proposed.EffectiveRoleCodes)))
            throw new PdmRuleException("不能停用当前登录账号或修改其系统角色。");
        if (scope is not null && !platform && (current is not null || scope.CrossCompanyView || scope.AccessibleCompanyIds.Count != 0))
            throw new UnauthorizedAccessException("当前账号无权更改用户的跨公司授权。");
        if (!platform && (Protected(proposed) || proposed.EffectiveRoleCodes.Any(role =>
                AuthorizationPolicy.GlobalAllows(settings, [role], null, proposed.CompanyId, AuthorizationActions.PlatformManage))))
            throw new UnauthorizedAccessException("所选角色或账号具有平台管理权限，请由具备相应权限的人员维护。");
        if (scope is null) return false;
        var changed = (previousScope ?? []).ToHashSet();
        changed.SymmetricExceptWith(scope.CrossCompanyView ? scope.AccessibleCompanyIds.Where(id => id != scope.CompanyId) : []);
        if (changed.Any(id => !platform || !CanManageCompany(id)))
            throw new UnauthorizedAccessException("当前账号没有相应公司的跨公司授权维护权限，请保留原范围或联系该公司管理员。");
        return current is null || current.CompanyId != scope.CompanyId || current.CrossCompanyView != scope.CrossCompanyView || changed.Count != 0;
    }

    public void RequirePasswordReset(UserAccount target)
    {
        if (target.Id == actor.Id) throw new PdmRuleException("请在个人设置中修改当前账号密码。");
        if (!For(target).CanResetPassword) throw new UnauthorizedAccessException("当前账号无权重置该用户的密码。");
    }

    public void RequireMembershipEdit(UserAccount target)
    {
        if (!For(target).CanEditMemberships) throw new UnauthorizedAccessException("当前账号无权维护该用户的组织关系。");
    }

    public void RequireMembershipClear(UserAccount target)
    {
        if (!organization || !For(target).CanViewAccount)
            throw new UnauthorizedAccessException("当前账号无权清除此用户的组织归属。");
    }
}
