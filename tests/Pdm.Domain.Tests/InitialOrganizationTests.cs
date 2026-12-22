using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

public sealed class InitialOrganizationTests
{
    [Fact]
    public void FirstInstallContainsOnlyReusableOrganizationAndRoleConfiguration()
    {
        var template = InitialOrganization.Read();
        Assert.Equal(3, template.Companies.Length);
        Assert.Equal(46, template.Units.Length);
        var companies = template.Companies.Select(company => company.Id).ToHashSet();
        var units = template.Units.ToDictionary(unit => unit.Id);
        foreach (var unit in units.Values)
        {
            Assert.Contains(unit.OrganizationId, companies);
            var seen = new HashSet<Guid> { unit.Id };
            for (var parent = unit.ParentUnitId; parent.HasValue; parent = units[parent.Value].ParentUnitId)
            {
                Assert.True(seen.Add(parent.Value));
                Assert.Equal(unit.OrganizationId, units[parent.Value].OrganizationId);
            }
        }
        var auth = template.Authorization;
        Assert.Empty(auth.Assignments);
        Assert.Equal(10, auth.RoleCategories!.Count);
        Assert.Equal(36, auth.Templates.Count);
        Assert.Equal(2402, auth.Templates.Sum(role => role.Grants.Count));
        Assert.Contains(auth.Templates, role => role.RoleCode == "platform_admin" && role.IsActive
            && role.Grants.Any(grant => grant.Permission == "system.role.edit" && grant.Scopes.Count > 0));
        Assert.Contains(auth.Templates, role => role.Grants.Any(grant => grant.Scopes.Contains("division-manager")));
    }

    [Fact]
    public void FirstStartupPreservesInstalledRolePermissionsAndScopes()
    {
        var auth = InitialOrganization.Read().Authorization;
        Assert.Same(auth, AuthorizationMigration.EnableProjectMemberTodoDefaults(auth));
        Assert.Same(auth, AuthorizationMigration.EnableElectricalDrawingReleaseDefaults(auth));
        Assert.Same(auth, AuthorizationMigration.EnableElectricalDrawingUploadDefaults(auth));

        var roles = auth.Templates.ToDictionary(role => role.RoleCode!);
        Assert.Equal("company", Assert.Single(Assert.Single(roles["Approver"].Grants,
            grant => grant.Permission == "design-tools.use").Scopes));
        Assert.Equal("company", Assert.Single(Assert.Single(roles["Administrator"].Grants,
            grant => grant.Permission == "financial.budget.maintain").Scopes));
        Assert.Contains(roles["ProcurementManager"].Grants, grant => grant.Permission == "purchase-analysis.synchronize");
        Assert.DoesNotContain(roles["ProcurementSpecialist"].Grants,
            grant => grant.Permission.StartsWith("purchase-analysis.", StringComparison.Ordinal));
    }
}
