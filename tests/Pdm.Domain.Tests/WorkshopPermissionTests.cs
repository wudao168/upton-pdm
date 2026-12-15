using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class WorkshopPermissionTests
{
    [Fact]
    public void CatalogSeparatesCompanyAccessFromProjectActions()
    {
        var catalog = RolePermissionCatalog.Permissions.Where(p => p.Module == "装配场地").ToDictionary(p => p.Code);
        Assert.Equal(WorkshopPermissions.Codes.Order(), catalog.Keys.Order());
        foreach (var permission in catalog.Values)
        {
            Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(permission.Code));
            Assert.True(permission.Sensitive);
            Assert.False(permission.Hidden);
            Assert.DoesNotContain(permission.Code, RolePermissionCatalog.InitialPermissions("developer", UserRole.Administrator));
        }
        var view = catalog[WorkshopPermissions.View];
        Assert.True(view.IsReadOnly);
        Assert.Equal("company", view.Scope);
        Assert.Empty(view.Dependencies);
        Assert.Equal(new FunctionRoute("GET", "/api/workshop-layout"), Assert.Single(view.Routes));
        var manage = catalog[WorkshopPermissions.Manage];
        Assert.False(manage.IsReadOnly);
        Assert.Equal("company", manage.Scope);
        Assert.Equal([WorkshopPermissions.View], manage.Dependencies);
        Assert.Equal(new FunctionRoute("PUT", "/api/workshop-layout/plan"), Assert.Single(manage.Routes));
        var assign = catalog[WorkshopPermissions.Assign];
        Assert.False(assign.IsReadOnly);
        Assert.Equal("project", assign.Scope);
        Assert.Equal([WorkshopPermissions.View, PermissionCodes.ProjectView], assign.Dependencies);
        Assert.Equal(["/api/workshop-layout/allocations", "/api/workshop-layout/release"], assign.Routes.Select(r => r.Path));
        Assert.All(assign.Routes, route => Assert.True(route.Method == "POST" && route.ProjectAuthorizedByHandler));
    }

    [Fact]
    public async Task FreshInstallOnlyGrantsAdministratorAndRespectsRevocationAfterReload()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var initial = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(initial.WorkshopDefaultsApplied);
        foreach (var code in WorkshopPermissions.Codes)
        {
            var administrator = Assert.Single(initial.Templates, role => role.Grants.Any(g => g.Permission == code));
            Assert.Equal(nameof(UserRole.Administrator), administrator.RoleCode);
            Assert.Equal(["company"], Assert.Single(administrator.Grants, grant => grant.Permission == code).Scopes);
        }
        var revoked = await repository.SaveAuthorizationSettingsAsync(initial with
        {
            WorkshopDefaultsApplied = false,
            Templates = initial.Templates.Select(role => role with
            {
                Grants = role.Grants.Where(g => !WorkshopPermissions.Codes.Contains(g.Permission)).ToArray()
            }).ToArray()
        }, initial.Revision, default);
        var restored = JsonSerializer.Deserialize<AuthorizationSettings>(JsonSerializer.Serialize(revoked))!;
        Assert.True(restored.WorkshopDefaultsApplied);
        Assert.Same(restored, AuthorizationMigration.EnableWorkshopDefaults(restored));
        Assert.DoesNotContain(restored.Templates.SelectMany(t => t.Grants), g => WorkshopPermissions.Codes.Contains(g.Permission));
    }

    [Fact]
    public void UpgradePreservesExistingGrantsAndAssignments()
    {
        var company = Guid.NewGuid();
        var companyScope = AuthorizationActions.CompanyScope(company);
        var administrator = new AuthorizationTemplate("admin", "已有角色", "",
            [new(PermissionCodes.ProjectView, [companyScope]), new(WorkshopPermissions.Assign, [companyScope])], nameof(UserRole.Administrator));
        var custom = new AuthorizationTemplate("custom", "系统管理员", "", [new(PermissionCodes.ProjectView, ["company"])]);
        var before = new AuthorizationSettings(15, [administrator, custom], [new(Guid.NewGuid(), "worker", custom.Key, company, "company")],
            ProjectPermissionPositions.BuiltIn, DateTimeOffset.UtcNow, true);
        var upgraded = AuthorizationMigration.EnableWorkshopDefaults(before);
        Assert.True(upgraded.WorkshopDefaultsApplied);
        Assert.Same(before.Assignments, upgraded.Assignments);
        Assert.Same(custom, upgraded.Templates[1]);
        var grants = upgraded.Templates[0].Grants;
        Assert.Equal(administrator.Grants, grants.Take(administrator.Grants.Count));
        Assert.Equal([WorkshopPermissions.View, WorkshopPermissions.Manage], grants.Skip(administrator.Grants.Count).Select(g => g.Permission));
        Assert.Same(upgraded, AuthorizationMigration.EnableWorkshopDefaults(upgraded));
    }

    [Fact]
    public void AssignmentRequiresBothProjectAndCompanyAccessWithoutGrantingLayoutChanges()
    {
        var company = Guid.NewGuid();
        var otherCompany = Guid.NewGuid();
        var user = new UserAccount(Guid.NewGuid(), "staff", "测试人员", "unused", UserRole.Engineer, true, RoleCode: "custom", CompanyId: company);
        var project = new Project(Guid.NewGuid(), "P1", "已授权项目", "owner", "vault", "release", true) { OrganizationId = company };
        var viewer = new AuthorizationTemplate("viewer", "公司场地", "", [new(WorkshopPermissions.View, ["company"])]);
        var allocator = new AuthorizationTemplate("allocator", "分配", "", [new(WorkshopPermissions.Assign, ["company"]), new(PermissionCodes.ProjectView, ["company"])]);
        var companyView = new AuthorizationAssignment(Guid.NewGuid(), user.Username, viewer.Key, company, "company");
        var grants = new AuthorizationSettings(1, [viewer, allocator], [companyView, new(Guid.NewGuid(), user.Username, allocator.Key, company, "project", project.Id)],
            ProjectPermissionPositions.BuiltIn, DateTimeOffset.UtcNow);
        bool Allows(AuthorizationSettings settings, Project target) => AuthorizationPolicy.Decide(settings,
            new(user, target, target, new([], [], [], [], [])), WorkshopPermissions.Assign).Allowed;
        Assert.True(AuthorizationPolicy.GlobalAllows(grants, user, company, WorkshopPermissions.View));
        Assert.False(AuthorizationPolicy.GlobalAllows(grants, user, otherCompany, WorkshopPermissions.View));
        Assert.False(AuthorizationPolicy.GlobalAllows(grants, user, company, WorkshopPermissions.Manage));
        Assert.True(Allows(grants, project));
        Assert.False(Allows(grants, project with { Id = Guid.NewGuid() }));
        Assert.False(Allows(grants, project with { OrganizationId = otherCompany }));
        Assert.False(Allows(grants with { Templates = [allocator] }, project));
        Assert.False(Allows(grants with { Templates = [viewer, allocator with { Grants = [allocator.Grants[0]] }] }, project));
        Assert.False(Allows(grants with { Assignments = [companyView] }, project));
        var manager = viewer with { Grants = [..viewer.Grants, new(WorkshopPermissions.Manage, ["company"])] };
        var layoutOnly = grants with { Templates = [manager], Assignments = [companyView] };
        Assert.True(AuthorizationPolicy.GlobalAllows(layoutOnly, user, company, WorkshopPermissions.Manage));
        Assert.False(AuthorizationPolicy.GlobalAllows(layoutOnly, user, otherCompany, WorkshopPermissions.Manage));
        Assert.False(Allows(layoutOnly, project));
    }
}
