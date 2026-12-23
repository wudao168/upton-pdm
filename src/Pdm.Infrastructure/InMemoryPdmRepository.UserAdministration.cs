using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository
{
    public Task<IReadOnlyDictionary<string, UserDeletionReadiness>> GetUserDeletionReadinessAsync(IReadOnlyList<UserAccount> candidates,
        bool canClearMemberships, bool checkMembershipReferences, CancellationToken ct)
    {
        lock (gate)
        {
            IReadOnlyDictionary<string, UserDeletionReadiness> readiness = candidates.ToDictionary(user => user.Username, user =>
            {
                var organization = UserAccountAdministration.OrganizationDeletionReadiness(user, canClearMemberships, ReadUserOrganizationReferences(user.Username), checkMembershipReferences);
                return organization.Reason is null && !organization.NeedsReferenceCheck && FindUserDeletionReference(user) is { } reason
                    ? UserDeletionReadiness.Blocked(reason) : organization;
            }, StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(readiness);
        }
    }

    public async Task<UserAccount> DeactivateManagedUserAsync(string username, string actor, Guid? companyId, CancellationToken ct)
    {
        await GetAuthorizationSettingsAsync(ct);
        lock (gate)
        {
            var target = UserAccountAdministration.RequireOperation(authorizationSettings!, users.Values.ToArray(), actor, username, companyId, false);
            if (!target.IsActive) return target;
            var saved = target with { IsActive = false, TokenVersion = target.TokenVersion + 1 };
            users[target.Id] = saved;
            RecordUserAdministrationAudit(target, actor, "user.deactivate", "停用账号");
            return saved;
        }
    }

    public async Task DeleteUnreferencedUserAsync(string username, string actor, Guid? companyId, CancellationToken ct,
        IReadOnlyList<Guid>? confirmedUnitIds = null)
    {
        await GetAuthorizationSettingsAsync(ct);
        lock (gate)
        {
            var accounts = users.Values.ToArray();
            var target = UserAccountAdministration.RequireOperation(authorizationSettings!, accounts, actor, username, companyId, true);
            var actorAccount = ManagedAccountAccess.FindTarget(accounts, actor);
            var canClear = UserAccountAdministration.Allows(authorizationSettings!, actorAccount, companyId, PermissionCodes.OrganizationSettingsManage);
            var detach = confirmedUnitIds is { Count: > 0 };
            if (detach) new ManagedAccountAccess(authorizationSettings!, accounts, actor, companyId).RequireMembershipClear(target);
            var readiness = UserAccountAdministration.OrganizationDeletionReadiness(target, canClear, ReadUserOrganizationReferences(target.Username));
            UserAccountAdministration.RequireConfirmedMemberships(readiness, confirmedUnitIds);
            if (FindUserDeletionReference(target) is { } reason) throw new PdmRuleException(reason);
            if (detach) organizationMemberships.TryRemove(target.Username, out _);
            users.TryRemove(target.Id, out _);
            userProfiles.TryRemove(target.Username, out _);
            userCompanyAccess.TryRemove(target.Id, out _);
            var description = detach ? $"解除部门归属并删除账号 · {string.Join("、", readiness.Memberships.Select(item => item.Name))}" : "删除未被引用的账号";
            RecordUserAdministrationAudit(target, actor, "user.delete", description);
        }
    }

    private UserOrganizationReference[] ReadUserOrganizationReferences(string username)
    {
        bool Matches(string? manager) => string.Equals(manager, username, StringComparison.OrdinalIgnoreCase);
        var managers = organizationManagers.Values.Where(item => Matches(item.PrimaryManager) || item.CollaborativeManagers.Any(Matches))
            .Select(item => (item.UnitId, IsManager: true, IsPrimary: Matches(item.PrimaryManager)));
        var membership = organizationMemberships.GetValueOrDefault(username);
        var units = (membership.UnitIds ?? []).Select(id => (UnitId: id, IsManager: false, IsPrimary: id == membership.PrimaryUnitId));
        return managers.Concat(units).Select(item =>
        {
            var unit = organizationUnits.GetValueOrDefault(item.UnitId);
            return new UserOrganizationReference(item.UnitId, unit?.Name ?? "组织名称待补充", unit?.OrganizationId ?? Guid.Empty,
                item.IsManager, item.IsPrimary);
        }).OrderByDescending(item => item.IsManager).ThenByDescending(item => item.IsPrimary).ThenBy(item => item.Name).ThenBy(item => item.UnitId).ToArray();
    }

    private void RecordUserAdministrationAudit(UserAccount target, string actor, string action, string description) =>
        audits.Enqueue(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, action,
            nameof(UserAccount), target.Username, $"{description} · {target.DisplayName}"));

    private string? FindUserDeletionReference(UserAccount user)
    {
        bool Matches(string? username) => string.Equals(username, user.Username, StringComparison.OrdinalIgnoreCase);

        if (userCompanyAccess.TryGetValue(user.Id, out var companies) && companies.Count > 0)
            return "该账号仍与跨公司授权有关，无法删除。";
        if (projectResponsibles.Values.Any(items => items.Any(Matches)) || projects.Values.Any(project =>
                Matches(project.Owner) || Matches(project.PrimaryProjectManager) || Matches(project.DesignLead)
                || project.ResponsibleUsers.Any(Matches) || project.CollaborativeProjectManagers.Any(Matches)
                || project.DesignLeads.Any(Matches) || project.Designers.Any(Matches) || project.PhaseOwners.Values.Any(Matches)
                || project.CustomPositionMembers.Values.SelectMany(items => items).Any(Matches)))
            return "该账号仍被项目职责或人员分工引用，无法删除。";
        if (projectFolders.Values.SelectMany(folder => folder.Permissions).Concat(folderTemplate.Values.SelectMany(folder => folder.Permissions))
            .Any(permission => permission.PrincipalType == FolderPrincipalType.User && Matches(permission.PrincipalKey)))
            return "该账号仍有项目、图档或目录授权，无法删除。";
        if (documents.Values.Any(item => Matches(item.CheckedOutBy) || Matches(item.CheckoutReleaseRequestedBy) || Matches(item.DeletedBy))
            || versions.Values.Any(item => Matches(item.CreatedBy)))
            return "该账号仍被图档或版本记录引用，无法删除。";
        if (packages.Values.SelectMany(package => package.ApprovalTasks)
            .Any(task => Matches(task.Assignee) || Matches(task.DecisionBy) || task.Participants?.Members.Any(Matches) == true
                || task.Participants?.Signatures.Any(signature => Matches(signature.Actor)) == true))
            return "该账号仍被审批分工或历史记录引用，无法删除。";
        if (passwordResetTasks.Values.Any(item => Matches(item.Username)))
            return "该账号仍有密码重置申请，无法删除。";
        if (audits.Any(item => Matches(item.Actor)))
            return "该账号仍被操作审计记录引用，无法删除。";
        if (userNotifications.Values.Any(item => Matches(item.Recipient)))
            return "该账号仍被系统业务记录或配置引用，无法删除。";
        return null;
    }
}
