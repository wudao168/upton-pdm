using Upton.Pdm.Application;
using Upton.Pdm.Domain;
namespace Upton.Pdm.Tests;
public sealed class ProjectReportingScopeTests
{
    [Fact]
    public void ReportDefaultsAreLimitedToConfirmedRolesAndNeverRestoreARevokedGrant()
    {
        var company = Guid.NewGuid();
        var existingRoleCodes = new[] { "Administrator", "BusinessUnitManager", "PlanningManager", "Engineer", "CompanyExecutive" };
        var roles = existingRoleCodes.Select(code => new AuthorizationTemplate(code, code, "",
            code is "Administrator" or "PlanningManager" or "CompanyExecutive"
                ? [new(PermissionCodes.ProjectView, ["company"]), new(AuthorizationActions.CompanyReporting, ["company"])]
                : [new(PermissionCodes.ProjectView, ["company"])], code)).ToArray();
        var settings = new AuthorizationSettings(7, roles, [], ProjectPermissionPositions.BuiltIn, DateTimeOffset.UnixEpoch, RolesUnified: true);
        var upgraded = AuthorizationMigration.EnableProjectReportingDefaults(settings);
        Assert.Same(settings.Assignments, upgraded.Assignments);
        Assert.True(upgraded.ProjectReportingDefaultsApplied);
        Assert.Equal(7, upgraded.Revision);

        var permission = Assert.Single(RolePermissionCatalog.Permissions, item => item.Code == AuthorizationActions.ProjectReporting);
        Assert.NotEqual("project", permission.Scope);
        Assert.Equal([PermissionCodes.ProjectView], permission.Dependencies);
        foreach (var template in upgraded.Templates)
        {
            var actor = new UserAccount(Guid.NewGuid(), "test", "测试人员", "", UserRole.ProductionViewer, true, RoleCode: template.RoleCode, CompanyId: company);
            var shouldAllow = template.RoleCode is not ("Engineer" or "CompanyExecutive");
            Assert.Equal(shouldAllow, AuthorizationPolicy.GlobalAllows(upgraded, actor, company, AuthorizationActions.ProjectReporting));
            Assert.Equal(template.RoleCode is "Administrator" or "PlanningManager" or "CompanyExecutive",
                AuthorizationPolicy.GlobalAllows(upgraded, actor, company, AuthorizationActions.CompanyReporting));
            if (template.RoleCode is "GeneralManager" or "GeneralManagerAssistant")
                Assert.Equal([PermissionCodes.ProjectView, AuthorizationActions.ProjectReporting], template.Grants.Select(grant => grant.Permission));
        }

        var admin = new UserAccount(Guid.NewGuid(), "test", "测试人员", "", UserRole.Administrator, true, CompanyId: company);
        var revoked = upgraded with { Templates = upgraded.Templates.Select(template => template.RoleCode == "Administrator"
            ? template with { Grants = template.Grants.Where(grant => grant.Permission != AuthorizationActions.ProjectReporting).ToArray() }
            : template).ToArray() };
        Assert.Same(revoked, AuthorizationMigration.EnableProjectReportingDefaults(revoked));
        Assert.False(AuthorizationPolicy.GlobalAllows(revoked, admin, company, AuthorizationActions.ProjectReporting));
        Assert.True(AuthorizationPolicy.GlobalAllows(revoked, admin, company, AuthorizationActions.CompanyReporting));

        var noPrerequisite = settings with { Templates = [roles[0] with { Grants = [] }] };
        Assert.False(AuthorizationPolicy.GlobalAllows(AuthorizationMigration.EnableProjectReportingDefaults(noPrerequisite), admin, company, AuthorizationActions.ProjectReporting));
    }

    [Fact]
    public void DepartmentMembershipIncludesActiveDescendantsButNeverAncestorsOrAnotherCompany()
    {
        var company = Guid.NewGuid(); var other = Guid.NewGuid(); var division = Guid.NewGuid(); var department = Guid.NewGuid();
        var sibling = Guid.NewGuid(); var foreign = Guid.NewGuid(); var team = Guid.NewGuid(); var disabled = Guid.NewGuid();
        OrganizationUnit Unit(Guid id, Guid org, Guid? parent, OrganizationUnitKind kind, bool active = true) => new(id, org, parent, "U", "组织", kind, active, 0);
        var directory = new OrganizationDirectory([], [Unit(division, company, null, OrganizationUnitKind.BusinessDivision),
            Unit(department, company, division, OrganizationUnitKind.Department), Unit(sibling, company, division, OrganizationUnitKind.Department),
            Unit(team, company, department, OrganizationUnitKind.Team), Unit(disabled, company, department, OrganizationUnitKind.Team, false),
            Unit(foreign, other, department, OrganizationUnitKind.Department)], [new(department, "member", true), new(sibling, "member", false)], [], []);
        Assert.Equal(new[] { department, team }.Order(), ProjectReportingService.AllowedUnits(directory, "MEMBER", company).Order());
        Assert.Empty(ProjectReportingService.AllowedUnits(directory, "outsider", company));
    }
    [Fact]
    public void ManagedDepartmentsTakePrecedenceOverMembershipInAnotherDivision()
    {
        var company = Guid.NewGuid(); var division = Guid.NewGuid(); var sibling = Guid.NewGuid(); var team = Guid.NewGuid();
        var directory = new OrganizationDirectory([], [new(division, company, null, "D1", "事业部一", OrganizationUnitKind.BusinessDivision, true, 0),
            new(sibling, company, null, "D2", "事业部二", OrganizationUnitKind.BusinessDivision, true, 0),
            new(team, company, division, "T1", "项目组", OrganizationUnitKind.Team, true, 0)],
            [new(sibling, "manager", true), new(sibling, "collaborator", true)], [new(division, "manager", ["collaborator"])], []);
        foreach (var actor in new[] { "manager", "collaborator" })
            Assert.Equal(new[] { division, team }.Order(), ProjectReportingService.AllowedUnits(directory, actor, company).Order());
    }

    [Fact]
    public void DivisionScopedProjectViewQualifiesForReportButMissingOrForeignGrantsDoNot()
    {
        var company = Guid.NewGuid();
        var other = Guid.NewGuid();
        var user = new UserAccount(Guid.NewGuid(), "division-reporter", "事业部报表测试", "", UserRole.Approver, true,
            RoleCode: nameof(UserRole.BusinessUnitManager), CompanyId: company);
        var entry = new AuthorizationGrant(AuthorizationActions.ProjectReporting, ["company"]);
        var scopedView = new AuthorizationGrant(PermissionCodes.ProjectView, ["division-manager", "division-member"]);
        var role = new AuthorizationTemplate("manager", "事业部经理", "", [entry, scopedView], user.EffectiveRoleCode);
        var settings = new AuthorizationSettings(1, [role], [], ProjectPermissionPositions.BuiltIn, DateTimeOffset.UnixEpoch, RolesUnified: true);
        Assert.True(AuthorizationPolicy.GlobalAllows(settings, user, company, AuthorizationActions.ProjectReporting));
        Assert.Contains(AuthorizationActions.ProjectReporting, AuthorizationPolicy.PotentialPermissions(settings, user, company));
        Assert.False(AuthorizationPolicy.GlobalAllows(settings, user, company, AuthorizationActions.CompanyReporting));

        var revoked = settings with { Templates = [role with { Grants = [entry] }] };
        Assert.False(AuthorizationPolicy.GlobalAllows(revoked, user, company, AuthorizationActions.ProjectReporting));
        Assert.DoesNotContain(AuthorizationActions.ProjectReporting, AuthorizationPolicy.PotentialPermissions(revoked, user, company));

        var fixedForeign = settings with { Templates = [role with
        {
            Grants = [entry, scopedView with { Scopes = [AuthorizationActions.CompanyScope(other)] }]
        }] };
        Assert.False(AuthorizationPolicy.GlobalAllows(fixedForeign, user, company, AuthorizationActions.ProjectReporting));

        var assignedForeign = revoked with
        {
            Templates = [revoked.Templates[0], new("foreign-project", "其他公司项目", "", [scopedView])],
            Assignments = [new(Guid.NewGuid(), user.Username, "foreign-project", other, "project", Guid.NewGuid())]
        };
        Assert.False(AuthorizationPolicy.GlobalAllows(assignedForeign, user, company, AuthorizationActions.ProjectReporting));
        Assert.DoesNotContain(AuthorizationActions.ProjectReporting, AuthorizationPolicy.PotentialPermissions(assignedForeign, user, company));
    }
}
