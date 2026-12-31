using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectManagerClaimTests
{
    [Fact]
    public async Task SelfClaimNeedsExplicitPermissionAndCompetingClaimsCannotOverwriteTheWinner()
    {
        using var factory = new PdmApiFactory();
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var root = await repo.CreateNumberedProjectAsync(new(company, "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "认领验收", null, new(2026, 10, 3), 1, "admin", "D:/test", "D:/release"), default);
        var division = await repo.SaveOrganizationUnitAsync(new(null, company, null, "CLAIM", "执行事业部", OrganizationUnitKind.BusinessDivision, true, 1, true), default);
        var other = await repo.SaveOrganizationUnitAsync(new(null, company, null, "OTHER", "其他事业部", OrganizationUnitKind.BusinessDivision, true, 2, true), default);
        var url = $"/api/projects/{root.Id}/staffing";
        var claim = url + "/claim";
        const string role = nameof(UserRole.ProductionViewer);
        async Task<HttpClient> Client(string actor)
        {
            await ApiTestAuthorization.CreateUserAsync(repo, new(Guid.NewGuid(), actor, "认领人员", "unused", UserRole.ProductionViewer, true, CompanyId: company), default);
            await repo.SetOrganizationMembershipsAsync(actor, [other.Id], other.Id, default);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiSmokeTests.CreateFixtureToken(factory, actor, role));
            return client;
        }
        using var first = await Client("claim-first");
        using var second = await Client("claim-second");
        await ApiTestAuthorization.GrantRoleAsync(repo, role, PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Write);
        await repo.SetProjectExecutionUnitAsync(root.Id, division.Id, "admin", default);
        Assert.Equal(HttpStatusCode.Forbidden, (await first.PostAsync(claim, null)).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(repo, role, PermissionCodes.ProjectManagerClaim);
        var input = new { primaryProjectManager = "admin", collaborativeProjectManagers = Array.Empty<string>(), designLeads = Array.Empty<string>() };
        Assert.Equal(HttpStatusCode.Forbidden, (await first.PutAsJsonAsync(url, input)).StatusCode);
        var results = await Task.WhenAll(first.PostAsJsonAsync(claim, input), second.PostAsync(claim, null));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        var winner = results[0].IsSuccessStatusCode ? "claim-first" : "claim-second";
        Assert.Equal(winner, (await repo.FindProjectAsync(root.Id, default))!.PrimaryProjectManager);
        Assert.Equal(HttpStatusCode.Conflict, (await first.PostAsync(claim, null)).StatusCode);
        Assert.Equal(winner, (await repo.FindProjectAsync(root.Id, default))!.PrimaryProjectManager);
        await repo.SetProjectExecutionUnitAsync(root.Id, other.Id, "admin", default);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.RoleCode != role ? t :
                t with { Grants = t.Grants.Where(g => g.Permission != PermissionCodes.ProjectManagerClaim).ToArray() }).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await first.PostAsync(claim, null)).StatusCode);
        Assert.Null((await repo.FindProjectAsync(root.Id, default))!.PrimaryProjectManager);
    }
}
