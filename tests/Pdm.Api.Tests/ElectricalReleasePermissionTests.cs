using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ElectricalReleasePermissionTests
{
    [Fact]
    public async Task ScopedReleaseReaderSeesOnlyElectricalRecordsAndCannotReadOtherProjects()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var root = await repository.CreateNumberedProjectAsync(new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "项目分类权限", null, new(2026,10,19), 1, "admin", Path.GetFullPath("vault"), Path.GetFullPath("release")), default);
        var child = await repository.CreateSubprojectAsync(new(root.Id, "独立分工", null, 1), default);
        const string actor = "release-read-qa";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), actor, "岗位测试", "unused", UserRole.Engineer, true,
            CompanyId: root.OrganizationId), default);
        await repository.SetProjectPhaseOwnersAsync(root.Id, new Dictionary<string,string> { ["ElectricalHardware"] = actor }, "admin", default);
        var prefix = $"/api/projects/{root.Id}";
        var childPrefix = $"/api/projects/{child.Id}";
        var token = new JwtSecurityToken("upton-pdm","upton-pdm-clients", [new(ClaimTypes.Name,actor), new(ClaimTypes.Role,"Engineer")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials:new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")),SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        string[] shared = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("release"),
            ProjectCenterPermissions.Tab("bom"), "bom.electrical.row.view"];
        async Task Authorize(string? permission)
        {
            var config = await repository.GetAuthorizationSettingsAsync(default);
            var grants = shared.Select(code => new AuthorizationGrant(code, ["company"])).ToList();
            if (permission != null) grants.Add(new(permission, ["current-hardware"]));
            await repository.SaveAuthorizationSettingsAsync(config with { Templates = config.Templates.Select(t =>
                t.RoleCode == "Engineer" ? t with { Grants = grants.ToArray() } : t).ToArray() }, config.Revision, default);
        }

        BomItem Item(BomKind kind) => new(Guid.NewGuid(),root.Id,kind,1,"QA","测试件",1,"个",null,null,"A",true);
        var electrical = Item(BomKind.Electrical);
        var mechanical = Item(BomKind.Standard);
        foreach (var scope in new[] { ReleaseScope.StandardFormal, ReleaseScope.NonStandardSupplement, ReleaseScope.LegacyCombined,
            ReleaseScope.Nameplate, ReleaseScope.ElectricalLongLead, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement })
        {
            await repository.CreateReleasePackageAsync(new(Guid.NewGuid(), root.Id, "QA-" + scope, ReleasePackageState.Draft,
                Guid.NewGuid(), "M0", "E0", [], DateTimeOffset.UtcNow, null, null)
            {
                Scope = scope, StandardBomSnapshot = [mechanical], ElectricalBomSnapshot = [electrical],
                RootDocumentId = Guid.NewGuid(), StandardBomVersionId = Guid.NewGuid(), StandardBomRevision = "M1"
            }, default);
        }
        const string list = "/release-packages";
        await Authorize(ElectricalReleasePermissions.View);
        var items = await client.GetFromJsonAsync<System.Text.Json.JsonElement[]>(prefix + list);
        Assert.Equal(3, items!.Length);
        foreach (var item in items)
        {
            Assert.StartsWith("QA-Electrical", item.GetProperty("number").GetString());
            Assert.Equal(1, item.GetProperty("electricalBomSnapshot").GetArrayLength());
            Assert.Equal(0, item.GetProperty("standardBomSnapshot").GetArrayLength());
            Assert.Equal("", item.GetProperty("mechanicalBomRevision").GetString());
            foreach (var key in new[] { "rootDocumentId", "standardBomVersionId", "standardBomRevision", "referenceSnapshotId" })
                Assert.True(!item.TryGetProperty(key, out var field) || field.ValueKind == System.Text.Json.JsonValueKind.Null);
        }
        foreach (var other in new[]{childPrefix+list,prefix+"/release-drawing-reviews"})
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(other)).StatusCode);
        await Authorize(null);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + list)).StatusCode);
        await Authorize("release.view");
        Assert.Equal(7, (await client.GetFromJsonAsync<System.Text.Json.JsonElement[]>(prefix + list))!.Length);
    }

    [Fact]
    public async Task AdministratorDefaultsAreExplicitAndRevocationSurvivesMigration()
    {
        using var factory = new PdmApiFactory();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var config = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(config.ElectricalReleaseDefaultsApplied);
        foreach (var code in ElectricalReleasePermissions.Codes)
        {
            var owner = Assert.Single(config.Templates, t => t.Grants.Any(g => g.Permission == code));
            Assert.Equal("Administrator", owner.RoleCode);
            Assert.Equal("company", Assert.Single(owner.Grants.Single(g => g.Permission == code).Scopes));
            Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(code));
            var definition = Assert.Single(RolePermissionCatalog.Permissions, p => p.Code == code);
            Assert.False(definition.Hidden);
            Assert.Null(definition.LegacyPermission);
        }
        var removed = await repository.SaveAuthorizationSettingsAsync(config with
        {
            Templates = config.Templates.Select(t => t with
                { Grants = t.Grants.Where(g => !ElectricalReleasePermissions.Codes.Contains(g.Permission)).ToArray() }).ToArray(),
            ElectricalReleaseDefaultsApplied = false
        }, config.Revision, default);
        var next = AuthorizationMigration.EnableElectricalReleaseDefaults(removed);
        Assert.True(next.ElectricalReleaseDefaultsApplied);
        Assert.DoesNotContain(next.Templates.SelectMany(t => t.Grants), g => ElectricalReleasePermissions.Codes.Contains(g.Permission));
    }
}
