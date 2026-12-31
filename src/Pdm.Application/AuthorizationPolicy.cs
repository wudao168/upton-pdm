using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record AuthorizationDecision(string Permission, bool Allowed, string Reason, IReadOnlyList<string> Sources);

public static partial class AuthorizationPolicy
{
    public static IReadOnlyList<AuthorizationGrant> NewRoleDefaultGrants { get; } =
        [new(PermissionCodes.DingTalkSelfBind, ["company"])];

    public static AuthorizationTemplate ApplyNewRoleDefaults(AuthorizationTemplate role)
    {
        var defaults = NewRoleDefaultGrants.Where(grant => role.Grants.All(existing => existing.Permission != grant.Permission));
        // An explicit empty scope list overrides the preset for a newly created role.
        var grants = role.Grants.Where(grant => grant.Scopes.Count > 0 || NewRoleDefaultGrants.All(preset => preset.Permission != grant.Permission));
        return role with { Grants = grants.Concat(defaults).ToArray() };
    }

    public static FolderAccess FolderDefaults(AuthorizationSettings settings, Context context)
    {
        var decisions = Decisions(settings, context).Where(d => d.Allowed).Select(d => d.Permission).ToHashSet();
        if (decisions.Contains(AuthorizationActions.FolderManage)) return FolderAccess.All;
        var access = FolderAccess.None;
        if (decisions.Contains(AuthorizationActions.FolderView)) access |= FolderAccess.View;
        if (decisions.Contains(AuthorizationActions.FolderDownload)) access |= FolderAccess.Download;
        if (decisions.Contains(AuthorizationActions.FolderUpload)) access |= FolderAccess.Upload;
        if (decisions.Contains(AuthorizationActions.FolderEdit)) access |= FolderAccess.Edit;
        return access;
    }
    public static RolePermissionDirectory ProjectDirectory(RolePermissionDirectory directory, AuthorizationSettings? settings) => settings is null ? directory : directory with
    {
        Roles = directory.Roles.Select(role =>
        {
            var template = settings.Templates.FirstOrDefault(t => Same(t.RoleCode, role.Role));
            return role with
            {
                Name = template?.Name ?? role.Name,
                Description = template?.Description ?? role.Description,
                IsSystemAdministrator = false,
                Permissions = template is { IsActive: true }
                    ? template.Grants.Where(g => g.Scopes.Count > 0).Select(g => g.Permission).ToArray()
                    : []
            };
        }).ToArray()
    };

    public static AuthorizationSettings BindRoles(AuthorizationSettings settings)
    {
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var templates = new List<AuthorizationTemplate>(settings.Templates.Count);
        foreach (var template in settings.Templates)
        {
            var name = template.Name;
            // Earlier configurations allowed duplicate names. Keep every role and its assignments.
            for (var number = 2; !usedNames.Add(name); number++)
            {
                var suffix = $"（{number}）";
                name = template.Name[..Math.Min(template.Name.Length, 80 - suffix.Length)] + suffix;
            }
            templates.Add(template with
            {
                Name = name,
                RoleCode = template.AutomaticRelationship is null ? template.RoleCode ?? $"custom-{Guid.NewGuid():N}" : null
            });
        }
        return settings with { Templates = templates, RolesUnified = true };
    }

    public static bool IsRetirableBuiltInRole(string? roleCode) =>
        string.Equals(roleCode, "DrawingReviewer", StringComparison.OrdinalIgnoreCase);

    public static void CheckRoleDeletion(AuthorizationSettings previous, AuthorizationSettings next, string roleCode, bool isSystem, bool hasMembers)
    {
        if (isSystem && !IsRetirableBuiltInRole(roleCode)) throw new PdmRuleException("系统预置角色不能删除。");
        if (hasMembers) throw new PdmConflictException("该角色仍分配给用户，请先在用户设置中调整角色。");
        var keys = previous.Templates.Where(t => Same(t.RoleCode, roleCode)).Select(t => t.Key).ToHashSet();
        if (next.Assignments.Any(a => keys.Contains(a.TemplateKey)))
            throw new PdmConflictException("该角色仍有指定范围授权，请先撤销人员授权。");
    }

    public static AuthorizationSettings UpdateRole(AuthorizationSettings settings, string role, IReadOnlyList<string> permissions)
    {
        var template = settings.Templates.FirstOrDefault(t => t.RoleCode == role) ?? throw new PdmNotFoundException("岗位模板不存在。");
        var requested = FunctionPermissionCatalog.Expand(permissions.Concat([FunctionPermissionCatalog.SchemaMarker, ProjectCenterPermissions.SchemaMarker])).ToHashSet(StringComparer.Ordinal);
        var pending = new Queue<string>(requested);
        while (pending.TryDequeue(out var next)) foreach (var dependency in RolePermissionCatalog.Find(next)?.Dependencies ?? []) if (requested.Add(dependency)) pending.Enqueue(dependency);
        var codes = requested.Where(code => RolePermissionCatalog.Find(code) is { Hidden: false }).Distinct().ToArray();
        var updated = template with { Grants = codes.Select(code => new AuthorizationGrant(code, template.Grants.FirstOrDefault(g => g.Permission == code)?.Scopes ?? ["company"])).ToArray() };
        return settings with { Templates = settings.Templates.Select(t => t.Key == template.Key ? updated : t).ToArray() };
    }
    public static Project ApplyCapabilities(AuthorizationSettings settings, Context context)
        => ApplyCapabilities(CreateGrantSnapshot(settings, context));

    public static Project ApplyCapabilities(ProjectGrantSnapshot grants)
    {
        var context = grants.Resource;
        var project = context.Project;
        var allowed = RolePermissionCatalog.Permissions.Where(p => p.Scope == "project" && grants.Allows(p.Code)).Select(p => p.Code).ToHashSet();
        var read = allowed.Contains(PermissionCodes.ProjectContentView);
        var write = allowed.Contains(ProjectCenterPermissions.Write);
        return project with
        {
            EffectiveProjectPermissions = allowed.ToArray(), CanReadContent = read,
            CanAssignExecutionUnit = write && project.ParentProjectId is null && allowed.Contains(PermissionCodes.ProjectExecutionAssign),
            CanManageMainStaffing = write && project.ParentProjectId is null && project.ExecutionUnitId is not null && allowed.Contains(PermissionCodes.ProjectStaffingManage),
            CanReassignPrimaryManager = grants.Staffing.ReassignPrimaryManager,
            CanAssignDesigners = grants.Staffing.AssignDesigners,
            CanManagePhaseOwners = grants.Staffing.ManagePhaseOwners,
            CanAssignChildProjectManager = grants.Staffing.AssignChildProjectManager,
            CanAssignCustomProjectPositions = grants.Staffing.AssignCustomPositions,
            CanSubmitArchive = read && allowed.Contains(AuthorizationActions.ArchiveSubmit) && allowed.Contains("document.archive"),
            DocumentCount = read ? project.DocumentCount : null, ModelDocumentCount = read ? project.ModelDocumentCount : null,
            DrawingDocumentCount = read ? project.DrawingDocumentCount : null, BusinessStatus = read ? project.BusinessStatus : null,
            RootDocumentCheckedOutBy = read ? project.RootDocumentCheckedOutBy : null
        };
    }
    public sealed record Context(UserAccount User, Project Project, Project Root, OrganizationDirectory Directory,
        ProjectContactInformation? Contacts = null, string? FolderTemplate = null, IReadOnlySet<Guid>? Ancestors = null);

    public sealed record ProjectGrantSnapshot(Context Resource, IReadOnlySet<string> Permissions)
    {
        public ProjectStaffingAccess Staffing { get; init; }
        public bool Allows(string permission) => Permissions.Contains(permission);
    }

    public readonly record struct ProjectStaffingAccess(bool AssignDesigners, bool ManagePhaseOwners,
        bool AssignChildProjectManager, bool AssignCustomPositions, bool ReassignPrimaryManager = false);

    private static ProjectGrantSnapshot CreateGrantSnapshot(AuthorizationSettings settings, Context context) =>
        new(context, Decisions(settings, context, out var staffing).Where(item => item.Allowed).Select(item => item.Permission).ToHashSet())
        { Staffing = staffing };

    public static IReadOnlySet<string> PotentialPermissions(AuthorizationSettings settings, UserAccount user, Guid? companyId)
    {
        if (!user.IsActive) return new HashSet<string>();
        var codes = PotentialPermissionCodes(settings, user.EffectiveRoleCodes, user.Username, companyId);
        var companyCodes = CompanyPermissionCodes(settings, user, companyId, divisionManager: false);
        var canViewSomeProjects = codes.Contains(PermissionCodes.ProjectView);
        // 旧聚合权限只作接口兼容查询；不反向展开成已撤销的细粒度操作。
        foreach (var definition in RolePermissionCatalog.Permissions.Where(p => p.LegacyPermission is not null && codes.Contains(p.Code))) codes.Add(definition.LegacyPermission!);
        codes.RemoveWhere(code => RolePermissionCatalog.Find(code) is { Scope: not "project" }
            && !IncludesPermission(companyCodes, code, code == AuthorizationActions.ProjectReporting && canViewSomeProjects));
        codes.Add(ProjectCenterPermissions.SchemaMarker);
        return codes;
    }

    public static bool GlobalAllows(AuthorizationSettings settings, UserAccount user, Guid? companyId, string permission)
    {
        if (!user.IsActive) return false;
        var companyCodes = CompanyPermissionCodes(settings, user, companyId, divisionManager: false);
        var canViewSomeProjects = permission == AuthorizationActions.ProjectReporting
            && PotentialPermissionCodes(settings, user.EffectiveRoleCodes, user.Username, companyId).Contains(PermissionCodes.ProjectView);
        return IncludesPermission(companyCodes, permission, canViewSomeProjects);
    }

    private static HashSet<string> PotentialPermissionCodes(AuthorizationSettings settings, IReadOnlyList<string> roleCodes,
        string? username, Guid? companyId)
    {
        var explicitKeys = settings.Assignments.Where(a => username is not null && Same(a.Username, username) && a.CompanyId == companyId)
            .Select(a => a.TemplateKey).ToHashSet();
        return settings.Templates.Where(t => t.IsActive && (t.RoleCode is not null && roleCodes.Contains(t.RoleCode, StringComparer.OrdinalIgnoreCase)
                || explicitKeys.Contains(t.Key)))
            .SelectMany(t => t.Grants).Where(g => g.Scopes.Any(scope =>
                !AuthorizationActions.TryGetCompanyScope(scope, out var target) || target == companyId))
            .Select(g => g.Permission).ToHashSet(StringComparer.Ordinal);
    }

    public static (bool View, bool Edit, bool DivisionManager) ProjectApplicationBudget(AuthorizationSettings settings, UserAccount user,
        Guid companyId, OrganizationDirectory directory)
    {
        if (!user.IsActive) return default;
        var divisionManager = IsCompanyDivisionManager(user, companyId, directory);
        var codes = CompanyPermissionCodes(settings, user, companyId, divisionManager);
        var view = IncludesPermission(codes, PermissionCodes.ProjectApplicationBudgetView);
        return (view, view && IncludesPermission(codes, PermissionCodes.ProjectApplicationBudgetEdit), divisionManager);
    }

    private static bool IsCompanyDivisionManager(UserAccount user, Guid companyId, OrganizationDirectory directory)
    {
        if (user.CompanyId != companyId) return false;
        var divisions = directory.Units.Where(unit => unit.IsActive && unit.OrganizationId == companyId
            && unit.Kind == OrganizationUnitKind.BusinessDivision).Select(unit => unit.Id).ToHashSet();
        return directory.Managers.Any(manager => divisions.Contains(manager.UnitId)
            && (Same(manager.PrimaryManager, user.Username) || manager.CollaborativeManagers.Any(actor => Same(actor, user.Username))));
    }

    private static HashSet<string> CompanyPermissionCodes(AuthorizationSettings settings, UserAccount user, Guid? companyId,
        bool divisionManager)
    {
        var codes = settings.Templates.Where(template => template.IsActive && (template.AutomaticRelationship is null
                ? template.RoleCode is not null && user.EffectiveRoleCodes.Contains(template.RoleCode, StringComparer.OrdinalIgnoreCase)
                    || settings.Assignments.Any(assignment => assignment.TemplateKey == template.Key && Same(assignment.Username, user.Username)
                        && assignment.CompanyId == companyId && assignment.Scope == "company")
                : divisionManager && template.AutomaticRelationship == AuthorizationActions.CompanyDivisionManager))
            .SelectMany(template => template.Grants.Where(grant => template.AutomaticRelationship is null || PermissionCodes.IsProjectApplicationBudget(grant.Permission)))
            .Where(grant => grant.Scopes.Any(scope => scope == "company"
                || AuthorizationActions.TryGetCompanyScope(scope, out var target) && target == companyId
                || scope == AuthorizationActions.CompanyDivisionManager && divisionManager && PermissionCodes.IsProjectApplicationBudget(grant.Permission)))
            .Select(grant => grant.Permission).ToHashSet();
        foreach (var p in RolePermissionCatalog.Permissions.Where(p => p.LegacyPermission is not null && codes.Contains(p.Code))) codes.Add(p.LegacyPermission!);
        return codes;
    }

    internal static bool GlobalAllows(AuthorizationSettings settings, IReadOnlyList<string> roleCodes, string? username, Guid? companyId, string permission)
    {
        var codes = settings.Templates.Where(t => t.IsActive && (t.RoleCode is not null && roleCodes.Contains(t.RoleCode, StringComparer.OrdinalIgnoreCase)
            || username is not null && settings.Assignments.Any(a => a.TemplateKey == t.Key && Same(a.Username, username) && a.CompanyId == companyId && a.Scope == "company")))
            .SelectMany(t => t.Grants).Where(g => g.Scopes.Any(scope =>
                scope == "company" || AuthorizationActions.TryGetCompanyScope(scope, out var target) && target == companyId))
            .Select(g => g.Permission).ToHashSet();
        foreach (var p in RolePermissionCatalog.Permissions.Where(p => p.LegacyPermission is not null && codes.Contains(p.Code))) codes.Add(p.LegacyPermission!);
        bool Allows(string code, HashSet<string> visiting)
        {
            if (!codes.Contains(code) || !visiting.Add(code)) return false;
            var definition = RolePermissionCatalog.Find(code);
            var allowed = definition is not null && definition.Dependencies.All(d => Allows(d, visiting));
            visiting.Remove(code); return allowed;
        }
        return Allows(permission, []);
    }
    private static bool IncludesPermission(HashSet<string> codes, string permission, bool allowScopedProjectViewDependency = false)
    {
        bool Allows(string code, HashSet<string> visiting)
        {
            var configured = codes.Contains(code) || (allowScopedProjectViewDependency && code == PermissionCodes.ProjectView);
            if (!configured || !visiting.Add(code)) return false;
            var definition = RolePermissionCatalog.Find(code);
            var allowed = definition is not null && definition.Dependencies.All(d => Allows(d, visiting));
            visiting.Remove(code); return allowed;
        }
        return Allows(permission, []);
    }

    public static async Task<bool> CanAsync(IPdmRepository repository, Guid projectId, string actor, string permission, CancellationToken ct)
    {
        if (TryGetRequestProjectGrant(projectId, actor, out var grant)) return grant?.Allows(permission) == true;
        var context = await CreateContextAsync(repository, projectId, actor, ct);
        if (context is null) return false;
        return Decide(await repository.GetAuthorizationSettingsAsync(ct), context, permission).Allowed;
    }

    public static async Task<Context?> CreateContextAsync(IPdmRepository repository, Guid projectId, string actor, CancellationToken ct)
    {
        if (TryGetRequestProjectGrant(projectId, actor, out var grant)) return grant?.Resource;
        if (string.IsNullOrWhiteSpace(actor)) return null;
        var user = await repository.FindUserAsync(actor, ct);
        if (user?.IsActive != true) return null;
        return await ReadProjectContextAsync(repository, projectId, user, ct);
    }

    public static async Task<ProjectGrantSnapshot?> ReadProjectGrantAsync(IPdmRepository repository, Guid projectId,
        UserAccount user, AuthorizationSettings settings, CancellationToken ct)
    {
        if (!user.IsActive) return null;
        var context = await ReadProjectContextAsync(repository, projectId, user, ct);
        return context is null ? null : CreateGrantSnapshot(settings, context);
    }

    public static async Task<ProjectGrantSnapshot?> ReadProjectGrantAsync(IPdmRepository repository, Guid projectId, string actor, CancellationToken ct)
    {
        if (TryGetRequestProjectGrant(projectId, actor, out var grant)) return grant;
        var context = await CreateContextAsync(repository, projectId, actor, ct);
        return context is null ? null : CreateGrantSnapshot(await repository.GetAuthorizationSettingsAsync(ct), context);
    }

    public static bool TryGetRequestProjectGrant(Guid projectId, string actor, out ProjectGrantSnapshot? grant)
    {
        var tenant = TenantContext.Current;
        if (tenant is { ResourceAuthorizationComputedForRead: true } && tenant.ResourceProjectId == projectId && Same(tenant.Username, actor))
        {
            grant = tenant.ReadResourceAuthorization;
            return true;
        }
        grant = null;
        return false;
    }

    private static Task<Context?> ReadProjectContextAsync(IPdmRepository repository, Guid projectId, UserAccount user, CancellationToken ct) =>
        CreateContextAsync(projectId, user, id => repository.FindProjectAsync(id, ct),
            company => CanAccessProjectCompanyAsync(repository, user, company, ct), () => repository.GetOrganizationDirectoryAsync(ct),
            id => repository.FindProjectContactInformationAsync(id, ct));

    internal static async Task<IReadOnlyList<string>> FilterProjectUsersAsync(IPdmRepository repository, Project project,
        OrganizationDirectory directory, AuthorizationSettings settings, IEnumerable<OrganizationDirectoryUser> candidates,
        IReadOnlyList<string> permissions, CancellationToken ct, Func<IReadOnlySet<string>, bool>? additionalCheck = null)
    {
        var projects = new Dictionary<Guid, Project?> { [project.Id] = project };
        ProjectContactInformation? contacts = null;
        var contactsLoaded = false;
        async Task<Project?> FindProject(Guid id)
        {
            if (!projects.TryGetValue(id, out var value)) projects[id] = value = await repository.FindProjectAsync(id, ct);
            return value;
        }
        async Task<ProjectContactInformation?> FindContacts(Guid rootId)
        {
            if (!contactsLoaded)
            {
                contacts = await repository.FindProjectContactInformationAsync(rootId, ct);
                contactsLoaded = true;
            }
            return contacts;
        }

        var result = new List<string>();
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!candidate.IsActive) continue;
            var account = new UserAccount(Guid.Empty, candidate.Username, candidate.DisplayName, "", candidate.Role, true,
                RoleCode: candidate.EffectiveRoleCode, CompanyId: candidate.CompanyId, RoleCodes: candidate.EffectiveRoleCodes);
            var context = await CreateContextAsync(project.Id, account, FindProject,
                id => CanAccessProjectCompanyAsync(repository, account, id, ct), () => Task.FromResult(directory), FindContacts);
            if (context is null) continue;
            var allowed = Decisions(settings, context).Where(decision => decision.Allowed).Select(decision => decision.Permission).ToHashSet();
            if (permissions.All(allowed.Contains) && (additionalCheck is null || additionalCheck(allowed))) result.Add(candidate.Username);
        }
        return result;
    }

    public static async Task<IReadOnlyList<Guid>> FilterProjectsAsync(IPdmRepository repository, IReadOnlyCollection<Guid> projectIds,
        string actor, string permission, CancellationToken ct)
    {
        if (projectIds.Count == 0 || string.IsNullOrWhiteSpace(actor)) return [];
        var resources = await repository.FindProjectsAsync(projectIds, ct);
        var grants = await ReadProjectGrantsAsync(repository, projectIds, resources, actor, ct);
        return projectIds.Where(id => grants.TryGetValue(id, out var grant) && grant.Allows(permission)).ToArray();
    }

    public static async Task<IReadOnlyDictionary<Guid, ProjectGrantSnapshot>> ReadProjectGrantsAsync(IPdmRepository repository,
        IReadOnlyCollection<Guid> projectIds, IReadOnlyCollection<Project> resources, string actor, CancellationToken ct,
        OrganizationDirectory? directory = null, string? includeApplicationRootForPermission = null)
    {
        var result = new Dictionary<Guid, ProjectGrantSnapshot>(projectIds.Count);
        if (projectIds.Count == 0 || string.IsNullOrWhiteSpace(actor)) return result;
        var user = await repository.FindUserAsync(actor, ct);
        if (user?.IsActive != true) return result;
        var settings = await repository.GetAuthorizationSettingsAsync(ct);
        var organization = new Lazy<Task<OrganizationDirectory>>(() => directory is null ? repository.GetOrganizationDirectoryAsync(ct) : Task.FromResult(directory));
        var projects = resources.ToDictionary(project => project.Id, project => (Project?)project);
        var contactInformation = new Dictionary<Guid, ProjectContactInformation?>();
        var companyAccess = new Dictionary<Guid, bool>();

        // 仅在本次授权计算内按主项目复用。未命中的主项目也记录为空，避免逐项回查。
        var roots = new HashSet<Guid>();
        foreach (var id in projectIds)
        {
            if (projects.GetValueOrDefault(id) is not { } project) continue;
            var rootId = project.ParentProjectId is null ? id : project.RootProjectId ?? project.ParentProjectId.Value;
            if (projects.GetValueOrDefault(rootId) is { ParentProjectId: null } root
                && project.OrganizationId == root.OrganizationId && await CompanyAsync(root.OrganizationId))
                roots.Add(rootId);
        }
        if (roots.Count > 1)
        {
            foreach (var batch in roots.Chunk(500))
            {
                var contacts = await repository.FindProjectContactsAsync(batch, ct);
                foreach (var id in batch) contactInformation[id] = contacts.GetValueOrDefault(id);
            }
        }

        async Task<Project?> ProjectAsync(Guid id)
        {
            if (!projects.TryGetValue(id, out var value)) projects[id] = value = await repository.FindProjectAsync(id, ct);
            return value;
        }
        async Task<ProjectContactInformation?> ContactAsync(Guid id)
        {
            if (!contactInformation.TryGetValue(id, out var value)) contactInformation[id] = value = await repository.FindProjectContactInformationAsync(id, ct);
            return value;
        }
        async Task<bool> CompanyAsync(Guid? id)
        {
            if (id is null) return await CanAccessProjectCompanyAsync(repository, user, null, ct);
            if (!companyAccess.TryGetValue(id.Value, out var value))
                companyAccess[id.Value] = value = await CanAccessProjectCompanyAsync(repository, user, id, ct);
            return value;
        }

        foreach (var projectId in projectIds)
        {
            ct.ThrowIfCancellationRequested();
            if (!projects.ContainsKey(projectId)) continue;
            var context = await CreateContextAsync(projectId, user, ProjectAsync, CompanyAsync, () => organization.Value, ContactAsync);
            if (context is null) continue;
            var snapshot = CreateGrantSnapshot(settings, context);
            result[projectId] = snapshot;
            if (includeApplicationRootForPermission is not null && snapshot.Allows(includeApplicationRootForPermission)
                && context.Root.SourceApplicationId.HasValue && context.Root.Id != projectId && !result.ContainsKey(context.Root.Id))
            {
                var mainProject = await CreateContextAsync(context.Root.Id, user, ProjectAsync, CompanyAsync, () => organization.Value, ContactAsync);
                if (mainProject is not null) result[context.Root.Id] = CreateGrantSnapshot(settings, mainProject);
            }
        }
        return result;
    }

    private static async Task<Context?> CreateContextAsync(Guid projectId, UserAccount user,
        Func<Guid, Task<Project?>> findProject, Func<Guid?, Task<bool>> canAccessCompany,
        Func<Task<OrganizationDirectory>> findDirectory, Func<Guid, Task<ProjectContactInformation?>> findContactInformation)
    {
        var project = await findProject(projectId);
        if (project is null) return null;
        var root = project.ParentProjectId is null ? project : await findProject(project.RootProjectId ?? project.ParentProjectId.Value);
        if (root is null || root.OrganizationId != project.OrganizationId || root.ParentProjectId is not null) return null;
        if (!await canAccessCompany(project.OrganizationId)) return null;
        var ancestors = new HashSet<Guid>();
        var parentId = project.ParentProjectId;
        while (parentId is Guid parent && ancestors.Add(parent))
        {
            var node = parent == root.Id ? root : await findProject(parent);
            if (node is null || node.OrganizationId != project.OrganizationId || ancestors.Count > 100) return null;
            parentId = node.ParentProjectId;
        }
        if (parentId is not null) return null;
        return new(user, project, root, await findDirectory(), await findContactInformation(root.Id), Ancestors: ancestors);
    }

    internal static async Task<bool> CanAccessProjectCompanyAsync(IPdmRepository repository, UserAccount user, Guid? organizationId, CancellationToken ct)
    {
        if (TenantContext.CompanyId is Guid company && company != organizationId) return false;
        if (TenantContext.Current is not null || user.CompanyId is not Guid primary || organizationId is not Guid owner || owner == primary)
            return true;
        var companies = await repository.GetUserCompanyScopeAsync(user.Username, ct);
        return companies?.CrossCompanyView == true && companies.AccessibleCompanyIds.Contains(owner);
    }

    public static AuthorizationDecision Decide(AuthorizationSettings settings, Context context, string permission) =>
        Decisions(settings, context, out _, permission).FirstOrDefault() ?? new(permission, false, "未注册的权限", []);

    public static IReadOnlyList<AuthorizationDecision> Decisions(AuthorizationSettings settings, Context context) =>
        Decisions(settings, context, out _);

    private static IReadOnlyList<AuthorizationDecision> Decisions(AuthorizationSettings settings, Context context, out ProjectStaffingAccess staffing, string? onlyPermission = null)
    {
        var sources = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var matchedScopes = new Dictionary<(string? Template, string Scope), bool>();
        var independentStaffing = false;
        if (context.User.IsActive)
        foreach (var template in settings.Templates.Where(t => t.IsActive))
        {
            var automatic = template.RoleCode is not null && context.User.EffectiveRoleCodes.Contains(template.RoleCode, StringComparer.OrdinalIgnoreCase);
            if (!automatic && !settings.Assignments.Any(a => a.TemplateKey == template.Key && Same(a.Username, context.User.Username) && AssignmentMatches(a, context))) continue;
            var sourceName = template.Name + (automatic ? "（公司岗位）" : "（指定范围授权）");
            foreach (var grant in template.Grants)
            {
                if (grant.Permission == PermissionCodes.DingTalkSelfBind && !automatic
                    && !settings.Assignments.Any(a => a.TemplateKey == template.Key && Same(a.Username, context.User.Username)
                        && a.CompanyId == context.Project.OrganizationId && a.Scope == "company")) continue;
                if (!grant.Scopes.Any(scope => {
                    var roleScoped = AuthorizationRoleProjectScope.IsRoleScope(scope);
                    var key = (roleScoped ? template.Key : null, scope);
                    if (!matchedScopes.TryGetValue(key, out var matches))
                        matchedScopes[key] = matches = roleScoped
                            ? RoleProjectScopeMatches(scope, template.ProjectPositionKeys, context, settings.Positions)
                            : ScopeMatches(scope, context, settings.Positions);
                    return matches;
                })) continue;
                // 协同分工不能转让他人的主经理职务。只有独立匹配的公司或管理单位授权允许代为配置。
                if (grant.Permission == PermissionCodes.ProjectStaffingManage && !independentStaffing)
                    independentStaffing = grant.Scopes.Contains("company") || grant.Scopes.Contains("division-manager")
                        && ScopeMatches("division-manager", context, settings.Positions);
                if (!sources.TryGetValue(grant.Permission, out var list)) sources[grant.Permission] = list = [];
                list.Add(sourceName);
            }
        }
        foreach (var definition in RolePermissionCatalog.Permissions.Where(p => p.LegacyPermission is not null && sources.ContainsKey(p.Code)))
        {
            if (!sources.TryGetValue(definition.LegacyPermission!, out var list)) sources[definition.LegacyPermission!] = list = [];
            list.AddRange(sources[definition.Code]);
        }
        var visiting = new HashSet<string>();
        var evaluated = new Dictionary<string, bool>();
        bool Allows(string code)
        {
            if (evaluated.TryGetValue(code, out var cached)) return cached;
            if (!sources.ContainsKey(code) || !RolePermissionCatalog.ByCode.TryGetValue(code, out var definition)) return evaluated[code] = false;
            if (!visiting.Add(code)) return false;
            var allowed = definition.Dependencies.All(Allows);
            visiting.Remove(code);
            return evaluated[code] = allowed;
        }
        var project = context.Project;
        var root = context.Root;
        var canWrite = Allows(ProjectCenterPermissions.Write);
        var hasExecutionUnit = (project.ExecutionUnitId ?? root.ExecutionUnitId) is not null;
        var assignDesigners = canWrite && root.ExecutionUnitId is not null && root.OrganizationId is not null
            && Allows(PermissionCodes.ProjectDesignerAssign);
        var canManageMainStaffing = canWrite && project.ParentProjectId is null && project.ExecutionUnitId is not null
            && Allows(PermissionCodes.ProjectStaffingManage);
        var primary = Same(project.PrimaryProjectManager, context.User.Username);
        var access = new ProjectStaffingAccess(assignDesigners,
            canWrite && root.ExecutionUnitId is not null && root.OrganizationId is not null && Allows(AuthorizationActions.ProjectPhaseOwnersManage),
            canWrite && project.ParentProjectId is not null && Allows(PermissionCodes.ProjectChildManagerAssign),
            canWrite && hasExecutionUnit && Allows(PermissionCodes.ProjectCustomPositionAssign) && Allows(ProjectCenterPermissions.Tab("information")),
            canManageMainStaffing && (primary ? Allows("project.staffing.replace-self") : independentStaffing));
        staffing = access;

        string[] Sources(string code)
        {
            if (!sources.TryGetValue(code, out var names) || names.Count == 0) return [];
            return names.Count == 1 ? [names[0]] : names.Distinct().ToArray();
        }

        return RolePermissionCatalog.Permissions.Where(p => onlyPermission is null || p.Code == onlyPermission).Select(p => {
            var allowed = Allows(p.Code);
            var reason = !context.User.IsActive ? "账号已停用" : allowed ? "授权允许；执行时仍须满足目录、锁定及流程状态条件" : sources.ContainsKey(p.Code) ? "缺少当前项目范围内的前置查看或功能权限" : "未在当前项目范围内获得此权限";
            if (allowed)
            {
                var blocked = p.Code switch
                {
                    PermissionCodes.ProjectManagerClaim => ProjectManagerClaimBlock(context),
                    PermissionCodes.ProjectStaffingManage when !canManageMainStaffing => "仅可在已指定执行单位且有写入权限的主项目配置人员。",
                    "project.staffing.replace-self" when !primary || !access.ReassignPrimaryManager => "仅当前主项目经理可在有人员配置权限的项目转让本人职务。",
                    PermissionCodes.ProjectChildManagerAssign when !access.AssignChildProjectManager => "仅可在有写入权限的子项目分配负责人。",
                    PermissionCodes.ProjectDesignerAssign when !access.AssignDesigners => "分配设计人员须有项目写入权限，并先指定主项目执行事业部。",
                    PermissionCodes.ProjectCustomPositionAssign when !access.AssignCustomPositions => "分配自定义岗位须有项目信息和写入权限，并先指定执行单位。",
                    AuthorizationActions.ProjectPhaseOwnersManage when !access.ManagePhaseOwners => "配置阶段负责人须有写入权限，并先指定主项目执行单位。",
                    _ => null
                };
                if (blocked != null) return new AuthorizationDecision(p.Code, false, blocked, Sources(p.Code));
            }
            return new AuthorizationDecision(p.Code, allowed, reason, Sources(p.Code));
        }).ToArray();
    }

    private static string? ProjectManagerClaimBlock(Context context)
    {
        var project = context.Project;
        if (project.ParentProjectId is not null || !project.IsActive) return "仅可认领启用的主项目。";
        if (project.OrganizationId is not Guid company || context.User.CompanyId != company)
            return "仅可认领本人所属公司的主项目。";
        if (!string.IsNullOrWhiteSpace(project.PrimaryProjectManager)) return "该项目已有项目经理，请刷新后查看。";
        if (project.ExecutionUnitId is not Guid unit || !context.Directory.Units.Any(u => u.Id == unit &&
            u.OrganizationId == company && u.IsActive && u.Kind == OrganizationUnitKind.BusinessDivision))
            return "请先为主项目分配有效的执行事业部。";
        return null;
    }

    public static bool AssignmentMatches(AuthorizationAssignment assignment, Context context)
    {
        if (assignment.CompanyId != context.Project.OrganizationId) return false;
        return assignment.Scope switch
        {
            "company" => assignment.TargetId is null,
            "project" => assignment.TargetId == context.Project.Id,
            "subtree" => assignment.TargetId == context.Project.Id || assignment.TargetId == context.Root.Id || assignment.TargetId is Guid ancestor && context.Ancestors?.Contains(ancestor) == true,
            "department" => Within(context.Project.ExecutionUnitId ?? context.Root.ExecutionUnitId, assignment.TargetId, context.Directory),
            _ => false
        };
    }

    private static bool RoleProjectScopeMatches(string scope, IReadOnlyList<string>? keys, Context context,
        IReadOnlyList<ProjectPositionDefinition> positions)
    {
        if (keys is not { Count: > 0 }) return false;
        var project = scope == AuthorizationRoleProjectScope.MainAndChildren ? context.Root : context.Project;
        var actor = context.User.Username;
        var direct = project.DirectStaffing;
        var contacts = project.Id == context.Root.Id ? context.Contacts : null;
        bool Member(IEnumerable<string> users) => users.Any(user => Same(user, actor));
        bool Contact(string? users) => Names(users ?? "").Any(user => Same(user, actor) || Same(user, context.User.DisplayName));

        return keys.Any(key => key switch
        {
            AuthorizationRoleProjectScope.ProjectManager => Same(direct is null ? project.PrimaryProjectManager : direct.PrimaryManager, actor)
                || Member(direct?.CollaborativeManagers ?? project.CollaborativeProjectManagers),
            AuthorizationRoleProjectScope.DesignLead => direct is null
                ? Same(project.DesignLead, actor) || Member(project.DesignLeads)
                : Member(direct.DesignLeads),
            AuthorizationRoleProjectScope.Designer => Member(project.Designers),
            AuthorizationRoleProjectScope.Sales => Contact(contacts?.SalesPeople),
            AuthorizationRoleProjectScope.Presales => Contact(contacts?.PresalesPeople),
            _ when key.StartsWith(AuthorizationRoleProjectScope.PhasePrefix, StringComparison.Ordinal) =>
                Member(Names(project.PhaseOwners.GetValueOrDefault(key[AuthorizationRoleProjectScope.PhasePrefix.Length..], ""))),
            _ when key.StartsWith(AuthorizationRoleProjectScope.CustomPrefix, StringComparison.Ordinal) =>
                positions.FirstOrDefault(position => !position.IsSystem && position.IsActive
                    && position.Key == key[AuthorizationRoleProjectScope.CustomPrefix.Length..]) is { } position
                && Member(project.CustomPositionMembers.GetValueOrDefault(position.Key, [])),
            _ => false,
        });
    }

    public static bool ScopeMatches(string scope, Context c, IReadOnlyList<ProjectPositionDefinition> positions)
    {
        if (AuthorizationActions.TryGetCompanyScope(scope, out var companyId)) return c.Project.OrganizationId == companyId;
        var actor = c.User.Username;
        bool Manager(Project p) => Same(p.PrimaryProjectManager, actor) || p.CollaborativeProjectManagers.Any(x => Same(x, actor));
        bool Lead(Project p) => Same(p.DesignLead, actor) || p.DesignLeads.Any(x => Same(x, actor));
        bool IncludesActor(string? names) => Names(names ?? "").Any(name => Same(name, actor));
        bool Electrical(Project p) => IncludesActor(p.PhaseOwners.GetValueOrDefault("ElectricalEngineer")) || IncludesActor(p.PhaseOwners.GetValueOrDefault("ElectricalHardware"));
        bool Engineer(Project p) => p.Designers.Any(x => Same(x, actor)) || Electrical(p);
        var unit = c.Project.ExecutionUnitId ?? c.Root.ExecutionUnitId;
        bool ManagesUnit()
        {
            if (unit is null || c.Project.OrganizationId is not Guid company || c.Root.OrganizationId != company) return false;
            var visited = new HashSet<Guid>();
            var current = unit;
            while (current is Guid id && visited.Add(id))
            {
                var node = c.Directory.Units.FirstOrDefault(item => item.Id == id && item.OrganizationId == company && item.IsActive);
                if (node is null) return false;
                if (c.Directory.Managers.Any(m => m.UnitId == id && (Same(m.PrimaryManager, actor)
                    || m.CollaborativeManagers.Any(x => Same(x, actor))))) return true;
                current = node.ParentUnitId;
            }
            return false;
        }
        bool Custom(ProjectPositionDefinition p) => p.IsActive && (c.Project.CustomPositionMembers.GetValueOrDefault(p.Key, []).Any(x => Same(x, actor))
            || p.Scope == "subtree" && c.Root.CustomPositionMembers.GetValueOrDefault(p.Key, []).Any(x => Same(x, actor)));
        bool AssignedContact(string? names) => Names(names ?? "").Any(name =>
        {
            if (Same(name, actor)) return true;
            if (!Same(name, c.User.DisplayName)) return false;
            var matches = c.Directory.Users.Where(user => user.CompanyId == c.Project.OrganizationId);
            return !matches.Any(user => Same(user.Username, name))
                && matches.Where(user => Same(user.DisplayName, name)).Select(user => user.Username).Take(2).SequenceEqual([actor], StringComparer.OrdinalIgnoreCase);
        });
        return scope switch
        {
            "company" => true,
            AuthorizationRoleProjectScope.AssignedProjects => Manager(c.Root) || Lead(c.Root) || Manager(c.Project) || Lead(c.Project)
                || c.Project.Designers.Any(name => Same(name, actor)) || c.Project.PhaseOwners.Values.Any(IncludesActor)
                || Electrical(c.Root) || positions.Any(position => !position.IsSystem && Custom(position))
                || AssignedContact(c.Contacts?.SalesPeople) || AssignedContact(c.Contacts?.PresalesPeople),
            "MainManager" => Manager(c.Root),
            "ChildManager" => c.Project.ParentProjectId is not null && Manager(c.Project),
            "MainDesigner" => Lead(c.Root) || Lead(c.Project),
            "Engineer" => Engineer(c.Project) || Engineer(c.Root) && c.Root.PhaseOwners.Any(p => p.Key is "ElectricalEngineer" or "ElectricalHardware" && Names(p.Value).Any(x => Same(x, actor))),
            "primary-project-manager" => Same(c.Project.PrimaryProjectManager, actor),
            "root-primary-manager" => Same(c.Root.PrimaryProjectManager, actor),
            "project-manager" => Manager(c.Project),
            "current-designer" => c.Project.Designers.Any(x => Same(x, actor)),
            "root-design-lead" => c.Project.ParentProjectId is null && Lead(c.Project),
            "current-hardware" => Names(c.Project.PhaseOwners.GetValueOrDefault("ElectricalHardware", "")).Any(x => Same(x, actor)),
            "project-lead" => Lead(c.Project),
            "project-designer" => Lead(c.Project) || c.Project.Designers.Any(x => Same(x, actor)),
            "division-manager" => ManagesUnit(),
            "division-member" => c.Directory.Memberships.Any(m => Same(m.Username, actor) && Within(m.UnitId, unit, c.Directory)),
            "sales-contact" => Names(c.Contacts?.SalesPeople ?? "").Any(x => Same(x, actor) || Same(x, c.User.DisplayName)),
            "presales-contact" => Names(c.Contacts?.PresalesPeople ?? "").Any(x => Same(x, actor) || Same(x, c.User.DisplayName)),
            "commercial-folder" => c.FolderTemplate is "presales" or "customer-files",
            "release-folder" => c.FolderTemplate == "release",
            "Other" => !Manager(c.Root) && !Manager(c.Project) && !Lead(c.Root) && !Lead(c.Project) && !Engineer(c.Project) && !Engineer(c.Root) && !positions.Where(p => !p.IsSystem).Any(Custom),
            _ => positions.FirstOrDefault(p => p.Key == scope) is { } position && Custom(position)
        };
    }

    public static IReadOnlySet<Guid> ProjectAncestors(Project project, IEnumerable<Project> projects)
    {
        var byId = projects.ToDictionary(p => p.Id);
        var result = new HashSet<Guid>(); var parent = project.ParentProjectId;
        while (parent is Guid id && result.Add(id)) parent = byId.GetValueOrDefault(id)?.ParentProjectId;
        if (project.RootProjectId is Guid root && root != project.Id) result.Add(root);
        return result;
    }
    public static bool Within(Guid? unitId, Guid? ancestor, OrganizationDirectory directory)
    {
        if (ancestor is null) return false;
        var seen = new HashSet<Guid>();
        while (unitId is Guid id && seen.Add(id))
        { if (id == ancestor) return true; unitId = directory.Units.FirstOrDefault(u => u.Id == id && u.IsActive)?.ParentUnitId; }
        return false;
    }
    private static IEnumerable<string> Names(string text) => text.Split(['、', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
