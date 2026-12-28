using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record AuthorizationScopeChange(string TemplateKey, string Permission, IReadOnlyList<string> Scopes, long Revision);
public sealed record ScopePreviewProject(Guid ProjectId, string Code);
public sealed record AuthorizationScopePreview(IReadOnlyList<ScopePreviewProject> Added, IReadOnlyList<ScopePreviewProject> Removed);

public static partial class AuthorizationPolicy
{
    public static async Task<AuthorizationScopePreview> PreviewScopeAsync(IPdmRepository repository,
        IProjectContactInformationRepository contacts, Guid company, AuthorizationScopeChange change, CancellationToken ct)
    {
        var settings = await repository.GetAuthorizationSettingsAsync(ct);
        if (settings.Revision != change.Revision) throw new PdmConflictException("权限配置已变更，请刷新后重试。");
        var masterApplication = change.Permission == PermissionCodes.BomMasterApply;
        if (change.Scopes is not ["company"] and not [AuthorizationRoleProjectScope.AssignedProjects]
            && !(masterApplication && change.Scopes is [ProjectPermissionPositions.MainDesigner]))
            throw new PdmRuleException(masterApplication
                ? "请选择不限项目分工、按项目分工限制或本人担任主设计（含子项目）。"
                : "请选择不限项目分工或按项目分工限制。");
        var template = settings.Templates.FirstOrDefault(item => item.Key == change.TemplateKey)
            ?? throw new PdmRuleException("该角色尚未保存或已删除，请刷新后核对。");
        var old = template.Grants.FirstOrDefault(item => item.Permission == change.Permission);
        if (!template.IsActive || old is not null && old.Scopes.SequenceEqual(change.Scopes)) return new([], []);
        if (old?.Scopes.Any(s => AuthorizationActions.TryGetCompanyScope(s, out _)) == true)
            throw new PdmRuleException("指定公司的授权请先核对原范围。");
        var proposed = template with { Grants = [.. template.Grants.Where(g => g != old), new(change.Permission, change.Scopes)] };
        var next = settings with { Templates = settings.Templates.Select(t => t.Key == template.Key ? proposed : t).ToArray() };
        var directory = await repository.GetOrganizationDirectoryAsync(ct);
        if (!directory.Organizations.Any(o => o.Id == company && o.IsActive)) throw new UnauthorizedAccessException("当前公司未启用。");
        var assignments = settings.Assignments.Where(a => a.CompanyId == company && a.TemplateKey == template.Key)
            .ToLookup(a => a.Username, StringComparer.OrdinalIgnoreCase);
        bool Member(UserAccount user) => template.RoleCode is not null && user.EffectiveRoleCodes.Contains(template.RoleCode, StringComparer.OrdinalIgnoreCase);
        var accounts = directory.Users.Where(u => u.IsActive && u.CompanyId == company)
            .Select(u => new UserAccount(Guid.Empty, u.Username, u.DisplayName, "", u.Role, true,
                RoleCode: u.EffectiveRoleCode, CompanyId: company, RoleCodes: u.EffectiveRoleCodes))
            .Where(u => Member(u) || assignments.Contains(u.Username)).ToArray();
        if (accounts.Length == 0) return new([], []);

        // One company snapshot for both decisions, including other roles and inherited project assignments.
        var headers = (await repository.ListProjectHeadersAsync(ct)).Where(p => p.OrganizationId == company).ToDictionary(p => p.Id);
        var roots = headers.Values.Where(p => p.ParentProjectId is null).Select(p => p.Id).ToArray();
        var info = await contacts.FindManyAsync(roots, ct);
        var added = new List<ScopePreviewProject>();
        var removed = new List<ScopePreviewProject>();
        foreach (var project in headers.Values.Where(p => p.IsActive).OrderBy(p => p.Code, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var basis = await CreateContextAsync(project.Id, accounts[0], id => Task.FromResult(headers.GetValueOrDefault(id)),
                id => Task.FromResult(id == company), () => Task.FromResult(directory), id => Task.FromResult(info.GetValueOrDefault(id)));
            if (basis is null) continue;
            var gain = false;
            var loss = false;
            foreach (var account in accounts)
            {
                var context = basis with { User = account };
                if (!Member(account) && !assignments[account.Username].Any(a => AssignmentMatches(a, context))) continue;
                bool Matches(string scope) => AuthorizationRoleProjectScope.IsRoleScope(scope)
                    ? RoleProjectScopeMatches(scope, template.ProjectPositionKeys, context, settings.Positions)
                    : ScopeMatches(scope, context, settings.Positions);
                var before = old?.Scopes.Any(Matches) == true;
                if (before == Matches(change.Scopes[0]) || (before ? loss : gain)) continue;
                if (Decide(settings, context, change.Permission).Allowed == Decide(next, context, change.Permission).Allowed) continue;
                if (before) loss = true;
                else gain = true;
                if (gain && loss) break;
            }
            if (gain) added.Add(new(project.Id, project.Code));
            if (loss) removed.Add(new(project.Id, project.Code));
        }
        return new(added, removed);
    }
}
