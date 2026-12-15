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

public sealed class ElectricalBomScopeApiTests
{
    [Fact]
    public async Task ElectricalScopeControlsRowsVersionsAndExportsWithoutAffectingMechanicalViews()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var root = await repository.CreateNumberedProjectAsync(new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "项目分类权限", null, new(2026,10,19), 1, "admin", Path.GetFullPath("vault"), Path.GetFullPath("release")), default);
        var child = await repository.CreateSubprojectAsync(new(root.Id, "独立分工", null, 1), default);
        const string actor = "bom-scope-qa";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), actor, "岗位测试", "unused", UserRole.Engineer, true,
            CompanyId: root.OrganizationId), default);
        await repository.SetProjectPhaseOwnersAsync(root.Id, new Dictionary<string,string> { ["ElectricalHardware"] = actor }, "admin", default);
        var prefix = $"/api/projects/{root.Id}";
        var childPrefix = $"/api/projects/{child.Id}";
        var token = new JwtSecurityToken("upton-pdm","upton-pdm-clients", [new(ClaimTypes.Name,actor), new(ClaimTypes.Role,"Engineer")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials:new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")),SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        string[] shared = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Write,
            ProjectCenterPermissions.Tab("bom"), ProjectCenterPermissions.Export];
        async Task Authorize(bool hardware)
        {
            var config = await repository.GetAuthorizationSettingsAsync(default);
            var grants = shared.Select(code => new AuthorizationGrant(code, ["company"])).ToList();
            if (hardware)
                grants.AddRange(new[]{"view","create","update","delete","restore","import"}.Select(action =>
                    new AuthorizationGrant("bom.electrical.row." + action, ["current-hardware"])));
            else
                grants.AddRange(new[]{"bom.mechanical.row.view","bom.mechanical.row.update","bom.electrical.row.view"}.Select(code =>
                    new AuthorizationGrant(code, ["company"])));
            await repository.SaveAuthorizationSettingsAsync(config with { Templates = config.Templates.Select(t =>
                t.RoleCode == "Engineer" ? t with { Grants = grants.ToArray() } : t).ToArray() }, config.Revision, default);
        }

        await Authorize(true);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(prefix + "/boms/Electrical")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/boms/Standard")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(childPrefix + "/boms/Electrical")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(childPrefix + "/bom-versions?kind=Electrical")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/boms/Electrical/export")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/boms/wear-parts/export")).StatusCode);
        var url = prefix + "/boms/Electrical/multiplier";
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(url, new UpdateBomMultiplierRequest(2,1))).StatusCode);
        Assert.Contains((await client.GetFromJsonAsync<BomVersion[]>(prefix + "/bom-versions"))!, v=>v.Kind==BomKind.Electrical);
        await repository.SetProjectPhaseOwnersAsync(root.Id, new Dictionary<string,string>(), "admin", default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/boms/Electrical")).StatusCode);
        Assert.DoesNotContain((await client.GetFromJsonAsync<BomVersion[]>(prefix + "/bom-versions"))!, v=>v.Kind==BomKind.Electrical);
        await Authorize(false);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(prefix + "/boms/Electrical")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(prefix + "/boms/Standard")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/boms/Electrical/export")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url, new UpdateBomMultiplierRequest(3,2))).StatusCode);
        Assert.Equal(2, (await repository.FindLatestBomVersionAsync(root.Id, BomKind.Electrical, BomVersionState.Draft, default))!.WholeSetMultiplier);
    }
}
