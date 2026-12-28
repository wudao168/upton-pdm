using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ProductionTrackingSettingsApiTests
{
    [Fact]
    public async Task SettingsRequireSpecificPermissionAndFreshVersionForCurrentCompany()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        const string path = "/api/production-tracking/settings";
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        var other = Guid.NewGuid();
        void Authenticate(string name, string role) => client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiSmokeTests.CreateFixtureToken(factory, name, role));
        async Task Denied()
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await client.PutAsJsonAsync(path, new { enabled = false, expectedRowVersion = 0 })).StatusCode);
        }
        Authenticate("engineer", "Engineer");
        await Denied();
        Authenticate("admin", "Administrator");
        Assert.Equal(new ProductionTrackingSettings(true, 0), await client.GetFromJsonAsync<ProductionTrackingSettings>(path));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, new { expectedRowVersion = 0 })).StatusCode);
        var response = await client.PutAsJsonAsync(path, new { enabled = false, expectedRowVersion = 0, companyId = other });
        response.EnsureSuccessStatusCode();
        Assert.Equal(new ProductionTrackingSettings(false, 1), await response.Content.ReadFromJsonAsync<ProductionTrackingSettings>());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, new { enabled = true, expectedRowVersion = 0 })).StatusCode);
        var store = factory.Services.GetRequiredService<IProductionTrackingStore>();
        Assert.Empty(await store.TrackingHistoryAsync(other, default));
        Assert.Equal("admin", Assert.Single(await store.TrackingHistoryAsync(company, default)).Actor);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t with
            {
                Grants = t.Grants.Where(g => g.Permission != PermissionCodes.ProductionTrackingSettings).ToArray()
            }).ToArray()
        }, settings.Revision, default);
        await Denied();
        Assert.Single(await store.TrackingHistoryAsync(company, default));
    }
}
