using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class HistoricalBomProtectionApiTests
{
    [Fact]
    public async Task ImportedFourHeadersAreReadOnlyEvenWithNoErpWriteAccess()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        foreach (var type in new[] { typeof(PdmWorkflowService), typeof(MaterialService), typeof(BomHeaderService),
            typeof(U9MaterialIntegrationService), typeof(U9BomWriteService), typeof(ProjectBomU9SyncService),
            typeof(HistoricalBomProtectionService) })
            Assert.NotNull(services.GetRequiredService(type));
        var repository = services.GetRequiredService<IPdmRepository>();
        var materials = services.GetRequiredService<IMaterialRepository>();
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var id = Guid.NewGuid();
        var org = (await repository.ListActiveProjectOrganizationsAsync(default)).Single(o => o.Id == company);
        await repository.ImportHistoricalProjectsAsync([new Project(id, "P701791", "气检机", "admin", "V", "R", true)
            { OrganizationId = company, RootProjectId = id, BomItemCategoryCode = "0302", ResponsibleUsers = ["admin"] }], org, false, default);
        HistoricalProjectImportApiTests.Authenticate(client, "admin", UserRole.Administrator);
        const string history = "/api/materials/bom-headers/history/";
        using (var latest = await client.PostAsJsonAsync(history + "jobs/latest", new HistoricalBomQuery(company, id)))
            Assert.True(latest.IsSuccessStatusCode, await latest.Content.ReadAsStringAsync());
        using (var targets = await client.PostAsJsonAsync(history + "targets", new { companyId = company, projectId = id }))
        {
            Assert.True(targets.IsSuccessStatusCode, await targets.Content.ReadAsStringAsync());
            Assert.Contains("P701791", await targets.Content.ReadAsStringAsync());
        }
        foreach (var (kind, code) in new[] { (ProjectBomHeaderKind.Master, "03020004716"),
            (ProjectBomHeaderKind.Standard, "02010007092"), (ProjectBomHeaderKind.NonStandard, "02010007489"),
            (ProjectBomHeaderKind.Electrical, "02010007494") })
        {
            var now = DateTimeOffset.UtcNow;
            var material = new PdmMaterial(Guid.NewGuid(), code, "历史表头", MaterialKind.Product, MaterialSupplyMode.Manufacture, "001",
                "P701791", null, null, null, null, null, null, null, MaterialApprovalStatus.Approved, "admin", now, code[..4],
                code, code, MaterialSyncStatus.Succeeded, "admin", now, "admin", now, 1, code[..4], U9SyncConfirmed: true,
                SourceSystem: MaterialDataSource.U9C, MasterOwner: MaterialMasterOwner.U9C);
            await materials.CreateMaterialAsync(material, (await materials.FindCategoryAsync(code[..4], default))!, default);
            await repository.SaveProjectBomHeaderBindingAsync(id, kind, material.Id, 0, "admin", default);
            using var response = await client.PostAsync($"/api/projects/{id}/bom-headers/{kind}/u9-preview", null);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var row = await response.Content.ReadFromJsonAsync<ProjectBomU9SyncPreview>();
            Assert.Equal(ProjectBomU9SyncState.HistoricalReadOnly, row!.State);
            Assert.Equal(code, row.ItemCode);
            Assert.Null(row.WritePreview);
        }
        HistoricalProjectImportApiTests.Authenticate(client, "engineer", UserRole.Engineer);
        var backfill = new HistoricalElectricalBomCreationRequest(Guid.NewGuid(), "02010007494", "03020004716", 30,
            new(2019, 12, 1), "http://u9.invalid", "01", "7", 47, 86);
        var creationRoute = $"/api/projects/{id}/bom-headers/electrical/historical-create";
        using (var denied = await client.PostAsJsonAsync(creationRoute + "-preview", backfill))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var denied = await client.PostAsJsonAsync(creationRoute + "-execute",
            new { Command = backfill, RequestSha256 = "request", Confirmation = "确认" }))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var create = await client.PostAsJsonAsync(history + "jobs", new HistoricalBomStart(company, id, "preview", [new(id)])))
            Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        foreach (var suffix in new[] { "latest", $"{id}", $"{id}/retry", $"{id}/pause", $"{id}/resume" })
        {
            using var denied = await client.PostAsJsonAsync(history + "jobs/" + suffix, new HistoricalBomQuery(company, id));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        foreach (var endpoint in new[] { "preview", "confirm" })
        {
            using var response = await client.PostAsJsonAsync("/api/materials/bom-headers/history/protection/" + endpoint,
                new HistoricalBomReview(company, id, "Master", "不可伪造确认", true));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }
}
