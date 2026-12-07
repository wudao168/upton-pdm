using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class AuthorizationEndpoints
{
    public static void MapAuthorizationCenter(this WebApplication app)
    {
        var api = app.MapGroup("/api/authorization-center").RequireAuthorization();
        api.MapGet("/projects/{projectId:guid}", async (Guid projectId, HttpContext http, IPdmRepository repository, CancellationToken ct) =>
        {
            if (!await AuthorizationPolicy.CanAsync(repository, projectId, Actor(http), "project.templates.assign", ct)) throw new UnauthorizedAccessException("当前账号没有分配此项目岗位模板的权限。");
            var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
            var settings = await repository.GetAuthorizationSettingsAsync(ct);
            var directory = await repository.GetOrganizationDirectoryAsync(ct);
            return Results.Ok(new { settings.Revision, Templates = settings.Templates.Where(t => t.IsActive && t.ProjectAssignable),
                Assignments = settings.Assignments.Where(a => a.TargetId == projectId && a.CompanyId == project.OrganizationId && a.Scope is "project" or "subtree"),
                Users = directory.Users.Where(u => u.IsActive && u.CompanyId == project.OrganizationId).Select(u => new { u.Username, u.DisplayName }) });
        });
        api.MapPut("/projects/{projectId:guid}", async (Guid projectId, ProjectAuthorizationRequest request, HttpContext http, IPdmRepository repository, CancellationToken ct) =>
        {
            var actor = Actor(http);
            if (!await AuthorizationPolicy.CanAsync(repository, projectId, actor, "project.templates.assign", ct)) throw new UnauthorizedAccessException("当前账号没有分配此项目岗位模板的权限。");
            var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
            var settings = await repository.GetAuthorizationSettingsAsync(ct);
            var directory = await repository.GetOrganizationDirectoryAsync(ct);
            if (request.Assignments is null || request.Assignments.Count > 1000 || request.Assignments.Select(a => a.Id).Distinct().Count() != request.Assignments.Count) throw new PdmRuleException("项目授权记录无效或重复。");
            var allProjects = await repository.ListProjectsAsync(ct);
            var previous = settings.Assignments.Where(a => a.CompanyId == project.OrganizationId && a.TargetId == projectId && a.Scope is "project" or "subtree").ToArray();
            foreach (var assignment in request.Assignments)
            {
                if (previous.Contains(assignment) && !settings.Templates.Any(t => t.Key == assignment.TemplateKey && t.ProjectAssignable)) continue;
                var template = settings.Templates.FirstOrDefault(t => t.Key == assignment.TemplateKey && t.IsActive && t.ProjectAssignable);
                if (template is null || template.Grants.Any(BlocksProjectAssignment)
                    || assignment.TargetId != projectId || assignment.CompanyId != project.OrganizationId || assignment.Scope is not ("project" or "subtree")
                    || !directory.Users.Any(u => u.IsActive && u.CompanyId == project.OrganizationId && u.Username.Equals(assignment.Username, StringComparison.OrdinalIgnoreCase)))
                    throw new PdmRuleException("只能给本公司在职人员分配当前项目范围内已批准的岗位模板。");
                if (assignment.Scope == "subtree")
                    foreach (var child in allProjects.Where(p => AuthorizationPolicy.ProjectAncestors(p, allProjects).Contains(projectId)))
                        if (!await AuthorizationPolicy.CanAsync(repository, child.Id, actor, "project.templates.assign", ct)) throw new UnauthorizedAccessException("当前账号不能管理全部子项目，请使用仅本项目范围。");
            }
            if (previous.Any(a => !settings.Templates.Any(t => t.Key == a.TemplateKey && t.ProjectAssignable) && !request.Assignments.Contains(a)))
                throw new UnauthorizedAccessException("管理员直接分配的岗位请在权限中心维护。");
            var combined = settings.Assignments.Except(previous).Concat(request.Assignments).ToArray();
            if (combined.Select(a => a.Id).Distinct().Count() != combined.Length || request.Assignments.Any(a => a.Id == Guid.Empty)) throw new PdmRuleException("项目授权标识无效或重复，请刷新后重试。");
            var saved = await repository.SaveAuthorizationSettingsAsync(settings with { Assignments = combined }, request.Revision, ct);
            await repository.AppendAuditAsync(new(Guid.NewGuid(), DateTimeOffset.UtcNow, actor, "authorization.project.assign", nameof(Project), projectId.ToString(), $"项目岗位授权更新为 {request.Assignments.Count} 条；配置版本 {saved.Revision}"), ct);
            return Results.Ok(new { saved.Revision });
        });
        api.MapGet("/", async (HttpContext http, IPdmRepository repository, CancellationToken ct) =>
        {
            await Require(repository, http, PermissionCodes.RoleSettingsView, ct);
            var settings = await repository.GetAuthorizationSettingsAsync(ct);
            var directory = await repository.GetOrganizationDirectoryAsync(ct);
            var company = TenantContext.CompanyId;
            var canEdit = await repository.HasUserPermissionAsync(Actor(http), Role(http), PermissionCodes.RoleSettingsEdit, ct);
            var currentCompany = directory.Organizations.FirstOrDefault(item => item.Id == company);
            var editableCompanyScope = canEdit && currentCompany is { IsActive: true } ? AuthorizationActions.CompanyScope(currentCompany.Id) : null;
            var scopes = new Dictionary<string, string>(AuthorizationActions.Scopes);
            foreach (var (_, _, scope) in FixedCompanyScopes(settings))
                scopes[scope] = "已保留的其他公司范围";
            if (currentCompany is not null)
                scopes[AuthorizationActions.CompanyScope(currentCompany.Id)] = $"仅限{currentCompany.Name}";
            return Results.Ok(new { settings = WithRoleCategoryDefaults(settings) with { Assignments = settings.Assignments.Where(a => company is null || a.CompanyId == company).ToArray() }, permissions = RolePermissionCatalog.Permissions.Where(p => !p.Hidden), scopes,
                defaultRoleGrants = AuthorizationPolicy.NewRoleDefaultGrants,
                removableLegacyRoleKeys = settings.Templates.Where(role => AuthorizationMigration.IsLegacyProjectApplicationBudgetRole(role)
                    || AuthorizationPolicy.IsRetirableBuiltInRole(role.RoleCode)).Select(role => role.Key),
                users = directory.Users.Where(u => company is null || u.CompanyId == company).Select(u => new { u.Username, u.DisplayName, u.CompanyId, role = u.EffectiveRoleCode, roles = u.EffectiveRoleCodes, u.IsActive }),
                projects = (await repository.ListProjectsAsync(ct)).Select(p => new { p.Id, p.Code, p.Name, p.ParentProjectId, p.OrganizationId }),
                departments = directory.Units.Where(u => u.IsActive && (company is null || u.OrganizationId == company)),
                canEdit, editableCompanyScope });
        });
        api.MapPut("/", async (AuthorizationSettings settings, HttpContext http, IPdmRepository repository, CancellationToken ct) =>
        {
            await Require(repository, http, PermissionCodes.RoleSettingsEdit, ct);
            var previous = await repository.GetAuthorizationSettingsAsync(ct);
            Validate(settings, previous);
            settings = NormalizeRoleCategories(settings, previous);
            settings = settings with { Templates = settings.Templates.Select(role => role.RoleCode is null && role.AutomaticRelationship is null
                ? AuthorizationPolicy.ApplyNewRoleDefaults(role) : role).ToArray() };
            if (TenantContext.CompanyId is Guid activeCompany && settings.Assignments.Any(a => a.CompanyId != activeCompany)) throw new UnauthorizedAccessException("只能修改当前公司的人员授权。");
            var directory = await repository.GetOrganizationDirectoryAsync(ct);
            ValidateFixedCompanyScopes(settings, previous, directory.Organizations.FirstOrDefault(item => item.IsActive && item.Id == TenantContext.CompanyId)?.Id);
            var projects = await repository.ListProjectsAsync(ct);
            foreach (var assignment in settings.Assignments)
            {
                var user = directory.Users.FirstOrDefault(u => u.Username.Equals(assignment.Username, StringComparison.OrdinalIgnoreCase));
                if (user is null || user.CompanyId != assignment.CompanyId && !(user.CrossCompanyView && (user.AccessibleCompanyIds ?? []).Contains(assignment.CompanyId)))
                    throw new PdmRuleException("授权人员与公司不匹配，请先核对账号的公司访问范围。");
                if (assignment.Scope is "project" or "subtree" && !projects.Any(p => p.Id == assignment.TargetId && p.OrganizationId == assignment.CompanyId))
                    throw new PdmRuleException("授权项目不存在或不属于所选公司。");
                if (assignment.Scope == "department" && !directory.Units.Any(u => u.Id == assignment.TargetId && u.OrganizationId == assignment.CompanyId && u.IsActive))
                    throw new PdmRuleException("授权部门不存在或不属于所选公司。");
                if (assignment.Scope != "company" && settings.Templates.Single(t => t.Key == assignment.TemplateKey).Grants.Any(BlocksProjectAssignment))
                    throw new PdmRuleException("项目或部门授权只能使用包含项目操作的模板，请复制模板并移除系统管理操作。");
            }
            settings = settings with { Assignments = previous.Assignments.Where(a => TenantContext.CompanyId is Guid active && a.CompanyId != active).Concat(settings.Assignments).ToArray() };
            var users = await repository.ListUsersAsync(ct);
            if (!users.Any(u => AuthorizationPolicy.GlobalAllows(settings, u, u.CompanyId, PermissionCodes.RoleSettingsEdit) && AuthorizationPolicy.GlobalAllows(settings, u, u.CompanyId, PermissionCodes.RoleSettingsView)))
                throw new PdmRuleException("至少保留一位启用且能管理权限的人员，避免权限中心无法维护。");
            var saved = await repository.SaveAuthorizationSettingsAsync(settings with
            {
                MigratedAt = previous.MigratedAt,
                Templates = settings.Templates.Select(role => role with
                {
                    Name = role.Name.Trim(),
                    Description = role.Description?.Trim() ?? string.Empty
                }).ToArray()
            }, settings.Revision, ct, updateRoles: true);
            await repository.AppendAuditAsync(new(Guid.NewGuid(), DateTimeOffset.UtcNow, Actor(http), "authorization.update", "AuthorizationSettings", saved.Revision.ToString(),
                $"权限中心版本 {previous.Revision} → {saved.Revision}；岗位模板 {saved.Templates.Count} 个，指定范围授权 {saved.Assignments.Count} 条"), ct);
            return Results.Ok(WithRoleCategoryDefaults(saved) with { Assignments = saved.Assignments.Where(a => TenantContext.CompanyId is null || a.CompanyId == TenantContext.CompanyId).ToArray() });
        });
        api.MapGet("/preview", async (string username, Guid? projectId, HttpContext http, IPdmRepository repository, CancellationToken ct) =>
        {
            await Require(repository, http, PermissionCodes.RoleSettingsView, ct);
            var user = await repository.FindUserAsync(username, ct) ?? throw new PdmNotFoundException("账号不存在。");
            var company = TenantContext.CompanyId ?? user.CompanyId;
            if (user.CompanyId != company) throw new UnauthorizedAccessException("仅可检查当前公司的人员权限。");
            var settings = await repository.GetAuthorizationSettingsAsync(ct);
            var context = projectId is Guid id ? await AuthorizationPolicy.CreateContextAsync(repository, id, username, ct) : null;
            if (projectId is not null && context is null) throw new UnauthorizedAccessException("所选人员不能访问此项目所在公司，或项目已不存在。");
            var decisions = context is null ? [] : AuthorizationPolicy.Decisions(settings, context);
            var budget = company is Guid companyId
                ? AuthorizationPolicy.ProjectApplicationBudget(settings, user, companyId, context?.Directory ?? await repository.GetOrganizationDirectoryAsync(ct))
                : default;
            bool AllowsCompanyPermission(string permission) => permission switch
            {
                PermissionCodes.ProjectApplicationBudgetView => budget.View,
                PermissionCodes.ProjectApplicationBudgetEdit => budget.Edit,
                _ => AuthorizationPolicy.GlobalAllows(settings, user, company, permission)
            };
            return Results.Ok(RolePermissionCatalog.Permissions.Where(p => !p.Hidden && (context is not null || p.Scope != "project")).Select(p => context is not null && p.Scope == "project"
                ? decisions.Single(d => d.Permission == p.Code)
                : new AuthorizationDecision(p.Code, AllowsCompanyPermission(p.Code),
                    PermissionCodes.IsProjectApplicationBudget(p.Code) ? "按公司授权和当前公司的事业部负责人关系计算，仍须满足立项申请权限"
                    : "按权限中心的公司岗位及指定授权计算", [])));
        });
        api.MapGet("/mine", async (HttpContext http, IPdmRepository repository, CancellationToken ct) =>
            Results.Ok(new { revision = (await repository.GetAuthorizationSettingsAsync(ct)).Revision,
                permissions = await repository.GetUserPermissionsAsync(Actor(http), Role(http), ct) }));
    }

    private static AuthorizationSettings WithRoleCategoryDefaults(AuthorizationSettings settings) =>
        settings.RoleCategories is null ? settings with { RoleCategories = AuthorizationRoleCategory.Defaults } : settings;

    private static AuthorizationSettings NormalizeRoleCategories(AuthorizationSettings settings, AuthorizationSettings previous)
    {
        if (settings.RoleCategories is not { } categories)
        {
            var categoryByRole = previous.Templates.ToDictionary(role => role.Key, role => role.CategoryId);
            return settings with
            {
                RoleCategories = previous.RoleCategories,
                Templates = settings.Templates.Select(role =>
                {
                    var categoryId = categoryByRole.GetValueOrDefault(role.Key);
                    return role.CategoryId == categoryId ? role : role with { CategoryId = categoryId };
                }).ToArray()
            };
        }

        if (categories.Count > 500) throw new PdmRuleException("角色分类最多可设置500项。");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<AuthorizationRoleCategory>(categories.Count);
        foreach (var category in categories)
        {
            if (category is null || string.IsNullOrWhiteSpace(category.Id) || category.Id.Length > 80 || category.Id != category.Id.Trim())
                throw new PdmRuleException("角色分类标识无效，请刷新后重试。");
            var name = category.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 80)
                throw new PdmRuleException("请填写角色分类名称，最多80字。");
            if (name == "未分类") throw new PdmRuleException("未分类是系统显示名称，请填写其他名称。");
            if (!ids.Add(category.Id) || !names.Add(name)) throw new PdmRuleException("角色分类标识或名称重复。");
            normalized.Add(category with { Name = name });
        }

        if (settings.Templates.Any(role => role.CategoryId is { } categoryId && !ids.Contains(categoryId)))
            throw new PdmRuleException("角色所属分类不存在，请调整该角色的分类后重试。");
        return settings with { RoleCategories = normalized.ToArray() };
    }

    private static void Validate(AuthorizationSettings settings, AuthorizationSettings previous)
    {
        if (settings.Templates is null || settings.Assignments is null || settings.Positions is null || settings.Templates.Count > 500 || settings.Assignments.Count > 20000)
            throw new PdmRuleException("权限配置格式无效或超出允许数量。");
        if (settings.Revision != previous.Revision) throw new PdmConflictException("权限配置已被修改，请刷新后重试。");
        if (!settings.Positions.SequenceEqual(previous.Positions)) throw new PdmRuleException("历史项目岗位定义不能通过权限配置覆盖，请使用岗位模板及人员授权。");
        var permissions = RolePermissionCatalog.Permissions.ToDictionary(p => p.Code);
        var scopes = AuthorizationActions.Scopes.Keys.Concat(settings.Positions.Select(p => p.Key)).ToHashSet();
        if (settings.Templates.Select(t => t.Key).Distinct().Count() != settings.Templates.Count || settings.Assignments.Select(a => a.Id).Distinct().Count() != settings.Assignments.Count)
            throw new PdmRuleException("角色标识或授权记录重复。");
        if (settings.Templates.Select(t => t.Name?.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != settings.Templates.Count)
            throw new PdmRuleException("角色名称不能重复。");
        var previousRoles = previous.Templates.ToDictionary(t => t.Key);
        var roles = settings.Templates.ToDictionary(t => t.Key);
        var removedAutomaticRoles = previousRoles.Values.Where(role => role.AutomaticRelationship is not null && !roles.ContainsKey(role.Key)).ToArray();
        if (removedAutomaticRoles.Any(role => !AuthorizationMigration.IsLegacyProjectApplicationBudgetRole(role)))
            throw new PdmRuleException("自动关系角色可停用或撤销权限，不能删除。");
        if (removedAutomaticRoles.Length > 0 && previous.Assignments.Any(assignment => removedAutomaticRoles.Any(role => role.Key == assignment.TemplateKey)))
            throw new PdmConflictException("该角色仍有指定范围授权，请先撤销人员授权。");
        foreach (var template in settings.Templates)
        {
            if (string.IsNullOrWhiteSpace(template.Key) || string.IsNullOrWhiteSpace(template.Name) || template.Name.Length > 80)
                throw new PdmRuleException("请填写角色名称，最多80字。");
            if (template.Description?.Length > 300)
                throw new PdmRuleException($"角色「{template.Name}」的说明最多300字。");
            if (template.Grants is null) throw new PdmRuleException($"角色「{template.Name}」的权限清单无效，请刷新后重试。");
            if (template.AutomaticRelationship != previousRoles.GetValueOrDefault(template.Key)?.AutomaticRelationship
                || template.AutomaticRelationship is not null && (template.RoleCode is not null || template.ProjectAssignable))
                throw new PdmRuleException($"角色「{template.Name}」的自动匹配关系由系统维护，不能修改或手工分配。");
            var seen = new HashSet<string>();
            foreach (var grant in template.Grants)
            {
                if (grant is null || string.IsNullOrWhiteSpace(grant.Permission) || !permissions.TryGetValue(grant.Permission, out var permission))
                    throw new PdmRuleException($"角色「{template.Name}」包含无法识别的权限，请刷新权限清单后重试。");
                if (permission.Hidden)
                    throw new PdmRuleException($"角色「{template.Name}」包含内部权限「{permission.Name}」。请刷新权限中心后重新勾选。");
                if (!seen.Add(grant.Permission))
                    throw new PdmRuleException($"角色「{template.Name}」重复配置了「{permission.Name}」。");
                if (grant.Scopes is null || grant.Scopes.Any(scope => !scopes.Contains(scope)
                    && (!AuthorizationActions.TryGetCompanyScope(scope, out var company) || scope != AuthorizationActions.CompanyScope(company))))
                    throw new PdmRuleException($"角色「{template.Name}」的「{permission.Name}」适用关系无效，请重新选择。");
                var applicationBudget = PermissionCodes.IsProjectApplicationBudget(grant.Permission);
                if (template.AutomaticRelationship is not null && (!applicationBudget || grant.Scopes.Any(scope => scope != template.AutomaticRelationship)))
                    throw new PdmRuleException($"角色「{template.Name}」只可配置按自动关系匹配的立项预算权限。");
                if (!applicationBudget && grant.Scopes.Contains(AuthorizationActions.CompanyDivisionManager))
                    throw new PdmRuleException($"角色「{template.Name}」的「{permission.Name}」不支持当前公司的事业部负责人关系。");
                if (permission.Scope != "project" && grant.Scopes.Any(scope => scope != "company"
                    && !(applicationBudget && scope == AuthorizationActions.CompanyDivisionManager)))
                    throw new PdmRuleException($"角色「{template.Name}」的「{permission.Name}」是公司级操作，请选择公司范围。");
                if (grant.Scopes.Any(scope => AuthorizationActions.TryGetCompanyScope(scope, out _))
                    && grant.Scopes.Any(scope => !AuthorizationActions.TryGetCompanyScope(scope, out _)))
                    throw new PdmRuleException($"角色「{template.Name}」的「{permission.Name}」不能同时指定公司和通用适用关系。");
            }
            if (template.RoleCode != previousRoles.GetValueOrDefault(template.Key)?.RoleCode)
                throw new PdmRuleException("角色编码由系统维护，请刷新角色后重试。");
            if (template.ProjectAssignable && template.Grants.Any(BlocksProjectAssignment))
                throw new PdmRuleException("允许项目分工分配的模板只能包含项目操作，请移除系统管理操作。");
        }
        foreach (var assignment in settings.Assignments)
            if (assignment.Id == Guid.Empty || assignment.CompanyId == Guid.Empty || string.IsNullOrWhiteSpace(assignment.Username)
                || !roles.TryGetValue(assignment.TemplateKey, out var template) || template.AutomaticRelationship is not null
                || assignment.Scope is not ("company" or "department" or "project" or "subtree")
                || (assignment.Scope == "company") != (assignment.TargetId is null)) throw new PdmRuleException("人员授权的模板或适用范围无效。");
    }
    private static HashSet<(string TemplateKey, string Permission, string Scope)> FixedCompanyScopes(AuthorizationSettings settings) =>
        settings.Templates.SelectMany(template => template.Grants.SelectMany(grant => grant.Scopes
            .Where(scope => AuthorizationActions.TryGetCompanyScope(scope, out _))
            .Select(scope => (template.Key, grant.Permission, scope)))).ToHashSet();

    private static void ValidateFixedCompanyScopes(AuthorizationSettings settings, AuthorizationSettings previous, Guid? companyId)
    {
        var before = FixedCompanyScopes(previous);
        var after = FixedCompanyScopes(settings);
        var editableScope = companyId is Guid company ? AuthorizationActions.CompanyScope(company) : null;
        if (before.Except(after).Concat(after.Except(before)).Any(item => item.Scope != editableScope))
            throw new UnauthorizedAccessException("只能修改当前公司的指定公司授权范围。");

        var previouslyFixed = before.Select(item => (item.TemplateKey, item.Permission)).ToHashSet();
        if (settings.Templates.Any(template => template.Grants.Any(grant =>
            previouslyFixed.Contains((template.Key, grant.Permission))
            && grant.Scopes.Any(scope => !AuthorizationActions.TryGetCompanyScope(scope, out _)))))
            throw new PdmRuleException("指定公司授权不能直接改为通用适用关系，请先核对并撤销原授权。");
    }

    private static bool BlocksProjectAssignment(AuthorizationGrant grant) =>
        grant.Permission != PermissionCodes.DingTalkSelfBind && RolePermissionCatalog.Permissions.First(p => p.Code == grant.Permission).Scope != "project";

    private static string Actor(HttpContext http) => http.User.Identity?.Name ?? "";
    private static UserRole Role(HttpContext http) => Enum.TryParse<UserRole>(http.User.FindFirstValue(ClaimTypes.Role), out var role) ? role : UserRole.ProductionViewer;
    private static async Task Require(IPdmRepository repository, HttpContext http, string permission, CancellationToken ct)
    {
        if (!await repository.HasUserPermissionAsync(Actor(http), Role(http), permission, ct)) throw new UnauthorizedAccessException("当前账号未获准管理或查看权限中心。");
    }
}

public sealed record ProjectAuthorizationRequest(long Revision, IReadOnlyList<AuthorizationAssignment> Assignments);
