using System.Collections.Concurrent;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository : IPdmRepository
{
    internal InMemoryMaterialRepository? MaterialApplications { private get; set; }
    private readonly object gate = new();
    private readonly ConcurrentDictionary<Guid, Project> projects = new();
    private readonly ConcurrentDictionary<Guid, PdmDocument> documents = new();
    private readonly ConcurrentDictionary<(Guid DrawingId, Guid ModelId), DocumentModelDrawingRelation> documentRelations = new();
    private readonly ConcurrentDictionary<Guid, ProjectFolder> projectFolders = new();
    private readonly Dictionary<string, ProjectFolderTemplateNode> folderTemplate = CreateDefaultFolderTemplate();
    private readonly ConcurrentDictionary<Guid, UserAccount> users = new();
    private readonly ConcurrentDictionary<string, UserProfile> userProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, PasswordResetTask> passwordResetTasks = new();
    private readonly ConcurrentDictionary<string, RoleDefinition> roleDefinitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlySet<string>> rolePermissions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, PdmCustomer> customers = new();
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<string>> projectResponsibles = new();
    private readonly ConcurrentDictionary<Guid, ProjectOrganization> organizations = new();
    private readonly ConcurrentDictionary<Guid, OrganizationUnit> organizationUnits = new();
    private readonly ConcurrentDictionary<string, (IReadOnlyList<Guid> UnitIds, Guid PrimaryUnitId)> organizationMemberships = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, HashSet<Guid>> userCompanyAccess = new();
    private readonly ConcurrentDictionary<Guid, OrganizationUnitManagers> organizationManagers = new();
    private readonly ConcurrentDictionary<int, EquipmentTypeDefinition> equipmentTypes = new();
    private readonly ConcurrentDictionary<Guid, ReleasePackage> packages = new();
    private readonly ConcurrentDictionary<Guid, DocumentVersion> versions = new();
    private readonly ConcurrentDictionary<Guid, string> documentSourceFingerprints = new();
    private readonly ConcurrentQueue<AuditEntry> audits = new();
    private readonly Dictionary<(Guid OrganizationId, string ProjectTypeCode), int> projectCounters = new();
    private readonly Dictionary<(Guid OrganizationId, string ProjectTypeCode), SortedSet<int>> releasedProjectNumbers = new();
    private readonly TimeProvider timeProvider;
    private readonly IProjectContactInformationRepository? projectContacts;
    public Task<ProjectContactInformation?> FindProjectContactInformationAsync(Guid projectId, CancellationToken ct) =>
        projectContacts?.FindAsync(projectId, ct) ?? Task.FromResult<ProjectContactInformation?>(null);
    private readonly IProjectBudgetRepository? projectBudgets;
    private readonly IProductionTrackingStore? productionTracking;
    private readonly Dictionary<Guid, int> serialCounters = new();
    private readonly Dictionary<Guid, SortedSet<int>> releasedSerialNumbers = new();
    private readonly Dictionary<(Guid OrganizationId, string CustomerCode), int> customerCounters = new();
    private readonly Dictionary<(Guid OrganizationId, string CustomerCode), SortedSet<int>> releasedCustomerNumbers = new();
    private readonly List<BomItem> bomItems;
    private readonly Dictionary<(Guid ProjectId, BomKind Kind), BomEmptyDeclaration> bomEmptyDeclarations = new();
    private readonly Dictionary<(Guid ProjectId, ProjectBomHeaderKind Kind), ProjectBomHeaderBinding> projectBomHeaders = new();
    private readonly ConcurrentDictionary<Guid, BomVersion> bomVersions = new();
    private readonly ConcurrentDictionary<Guid, ManufacturingBomBaseline> manufacturingBomBaselines = new();
    private readonly Dictionary<Guid, CadPropertyWriteback> cadPropertyWritebacks = new();
    private readonly ConcurrentDictionary<Guid, CadReferenceSnapshot> referenceSnapshots = new();
    private readonly ConcurrentDictionary<(Guid, Guid), CadReferenceSnapshot> referenceRoots = new();
    private readonly ConcurrentDictionary<Guid, CadReferenceSnapshot> referenceSnapshotHistory = new();
    private PdmSystemSettings systemSettings = new(@"D:\PDM\Vault", @"D:\PDM\Release")
    {
        MaterialAttachmentRoot = @"D:\PDM\MaterialAttachments",
        DrawingQrPolicy = DrawingQrPolicy.Default with { Enabled = false }
    };
    private CrmIntegrationConfiguration crmIntegrationConfiguration = new(string.Empty, string.Empty, string.Empty, false, 60, null, 0, null, null);

    public int BomBatchApplyCount { get; private set; }

    public InMemoryPdmRepository(TimeProvider timeProvider, IProjectContactInformationRepository? projectContacts = null, IProductionTrackingStore? productionTracking = null, IProjectBudgetRepository? projectBudgets = null)
    {
        this.timeProvider = timeProvider;
        ProjectFiles = new(timeProvider, this);
        this.projectContacts = projectContacts;
        this.projectBudgets = projectBudgets;
        this.productionTracking = productionTracking;
        foreach (var definition in RolePermissionCatalog.Roles)
        {
            roleDefinitions[definition.RoleCode] = definition;
            rolePermissions[definition.RoleCode] = RolePermissionCatalog.InitialPermissions(definition.RoleCode, definition.BaseRole);
        }
        foreach (var organization in SeedOrganizations()) organizations[organization.Id] = organization;
        var project = SeedData.Project();
        project = project with { ResponsibleUsers = [project.Owner] };
        projects[project.Id] = project;
        projectResponsibles[project.Id] = [project.Owner];
        customers[Guid.Parse("c0046500-0000-0000-0000-000000000001")] = new(
            Guid.Parse("c0046500-0000-0000-0000-000000000001"),
            "C00465",
            "中山比亚迪电子有限公司",
            true,
            "u9c",
            timeProvider.GetUtcNow());
        foreach (var code in Enumerable.Range(0, 100)) equipmentTypes[code] = new(code, $"类型{code:D2}", true);
        foreach (var document in SeedData.Documents(timeProvider.GetUtcNow()))
        {
            documents[document.Id] = document;
        }
        foreach (var drawing in documents.Values.Where(item => item.Kind == DocumentKind.Drawing))
        {
            var model = documents.Values.FirstOrDefault(item => item.ProjectId == drawing.ProjectId
                && item.DrawingNumber.Equals(drawing.DrawingNumber, StringComparison.OrdinalIgnoreCase)
                && item.Kind is DocumentKind.Assembly or DocumentKind.Part);
            if (model is not null) documentRelations[(drawing.Id, model.Id)] = new(model.Id, drawing.Id);
        }

        var referenceTree = SeedData.Tree(documents);
        referenceSnapshots[project.Id] = new CadReferenceSnapshot(
            SeedData.SnapshotId,
            project.Id,
            SeedData.RootDocumentId,
            timeProvider.GetUtcNow(),
            "seed",
            referenceTree,
            string.Empty);
        referenceRoots[(project.Id, SeedData.RootDocumentId)] = referenceSnapshots[project.Id];
        referenceSnapshotHistory[SeedData.SnapshotId] = referenceSnapshots[project.Id];
        bomItems = SeedData.Bom().ToList();
        var package = SeedData.ReleasePackage(timeProvider.GetUtcNow());
        packages[package.Id] = package;
        EnsureProjectFolderTree(project.Id);
    }

    public Task<IReadOnlyList<Project>> ListProjectsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Project>>(projects.Values.Where(IsInActiveCompany).OrderBy(project => project.Code).ToArray());

    public async Task<IReadOnlyList<Project>> ListProjectsForUserAsync(string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!HasUserPermission(actor, role, PermissionCodes.ProjectView)) return [];
        var result = new List<Project>();
        var activation = productionTracking is null ? DateTimeOffset.MaxValue : await productionTracking.ActivationAtAsync(cancellationToken);
        var published = productionTracking is null ? null : packages.Values
            .Where(item => item.State == ReleasePackageState.Published
                && item.Scope is ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement
                    or ReleaseScope.NonStandardLongLead or ReleaseScope.Nameplate)
            .ToLookup(item => item.ProjectId);
        var policies = new Dictionary<Guid, Func<DateTimeOffset, bool>>();
        foreach (var project in projects.Values.Where(IsInActiveCompany))
            if (await AuthorizationPolicy.CanAsync(this, project.Id, actor, PermissionCodes.ProjectView, cancellationToken))
            {
                var summary = ApplyCapabilities(project, actor, role);
                if (productionTracking is not null && published!.Contains(project.Id))
                {
                    var company = project.OrganizationId ?? TenantContext.CompanyId ?? Guid.Empty;
                    if (!policies.TryGetValue(company, out var tracks))
                        policies[company] = tracks = ProductionTrackingPolicy.ForReleases(
                            await productionTracking.TrackingHistoryAsync(company, cancellationToken));
                    var tracked = (await productionTracking.ListProjectAsync(project.Id, cancellationToken))
                        .Where(item => item.State.CompanyId == company).ToDictionary(item => item.State.ReleasePackageId);
                    summary = summary with
                    {
                        HasUnreceivedNonStandardRelease = published[project.Id].Any(item =>
                            tracked.TryGetValue(item.Id, out var record)
                                ? ProductionTrackingRules.IsActive(record.State) && record.State.ReceivedAt is null
                                : item.PublishedAt is { } at && at >= activation && tracks(at))
                    };
                }
                result.Add(summary);
            }
        return ProjectListOrder.Sort(result);
    }

    public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        projects.TryGetValue(projectId, out var project);
        if (project is not null && !IsInActiveCompany(project)) project = null;
        return Task.FromResult(project);
    }

    public Task<bool> HasProjectReadAccessAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken) =>
        AuthorizationPolicy.CanAsync(this, projectId, actor, PermissionCodes.ProjectView, cancellationToken);
    public Task<bool> HasProjectContentReadAccessAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken) =>
        AuthorizationPolicy.CanAsync(this, projectId, actor, PermissionCodes.ProjectContentView, cancellationToken);

    private static bool IsInActiveCompany(Project project) => TenantContext.CompanyId is not Guid companyId || project.OrganizationId is null || project.OrganizationId == companyId;

    public Task<bool> HasChildProjectsAsync(Guid projectId, CancellationToken cancellationToken) =>
        Task.FromResult(projects.Values.Any(project => project.ParentProjectId == projectId));

    public Task<IReadOnlyList<ProjectBomHeaderBinding>> ListProjectBomHeaderBindingsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<ProjectBomHeaderBinding>>(projectBomHeaders.Values
                .Where(item => item.ProjectId == projectId)
                .OrderBy(item => item.Kind)
                .ToArray());
        }
    }

    public Task<ProjectBomHeaderBinding> SaveProjectBomHeaderBindingAsync(Guid projectId, ProjectBomHeaderKind kind, Guid materialId, long expectedRowVersion, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!projects.ContainsKey(projectId)) throw new PdmNotFoundException("项目不存在。");
            if (projectBomHeaders.Values.Any(item => item.ProjectId == projectId && item.Kind != kind && item.MaterialId == materialId))
                throw new PdmConflictException("同一项目的主BOM及三类子BOM必须分别使用不同料号。");

            var key = (projectId, kind);
            if (projectBomHeaders.TryGetValue(key, out var existing))
            {
                if (existing.RowVersion != expectedRowVersion) throw new PdmConflictException("BOM料号绑定已变化，请刷新后重试。");
            }
            else if (expectedRowVersion != 0)
            {
                throw new PdmConflictException("BOM料号绑定已变化，请刷新后重试。");
            }

            var saved = new ProjectBomHeaderBinding(
                projectId, kind, kind == ProjectBomHeaderKind.Master ? null : ProjectBomHeaderKind.Master,
                materialId, actor, timeProvider.GetUtcNow(), (existing?.RowVersion ?? 0) + 1);
            projectBomHeaders[key] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task DeleteProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!projects.TryGetValue(projectId, out var project)) throw new PdmNotFoundException("项目不存在。");
            if (projects.Values.Any(project => project.ParentProjectId == projectId))
                throw new PdmConflictException("该项目存在子项目，请先删除子项目。");
            if (documents.Values.Any(document => document.ProjectId == projectId))
                throw new PdmConflictException("该项目存在受控图档，不能删除。");
            if (bomItems.Any(item => item.ProjectId == projectId))
                throw new PdmConflictException("该项目存在BOM数据，不能删除。");
            if (packages.Values.Any(package => package.ProjectId == projectId))
                throw new PdmConflictException("该项目存在审批或发布包，不能删除。");

            ReleaseProjectNumbers(project);
            projects.TryRemove(projectId, out _);
            projectResponsibles.TryRemove(projectId, out _);
            return Task.CompletedTask;
        }
    }

    public Task<Project> CreateProjectAsync(CreateProjectCommand command, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (projects.Values.Any(project => string.Equals(project.Code, command.Code, StringComparison.OrdinalIgnoreCase)))
            {
                throw new PdmConflictException("项目编码已经存在。");
            }

            var project = new Project(
                Guid.NewGuid(),
                command.Code,
                command.Name,
                command.Owner,
                command.VaultLocation,
                command.ReleaseLocation,
                true) { OrganizationId = TenantContext.CompanyId, ResponsibleUsers = [actor], CreatedAt = timeProvider.GetUtcNow() };
            projects[project.Id] = project;
            projectResponsibles[project.Id] = [actor];
            EnsureProjectFolderTree(project.Id);
            return Task.FromResult(project);
        }
    }

    public Task<ProjectNumberingOptions> GetProjectNumberingOptionsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(NumberingOptions());

    public Task<ProjectNumberingOptions> AdvanceOrganizationCountersAsync(Guid organizationId, int currentProjectSequence, int currentSerialSequence, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!NumberingOptions().Organizations.Any(item => item.Id == organizationId)) throw new PdmNotFoundException("组织不存在。");
            if (currentProjectSequence < CurrentProjectCounter(organizationId) || currentSerialSequence < serialCounters.GetValueOrDefault(organizationId))
                throw new PdmRuleException("流水基线只能向前调整，不能小于系统当前值。");
            foreach (var type in NumberingOptions().ProjectTypes) projectCounters[(organizationId, type.Code.ToUpperInvariant())] = currentProjectSequence;
            serialCounters[organizationId] = currentSerialSequence;
            return Task.FromResult(NumberingOptions());
        }
    }

    public Task<IReadOnlyList<PdmCustomer>> ListCustomersAsync(bool includeInactive, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PdmCustomer>>(customers.Values
            .Where(customer => string.Equals(customer.SourceSystem, "u9c", StringComparison.OrdinalIgnoreCase))
            .Where(customer => includeInactive || customer.IsActive)
            .OrderBy(customer => customer.Code)
            .ToArray());

    public Task<PdmCustomer?> FindCustomerAsync(Guid customerId, CancellationToken cancellationToken)
    {
        customers.TryGetValue(customerId, out var customer);
        return Task.FromResult(customer);
    }

    public Task<PdmCustomer> SaveCustomerAsync(Guid? customerId, string code, string name, bool isActive, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (customers.Values.Any(customer => customer.Id != customerId && string.Equals(customer.Code, code, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("客户编码已经存在。");
            if (customerId is not null && !customers.ContainsKey(customerId.Value)) throw new PdmNotFoundException("客户不存在。");
            var customer = new PdmCustomer(customerId ?? Guid.NewGuid(), code, name, isActive, "legacy");
            customers[customer.Id] = customer;
            return Task.FromResult(customer);
        }
    }

    public Task<CrmIntegrationConfiguration> GetCrmIntegrationConfigurationAsync(CancellationToken cancellationToken) =>
        Task.FromResult(crmIntegrationConfiguration);

    public Task<CrmIntegrationConfiguration> SaveCrmIntegrationConfigurationAsync(CrmIntegrationConfiguration configuration, string actor, CancellationToken cancellationToken)
    {
        crmIntegrationConfiguration = configuration;
        return Task.FromResult(configuration);
    }

    public Task RecordCrmAutomaticSyncAttemptAsync(DateTimeOffset attemptedAt, string? error, CancellationToken cancellationToken)
    {
        crmIntegrationConfiguration = crmIntegrationConfiguration with
        {
            LastAutoSyncAttemptAt = attemptedAt,
            LastAutoSyncError = error
        };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PdmCustomer>> ApplyCrmCustomerSyncAsync(IReadOnlyList<CrmCustomerRecord> syncedCustomers, DateTimeOffset syncedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            foreach (var existing in customers.Values.Where(customer => string.Equals(customer.SourceSystem, "u9c", StringComparison.OrdinalIgnoreCase)).ToArray())
                customers[existing.Id] = existing with { IsActive = false };
            foreach (var item in syncedCustomers)
            {
                var existing = customers.Values.FirstOrDefault(customer => string.Equals(customer.Code, item.Code, StringComparison.OrdinalIgnoreCase));
                var customer = new PdmCustomer(existing?.Id ?? Guid.NewGuid(), item.Code, item.Name, true, "u9c", syncedAt);
                customers[customer.Id] = customer;
            }
            crmIntegrationConfiguration = crmIntegrationConfiguration with { LastSyncAt = syncedAt, LastSyncCount = syncedCustomers.Count };
            return ListCustomersAsync(true, cancellationToken);
        }
    }

    public Task<IReadOnlyList<EquipmentTypeDefinition>> ListEquipmentTypesAsync(bool includeInactive, CancellationToken cancellationToken)
    {
        lock (gate)
            return Task.FromResult<IReadOnlyList<EquipmentTypeDefinition>>(equipmentTypes.Values.Where(item => includeInactive || item.IsActive).OrderBy(item => item.Code).ToArray());
    }

    public Task<EquipmentTypeDefinition> SaveEquipmentTypeAsync(int code, string name, bool isActive, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var item = new EquipmentTypeDefinition(code, name, isActive);
            equipmentTypes[code] = item;
            return Task.FromResult(item);
        }
    }

    public Task<IReadOnlyList<EquipmentTypeDefinition>> SetEquipmentTypesActiveAsync(
        IReadOnlyList<int> codes, bool isActive, AuditEntry audit, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = codes.Select(code => equipmentTypes.GetValueOrDefault(code)
                ?? throw new PdmRuleException("所选设备类型已变化，请刷新后重试。")).ToArray();
            if (rows.Any(row => row.IsActive != isActive))
            {
                foreach (var row in rows) equipmentTypes[row.Code] = row with { IsActive = isActive };
                audits.Enqueue(audit);
            }
            return Task.FromResult<IReadOnlyList<EquipmentTypeDefinition>>(rows.Select(row => row with { IsActive = isActive }).ToArray());
        }
    }

    public Task<PdmSystemSettings> GetSystemSettingsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(BomPropertyMappingCatalog.Apply(systemSettings with
        {
            ApprovalWorkflows = ReleaseApprovalSettings.UseOrganizationHierarchy(systemSettings.ApprovalWorkflows)
        }));

    private ProjectPermissionSettings projectPermissionSettings = ProjectPermissionSettings.Default;

    public Task<ProjectPermissionSettings> GetProjectPermissionSettingsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(projectPermissionSettings.Normalize());

    public Task<ProjectPermissionSettings> UpdateProjectPermissionSettingsAsync(ProjectPermissionSettings settings, CancellationToken cancellationToken)
    {
        projectPermissionSettings = settings.Normalize();
        return Task.FromResult(projectPermissionSettings);
    }

    public Task<PdmSystemSettings> UpdateSystemSettingsAsync(PdmSystemSettings settings, CancellationToken cancellationToken, bool preservePreviewConversion = false)
    {
        lock (gate)
        {
            systemSettings = BomPropertyMappingCatalog.Apply(settings with
            {
                DrawingQrPolicy = settings.DrawingQrPolicy with { Enabled = false },
                ApprovalWorkflows = ReleaseApprovalSettings.UseOrganizationHierarchy(settings.ApprovalWorkflows),
                PreviewConversion = preservePreviewConversion ? systemSettings.PreviewConversion : settings.PreviewConversion
            });
            return Task.FromResult(systemSettings);
        }
    }

    public Task<PreviewConversionSettings> UpdatePreviewConversionAsync(Func<PreviewConversionSettings, PreviewConversionSettings> update, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var conversion = update(systemSettings.PreviewConversion);
            systemSettings = systemSettings with { PreviewConversion = conversion };
            return Task.FromResult(conversion);
        }
    }

    public Task SetBrowserCadArchiveEnabledAsync(bool enabled, CancellationToken ct)
    {
        lock (gate) systemSettings = systemSettings with { BrowserCadArchiveEnabled = enabled };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UserAccount>> ListUsersAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<UserAccount>>(users.Values.OrderBy(user => user.Username).ToArray());

    public Task<RolePermissionDirectory> GetRolePermissionDirectoryAsync(CancellationToken cancellationToken) =>
        Task.FromResult(AuthorizationPolicy.ProjectDirectory(BuildRolePermissionDirectory(), authorizationSettings));

    public async Task<IReadOnlySet<string>> GetRolePermissionsAsync(UserRole role, CancellationToken cancellationToken)
    {
        var settings = await GetAuthorizationSettingsAsync(cancellationToken);
        return (settings.Templates.FirstOrDefault(t => t.RoleCode == role.ToString() && t.IsActive)?.Grants ?? []).Where(g => g.Scopes.Count > 0).Select(g => g.Permission).ToHashSet();
    }

    public async Task<IReadOnlySet<string>> GetUserPermissionsAsync(string username, UserRole fallbackRole, CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(username, cancellationToken);
        return user is null ? new HashSet<string>() : AuthorizationPolicy.PotentialPermissions(await GetAuthorizationSettingsAsync(cancellationToken), user, TenantContext.CompanyId ?? user.CompanyId);
    }
    public async Task<bool> HasRolePermissionAsync(UserRole role, string permissionCode, CancellationToken cancellationToken) =>
        FunctionPermissionCatalog.Contains(await GetRolePermissionsAsync(role, cancellationToken), permissionCode);
    public async Task<bool> HasUserPermissionAsync(string username, UserRole fallbackRole, string permissionCode, CancellationToken cancellationToken)
    {
        if (TenantContext.Current is { Authorization: not null } tenant && tenant.Username.Equals(username, StringComparison.OrdinalIgnoreCase)) return FunctionPermissionCatalog.Contains(tenant.Permissions, permissionCode);
        var user = await FindUserAsync(username, cancellationToken);
        if (user is null) return false;
        var settings = await GetAuthorizationSettingsAsync(cancellationToken);
        return RolePermissionCatalog.Find(permissionCode)?.Scope == "project"
            ? FunctionPermissionCatalog.Contains(AuthorizationPolicy.PotentialPermissions(settings, user, TenantContext.CompanyId ?? user.CompanyId), permissionCode)
            : AuthorizationPolicy.GlobalAllows(settings, user, TenantContext.CompanyId ?? user.CompanyId, permissionCode);
    }

    public async Task<RolePermissionDirectory> SetRolePermissionsAsync(string roleCode, IReadOnlyList<string> permissionCodes, CancellationToken cancellationToken)
    {
        var settings = await GetAuthorizationSettingsAsync(cancellationToken);
        await SaveAuthorizationSettingsAsync(AuthorizationPolicy.UpdateRole(settings, roleCode, permissionCodes), settings.Revision, cancellationToken);
        return await GetRolePermissionDirectoryAsync(cancellationToken);
    }

    public Task<RolePermissionDirectory> CreateRoleAsync(string name, string description, string sourceRoleCode, CancellationToken cancellationToken)
    {
        var normalizedName = name.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName)) throw new PdmRuleException("角色名称不能为空。");
        if (roleDefinitions.Values.Any(item => string.Equals(item.Name, normalizedName, StringComparison.OrdinalIgnoreCase))) throw new PdmConflictException("角色名称已经存在。");
        var source = roleDefinitions.GetValueOrDefault(sourceRoleCode) ?? throw new PdmNotFoundException("复制来源角色不存在。");
        if (source.BaseRole == UserRole.PlatformAdministrator) throw new PdmRuleException("平台管理员不能作为复制来源，请选择业务角色。");
        if (source.IsSystemAdministrator) throw new PdmRuleException("系统管理员不能作为复制来源。");
        var roleCode = $"custom-{Guid.NewGuid():N}";
        roleDefinitions[roleCode] = new(roleCode, normalizedName, description.Trim(), source.BaseRole);
        rolePermissions[roleCode] = rolePermissions.GetValueOrDefault(source.RoleCode, RolePermissionCatalog.Defaults[source.BaseRole]).ToHashSet(StringComparer.Ordinal);
        return Task.FromResult(BuildRolePermissionDirectory());
    }

    public Task<RolePermissionDirectory> DeleteRoleAsync(string roleCode, CancellationToken cancellationToken)
    {
        var definition = roleDefinitions.GetValueOrDefault(roleCode) ?? throw new PdmNotFoundException("角色不存在。");
        if (definition.IsSystem) throw new PdmRuleException("系统角色不能删除。");
        var userCount = users.Values.Count(item => item.HasRole(roleCode));
        if (userCount > 0) throw new PdmConflictException($"该角色仍分配给 {userCount} 个用户，请先调整用户角色。");
        roleDefinitions.TryRemove(roleCode, out _);
        rolePermissions.TryRemove(roleCode, out _);
        return Task.FromResult(BuildRolePermissionDirectory());
    }

    public Task<OrganizationDirectory> GetOrganizationDirectoryAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new OrganizationDirectory(
            organizations.Values.OrderBy(item => item.ProjectCompanyCode).ToArray(),
            organizationUnits.Values.OrderBy(item => item.SortOrder).ThenBy(item => item.Name).ToArray(),
            organizationMemberships.SelectMany(item => item.Value.UnitIds.Select(unitId => new OrganizationMembership(unitId, item.Key, unitId == item.Value.PrimaryUnitId))).ToArray(),
            organizationManagers.Values.ToArray(),
            users.Values.OrderBy(item => item.Username).Select(item => new OrganizationDirectoryUser(item.Username, item.DisplayName, item.Role, item.IsActive, item.EffectiveRoleCode, item.CompanyId, item.CrossCompanyView,
                userCompanyAccess.TryGetValue(item.Id, out var access) ? access.ToArray() : Array.Empty<Guid>(), item.EffectiveRoleCodes)).ToArray()));

    public Task<UserCompanyScope?> GetUserCompanyScopeAsync(string username, CancellationToken cancellationToken)
    {
        var user = users.Values.FirstOrDefault(item => string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase));
        if (user is null) return Task.FromResult<UserCompanyScope?>(null);
        var access = userCompanyAccess.TryGetValue(user.Id, out var companyIds) ? companyIds.ToArray() : Array.Empty<Guid>();
        return Task.FromResult<UserCompanyScope?>(new UserCompanyScope(user.Id, user.CompanyId, user.CrossCompanyView, access));
    }

    public Task<UserCompanyScope> SetUserCompanyScopeAsync(string username, Guid companyId, bool crossCompanyView, IReadOnlyList<Guid> accessibleCompanyIds, string actor, CancellationToken cancellationToken) =>
        Task.FromResult(StoreUserCompanyScope(username, new(companyId, crossCompanyView, accessibleCompanyIds)));

    private void ValidateManagedCompanies(ManagedAccountCompanyScope scope)
    {
        if (!organizations.TryGetValue(scope.CompanyId, out var company) || !company.IsActive) throw new PdmRuleException("所属公司不存在或已停用。");
        if (scope.AccessibleCompanyIds.Any(id => !organizations.TryGetValue(id, out var target) || !target.IsActive))
            throw new PdmRuleException("跨公司授权目标不存在或已停用。");
    }

    private UserCompanyScope StoreUserCompanyScope(string username, ManagedAccountCompanyScope scope)
    {
        lock (gate)
        {
            var (companyId, crossCompanyView, accessibleCompanyIds) = scope;
            var user = users.Values.FirstOrDefault(item => string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase))
                ?? throw new PdmNotFoundException("用户不存在。");
            ValidateManagedCompanies(scope);
            var normalized = accessibleCompanyIds.Where(id => id != companyId).Distinct().ToArray();
            var updated = user with { CompanyId = companyId, CrossCompanyView = crossCompanyView && normalized.Length > 0, TokenVersion = user.TokenVersion + 1 };
            users[user.Id] = updated;
            userCompanyAccess[user.Id] = normalized.ToHashSet();
            if (organizationMemberships.TryGetValue(username, out var membership)
                && membership.UnitIds.Any(id => organizationUnits.TryGetValue(id, out var unit) && unit.OrganizationId != companyId))
                organizationMemberships.TryRemove(username, out _);
            return new UserCompanyScope(user.Id, companyId, updated.CrossCompanyView, normalized);
        }
    }

    public Task<ProjectOrganization> SaveProjectOrganizationAsync(SaveProjectOrganizationCommand command, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (organizations.Values.Any(item => item.Id != command.Id && (string.Equals(item.Name, command.Name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.ProjectCompanyCode, command.ProjectCompanyCode, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.ModelCompanyCode, command.ModelCompanyCode, StringComparison.OrdinalIgnoreCase))))
                throw new PdmConflictException("公司名称或代码已经存在。");
            var current = command.Id is null ? null : organizations.GetValueOrDefault(command.Id.Value);
            if (command.Id is not null && current is null) throw new PdmNotFoundException("公司不存在。");
            var saved = new ProjectOrganization(command.Id ?? Guid.NewGuid(), command.Name, command.ProjectCompanyCode, command.ModelCompanyCode, command.Name, command.IsActive,
                current?.CurrentProjectSequence ?? 0, current?.CurrentSerialSequence ?? 0);
            organizations[saved.Id] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task<OrganizationUnit> SaveOrganizationUnitAsync(SaveOrganizationUnitCommand command, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (organizationUnits.Values.Any(item => item.Id != command.Id && item.OrganizationId == command.OrganizationId && string.Equals(item.Code, command.Code, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("同一公司内的完整组织编码已经存在。");
            if (command.Id is not null && !organizationUnits.ContainsKey(command.Id.Value)) throw new PdmNotFoundException("组织单元不存在。");
            var saved = new OrganizationUnit(command.Id ?? Guid.NewGuid(), command.OrganizationId, command.ParentUnitId, command.Code, command.Name, command.Kind, command.IsActive, command.SortOrder, command.CanManufacture, command.CanArchiveStandardLibrary);
            organizationUnits[saved.Id] = saved;
            return Task.FromResult(saved);
        }
    }

    public async Task<OrganizationDirectory> SetOrganizationMembershipsAsync(string username, IReadOnlyList<Guid> unitIds, Guid primaryUnitId, CancellationToken cancellationToken)
    {
        organizationMemberships[username] = (unitIds.ToArray(), primaryUnitId);
        return await GetOrganizationDirectoryAsync(cancellationToken);
    }

    public async Task<OrganizationDirectory> SetManagedMembershipsAsync(string username, IReadOnlyList<Guid> unitIds, Guid primaryUnitId,
        ManagedUserEditActor actor, CancellationToken cancellationToken)
    {
        await GetAuthorizationSettingsAsync(cancellationToken);
        lock (gate)
        {
            var accounts = users.Values.ToArray();
            var target = ManagedAccountAccess.FindTarget(accounts, username);
            var access = new ManagedAccountAccess(authorizationSettings!, accounts, actor.Username, actor.CompanyId);
            if (unitIds.Count == 0 && primaryUnitId == Guid.Empty)
            {
                access.RequireMembershipClear(target);
                if (UserAccountAdministration.OrganizationClearBlocker(target.CompanyId, ReadUserOrganizationReferences(target.Username)) is { } blocker)
                    throw new PdmRuleException(blocker);
                organizationMemberships.TryRemove(target.Username, out _);
            }
            else
            {
                access.RequireMembershipEdit(target);
                if (!unitIds.Contains(primaryUnitId) || unitIds.Any(id => !organizationUnits.TryGetValue(id, out var unit) || !unit.IsActive || unit.OrganizationId != target.CompanyId))
                    throw new PdmRuleException("部门状态或所属公司已变化，请刷新后重试。");
                organizationMemberships[target.Username] = (unitIds.ToArray(), primaryUnitId);
            }
        }
        return await GetOrganizationDirectoryAsync(cancellationToken);
    }

    public async Task<OrganizationDirectory> SetOrganizationUnitManagersAsync(Guid unitId, string primaryManager, IReadOnlyList<string> collaborativeManagers, CancellationToken cancellationToken)
    {
        var unit = organizationUnits.GetValueOrDefault(unitId) ?? throw new PdmNotFoundException("组织不存在。");
        foreach (var username in new[] { primaryManager }.Concat(collaborativeManagers)
                     .Where(username => !string.IsNullOrWhiteSpace(username))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (organizationMemberships.TryGetValue(username, out var current))
            {
                if (current.UnitIds.Any(memberUnitId => organizationUnits.GetValueOrDefault(memberUnitId)?.OrganizationId != unit.OrganizationId))
                    throw new PdmConflictException("部门负责人已经属于其他公司，不能跨公司任职。");
                if (!current.UnitIds.Contains(unitId)) organizationMemberships[username] = (current.UnitIds.Append(unitId).ToArray(), current.PrimaryUnitId);
            }
            else
            {
                organizationMemberships[username] = ([unitId], unitId);
            }
        }
        if (string.IsNullOrWhiteSpace(primaryManager)) organizationManagers.TryRemove(unitId, out _);
        else organizationManagers[unitId] = new OrganizationUnitManagers(unitId, primaryManager, collaborativeManagers.ToArray());
        return await GetOrganizationDirectoryAsync(cancellationToken);
    }

    public Task<Project> UpdateProjectDetailsAsync(Guid projectId, UpdateProjectDetailsCommand command, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!projects.TryGetValue(projectId, out var project)) throw new PdmNotFoundException("项目不存在。");
            if (project.ParentProjectId is not null)
            {
                var childOrganization = organizations[project.OrganizationId!.Value];
                project = project with
                {
                    Name = command.Name,
                    ProjectAlias = command.ProjectAlias,
                    Quantity = command.Quantity,
                    SerialNumbers = ResizeSerialNumbers(project, childOrganization, command.Quantity)
                };
                projects[projectId] = project;
                return Task.FromResult(project);
            }

            var organizationId = command.OrganizationId ?? throw new PdmRuleException("所属公司不能为空。");
            var equipmentTypeCode = command.EquipmentTypeCode ?? throw new PdmRuleException("设备类型不能为空。");
            var projectTypeCode = command.ProjectTypeCode ?? throw new PdmRuleException("项目类型不能为空。");
            var organization = organizations.GetValueOrDefault(organizationId) ?? throw new PdmRuleException("所选组织不存在。");
            var customer = command.CustomerId is null
                ? new PdmCustomer(Guid.Empty, project.CustomerCode ?? throw new PdmRuleException("项目缺少客户编码。"), project.CustomerName ?? "", true)
                : customers.GetValueOrDefault(command.CustomerId.Value) ?? throw new PdmRuleException("所选客户不存在。");
            var oldOrganization = organizations[project.OrganizationId!.Value];
            var organizationChanged = organization.Id != oldOrganization.Id;
            var codeChanged = organizationChanged || !string.Equals(project.ProjectTypeCode, projectTypeCode, StringComparison.OrdinalIgnoreCase);
            var customerChanged = organizationChanged || !string.Equals(project.CustomerCode, customer.Code, StringComparison.OrdinalIgnoreCase);
            var oldProjectSequence = codeChanged ? ParseProjectSequence(project, oldOrganization) : 0;
            var projectSequence = codeChanged
                ? ReserveProjectNumber(organization, projectTypeCode)
                : oldProjectSequence;
            if (codeChanged) ReleaseNumber(releasedProjectNumbers, (oldOrganization.Id, project.ProjectTypeCode!.ToUpperInvariant()), oldProjectSequence);

            var existingCustomerSequence = project.CustomerProjectSequence
                ?? TryRecoverCustomerProjectSequence(project.DeviceModel, project.CustomerCode);
            var oldCustomerKey = (oldOrganization.Id, project.CustomerCode!.ToUpperInvariant());
            var newCustomerKey = (organization.Id, customer.Code.ToUpperInvariant());
            var customerSequence = customerChanged
                ? ReserveNumber(customerCounters, releasedCustomerNumbers, newCustomerKey, 999)
                : existingCustomerSequence ?? throw new PdmRuleException("项目缺少客户流水号，且无法从设备型号恢复。请重新选择客户后保存。");
            if (customerChanged && existingCustomerSequence is not null)
                ReleaseNumber(releasedCustomerNumbers, oldCustomerKey, existingCustomerSequence.Value);

            var rootCode = codeChanged ? $"{projectTypeCode}{organization.ProjectCompanyCode}{projectSequence:D5}" : project.Code;
            var tree = projects.Values.Where(item => item.Id == project.Id || item.RootProjectId == project.Id).ToArray();
            foreach (var item in tree)
            {
                IReadOnlyList<string> serials;
                if (organizationChanged)
                {
                    ReleaseSerialNumbers(item, oldOrganization);
                    serials = ReserveSerials(organization, item.Id == project.Id ? command.Quantity : item.Quantity);
                }
                else
                {
                    serials = ResizeSerialNumbers(item, organization, item.Id == project.Id ? command.Quantity : item.Quantity);
                }

                var code = item.Id == project.Id ? rootCode : $"{rootCode}{item.Code[project.Code.Length..]}";
                var storageProjectCode = item.Id == project.Id ? $"{rootCode}-0" : code;
                var itemEquipmentTypeCode = item.Id == project.Id ? equipmentTypeCode : item.EquipmentTypeCode ?? equipmentTypeCode;
                var updated = item with
                {
                    Code = code,
                    Name = item.Id == project.Id ? command.Name : item.Name,
                    ProjectAlias = item.Id == project.Id ? command.ProjectAlias : item.ProjectAlias,
                    OrganizationId = organization.Id,
                    OrganizationName = organization.Name,
                    ProjectTypeCode = projectTypeCode,
                    EquipmentTypeCode = itemEquipmentTypeCode,
                    CustomerCode = customer.Code,
                    CustomerName = customer.Name,
                    CustomerProjectSequence = customerSequence,
                    DeviceModel = $"{organization.ModelCompanyCode}-{itemEquipmentTypeCode}-{customer.Code}-{customerSequence:D3}-{BuildModelSuffixFromCode(code)}",
                    SignedDate = command.SignedDate,
                    Quantity = item.Id == project.Id ? command.Quantity : item.Quantity,
                    SerialNumbers = serials,
                    VaultLocation = StorageLocationPolicy.RebaseProjectStorageLocation(item.VaultLocation, project.Code, rootCode, storageProjectCode),
                    ReleaseLocation = StorageLocationPolicy.RebaseProjectStorageLocation(item.ReleaseLocation, project.Code, rootCode, storageProjectCode)
                };
                projects[item.Id] = updated;
            }
            return Task.FromResult(projects[projectId]);
        }
    }

    public Task<Project> SetProjectExecutionUnitAsync(Guid projectId, Guid executionUnitId, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!projects.TryGetValue(projectId, out var project) || project.ParentProjectId is not null) throw new PdmNotFoundException("主项目不存在。");
            if (project.ExecutionUnitId == executionUnitId) return Task.FromResult(project);
            var unit = organizationUnits.GetValueOrDefault(executionUnitId) ?? throw new PdmNotFoundException("执行事业部不存在。");
            project = project with
            {
                ExecutionUnitId = unit.Id, ExecutionUnitName = unit.Name, PrimaryProjectManager = null,
                CollaborativeProjectManagers = [], DesignLead = null, DesignLeads = [], Designers = [], PhaseOwners = new Dictionary<string, string>()
            };
            projects[projectId] = project;
            foreach (var child in projects.Values.Where(item => item.RootProjectId == projectId && item.Id != projectId).ToArray())
                projects[child.Id] = child with { ExecutionUnitId = unit.Id, ExecutionUnitName = unit.Name, PrimaryProjectManager = null, CollaborativeProjectManagers = [], DesignLead = null, DesignLeads = [], DirectStaffing = DirectProjectStaffing.Empty, Designers = [], PhaseOwners = new Dictionary<string, string>() };
            return Task.FromResult(project);
        }
    }

    public Task<Project> ClaimMainProjectAsync(Guid projectId, Guid companyId, Guid executionUnitId, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!projects.TryGetValue(projectId, out var project) || !project.IsActive || project.ParentProjectId is not null
                || project.OrganizationId != companyId || project.ExecutionUnitId != executionUnitId
                || !organizationUnits.TryGetValue(executionUnitId, out var unit) || !unit.IsActive
                || unit.OrganizationId != companyId || unit.Kind != OrganizationUnitKind.BusinessDivision
                || !users.Values.Any(u => u.IsActive && u.CompanyId == companyId && string.Equals(u.Username, actor, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("项目、执行事业部或账号状态已变化，请刷新后重试。");
            if (!string.IsNullOrWhiteSpace(project.PrimaryProjectManager))
                throw new PdmConflictException("该项目已有项目经理，请刷新后查看。");
            var collaborators = project.CollaborativeProjectManagers.Where(name => !string.Equals(name, actor, StringComparison.OrdinalIgnoreCase)).ToArray();
            return SetMainProjectStaffingAsync(projectId, new(actor, collaborators, project.DesignLeads), actor, cancellationToken);
        }
    }

    public Task<Project> SetMainProjectStaffingAsync(Guid projectId, SetMainProjectStaffingCommand command, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!projects.TryGetValue(projectId, out var project) || project.ParentProjectId is not null) throw new PdmNotFoundException("主项目不存在。");
            project = project with { PrimaryProjectManager = command.PrimaryProjectManager, CollaborativeProjectManagers = command.CollaborativeProjectManagers.ToArray(), DesignLead = command.DesignLeads.FirstOrDefault(), DesignLeads = command.DesignLeads.ToArray() };
            projects[projectId] = project;
            foreach (var child in projects.Values.Where(item => item.RootProjectId == projectId && item.Id != projectId).ToArray())
            {
                var direct = ReadDirectStaffing(child);
                projects[child.Id] = child with
                {
                    DirectStaffing = direct,
                    PrimaryProjectManager = direct.PrimaryManager ?? command.PrimaryProjectManager,
                    CollaborativeProjectManagers = command.CollaborativeProjectManagers.ToArray(),
                    DesignLead = command.DesignLeads.FirstOrDefault(),
                    DesignLeads = command.DesignLeads.ToArray(),
                };
            }
            return Task.FromResult(project);
        }
    }

    public Task<Project> SetChildProjectDesignersAsync(Guid projectId, IReadOnlyList<string> designers, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!projects.TryGetValue(projectId, out var project)) throw new PdmNotFoundException("项目不存在。");
            project = project with { Designers = designers.ToArray() };
            projects[projectId] = project;
            return Task.FromResult(project);
        }
    }

    public Task<Project> SetProjectPhaseOwnersAsync(Guid projectId, IReadOnlyDictionary<string, string> phaseOwners, string actor, CancellationToken cancellationToken, IReadOnlyCollection<string>? selectedPhases = null)
    {
        lock (gate)
        {
            if (!projects.TryGetValue(projectId, out var project)) throw new PdmNotFoundException("项目不存在。");
            var updated = selectedPhases is null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(project.PhaseOwners, StringComparer.OrdinalIgnoreCase);
            if (selectedPhases is not null)
                foreach (var phase in selectedPhases) updated.Remove(phase);
            foreach (var item in phaseOwners) updated[item.Key] = item.Value;
            project = project with { PhaseOwners = updated };
            projects[projectId] = project;
            return Task.FromResult(project);
        }
    }

    public Task<Project> SetChildProjectManagerAsync(Guid projectId, string projectManager, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!projects.TryGetValue(projectId, out var project) || project.ParentProjectId is null) throw new PdmNotFoundException("子项目不存在。");
            project = project with
            {
                PrimaryProjectManager = projectManager,
                DirectStaffing = ReadDirectStaffing(project) with { PrimaryManager = projectManager },
            };
            projects[projectId] = project;
            return Task.FromResult(project);
        }
    }

    private static DirectProjectStaffing ReadDirectStaffing(Project project) =>
        project.DirectStaffing ?? new(project.PrimaryProjectManager, project.CollaborativeProjectManagers,
            project.DesignLeads.Count > 0 ? project.DesignLeads : project.DesignLead is { } lead ? [lead] : []);

    public Task<Project> CreateNumberedProjectAsync(CreateNumberedProjectCommand command, CancellationToken cancellationToken,
        Action<Project>? authorizeChildren = null)
    {
        lock (gate)
        {
            var application = LockApplicationApproval(command);
            if (application?.HasApprovedProject() == true)
                return Task.FromResult(projects.GetValueOrDefault(application.ProjectId!.Value)
                    ?? throw new PdmConflictException("申请已批准，关联项目已不存在；不能重复建项，请联系管理员。"));
            var organization = NumberingOptions().Organizations.Single(item => item.Id == command.OrganizationId);
            if (!customers.TryGetValue(command.CustomerId, out var customer) || !customer.IsActive) throw new PdmRuleException("所选客户不存在或已停用。");
            var customerKey = (organization.Id, customer.Code.ToUpperInvariant());
            var projectId = Guid.NewGuid();
            var hasChildren = command.Children.Count > 0;
            var hasPresalesFiles = application?.PresalesFiles.Count > 0;
            var trackNumbering = hasChildren || hasPresalesFiles;
            if (hasChildren && (authorizeChildren is null || command.ApplicationApproval is not null))
                throw new UnauthorizedAccessException("当前建项操作没有创建子项目的权限。");
            var childSequences = hasChildren ? ProjectChildCreation.AllocateSequences([], command.Children.Count) : [];
            var rollbackProject = trackNumbering
                ? CaptureNumberingState(projectCounters, releasedProjectNumbers, (organization.Id, command.ProjectTypeCode.ToUpperInvariant()))
                : null;
            var rollbackCustomer = trackNumbering ? CaptureNumberingState(customerCounters, releasedCustomerNumbers, customerKey) : null;
            var rollbackSerials = trackNumbering ? CaptureNumberingState(serialCounters, releasedSerialNumbers, organization.Id) : null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var projectSequence = ReserveProjectNumber(organization, command.ProjectTypeCode);
                var customerSequence = ReserveNumber(customerCounters, releasedCustomerNumbers, customerKey, 999);
                var serials = ReserveSerials(organization, command.Quantity);
                var code = ProjectNumberAllocation.FormatMainCode(command.ProjectTypeCode, organization.ProjectCompanyCode, projectSequence);
                var model = $"{organization.ModelCompanyCode}-{command.EquipmentTypeCode}-{customer.Code}-{customerSequence:D3}-00";
                var project = BuildNumberedProject(projectId, code, command.Name, command.ProjectAlias, organization, command.ProjectTypeCode,
                    command.EquipmentTypeCode, customer.Code, customer.Name, customerSequence, model, command.SignedDate,
                    command.Quantity, null, null, command.Owner,
                    StorageLocationPolicy.ProjectStorageLocation(command.VaultLocation, code, $"{code}-0"),
                    StorageLocationPolicy.ProjectStorageLocation(command.ReleaseLocation, code, $"{code}-0"), serials);
                var approvedInput = command.ApplicationApproval?.Event.ApprovedData?.Input ?? application?.Data.Input;
                var now = timeProvider.GetUtcNow();
                project = project with
                {
                    CreatedAt = now,
                    RootProjectId = projectId,
                    BomItemCategoryCode = command.BomItemCategoryCode,
                    SourceApplicationId = application?.Id, SourceApplicationNumber = application?.Number,
                    IsSpecialInitiation = approvedInput?.IsSpecial ?? false, DeliveryDate = approvedInput?.DeliveryDate,
                    ResponsibleUsers = [command.Owner]
                };

                if (hasChildren)
                {
                    authorizeChildren!(project);
                    var childCommand = new CreateSubprojectsCommand(project.Id, command.Children, command.VaultLocation, command.ReleaseLocation);
                    var children = BuildSubprojects(childCommand, project, code, organization, childSequences, now, cancellationToken);
                    Project[] created = [project, .. children];
                    EnsureProjectFolderTree(project.Id, created);
                    StoreSubprojects(created, command.Owner, now);
                }
                else
                {
                    projects[project.Id] = project;
                    projectResponsibles[project.Id] = project.ResponsibleUsers;
                    EnsureProjectFolderTree(project.Id);
                    if (application is not null) CompleteApplicationApproval(application, command.ApplicationApproval!, project);
                }
                return Task.FromResult(project);
            }
            catch
            {
                if (trackNumbering)
                {
                    rollbackProject!();
                    rollbackCustomer!();
                    rollbackSerials!();
                    if (hasPresalesFiles)
                    {
                        projects.TryRemove(projectId, out _);
                        projectResponsibles.TryRemove(projectId, out _);
                    }
                    foreach (var folder in projectFolders.Values.Where(item => item.RootProjectId == projectId))
                        projectFolders.TryRemove(folder.Id, out _);
                }
                throw;
            }
        }
    }

    public async Task<Project> CreateSubprojectAsync(CreateSubprojectCommand command, CancellationToken cancellationToken)
        => (await CreateSubprojectsAsync(command.ToBatch(), null, cancellationToken)).Single();

    public Task<string> PreviewNextProjectCodeAsync(Guid organizationId, string projectTypeCode, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!organizations.TryGetValue(organizationId, out var organization) || !organization.IsActive)
                throw new PdmRuleException("所选组织不存在或已停用。");
            var (current, released, _) = ReadProjectNumberCandidate(organization, projectTypeCode);
            var sequence = ProjectNumberAllocation.SelectMainSequence(projectTypeCode, current, released);
            return Task.FromResult(ProjectNumberAllocation.FormatMainCode(projectTypeCode, organization.ProjectCompanyCode, sequence));
        }
    }

    public Task<IReadOnlyList<int>> ListUsedChildProjectSequencesAsync(Guid parentProjectId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<int>>(UsedChildProjectSequences(parentProjectId).ToArray());
        }
    }

    private IEnumerable<int> UsedChildProjectSequences(Guid parentProjectId) =>
        projects.Values.Where(project => project.ParentProjectId == parentProjectId && project.ChildSequence.HasValue)
            .Select(project => project.ChildSequence!.Value);

    public Task<IReadOnlyList<Project>> CreateSubprojectsAsync(CreateSubprojectsCommand command, string? actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!projects.TryGetValue(command.ParentProjectId, out var parent)) throw new PdmNotFoundException("上级项目不存在。");
            ProjectChildCreation.RequireParentNumberingData(parent);
            var organization = NumberingOptions().Organizations.Single(item => item.Id == parent.OrganizationId);
            var childSequences = ProjectChildCreation.AllocateSequences(UsedChildProjectSequences(parent.Id), command.Items.Count);
            var root = parent.RootProjectId is { } rootProjectId && projects.TryGetValue(rootProjectId, out var rootProject)
                ? rootProject
                : parent;
            var rollbackSerials = CaptureNumberingState(serialCounters, releasedSerialNumbers, organization.Id);
            var now = timeProvider.GetUtcNow();
            IReadOnlyList<Project> created;
            try
            {
                created = BuildSubprojects(command, parent, root.Code, organization, childSequences, now, cancellationToken);
                EnsureProjectFolderTree(root.Id, created);
            }
            catch
            {
                rollbackSerials();
                throw;
            }
            StoreSubprojects(created, actor, now);
            return Task.FromResult(created);
        }
    }

    private IReadOnlyList<Project> BuildSubprojects(CreateSubprojectsCommand command, Project parent, string rootCode,
        ProjectOrganization organization, IReadOnlyList<int> childSequences, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var vaultRoot = command.VaultRoot ?? systemSettings.VaultRoot;
        var releaseRoot = command.ReleaseRoot ?? systemSettings.ReleaseRoot;
        var created = new List<Project>(command.Items.Count);
        foreach (var (item, childSequence) in command.Items.Zip(childSequences))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var serials = ReserveSerials(organization, item.Quantity);
            created.Add(ProjectChildCreation.Build(parent, rootCode, vaultRoot, releaseRoot,
                organization.ModelCompanyCode, item, childSequence, serials) with { CreatedAt = now });
        }
        return created;
    }

    private void StoreSubprojects(IEnumerable<Project> created, string? actor, DateTimeOffset now)
    {
        foreach (var project in created)
        {
            projects[project.Id] = project;
            projectResponsibles[project.Id] = project.ResponsibleUsers;
            if (actor is not null)
                audits.Enqueue(ProjectChildCreation.CreateAudit(project, actor, now));
        }
    }

    public Task EnsureProjectFolderTreeAsync(Guid projectId, CancellationToken cancellationToken)
    {
        lock (gate) EnsureProjectFolderTree(projectId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ProjectFolder>> ListProjectFoldersAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            EnsureProjectFolderTree(projectId);
            var project = projects.GetValueOrDefault(projectId) ?? throw new PdmNotFoundException("项目不存在。");
            var rootId = project.RootProjectId ?? project.Id;
            var folders = projectFolders.Values.Where(item => item.RootProjectId == rootId).OrderBy(item => item.SortOrder).ThenBy(item => item.Name).ToArray();
            var result = folders.Select(folder => folder with
            {
                EffectiveAccess = ResolveFolderAccess(folder, folders, actor, role)
            }).ToArray();
            return Task.FromResult<IReadOnlyList<ProjectFolder>>(result);
        }
    }

    public Task<IReadOnlyList<ProjectFolderTemplateNode>> ListFolderTemplateAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ProjectFolderTemplateNode>>(folderTemplate.Values.OrderBy(item => item.ParentKey).ThenBy(item => item.SortOrder).ThenBy(item => item.FolderKey).ToArray());

    /// <summary>按目录键读取项目下的系统目录（如"机械发布/电气发布"），不做账号权限过滤。</summary>
    public Task<ProjectFolder?> FindProjectFolderByKeyAsync(Guid projectId, string folderKey, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            EnsureProjectFolderTree(projectId);
            if (!projects.TryGetValue(projectId, out var project)) throw new PdmNotFoundException("项目不存在。");
            var rootId = project.RootProjectId ?? project.Id;
            var folder = projectFolders.Values.FirstOrDefault(item => item.RootProjectId == rootId
                && string.Equals(item.FolderKey, folderKey, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(folder);
        }
    }

    public Task<IReadOnlyList<ProjectFolderTemplateNode>> SaveFolderTemplateAsync(IReadOnlyList<SaveFolderTemplateNodeCommand> nodes, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (nodes.Count != folderTemplate.Count || nodes.Any(item => !folderTemplate.ContainsKey(item.FolderKey)))
                throw new PdmRuleException("目录模板节点必须完整，不能新增或删除系统目录。");
            foreach (var command in nodes)
            {
                var name = command.Name.Trim();
                if (string.IsNullOrWhiteSpace(name) || name.Length > 160) throw new PdmRuleException("目录名称不能为空且不能超过160个字符。");
                var existing = folderTemplate[command.FolderKey];
                folderTemplate[command.FolderKey] = existing with
                {
                    Name = name,
                    SortOrder = command.SortOrder,
                    InheritPermissions = command.InheritPermissions,
                    Permissions = NormalizeFolderPermissions(command.Permissions)
                };
            }
            foreach (var main in projects.Values.Where(item => item.ParentProjectId is null)) EnsureProjectFolderTree(main.Id);
            return ListFolderTemplateAsync(cancellationToken);
        }
    }

    public Task<IReadOnlyList<ProjectFolder>> SetProjectFolderPermissionsAsync(Guid projectId, Guid folderId, IReadOnlyList<SaveFolderPermissionCommand> permissions, string actor, UserRole role, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            EnsureProjectFolderTree(projectId);
            var project = projects.GetValueOrDefault(projectId) ?? throw new PdmNotFoundException("项目不存在。");
            var rootId = project.RootProjectId ?? project.Id;
            if (!projectFolders.TryGetValue(folderId, out var folder) || folder.RootProjectId != rootId) throw new PdmNotFoundException("项目目录不存在。");
            projectFolders[folderId] = folder with { Permissions = NormalizeFolderPermissions(permissions) };
            return ListProjectFoldersAsync(projectId, actor, role, cancellationToken);
        }
    }

    public Task<ProjectFolder> CreateProjectFolderAsync(Guid projectId, Guid parentFolderId, string name, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var parent = projectFolders.GetValueOrDefault(parentFolderId) ?? throw new PdmNotFoundException("目标业务目录不存在。");
            if (parent.Purpose != ProjectFolderPurpose.Standard) throw new PdmRuleException("只能在普通业务目录下新建文件夹。");
            if (projectFolders.Values.Any(item => item.ParentFolderId == parentFolderId && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new PdmConflictException("该目录下已存在同名文件夹。");
            var id = Guid.NewGuid();
            var folder = new ProjectFolder(id, parent.RootProjectId, parentFolderId, null, $"custom:{id:N}", "custom", name, ProjectFolderPurpose.Standard, projectFolders.Values.Where(item => item.ParentFolderId == parentFolderId).Select(item => item.SortOrder).DefaultIfEmpty().Max() + 10, false, true);
            projectFolders[id] = folder;
            return Task.FromResult(folder);
        }
    }

    public Task<ProjectFolder> RenameProjectFolderAsync(Guid projectId, Guid folderId, string name, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var folder = projectFolders.GetValueOrDefault(folderId) ?? throw new PdmNotFoundException("自定义文件夹不存在。");
            if (folder.IsSystem) throw new PdmRuleException("系统预置目录不能重命名。");
            if (projectFolders.Values.Any(item => item.Id != folderId && item.ParentFolderId == folder.ParentFolderId && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new PdmConflictException("该目录下已存在同名文件夹。");
            folder = folder with { Name = name };
            projectFolders[folderId] = folder;
            return Task.FromResult(folder);
        }
    }

    public Task<ProjectFolder> MoveProjectFolderAsync(Guid projectId, Guid folderId, Guid parentFolderId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var folder = projectFolders.GetValueOrDefault(folderId) ?? throw new PdmNotFoundException("自定义文件夹不存在。");
            var parent = projectFolders.GetValueOrDefault(parentFolderId) ?? throw new PdmNotFoundException("目标业务目录不存在。");
            if (folder.IsSystem || parent.Purpose != ProjectFolderPurpose.Standard) throw new PdmRuleException("文件夹不能移动到该目录。");
            for (var current = parent; current is not null; current = current.ParentFolderId is Guid id ? projectFolders.GetValueOrDefault(id) : null) if (current.Id == folderId) throw new PdmRuleException("文件夹不能移动到自身或其子目录。");
            folder = folder with { ParentFolderId = parentFolderId };
            projectFolders[folderId] = folder;
            return Task.FromResult(folder);
        }
    }

    public Task DeleteProjectFolderAsync(Guid projectId, Guid folderId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var folder = projectFolders.GetValueOrDefault(folderId) ?? throw new PdmNotFoundException("自定义文件夹不存在。");
            if (folder.IsSystem || projectFolders.Values.Any(item => item.ParentFolderId == folderId)) throw new PdmConflictException("只能删除空的自定义文件夹。");
            projectFolders.TryRemove(folderId, out _);
            return Task.CompletedTask;
        }
    }

    private int CurrentProjectCounter(Guid organizationId) => projectCounters.Where(item => item.Key.OrganizationId == organizationId).Select(item => item.Value).DefaultIfEmpty().Max();

    private int ReserveProjectNumber(ProjectOrganization organization, string type)
    {
        var (current, released, occupiedReleasedNumbers) = ReadProjectNumberCandidate(organization, type);
        var sequence = ProjectNumberAllocation.SelectMainSequence(type, current, released);
        var key = (organization.Id, type.ToUpperInvariant());
        projectCounters[key] = released.HasValue ? current : sequence;
        if (releasedProjectNumbers.TryGetValue(key, out var numbers))
        {
            numbers.ExceptWith(occupiedReleasedNumbers);
            if (released.HasValue) numbers.Remove(sequence);
        }
        return sequence;
    }

    private (int Current, int? Released, IReadOnlyList<int> OccupiedReleasedNumbers) ReadProjectNumberCandidate(ProjectOrganization organization, string type)
    {
        var key = (organization.Id, type.ToUpperInvariant());
        var existing = projects.Values.Where(p => p.OrganizationId == organization.Id && p.ParentProjectId is null
            && string.Equals(p.ProjectTypeCode, type, StringComparison.OrdinalIgnoreCase))
            .Select(p => TryParseProjectSequence(p, organization, out var sequence) ? sequence : 0).DefaultIfEmpty().Max();
        var current = Math.Max(projectCounters.GetValueOrDefault(key), existing);
        if (!releasedProjectNumbers.TryGetValue(key, out var released) || released.Count == 0)
            return (current, null, []);

        var existingCodes = projects.Values.Select(project => project.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var occupied = released.Where(sequence => existingCodes.Contains(ProjectNumberAllocation.FormatMainCode(type, organization.ProjectCompanyCode, sequence))).ToArray();
        var available = released.Except(occupied).Select(sequence => (int?)sequence).FirstOrDefault();
        return (current, available, occupied);
    }

    private ProjectNumberingOptions NumberingOptions() => new(
        organizations.Values.Where(item => item.IsActive).OrderBy(item => item.ProjectCompanyCode).Select(item => item with
        {
            CurrentProjectSequence = CurrentProjectCounter(item.Id),
            CurrentSerialSequence = serialCounters.GetValueOrDefault(item.Id)
        }).ToArray(),
        [new("P", "标准项目", true), new("W", "外发项目", true), new("R", "研发项目", true), new("S", "售后项目", true)],
        equipmentTypes.Values.Where(item => item.IsActive).OrderBy(item => item.Code).ToArray());

    private static ProjectOrganization[] SeedOrganizations() =>
    [
        new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "昆山阿普顿自动化系统有限公司", "7", "AK", "昆山阿普顿自动化系统有限公司", true),
        new(Guid.Parse("30000000-0000-0000-0000-000000000001"), "广州阿普顿自动化系统有限公司", "3", "AG", "广州阿普顿自动化系统有限公司", true),
        new(Guid.Parse("90000000-0000-0000-0000-000000000001"), "南京阿普顿自动化系统有限公司", "9", "AN", "南京阿普顿自动化系统有限公司", true)
    ];

    private static Action CaptureNumberingState<TKey>(Dictionary<TKey, int> counters, Dictionary<TKey, SortedSet<int>> releasedNumbers, TKey key) where TKey : notnull
    {
        var hadCounter = counters.TryGetValue(key, out var previousCounter);
        var previousReleased = releasedNumbers.TryGetValue(key, out var released) ? new SortedSet<int>(released) : null;
        return () =>
        {
            if (hadCounter) counters[key] = previousCounter;
            else counters.Remove(key);
            if (previousReleased is not null) releasedNumbers[key] = previousReleased;
            else releasedNumbers.Remove(key);
        };
    }

    private static int ReserveNumber<TKey>(Dictionary<TKey, int> counters, Dictionary<TKey, SortedSet<int>> releasedNumbers, TKey key, int maximum) where TKey : notnull
    {
        if (releasedNumbers.TryGetValue(key, out var released) && released.Count > 0)
        {
            var reused = released.Min;
            released.Remove(reused);
            return reused;
        }
        var next = counters.GetValueOrDefault(key) + 1;
        if (next > maximum) throw new PdmRuleException("可用流水号已用尽。");
        counters[key] = next;
        return next;
    }

    private IReadOnlyList<string> ReserveSerials(ProjectOrganization organization, int quantity)
    {
        var values = new List<int>(quantity);
        var released = releasedSerialNumbers.GetValueOrDefault(organization.Id);
        while (released is { Count: > 0 } && values.Count < quantity)
        {
            values.Add(released.Min);
            released.Remove(released.Min);
        }
        while (values.Count < quantity)
        {
            var next = serialCounters.GetValueOrDefault(organization.Id) + 1;
            if (next > 9999999) throw new PdmRuleException("该组织的7位序列流水号已用尽。");
            serialCounters[organization.Id] = next;
            values.Add(next);
        }
        return values.Order().Select(value => $"{organization.ProjectCompanyCode}{value:D7}").ToArray();
    }

    private static Project BuildNumberedProject(
        Guid id, string code, string name, string? projectAlias, ProjectOrganization organization, string projectTypeCode,
        int equipmentTypeCode, string customerCode, string customerName, int customerProjectSequence, string deviceModel,
        DateOnly? signedDate, int quantity, Guid? parentProjectId, int? childSequence, string owner,
        string vaultLocation, string releaseLocation, IReadOnlyList<string> serialNumbers) =>
        new(id, code, name, owner, vaultLocation, releaseLocation, true)
        {
            ProjectAlias = projectAlias,
            OrganizationId = organization.Id,
            OrganizationName = organization.Name,
            ProjectTypeCode = projectTypeCode,
            EquipmentTypeCode = equipmentTypeCode,
            CustomerCode = customerCode,
            CustomerName = customerName,
            CustomerProjectSequence = customerProjectSequence,
            DeviceModel = deviceModel,
            SignedDate = signedDate,
            Quantity = quantity,
            ParentProjectId = parentProjectId,
            ChildSequence = childSequence,
            SerialNumbers = serialNumbers
        };

    private static string BuildModelSuffixFromCode(string code)
    {
        var segments = code.Split('-', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
        return segments.Length == 0
            ? "00"
            : string.Join('-', segments.Select(segment => int.TryParse(segment, out var value) ? value.ToString("D2") : segment));
    }

    private static int? TryRecoverCustomerProjectSequence(string? deviceModel, string? customerCode)
    {
        if (string.IsNullOrWhiteSpace(deviceModel) || string.IsNullOrWhiteSpace(customerCode)) return null;
        var marker = $"-{customerCode}-";
        var start = deviceModel.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += marker.Length;
        var end = deviceModel.IndexOf('-', start);
        if (end < 0 || !int.TryParse(deviceModel[start..end], out var sequence) || sequence is < 1 or > 999) return null;
        return sequence;
    }

    private IReadOnlyList<string> ResizeSerialNumbers(Project project, ProjectOrganization organization, int quantity)
    {
        if (quantity == project.SerialNumbers.Count) return project.SerialNumbers;
        if (quantity < project.SerialNumbers.Count)
        {
            foreach (var serial in project.SerialNumbers.Skip(quantity)) ReleaseSerialNumber(serial, organization);
            return project.SerialNumbers.Take(quantity).ToArray();
        }
        return project.SerialNumbers.Concat(ReserveSerials(organization, quantity - project.SerialNumbers.Count)).ToArray();
    }

    private void ReleaseProjectNumbers(Project project)
    {
        if (project.OrganizationId is null || !organizations.TryGetValue(project.OrganizationId.Value, out var organization)) return;
        if (project.ParentProjectId is null)
        {
            if (TryParseProjectSequence(project, organization, out var projectSequence))
                ReleaseNumber(releasedProjectNumbers, (organization.Id, project.ProjectTypeCode!.ToUpperInvariant()), projectSequence);
            if (!string.IsNullOrWhiteSpace(project.CustomerCode) && project.CustomerProjectSequence is not null)
                ReleaseNumber(releasedCustomerNumbers, (organization.Id, project.CustomerCode.ToUpperInvariant()), project.CustomerProjectSequence.Value);
        }
        ReleaseSerialNumbers(project, organization);
    }

    private void ReleaseSerialNumbers(Project project, ProjectOrganization organization)
    {
        foreach (var serial in project.SerialNumbers) ReleaseSerialNumber(serial, organization);
    }

    private void ReleaseSerialNumber(string serial, ProjectOrganization organization)
    {
        if (serial.StartsWith(organization.ProjectCompanyCode, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(serial[organization.ProjectCompanyCode.Length..], out var value))
            ReleaseNumber(releasedSerialNumbers, organization.Id, value);
    }

    private static void ReleaseNumber<TKey>(Dictionary<TKey, SortedSet<int>> releasedNumbers, TKey key, int value) where TKey : notnull
    {
        if (value <= 0) return;
        if (!releasedNumbers.TryGetValue(key, out var released)) releasedNumbers[key] = released = [];
        released.Add(value);
    }

    private static int ParseProjectSequence(Project project, ProjectOrganization organization)
    {
        if (!TryParseProjectSequence(project, organization, out var sequence))
            throw new PdmRuleException("项目号不是系统自动编号，不能变更编号资料。");
        return sequence;
    }

    private static bool TryParseProjectSequence(Project project, ProjectOrganization organization, out int sequence)
    {
        sequence = 0;
        var prefix = $"{project.ProjectTypeCode}{organization.ProjectCompanyCode}";
        var number = project.Code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? project.Code[prefix.Length..] : string.Empty;
        return number.Length == 5 && int.TryParse(number, out sequence);
    }

    public Task<IReadOnlyList<PdmDocument>> ListDocumentsAsync(Guid projectId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PdmDocument>>(documents.Values
            .Where(document => document.ProjectId == projectId && document.DeletedAt is null && document.PurgedAt is null)
            .Select(WithStoredVersionCount)
            .OrderBy(document => document.DrawingNumber)
            .ThenBy(document => document.Kind)
            .ToArray());

    public Task<IReadOnlyList<PdmDocument>> ListProjectTreeDocumentsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = projects.GetValueOrDefault(projectId) ?? throw new PdmNotFoundException("项目不存在。");
        var rootId = project.RootProjectId ?? project.Id;
        var projectIds = projects.Values.Where(item => item.Id == rootId || item.RootProjectId == rootId).Select(item => item.Id).ToHashSet();
        return Task.FromResult<IReadOnlyList<PdmDocument>>(documents.Values
            .Where(item => projectIds.Contains(item.ProjectId) && item.DeletedAt is null && item.PurgedAt is null)
            .Select(WithStoredVersionCount)
            .OrderBy(item => item.ProjectId)
            .ThenBy(item => item.DrawingNumber)
            .ToArray());
    }

    private PdmDocument WithStoredVersionCount(PdmDocument document) =>
        document with
        {
            StoredVersionCount = versions.Values.Count(version => version.DocumentId == document.Id),
            DrawingVersionNumber = versions.Values.Where(version => version.DocumentId == document.Id).Max(version => version.DrawingVersionNumber),
            PublishedVersion = versions.Values.Where(version => version.DocumentId == document.Id
                    && version.Status == DocumentVersionStatus.Released && version.ReleasePackageId.HasValue
                    && packages.TryGetValue(version.ReleasePackageId.Value, out var package) && package.State == ReleasePackageState.Published)
                .OrderByDescending(version => version.Revision.BaseRevision).FirstOrDefault()?.Revision.Display ?? "未发布"
        };

    public Task<IReadOnlyList<DocumentModelDrawingRelation>> ListDocumentRelationsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = projects.GetValueOrDefault(projectId) ?? throw new PdmNotFoundException("项目不存在。");
        var rootId = project.RootProjectId ?? project.Id;
        var projectIds = projects.Values.Where(item => item.Id == rootId || item.RootProjectId == rootId).Select(item => item.Id).ToHashSet();
        var documentIds = documents.Values.Where(item => projectIds.Contains(item.ProjectId)).Select(item => item.Id).ToHashSet();
        var liveDocuments = documents.Values.Where(item => documentIds.Contains(item.Id) && !item.DeletedAt.HasValue && !item.PurgedAt.HasValue)
            .ToDictionary(item => item.Id);
        var storedVersions = versions.Values.Where(version => liveDocuments.ContainsKey(version.DocumentId)).ToArray();
        var pendingDrawings = storedVersions.Where(version => liveDocuments[version.DocumentId].Kind == DocumentKind.Drawing)
            .GroupBy(version => version.DocumentId).Select(group => group
                .OrderByDescending(version => version.Revision == liveDocuments[version.DocumentId].Revision)
                .ThenByDescending(version => version.CreatedAt).First())
            .Select(version => new PendingDrawingRelationSource(version.DocumentId, liveDocuments[version.DocumentId].ProjectId,
                liveDocuments[version.DocumentId].FileName, version.ReferenceSnapshot));
        var modelVersions = storedVersions.Select(version => new DrawingRelationModelVersion(version.DocumentId,
            liveDocuments[version.DocumentId].ProjectId, liveDocuments[version.DocumentId].FileName,
            liveDocuments[version.DocumentId].Kind.ToString(), version.Revision.Display));
        return Task.FromResult(PendingDrawingRelations.Reconcile(documentRelations.Values
            .Where(item => documentIds.Contains(item.ModelDocumentId) && documentIds.Contains(item.DrawingDocumentId)),
            pendingDrawings, modelVersions));
    }

    public Task<IReadOnlyList<DocumentWhereUsed>> ListWhereUsedAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if (!documents.ContainsKey(documentId)) throw new PdmNotFoundException("图档不存在。");
        var result = new List<DocumentWhereUsed>();
        foreach (var snapshot in referenceSnapshots.Values)
        {
            CollectWhereUsed(snapshot.Root, documentId, result);
        }
        return Task.FromResult<IReadOnlyList<DocumentWhereUsed>>(result
            .OrderBy(item => item.ProjectCode)
            .ThenBy(item => item.ParentDrawingNumber)
            .ThenBy(item => item.InstancePath)
            .ToArray());
    }

    private void CollectWhereUsed(DocumentReferenceNode parent, Guid documentId, ICollection<DocumentWhereUsed> result)
    {
        if (parent.DocumentId is Guid parentDocumentId
            && documents.TryGetValue(parentDocumentId, out var parentDocument)
            && projects.TryGetValue(parentDocument.ProjectId, out var project))
        {
            foreach (var child in parent.Children.Where(child => child.DocumentId == documentId))
            {
                result.Add(new DocumentWhereUsed(
                    documentId,
                    parentDocumentId,
                    project.Id,
                    project.Code,
                    project.Name,
                    parentDocument.DrawingNumber,
                    parentDocument.Name,
                    parentDocument.FileName,
                    parentDocument.Kind,
                    parentDocument.State,
                    parentDocument.Revision,
                    child.InstancePath,
                    child.Configuration,
                    child.Quantity));
            }
        }

        foreach (var child in parent.Children) CollectWhereUsed(child, documentId, result);
    }

    public Task<PdmDocument?> FindDocumentAsync(Guid documentId, CancellationToken cancellationToken)
    {
        documents.TryGetValue(documentId, out var document);
        document ??= pendingArchiveDocuments.GetValueOrDefault(documentId)?.Document;
        return Task.FromResult(document is { DeletedAt: null, PurgedAt: null } ? WithStoredVersionCount(document) : null);
    }

    public Task<IReadOnlyList<PdmDocument>> ListDeletedDocumentsAsync(Guid projectId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PdmDocument>>(documents.Values
            .Where(document => document.ProjectId == projectId && document.DeletedAt is not null && document.PurgedAt is null)
            .Select(WithStoredVersionCount)
            .OrderByDescending(document => document.DeletedAt)
            .ToArray());

    public Task<PdmDocument?> FindDocumentIncludingDeletedAsync(Guid documentId, CancellationToken cancellationToken)
    {
        documents.TryGetValue(documentId, out var document);
        return Task.FromResult(document);
    }

    public Task<PdmDocument> SetDocumentDeletedAsync(Guid documentId, bool deleted, long expectedRowVersion, string actor, string? reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var current = documents.GetValueOrDefault(documentId) ?? throw new PdmNotFoundException("图档不存在。");
            if (current.RowVersion != expectedRowVersion || current.PurgedAt is not null || deleted == (current.DeletedAt is not null))
                throw new PdmConflictException("图档状态已变化，请刷新后重试。");
            var updated = current with
            {
                RowVersion = current.RowVersion + 1,
                DeletedAt = deleted ? now : null,
                DeletedBy = deleted ? actor : null,
                DeleteReason = deleted ? reason : null,
                UpdatedAt = now
            };
            documents[documentId] = updated;
            return Task.FromResult(WithStoredVersionCount(updated));
        }
    }

    public Task<int> PurgeExpiredDeletedDocumentsAsync(DateTimeOffset cutoff, DateTimeOffset purgedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var expired = documents.Values.Where(document => document.DeletedAt < cutoff && document.PurgedAt is null).ToArray();
            foreach (var document in expired)
                documents[document.Id] = document with { PurgedAt = purgedAt, UpdatedAt = purgedAt, RowVersion = document.RowVersion + 1 };
            return Task.FromResult(expired.Length);
        }
    }

    public Task<IReadOnlyList<DocumentContentFingerprint>> ListDocumentContentFingerprintsAsync(
        IReadOnlyCollection<Guid> projectIds,
        CancellationToken cancellationToken)
    {
        var ids = (projectIds ?? Array.Empty<Guid>()).ToHashSet();
        var result = documents.Values
            .Where(document => ids.Contains(document.ProjectId) && document.DeletedAt is null && document.PurgedAt is null)
            .Select(document => new { Document = document, Sha256 = CurrentSourceFingerprint(document.Id) })
            .Select(item => new DocumentContentFingerprint(item.Document, item.Sha256 ?? string.Empty))
            .ToArray();
        return Task.FromResult<IReadOnlyList<DocumentContentFingerprint>>(result);
    }

    public Task<PdmDocument> RegisterDocumentAsync(RegisterDocumentCommand command, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!projects.TryGetValue(command.ProjectId, out var project) || !project.IsActive)
            {
                throw new PdmNotFoundException("项目不存在或已停用。");
            }

            EnsureProjectFolderTree(command.ProjectId);
            var folder = ResolveDocumentFolder(command.ProjectId, command.FolderId);

            var existing = documents.Values.FirstOrDefault(document =>
                document.ProjectId == command.ProjectId
                && document.PurgedAt is null
                && string.Equals(document.FileName, command.FileName, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (existing.DeletedAt is not null)
                    throw new PdmConflictException($"同名图档{command.FileName}仍在30天回收站中，请先恢复或等待恢复期结束。");
                if (!string.IsNullOrWhiteSpace(command.SourceSha256)
                    && !string.Equals(CurrentSourceFingerprint(existing.Id), command.SourceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PdmConflictException($"项目中已存在同名但内容不同的图档{command.FileName}，不能覆盖或自动升版。");
                }
                if (existing.FolderId is null)
                {
                    existing = existing with { FolderId = folder.Id };
                    documents[existing.Id] = existing;
                }
                SaveDocumentRelation(command, existing);
                return Task.FromResult(existing);
            }

            var document = new PdmDocument(
                Guid.NewGuid(),
                command.ProjectId,
                command.DrawingNumber,
                command.Name,
                command.FileName,
                command.Kind,
                DocumentLifecycleState.Work,
                RevisionLabel.InitialWork(),
                null,
                DateTimeOffset.UtcNow) { FolderId = folder.Id };
            documents[document.Id] = document;
            if (!string.IsNullOrWhiteSpace(command.SourceSha256)) documentSourceFingerprints[document.Id] = command.SourceSha256;
            SaveDocumentRelation(command, document);
            return Task.FromResult(document);
        }
    }

    private void SaveDocumentRelation(RegisterDocumentCommand command, PdmDocument drawing)
    {
        if (command.RelatedModelDocumentId is not Guid modelDocumentId) return;
        if (!documents.TryGetValue(modelDocumentId, out var model)
            || model.ProjectId != drawing.ProjectId
            || model.Kind is not (DocumentKind.Assembly or DocumentKind.Part)
            || drawing.Kind != DocumentKind.Drawing)
            throw new PdmRuleException("工程图只能关联同一项目中的装配体或零件。");
        documentRelations[(drawing.Id, model.Id)] = new(model.Id, drawing.Id);
    }

    public Task<bool> HasDocumentReadAccessAsync(Guid documentId, string actor, UserRole role, CancellationToken cancellationToken) =>
        HasDocumentAccessAsync(documentId, actor, role, FolderAccess.View, cancellationToken);

    public async Task<bool> HasDocumentAccessAsync(Guid documentId, string actor, UserRole role, FolderAccess requiredAccess, CancellationToken cancellationToken)
    {
        var requestedDocument = await FindDocumentAsync(documentId, cancellationToken);
        if (requestedDocument is null || !await HasProjectContentReadAccessAsync(requestedDocument.ProjectId, actor, role, cancellationToken)) return false;
        lock (gate)
        {
            var document = requestedDocument;
            if (!projects.TryGetValue(document.ProjectId, out var project)
                || !IsInActiveCompany(project)
                || !HasUserPermission(actor, role, PermissionCodes.ProjectContentView))
                return false;
            EnsureProjectFolderTree(document.ProjectId);
            var folder = document.FolderId is null
                ? projectFolders.Values.FirstOrDefault(item => item.TargetProjectId == document.ProjectId && item.TemplateKey == "mechanical.project")
                : projectFolders.GetValueOrDefault(document.FolderId.Value);
            if (folder is null) return false;
            var rootFolders = projectFolders.Values.Where(item => item.RootProjectId == folder.RootProjectId).ToArray();
            var access = ResolveFolderAccess(folder, rootFolders, actor, role);
            return (access & requiredAccess) == requiredAccess;
        }
    }

    public Task<IReadOnlyList<DocumentVersion>> ListDocumentVersionsAsync(Guid documentId, CancellationToken cancellationToken, int? limit = null) =>
        Task.FromResult<IReadOnlyList<DocumentVersion>>(versions.Values.Where(version => version.DocumentId == documentId).OrderByDescending(version => version.CreatedAt).Take(limit.HasValue ? Math.Clamp(limit.Value, 1, 1000) : int.MaxValue)
            .Select(WithBusinessVersion).ToArray());

    private DocumentVersion WithBusinessVersion(DocumentVersion version) => version with
    { LatestPublishedVersion = documents.TryGetValue(version.DocumentId, out var document) ? WithStoredVersionCount(document).PublishedVersion : "未发布" };

    public Task<IReadOnlyList<DocumentVersion>> ListProjectDocumentVersionsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var projectDocumentIds = documents.Values
                .Where(document => document.ProjectId == projectId && document.DeletedAt is null && document.PurgedAt is null)
                .Select(document => document.Id)
                .ToHashSet();
            return Task.FromResult<IReadOnlyList<DocumentVersion>>(versions.Values
                .Where(version => projectDocumentIds.Contains(version.DocumentId))
                .OrderBy(version => version.DocumentId)
                .ThenByDescending(version => version.CreatedAt)
                .Select(WithBusinessVersion).ToArray());
        }
    }

    public async Task<IReadOnlyList<ProductionDrawingItem>> ListProductionDrawingIndexAsync(string actor, UserRole role, bool includeHistory, CancellationToken cancellationToken)
        => (await new ProductionDrawingService(this).ListAsync(actor, role, includeHistory, null, cancellationToken))
            .Select(item => item with { BomItems = [], ModelFiles = [] }).ToArray();

    public async Task<IReadOnlyList<ProductionDrawingProject>> ListProductionDrawingProjectsAsync(string actor, UserRole role, CancellationToken cancellationToken)
    {
        var allowedProjects = (await ListProjectsForUserAsync(actor, role, cancellationToken))
            .Where(project => ProductionCenterPermissions.CanViewDrawings(project.EffectiveProjectPermissions))
            .Select(project => project.Id).ToHashSet();
        if (allowedProjects.Count == 0) return [];
        lock (gate)
        {
            var publishedPackages = packages.Values
                .Where(package => package.State == ReleasePackageState.Published
                    && package.Scope is (ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement or ReleaseScope.LegacyCombined))
                .Select(package => package.Id).ToHashSet();
            var drawingIds = documents.Values.Where(document => document.Kind == DocumentKind.Drawing
                && document.DeletedAt is null && document.PurgedAt is null).ToDictionary(document => document.Id);
            var projectIds = versions.Values
                .Where(version => version.Status == DocumentVersionStatus.Released
                    && version.ReleasePackageId.HasValue && publishedPackages.Contains(version.ReleasePackageId.Value)
                    && drawingIds.ContainsKey(version.DocumentId))
                .Select(version => drawingIds[version.DocumentId].ProjectId).ToHashSet();
            IReadOnlyList<ProductionDrawingProject> result = projects.Values
                .Where(project => allowedProjects.Contains(project.Id) && projectIds.Contains(project.Id) && IsInActiveCompany(project))
                .Select(project => new ProductionDrawingProject(project.Id, project.Code, project.Name)
                { Division = project.ExecutionUnitName, ProjectManager = project.PrimaryProjectManager }).ToArray();
            return result;
        }
    }

    public Task<DocumentVersion?> FindDocumentVersionAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken)
    {
        versions.TryGetValue(versionId, out var version);
        return Task.FromResult(version?.DocumentId == documentId ? WithBusinessVersion(version) : null);
    }

    public Task<DocumentReferenceNode?> GetReferenceTreeAsync(Guid projectId, CancellationToken cancellationToken) =>
        Task.FromResult<DocumentReferenceNode?>(referenceSnapshots.TryGetValue(projectId, out var snapshot) ? snapshot.Root : null);

    public Task<CadReferenceSnapshot?> GetLatestReferenceSnapshotAsync(Guid projectId, CancellationToken cancellationToken) =>
        Task.FromResult<CadReferenceSnapshot?>(referenceSnapshots.GetValueOrDefault(projectId));

    public Task<IReadOnlyList<DocumentReferenceNode>> ListNativeReferenceIndexesAsync(Guid projectId, CancellationToken cancellationToken)
    { lock (gate) return Task.FromResult(NativeReferenceIndexes(projectId)); }

    private IReadOnlyList<DocumentReferenceNode> NativeReferenceIndexes(Guid projectId) => referenceSnapshotHistory.Values
            .Where(snapshot => snapshot.ProjectId == projectId && snapshot.Root.UsesNativeFileInventory)
            .GroupBy(snapshot => (snapshot.RootDocumentId, snapshot.Root.Configuration, snapshot.Root.Revision))
            .Select(group => group.OrderByDescending(snapshot => snapshot.CapturedAt).First().Root).ToArray();

    public Task<CadReferenceSnapshot?> GetProjectReferenceRootAsync(Guid projectId, Guid rootDocumentId, CancellationToken cancellationToken) =>
        Task.FromResult<CadReferenceSnapshot?>(referenceRoots.GetValueOrDefault((projectId, rootDocumentId)));

    public Task<CadReferenceSnapshot?> FindReferenceSnapshotAsync(Guid snapshotId, CancellationToken cancellationToken) =>
        Task.FromResult<CadReferenceSnapshot?>(referenceSnapshotHistory.GetValueOrDefault(snapshotId));

    private readonly ConcurrentDictionary<Guid, BomReleaseConfirmation> bomReleaseConfirmations = new();

    public async Task<IReadOnlyList<BomItem>> GetBomAsync(Guid projectId, BomKind kind, CancellationToken cancellationToken) =>
        await BomReleaseReviewReader.AttachAsync(this, projectId,
            await GetBomItemsForUpdateAsync(projectId, kind, cancellationToken), bomReleaseConfirmations, cancellationToken);

    public Task<IReadOnlyList<BomItem>> GetBomItemsForUpdateAsync(Guid projectId, BomKind kind, CancellationToken ct)
    {
        lock (gate)
            return Task.FromResult<IReadOnlyList<BomItem>>(bomItems.Where(item => item.ProjectId == projectId && item.Kind == kind)
                .OrderBy(item => item.Sequence).ToArray());
    }

    private BomReleaseLock[] ActiveBomLocks(Guid projectId) =>
        packages.Values.Where(p => p.ProjectId == projectId && BomReleaseLock.ActiveStates.Contains(p.State))
            .Select(BomReleaseLock.From).ToArray();

    public Task SaveBomReleaseConfirmationsAsync(Guid projectId, IReadOnlyDictionary<Guid, BomReleaseConfirmation?> confirmations, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            BomReleaseLock.EnsureAvailable(ActiveBomLocks(projectId), bomItems.Where(row => row.ProjectId == projectId && confirmations.ContainsKey(row.Id)));
            foreach (var pair in confirmations)
                if (pair.Value is null) bomReleaseConfirmations.TryRemove(pair.Key, out _);
                else bomReleaseConfirmations[pair.Key] = pair.Value;
        }
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<BomItem>> ReplaceBomAsync(Guid projectId, BomKind kind, IReadOnlyList<BomItem> items, CancellationToken cancellationToken, string? expectedFingerprint = null)
    {
        items = items.Select(BomInventoryReplacement.Normalize).ToArray();
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(projectId, cancellationToken);
        // 存档、回收和属性写回通过替换不可变行更新集合。先在项目锁内核对指纹，
        // 缩短所有项目共用的锁占用，进入提交区后再按原行引用复核并处理变化。
        BomItem[]? verified = null;
        if (expectedFingerprint is not null)
        {
            lock (gate)
                verified = bomItems.Where(item => item.ProjectId == projectId && item.Kind == kind).ToArray();
            BomImportPlan.VerifyCurrent(expectedFingerprint, verified);
        }
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var projectRows = bomItems.Where(item => item.ProjectId == projectId).ToArray();
            var currentRows = projectRows.Where(item => item.Kind == kind).ToArray();
            if (verified is not null && !currentRows.SequenceEqual(verified, ReferenceEqualityComparer.Instance))
                BomImportPlan.VerifyCurrent(expectedFingerprint, currentRows);
            BomReleaseLock.EnsureUnchanged(ActiveBomLocks(projectId), currentRows, items);
            BomMaterialCopyWrite.Protect(currentRows, items);
            BomRelationOwnership.Protect(projectRows, items, item => item.Kind == kind);
            bomItems.RemoveAll(item => item.ProjectId == projectId && item.Kind == kind);
            bomItems.AddRange(items);
            ValidationWork[projectId] = 0;
            return items.OrderBy(item => item.Sequence).ToArray();
        }
    }

    private IEnumerable<BomItem> ArchiveBomItems(Guid projectId) => bomItems
        .Where(item => item.ProjectId == projectId && ArchiveBomSource.Kinds.Contains(item.Kind))
        .OrderBy(item => item.Kind).ThenBy(item => item.Sequence);

    public Task<ArchiveBomSource> ReadArchiveBomSourceAsync(Guid projectId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate) return Task.FromResult(new ArchiveBomSource(ArchiveBomItems(projectId).ToArray()));
    }

    public async Task ApplyBomBatchAsync(Guid projectId, IReadOnlyList<BomItem> standardItems, IReadOnlyList<BomItem> nonStandardItems, IReadOnlyList<BomItem> unclassifiedItems, IReadOnlyList<BomItem> electricalItems, IReadOnlyList<BomItem> virtualItems, IReadOnlyList<BomItem> componentDrawingItems, IReadOnlyList<CadPropertyWriteback> writebacks, IReadOnlyList<AuditEntry> auditEntries, CancellationToken cancellationToken, IReadOnlySet<Guid>? explicitlyRemovedItems = null, ArchiveBomWrite? archive = null, IReadOnlySet<BomKind>? affectedKinds = null, MaterialRelationBomWrite? relationWrite = null, IReadOnlyList<BomItem>? expectedRows = null)
    {
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(projectId, cancellationToken);
        lock (gate)
        {
            if (archive is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var active = packages.Values.Where(p => p.ProjectId == projectId && BomReleaseLock.ActiveStates.Contains(p.State))
                    .Select(BomReleaseLock.From);
                archive.Check(referenceSnapshots.GetValueOrDefault(projectId)?.SnapshotId, active,
                    ArchiveBomItems(projectId).SequenceEqual(archive.Source.Items));
                electricalItems = [];
            }
            bool Affected(BomItem item) => archive is not null ? ArchiveBomSource.Kinds.Contains(item.Kind)
                : affectedKinds?.Contains(item.Kind) ?? (ArchiveBomSource.Kinds.Contains(item.Kind) || item.Kind == BomKind.Electrical);
            if (expectedRows is not null)
                BomSummaryProjection.VerifyBatch(expectedRows, affectedKinds, bomItems.Where(item => item.ProjectId == projectId && Affected(item)));
            var incoming = standardItems.Concat(nonStandardItems).Concat(unclassifiedItems).Concat(electricalItems)
                .Concat(virtualItems).Concat(componentDrawingItems).Where(Affected).Select(BomInventoryReplacement.Normalize).ToArray();
            var conflict = BomReleaseLock.FirstConflict(ActiveBomLocks(projectId),
                bomItems.Where(row => row.ProjectId == projectId && Affected(row)), incoming);
            if (conflict is not null)
            {
                if (archive is not null) throw new ArchiveBomDeferredException(conflict);
                throw BomReleaseLock.Conflict();
            }
            BomMaterialCopyWrite.Protect(bomItems.Where(item => item.ProjectId == projectId && Affected(item)), incoming);
            if (relationWrite is null)
                BomRelationOwnership.Protect(bomItems.Where(item => item.ProjectId == projectId), incoming, Affected);
            void CommitRows()
            {
                BomBatchApplyCount++;
                ValidationWork[projectId] = 0;
                bomItems.RemoveAll(item => item.ProjectId == projectId && Affected(item));
                bomItems.AddRange(incoming);
            }
            void CommitWithDrafts(IReadOnlyList<ArchiveBomDraft> drafts, string actor)
            {
                var kinds = drafts.Select(draft => draft.Kind).ToHashSet();
                bool InScope(BomVersion version) => version.ProjectId == projectId && kinds.Contains(version.Kind) && version.State == BomVersionState.Draft;
                var original = bomVersions.Values.Where(InScope).ToArray();
                var declarations = bomEmptyDeclarations.Where(pair => pair.Key.ProjectId == projectId && kinds.Contains(pair.Key.Kind)).ToArray();
                try
                {
                    foreach (var draft in drafts)
                    {
                        SaveBomDraftAsync(projectId, draft.Kind, draft.Items, actor, cancellationToken).GetAwaiter().GetResult();
                        if (draft.ClearEmptyDeclaration)
                            SetBomEmptyDeclarationAsync(projectId, draft.Kind, false, actor, cancellationToken).GetAwaiter().GetResult();
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    CommitRows();
                }
                catch
                {
                    foreach (var version in bomVersions.Values.Where(InScope)) bomVersions.TryRemove(version.Id, out _);
                    foreach (var version in original) bomVersions[version.Id] = version;
                    foreach (var kind in kinds) bomEmptyDeclarations.Remove((projectId, kind));
                    foreach (var pair in declarations) bomEmptyDeclarations[pair.Key] = pair.Value;
                    throw;
                }
            }
            if (relationWrite is not null)
            {
                if (relationWrite.Store is not InMemoryMaterialRelationRepository store)
                    throw new PdmRuleException("选配与BOM存储不一致，无法在同一事务内保存。");
                relationWrite.CheckBom(bomItems.Where(row => row.ProjectId == projectId && Affected(row)));
                store.Commit(projectId, relationWrite, () => CommitWithDrafts(relationWrite.Drafts, relationWrite.Actor), cancellationToken);
            }
            else if (archive is not null) CommitWithDrafts(archive.Drafts, archive.Actor);
            else CommitRows();
            foreach (var request in writebacks)
            {
                foreach (var existing in cadPropertyWritebacks.Values
                             .Where(item => item.BomItemId == request.BomItemId && item.Status is CadPropertyWritebackStatus.Pending or CadPropertyWritebackStatus.InProgress)
                             .ToArray())
                    cadPropertyWritebacks[existing.Id] = existing with { Status = CadPropertyWritebackStatus.Superseded, CompletedAt = timeProvider.GetUtcNow() };
                cadPropertyWritebacks[request.Id] = request;
            }
            foreach (var entry in auditEntries) audits.Enqueue(entry);
            if (archive?.DeferredFollowup is { } pending) QueueDeferredBom(pending);
        }
    }

    internal Guid? FindMaterialSourceProject(Guid itemId)
    {
        lock (gate)
            return bomItems.FirstOrDefault(item => item.Id == itemId
                && item.Kind is (BomKind.Standard or BomKind.Electrical or BomKind.NonStandard)
                && !BomMaterialCodeApplicationRules.IsRemoved(item) && !item.IsPendingRemoval)?.ProjectId;
    }

    public Task<BomItem?> FindBomItemAsync(Guid projectId, Guid itemId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<BomItem?>(bomItems.FirstOrDefault(item => item.ProjectId == projectId && item.Id == itemId));
        }
    }

    public Task<BomItem> UpdateBomMaterialCodeAsync(Guid projectId, Guid itemId, string materialCode, CancellationToken cancellationToken, Guid? publishingPackage = null, BomItem? expectedItem = null)
    {
        lock (gate)
        {
            var index = bomItems.FindIndex(item => item.ProjectId == projectId && item.Id == itemId);
            if (index < 0) throw new PdmNotFoundException("BOM物料不存在。");
            var current = BomInventoryReplacement.Normalize(bomItems[index]);
            BomReleaseLock.EnsureAvailable(ActiveBomLocks(projectId), [current], publishingPackage);
            if (expectedItem is not null) BomLinkTargets.Verify(1, [expectedItem], [current]);
            if (current.CopiedFromBomItemId.HasValue && (string.IsNullOrWhiteSpace(materialCode)
                || !string.IsNullOrWhiteSpace(current.DrawingNumber) && current.DrawingNumber != materialCode.Trim()))
                throw new PdmConflictException("非标件副本已有独立料号，不能清空或替换。");
            var saved = BomInventoryReplacement.Normalize(current with
            {
                DrawingNumber = materialCode.Trim(),
                PropertyWritebackStatus = current.SourceDocumentId.HasValue && !current.CopiedFromBomItemId.HasValue && current.Kind != BomKind.Electrical
                    ? CadPropertyWritebackStatus.Pending
                    : current.PropertyWritebackStatus
            });
            bomItems[index] = saved;
            ValidationWork[projectId] = 0;
            return Task.FromResult(saved);
        }
    }

    public Task<BomItem> UpdateBomReconciliationAsync(
        Guid projectId,
        Guid itemId,
        string? status,
        string? note,
        string? updatedBy,
        DateTimeOffset? updatedAt,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var index = bomItems.FindIndex(item => item.ProjectId == projectId && item.Id == itemId);
            if (index < 0) throw new PdmNotFoundException("BOM物料不存在。");
            var saved = bomItems[index] with
            {
                ReconciliationStatus = status,
                ReconciliationNote = note,
                ReconciliationUpdatedBy = updatedBy,
                ReconciliationUpdatedAt = updatedAt
            };
            bomItems[index] = saved;
            ValidationWork[projectId] = 0;
            return Task.FromResult(saved);
        }
    }

    public Task<CadPropertyWriteback> EnqueueCadPropertyWritebackAsync(CadPropertyWriteback request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            foreach (var existing in cadPropertyWritebacks.Values
                         .Where(item => item.BomItemId == request.BomItemId && item.SourceDocumentId == request.SourceDocumentId
                             && item.Status is CadPropertyWritebackStatus.Pending or CadPropertyWritebackStatus.InProgress)
                         .ToArray())
            {
                cadPropertyWritebacks[existing.Id] = existing with { Status = CadPropertyWritebackStatus.Superseded, CompletedAt = timeProvider.GetUtcNow() };
            }
            cadPropertyWritebacks[request.Id] = request;
            var index = bomItems.FindIndex(item => item.Id == request.BomItemId);
            if (index >= 0) bomItems[index] = bomItems[index] with { PropertyWritebackStatus = CadPropertyWritebackStatus.Pending };
            return Task.FromResult(request);
        }
    }

    public Task<IReadOnlyList<CadPropertyWriteback>> ListCadPropertyWritebacksAsync(Guid projectId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<CadPropertyWriteback>>(cadPropertyWritebacks.Values
                .Where(item => item.ProjectId == projectId)
                .OrderByDescending(item => item.RequestedAt)
                .ToArray());
        }
    }

    public Task<CadPropertyWriteback?> FindCadPropertyWritebackAsync(Guid id, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cadPropertyWritebacks.TryGetValue(id, out var request);
            return Task.FromResult<CadPropertyWriteback?>(request);
        }
    }

    public Task<IReadOnlyList<CadPropertyWritebackVersion>> ListCadPropertyWritebackVersionsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var result = cadPropertyWritebacks.Values
                .Where(item => item.ProjectId == projectId
                    && item.Status == CadPropertyWritebackStatus.Succeeded
                    && item.ResultVersionId.HasValue
                    && versions.TryGetValue(item.ResultVersionId.Value, out var _))
                .Select(item => new CadPropertyWritebackVersion(item.SourceDocumentId, item.ResultVersionId!.Value, versions[item.ResultVersionId.Value].Revision.Display))
                .Distinct()
                .ToArray();
            return Task.FromResult<IReadOnlyList<CadPropertyWritebackVersion>>(result);
        }
    }

    public Task<CadPropertyWriteback> UpdateCadPropertyWritebackAsync(Guid id, CadPropertyWritebackStatus status, Guid? resultVersionId, string? error, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!cadPropertyWritebacks.TryGetValue(id, out var request)) throw new PdmNotFoundException("属性写回任务不存在。");
            if (request.Status is not (CadPropertyWritebackStatus.Pending or CadPropertyWritebackStatus.InProgress))
                throw new PdmConflictException("属性写回任务已结束，请刷新后重试。");
            var now = timeProvider.GetUtcNow();
            var updated = request with
            {
                Status = status,
                StartedAt = status == CadPropertyWritebackStatus.InProgress ? now : request.StartedAt,
                CompletedAt = status is CadPropertyWritebackStatus.Succeeded or CadPropertyWritebackStatus.Conflict or CadPropertyWritebackStatus.Failed or CadPropertyWritebackStatus.Superseded ? now : null,
                ResultVersionId = resultVersionId,
                LastError = error
            };
            cadPropertyWritebacks[id] = updated;
            var index = bomItems.FindIndex(item => item.Id == request.BomItemId);
            if (index >= 0)
            {
                var related = cadPropertyWritebacks.Values.Where(item => item.BomItemId == request.BomItemId).ToArray();
                var aggregate = related.Any(item => item.Status is CadPropertyWritebackStatus.Pending or CadPropertyWritebackStatus.InProgress)
                    ? CadPropertyWritebackStatus.Pending
                    : related.Any(item => item.Status is CadPropertyWritebackStatus.Conflict or CadPropertyWritebackStatus.Failed)
                        ? CadPropertyWritebackStatus.Failed
                        : status;
                bomItems[index] = bomItems[index] with { PropertyWritebackStatus = aggregate };
            }
            return Task.FromResult(updated);
        }
    }

    public Task<IReadOnlyList<BomEmptyDeclaration>> GetBomEmptyDeclarationsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<BomEmptyDeclaration>>(bomEmptyDeclarations.Where(item => item.Key.ProjectId == projectId).Select(item => item.Value).ToArray());
        }
    }

    public Task<BomEmptyDeclaration> SetBomEmptyDeclarationAsync(Guid projectId, BomKind kind, bool declaredEmpty, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var declaration = new BomEmptyDeclaration(kind, declaredEmpty, actor, timeProvider.GetUtcNow());
            bomEmptyDeclarations[(projectId, kind)] = declaration;
            return Task.FromResult(declaration);
        }
    }

    public Task<IReadOnlyList<BomVersion>> ListBomVersionsAsync(Guid projectId, BomKind? kind, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<BomVersion>>(bomVersions.Values
            .Where(version => version.ProjectId == projectId && (!kind.HasValue || version.Kind == kind.Value))
            .OrderBy(version => version.Kind).ThenByDescending(version => version.VersionNumber).ToArray());

    public Task<BomVersion?> FindBomVersionAsync(Guid projectId, Guid versionId, CancellationToken cancellationToken)
    {
        bomVersions.TryGetValue(versionId, out var version);
        return Task.FromResult(version?.ProjectId == projectId ? version : null);
    }

    public Task<BomVersion> SaveBomDraftAsync(Guid projectId, BomKind kind, IReadOnlyList<BomItem> items, string actor, CancellationToken cancellationToken)
    {
        if (kind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
            throw new PdmRuleException("只有标准件、非标件和电气件BOM支持独立版本控制。");
        lock (gate)
        {
            var now = timeProvider.GetUtcNow();
            var headerKind = kind == BomKind.Standard ? ProjectBomHeaderKind.Standard
                : kind == BomKind.NonStandard ? ProjectBomHeaderKind.NonStandard
                : ProjectBomHeaderKind.Electrical;
            projectBomHeaders.TryGetValue((projectId, headerKind), out var header);
            var draft = bomVersions.Values.FirstOrDefault(version => version.ProjectId == projectId && version.Kind == kind && version.State == BomVersionState.Draft);
            if (draft is not null)
            {
                draft = draft with { Items = items.OrderBy(item => item.Sequence).ToArray(), UpdatedBy = actor, UpdatedAt = now, MotherMaterialId = header?.MaterialId,
                    WholeSetMultiplier = draft.IsMultiplierOverridden ? draft.WholeSetMultiplier : projects[projectId].Quantity };
                bomVersions[draft.Id] = draft;
                return Task.FromResult(draft);
            }

            var latest = bomVersions.Values.Where(version => version.ProjectId == projectId && version.Kind == kind).OrderByDescending(version => version.VersionNumber).FirstOrDefault();
            var number = (latest?.VersionNumber ?? 0) + 1;
            var prefix = kind == BomKind.Standard ? "S" : kind == BomKind.NonStandard ? "N" : "E";
            if (!projects.TryGetValue(projectId, out var project)) throw new PdmNotFoundException("项目不存在。");
            draft = new BomVersion(Guid.NewGuid(), projectId, kind, number, $"{prefix}-{ProjectNumberPolicy.BusinessCode(project)}-B{number:D2}", BomVersionState.Draft,
                latest?.Id, null, null, null, null, items.OrderBy(item => item.Sequence).ToArray(), actor, now, actor, now, null)
            {
                MotherMaterialId = header?.MaterialId,
                WholeSetMultiplier = latest?.IsMultiplierOverridden == true ? latest.WholeSetMultiplier : project.Quantity,
                IsMultiplierOverridden = latest?.IsMultiplierOverridden ?? false
            };
            bomVersions[draft.Id] = draft;
            return Task.FromResult(draft);
        }
    }

    public Task<BomVersion> UpdateBomVersionMultiplierAsync(Guid versionId, int multiplier, int expectedMultiplier, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!bomVersions.TryGetValue(versionId, out var version)) throw new PdmNotFoundException("BOM工作版本不存在。");
            if (version.State != BomVersionState.Draft || version.WholeSetMultiplier != expectedMultiplier)
                throw new PdmConflictException("BOM版本或整套倍率已变化，请刷新后重试。");
            var updated = version with { WholeSetMultiplier = multiplier, IsMultiplierOverridden = true, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() };
            bomVersions[versionId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<BomVersion> UpdateBomVersionReleaseInfoAsync(Guid versionId, Guid? baseVersionId, string changeNumber, string changeReason, string effectiveSerialFrom, string? effectiveSerialTo, IReadOnlyList<string> validationRequiredFields, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!bomVersions.TryGetValue(versionId, out var version)) throw new PdmNotFoundException("BOM版本不存在。");
            if (version.State != BomVersionState.Draft) throw new PdmConflictException("已发布或已进入审批的BOM版本不可修改。");
            var updated = version with
            {
                BaseVersionId = baseVersionId,
                ChangeNumber = changeNumber,
                ChangeReason = changeReason,
                EffectiveSerialFrom = effectiveSerialFrom,
                EffectiveSerialTo = effectiveSerialTo,
                ValidationRequiredFields = validationRequiredFields.ToArray()
            };
            bomVersions[versionId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task SetBomVersionStateAsync(IReadOnlyList<Guid> versionIds, BomVersionState state, string actor, DateTimeOffset? releasedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var now = timeProvider.GetUtcNow();
            foreach (var id in versionIds)
                if (bomVersions.TryGetValue(id, out var version))
                    bomVersions[id] = version with { State = state, UpdatedBy = actor, UpdatedAt = now, ReleasedAt = state == BomVersionState.Released ? releasedAt : version.ReleasedAt };
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ManufacturingBomBaseline>> ListManufacturingBomBaselinesAsync(Guid projectId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ManufacturingBomBaseline>>(manufacturingBomBaselines.Values.Where(item => item.ProjectId == projectId).OrderByDescending(item => item.Sequence).ToArray());

    public Task<ManufacturingBomBaseline> CreateManufacturingBomBaselineAsync(ManufacturingBomBaseline baseline, CancellationToken cancellationToken)
    {
        if (!manufacturingBomBaselines.TryAdd(baseline.Id, baseline)) throw new PdmConflictException("制造BOM基线已经存在。");
        return Task.FromResult(baseline);
    }

    public Task<IReadOnlyList<ReleasePackage>> ListReleasePackagesAsync(Guid projectId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ReleasePackage>>(packages.Values.Where(package => package.ProjectId == projectId).OrderByDescending(package => package.CreatedAt).ToArray());

    public async Task<IReadOnlyList<PendingApprovalTask>> ListPendingApprovalTasksAsync(Guid projectId, CancellationToken cancellationToken) =>
        (await ListPendingApprovalTasksByProjectAsync([projectId], cancellationToken))[projectId].ToArray();

    public Task<IReadOnlyDictionary<string, string>> ApprovalDisplayNamesAsync(string[] accounts, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(users.Values.Where(u => accounts.Contains(u.Username, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(u => u.Username, u => u.DisplayName, StringComparer.OrdinalIgnoreCase));

    public Task<IReadOnlyDictionary<string, string>> ApprovalSubmittersAsync(string[] recordIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(audits
            .Where(a => (a.Action is "program-template.submit" or "release-package.submit" or "release-package.resubmit")
                && recordIds.Contains(a.EntityId, StringComparer.OrdinalIgnoreCase))
            .GroupBy(a => a.EntityId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(a => a.OccurredAt)!.Actor, StringComparer.OrdinalIgnoreCase));

    public Task<ILookup<Guid, PendingApprovalTask>> ListPendingApprovalTasksByProjectAsync(
        IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = projectIds.ToHashSet();
        ids.RemoveWhere(id => !projects.TryGetValue(id, out var project) || !IsInActiveCompany(project));
        return Task.FromResult(packages.Values
            .Where(package => ids.Contains(package.ProjectId) && package.State is ReleasePackageState.ProcessReview or ReleasePackageState.Approval)
            .Select(package => (Package: package, Task: package.ApprovalTasks.OrderBy(task => task.StepOrder).FirstOrDefault(task => task.Decision is null)))
            .Where(item => item.Task is not null)
            .OrderBy(item => item.Package.CreatedAt)
            .ToLookup(item => item.Package.ProjectId, item => new PendingApprovalTask(item.Task!.Id, item.Package.Id, item.Package.Number,
                item.Task.Stage, item.Package.State, item.Task.Assignee, item.Package.CreatedAt)
            {
                SubmittedBy = item.Package.ApprovalTasks.OrderBy(t => t.StepOrder).FirstOrDefault(t => t.Decision == ApprovalDecision.Approved && t.Comment == "提交人自检")?.DecisionBy ?? item.Task.Participants?.ElectricalApproval?.Submitter,
                Participants = item.Task.Participants, ElectricalApproval = item.Task.Participants?.ElectricalApproval is not null, Scope = item.Package.Scope
            }));
    }

    public Task<ReleasePackage?> FindReleasePackageAsync(Guid releasePackageId, CancellationToken cancellationToken)
    {
        packages.TryGetValue(releasePackageId, out var package);
        return Task.FromResult(package);
    }

    public Task<IReadOnlyList<PdmDocument>> ListCheckedOutDocumentsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PdmDocument>>(documents.Values.Where(document => !string.IsNullOrWhiteSpace(document.CheckedOutBy)).OrderBy(document => document.CheckedOutAt).ToArray());

    public Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return CheckoutAsync(documentId, actor, Guid.NewGuid(), "legacy-client", now.AddMinutes(15), null, cancellationToken);
    }

    public Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, Guid sessionId, string machineName, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
        => CheckoutAsync(documentId, actor, sessionId, machineName, leaseExpiresAt, null, cancellationToken);

    public Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, Guid sessionId, string machineName, DateTimeOffset leaseExpiresAt, Guid? drawingReviewWritebackId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document))
            {
                throw new PdmNotFoundException("图档不存在。 ");
            }
            if (IsDocumentUnderActiveDrawingReview(documentId)
                && (!drawingReviewWritebackId.HasValue || !IsActiveDrawingReviewWriteback(documentId, drawingReviewWritebackId.Value)))
            {
                throw new PdmConflictException("图档正在进行图纸审核，不能获取编辑权限。");
            }
            if (drawingReviewWritebackId.HasValue && !IsActivePropertyWriteback(documentId, drawingReviewWritebackId.Value))
                throw new PdmConflictException("审核标记回写任务已结束或已失效，不能重新获取编辑权限。");

            var now = timeProvider.GetUtcNow();
            var sameUserAndMachine = document.CheckedOutBy is not null
                && string.Equals(document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(document.CheckoutMachine)
                    || string.Equals(document.CheckoutMachine, machineName, StringComparison.OrdinalIgnoreCase));
            if (document.CheckedOutBy is not null && !sameUserAndMachine)
            {
                throw new PdmConflictException($"图档正在由{document.CheckedOutBy}编辑。 ");
            }

            if (document.State == DocumentLifecycleState.InReview)
                throw new PdmConflictException("图档正在发布审批，不能获取编辑权限。");
            RequireHandoffRecipient(documentId, actor);
            editHandoffs.Remove(documentId);

            var updated = document with
            {
                CheckedOutBy = actor,
                CheckedOutAt = document.CheckedOutAt ?? now,
                CheckoutSessionId = sessionId,
                CheckoutMachine = machineName,
                CheckoutLastHeartbeatAt = now,
                CheckoutLeaseExpiresAt = leaseExpiresAt,
                CheckoutReleaseRequestedBy = null,
                CheckoutReleaseRequestedAt = null,
                CheckoutReleaseRequestReason = null,
                UpdatedAt = now
            };
            documents[documentId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<IReadOnlyList<Guid>> HeartbeatCheckoutSessionAsync(Guid sessionId, string actor, string machineName, IReadOnlyList<Guid> documentIds, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var now = timeProvider.GetUtcNow();
            var active = new List<Guid>();
            foreach (var documentId in documentIds.Distinct())
            {
                if (pendingArchiveDocuments.TryGetValue(documentId, out var pending)
                    && string.Equals(pending.Document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase)
                    && pending.Document.CheckoutSessionId == sessionId && pending.Document.CheckoutLeaseExpiresAt > now)
                {
                    active.Add(documentId);
                    continue;
                }
                if (!documents.TryGetValue(documentId, out var document)
                    || !string.Equals(document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase)
                    || document.CheckoutSessionId != sessionId) continue;
                documents[documentId] = document with
                {
                    CheckoutMachine = machineName,
                    CheckoutLastHeartbeatAt = now,
                    CheckoutLeaseExpiresAt = leaseExpiresAt
                };
                active.Add(documentId);
            }
            return Task.FromResult<IReadOnlyList<Guid>>(active);
        }
    }

    public Task<PdmDocument> CompleteEditWithoutChangesAsync(Guid documentId, string actor, string sha256, CancellationToken cancellationToken)
    {
        return CompleteEditWithoutChangesAsync(documentId, actor, CurrentSession(documentId), sha256, cancellationToken);
    }

    public Task<PdmDocument> CompleteEditWithoutChangesAsync(Guid documentId, string actor, Guid sessionId, string sha256, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            EnsureSessionOwner(document, actor, sessionId, "结束编辑");
            var latest = versions.Values.Where(version => version.DocumentId == documentId).OrderByDescending(version => version.CreatedAt).FirstOrDefault()
                ?? throw new PdmConflictException("图档尚无存档版本，必须先提交W1。");
            if (!string.Equals(latest.Sha256, sha256, StringComparison.OrdinalIgnoreCase)) throw new PdmConflictException("文件已经发生变更，请使用提交存档。");
            var updated = ClearEditLock(document, timeProvider.GetUtcNow());
            documents[documentId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<PdmDocument> DiscardCheckoutAsync(Guid documentId, string actor, CancellationToken cancellationToken)
    {
        return DiscardCheckoutAsync(documentId, actor, CurrentSession(documentId), cancellationToken);
    }

    public Task<PdmDocument> DiscardCheckoutAsync(Guid documentId, string actor, Guid sessionId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            EnsureSessionOwner(document, actor, sessionId, "放弃编辑");
            var updated = ClearEditLock(document, timeProvider.GetUtcNow());
            documents[documentId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<PdmDocument> RequestCheckoutReleaseAsync(Guid documentId, string requestedBy, string reason, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            if (string.IsNullOrWhiteSpace(document.CheckedOutBy) || document.CheckedOutBy.Equals(requestedBy, StringComparison.OrdinalIgnoreCase)) throw new PdmConflictException("图档当前没有可申请释放的编辑权限。");
            var now = timeProvider.GetUtcNow();
            var updated = document with { CheckoutReleaseRequestedBy = document.CheckoutReleaseRequestedBy ?? requestedBy, CheckoutReleaseRequestedAt = document.CheckoutReleaseRequestedAt ?? now, CheckoutReleaseRequestReason = document.CheckoutReleaseRequestReason ?? reason.Trim(), UpdatedAt = now };
            documents[documentId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<PdmDocument> ForceReleaseCheckoutAsync(Guid documentId, string releasedBy, string reason, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            if (string.IsNullOrWhiteSpace(document.CheckedOutBy)) throw new PdmConflictException("图档当前没有编辑权限可释放。");
            var updated = ClearEditLock(document, timeProvider.GetUtcNow());
            documents[documentId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<PdmDocument> CloseCheckoutAsync(Guid documentId, string actor, Guid sessionId, DateTimeOffset checkedOutAt, string sha256, bool draftPreserved, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            EnsureSessionOwner(document, actor, sessionId, "自动结束编辑");
            if (document.CheckedOutAt != checkedOutAt) throw new PdmConflictException("图档已重新开始编辑，已忽略旧的关闭请求。");
            if (!draftPreserved) return CompleteEditWithoutChangesAsync(documentId, actor, sessionId, sha256, cancellationToken);
            return DiscardCheckoutAsync(documentId, actor, sessionId, cancellationToken);
        }
    }

    public Task<PdmDocument> ForceReleaseOfflineCheckoutAsync(Guid documentId, Guid? expectedSessionId, DateTimeOffset heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            if (document.CheckedOutBy is null || document.CheckoutSessionId != expectedSessionId
                || (document.CheckoutLastHeartbeatAt ?? document.CheckedOutAt ?? document.UpdatedAt) >= heartbeatBefore
                || document.CheckoutLeaseExpiresAt >= now)
                throw new PdmConflictException("编辑人员已恢复连接或编辑会话已变化，请刷新后重试。");
            var updated = ClearEditLock(document, now);
            documents[documentId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<PdmDocument> CheckInAsync(Guid documentId, string actor, RevisionLabel nextRevision, CadReferenceSnapshot snapshot, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document))
            {
                throw new PdmNotFoundException("图档不存在。 ");
            }

            if (!string.Equals(document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase))
            {
                throw new PdmConflictException("只有当前编辑人员可以提交存档。 ");
            }

            var updated = ClearEditLock(document with { Revision = nextRevision }, timeProvider.GetUtcNow());
            documents[documentId] = updated;
            referenceSnapshots[snapshot.ProjectId] = snapshot;
            return Task.FromResult(updated);
        }
    }

    public Task<DocumentCheckInResult> CheckInVersionAsync(Guid documentId, string actor, DocumentVersionCommit commit, CancellationToken cancellationToken)
    {
        return CheckInVersionAsync(documentId, actor, CurrentSession(documentId), commit, null, cancellationToken);
    }

    public Task<DocumentCheckInResult> CheckInVersionAsync(Guid documentId, string actor, Guid sessionId, DocumentVersionCommit commit, CancellationToken cancellationToken)
        => CheckInVersionAsync(documentId, actor, sessionId, commit, null, cancellationToken);

    public Task<DocumentCheckInResult> CheckInVersionAsync(Guid documentId, string actor, Guid sessionId, DocumentVersionCommit commit, Guid? drawingReviewWritebackId, CancellationToken cancellationToken)
        => CheckInVersionCore(documentId, actor, sessionId, commit, drawingReviewWritebackId, cancellationToken);

    private Task<DocumentCheckInResult> CheckInVersionCore(Guid documentId, string actor, Guid sessionId, DocumentVersionCommit commit, Guid? drawingReviewWritebackId, CancellationToken cancellationToken, Guid? archiveBatchId = null)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            ValidateArchiveUpload(documentId, actor, sessionId, archiveBatchId, commit.File);
            EnsureSessionOwner(document, actor, sessionId, "提交存档");
            var controlledWriteback = drawingReviewWritebackId.HasValue
                && IsActiveDrawingReviewWriteback(documentId, drawingReviewWritebackId.Value);
            if (drawingReviewWritebackId.HasValue && !IsActivePropertyWriteback(documentId, drawingReviewWritebackId.Value))
                throw new PdmConflictException("审核标记回写任务已结束或已失效，未提交任何新版本。");
            if (document.State == DocumentLifecycleState.InReview)
                throw new PdmConflictException("图档正在发布审批，不能提交存档。");
            if (IsDocumentUnderActiveDrawingReview(documentId) && !controlledWriteback)
            {
                throw new PdmConflictException("图档正在进行图纸审核，不能提交存档。");
            }
            var renamedDocument = document with
            {
                DrawingNumber = commit.DrawingNumber ?? document.DrawingNumber,
                Name = commit.Name ?? document.Name,
                FileName = commit.FileName ?? document.FileName
            };
            var latest = versions.Values.Where(version => version.DocumentId == documentId).OrderByDescending(version => version.CreatedAt).FirstOrDefault();
            ArchiveVersionGuard.ValidateBaseVersion(latest?.Id, commit.ExpectedVersionId, commit.RequireBaseVersion);
            string? latestSourceSha256 = null;
            latest?.PropertySnapshot.TryGetValue("SourceFileSha256", out latestSourceSha256);
            commit.Properties.TryGetValue("SourceFileSha256", out var sourceFileSha256);
            var sameFile = latest is not null
                && (string.Equals(latest.Sha256, commit.File.Sha256, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(latestSourceSha256)
                        && !string.IsNullOrWhiteSpace(sourceFileSha256)
                        && string.Equals(latestSourceSha256, sourceFileSha256, StringComparison.OrdinalIgnoreCase)));
            if (commit.ReferenceSnapshot.Root.NativeIsolation != null)
            {
                if (latest == null || !ArchiveSafety.SameProperties(latest.PropertySnapshot, commit.Properties)
                    || !(ArchiveSafety.SameOwnDesignReferences(latest.ReferenceSnapshot, commit.ReferenceSnapshot.Root)
                        || ArchiveSafety.IsNativeIndexOnlyUpdate(latest.ReferenceSnapshot, commit.ReferenceSnapshot.Root)))
                    throw new PdmConflictException("固化副本的来源内容或设计属性已经变化，不能作为原版本的技术副本保存。");
                NativeFileIsolation isolated;
                try { isolated = ArchiveSafety.ValidateNativeIsolation(commit.ReferenceSnapshot, latest.Id, latest.Sha256,
                    commit.File.RelativePath, commit.File.Length, commit.File.Sha256); }
                catch (InvalidOperationException error) { throw new PdmRuleException(error.Message); }
                commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with
                    { Root = commit.ReferenceSnapshot.Root with { NativeIsolation = isolated, UsesNativeFileInventory = true } } };
                sameFile = true;
            }
            if (!commit.IsHistoricalRestore && sameFile && latest is not null && ArchiveSafety.SameProperties(latest.PropertySnapshot, commit.Properties)
                && (ArchiveSafety.SameOwnDesignReferences(latest.ReferenceSnapshot, commit.ReferenceSnapshot.Root)
                    || ArchiveSafety.IsNativeIndexOnlyUpdate(latest.ReferenceSnapshot, commit.ReferenceSnapshot.Root)))
            {
                commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with
                    { Root = commit.ReferenceSnapshot.Root with { Revision = latest.Revision, CheckedOutBy = null } } };
                var previousIndex = referenceSnapshotHistory.Values.Where(snapshot => snapshot.ProjectId == document.ProjectId
                    && snapshot.RootDocumentId == documentId && snapshot.Root.Configuration == commit.ReferenceSnapshot.Root.Configuration
                    && snapshot.Root.Revision == latest.Revision && snapshot.Root.UsesNativeFileInventory)
                    .OrderByDescending(snapshot => snapshot.CapturedAt).FirstOrDefault();
                if (commit.ReferenceSnapshot.Root.NativeIsolation == null && previousIndex?.Root.NativeIsolation is NativeFileIsolation existing
                    && existing.SourceVersionId == latest.Id && existing.SourceSha256 == latest.Sha256
                    && existing.ReferenceScopeSha256 == ArchiveSafety.NativeIsolationScope(commit.ReferenceSnapshot.Root))
                    commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with
                        { Root = commit.ReferenceSnapshot.Root with { NativeIsolation = existing } } };
                commit = commit with { ReferenceSnapshot = ArchiveSafety.Rehash(commit.ReferenceSnapshot) };
                var indexChanged = commit.ReferenceSnapshot.Root.UsesNativeFileInventory
                    && (previousIndex == null || !ArchiveSafety.SameReferences(previousIndex.Root, commit.ReferenceSnapshot.Root)
                        || previousIndex.Root.NativeIsolation != commit.ReferenceSnapshot.Root.NativeIsolation
                        || previousIndex.Root.NativeIsolationVerified != commit.ReferenceSnapshot.Root.NativeIsolationVerified);
                if (indexChanged)
                {
                    var capturedAt = timeProvider.GetUtcNow();
                    if (previousIndex is not null && capturedAt <= previousIndex.CapturedAt)
                        capturedAt = previousIndex.CapturedAt.AddMilliseconds(1);
                    commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with { CapturedAt = capturedAt } };
                    referenceSnapshotHistory[commit.ReferenceSnapshot.SnapshotId] = commit.ReferenceSnapshot;
                }
                if (commit.IsProjectRoot && (!referenceRoots.ContainsKey((document.ProjectId, documentId)) || indexChanged))
                {
                    var previousRoot = referenceSnapshots.GetValueOrDefault(document.ProjectId);
                    referenceSnapshots[document.ProjectId] = ProjectReferenceForest.Merge(previousRoot?.CapturedBy == "seed" ? null : previousRoot, commit.ReferenceSnapshot);
                    referenceRoots[(document.ProjectId, documentId)] = commit.ReferenceSnapshot;
                    referenceSnapshotHistory[commit.ReferenceSnapshot.SnapshotId] = commit.ReferenceSnapshot;
                    referenceSnapshotHistory[referenceSnapshots[document.ProjectId].SnapshotId] = referenceSnapshots[document.ProjectId];
                }

                var unchanged = ApplyArchiveEditDisposition(renamedDocument, commit, actor, latest.Id, timeProvider.GetUtcNow());
                documents[documentId] = unchanged;
                if (!string.IsNullOrWhiteSpace(sourceFileSha256)) documentSourceFingerprints[documentId] = sourceFileSha256;
                if (!archiveBatchId.HasValue) RefreshWorkingReferenceRoots(document.ProjectId, actor, timeProvider.GetUtcNow());
                return Task.FromResult(new DocumentCheckInResult(unchanged, null, false) { HandoffTo = commit.HandoffTo });
            }
            var revision = versions.Values.Any(version => version.DocumentId == documentId) || document.Revision.IsReleased ? document.Revision.NextWork() : RevisionLabel.InitialWork();
            commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with
                { Root = commit.ReferenceSnapshot.Root with { Revision = revision, CheckedOutBy = null } } };
            var version = new DocumentVersion(Guid.NewGuid(), documentId, revision, DocumentVersionStatus.Work, commit.File.RelativePath, commit.File.Length, commit.File.Sha256, actor, DateTimeOffset.UtcNow, commit.ChangeNote, commit.Properties, commit.ReferenceSnapshot.Root, commit.MechanicalBomSnapshot, commit.ElectricalBomSnapshot, commit.SourceVersionId, commit.SourceDescription, null, null)
            {
                // 受控属性回写只写入属性、不修改几何。
                ChangeKind = controlledWriteback ? DocumentVersionChangeKind.PropertyWriteback : commit.ChangeKind,
                DrawingVersionNumber = (versions.Values.Where(item => item.DocumentId == documentId).Max(item => item.DrawingVersionNumber) ?? 0) + 1
            };
            var updated = ApplyArchiveEditDisposition(renamedDocument with { Revision = revision, State = DocumentLifecycleState.Work }, commit, actor, version.Id, timeProvider.GetUtcNow());
            if (!archiveBatchId.HasValue && document.Kind == DocumentKind.Drawing)
                updated = AdoptArchivedReviewDrawing(updated, version);
            versions[version.Id] = version;
            documents[documentId] = updated;
            if (!string.IsNullOrWhiteSpace(sourceFileSha256)) documentSourceFingerprints[documentId] = sourceFileSha256;
            if (commit.IsProjectRoot)
            {
                var previousRoot = referenceSnapshots.GetValueOrDefault(document.ProjectId);
                referenceSnapshots[document.ProjectId] = ProjectReferenceForest.Merge(previousRoot?.CapturedBy == "seed" ? null : previousRoot, commit.ReferenceSnapshot);
                referenceRoots[(document.ProjectId, documentId)] = commit.ReferenceSnapshot;
                referenceSnapshotHistory[commit.ReferenceSnapshot.SnapshotId] = commit.ReferenceSnapshot;
                referenceSnapshotHistory[referenceSnapshots[document.ProjectId].SnapshotId] = referenceSnapshots[document.ProjectId];
            }

            if (!archiveBatchId.HasValue) RefreshWorkingReferenceRoots(document.ProjectId, actor, version.CreatedAt);

            return Task.FromResult(new DocumentCheckInResult(updated, version, true) { HandoffTo = commit.HandoffTo });
        }
    }

    private void RefreshWorkingReferenceRoots(Guid projectId, string actor, DateTimeOffset at)
    {
        var ids = documents.Values.Where(document => document.ProjectId == projectId).Select(document => document.Id).ToHashSet();
        var current = versions.Values.Where(version => ids.Contains(version.DocumentId)).GroupBy(version => version.DocumentId)
            .ToDictionary(group => group.Key, group => { var latest = group.OrderByDescending(version => version.CreatedAt).First();
                return latest.ReferenceSnapshot with { Revision = latest.Revision }; });
        var activeRoots = referenceSnapshots.TryGetValue(projectId, out var active)
            ? ProjectReferenceForest.Roots(active).Select(root => root.DocumentId).ToHashSet() : [];
        var nativeIndexes = NativeReferenceIndexes(projectId);
        var roots = referenceRoots.Where(pair => pair.Key.Item1 == projectId && activeRoots.Contains(pair.Key.Item2)).ToArray();
        CadReferenceSnapshot? aggregate = null;
        foreach (var pair in roots.OrderBy(pair => pair.Value.Root.FileName, StringComparer.OrdinalIgnoreCase))
        {
            var refreshed = WorkingReferenceTree.Refresh(pair.Value, current, at, actor, nativeIndexes);
            referenceRoots[pair.Key] = refreshed;
            referenceSnapshotHistory[refreshed.SnapshotId] = refreshed;
            aggregate = ProjectReferenceForest.Merge(aggregate, refreshed);
        }
        if (aggregate is not null)
        {
            referenceSnapshots[projectId] = aggregate;
            referenceSnapshotHistory[aggregate.SnapshotId] = aggregate;
        }
    }

    private string? CurrentSourceFingerprint(Guid documentId)
    {
        if (documentSourceFingerprints.TryGetValue(documentId, out var fingerprint)) return fingerprint;
        var latest = versions.Values
            .Where(version => version.DocumentId == documentId)
            .OrderByDescending(version => version.CreatedAt)
            .FirstOrDefault();
        if (latest is null) return null;
        return latest.PropertySnapshot.TryGetValue("SourceFileSha256", out var sourceSha256)
            && !string.IsNullOrWhiteSpace(sourceSha256)
                ? sourceSha256
                : latest.Sha256;
    }

    public Task<DocumentVersion> PublishDocumentVersionAsync(Guid documentId, Guid sourceVersionId, Guid releasePackageId, Guid approvalTaskId, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            if (!versions.TryGetValue(sourceVersionId, out var source) || source.DocumentId != documentId) throw new PdmNotFoundException("待发布工作版本不存在。");
            if (source.Status != DocumentVersionStatus.Work) throw new PdmConflictException("只能从工作版本生成正式版本。");
            if (!string.Equals(source.Revision.Display, document.Revision.Display, StringComparison.OrdinalIgnoreCase)) throw new PdmConflictException("只能发布图档当前最新的工作版本。");
            if (!packages.TryGetValue(releasePackageId, out var package) || package.State is not (ReleasePackageState.Publishing or ReleasePackageState.Published)) throw new PdmConflictException("发布包尚未审批通过，不能生成正式版本。");
            if (!package.ApprovalTasks.Any(task => task.Id == approvalTaskId && task.Stage == ApprovalStage.Approval && task.Decision == ApprovalDecision.Approved)) throw new PdmConflictException("最终批准记录与发布包不匹配或尚未批准。");
            var revision = source.Revision.Release();
            var released = source with { Id = Guid.NewGuid(), Revision = revision, Status = DocumentVersionStatus.Released, CreatedBy = actor, CreatedAt = DateTimeOffset.UtcNow, ChangeNote = $"审批发布{revision.Display}", SourceVersionId = source.Id, SourceDescription = $"由{source.Revision.Display}审批发布", ApprovalTaskId = approvalTaskId, ReleasePackageId = releasePackageId };
            versions[released.Id] = released;
            documents[documentId] = ClearEditLock(document with { Revision = revision, State = DocumentLifecycleState.Released }, released.CreatedAt);
            return Task.FromResult(released);
        }
    }

    public Task<IReadOnlyList<ReleasePreviewSource>> ListReleasePreviewSourcesAsync(Guid releasePackageId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            // 转图与发布解耦：首次发布时包处于"发布中"，后台重试转图时包已经是"已发布"。
            if (!packages.TryGetValue(releasePackageId, out var package)
                || package.State is not (ReleasePackageState.Publishing or ReleasePackageState.Published))
                throw new PdmConflictException("发布包尚未进入服务器转换状态。");
            if (!ReleasePreviewPolicy.RequiresConversion(package)) return Task.FromResult<IReadOnlyList<ReleasePreviewSource>>([]);
            if (package.VersionBindings is not null) return ReleaseBoundSourceReader.ReadAsync(this, package, true, cancellationToken);
            // 转图范围：只转非标件BOM中的物料（零件出STEP、其关联2D工程图出PDF），装配体不作为转换目标。
            var nonStandardModels = NonStandardModels(package);
            var root = ReferenceTree(package.ProjectId);
            var scope = PreviewScope(root, nonStandardModels);
            scope.UnionWith(EnumerateDocumentIds(root).Where(id => documents.TryGetValue(id, out var candidate) && candidate.Kind == DocumentKind.Drawing));
            if (scope.Count == 0) return Task.FromResult<IReadOnlyList<ReleasePreviewSource>>([]);
            var sources = new List<ReleasePreviewSource>();
            foreach (var documentId in scope)
            {
                if (!documents.TryGetValue(documentId, out var document)
                    || document.Kind is not (DocumentKind.Part or DocumentKind.Drawing)) continue;
                var source = versions.Values
                    .Where(version => version.DocumentId == documentId
                        && (package.State == ReleasePackageState.Published
                            ? version.ReleasePackageId == releasePackageId && version.Status == DocumentVersionStatus.Released
                            : version.Status == DocumentVersionStatus.Work))
                    .OrderByDescending(version => version.CreatedAt)
                    .FirstOrDefault();
                if (source is null) continue;
                source.PropertySnapshot.TryGetValue("SourceFileSha256", out var sourceSha256);
                sources.Add(new ReleasePreviewSource(
                    document.Id,
                    source.Id,
                    document.DrawingNumber,
                    document.FileName,
                    document.Kind,
                    source.StorageRelativePath,
                    source.FileLength,
                    source.Sha256,
                    package.State == ReleasePackageState.Published || string.IsNullOrWhiteSpace(sourceSha256)
                        ? source.Sha256 : sourceSha256,
                    package.State == ReleasePackageState.Published ? source.Revision.Display : source.Revision.Release().Display));
            }
            return Task.FromResult<IReadOnlyList<ReleasePreviewSource>>(sources);
        }
    }

    public Task<IReadOnlyList<DocumentVersion>> PublishReleasePackageVersionsAsync(
        Guid releasePackageId,
        Guid approvalTaskId,
        string actor,
        IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews,
        IReadOnlyDictionary<Guid, FormalDrawingSource> formalDrawings,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package) || package.State != ReleasePackageState.Publishing)
                throw new PdmConflictException("发布包尚未进入发布状态。");
            if (!package.ApprovalTasks.Any(task => task.Id == approvalTaskId && task.Decision == ApprovalDecision.Approved))
                throw new PdmConflictException("最终批准记录无效。");
            var released = new List<DocumentVersion>();
            // 非标件BOM中物料关联的2D工程图随发布一起转正式版本（转图时生成PDF）。
            var documentIds = ReleasePublishDocumentIds(package).Distinct().ToList();
            documentIds.AddRange(PreviewScope(ReferenceTree(package.ProjectId), NonStandardModels(package))
                .Where(id => documents.TryGetValue(id, out var document) && document.Kind == DocumentKind.Drawing));
            if (package.VersionBindings is not null)
            {
                documentIds = package.VersionBindings.Where(item => item.Publish && item.RequiresPromotion).Select(item => item.DocumentId).ToList();
                foreach (var binding in package.VersionBindings.Where(item => item.Publish && item.RequiresPromotion))
                {
                    var latest = versions.Values.Where(item => item.DocumentId == binding.DocumentId).OrderByDescending(item => item.CreatedAt).FirstOrDefault();
                    if ((latest?.Id != binding.VersionId || latest.Sha256 != binding.Sha256)
                        && !(latest?.Status == DocumentVersionStatus.Released && latest.ReleasePackageId == releasePackageId && latest.SourceVersionId == binding.VersionId))
                        throw new PdmConflictException("发布绑定的源版本已变化，整批未发布。");
                }
            }
            // 内存仓库也先校验整批，再写入版本，保持与 MySQL 事务相同的失败原子性。
            foreach (var documentId in documentIds.Distinct())
            {
                if (!documents.TryGetValue(documentId, out var candidate) || candidate.Kind != DocumentKind.Drawing) continue;
                var work = versions.Values.Where(version => version.DocumentId == documentId)
                    .OrderByDescending(version => version.CreatedAt).FirstOrDefault();
                if (work is null || work.Status != DocumentVersionStatus.Work) continue;
                if (!formalDrawings.TryGetValue(documentId, out var formal)
                    || formal.SourceVersionId != work.Id
                    || !string.Equals(formal.Revision, work.Revision.Release().Display, StringComparison.OrdinalIgnoreCase))
                    throw new PdmConflictException($"工程图{candidate.DrawingNumber}的正式源图与审批版本不匹配，发布已停止。");
                if (previews.TryGetValue(documentId, out var drawingPreview)
                    && !string.Equals(drawingPreview.SourceSha256, formal.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PdmConflictException($"工程图{candidate.DrawingNumber}的PDF不是从正式源图转换的，发布已停止。");
            }
            foreach (var documentId in documentIds.Distinct())
            {
                if (!documents.TryGetValue(documentId, out var document)) continue;
                var source = versions.Values.Where(version => version.DocumentId == documentId).OrderByDescending(version => version.CreatedAt).FirstOrDefault();
                if (source is null || source.Status != DocumentVersionStatus.Work || !string.Equals(source.Revision.Display, document.Revision.Display, StringComparison.OrdinalIgnoreCase)) continue;
                DocumentPreviewArtifact? preview = null;
                // 转图与发布解耦：发布时缺预览不再阻断正式版本生成，预览由后台转图任务补齐。
                if (document.Kind is DocumentKind.Assembly or DocumentKind.Part or DocumentKind.Drawing)
                    previews.TryGetValue(documentId, out preview);
                var revision = source.Revision.Release();
                FormalDrawingSource? formal = null;
                if (document.Kind == DocumentKind.Drawing
                    && (!formalDrawings.TryGetValue(documentId, out formal)
                        || formal.SourceVersionId != source.Id
                        || !string.Equals(formal.Revision, revision.Display, StringComparison.OrdinalIgnoreCase)))
                    throw new PdmConflictException($"工程图{document.DrawingNumber}的正式源图与审批版本不匹配，发布已停止。");
                if (document.Kind == DocumentKind.Drawing && preview is not null
                    && !string.Equals(preview.SourceSha256, formal!.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PdmConflictException($"工程图{document.DrawingNumber}的PDF不是从正式源图转换的，发布已停止。");
                var version = source with { Id = Guid.NewGuid(), Revision = revision, Status = DocumentVersionStatus.Released, StorageRelativePath = formal?.StorageRelativePath ?? source.StorageRelativePath, FileLength = formal?.FileLength ?? source.FileLength, Sha256 = formal?.Sha256 ?? source.Sha256, CreatedBy = actor, CreatedAt = DateTimeOffset.UtcNow, ChangeNote = $"审批发布{revision.Display}", SourceVersionId = source.Id, SourceDescription = $"由{source.Revision.Display}审批发布", ApprovalTaskId = approvalTaskId, ReleasePackageId = releasePackageId, Preview = preview };
                versions[version.Id] = version;
                documents[documentId] = ClearEditLock(document with { Revision = revision, State = DocumentLifecycleState.Released }, version.CreatedAt);
                released.Add(version);
            }
            var now = timeProvider.GetUtcNow();
            foreach (var documentId in ReleasePublishDocumentIds(package).Distinct())
            {
                if (documents.TryGetValue(documentId, out var document) && document.State == DocumentLifecycleState.InReview)
                    documents[documentId] = document with { State = DocumentLifecycleState.Released, UpdatedAt = now };
            }
            return Task.FromResult<IReadOnlyList<DocumentVersion>>(released);
        }
    }

    private static IEnumerable<Guid> EnumerateDocumentIds(DocumentReferenceNode node)
    {
        if (node.DocumentId.HasValue) yield return node.DocumentId.Value;
        foreach (var child in node.Children)
            foreach (var id in EnumerateDocumentIds(child)) yield return id;
    }

    public Task<ReleasePackage> CreateReleasePackageAsync(ReleasePackage package, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryAdd(package.Id, package))
                throw new PdmConflictException("发布包编号已经存在。 ");
            return Task.FromResult(package);
        }
    }

    public Task<ReleasePackage> UpdatePublishedDrawingDeliveryAsync(
        Guid releasePackageId, Guid documentId, DrawingDeliveryOverride delivery, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package)) throw new PdmNotFoundException("发布包不存在。");
            if (package.State != ReleasePackageState.Published) throw new PdmConflictException("只有已发布图纸可以调整发图信息。");
            var reused = package.VersionBindings?.Any(binding => binding.Publish && binding.DocumentId == documentId
                && versions.TryGetValue(binding.VersionId, out var version) && version.Status == DocumentVersionStatus.Released && version.Sha256 == binding.Sha256) == true;
            if ((!reused && !versions.Values.Any(version => version.ReleasePackageId == releasePackageId && version.DocumentId == documentId
                && version.Status == DocumentVersionStatus.Released))
                || !documents.TryGetValue(documentId, out var document) || document.Kind != DocumentKind.Drawing)
                throw new PdmNotFoundException("该图纸不在发布包中。");
            var overrides = new Dictionary<Guid, DrawingDeliveryOverride>(package.DrawingDeliveryOverrides)
            {
                [documentId] = delivery
            };
            var updated = package with { DrawingDeliveryOverrides = overrides };
            packages[releasePackageId] = updated;
            audits.Enqueue(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
                "production-drawing.delivery.update", nameof(DocumentVersion), documentId.ToString(),
                $"{package.Number}；{delivery.Priority}；需求日期{delivery.RequiredOn:yyyy-MM-dd}"));
            return Task.FromResult(updated);
        }
    }

    public Task<ReleasePackage> UpdateDraftReleasePackageAsync(ReleasePackage package, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(package.Id, out var current)) throw new PdmNotFoundException("发布包不存在。");
            if (current.State != ReleasePackageState.Draft) throw new PdmConflictException("只有草稿发布包可以编辑，请刷新后重试。");
            if (current.Scope == ReleaseScope.PlannedOutsidePurchase || package.SetSelection is not null)
            {
                if (current.RowVersion != package.RowVersion) throw new PdmConflictException("草稿已变化，请刷新后重试。");
                package = package with { RowVersion = current.RowVersion + 1 };
            }
            packages[package.Id] = package;
            return Task.FromResult(package);
        }
    }

    public Task DeleteDraftReleasePackageAsync(Guid releasePackageId, CancellationToken cancellationToken,
        IReadOnlyList<ReleaseDraftRestore>? restores = null)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package)) throw new PdmNotFoundException("发布包不存在。");
            if (package.State != ReleasePackageState.Draft) throw new PdmConflictException("只有草稿发布包可以删除，请刷新后重试。");
            foreach (var restore in restores ?? [])
            {
                var expected = restore.Expected;
                if (!bomVersions.TryGetValue(expected.Id, out var current) || current != expected)
                    throw new PdmConflictException("BOM工作版本已变化，请刷新后重试。");
                restore.Verify(package, bomItems.Where(row => row.ProjectId == package.ProjectId && row.Kind == expected.Kind));
            }
            foreach (var restore in restores ?? [])
                bomVersions[restore.Expected.Id] = restore.Expected with
                {
                    Items = restore.Items, ChangeNumber = null, ChangeReason = null, EffectiveSerialFrom = null,
                    EffectiveSerialTo = null, ValidationRequiredFields = [], UpdatedBy = restore.Actor, UpdatedAt = timeProvider.GetUtcNow()
                };
            packages.TryRemove(releasePackageId, out _);
            return Task.CompletedTask;
        }
    }

    public Task<ReleasePackage> UpdateReleasePackageBomVersionsAsync(Guid releasePackageId, BomVersion standard, BomVersion nonStandard, BomVersion electrical, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package)) throw new PdmNotFoundException("发布包不存在。");
            if (package.State is not (ReleasePackageState.Draft or ReleasePackageState.Rejected or ReleasePackageState.PublishFailed))
                throw new PdmConflictException("发布包状态已变化，不能更新BOM版本。");
            var updated = package with
            {
                StandardBomVersionId = standard.Id,
                NonStandardBomVersionId = nonStandard.Id,
                ElectricalBomVersionId = electrical.Id,
                StandardBomRevision = standard.Label,
                NonStandardBomRevision = nonStandard.Label,
                ElectricalBomRevision = electrical.Label,
                StandardBomSnapshot = standard.Items.ToArray(),
                NonStandardBomSnapshot = nonStandard.Items.ToArray(),
                MechanicalBomSnapshot = standard.Items.Concat(nonStandard.Items).ToArray(),
                ElectricalBomSnapshot = electrical.Items.ToArray()
            };
            packages[releasePackageId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<ReleasePackage> ApplyReleasePackageMaterialCodesAsync(Guid releasePackageId, IReadOnlyDictionary<Guid, string> materialCodes, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package)) throw new PdmNotFoundException("发布包不存在。");
            if (package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval or ReleasePackageState.Publishing)) throw new PdmConflictException("只有审批中或发布中的发布包可以回填非标件料号。");
            BomItem Apply(BomItem item) => BomMaterialCopyWrite.Apply(package, item, materialCodes);
            var updated = package with { NonStandardBomSnapshot = package.NonStandardBomSnapshot.Select(Apply).ToArray(), MechanicalBomSnapshot = package.MechanicalBomSnapshot.Select(Apply).ToArray() };
            packages[releasePackageId] = updated;
            if (package.NonStandardBomVersionId is Guid versionId && bomVersions.TryGetValue(versionId, out var version) && version.State == BomVersionState.InReview)
                bomVersions[versionId] = version with { Items = updated.NonStandardBomSnapshot, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() };
            return Task.FromResult(updated);
        }
    }

    private IEnumerable<Guid> ReleasePublishDocumentIds(ReleasePackage package) =>
        package.VersionBindings is null ? EnumerateDocumentIds(ReferenceTree(package.ProjectId))
            : package.VersionBindings.Where(item => item.Publish && item.RequiresPromotion).Select(item => item.DocumentId);

    public Task<ReleasePackage> SubmitReleasePackageAsync(Guid releasePackageId, string actor, CancellationToken cancellationToken,
        IReadOnlyList<ApprovalTask>? electricalTasks = null, ReleasePackage? expectedPackage = null)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package)) throw new PdmNotFoundException("发布包不存在。");
            if (package.State is not (ReleasePackageState.Draft or ReleasePackageState.Rejected or ReleasePackageState.PublishFailed))
                throw new PdmConflictException("只有草稿、已退回或发布失败的发布包可以提交。");
            if (package.Scope == ReleaseScope.PlannedOutsidePurchase)
            {
                if (expectedPackage is null || expectedPackage.RowVersion != package.RowVersion
                    || expectedPackage.ApprovalTasks.Count < 2 || !ReferenceEquals(package.SelectedBomItemIds, expectedPackage.SelectedBomItemIds))
                    throw new PdmConflictException("计划外购买草稿已变化，请刷新后重新提交。");
                package = expectedPackage;
            }
            ValidateReviewSelection(package, expectedPackage);
            var now = timeProvider.GetUtcNow();
            if (package.LocksDocuments)
            {
                var documentIds = ReleasePublishDocumentIds(package).Distinct().ToArray();
                foreach (var binding in package.VersionBindings?.Where(item => item.Publish && item.RequiresPromotion) ?? [])
                {
                    var latest = versions.Values.Where(item => item.DocumentId == binding.DocumentId).OrderByDescending(item => item.CreatedAt).FirstOrDefault();
                    if (latest?.Id != binding.VersionId || latest.Sha256 != binding.Sha256)
                        throw new PdmConflictException("发布绑定的图纸版本已变化，请刷新发布草稿后重试。");
                }
                var editing = documentIds.Select(id => documents.GetValueOrDefault(id)).FirstOrDefault(document => document?.CheckedOutBy is not null);
                if (editing is not null) throw new PdmConflictException($"图档{editing.DrawingNumber}正在由{editing.CheckedOutBy}编辑，不能提交审批。");
                foreach (var documentId in documentIds)
                {
                    if (documents.TryGetValue(documentId, out var document) && document.State != DocumentLifecycleState.Obsolete)
                        documents[documentId] = document with { State = DocumentLifecycleState.InReview, UpdatedAt = now };
                }
            }
            var resetTasks = (electricalTasks ?? package.ApprovalTasks).OrderBy(task => task.StepOrder).Select(task => task with
            {
                DecisionBy = null, Decision = null, Comment = null, DecidedAt = null,
                IsEmergencySubstitute = false, EmergencyReason = null,
                Participants = task.Participants is { } group ? group with { Signatures = [] } : null
            }).ToArray();
            if (package.Scope != ReleaseScope.LegacyCombined && resetTasks.Length > 0)
            {
                resetTasks[0] = resetTasks[0] with { DecisionBy = actor, Decision = ApprovalDecision.Approved, Comment = "提交人自检", DecidedAt = now };
                SkipSubmitterSteps(package, resetTasks, resetTasks[0].Id, now, actor);
            }
            var pendingCount = resetTasks.Count(task => task.Decision is null);
            var state = pendingCount <= 1 ? ReleasePackageState.Approval : ReleasePackageState.ProcessReview;
            var submitted = package with { State = state, ApprovalTasks = resetTasks, PublishedAt = null, PublishedPath = null, PublishError = null };
            ChangeReviewVersions(package, actor, submitting: true);
            packages[package.Id] = submitted;
            return Task.FromResult(submitted);
        }
    }

    private static void SkipSubmitterSteps(ReleasePackage package, ApprovalTask[] tasks, Guid completedId,
        DateTimeOffset at, string? submitting = null)
    {
        var skipped = ReleaseApprovalRouting.SkipsAfter(package with { ApprovalTasks = tasks }, completedId, submitting);
        if (skipped.Count == 0) return;
        for (var i = 0; i < tasks.Length; i++)
            if (skipped.Contains(tasks[i].Id))
                tasks[i] = tasks[i] with { Decision = ApprovalDecision.Approved, DecisionBy = null,
                    Comment = ApprovalTask.SubmitterSkipReason, DecidedAt = at };
    }

    public Task<ReleasePackage> WithdrawReleasePackageAsync(Guid releasePackageId, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package)) throw new PdmNotFoundException("发布包不存在。");
            if (package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval or ReleasePackageState.Rejected or ReleasePackageState.PublishFailed))
                throw new PdmConflictException("只有审批中、已退回或发布失败的发布包可以退回草稿。");
            if (package.State == ReleasePackageState.PublishFailed && versions.Values.Any(version =>
                    version.ReleasePackageId == package.Id && version.Status == DocumentVersionStatus.Released))
                throw new PdmConflictException("此发布包已生成正式图档，请先核对发布结果，不能退回草稿。");
            var now = timeProvider.GetUtcNow();
            if (package.LocksDocuments)
            {
                foreach (var documentId in ReleasePublishDocumentIds(package).Distinct())
                {
                    if (documents.TryGetValue(documentId, out var document) && document.State == DocumentLifecycleState.InReview)
                        documents[documentId] = document with { State = DocumentLifecycleState.Work, UpdatedAt = now };
                }
            }
            var tasks = package.ApprovalTasks.Select(task => task with
            {
                DecisionBy = null, Decision = null, Comment = null, DecidedAt = null,
                IsEmergencySubstitute = false, EmergencyReason = null,
                Participants = task.Participants is { } group ? group with { Signatures = [] } : null
            }).ToArray();
            var withdrawn = package with { State = ReleasePackageState.Draft, ApprovalTasks = tasks,
                PublishedAt = null, PublishedPath = null, PublishError = null, PreviewState = ReleasePreviewState.None,
                PreviewError = null, PreviewAttempts = 0, PreviewUpdatedAt = null };
            ChangeReviewVersions(package, actor, submitting: false);
            packages[releasePackageId] = withdrawn;
            return Task.FromResult(withdrawn);
        }
    }

    public Task<ReleasePackage> DecideApprovalAsync(Guid taskId, string actor, ApprovalDecision decision, string? comment, bool emergencySubstitute, string? emergencyReason, CancellationToken cancellationToken, string? businessNote = null)
    {
        lock (gate)
        {
            var package = packages.Values.FirstOrDefault(candidate => candidate.ApprovalTasks.Any(task => task.Id == taskId))
                ?? throw new PdmNotFoundException("审批任务不存在。 ");
            var task = package.ApprovalTasks.Single(item => item.Id == taskId);
            if (task.Decision is not null)
            {
                throw new PdmConflictException("审批任务已经处理。 ");
            }

            if (emergencySubstitute && task.Participants?.ElectricalApproval is not null)
                throw new UnauthorizedAccessException("电气互审流程不允许代批。");
            if (task.Participants is null && !emergencySubstitute && !string.Equals(task.Assignee, actor, StringComparison.OrdinalIgnoreCase))
            {
                throw new PdmRuleException("只能处理分配给自己的审批任务。 ");
            }

            var currentTask = package.ApprovalTasks.OrderBy(item => item.StepOrder).FirstOrDefault(item => item.Decision is null);
            if (currentTask?.Id != taskId || package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval))
            {
                throw new PdmConflictException("当前发布包尚未到达该审批节点。 ");
            }

            if (decision == ApprovalDecision.Approved) ReleaseDrawingReviewService.RequireComplete(package, task, actor);
            var signed = ApprovalNodeRules.Sign(task.Participants, actor, decision, comment, timeProvider.GetUtcNow(), emergencySubstitute, out var waiting, businessNote);
            if (waiting)
            {
                var pending = package with { ApprovalTasks = package.ApprovalTasks.Select(item => item.Id == taskId ? item with { Participants = signed } : item).ToArray() };
                packages[package.Id] = pending;
                return Task.FromResult(pending);
            }
            var updatedTask = task with
            {
                Participants = signed,
                Decision = decision,
                DecisionBy = actor,
                Comment = comment,
                DecidedAt = timeProvider.GetUtcNow(),
                IsEmergencySubstitute = emergencySubstitute,
                EmergencyReason = emergencyReason
            };
            var updatedTasks = package.ApprovalTasks.Select(item => item.Id == taskId ? updatedTask : item).ToArray();
            if (decision == ApprovalDecision.Approved)
                SkipSubmitterSteps(package, updatedTasks, taskId, updatedTask.DecidedAt!.Value);
            var remaining = updatedTasks.Count(item => item.Decision is null);
            var nextState = decision == ApprovalDecision.Rejected
                ? ReleasePackageState.Rejected
                : remaining == 0 ? ReleasePackageState.Publishing
                : remaining == 1 ? ReleasePackageState.Approval
                : ReleasePackageState.ProcessReview;
            var updated = package with { ApprovalTasks = updatedTasks, State = nextState };
            packages[package.Id] = updated;
            if (nextState == ReleasePackageState.Rejected)
            {
                ChangeReviewVersions(package, actor, submitting: false);
                var now = timeProvider.GetUtcNow();
                if (package.LocksDocuments)
                {
                    foreach (var documentId in ReleasePublishDocumentIds(package).Distinct())
                    {
                        if (documents.TryGetValue(documentId, out var document) && document.State == DocumentLifecycleState.InReview)
                            documents[documentId] = document with { State = DocumentLifecycleState.Work, UpdatedAt = now };
                    }
                }
            }
            return Task.FromResult(updated);
        }
    }

    public Task<ReleasePackage> TransferApprovalAsync(Guid taskId, string expectedAssignee, string targetUsername, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var package = packages.Values.FirstOrDefault(candidate => candidate.ApprovalTasks.Any(task => task.Id == taskId))
                ?? throw new PdmNotFoundException("审批任务不存在。 ");
            var task = package.ApprovalTasks.Single(item => item.Id == taskId);
            var currentTask = package.ApprovalTasks.OrderBy(item => item.StepOrder).FirstOrDefault(item => item.Decision is null);
            if (task.Decision is not null || currentTask?.Id != taskId || package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval))
                throw new PdmConflictException("当前发布包尚未到达该审批节点。 ");
            if (task.Participants?.ElectricalApproval is not null) throw new PdmRuleException("电气互审流程不允许转交。");
            if (!string.Equals(task.Assignee, expectedAssignee, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException("审批任务已转交给其他用户，请刷新后重试。 ");

            var updated = package with
            {
                ApprovalTasks = package.ApprovalTasks.Select(item => item.Id == taskId
                    ? item with { Assignee = targetUsername, Participants = item.Participants is { } group ? group with { Members = [targetUsername] } : null }
                    : item).ToArray()
            };
            packages[package.Id] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<PdmDocument> ObsoleteDocumentAsync(Guid documentId, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            if (document.CheckedOutBy is not null) throw new PdmConflictException("图档正在编辑，不能作废。");
            if (document.State == DocumentLifecycleState.InReview) throw new PdmConflictException("图档正在审批，不能作废。");
            if (document.State == DocumentLifecycleState.Obsolete) return Task.FromResult(document);
            var obsolete = document with { State = DocumentLifecycleState.Obsolete, UpdatedAt = timeProvider.GetUtcNow() };
            documents[documentId] = obsolete;
            return Task.FromResult(obsolete);
        }
    }

    /// <summary>记录发布包的转图状态：转图是发布之后的独立事项，失败不影响发布结果。</summary>
    public Task<ReleasePackage> MarkReleasePreviewStateAsync(Guid releasePackageId, string state, string? error, int attempts, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package)) throw new PdmNotFoundException("发布包不存在。");
            var updated = package with { PreviewState = state, PreviewError = error, PreviewAttempts = attempts, PreviewUpdatedAt = updatedAt };
            packages[releasePackageId] = updated;
            return Task.FromResult(updated);
        }
    }

    /// <summary>列出需要继续转图的已发布包（待处理，或失败但未超过重试上限）。</summary>
    public Task<IReadOnlyList<Guid>> ListPublishingReleasePackageIdsAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>(packages.Values
            .Where(package => package.State == ReleasePackageState.Publishing && (!ReleasePreviewPolicy.RequiresConversion(package) || package.PreviewState != ReleasePreviewState.Failed))
            .OrderBy(package => package.CreatedAt)
            .Take(limit)
            .Select(package => package.Id)
            .ToArray());

    /// <summary>列出需要继续转图的已发布包（待处理，或失败但未超过重试上限）。</summary>
    public Task<int> RecoverInterruptedPublishesAsync(string reason, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var stuck = packages.Values.Where(package => package.State == ReleasePackageState.Publishing).ToArray();
            foreach (var package in stuck)
                packages[package.Id] = package with { State = ReleasePackageState.PublishFailed, PublishError = reason };
            return Task.FromResult(stuck.Length);
        }
    }

    /// <summary>服务重启/崩溃后恢复：把停留在"转换中"的转图任务重新排队。</summary>
    public Task<int> RecoverInterruptedPreviewRunsAsync(string reason, DateTimeOffset startedBefore, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stuck = packages.Values
                .Where(package => (package.State is ReleasePackageState.Published or ReleasePackageState.PublishFailed)
                    && package.PreviewState == ReleasePreviewState.Running
                    && (package.PreviewUpdatedAt is null || package.PreviewUpdatedAt < startedBefore))
                .ToArray();
            foreach (var package in stuck)
                packages[package.Id] = package.State == ReleasePackageState.PublishFailed
                    ? CloseFailedPublicationPreview(package)
                    : package with { PreviewState = ReleasePreviewState.Pending, PreviewError = reason, PreviewUpdatedAt = timeProvider.GetUtcNow() };
            return Task.FromResult(stuck.Length);
        }
    }

    /// <summary>列出最近发布的发布包（服务重启后用于补登记发布成品归档）。</summary>
    public Task<IReadOnlyList<Guid>> ListRecentPublishedReleasePackageIdsAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>(packages.Values
            .Where(package => package.State == ReleasePackageState.Published && !string.IsNullOrWhiteSpace(package.PublishedPath))
            .OrderByDescending(package => package.PublishedAt ?? package.CreatedAt)
            .Take(limit)
            .Select(package => package.Id)
            .ToArray());

    /// <summary>列出需要继续转图的已发布包（待处理，或失败但未超过重试上限）。</summary>
    public Task<IReadOnlyList<ReleasePackage>> ListReleasePackagesAwaitingPreviewAsync(int maxAttempts, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ReleasePackage>>(packages.Values
            .Where(package => package.State == ReleasePackageState.Published
                && ReleasePreviewPolicy.RequiresConversion(package)
                && (ReleasePreviewPolicy.NeedsInitialBackfill(package)
                    || package.PreviewState is ReleasePreviewState.Pending or ReleasePreviewState.WaitingForServer or ReleasePreviewState.Failed)
                && !(package.PreviewState == ReleasePreviewState.Failed && package.PreviewError?.StartsWith(PartialPreviewConversionException.ItemErrorPrefix, StringComparison.Ordinal) == true)
                && package.PreviewAttempts < maxAttempts)
            .OrderBy(package => package.PreviewUpdatedAt ?? DateTimeOffset.MinValue)
            .ThenBy(package => package.CreatedAt)
            .Take(limit)
            .ToArray());

    /// <summary>把转图结果补挂到发布包对应的正式版本（发布时缺预览的正式版本后补 STEP/PDF）。</summary>
    public Task AttachWorkVersionPreviewAsync(Guid documentId, Guid versionId, DocumentPreviewArtifact preview, CancellationToken ct)
    {
        lock (gate)
        {
            if (!versions.TryGetValue(versionId, out var version) || version.DocumentId != documentId
                || version.Status != DocumentVersionStatus.Work || version.Sha256 != preview.SourceSha256)
                throw new PdmConflictException("工作预览与存档源版本不一致，未修改图档或正式预览。");
            versions[versionId] = version with { Preview = preview };
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DocumentVersion>> AttachReleasePreviewArtifactsAsync(Guid releasePackageId, IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var updated = new List<DocumentVersion>();
            var deliveryPackage = packages[releasePackageId];
            var modelArtifacts = new Dictionary<Guid, DocumentPreviewArtifact>(deliveryPackage.ModelDeliveryArtifacts);
            var pdfArtifacts = new Dictionary<Guid, DocumentPreviewArtifact>(deliveryPackage.PdfDeliveryArtifacts);
            MaterialCopyDelivery.AttachVariants(deliveryPackage, previews, pdfArtifacts);
            foreach (var binding in deliveryPackage.VersionBindings?.Where(item => !item.Publish) ?? [])
            {
                if (!previews.TryGetValue(binding.DocumentId, out var artifact)) continue;
                var document = documents.GetValueOrDefault(binding.DocumentId);
                var source = versions.GetValueOrDefault(binding.VersionId);
                var format = ReleasePreviewService.FrozenDeliveryFormat(deliveryPackage, binding, document?.Kind);
                if (source is null || source.DocumentId != binding.DocumentId || source.Sha256 != binding.Sha256
                    || artifact.Format != format || !string.Equals(artifact.SourceSha256, binding.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PdmConflictException("交付件格式或来源与发布包冻结版本不一致，未挂接。");
                (format == DocumentPreviewFormat.Pdf ? pdfArtifacts : modelArtifacts)[binding.DocumentId] = artifact;
                updated.Add(source with { Preview = artifact });
            }
            packages[releasePackageId] = deliveryPackage with { ModelDeliveryArtifacts = modelArtifacts, PdfDeliveryArtifacts = pdfArtifacts };
            var reusedIds = packages.GetValueOrDefault(releasePackageId)?.VersionBindings?.Where(item => item.Publish && !item.RequiresPromotion).Select(item => item.VersionId).ToHashSet() ?? [];
            foreach (var version in versions.Values.Where(item => item.Status == DocumentVersionStatus.Released && (item.ReleasePackageId == releasePackageId || reusedIds.Contains(item.Id))).ToArray())
            {
                if (!previews.TryGetValue(version.DocumentId, out var preview)) continue;
                if (reusedIds.Contains(version.Id) && !string.Equals(preview.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PdmConflictException("复用图纸的转图来源与固定正式版本不一致。");
                if (preview.Format == DocumentPreviewFormat.Pdf && version.SourceVersionId.HasValue
                    && versions.TryGetValue(version.SourceVersionId.Value, out var original)
                    && !string.Equals(original.StorageRelativePath, version.StorageRelativePath, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(preview.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PdmConflictException($"工程图{version.DocumentId}的PDF来源不是该正式源图。");
                var saved = version with { Preview = preview };
                if (!(reusedIds.Contains(version.Id) && preview.Format == DocumentPreviewFormat.Pdf
                    && packages[releasePackageId].PdfTitleBlockSnapshot is { Enabled: true })) versions[version.Id] = saved;
                updated.Add(saved);
            }
            if (packages[releasePackageId].PdfTitleBlockSnapshot is { Enabled: true })
            {
                var package = packages[releasePackageId];
                var artifacts = new Dictionary<Guid, DocumentPreviewArtifact>(package.PdfDeliveryArtifacts);
                foreach (var version in updated.Where(v => v.Preview?.Format == DocumentPreviewFormat.Pdf)) artifacts[version.DocumentId] = version.Preview!;
                packages[releasePackageId] = package with { PdfDeliveryArtifacts = artifacts };
            }
            return Task.FromResult<IReadOnlyList<DocumentVersion>>(updated);
        }
    }

    public Task MarkPublishedAsync(Guid releasePackageId, string publishedPath, DateTimeOffset publishedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package))
            {
                throw new PdmNotFoundException("发布包不存在。 ");
            }

            if (package.Scope is not (ReleaseScope.ElectricalDrawing or ReleaseScope.PlannedOutsidePurchase)) SyncPublishedWearParts(package);
            packages[releasePackageId] = package with
            {
                State = ReleasePackageState.Published,
                PublishedPath = publishedPath,
                PublishedAt = publishedAt,
                EnablesHistoricalBomSync = true
            };
            foreach (var versionId in PdmWorkflowService.ReviewVersions(package).Keys)
                if (bomVersions.TryGetValue(versionId, out var version) && version.State == BomVersionState.InReview)
                    bomVersions[versionId] = version with { State = BomVersionState.Released, UpdatedAt = publishedAt, ReleasedAt = publishedAt };
            return Task.CompletedTask;
        }
    }

    public Task QueueElectricalDrawingReleaseRetryAsync(Guid packageId, long rowVersion, CancellationToken ct)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(packageId, out var package) || package.Scope != ReleaseScope.ElectricalDrawing
                || package.RowVersion != rowVersion || package.State != ReleasePackageState.PublishFailed
                || package.ApprovalTasks.Count != 2 || package.ApprovalTasks.Any(task => task.Decision != ApprovalDecision.Approved))
                throw new PdmConflictException("发布包状态已变化，请刷新后重试。");
            packages[packageId] = package with { State = ReleasePackageState.Publishing, PublishError = null, RowVersion = rowVersion + 1 };
            return Task.CompletedTask;
        }
    }

    public Task<ManufacturingBomBaseline> MarkPublishedWithBomBaselineAsync(ReleasePackage package, string publishedPath, DateTimeOffset publishedAt, string actor, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(package.Id, out var current) || current.State != ReleasePackageState.Publishing)
                throw new PdmConflictException("发布包状态已变化，不能生成制造BOM基线。");
            if (!current.StandardBomVersionId.HasValue || !current.NonStandardBomVersionId.HasValue || !current.ElectricalBomVersionId.HasValue)
                throw new PdmConflictException("发布包没有绑定三套独立BOM版本。");
            var versionIds = new[] { current.StandardBomVersionId.Value, current.NonStandardBomVersionId.Value, current.ElectricalBomVersionId.Value };
            foreach (var id in PdmWorkflowService.ReviewVersions(current).Keys)
                if (bomVersions.TryGetValue(id, out var version) && version.State == BomVersionState.InReview)
                    bomVersions[id] = version with { State = BomVersionState.Released, UpdatedBy = actor, UpdatedAt = publishedAt, ReleasedAt = publishedAt };
            var owned = BomReleaseLock.From(current);
            foreach (var latest in bomVersions.Values.Where(v => v.ProjectId == current.ProjectId && v.State == BomVersionState.Released)
                .GroupBy(v => v.Kind).Select(group => group.MaxBy(v => v.VersionNumber)!))
            {
                if (owned.Covers(latest.Kind)) continue;
                if (latest.Kind == BomKind.Standard) versionIds[0] = latest.Id;
                if (latest.Kind == BomKind.NonStandard) versionIds[1] = latest.Id;
                if (latest.Kind == BomKind.Electrical) versionIds[2] = latest.Id;
            }
            var sequence = manufacturingBomBaselines.Values.Where(item => item.ProjectId == current.ProjectId).Select(item => item.Sequence).DefaultIfEmpty().Max() + 1;
            if (!projects.TryGetValue(current.ProjectId, out var project)) throw new PdmNotFoundException("项目不存在。");
            var baseline = new ManufacturingBomBaseline(Guid.NewGuid(), current.ProjectId, sequence, $"BL-{ProjectNumberPolicy.BusinessCode(project)}-{sequence:D3}", versionIds[0], versionIds[1], versionIds[2],
                current.ChangeNumber ?? current.Number, current.ChangeReason ?? "兼容既有发布流程创建的设变", current.EffectiveSerialFrom ?? "未指定", current.EffectiveSerialTo,
                current.Id, actor, publishedAt);
            SyncPublishedWearParts(current);
            manufacturingBomBaselines[baseline.Id] = baseline;
            packages[current.Id] = current with { State = ReleasePackageState.Published, PublishedPath = publishedPath,
                PublishedAt = publishedAt, PublishError = null, EnablesHistoricalBomSync = true };
            return Task.FromResult(baseline);
        }
    }

    public Task<ReleasePackage> ResumeFailedReleasePreviewAsync(ReleasePackage approved, DateTimeOffset queuedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(approved.Id, out var current) || !ReferenceEquals(current, approved) || !current.CanResumePreviewRetry)
                throw new PdmConflictException("发布包状态已变化，请刷新后重试。");
            if (packages.Values.Any(other => other.Id != approved.Id && other.ProjectId == approved.ProjectId
                && ReleasePreviewPolicy.ConflictsWithFailedRetry(approved, other.Scope, other.State, other.RootDocumentId, other.PublishedAt)))
                throw new PdmConflictException("同一BOM发布范围有其他在途发布包或更新的正式发布，请核对后再试。");
            ValidateReviewSelection(current, approved);
            var updated = current with { State = ReleasePackageState.Publishing, PublishError = null,
                PreviewState = ReleasePreviewState.Pending, PreviewError = null, PreviewAttempts = 0, PreviewUpdatedAt = queuedAt };
            packages[current.Id] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task MarkPublishFailedAsync(Guid releasePackageId, string error, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package))
            {
                throw new PdmNotFoundException("发布包不存在。 ");
            }

            packages[releasePackageId] = CloseFailedPublicationPreview(package with { State = ReleasePackageState.PublishFailed, PublishError = error });
            return Task.CompletedTask;
        }
    }

    private ReleasePackage CloseFailedPublicationPreview(ReleasePackage package) =>
        package.PreviewState is ReleasePreviewState.Pending or ReleasePreviewState.WaitingForServer or ReleasePreviewState.Running
            ? package with { PreviewState = ReleasePreviewState.Failed,
                PreviewError = "本次发布已失败，后台转图已停止。请查看实际失败环节。", PreviewUpdatedAt = timeProvider.GetUtcNow() }
            : package;

    public Task<UserAccount?> FindUserAsync(string username, CancellationToken cancellationToken)
    {
        var user = users.Values.FirstOrDefault(item => string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(user);
    }

    public Task<UserProfile?> FindUserProfileAsync(string username, CancellationToken cancellationToken)
    {
        if (userProfiles.TryGetValue(username, out var profile)) return Task.FromResult<UserProfile?>(profile);
        var user = users.Values.FirstOrDefault(item => string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<UserProfile?>(user is null ? null : CreateDefaultProfile(user));
    }

    public Task<UserProfile> UpdateUserProfileAsync(string username, string? nickname, string gender, string? landline, string? mobilePhone, string? email, string? theme, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var user = users.Values.FirstOrDefault(item => string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase))
                ?? throw new PdmNotFoundException("用户不存在。");
            var existingTheme = userProfiles.TryGetValue(user.Username, out var previous) ? previous.Theme : null;
            var profile = new UserProfile(user.Username, user.DisplayName, nickname, gender, landline, mobilePhone, email, theme ?? existingTheme ?? "g");
            userProfiles[user.Username] = profile;
            return Task.FromResult(profile);
        }
    }

    public Task<UserAccount> UpdateUserPasswordAsync(UserAccount account, string passwordHash, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!users.TryGetValue(account.Id, out var user) || !user.IsActive || user.TokenVersion != account.TokenVersion)
                throw new PdmConflictException("账号状态已变化，请重新登录后修改密码。");
            var updated = user with { PasswordHash = passwordHash, NextLoginPasswordChangeRequired = false, TokenVersion = user.TokenVersion + 1 };
            users[user.Id] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<bool> CompleteInitialPasswordChangeAsync(Guid userId, long expectedTokenVersion, string passwordHash, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!users.TryGetValue(userId, out var user) || !user.IsActive || !user.RequiresPasswordChangeAtSignIn || user.TokenVersion != expectedTokenVersion)
                return Task.FromResult(false);
            users[userId] = user with { PasswordHash = passwordHash, InitialPasswordChangeRequired = false, NextLoginPasswordChangeRequired = false, TokenVersion = user.TokenVersion + 1 };
            return Task.FromResult(true);
        }
    }

    public async Task<UserAccount> ResetManagedPasswordAsync(string username, string passwordHash, ManagedUserEditActor actor, CancellationToken cancellationToken)
    {
        await GetAuthorizationSettingsAsync(cancellationToken);
        lock (gate)
        {
            var accounts = users.Values.ToArray();
            var target = ManagedAccountAccess.FindTarget(accounts, username);
            new ManagedAccountAccess(authorizationSettings!, accounts, actor.Username, actor.CompanyId)
                .RequirePasswordReset(target);
            return WriteResetPassword(target, passwordHash);
        }
    }

    private UserAccount WriteResetPassword(UserAccount target, string passwordHash)
    {
        var updated = target with { PasswordHash = passwordHash, TokenVersion = target.TokenVersion + 1 };
        users[target.Id] = updated;
        return updated;
    }

    public Task CreatePasswordResetRequestAsync(UserAccount user, DateTimeOffset requestedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!users.ContainsKey(user.Id)) throw new PdmNotFoundException("用户不存在。");
            var existing = passwordResetTasks.Values.FirstOrDefault(item => string.Equals(item.Username, user.Username, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                passwordResetTasks[existing.Id] = existing with { RequestedAt = requestedAt };
                return Task.CompletedTask;
            }
            var task = new PasswordResetTask(Guid.NewGuid(), user.Username, user.DisplayName, requestedAt);
            passwordResetTasks[task.Id] = task;
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<PasswordResetTask>> ListPasswordResetTasksAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PasswordResetTask>>(passwordResetTasks.Values.OrderBy(item => item.RequestedAt).ToArray());

    public Task CompletePasswordResetTaskAsync(Guid taskId, string passwordHash, string actor, DateTimeOffset completedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!passwordResetTasks.TryRemove(taskId, out var task)) throw new PdmNotFoundException("密码重置申请不存在或已处理。");
            WriteResetPassword(ManagedAccountAccess.FindTarget(users.Values.ToArray(), task.Username), passwordHash);
            return Task.CompletedTask;
        }
    }

    public Task<int> CountUsersAsync(CancellationToken cancellationToken) => Task.FromResult(users.Count);

    public Task CreateUserAsync(UserAccount user, CancellationToken cancellationToken)
    {
        InsertUser(user);
        return Task.CompletedTask;
    }

    public async Task CreateManagedAccountAsync(UserAccount user, ManagedUserEditActor actor, CancellationToken cancellationToken)
    {
        await GetAuthorizationSettingsAsync(cancellationToken);
        lock (gate)
        {
            new ManagedAccountAccess(authorizationSettings!, users.Values.ToArray(), actor.Username, actor.CompanyId).RequireSave(null, user, actor.Scope);
            if (actor.Scope is not null) ValidateManagedCompanies(actor.Scope);
            InsertUser(user);
            if (actor.Scope is not null) StoreUserCompanyScope(user.Username, actor.Scope);
        }
    }

    private void InsertUser(UserAccount user)
    {
        if (user.CompanyId is null)
        {
            Guid? defaultCompanyId = null;
            foreach (var project in projects.Values)
            {
                if (project.OrganizationId is Guid organizationId && organizations.TryGetValue(organizationId, out var organization) && organization.IsActive)
                {
                    defaultCompanyId = organizationId;
                    break;
                }
            }
            if (!defaultCompanyId.HasValue || defaultCompanyId == Guid.Empty) defaultCompanyId = SeedOrganizations().First(item => item.IsActive).Id;
            user = user with { CompanyId = defaultCompanyId == Guid.Empty ? null : defaultCompanyId };
        }
        lock (gate)
        {
            if (users.Values.Any(item => string.Equals(item.Username, user.Username, StringComparison.OrdinalIgnoreCase)) || !users.TryAdd(user.Id, user))
                throw new PdmConflictException("用户名已经存在。 ");
        }

    }

    public async Task<UserAccount> UpdateUserAsync(string username, string displayName, UserRole role, string roleCode, IReadOnlyList<string> roleCodes, bool isActive, CancellationToken cancellationToken, ManagedUserEditActor? editActor = null)
    {
        if (editActor is not null) await GetAuthorizationSettingsAsync(cancellationToken);
        lock (gate)
        {
            var user = users.Values.FirstOrDefault(item => string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase))
                ?? throw new PdmNotFoundException("用户不存在。");
            var writeScope = false;
            if (editActor is not null)
                writeScope = UserAccountAdministration.RequireEdit(authorizationSettings!, users.Values.ToArray(), editActor, username, role, roleCode,
                    roleCodes, isActive, userCompanyAccess.GetValueOrDefault(user.Id));
            if (writeScope && editActor?.Scope is not null) ValidateManagedCompanies(editActor.Scope);
            var normalizedRoles = roleCodes.Prepend(roleCode).Where(code => !string.IsNullOrWhiteSpace(code)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var updated = user with { DisplayName = displayName, Role = role, RoleCode = roleCode, RoleCodes = normalizedRoles, IsActive = isActive, TokenVersion = user.TokenVersion + 1 };
            users[user.Id] = updated;
            if (writeScope && editActor?.Scope is not null) StoreUserCompanyScope(username, editActor.Scope);
            return users[user.Id];
        }
    }

    private static UserProfile CreateDefaultProfile(UserAccount user) => new(user.Username, user.DisplayName, null, "unspecified", null, null, null);

    public Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        audits.Enqueue(entry);
        return Task.CompletedTask;
    }

    public Task<bool> MatchesProjectManagerNoteAsync(Guid noteId, Guid projectId, string actor, string content, CancellationToken ct) =>
        Task.FromResult(audits.Any(entry => entry.Id == noteId && entry.Action == "project.manager-note"
            && entry.EntityType == nameof(Project) && entry.EntityId == projectId.ToString()
            && string.Equals(entry.Actor, actor, StringComparison.OrdinalIgnoreCase) && entry.Detail == content));

    public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(string actor, UserRole role, int take, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AuditEntry>>(audits.Where(entry => HasUserPermission(actor, role, PermissionCodes.AuditView) || string.Equals(entry.Actor, actor, StringComparison.OrdinalIgnoreCase)).OrderByDescending(entry => entry.OccurredAt).Take(Math.Clamp(take, 1, 500)).ToArray());

    public Task<IReadOnlyList<AuditEntry>> ListStandardStructureReferenceAuditsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AuditEntry>>(audits.Where(entry => entry.Action == "standard-structure.reference" && entry.EntityType == "StandardStructure").ToArray());

    public Task<IReadOnlyList<AuditEntry>> ListProjectAuditAsync(Guid projectId, int take, CancellationToken cancellationToken) =>
        ReadProjectAuditAsync(projectId, take, includePlanRecords: false);

    public Task<IReadOnlyList<AuditEntry>> ListProjectRecordAuditAsync(Guid projectId, int take, CancellationToken ct) =>
        ReadProjectAuditAsync(projectId, take, includePlanRecords: true);

    private Task<IReadOnlyList<AuditEntry>> ReadProjectAuditAsync(Guid projectId, int take, bool includePlanRecords)
    {
        var documentIds = documents.Values.Where(item => item.ProjectId == projectId).Select(item => item.Id).ToHashSet();
        var versionIds = versions.Values.Where(item => documentIds.Contains(item.DocumentId)).Select(item => item.Id).ToHashSet();
        var packageIds = packages.Values.Where(item => item.ProjectId == projectId).Select(item => item.Id).ToHashSet();
        var taskIds = packages.Values.Where(item => item.ProjectId == projectId).SelectMany(item => item.ApprovalTasks).Select(item => item.Id).ToHashSet();
        var projectIdText = projectId.ToString();
        var entries = audits.Where(entry =>
                (entry.EntityType == nameof(Project) && entry.EntityId == projectIdText)
                || (entry.EntityType == nameof(BomItem) && entry.EntityId == projectIdText)
                || (entry.EntityType == nameof(PdmDocument) && Guid.TryParse(entry.EntityId, out var documentId) && documentIds.Contains(documentId))
                || (entry.EntityType == nameof(DocumentVersion) && Guid.TryParse(entry.EntityId, out var versionOrDocumentId) && (versionIds.Contains(versionOrDocumentId) || documentIds.Contains(versionOrDocumentId)))
                || (entry.EntityType == nameof(ReleasePackage) && Guid.TryParse(entry.EntityId, out var packageId) && packageIds.Contains(packageId))
                || (entry.EntityType == nameof(ApprovalTask) && Guid.TryParse(entry.EntityId, out var taskId) && taskIds.Contains(taskId))
                || includePlanRecords && entry.ProjectScopeId == projectId &&
                    (entry.EntityType == nameof(ProjectPlan) && entry.Action == "project-plan.bom-release"
                     || entry.EntityType == nameof(ProjectPlanTask) && entry.Action == "project-plan.progress" && entry.Detail.EndsWith("；100%", StringComparison.Ordinal)))
            .OrderByDescending(entry => entry.OccurredAt)
            .Take(Math.Clamp(take, 1, 500))
            .ToArray();
        return Task.FromResult<IReadOnlyList<AuditEntry>>(entries);
    }

    private void EnsureProjectFolderTree(Guid projectId, IReadOnlyList<Project>? newProjects = null)
    {
        var project = projects.GetValueOrDefault(projectId) ?? newProjects?.FirstOrDefault(item => item.Id == projectId)
            ?? throw new PdmNotFoundException("项目不存在。");
        var rootId = project.RootProjectId ?? project.Id;
        var root = rootId == project.Id ? project : projects.GetValueOrDefault(rootId) ?? throw new PdmNotFoundException("主项目不存在。");
        var targets = projects.Values.Where(item => item.Id == root.Id || item.RootProjectId == root.Id)
            .Concat(newProjects ?? []).OrderBy(item => item.Code).ToArray();
        var actualIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var rootFolder = UpsertFolder(root.Id, null, root.Id, "root", "root", root.Code, ProjectFolderPurpose.Root, 0, true, true);
        actualIds["root"] = rootFolder.Id;

        var pending = folderTemplate.Values.Where(item => item.Purpose != ProjectFolderPurpose.ProjectContainer).ToList();
        while (pending.Count > 0)
        {
            var ready = pending.Where(item => item.ParentKey is null || actualIds.ContainsKey(item.ParentKey)).ToArray();
            if (ready.Length == 0) throw new PdmRuleException("目录模板存在无效的父子关系。");
            foreach (var node in ready)
            {
                var parentId = node.ParentKey is null ? rootFolder.Id : actualIds[node.ParentKey];
                actualIds[node.FolderKey] = UpsertFolder(root.Id, parentId, null, node.FolderKey, node.FolderKey, node.Name,
                    node.Purpose, node.SortOrder, node.IsSystem, node.InheritPermissions).Id;
                pending.Remove(node);
            }
        }

        foreach (var templateKey in new[] { "mechanical.project", "electrical.project" })
        {
            var node = folderTemplate[templateKey];
            var parentId = actualIds[node.ParentKey!];
            foreach (var target in targets)
            {
                var name = target.Id == root.Id ? $"{root.Code}-0" : target.Code;
                UpsertFolder(root.Id, parentId, target.Id, $"{templateKey}:{target.Id:N}", templateKey, name,
                    ProjectFolderPurpose.ProjectContainer, 10 + (target.ChildSequence ?? 0), true, node.InheritPermissions);
            }
        }

        foreach (var document in documents.Values.Where(item => item.FolderId is null && targets.Any(target => target.Id == item.ProjectId)).ToArray())
            documents[document.Id] = document with { FolderId = ResolveDocumentFolder(document.ProjectId, null).Id };
    }

    private ProjectFolder UpsertFolder(Guid rootProjectId, Guid? parentId, Guid? targetProjectId, string folderKey, string templateKey,
        string name, ProjectFolderPurpose purpose, int sortOrder, bool isSystem, bool inheritPermissions)
    {
        var existing = projectFolders.Values.FirstOrDefault(item => item.RootProjectId == rootProjectId && string.Equals(item.FolderKey, folderKey, StringComparison.OrdinalIgnoreCase));
        var folder = existing is null
            ? new ProjectFolder(Guid.NewGuid(), rootProjectId, parentId, targetProjectId, folderKey, templateKey, name, purpose, sortOrder, isSystem, inheritPermissions)
            : existing with { ParentFolderId = parentId, TargetProjectId = targetProjectId, TemplateKey = templateKey, Name = name, Purpose = purpose, SortOrder = sortOrder, IsSystem = isSystem, InheritPermissions = inheritPermissions };
        projectFolders[folder.Id] = folder;
        return folder;
    }

    private ProjectFolder ResolveDocumentFolder(Guid projectId, Guid? requestedFolderId)
    {
        var folder = requestedFolderId is null
            ? projectFolders.Values.FirstOrDefault(item => item.TargetProjectId == projectId && item.TemplateKey == "mechanical.project")
            : projectFolders.GetValueOrDefault(requestedFolderId.Value);
        if (folder is null || folder.TargetProjectId != projectId || folder.Purpose != ProjectFolderPurpose.ProjectContainer)
            throw new PdmRuleException("图档只能登记到机械图纸或电气图纸下当前项目对应的目录。");
        return folder;
    }

    private FolderAccess ResolveFolderAccess(ProjectFolder folder, IReadOnlyList<ProjectFolder> folders, string actor, UserRole role)
    {
        var settings = GetAuthorizationSettingsAsync(default).GetAwaiter().GetResult();
        var context = AuthorizationPolicy.CreateContextAsync(this, folder.TargetProjectId ?? folder.RootProjectId, actor, default).GetAwaiter().GetResult();
        var defaultAccess = context is null ? FolderAccess.None : AuthorizationPolicy.FolderDefaults(settings, context with { FolderTemplate = folder.TemplateKey });
        if (defaultAccess == FolderAccess.All) return defaultAccess;
        var roleCodes = users.Values.FirstOrDefault(item => string.Equals(item.Username, actor, StringComparison.OrdinalIgnoreCase))?.EffectiveRoleCodes ?? [role.ToString()];
        ProjectFolder? current = folder;
        while (current is not null)
        {
            var rules = current.Permissions.Where(item =>
                item.PrincipalType == FolderPrincipalType.User && string.Equals(item.PrincipalKey, actor, StringComparison.OrdinalIgnoreCase)
                || item.PrincipalType == FolderPrincipalType.Role && roleCodes.Contains(item.PrincipalKey, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (rules.Length == 0 && folderTemplate.TryGetValue(current.TemplateKey, out var template))
                rules = template.Permissions.Where(item =>
                    item.PrincipalType == FolderPrincipalType.User && string.Equals(item.PrincipalKey, actor, StringComparison.OrdinalIgnoreCase)
                    || item.PrincipalType == FolderPrincipalType.Role && roleCodes.Contains(item.PrincipalKey, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (rules.Length > 0) return rules.Aggregate(FolderAccess.None, (value, item) => value | item.Access);

            if (!current.InheritPermissions || current.ParentFolderId is null) break;
            current = folders.FirstOrDefault(item => item.Id == current.ParentFolderId.Value);
        }
        return defaultAccess;
    }

    private static IReadOnlyList<FolderPermissionRule> NormalizeFolderPermissions(IEnumerable<SaveFolderPermissionCommand> permissions)
    {
        var normalized = permissions.Select(item => item with { PrincipalKey = item.PrincipalKey.Trim() }).ToArray();
        if (normalized.Any(item => string.IsNullOrWhiteSpace(item.PrincipalKey))) throw new PdmRuleException("权限主体不能为空。");
        if (normalized.GroupBy(item => $"{item.PrincipalType}:{item.PrincipalKey}", StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new PdmRuleException("同一目录不能重复配置相同权限主体。");
        return normalized.Select(item => new FolderPermissionRule(Guid.NewGuid(), item.PrincipalType, item.PrincipalKey, item.Access)).ToArray();
    }

    private static Dictionary<string, ProjectFolderTemplateNode> CreateDefaultFolderTemplate()
    {
        ProjectFolderTemplateNode Node(string key, string? parent, string name, ProjectFolderPurpose purpose, int order) => new(key, parent, name, purpose, order, true, true);
        return new[]
        {
            Node("mechanical", null, "机械图纸", ProjectFolderPurpose.MechanicalRoot, 10),
            Node("electrical", null, "电气图纸", ProjectFolderPurpose.ElectricalRoot, 20),
            Node("purchase", null, "采购清单", ProjectFolderPurpose.Standard, 30),
            Node("production", null, "生产资料", ProjectFolderPurpose.Standard, 40),
            Node("project-files", null, "项目文件", ProjectFolderPurpose.Standard, 50),
            Node("presales", null, "售前资料", ProjectFolderPurpose.Standard, 60),
            Node("customer-files", null, "客户资料", ProjectFolderPurpose.Standard, 70),
            Node("acceptance", null, "验收资料", ProjectFolderPurpose.Standard, 80),
            Node("acceptance.validation-plan", "acceptance", "验证计划", ProjectFolderPurpose.Standard, 10),
            Node("acceptance.quality-acceptance", "acceptance", "质量验收", ProjectFolderPurpose.Standard, 20),
            Node("media", null, "照片视频", ProjectFolderPurpose.Standard, 90),
            Node("minutes", null, "会议纪要", ProjectFolderPurpose.Standard, 100),
            Node("mechanical.project", "mechanical", "项目目录（自动生成）", ProjectFolderPurpose.ProjectContainer, 10),
            Node("mechanical.air-sequence", "mechanical", "气路时序", ProjectFolderPurpose.Standard, 100),
            Node("mechanical.other", "mechanical", "其他图纸", ProjectFolderPurpose.Standard, 120),
            Node("mechanical.release", "mechanical", "机械发布", ProjectFolderPurpose.Release, 130),
            Node("electrical.project", "electrical", "项目目录（自动生成）", ProjectFolderPurpose.ProjectContainer, 10),
            Node("electrical.release", "electrical", "电气发布", ProjectFolderPurpose.Release, 130)
        }.ToDictionary(item => item.FolderKey, StringComparer.OrdinalIgnoreCase);
    }

    private Project ApplyCapabilities(Project project, string actor, UserRole role)
    {
        var familyId = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
        var familyIds = projects.Values.Where(item => item.Id == familyId || (item.RootProjectId ?? item.ParentProjectId) == familyId).Select(item => item.Id).ToHashSet();
        var liveDocuments = documents.Values.Where(item => familyIds.Contains(item.ProjectId) && item.DeletedAt is null && item.PurgedAt is null)
            .Select(item => new ProjectReferenceDocumentCounts.Document(item.Id, item.ProjectId, item.FileName, item.Kind)).ToArray();
        var (documentCount, modelDocumentCount, drawingDocumentCount) = ProjectReferenceDocumentCounts.Count(
            referenceSnapshots.GetValueOrDefault(project.Id)?.Root, project.Id, liveDocuments, documentRelations.Values.ToArray());
        var releasePackages = packages.Values.Where(item => item.ProjectId == project.Id).ToArray();
        project = project with {
            HasReleaseAttention = releasePackages.Any(item => item.State == ReleasePackageState.PublishFailed
                || (item.State is ReleasePackageState.Published or ReleasePackageState.Publishing) && ReleasePreviewPolicy.RequiresConversion(item)
                && (item.PreviewState is ReleasePreviewState.Pending or ReleasePreviewState.WaitingForServer or ReleasePreviewState.Running or ReleasePreviewState.Failed)),
            LatestPublishedAt = releasePackages.Where(item => item.State == ReleasePackageState.Published).Select(item => item.PublishedAt).Max(),
            LatestPurchasedBomPublishedAt = releasePackages.Where(item => item.State == ReleasePackageState.Published
                && item.Scope is ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement or ReleaseScope.StandardLongLead
                    or ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement or ReleaseScope.ElectricalLongLead).Select(item => item.PublishedAt).Max()
        };
        var businessStatus = BuildBusinessStatus(project.Id);
        var rootDocumentCheckedOutBy = RootDocumentCheckedOutBy(project.Id);
        var user = users.Values.FirstOrDefault(u => u.Username.Equals(actor, StringComparison.OrdinalIgnoreCase));
        if (user is null) return project with { CanReadContent = false, EffectiveProjectPermissions = [] };
        var settings = GetAuthorizationSettingsAsync(default).GetAwaiter().GetResult();
        var root = projects.GetValueOrDefault(project.RootProjectId ?? project.ParentProjectId ?? project.Id) ?? project;
        project = project with { DocumentCount = documentCount, ModelDocumentCount = modelDocumentCount, DrawingDocumentCount = drawingDocumentCount, BusinessStatus = businessStatus, RootDocumentCheckedOutBy = rootDocumentCheckedOutBy };
        return AuthorizationPolicy.ApplyCapabilities(settings, new(user, project, root, GetOrganizationDirectoryAsync(default).Result, FindProjectContactInformationAsync(root.Id, default).GetAwaiter().GetResult(), Ancestors: AuthorizationPolicy.ProjectAncestors(project, projects.Values)));
    }

    private string BuildBusinessStatus(Guid projectId)
    {
        var statuses = new List<string>();
        if (!string.IsNullOrWhiteSpace(RootDocumentCheckedOutBy(projectId))) statuses.Add("编辑中");
        var projectPackages = packages.Values.Where(item => item.ProjectId == projectId).ToArray();
        if (projectPackages.Any(item => item.State == ReleasePackageState.Draft)) statuses.Add("待提交");
        if (projectPackages.Any(item => item.State is ReleasePackageState.ProcessReview or ReleasePackageState.Approval)) statuses.Add("待审批");
        if (projectPackages.Any(item => item.State == ReleasePackageState.Rejected)) statuses.Add("审批退回");
        if (projectPackages.Any(item => item.State == ReleasePackageState.Publishing)) statuses.Add("发布中");
        if (projectPackages.Any(item => item.State == ReleasePackageState.PublishFailed)) statuses.Add("发布失败");
        return statuses.Count == 0 ? "正常" : string.Join("、", statuses);
    }

    /// <summary>发布包引用树上的全部图档（含不参与转图的标准件/外购件）：转图时作为参考文件一起送转图电脑。</summary>
    public Task<IReadOnlyList<ReleasePreviewSource>> ListReleaseReferenceSourcesAsync(Guid releasePackageId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!packages.TryGetValue(releasePackageId, out var package)) return Task.FromResult<IReadOnlyList<ReleasePreviewSource>>([]);
            if (package.VersionBindings is not null) return ReleaseBoundSourceReader.ReadAsync(this, package, false, cancellationToken);
            var sources = new List<ReleasePreviewSource>();
            foreach (var documentId in ReleasePublishDocumentIds(package).Distinct())
            {
                if (!documents.TryGetValue(documentId, out var document)
                    || document.Kind is not (DocumentKind.Assembly or DocumentKind.Part or DocumentKind.Drawing)) continue;
                var source = versions.Values
                    .Where(version => version.DocumentId == documentId
                        && (package.State == ReleasePackageState.Published
                            ? version.ReleasePackageId == releasePackageId || version.CreatedAt <= package.CreatedAt
                            : version.Status == DocumentVersionStatus.Work))
                    .OrderByDescending(version => version.ReleasePackageId == releasePackageId)
                    .ThenByDescending(version => version.CreatedAt)
                    .FirstOrDefault();
                if (source is null) continue;
                source.PropertySnapshot.TryGetValue("SourceFileSha256", out var sourceSha256);
                sources.Add(new ReleasePreviewSource(
                    document.Id,
                    source.Id,
                    document.DrawingNumber,
                    document.FileName,
                    document.Kind,
                    source.StorageRelativePath,
                    source.FileLength,
                    source.Sha256,
                    string.IsNullOrWhiteSpace(sourceSha256) ? source.Sha256 : sourceSha256));
            }
            return Task.FromResult<IReadOnlyList<ReleasePreviewSource>>(sources);
        }
    }

    /// <summary>收集非标件BOM物料及关联图纸；实际转图仅选零件和2D工程图。</summary>
    private static HashSet<Guid> NonStandardModels(ReleasePackage package) =>
        package.NonStandardBomSnapshot
            .Where(item => item.SourceDocumentId.HasValue)
            .Select(item => item.SourceDocumentId!.Value)
            .ToHashSet();

    private HashSet<Guid> PreviewScope(DocumentReferenceNode root, HashSet<Guid> nonStandardModels)
    {
        var scope = new HashSet<Guid>();
        var matchedModels = new HashSet<Guid>();
        bool Visit(DocumentReferenceNode node)
        {
            if (node.Role == ReferenceRole.ExternalFileDependency) return false;
            var isTarget = node.DocumentId is Guid own && nonStandardModels.Contains(own);
            if (isTarget && node.DocumentId is Guid target) matchedModels.Add(target);
            foreach (var child in node.Children) isTarget |= Visit(child);
            if (isTarget && node.DocumentId is Guid id) scope.Add(id);
            return isTarget;
        }
        Visit(root);
        if (scope.Count == 0) return scope;
        foreach (var relation in documentRelations.Values.Where(item => matchedModels.Contains(item.ModelDocumentId)))
            scope.Add(relation.DrawingDocumentId);
        return scope;
    }

    private DocumentReferenceNode ReferenceTree(Guid projectId) =>
        referenceSnapshots.TryGetValue(projectId, out var snapshot)
            ? snapshot.Root
            : throw new PdmNotFoundException("项目尚无已存档的引用树快照。");

    private string? RootDocumentCheckedOutBy(Guid projectId) =>
        referenceSnapshots.TryGetValue(projectId, out var snapshot) && documents.TryGetValue(snapshot.RootDocumentId, out var rootDocument)
            ? rootDocument.CheckedOutBy
            : null;

    private Guid CurrentSession(Guid documentId)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var document)) throw new PdmNotFoundException("图档不存在。");
            return document.CheckoutSessionId ?? throw new PdmConflictException("当前编辑权限没有有效会话，请重新获取权限。");
        }
    }

    private static void EnsureSessionOwner(PdmDocument document, string actor, Guid sessionId, string action)
    {
        if (!string.Equals(document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase) || document.CheckoutSessionId != sessionId)
            throw new PdmConflictException($"编辑会话已经失效，不能{action}。请另存本地修改或重新获取权限。");
    }

    private static PdmDocument ClearEditLock(PdmDocument document, DateTimeOffset now) => document with
    {
        CheckedOutBy = null,
        CheckedOutAt = null,
        CheckoutSessionId = null,
        CheckoutMachine = null,
        CheckoutLastHeartbeatAt = null,
        CheckoutLeaseExpiresAt = null,
        CheckoutReleaseRequestedBy = null,
        CheckoutReleaseRequestedAt = null,
        CheckoutReleaseRequestReason = null,
        UpdatedAt = now
    };

    private bool HasUserPermission(string actor, UserRole role, string permissionCode) => HasUserPermissionAsync(actor, role, permissionCode, default).GetAwaiter().GetResult();

    private IReadOnlySet<string> PermissionsFor(string roleCode, UserRole fallbackRole) => fallbackRole == UserRole.Administrator
        ? RolePermissionCatalog.Defaults[UserRole.Administrator]
        : FunctionPermissionCatalog.Effective(rolePermissions.GetValueOrDefault(roleCode, RolePermissionCatalog.Defaults[fallbackRole]));

    private bool IsUnitWithin(Guid unitId, Guid ancestorId)
    {
        var current = organizationUnits.GetValueOrDefault(unitId);
        while (current is not null && current.IsActive)
        {
            if (current.Id == ancestorId) return true;
            current = current.ParentUnitId is Guid parentId ? organizationUnits.GetValueOrDefault(parentId) : null;
        }
        return false;
    }

    private RolePermissionDirectory BuildRolePermissionDirectory() => new(
        RolePermissionCatalog.Permissions,
        roleDefinitions.Values.OrderByDescending(definition => definition.IsSystem).ThenBy(definition => definition.Name).Select(definition => new RolePermissionSettings(
            definition.RoleCode,
            definition.Name,
            definition.Description,
            definition.BaseRole,
            definition.IsSystem,
            definition.IsSystemAdministrator,
            PermissionsFor(definition.RoleCode, definition.BaseRole).Order().ToArray(),
            users.Values.Count(item => item.HasRole(definition.RoleCode)))).ToArray());
}
