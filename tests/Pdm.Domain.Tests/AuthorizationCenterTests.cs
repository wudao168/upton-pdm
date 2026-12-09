using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class AuthorizationCenterTests
{
    private static readonly Guid Company = Guid.NewGuid();
    private static UserAccount User(string role = "custom-designer") => new(Guid.NewGuid(), "worker", "测试人员", "unused", UserRole.Engineer, true, RoleCode: role, CompanyId: Company);
    private static Project Project(Guid? parent = null) => new(Guid.NewGuid(), "TEST", "权限验证", "owner", "vault", "release", true) { OrganizationId = Company, ParentProjectId = parent, RootProjectId = parent };
    private static readonly OrganizationDirectory Directory = new([], [], [], [], []);
    private static AuthorizationTemplate Template(string key, params string[] actions) => new(key, key, "", actions.Select(a => new AuthorizationGrant(a, ["company"])).ToArray());
    private static AuthorizationSettings Settings(params AuthorizationTemplate[] templates) => new(1, templates, [], ProjectPermissionPositions.BuiltIn, DateTimeOffset.UtcNow);

    [Fact]
    public async Task OrganizationDeleteDefaultsToTheBuiltInAdministratorAndKeepsRevocation()
    {
        const string permission = PermissionCodes.OrganizationDelete;
        const string manage = PermissionCodes.OrganizationSettingsManage;
        var definition = Assert.Single(RolePermissionCatalog.Permissions, item => item.Code == permission);
        Assert.Equal("删除组织部门", definition.Name);
        Assert.Equal("company", definition.Scope);
        Assert.Equal("delete", definition.Action);
        Assert.True(definition.Sensitive);
        Assert.Equal(new[] { manage }, definition.Dependencies);
        Assert.Equal(new[]
        {
            new FunctionRoute("GET", "/api/organization-units/{unitId}/deletion-readiness"),
            new FunctionRoute("DELETE", "/api/organization-units/{unitId}")
        }, definition.Routes);
        Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(permission));

        var administrator = Template("administrator", manage) with { RoleCode = "Administrator" };
        var platformAdministrator = Template("platform", manage) with { RoleCode = "platform_admin" };
        var customRole = Template("custom", manage) with { Name = "系统管理员", RoleCode = "custom" };
        var existing = Settings(administrator, platformAdministrator, customRole) with { GalleryPinDefaultsApplied = true };
        var upgraded = AuthorizationMigration.EnableOrganizationDeleteDefaults(existing);
        Assert.True(upgraded.OrganizationDeleteDefaultsApplied);
        Assert.True(upgraded.GalleryPinDefaultsApplied);
        Assert.Same(platformAdministrator, upgraded.Templates[1]);
        Assert.Same(customRole, upgraded.Templates[2]);
        var grant = Assert.Single(upgraded.Templates[0].Grants, item => item.Permission == permission);
        Assert.Equal(new[] { "company" }, grant.Scopes);
        Assert.Equal(administrator.Grants, upgraded.Templates[0].Grants.Where(item => item.Permission != permission));

        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var initialized = await repository.GetAuthorizationSettingsAsync(default);
        Assert.Equal("Administrator", Assert.Single(initialized.Templates,
            role => role.Grants.Any(item => item.Permission == permission)).RoleCode);
        var saved = await repository.SaveAuthorizationSettingsAsync(initialized with
        {
            OrganizationDeleteDefaultsApplied = false,
            Templates = initialized.Templates.Select(role => role with
            {
                Grants = role.Grants.Where(item => item.Permission != permission).ToArray()
            }).ToArray()
        }, initialized.Revision, default);
        var persisted = JsonSerializer.Deserialize<AuthorizationSettings>(JsonSerializer.Serialize(saved))!;
        Assert.True(persisted.OrganizationDeleteDefaultsApplied);
        Assert.Same(persisted, AuthorizationMigration.EnableOrganizationDeleteDefaults(persisted));
        Assert.DoesNotContain(persisted.Templates.SelectMany(role => role.Grants), item => item.Permission == permission);
    }

    [Fact]
    public void OrganizationDeleteRequiresManageAndUsesTheConfiguredCompanyAssignment()
    {
        const string permission = PermissionCodes.OrganizationDelete;
        const string manage = PermissionCodes.OrganizationSettingsManage;
        var user = User();
        var access = Template("organization-cleanup", permission);
        var settings = Settings(access) with
        {
            Assignments = [new(Guid.NewGuid(), user.Username, access.Key, Company, "company")]
        };
        Assert.False(AuthorizationPolicy.GlobalAllows(settings, user, Company, permission));

        var both = access with { Grants = [..access.Grants, new(manage, ["company"])] };
        var granted = settings with { Templates = [both] };
        Assert.True(AuthorizationPolicy.GlobalAllows(granted, user, Company, permission));
        Assert.True(AuthorizationPolicy.GlobalAllows(granted, user, Company, manage));
        Assert.False(AuthorizationPolicy.GlobalAllows(granted, user, Guid.NewGuid(), permission));

        var revoked = settings with { Templates = [access with { Grants = [new(manage, ["company"])] }] };
        Assert.False(AuthorizationPolicy.GlobalAllows(revoked, user, Company, permission));
        Assert.True(AuthorizationPolicy.GlobalAllows(revoked, user, Company, manage));
    }

    [Fact]
    public async Task GalleryPinIsRegisteredAndDefaultGrantIsLimitedToAdministratorOnce()
    {
        const string permission = PermissionCodes.ProjectGalleryPin;
        var definition = Assert.Single(RolePermissionCatalog.Permissions, item => item.Code == permission);
        Assert.Equal("置顶图库媒体", definition.Name);
        Assert.Equal("project", definition.Scope);
        Assert.Equal("edit", definition.Action);
        Assert.True(definition.Sensitive);
        Assert.Equal(new[] { ProjectCenterPermissions.GalleryView }, definition.Dependencies);
        Assert.Equal(new[]
        {
            new FunctionRoute("POST", "/api/projects/{projectId}/gallery/pin"),
            new FunctionRoute("POST", "/api/projects/{projectId}/gallery/unpin")
        }, definition.Routes);
        Assert.DoesNotContain(permission, RolePermissionCatalog.InitialPermissions("Engineer", UserRole.Engineer));
        Assert.DoesNotContain(permission, ProjectCenterPermissions.AssemblyReadOnly());

        var administrator = Template("administrator", ProjectCenterPermissions.GalleryView, ProjectCenterPermissions.Write) with { RoleCode = "Administrator" };
        var engineer = Template("engineer", ProjectCenterPermissions.GalleryView, ProjectCenterPermissions.Write) with { RoleCode = "Engineer" };
        var existing = Settings(administrator, engineer) with { GalleryViewDefaultsApplied = true };
        var upgraded = AuthorizationMigration.EnableGalleryPinDefaults(existing);
        Assert.True(upgraded.GalleryPinDefaultsApplied);
        Assert.True(upgraded.GalleryViewDefaultsApplied);
        Assert.Same(engineer, upgraded.Templates[1]);
        var grant = Assert.Single(upgraded.Templates[0].Grants, item => item.Permission == permission);
        Assert.Equal(new[] { "company" }, grant.Scopes);
        Assert.Equal(administrator.Grants, upgraded.Templates[0].Grants.Where(item => item.Permission != permission));

        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var initialized = await repository.GetAuthorizationSettingsAsync(default);
        Assert.Equal(new[] { "Administrator", "SalesAssistant", "TechnicalAssistant" },
            initialized.Templates.Where(role => role.Grants.Any(item => item.Permission == permission))
                .Select(role => role.RoleCode).Order().ToArray());
        var saved = await repository.SaveAuthorizationSettingsAsync(initialized with
        {
            GalleryPinDefaultsApplied = false,
            GalleryAssistantDefaultsApplied = false,
            Templates = initialized.Templates.Select(role => role with
            {
                Grants = role.Grants.Where(item => item.Permission != permission).ToArray()
            }).ToArray()
        }, initialized.Revision, default);
        var persisted = JsonSerializer.Deserialize<AuthorizationSettings>(JsonSerializer.Serialize(saved))!;
        Assert.True(persisted.GalleryPinDefaultsApplied);
        Assert.True(persisted.GalleryAssistantDefaultsApplied);
        Assert.DoesNotContain(AuthorizationMigration.EnableGalleryAssistantDefaults(AuthorizationMigration.EnableGalleryPinDefaults(persisted))
            .Templates.SelectMany(role => role.Grants),
            item => item.Permission == permission);
    }

    [Fact]
    public void GalleryAssistantDefaultsKeepExistingScopesAndOtherRoleGrants()
    {
        var projectView = Template("sales", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView);
        var existingPin = new AuthorizationGrant(PermissionCodes.ProjectGalleryPin, ["sales-contact"]);
        var sales = projectView with { RoleCode = "SalesAssistant", Grants = [.. projectView.Grants, existingPin] };
        var technical = projectView with { Key = "technical", RoleCode = "TechnicalAssistant" };
        var engineer = projectView with { Key = "engineer", RoleCode = "Engineer" };
        var previous = Settings(sales, technical, engineer) with { GalleryPinDefaultsApplied = true };
        var upgraded = AuthorizationMigration.EnableGalleryAssistantDefaults(previous);

        Assert.True(upgraded.GalleryAssistantDefaultsApplied);
        Assert.Same(engineer, upgraded.Templates[2]);
        Assert.Equal(existingPin, upgraded.Templates[0].Grants.Single(grant => grant.Permission == PermissionCodes.ProjectGalleryPin));
        Assert.All(upgraded.Templates.Take(2), role =>
            Assert.Contains(role.Grants, grant => grant.Permission == ProjectCenterPermissions.GalleryView));
        Assert.Contains(upgraded.Templates[1].Grants, grant => grant.Permission == PermissionCodes.ProjectGalleryPin);
        Assert.DoesNotContain(upgraded.Templates.SelectMany(role => role.Grants), grant => grant.Permission == ProjectCenterPermissions.Write);
        Assert.Same(upgraded, AuthorizationMigration.EnableGalleryAssistantDefaults(upgraded));
    }

    [Fact]
    public void GalleryPinRequiresViewWithoutGrantingWriteOrFileRecycle()
    {
        const string permission = PermissionCodes.ProjectGalleryPin;
        var user = User();
        var project = Project();
        var access = Template("pin", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.GalleryView, permission);
        var settings = Settings(access) with
        {
            Assignments = [new(Guid.NewGuid(), user.Username, access.Key, Company, "project", project.Id)]
        };
        var context = new AuthorizationPolicy.Context(user, project, project, Directory);
        var withoutGallery = access with { Grants = access.Grants.Where(item => item.Permission != ProjectCenterPermissions.GalleryView).ToArray() };
        Assert.False(AuthorizationPolicy.Decide(settings with { Templates = [withoutGallery] }, context, permission).Allowed);

        Assert.True(AuthorizationPolicy.Decide(settings, context, permission).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, context, ProjectCenterPermissions.Write).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, context, "project.file.recycle").Allowed);
        var unrelated = Project();
        Assert.False(AuthorizationPolicy.Decide(settings, context with { Project = unrelated, Root = unrelated }, permission).Allowed);
        var otherCompany = project with { OrganizationId = Guid.NewGuid() };
        Assert.False(AuthorizationPolicy.Decide(settings, context with { Project = otherCompany, Root = otherCompany }, permission).Allowed);
    }

    [Fact]
    public async Task GalleryViewHasDefaultRolesAndKeepsRevocation()
    {
        const string permission = ProjectCenterPermissions.GalleryView;
        var definition = Assert.Single(RolePermissionCatalog.Permissions, item => item.Code == permission);
        Assert.Equal("查看图库页签", definition.Name);
        Assert.Equal("project", definition.Scope);
        Assert.Equal(new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView }, definition.Dependencies);
        Assert.Contains(ProjectCenterPermissions.Tabs, tab => tab.Key == ProjectCenterPermissions.GalleryKey);
        var legacy = new HashSet<string> { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView };
        ProjectCenterPermissions.ExpandLegacy(legacy);
        Assert.Contains(ProjectCenterPermissions.Tab("procurement"), legacy);
        Assert.DoesNotContain(permission, legacy);
        Assert.Contains(ProjectCenterPermissions.Tab("procurement"), ProjectCenterPermissions.AssemblyReadOnly());
        Assert.DoesNotContain(permission, ProjectCenterPermissions.AssemblyReadOnly());

        var administrator = Template("administrator", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView) with { RoleCode = "Administrator" };
        var other = Template("engineer", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView) with { RoleCode = "Engineer" };
        var existing = Settings(administrator, other);
        var migrated = AuthorizationMigration.EnableGalleryViewDefaults(existing);
        Assert.True(migrated.GalleryViewDefaultsApplied);
        Assert.Same(other, migrated.Templates[1]);
        var grant = Assert.Single(migrated.Templates[0].Grants, item => item.Permission == permission);
        Assert.Equal(new[] { "company" }, grant.Scopes);
        Assert.Equal(administrator.Grants, migrated.Templates[0].Grants.Where(item => item.Permission != permission));

        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var initialized = await repository.GetAuthorizationSettingsAsync(default);
        Assert.Equal(new[] { "Administrator", "SalesAssistant", "TechnicalAssistant" },
            initialized.Templates.Where(role => role.Grants.Any(item => item.Permission == permission))
                .Select(role => role.RoleCode).Order().ToArray());
        var revoked = await repository.SaveAuthorizationSettingsAsync(initialized with
        {
            GalleryViewDefaultsApplied = false,
            Templates = initialized.Templates.Select(role => role with
            {
                Grants = role.Grants.Where(item => item.Permission != permission).ToArray()
            }).ToArray()
        }, initialized.Revision, default);
        var persisted = JsonSerializer.Deserialize<AuthorizationSettings>(JsonSerializer.Serialize(revoked))!;
        Assert.True(persisted.GalleryViewDefaultsApplied);
        Assert.DoesNotContain(AuthorizationMigration.EnableGalleryAssistantDefaults(AuthorizationMigration.EnableGalleryViewDefaults(persisted))
            .Templates.SelectMany(role => role.Grants),
            item => item.Permission == permission);
    }

    [Fact]
    public void GalleryAssignmentRequiresProjectContentAndCannotCrossResourceOrCompany()
    {
        const string permission = ProjectCenterPermissions.GalleryView;
        var user = User();
        var project = Project();
        var galleryOnly = Template("gallery", PermissionCodes.ProjectView, permission);
        var settings = Settings(galleryOnly) with
        {
            Assignments = [new(Guid.NewGuid(), user.Username, galleryOnly.Key, Company, "project", project.Id)]
        };
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, project, project, Directory), permission).Allowed);
        settings = settings with { Templates = [Template(galleryOnly.Key, PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, permission)] };
        Assert.True(AuthorizationPolicy.Decide(settings, new(user, project, project, Directory), permission).Allowed);
        var unrelated = Project();
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, unrelated, unrelated, Directory), permission).Allowed);
        var otherCompany = project with { OrganizationId = Guid.NewGuid() };
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, otherCompany, otherCompany, Directory), permission).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, project, project, Directory), ProjectCenterPermissions.Download).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, project, project, Directory), ProjectCenterPermissions.Write).Allowed);
    }

    [Fact]
    public void CustomTemplateGrantsProjectOperationWithoutSecondPositionCheckbox()
    {
        var user = User(); var project = Project();
        var template = Template("design", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, "bom.mechanical.row.view", "bom.mechanical.row.update");
        var settings = Settings(template) with { Assignments = [new(Guid.NewGuid(), user.Username, template.Key, Company, "project", project.Id)] };
        Assert.True(AuthorizationPolicy.Decide(settings, new(user, project, project, Directory), "bom.mechanical.row.update").Allowed);
    }

    [Fact]
    public void ProjectManagerGrantDoesNotLeakIntoAnotherProjectsReadOnlyAssignment()
    {
        var user = User(); var a = Project(); var b = Project();
        var edit = Template("edit", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, "bom.mechanical.row.view", "bom.mechanical.row.update");
        var read = Template("read", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, "bom.mechanical.row.view");
        var settings = Settings(edit, read) with { Assignments = [new(Guid.NewGuid(), user.Username, edit.Key, Company, "project", a.Id), new(Guid.NewGuid(), user.Username, read.Key, Company, "project", b.Id)] };
        Assert.True(AuthorizationPolicy.Decide(settings, new(user, a, a, Directory), "bom.mechanical.row.update").Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, b, b, Directory), "bom.mechanical.row.update").Allowed);
        Assert.True(AuthorizationPolicy.Decide(settings, new(user, b, b, Directory), "bom.mechanical.row.view").Allowed);
    }

    [Fact]
    public void RoleProjectScopesUseDirectAssignmentsAndKeepRoleMatchesIndependent()
    {
        var user = User();
        var root = Project() with { PrimaryProjectManager = user.Username };
        var child = Project() with
        {
            ParentProjectId = root.Id, RootProjectId = root.Id, PrimaryProjectManager = user.Username,
            DirectStaffing = DirectProjectStaffing.Empty, Designers = [user.Username],
        };
        var sibling = child with { Id = Guid.NewGuid(), Designers = [] };
        var manager = Template("manager", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView) with
        {
            ProjectPositionKeys = [AuthorizationRoleProjectScope.ProjectManager],
        };
        var designer = Template("designer", PermissionCodes.ProjectView) with
        {
            ProjectPositionKeys = [AuthorizationRoleProjectScope.Designer],
        };
        manager = manager with { Grants = [..manager.Grants,
            new(PermissionCodes.ProjectBudgetView, [AuthorizationRoleProjectScope.MainAndChildren]),
            new(ProjectCenterPermissions.Tab("budget"), [AuthorizationRoleProjectScope.DirectProjects])] };
        designer = designer with { Grants = [..designer.Grants,
            new(AuthorizationActions.FinancialBudgetRead, [AuthorizationRoleProjectScope.DirectProjects])] };
        var settings = Settings(manager, designer) with
        {
            Assignments = [new(Guid.NewGuid(), user.Username, manager.Key, Company, "company"),
                new(Guid.NewGuid(), user.Username, designer.Key, Company, "subtree", root.Id)],
        };
        bool Allowed(Project project, string permission) => AuthorizationPolicy.Decide(settings, new(user, project, root, Directory), permission).Allowed;
        Assert.True(Allowed(root, ProjectCenterPermissions.Tab("budget")));
        Assert.False(Allowed(child, ProjectCenterPermissions.Tab("budget")));
        Assert.True(Allowed(child with { DirectStaffing = new(user.Username, [], []) }, ProjectCenterPermissions.Tab("budget")));
        Assert.True(Allowed(child, PermissionCodes.ProjectBudgetView));
        Assert.True(Allowed(child, AuthorizationActions.FinancialBudgetRead));
        Assert.False(Allowed(sibling, AuthorizationActions.FinancialBudgetRead));

        settings = settings with { Assignments = [settings.Assignments[0]] };
        Assert.False(Allowed(child, AuthorizationActions.FinancialBudgetRead));
        Assert.False(Allowed(child with { OrganizationId = Guid.NewGuid() }, PermissionCodes.ProjectBudgetView));
    }

    [Fact]
    public void AdministratorAndDeveloperDoNotBypassRevocation()
    {
        var project = Project();
        foreach (var role in new[] { "Administrator", "developer" })
        {
            var user = User(role) with { Role = UserRole.Administrator };
            Assert.False(AuthorizationPolicy.Decide(Settings(), new(user, project, project, Directory), PermissionCodes.DocumentRecycle).Allowed);
            Assert.False(AuthorizationPolicy.GlobalAllows(Settings(), user, Company, PermissionCodes.RoleSettingsEdit));
        }
    }

    [Fact]
    public void DisabledTemplateAndUserLoseAccessAndSourcesExplainRemainingGrant()
    {
        var project = Project(); var user = User();
        var first = Template("first", PermissionCodes.ProjectView) with { RoleCode = user.EffectiveRoleCode, IsActive = false };
        var second = Template("second", PermissionCodes.ProjectView) with { RoleCode = user.EffectiveRoleCode };
        var settings = Settings(first, second);
        var allowed = AuthorizationPolicy.Decide(settings, new(user, project, project, Directory), PermissionCodes.ProjectView);
        Assert.True(allowed.Allowed); Assert.Single(allowed.Sources); Assert.Contains("second", allowed.Sources[0]);
        Assert.False(AuthorizationPolicy.Decide(settings, new(user with { IsActive = false }, project, project, Directory), PermissionCodes.ProjectView).Allowed);
    }

    [Fact]
    public void SubtreeGrantCannotCrossCompanyOrReachSiblingOutsideItsRoot()
    {
        var user = User(); var root = Project(); var child = Project(root.Id); var other = Project();
        var template = Template("read", PermissionCodes.ProjectView);
        var settings = Settings(template) with { Assignments = [new(Guid.NewGuid(), user.Username, template.Key, Company, "subtree", root.Id)] };
        Assert.True(AuthorizationPolicy.Decide(settings, new(user, child, root, Directory), PermissionCodes.ProjectView).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, other, other, Directory), PermissionCodes.ProjectView).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, child with { OrganizationId = Guid.NewGuid() }, root, Directory), PermissionCodes.ProjectView).Allowed);
    }

    [Fact]
    public void MissingDependencyCannotBeBorrowedFromDifferentProject()
    {
        var user = User(); var a = Project(); var b = Project();
        var write = Template("write", "bom.mechanical.row.update");
        var read = Template("read", PermissionCodes.ProjectContentView, "bom.mechanical.row.view", PermissionCodes.ProjectView);
        var settings = Settings(write, read) with { Assignments = [new(Guid.NewGuid(), user.Username, write.Key, Company, "project", a.Id), new(Guid.NewGuid(), user.Username, read.Key, Company, "project", b.Id)] };
        var decision = AuthorizationPolicy.Decide(settings, new(user, a, a, Directory), "bom.mechanical.row.update");
        Assert.False(decision.Allowed); Assert.Contains("前置", decision.Reason);
    }

    [Fact]
    public async Task SavingConfigurationUsesRevisionAndDoesNotReapplyDefaultGrants()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var original = await repository.GetAuthorizationSettingsAsync(default);
        var removed = original with { Templates = original.Templates.Select(t => t with { Grants = t.Grants.Where(g => g.Permission != PermissionCodes.DocumentRecycle).ToArray() }).ToArray() };
        var saved = await repository.SaveAuthorizationSettingsAsync(removed, original.Revision, default);
        Assert.Equal(original.Revision + 1, saved.Revision);
        Assert.DoesNotContain((await repository.GetAuthorizationSettingsAsync(default)).Templates.SelectMany(t => t.Grants), g => g.Permission == PermissionCodes.DocumentRecycle);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.SaveAuthorizationSettingsAsync(original, original.Revision, default));
    }

    [Fact]
    public async Task MigrationCreatesOnlyRegisteredGrantsAndSeparatesProjectTemplates()
    {
        var repo = new InMemoryPdmRepository(TimeProvider.System);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        foreach (var grant in settings.Templates.SelectMany(t => t.Grants))
            Assert.Contains(RolePermissionCatalog.Permissions, p => p.Code == grant.Permission && !p.Hidden);
        var reader = Assert.Single(settings.Templates, t => t.Key == "project-reader");
        Assert.True(reader.ProjectAssignable);
        Assert.All(reader.Grants.Where(g => g.Permission != PermissionCodes.DingTalkSelfBind), g => Assert.Equal("project", RolePermissionCatalog.Permissions.Single(p => p.Code == g.Permission).Scope));
        Assert.DoesNotContain(reader.Grants, g => g.Permission == ProjectCenterPermissions.Download);
    }

    [Fact]
    public async Task AdministratorBusinessInboxFollowsVisibleConfiguration()
    {
        var repo = new InMemoryPdmRepository(TimeProvider.System);
        var user = User("Administrator") with { Username = "configured-admin", Role = UserRole.Administrator };
        await repo.CreateUserAsync(user, default);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        Assert.False(await NotificationRecipientPolicy.CanReceiveAsync(repo, user.Username, default));
        var receive = Template("notifications", AuthorizationActions.BusinessNotifications);
        await repo.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Append(receive).ToArray(), Assignments = [new(Guid.NewGuid(), user.Username, receive.Key, Company, "company")] }, settings.Revision, default);
        Assert.True(await NotificationRecipientPolicy.CanReceiveAsync(repo, user.Username, default));
        Assert.False(await repo.HasUserPermissionAsync("nonexistent", UserRole.Administrator, PermissionCodes.RoleSettingsEdit, default));
    }

    [Fact]
    public void GlobalOperationRequiresDependenciesAndCompanyAssignment()
    {
        var user = User();
        var template = Template("settings", PermissionCodes.RoleSettingsEdit);
        var settings = Settings(template) with { Assignments = [new(Guid.NewGuid(), user.Username, template.Key, Company, "project", Guid.NewGuid())] };
        Assert.False(AuthorizationPolicy.GlobalAllows(settings, user, Company, PermissionCodes.RoleSettingsEdit));
        settings = settings with { Assignments = [settings.Assignments[0] with { Scope = "company", TargetId = null }] };
        Assert.False(AuthorizationPolicy.GlobalAllows(settings, user, Company, PermissionCodes.RoleSettingsEdit));
        settings = settings with { Templates = [Template("settings", PermissionCodes.RoleSettingsEdit, PermissionCodes.RoleSettingsView)] };
        Assert.True(AuthorizationPolicy.GlobalAllows(settings, user, Company, PermissionCodes.RoleSettingsEdit));
    }

    [Fact]
    public async Task ApplicationBudgetDefaultsGrantOnlySystemAdministratorAndPreserveRevocation()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var original = await repository.GetAuthorizationSettingsAsync(default);
        var admin = User(nameof(UserRole.Administrator));
        var developer = User("developer");
        Assert.True(original.ProjectApplicationBudgetDefaultsApplied);
        Assert.True(AuthorizationPolicy.ProjectApplicationBudget(original, admin, Company, Directory).Edit);
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(original, developer, Company, Directory).View);
        Assert.DoesNotContain(original.Templates, template => template.AutomaticRelationship == AuthorizationActions.CompanyDivisionManager);

        var removed = original with
        {
            ProjectApplicationBudgetDefaultsApplied = false,
            Templates = original.Templates.Select(template => template.RoleCode == nameof(UserRole.Administrator)
                ? template with { Grants = template.Grants.Where(grant => grant.Permission != PermissionCodes.ProjectApplicationBudgetView).ToArray() }
                : template).ToArray()
        };
        var saved = await repository.SaveAuthorizationSettingsAsync(removed, original.Revision, default, updateRoles: true);
        Assert.True(saved.ProjectApplicationBudgetDefaultsApplied);
        Assert.Same(saved, AuthorizationMigration.EnableProjectApplicationBudgetDefaults(saved));
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(saved, admin, Company, Directory).View);
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(saved, admin, Company, Directory).Edit);
        Assert.DoesNotContain(saved.Templates, template => template.AutomaticRelationship is not null);
    }

    [Fact]
    public void ApplicationBudgetAutomaticRelationshipMatchesActualActiveCompanyManagersAndRespectsRevocation()
    {
        var primary = User() with { Username = "primary" };
        var collaborative = User() with { Username = "collaborative" };
        var user = User();
        var division = new OrganizationUnit(Guid.NewGuid(), Company, null, "DIVISION", "测试事业部", OrganizationUnitKind.BusinessDivision, true, 0);
        var divisionDirectory = Directory with
        {
            Units = [division],
            Managers = [new(division.Id, primary.Username, [collaborative.Username])]
        };
        var automatic = new AuthorizationTemplate("project-application-budget-division-manager", "立项预算 · 事业部负责人", "",
            [new(PermissionCodes.ProjectApplicationBudgetView, [AuthorizationActions.CompanyDivisionManager]),
                new(PermissionCodes.ProjectApplicationBudgetEdit, [AuthorizationActions.CompanyDivisionManager])])
        {
            AutomaticRelationship = AuthorizationActions.CompanyDivisionManager
        };
        var original = Settings(Template("unrelated", PermissionCodes.ProjectView), automatic);
        var migrated = AuthorizationMigration.EnableProjectApplicationBudgetDefaults(original);
        Assert.Same(automatic, Assert.Single(migrated.Templates, template => template.AutomaticRelationship is not null));
        Assert.True(AuthorizationPolicy.ProjectApplicationBudget(migrated, primary, Company, divisionDirectory).View);
        Assert.True(AuthorizationPolicy.ProjectApplicationBudget(migrated, collaborative, Company, divisionDirectory).Edit);
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(migrated, user, Company, divisionDirectory).View);
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(migrated, primary, Guid.NewGuid(), divisionDirectory).View);
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(migrated, primary with { IsActive = false }, Company, divisionDirectory).View);
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(migrated, primary, Company, divisionDirectory with { Units = [division with { IsActive = false }] }).View);

        var disabled = migrated with { Templates = [automatic with { IsActive = false }] };
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(disabled, primary, Company, divisionDirectory).View);

        var ordinary = Template("ordinary", PermissionCodes.ProjectApplicationBudgetView) with
        {
            RoleCode = user.EffectiveRoleCode,
            Grants = [new(PermissionCodes.ProjectApplicationBudgetView, [AuthorizationActions.CompanyDivisionManager])]
        };
        var scoped = Settings(ordinary);
        Assert.True(AuthorizationPolicy.ProjectApplicationBudget(scoped, primary, Company, divisionDirectory).View);
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(scoped, user, Company, divisionDirectory).View);
        Assert.False(AuthorizationPolicy.ProjectApplicationBudget(scoped, primary with { RoleCode = "unassigned" }, Company, divisionDirectory).View);
    }
}
