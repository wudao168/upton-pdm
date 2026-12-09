using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class OrganizationUnitDeletionTests(PdmApiFactory factory) : IClassFixture<PdmApiFactory>
{
    [Fact]
    public async Task EmptyLeafCanBeDeletedOnceWithAuditAndWithoutChangingItsParent()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var parent = await AddUnitAsync(repository, company);
        var leaf = await AddUnitAsync(repository, company, parent.Id);
        using var client = CreateClient("admin", UserRole.Administrator);

        var initial = await client.GetFromJsonAsync<OrganizationUnitDeletionReadiness>(Readiness(leaf.Id));
        Assert.NotNull(initial);
        Assert.Equal(leaf.Id, initial.UnitId);
        Assert.Equal(leaf.Name, initial.UnitName);
        Assert.True(initial.CanDelete);
        Assert.Empty(initial.Blockers);
        using var deleted = await client.DeleteAsync(UnitUrl(leaf.Id));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var retried = await client.DeleteAsync(UnitUrl(leaf.Id));
        Assert.Equal(HttpStatusCode.NotFound, retried.StatusCode);
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        Assert.Contains(directory.Units, unit => unit.Id == parent.Id);
        Assert.DoesNotContain(directory.Units, unit => unit.Id == leaf.Id);
        var audit = Assert.Single(await repository.ListAuditAsync("admin", UserRole.Administrator, 100, default),
            entry => entry.Action == "organization-unit.delete" && entry.EntityId == leaf.Id.ToString());
        Assert.Contains(leaf.Name, audit.Detail);
    }

    [Fact]
    public async Task RemovalRechecksNewMembersAndExistingReferencesAfterPreview()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var parent = await AddUnitAsync(repository, company);
        var leaf = await AddUnitAsync(repository, company, parent.Id);
        var username = $"organization-test-{Guid.NewGuid():N}";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), username, "组织测试人员", "test-hash", UserRole.Engineer, true), default);
        using var client = CreateClient("admin", UserRole.Administrator);
        var initial = await client.GetFromJsonAsync<OrganizationUnitDeletionReadiness>(Readiness(leaf.Id));
        Assert.True(initial!.CanDelete);
        await repository.SetOrganizationMembershipsAsync(username, [leaf.Id], leaf.Id, default);
        await repository.SetOrganizationUnitManagersAsync(leaf.Id, username, [], default);

        var blockedLeaf = await client.GetFromJsonAsync<OrganizationUnitDeletionReadiness>(Readiness(leaf.Id));
        Assert.False(blockedLeaf!.CanDelete);
        Assert.Contains(blockedLeaf.Blockers, item => item.Code == "members" && item.Count == 1 && item.Label == "人员组织关系");
        Assert.Contains(blockedLeaf.Blockers, item => item.Code == "managers" && item.Count == 1);
        var blockedParent = await client.GetFromJsonAsync<OrganizationUnitDeletionReadiness>(Readiness(parent.Id));
        Assert.Equal("children", Assert.Single(blockedParent!.Blockers).Code);
        using var response = await client.DeleteAsync(UnitUrl(leaf.Id));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("人员组织关系", await response.Content.ReadAsStringAsync());
        Assert.NotNull(await repository.FindUserAsync(username, default));
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        Assert.Contains(directory.Memberships, membership => membership.Username == username && membership.UnitId == leaf.Id);
        Assert.DoesNotContain(await repository.ListAuditAsync("admin", UserRole.Administrator, 100, default),
            entry => entry.Action == "organization-unit.delete" && entry.EntityId == leaf.Id.ToString());
    }

    [Fact]
    public async Task OrganizationManagementWithoutDeleteAndForeignCompanyAreDenied()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var otherCompany = await repository.SaveProjectOrganizationAsync(
            new(null, "删除权限测试公司", "Q98", "Q98", true), default);
        var local = await AddUnitAsync(repository, company);
        var foreign = await AddUnitAsync(repository, otherCompany.Id);
        var username = $"organization-manager-{Guid.NewGuid():N}";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), username, "组织测试主管", "test-hash", UserRole.Engineer, true), default);
        await ApiTestAuthorization.GrantRoleAsync(repository, UserRole.Engineer.ToString(), PermissionCodes.OrganizationSettingsManage);
        using var manager = CreateClient(username, UserRole.Engineer);
        using var admin = CreateClient("admin", UserRole.Administrator);

        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync(Readiness(local.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.DeleteAsync(UnitUrl(local.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(Readiness(foreign.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.DeleteAsync(UnitUrl(foreign.Id))).StatusCode);
        Assert.Contains((await repository.GetOrganizationDirectoryAsync(default)).Units, item => item.Id == foreign.Id);
    }

    private HttpClient CreateClient(string username, UserRole role)
    {
        var client = factory.CreateClient();
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role.ToString())],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return client;
    }

    private static Task<OrganizationUnit> AddUnitAsync(IPdmRepository repository, Guid companyId, Guid? parentId = null) =>
        repository.SaveOrganizationUnitAsync(new(null, companyId, parentId, $"QA-{Guid.NewGuid():N}", "删除测试组织",
            parentId is null ? OrganizationUnitKind.Department : OrganizationUnitKind.Team, true, 0), default);

    private static string UnitUrl(Guid id) => $"/api/organization-units/{id}";
    private static string Readiness(Guid id) => $"{UnitUrl(id)}/deletion-readiness";
}
