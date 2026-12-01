using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class BomEntryOptionsTests
{
    [Fact]
    public async Task CandidatesAreCompanyScopedAndCannotOverwriteAnotherSave()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var company = Guid.NewGuid();
        var input = new BomEntryOptions(0, ["  Q235 ", "q235", ""], ["喷涂"], ["调质"]);
        var saved = await repository.SaveBomEntryOptionsAsync(company, BomEntryOptionsRules.Normalize(input), default);
        Assert.Equal(["Q235"], saved.Material);
        Assert.Equal(1, saved.Revision);
        Assert.Equal(0, (await repository.ReadBomEntryOptionsAsync(Guid.NewGuid(), default)).Revision);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.SaveBomEntryOptionsAsync(company, input, default));
        Assert.Equal(saved, await repository.ReadBomEntryOptionsAsync(company, default));
    }

    [Fact]
    public async Task CandidateMaintenancePermissionStartsWithAdministratorOnly()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var role = Assert.Single(settings.Templates, template => template.Grants
            .Any(grant => grant.Permission == PermissionCodes.BomEntryOptionsManage));
        Assert.Equal(UserRole.Administrator.ToString(), role.RoleCode);
        var withoutGrant = role with { Grants = role.Grants.Where(grant => grant.Permission != PermissionCodes.BomEntryOptionsManage).ToArray() };
        var updated = settings with { Templates = settings.Templates.Select(template => template.Key == role.Key ? withoutGrant : template).ToArray() };
        var saved = await repository.SaveAuthorizationSettingsAsync(updated, settings.Revision, default);
        Assert.Equal(saved, AuthorizationMigration.EnableBomEntryOptionsDefaults(saved));
        Assert.DoesNotContain((await repository.GetAuthorizationSettingsAsync(default)).Templates.SelectMany(template => template.Grants),
            grant => grant.Permission == PermissionCodes.BomEntryOptionsManage);
    }

    [Fact]
    public async Task ApiRejectsUnauthorizedEditsAndOtherCompanies()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var company = directory.Organizations[0].Id;
        var otherCompany = directory.Organizations[1].Id;
        const string actor = "bom-options-qa", roleCode = "bom-options-qa-role";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "候选项验收", "unused", UserRole.Engineer, true, RoleCode: roleCode, CompanyId: company), default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [], "admin", default);
        var customer = (await repository.ListCustomersAsync(true, default)).First().Id;
        var storage = Path.Combine(Path.GetTempPath(), "pdm-bom-options-api", Guid.NewGuid().ToString("N"));
        Task<Project> Create(Guid organization) => repository.CreateNumberedProjectAsync(
            new(organization, "P", 2, customer, "BOM候选项验收", null, null, 1, actor, storage, Path.Combine(storage, "release")), default);
        var project = await Create(company);
        var outside = await Create(otherCompany);
        var path = $"/api/bom-entry-options/{project.Id}";
        var input = new BomEntryOptions(0, ["Q235"], ["喷涂"], ["调质"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);

        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var template = new AuthorizationTemplate(roleCode, "BOM候选项验收", "", [], roleCode);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [.. settings.Templates, template] }, settings.Revision, default);
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);

        await Grant(false);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, input)).StatusCode);
        await Grant(true);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/bom-entry-options/{outside.Id}")).StatusCode);
        var configured = input with { MaterialRules = [new(" q235 ", ["喷涂", "已删除"], ["调质"], " 用于机架 ")] };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path, configured)).StatusCode);
        var savedRule = Assert.Single((await repository.ReadBomEntryOptionsAsync(company, default)).MaterialRules!);
        Assert.Equal("Q235", savedRule.Material);
        Assert.Equal(["喷涂"], savedRule.SurfaceTreatment);
        Assert.Equal(["调质"], savedRule.HeatTreatment);
        Assert.Equal("用于机架", savedRule.Note);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, configured)).StatusCode);

        // An already-open older client only sends the three catalogs.
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path, input with { Revision = 1, SurfaceTreatment = ["发黑"] })).StatusCode);
        savedRule = Assert.Single((await repository.ReadBomEntryOptionsAsync(company, default)).MaterialRules!);
        Assert.Empty(savedRule.SurfaceTreatment!);
        Assert.Equal(["调质"], savedRule.HeatTreatment);
        Assert.Equal("用于机架", savedRule.Note);

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path, input with { Revision = 2, MaterialRules = [] })).StatusCode);
        Assert.Empty((await repository.ReadBomEntryOptionsAsync(company, default)).MaterialRules!);

        await Grant(false);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, input with { Revision = 1 })).StatusCode);

        async Task Grant(bool maintain)
        {
            var codes = new List<string> { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("bom") };
            if (maintain) codes.Add(PermissionCodes.BomEntryOptionsManage);
            settings = await repository.SaveAuthorizationSettingsAsync(settings with
            {
                Templates = settings.Templates.Select(item => item.Key == roleCode
                    ? item with { Grants = codes.Select(code => new AuthorizationGrant(code, ["company"])).ToArray() }
                    : item).ToArray()
            }, settings.Revision, default);
        }
    }

    private static string Token(string actor) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        "upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, actor), new(ClaimTypes.Role, "Engineer")],
        expires: DateTime.UtcNow.AddMinutes(30), signingCredentials: new(new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256)));
}
