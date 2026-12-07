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
    public async Task SparePartPriceDefaultsSeparatelyGrantAdministratorAndKeepRevocationSaved()
    {
        var definition = Assert.Single(RolePermissionCatalog.Permissions, item => item.Code == SparePartPermissions.PriceView);
        Assert.Equal("查看备品备件售价", definition.Name);
        Assert.Equal("view", definition.Action);
        Assert.Equal([SparePartPermissions.View], definition.Dependencies);
        Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(definition.Code));

        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var original = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(original.SparePartPriceViewDefaultsApplied);
        var administrator = Assert.Single(original.Templates, role => role.Grants.Any(grant => grant.Permission == definition.Code));
        Assert.Equal(nameof(UserRole.Administrator), administrator.RoleCode);
        Assert.Equal(["company"], Assert.Single(administrator.Grants, grant => grant.Permission == definition.Code).Scopes);

        var engineer = Template("engineer", PermissionCodes.ProjectView, SparePartPermissions.View) with { RoleCode = nameof(UserRole.Engineer) };
        var legacy = Settings(administrator with { Grants = [new(PermissionCodes.ProjectView, ["company"]), new(SparePartPermissions.View, ["company"])] }, engineer);
        var migrated = AuthorizationMigration.EnableSparePartPriceViewDefaults(legacy);
        Assert.Same(legacy.Assignments, migrated.Assignments);
        Assert.Same(engineer, migrated.Templates[1]);
        Assert.True(AuthorizationPolicy.GlobalAllows(migrated, User(nameof(UserRole.Administrator)), Company, definition.Code));
        Assert.False(AuthorizationPolicy.GlobalAllows(migrated, User(nameof(UserRole.Engineer)), Company, definition.Code));

        var removed = original with
        {
            SparePartPriceViewDefaultsApplied = false,
            Templates = original.Templates.Select(role => role.Key == administrator.Key
                ? role with { Grants = role.Grants.Where(grant => grant.Permission != definition.Code).ToArray() }
                : role).ToArray()
        };
        var saved = await repository.SaveAuthorizationSettingsAsync(removed, original.Revision, default, updateRoles: true);
        Assert.True(saved.SparePartPriceViewDefaultsApplied);
        Assert.Same(saved, AuthorizationMigration.EnableSparePartPriceViewDefaults(saved));
        Assert.DoesNotContain((await repository.GetAuthorizationSettingsAsync(default)).Templates.SelectMany(role => role.Grants),
            grant => grant.Permission == definition.Code);
    }

    [Fact]
    public async Task ManufacturingViewAndDownloadDefaultsAreIndependentAndDoNotReappearAfterRevocation()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var original = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(original.ProductionCenterViewDefaultsApplied);
        var admin = original.Templates.Single(template => template.RoleCode == nameof(UserRole.Administrator));
        foreach (var code in ProductionCenterPermissions.NewCodes)
        {
            Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(code));
            Assert.Equal(admin.Key, Assert.Single(original.Templates, template => template.Grants.Any(grant => grant.Permission == code)).Key);
        }
        var project = Project();
        var context = new AuthorizationPolicy.Context(User(nameof(UserRole.Administrator)), project, project, Directory);
        Assert.True(AuthorizationPolicy.Decide(original, context, ProductionCenterPermissions.DrawingDownload).Allowed);
        var withoutDownload = admin with { Grants = admin.Grants.Where(grant => grant.Permission != ProductionCenterPermissions.DrawingDownload).ToArray() };
        var saved = await repository.SaveAuthorizationSettingsAsync(original with
        {
            ProductionCenterViewDefaultsApplied = false,
            Templates = original.Templates.Select(template => template.Key == admin.Key ? withoutDownload : template).ToArray()
        }, original.Revision, default, updateRoles: true);
        Assert.Same(saved, AuthorizationMigration.EnableProductionCenterViewDefaults(saved));
        Assert.True(AuthorizationPolicy.Decide(saved, context, ProductionCenterPermissions.DrawingView).Allowed);
        Assert.False(AuthorizationPolicy.Decide(saved, context, ProductionCenterPermissions.DrawingDownload).Allowed);
    }

    [Fact]
    public async Task ProductionStatusDefaultsGrantOnlyAdministratorAndKeepRevocationSaved()
    {
        var definition = Assert.Single(RolePermissionCatalog.Permissions, permission => permission.Code == PermissionCodes.ProductionStatusView);
        Assert.Equal("查看生产状态", definition.Name);
        Assert.Equal("生产跟踪", definition.Module);
        Assert.Equal("project", definition.Scope);
        Assert.Equal("view", definition.Action);
        Assert.Equal("role", definition.ProjectAuthorization);
        Assert.Equal([PermissionCodes.ProjectView, PermissionCodes.ProjectContentView], definition.Dependencies);
        Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(definition.Code));

        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var original = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(original.ProductionStatusViewDefaultsApplied);
        var administrator = Assert.Single(original.Templates, template => template.Grants.Any(grant => grant.Permission == definition.Code));
        Assert.Equal(nameof(UserRole.Administrator), administrator.RoleCode);
        Assert.Equal(["company"], Assert.Single(administrator.Grants, grant => grant.Permission == definition.Code).Scopes);
        var project = Project();
        var context = new AuthorizationPolicy.Context(User(nameof(UserRole.Administrator)), project, project, Directory);
        Assert.True(AuthorizationPolicy.Decide(original, context, definition.Code).Allowed);

        var removed = original with
        {
            ProductionStatusViewDefaultsApplied = false,
            Templates = original.Templates.Select(template => template.Key == administrator.Key
                ? template with { Grants = template.Grants.Where(grant => grant.Permission != definition.Code).ToArray() }
                : template).ToArray()
        };
        var saved = await repository.SaveAuthorizationSettingsAsync(removed, original.Revision, default, updateRoles: true);
        Assert.True(saved.ProductionStatusViewDefaultsApplied);
        Assert.Same(saved, AuthorizationMigration.EnableProductionStatusViewDefaults(saved));
        Assert.False(AuthorizationPolicy.Decide(await repository.GetAuthorizationSettingsAsync(default), context, definition.Code).Allowed);
    }

    [Fact]
    public void ProductionStatusLegacyUpgradePreservesExistingScopesAndAssignments()
    {
        var administrator = Template("admin", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView) with { RoleCode = nameof(UserRole.Administrator) };
        var engineer = Template("engineer", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProductionFlowControl) with { RoleCode = nameof(UserRole.Engineer) };
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), User().Username, engineer.Key, Company, "project", Project().Id);
        var original = Settings(administrator, engineer) with { Assignments = [assignment] };

        var migrated = AuthorizationMigration.EnableProductionStatusViewDefaults(original);
        Assert.True(migrated.ProductionStatusViewDefaultsApplied);
        Assert.Equal(original.Revision, migrated.Revision);
        Assert.Same(original.Assignments, migrated.Assignments);
        Assert.Same(engineer, migrated.Templates[1]);
        var adminGrants = migrated.Templates[0].Grants;
        Assert.Equal(administrator.Grants, adminGrants.Where(grant => grant.Permission != PermissionCodes.ProductionStatusView));
        Assert.Equal(["company"], Assert.Single(adminGrants, grant => grant.Permission == PermissionCodes.ProductionStatusView).Scopes);

        var configuredGrant = new AuthorizationGrant(PermissionCodes.ProductionStatusView, ["division-manager"]);
        var configured = original with { Templates = [administrator with { Grants = [.. administrator.Grants, configuredGrant] }, engineer] };
        var alreadyConfigured = AuthorizationMigration.EnableProductionStatusViewDefaults(configured);
        Assert.Same(configuredGrant, Assert.Single(alreadyConfigured.Templates[0].Grants, grant => grant.Permission == PermissionCodes.ProductionStatusView));
    }

    [Fact]
    public void ProductionStatusAssignmentRequiresProjectDependenciesAndDoesNotGrantProductionOperations()
    {
        var user = User();
        var own = Project();
        var sibling = Project();
        var otherCompany = Project() with { OrganizationId = Guid.NewGuid() };
        var read = Template("production-read", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProductionStatusView);
        var settings = Settings(read) with { Assignments = [new(Guid.NewGuid(), user.Username, read.Key, Company, "project", own.Id)] };

        var ownContext = new AuthorizationPolicy.Context(user, own, own, Directory);
        Assert.True(AuthorizationPolicy.Decide(settings, ownContext, PermissionCodes.ProductionStatusView).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, ownContext, PermissionCodes.ProductionFlowControl).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, ownContext, PermissionCodes.ProductionAssign).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, sibling, sibling, Directory), PermissionCodes.ProductionStatusView).Allowed);
        Assert.False(AuthorizationPolicy.Decide(settings, new(user, otherCompany, otherCompany, Directory), PermissionCodes.ProductionStatusView).Allowed);

        foreach (var prerequisite in new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView })
        {
            var incomplete = settings with { Templates = [read with { Grants = read.Grants.Where(grant => grant.Permission != prerequisite).ToArray() }] };
            Assert.False(AuthorizationPolicy.Decide(incomplete, ownContext, PermissionCodes.ProductionStatusView).Allowed);
        }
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
