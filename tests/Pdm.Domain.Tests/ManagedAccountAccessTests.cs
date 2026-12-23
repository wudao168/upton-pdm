using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ManagedAccountAccessTests
{
    private static readonly Guid Home = Guid.NewGuid(), Other = Guid.NewGuid();
    private static UserAccount User(string name, string role, Guid? company = null) =>
        new(Guid.NewGuid(), name, name, "unused", UserRole.Engineer, true, RoleCode: role, CompanyId: company ?? Home);
    private static AuthorizationTemplate Template(string key, string? role, params string[] permissions) =>
        new(key, key, "", permissions.Select(p => new AuthorizationGrant(p, ["company"])).ToArray(), role);
    private static AuthorizationSettings Settings(params AuthorizationTemplate[] templates) =>
        new(1, templates, [], ProjectPermissionPositions.BuiltIn, DateTimeOffset.UtcNow);
    private static RolePermissionSettings Role(string code) => new(code, code, "", UserRole.Engineer, false, false, []);
    private static readonly AuthorizationTemplate Editor = Template("editor", "editor", PermissionCodes.OrganizationSettingsManage,
        PermissionCodes.RoleSettingsView, PermissionCodes.RoleSettingsEdit);

    [Theory]
    [InlineData("platform_admin")]
    [InlineData("developer")]
    public void RevokedBuiltInRoleBecomesOrdinaryForAllManagedOperations(string code)
    {
        var actor = User("qa-editor", "editor");
        var target = User("qa-target", code);
        var accounts = new[] { actor, target };
        var grant = Template(code, code, AuthorizationActions.PlatformManage);
        var granted = new ManagedAccountAccess(Settings(Editor, grant), accounts, actor.Username, Home);
        Assert.DoesNotContain(granted.Directory(accounts, [Role(code)]).Accounts, r => r.Username == target.Username);
        Assert.Empty(granted.Directory(accounts, [Role(code)]).AssignableRoleCodes);
        Assert.Throws<UnauthorizedAccessException>(() => granted.RequireSave(target, target, null));
        var revoked = new ManagedAccountAccess(Settings(Editor, grant with { Grants = [] }), accounts, actor.Username, Home);
        Assert.Equal(new(target.Username, true, true, true, true), revoked.For(target));
        Assert.Equal([code], revoked.Directory(accounts, [Role(code)]).AssignableRoleCodes);
        revoked.RequireSave(target, target, null);
        revoked.RequirePasswordReset(target);
        revoked.RequireMembershipEdit(target);
    }

    [Fact]
    public void TargetProjectionUnifiesCustomSecondaryAndIndividualGrantsAndDropsProjectScopedOrRevokedGrants()
    {
        var actor = User("qa-editor", "editor");
        var target = User("qa-target", "ordinary");
        var custom = Template("custom", "qa-custom", AuthorizationActions.PlatformManage);
        var personal = Template("individual", null, AuthorizationActions.PlatformManage);
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), target.Username, personal.Key, Home, "company");
        var settings = Settings(Editor, custom, personal);
        ManagedAccountAccess Policy(AuthorizationSettings s) => new(s, [actor, target], actor.Username, Home);
        var ordinary = Policy(settings);
        var secondary = target with { RoleCodes = ["ordinary", "qa-custom"], IsActive = false };
        Assert.False(ordinary.For(secondary).CanEditAccount);
        Assert.Throws<UnauthorizedAccessException>(() => ordinary.RequireSave(target, secondary, null));
        Assert.Equal(["ordinary"], ordinary.Directory([target], [Role("ordinary"), Role("qa-custom")]).AssignableRoleCodes);
        var individual = Policy(settings with { Assignments = [assignment] });
        Assert.False(individual.For(target).CanViewAccount);
        Assert.Throws<UnauthorizedAccessException>(() => individual.RequireSave(null, target, null));
        foreach (var unrelated in new[] { assignment with { CompanyId = Other }, assignment with { Scope = "project", TargetId = Guid.NewGuid() } })
            Assert.True(Policy(settings with { Assignments = [unrelated] }).For(target).CanEditAccount);
        Assert.True(Policy(settings).For(target).CanEditAccount);
    }

    [Fact]
    public void OrganizationOnlyAccountCanMaintainActiveMembersAndCannotEditOrResetProfiles()
    {
        var actor = User("qa-org", "org");
        var target = User("qa-target", "ordinary");
        var access = new ManagedAccountAccess(Settings(Template("org", "org", PermissionCodes.OrganizationSettingsManage)),
            [actor, target], actor.Username, Home);
        Assert.Equal(new(target.Username, true, false, false, true), access.For(target));
        Assert.False(access.For(target with { IsActive = false }).CanEditMemberships);
        Assert.False(access.For(target with { CompanyId = Other }).CanViewAccount);
        access.RequireMembershipEdit(target);
        Assert.Throws<UnauthorizedAccessException>(() => access.RequireSave(target, target, null));
        Assert.Throws<UnauthorizedAccessException>(() => access.RequirePasswordReset(target));
    }

    [Fact]
    public void VisibleAccountRoleNamesComeFromCurrentTemplatesWithBuiltInFallbacks()
    {
        var actor = User("qa-editor", "editor");
        var target = User("qa-target", "GeneralManager") with { RoleCodes = ["SalesManager", "unmapped-role"] };
        var protectedUser = User("qa-platform", "platform_admin");
        var otherCompany = User("qa-other", "GeneralManager", Other);
        var settings = Settings(Editor,
            Template("gm", "generalmanager") with { Name = "总经理" },
            Template("platform", "platform_admin", AuthorizationActions.PlatformManage));
        var accounts = new[] { actor, target, protectedUser, otherCompany };
        var access = new ManagedAccountAccess(settings, accounts, actor.Username, Home);
        var directory = access.Directory(accounts, []);
        Assert.Equal(["总经理", "销售经理", "角色名称待补充"],
            Assert.Single(directory.Accounts, row => row.Username == target.Username).RoleNames);
        Assert.DoesNotContain(directory.Accounts, row => row.Username == protectedUser.Username || row.Username == otherCompany.Username);
        Assert.Empty(access.Directory(accounts, [], rolesOnly: true).Accounts);
    }

    [Fact]
    public void SelfAndDestinationAreEvaluatedAtTheActualCompany()
    {
        var actor = User("qa-editor", "editor");
        var target = User("qa-target", "ordinary");
        var directory = new[] { actor, target };
        var platform = Template("personal-platform", null, AuthorizationActions.PlatformManage);
        var grant = new AuthorizationAssignment(Guid.NewGuid(), actor.Username, platform.Key, Home, "company");
        var settings = Settings(Editor, platform) with { Assignments = [grant] };
        var access = new ManagedAccountAccess(settings, directory, actor.Username, Home);
        var limited = access.Directory(directory, [], activeCompanies: [Home, Other]);
        Assert.Equal([Home], limited.ManageableCompanyIds);
        Assert.Equal([Home], limited.AdjustableScopeCompanyIds);
        var original = target with { CrossCompanyView = true };
        Assert.False(access.RequireSave(original, original, new(Home, true, [Other]), [Other]));
        Assert.Throws<UnauthorizedAccessException>(() => access.RequireSave(original, target, new(Home, false, []), [Other]));
        Assert.Throws<UnauthorizedAccessException>(() => access.RequireSave(target, original, new(Home, true, [Other]), []));
        Assert.False(access.For(actor).CanResetPassword);
        Assert.Throws<PdmRuleException>(() => access.RequireSave(actor, actor with { RoleCode = "ordinary" }, null));
        var moved = target with { CompanyId = Other };
        Assert.Throws<UnauthorizedAccessException>(() => access.RequireSave(target, moved, new(Other, false, [])));
        var both = new ManagedAccountAccess(settings with { Assignments = [grant, grant with { Id = Guid.NewGuid(), CompanyId = Other }] },
            directory, actor.Username, Home);
        both.RequireSave(target, moved, new(Other, false, []));
        Assert.True(both.RequireSave(target, original, new(Home, true, [Other]), []));
        Assert.True(both.RequireSave(original, target, new(Home, false, []), [Other]));
        Assert.Equal([Home, Other], both.Directory(directory, [], true, [Home, Other]).AdjustableScopeCompanyIds);
        var revoked = new ManagedAccountAccess(Settings(Editor, platform), directory, actor.Username, Home);
        Assert.False(revoked.CanManagePlatform);
        Assert.Equal([Home], revoked.Directory(directory, [], activeCompanies: [Home, Other]).ManageableCompanyIds);
        Assert.Empty(revoked.Directory(directory, [], activeCompanies: [Home, Other]).AdjustableScopeCompanyIds);
        Assert.Throws<UnauthorizedAccessException>(() => revoked.RequireSave(target, target, new(Home, true, [Other])));
    }

    [Fact]
    public async Task OrdinaryEditPreservesExistingCompanyScopeForLegacyAndCurrentFormsAndRechecksFreshGrants()
    {
        var repo = new InMemoryPdmRepository(TimeProvider.System);
        var orgs = (await repo.GetOrganizationDirectoryAsync(default)).Organizations.Where(o => o.IsActive).Take(2).ToArray();
        Assert.Equal(2, orgs.Length);
        var company = orgs[0].Id;
        var additional = orgs[1].Id;
        var actor = User("qa-editor", "Engineer", company);
        var target = User("qa-target", "ProductionViewer", company);
        await repo.CreateUserAsync(actor, default);
        await repo.CreateUserAsync(target, default);
        var current = await repo.GetAuthorizationSettingsAsync(default);
        var grants = Editor with { Key = "qa-editor-rights", RoleCode = actor.EffectiveRoleCode };
        await repo.SaveAuthorizationSettingsAsync(current with { Templates = [.. current.Templates, grants] }, current.Revision, default);
        await repo.SetUserCompanyScopeAsync(target.Username, company, true, [additional], actor.Username, default);
        var service = new PdmWorkflowService(repo, null!, null!, TimeProvider.System);
        foreach (var echo in new[] { false, true })
        {
            var saved = await service.UpdateManagedUserAsync(new(target.Username, "已核对姓名", target.EffectiveRoleCode, true,
                company, echo, echo ? [additional] : []), actor.Username, actor.Role, default);
            Assert.Equal("已核对姓名", saved.DisplayName);
            var actual = await repo.GetUserCompanyScopeAsync(target.Username, default);
            Assert.True(actual!.CrossCompanyView);
            Assert.Equal([additional], actual.AccessibleCompanyIds);
        }
        var protectedGrant = Template("qa-target-platform", target.EffectiveRoleCode, AuthorizationActions.PlatformManage);
        current = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(current with { Templates = [.. current.Templates, protectedGrant] }, current.Revision, default);
        var latest = new ManagedAccountAccess(await repo.GetAuthorizationSettingsAsync(default), await repo.ListUsersAsync(default), actor.Username, company);
        Assert.False(latest.For(target).CanResetPassword);
        Assert.False(latest.For(target).CanEditMemberships);
        Assert.Equal("已核对姓名", (await repo.FindUserAsync(target.Username, default))!.DisplayName);
    }
}
