using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class AuthorizationCompanyScopeTests
{
    private const string Endpoint = "/api/authorization-center";
    private const string Permission = PermissionCodes.ProductionFlowControl;
    private const string RoleCode = "ProductionAssistant";

    [Fact]
    public void NamedCompanyGrantFollowsRoleMembershipAndRequiresOriginalProjectAccess()
    {
        var company = Guid.NewGuid();
        var foreignCompany = Guid.NewGuid();
        var actor = new UserAccount(Guid.NewGuid(), "flow-control", "生产控制测试人员", "unused", UserRole.ProductionViewer, true,
            RoleCode: RoleCode, CompanyId: company, CrossCompanyView: true);
        var staff = new AuthorizationTemplate("staff", "生产控制测试角色", "",
            [
                new(PermissionCodes.ProjectView, ["company"]),
                new(PermissionCodes.ProjectContentView, ["company"]),
                new(Permission, [AuthorizationActions.CompanyScope(company)])
            ], RoleCode);
        var settings = new AuthorizationSettings(1, [staff], [], [], DateTimeOffset.UtcNow, true);
        Project MakeProject(Guid organization) => new(Guid.NewGuid(), "TEST", "生产控制权限项目", "owner", "vault", "release", true) { OrganizationId = organization };
        var own = MakeProject(company);
        var foreign = MakeProject(foreignCompany);
        var directory = new OrganizationDirectory([], [], [], [], []);
        bool Allowed(AuthorizationSettings value, Project project, string permission) =>
            AuthorizationPolicy.Decide(value, new(actor, project, project, directory), permission).Allowed;

        Assert.True(Allowed(settings, own, Permission));
        Assert.False(Allowed(settings, foreign, Permission));
        Assert.True(Allowed(settings, foreign, PermissionCodes.ProjectContentView));
        Assert.Contains(Permission, AuthorizationPolicy.PotentialPermissions(settings, actor, company));
        Assert.DoesNotContain(Permission, AuthorizationPolicy.PotentialPermissions(settings, actor, foreignCompany));
        Assert.True(AuthorizationPolicy.GlobalAllows(settings, actor, company, Permission));
        Assert.False(AuthorizationPolicy.GlobalAllows(settings, actor, foreignCompany, Permission));
        var noRead = staff with { Grants = staff.Grants.Where(grant => grant.Permission != PermissionCodes.ProjectContentView).ToArray() };
        Assert.False(Allowed(settings with { Templates = [noRead] }, own, Permission));
        Assert.False(AuthorizationPolicy.Decide(settings, new(actor with { RoleCode = "other-role" }, own, own, directory), Permission).Allowed);
    }

    [Theory]
    [InlineData(RoleCode, Permission)]
    [InlineData("StandardizationAssistant", PermissionCodes.StockPurchaseCycleView)]
    public async Task OnlyActiveCompanyAdministratorCanChangeFixedScopeAndUnrelatedUpdatesPreserveIt(string roleCode, string permission)
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var issuer = factory.Services.GetRequiredService<ITokenIssuer>();
        var primaryAdmin = (await repository.FindUserAsync("admin", default))!;
        var primary = primaryAdmin.CompanyId!.Value;
        var otherCompany = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.IsActive && item.Id != primary);
        var otherAdmin = new UserAccount(Guid.NewGuid(), "scope-other-admin", "其他公司管理测试", "unused", UserRole.Administrator, true, CompanyId: otherCompany.Id);
        await repository.CreateUserAsync(otherAdmin, default);

        void Authenticate(UserAccount user) => client.DefaultRequestHeaders.Authorization = new("Bearer", issuer.Issue(user, TimeSpan.FromHours(1)));
        async Task<(AuthorizationSettings Settings, JsonElement Data)> ReadAsync()
        {
            var data = await client.GetFromJsonAsync<JsonElement>(Endpoint);
            return (data.GetProperty("settings").Deserialize<AuthorizationSettings>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!, data);
        }
        AuthorizationSettings Change(AuthorizationSettings settings, params string[] scopes) => settings with
        {
            Templates = settings.Templates.Select(role => role.RoleCode == roleCode ? role with
            {
                Grants = role.Grants.Where(grant => grant.Permission != permission)
                    .Concat(scopes.Length == 0 ? [] : [new AuthorizationGrant(permission, scopes)]).ToArray()
            } : role).ToArray()
        };

        var primaryScope = AuthorizationActions.CompanyScope(primary);
        var otherScope = AuthorizationActions.CompanyScope(otherCompany.Id);
        Authenticate(primaryAdmin);
        var (original, ownDirectory) = await ReadAsync();
        Assert.Equal(primaryScope, ownDirectory.GetProperty("editableCompanyScope").GetString());
        Assert.False(ownDirectory.GetProperty("scopes").TryGetProperty(otherScope, out _));
        using var invalidScope = await client.PutAsJsonAsync(Endpoint, Change(original, $"company:{Guid.Empty:D}"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidScope.StatusCode);
        if (permission == PermissionCodes.StockPurchaseCycleView)
        {
            using var projectScope = await client.PutAsJsonAsync(Endpoint, Change(original, "current-designer"));
            Assert.Equal(HttpStatusCode.BadRequest, projectScope.StatusCode);
        }
        using var foreignGrant = await client.PutAsJsonAsync(Endpoint, Change(original, otherScope));
        Assert.Equal(HttpStatusCode.Forbidden, foreignGrant.StatusCode);
        using var mixedScope = await client.PutAsJsonAsync(Endpoint, Change(original, primaryScope, "company"));
        Assert.Equal(HttpStatusCode.BadRequest, mixedScope.StatusCode);
        using var ownGrant = await client.PutAsJsonAsync(Endpoint, Change(original, primaryScope));
        Assert.Equal(HttpStatusCode.OK, ownGrant.StatusCode);

        Authenticate(otherAdmin);
        var (foreignView, foreignDirectory) = await ReadAsync();
        Assert.Equal(otherScope, foreignDirectory.GetProperty("editableCompanyScope").GetString());
        Assert.Equal("已保留的其他公司范围", foreignDirectory.GetProperty("scopes").GetProperty(primaryScope).GetString());
        using var foreignRevoke = await client.PutAsJsonAsync(Endpoint, Change(foreignView));
        Assert.Equal(HttpStatusCode.Forbidden, foreignRevoke.StatusCode);
        var unrelated = foreignView with { Templates = foreignView.Templates.Select(role => role.RoleCode == roleCode
            ? role with { Description = "其他公司可保存无关说明" } : role).ToArray() };
        using var unrelatedUpdate = await client.PutAsJsonAsync(Endpoint, unrelated);
        Assert.Equal(HttpStatusCode.OK, unrelatedUpdate.StatusCode);

        Authenticate(primaryAdmin);
        var (latest, _) = await ReadAsync();
        var activeRole = latest.Templates.Single(item => item.RoleCode == roleCode);
        var originalGrants = original.Templates.Single(item => item.RoleCode == roleCode).Grants;
        Assert.Equal(originalGrants.Select(grant => grant.Permission), activeRole.Grants.Where(grant => grant.Permission != permission).Select(grant => grant.Permission));
        Assert.Equal(new[] { primaryScope }, activeRole.Grants.Single(grant => grant.Permission == permission).Scopes);
        using var broadReplacement = await client.PutAsJsonAsync(Endpoint, Change(latest, "company"));
        Assert.Equal(HttpStatusCode.BadRequest, broadReplacement.StatusCode);
        using var revoke = await client.PutAsJsonAsync(Endpoint, Change(latest));
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        var (revoked, _) = await ReadAsync();
        Assert.DoesNotContain(revoked.Templates.Single(item => item.RoleCode == roleCode).Grants, grant => grant.Permission == permission);
    }
}
