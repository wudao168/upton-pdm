using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class AuthorizationEndpoints
{
    private static readonly IReadOnlyDictionary<string, PermissionDefinition> PermissionsByCode =
        RolePermissionCatalog.Permissions.ToDictionary(permission => permission.Code, StringComparer.Ordinal);

    public static void MapAuthorizationCenter(this WebApplication app)
    {
        var api = app.MapGroup("/api/authorization-center").RequireAuthorization();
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
            return Results.Ok(new { settings = ForEditor(settings) with { Assignments = settings.Assignments.Where(a => company is null || a.CompanyId == company).ToArray() }, permissions = RolePermissionCatalog.Permissions.Where(IsVisiblePermission), scopes,
                defaultRoleGrants = AuthorizationPolicy.NewRoleDefaultGrants,
                roleProjectPositions = AuthorizationRoleProjectScope.Positions(settings.Positions),
                suggestedRoleProjectPositions = settings.Templates
                    .Select(template => (template.Key, Positions: AuthorizationRoleProjectScope.SuggestedPositions(template.RoleCode)))
                    .Where(item => item.Positions.Length > 0).ToDictionary(item => item.Key, item => item.Positions),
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
            if (settings.Templates is not null && settings.Templates.All(template => template is not null && !string.IsNullOrWhiteSpace(template.Key)))
            {
                var savedRoles = previous.Templates.ToDictionary(template => template.Key);
                settings = settings with
                {
                    Templates = settings.Templates.Select(template => template.ProjectPositionKeys is not null ? template
                        : template with { ProjectPositionKeys = savedRoles.GetValueOrDefault(template.Key)?.ProjectPositionKeys }).ToArray()
                };
            }
            Validate(settings, previous);
            settings = PreserveUnrecognizedGrants(settings, previous);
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
                if (assignment.Scope != "company" && settings.Templates.Single(t => t.Key == assignment.TemplateKey).Grants.Any(grant =>
                    PermissionsByCode.ContainsKey(grant.Permission) ? BlocksProjectAssignment(grant)
                        : !previous.Assignments.Contains(assignment)))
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
            return Results.Ok(ForEditor(saved) with { Assignments = saved.Assignments.Where(a => TenantContext.CompanyId is null || a.CompanyId == TenantContext.CompanyId).ToArray() });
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
            return Results.Ok(RolePermissionCatalog.Permissions.Where(p => IsVisiblePermission(p) && (context is not null || p.Scope != "project")).Select(p => context is not null && p.Scope == "project"
                ? decisions.Single(d => d.Permission == p.Code)
                : new AuthorizationDecision(p.Code, AllowsCompanyPermission(p.Code),
                    PermissionCodes.IsProjectApplicationBudget(p.Code) ? "按公司授权和当前公司的事业部负责人关系计算，仍须满足立项申请权限"
                    : "按权限中心的公司岗位及指定授权计算", [])));
        });
        api.MapPost("/scope-preview", async (AuthorizationScopeChange request, HttpContext http, IPdmRepository repository,
            IProjectContactInformationRepository contacts, CancellationToken ct) =>
        {
            await Require(repository, http, PermissionCodes.RoleSettingsView, ct);
            await Require(repository, http, PermissionCodes.RoleSettingsEdit, ct);
            var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择当前公司。");
            if (string.IsNullOrWhiteSpace(request.Permission) || !PermissionsByCode.TryGetValue(request.Permission, out var permission)
                || !IsVisiblePermission(permission) || permission.Scope != "project")
                throw new PdmRuleException("请选择需要比较的项目权限。");
            return Results.Ok(await AuthorizationPolicy.PreviewScopeAsync(repository, contacts, company, request, ct));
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
        if (settings.Templates is null || settings.Assignments is null || settings.Positions is null || settings.Templates.Count > 500
            || settings.Templates.Any(template => template is null) || settings.Assignments.Count > 20000)
            throw new PdmRuleException("权限配置格式无效或超出允许数量。");
        if (settings.Revision != previous.Revision) throw new PdmConflictException("权限配置已被修改，请刷新后重试。");
        if (!settings.Positions.SequenceEqual(previous.Positions)) throw new PdmRuleException("历史项目岗位定义不能通过权限配置覆盖，请使用岗位模板及人员授权。");
        var scopes = AuthorizationActions.Scopes.Keys.Concat(settings.Positions.Select(p => p.Key)).ToHashSet();
        var rolePositions = AuthorizationRoleProjectScope.Positions(settings.Positions).ToDictionary(position => position.Key, StringComparer.Ordinal);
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
            var previousRole = previousRoles.GetValueOrDefault(template.Key);
            var positionKeys = template.ProjectPositionKeys ?? [];
            var previousKeys = previousRole?.ProjectPositionKeys ?? [];
            if (positionKeys.Distinct(StringComparer.Ordinal).Count() != positionKeys.Count
                || positionKeys.Any(key => string.IsNullOrWhiteSpace(key)
                    || !previousKeys.Contains(key, StringComparer.Ordinal) && !rolePositions.ContainsKey(key)))
                throw new PdmRuleException($"角色「{template.Name}」包含无法识别的项目分工，请重新选择。");
            if (template.AutomaticRelationship != previousRoles.GetValueOrDefault(template.Key)?.AutomaticRelationship
                || template.AutomaticRelationship is not null && (template.RoleCode is not null || template.ProjectAssignable))
                throw new PdmRuleException($"角色「{template.Name}」的自动匹配关系由系统维护，不能修改或手工分配。");
            var seen = new HashSet<string>();
            foreach (var grant in template.Grants)
            {
                if (grant is null || string.IsNullOrWhiteSpace(grant.Permission))
                    throw new PdmRuleException($"角色「{template.Name}」包含无法识别的权限，请刷新权限清单后重试。");
                if (!IsEditorGrant(grant.Permission) || !PermissionsByCode.TryGetValue(grant.Permission, out var permission))
                {
                    if (grant.Scopes is not null && seen.Add(grant.Permission)
                        && previousRole?.Grants.Any(old => old.Permission == grant.Permission && old.Scopes.SequenceEqual(grant.Scopes)) == true)
                        continue;
                    throw new PdmRuleException($"角色「{template.Name}」包含无法识别的权限，请刷新权限清单后重试。");
                }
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
                // A company-level grant can target a single company. ValidateFixedCompanyScopes
                // still restricts edits to the active company and prevents implicit widening.
                if (permission.Scope != "project" && grant.Scopes.Any(scope => scope != "company"
                    && !(permission.Scope == "company" && AuthorizationActions.TryGetCompanyScope(scope, out _))
                    && !(applicationBudget && scope == AuthorizationActions.CompanyDivisionManager)))
                    throw new PdmRuleException($"角色「{template.Name}」的「{permission.Name}」是公司级操作，请选择公司范围。");
                if (grant.Scopes.Contains(AuthorizationRoleProjectScope.AssignedProjects) && grant.Scopes.Count != 1)
                    throw new PdmRuleException($"角色「{template.Name}」的「{permission.Name}」只能单独使用按项目分工限制。");
                if (grant.Scopes.Any(AuthorizationRoleProjectScope.IsRoleScope))
                {
                    if (positionKeys.Count == 0)
                        throw new PdmRuleException($"请先配置角色「{template.Name}」对应的项目分工。");
                    if (!positionKeys.Any(key => rolePositions.TryGetValue(key, out var position) && position.IsActive)
                        && previousRole?.Grants.Any(old => old.Permission == grant.Permission && old.Scopes.SequenceEqual(grant.Scopes)) != true)
                        throw new PdmRuleException($"角色「{template.Name}」须选择至少一项启用的项目分工，才能设置「{permission.Name}」。");
                }
                if (grant.Scopes.Any(scope => AuthorizationActions.TryGetCompanyScope(scope, out _))
                    && grant.Scopes.Any(scope => !AuthorizationActions.TryGetCompanyScope(scope, out _))
                    && !RetainsMergedLabelRelationships(grant, previousRole))
                    throw new PdmRuleException($"角色「{template.Name}」的「{permission.Name}」不能同时指定公司和通用适用关系。");
            }
            if (template.RoleCode != previousRole?.RoleCode)
                throw new PdmRuleException("角色编码由系统维护，请刷新角色后重试。");
        }
        foreach (var assignment in settings.Assignments)
            if (assignment.Id == Guid.Empty || assignment.CompanyId == Guid.Empty || string.IsNullOrWhiteSpace(assignment.Username)
                || !roles.TryGetValue(assignment.TemplateKey, out var template) || template.AutomaticRelationship is not null
                || assignment.Scope is not ("company" or "department" or "project" or "subtree")
                || (assignment.Scope == "company") != (assignment.TargetId is null)) throw new PdmRuleException("人员授权的模板或适用范围无效。");
    }

    private static AuthorizationSettings ForEditor(AuthorizationSettings settings) =>
        WithRoleCategoryDefaults(settings) with { Templates = settings.Templates.Select(role => role with
        {
            Grants = role.Grants.Where(grant => IsEditorGrant(grant.Permission)).ToArray()
        }).ToArray() };

    private static AuthorizationSettings PreserveUnrecognizedGrants(AuthorizationSettings settings, AuthorizationSettings previous)
    {
        var stored = previous.Templates.ToDictionary(role => role.Key);
        return settings with
        {
            Templates = settings.Templates.Select(role => role with
            {
                Grants = [.. role.Grants.Where(grant => IsEditorGrant(grant.Permission)),
                    .. (stored.GetValueOrDefault(role.Key)?.Grants.Where(grant => !IsEditorGrant(grant.Permission)) ?? [])]
            }).ToArray()
        };
    }
    private static bool IsEditorGrant(string code) => code != PermissionCodes.ProjectBudgetSettlementEdit && PermissionsByCode.ContainsKey(code);
    private static HashSet<(string TemplateKey, string Permission, string Scope)> FixedCompanyScopes(AuthorizationSettings settings) =>
        settings.Templates.SelectMany(template => template.Grants.SelectMany(grant => grant.Scopes
            .Where(scope => AuthorizationActions.TryGetCompanyScope(scope, out _))
            .Select(scope => (template.Key, grant.Permission, scope)))).ToHashSet();

    private static bool RetainsMergedLabelRelationships(AuthorizationGrant grant, AuthorizationTemplate? previousRole) =>
        grant.Permission == ProductionMobilePermissions.ManageLabels
        && previousRole?.Grants.Any(old => old.Permission == grant.Permission
            && old.Scopes.Any(scope => AuthorizationActions.TryGetCompanyScope(scope, out _))
            && grant.Scopes.Where(scope => !AuthorizationActions.TryGetCompanyScope(scope, out _)).All(old.Scopes.Contains)) == true;

    private static void ValidateFixedCompanyScopes(AuthorizationSettings settings, AuthorizationSettings previous, Guid? companyId)
    {
        var before = FixedCompanyScopes(previous);
        var after = FixedCompanyScopes(settings);
        var editableScope = companyId is Guid company ? AuthorizationActions.CompanyScope(company) : null;
        if (before.Except(after).Concat(after.Except(before)).Any(item => item.Scope != editableScope))
            throw new UnauthorizedAccessException("只能修改当前公司的指定公司授权范围。");

        var previouslyFixed = before.Select(item => (item.TemplateKey, item.Permission)).ToHashSet();
        var previousRoles = previous.Templates.ToDictionary(role => role.Key);
        if (settings.Templates.Any(template => template.Grants.Any(grant =>
            previouslyFixed.Contains((template.Key, grant.Permission))
            && grant.Scopes.Any(scope => !AuthorizationActions.TryGetCompanyScope(scope, out _))
            && !RetainsMergedLabelRelationships(grant, previousRoles.GetValueOrDefault(template.Key)))))
            throw new PdmRuleException("指定公司授权不能直接扩大适用范围，请先核对并撤销原授权。");
    }

    private static bool IsVisiblePermission(PermissionDefinition permission) =>
        !permission.Hidden && permission.Code != "project.templates.assign";

    private static bool BlocksProjectAssignment(AuthorizationGrant grant) =>
        grant.Permission != PermissionCodes.DingTalkSelfBind && PermissionsByCode[grant.Permission].Scope != "project";

    private static string Actor(HttpContext http) => http.User.Identity?.Name ?? "";
    private static UserRole Role(HttpContext http) => Enum.TryParse<UserRole>(http.User.FindFirstValue(ClaimTypes.Role), out var role) ? role : UserRole.ProductionViewer;
    private static async Task Require(IPdmRepository repository, HttpContext http, string permission, CancellationToken ct)
    {
        if (!await repository.HasUserPermissionAsync(Actor(http), Role(http), permission, ct)) throw new UnauthorizedAccessException("当前账号未获准管理或查看权限中心。");
    }
}
