using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProductionMobilePermissionTests
{
    [Fact]
    public async Task ExistingConfigurationShowsNewPermissionsWithoutGrantingThem()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        foreach (var permission in new[] { ProductionMobilePermissions.Use, ProductionMobilePermissions.ManageLabels, ProductionMobilePermissions.Obsolete })
        {
            var definition = Assert.Single(RolePermissionCatalog.Permissions, p => p.Code == permission);
            Assert.False(definition.Hidden); Assert.NotEmpty(definition.Name);
            Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(permission));
            Assert.DoesNotContain(settings.Templates.Where(t => t.RoleCode != nameof(UserRole.Administrator)).SelectMany(t => t.Grants),
                grant => grant.Permission == permission);
        }
        Assert.Contains(settings.Templates.Single(t => t.RoleCode == nameof(UserRole.Administrator)).Grants,
            grant => grant.Permission == ProductionMobilePermissions.ManageLabels && grant.Scopes.SequenceEqual(["company"]));
        Assert.All(ProductionMobilePermissions.LegacyLabelCodes, legacy =>
            Assert.True(Assert.Single(RolePermissionCatalog.Permissions, definition => definition.Code == legacy).Hidden));
    }

    [Fact]
    public void ProjectScopedGrantAndRevocationCannotLeakToAnotherProjectOrCompany()
    {
        var company = Guid.NewGuid();
        var user = new UserAccount(Guid.NewGuid(), "pack", "包装人员", "unused", UserRole.ProductionViewer, true, CompanyId: company);
        var a = new Project(Guid.NewGuid(), "A", "项目甲", "owner", "vault", "release", true) { OrganizationId = company };
        var b = a with { Id = Guid.NewGuid(), Code = "B" };
        var grants = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProductionMobilePermissions.Use,
            ProductionMobilePermissions.ManageLabels }.Select(code => new AuthorizationGrant(code, ["company"])).ToArray();
        var template = new AuthorizationTemplate("packing", "包装授权", "", grants);
        var settings = new AuthorizationSettings(1, [template], [new(Guid.NewGuid(), user.Username, template.Key, company, "project", a.Id)], ProjectPermissionPositions.BuiltIn, DateTimeOffset.UtcNow);
        var directory = new OrganizationDirectory([], [], [], [], []);
        bool Allowed(Project p, AuthorizationSettings s) => AuthorizationPolicy.Decide(s, new(user, p, p, directory), ProductionMobilePermissions.ManageLabels).Allowed;
        Assert.True(Allowed(a, settings)); Assert.False(Allowed(b, settings));
        Assert.False(Allowed(a with { OrganizationId = Guid.NewGuid() }, settings));
        Assert.False(Allowed(a, settings with { Assignments = [] }));
        Assert.False(AuthorizationPolicy.GlobalAllows(settings, user, company, ProductionMobilePermissions.ManageLabels));
    }

    [Fact]
    public void AnyLegacyGrantIsMigratedOnceWithoutRemovingScopeRestrictions()
    {
        var company = Guid.NewGuid();
        var otherCompany = Guid.NewGuid();
        var companyScope = $"company:{company:D}";
        var roles = ProductionMobilePermissions.LegacyLabelCodes.Select((legacy, index) =>
            new AuthorizationTemplate($"packing-{index}", $"包装{index}", "", [new(legacy, [companyScope])])).ToArray();
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), "packing", roles[0].Key, company, "company");
        var before = new AuthorizationSettings(1, roles, [assignment], [], DateTimeOffset.UtcNow);
        var after = AuthorizationMigration.UnifyProductionLabelPermissions(before);

        Assert.Equal(before.Assignments, after.Assignments);
        Assert.All(after.Templates, template =>
        {
            var grant = Assert.Single(template.Grants);
            Assert.Equal(ProductionMobilePermissions.ManageLabels, grant.Permission);
            Assert.Equal([companyScope], grant.Scopes);
        });
        var user = new UserAccount(Guid.NewGuid(), "packing", "包装人员", "unused", UserRole.ProductionViewer, true, CompanyId: company);
        Assert.True(AuthorizationPolicy.GlobalAllows(after, user, company, ProductionMobilePermissions.ManageLabels));
        Assert.False(AuthorizationPolicy.GlobalAllows(after, user, otherCompany, ProductionMobilePermissions.ManageLabels));
        var revoked = after with { Templates = after.Templates.Select(template => template with { Grants = [] }).ToArray() };
        Assert.Same(revoked, AuthorizationMigration.UnifyProductionLabelPermissions(revoked));
        Assert.False(AuthorizationPolicy.GlobalAllows(revoked, user, company, ProductionMobilePermissions.ManageLabels));
    }
}
