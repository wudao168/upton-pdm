using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed partial class MaterialApiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandardBomApplication_ApprovesFrozenMaterialAfterSourceIsDeleted(bool deleteByZeroQuantity)
    {
        await using var isolatedFactory = new PdmApiFactory();
        using var isolatedClient = isolatedFactory.CreateClient();
        isolatedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var repository = isolatedFactory.Services.GetRequiredService<IPdmRepository>();
        var materials = isolatedFactory.Services.GetRequiredService<IMaterialRepository>();
        var marker = $"BOM-DELETE-{Guid.NewGuid():N}";
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand(marker, "BOM料号取消验收", "admin",
                Path.Combine(Path.GetTempPath(), "pdm-bom-application-vault"),
                Path.Combine(Path.GetTempPath(), "pdm-bom-application-release")), "admin", default);
        var settings = await repository.GetSystemSettingsAsync(default);
        var approval = MaterialCodeWorkflowDefaults.Template() with
        {
            Steps =
            [
                new(ApprovalStage.MechanicalEngineer, "申请人自检", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.StandardizationSupervisor, "标准化审核", ApprovalAssigneeSource.FixedUser, "admin")
            ]
        };
        await repository.UpdateSystemSettingsAsync(settings with
        {
            ApprovalWorkflows = settings.ApprovalWorkflows with { MaterialCodeApplication = approval }
        }, default);
        var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, "", marker, 1,
            "001", null, marker, "W1", true) { Brand = "TEST" };
        var retainedItem = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 2, "", marker + "-KEEP", 1,
            "001", null, marker + "-KEEP", "W1", true) { Brand = "TEST" };
        await repository.ReplaceBomAsync(project.Id, BomKind.Standard, [item, retainedItem], default);
        var applicationEndpoint = "/api/material-code/applications";
        var bomEndpoint = $"/api/projects/{project.Id}/boms/items";

        async Task<Guid> ApplyAsync(Guid bomItemId)
        {
            using var response = await isolatedClient.PostAsJsonAsync(applicationEndpoint,
                new { projectId = project.Id, bomItemIds = new[] { bomItemId } });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var resolution = Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement[]>())!);
            Assert.Equal("ApplicationPending", resolution.GetProperty("status").GetString());
            return resolution.GetProperty("application").GetProperty("id").GetGuid();
        }

        var applicationId = await ApplyAsync(item.Id);
        var retainedApplicationId = await ApplyAsync(retainedItem.Id);
        var pending = Assert.IsType<MaterialCodeApplication>(await materials.FindMaterialCodeApplicationAsync(applicationId, default));
        Assert.Equal(MaterialCodeApplicationStatus.Pending, pending.Status);
        var selfCheck = pending.ApprovalWorkflow!.Nodes[0];
        Assert.Equal(ApprovalDecision.Approved, selfCheck.Decision);
        Assert.Null(pending.ApprovalWorkflow.Nodes[1].Decision);
        var pendingEndpoint = $"{applicationEndpoint}?projectId={project.Id}&status=Pending";
        var pendingRow = Assert.Single((await isolatedClient.GetFromJsonAsync<JsonElement[]>(pendingEndpoint))!,
            row => row.GetProperty("id").GetGuid() == applicationId);
        Assert.True(pendingRow.GetProperty("canDecide").GetBoolean());

        var replacement = new
        {
            editBase = BomSummaryProjection.EditBase(project.Id, BomKind.Standard,
                BomSummaryProjection.Fingerprint(await repository.GetBomAsync(project.Id, BomKind.Standard, default))),
            items = new[]
            {
                new BomItemInput(1, "", item.Name, 0, item.Unit, null, item.Specification, item.Revision, true,
                    Id: item.Id, Brand: item.Brand),
                new BomItemInput(2, "", retainedItem.Name, 1, retainedItem.Unit, null, retainedItem.Specification,
                    retainedItem.Revision, true, Id: retainedItem.Id, Brand: retainedItem.Brand)
            }
        };
        using var deleted = deleteByZeroQuantity
            ? await isolatedClient.PutAsJsonAsync($"/api/projects/{project.Id}/boms/Standard", replacement)
            : await isolatedClient.PostAsJsonAsync($"{bomEndpoint}/batch-delete",
                new { itemIds = new[] { item.Id }, reason = "设计移除该物料" });
        Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());
        Assert.True((await repository.FindBomItemAsync(project.Id, item.Id, default))!.IsManuallyExcluded);

        var retained = Assert.IsType<MaterialCodeApplication>(await materials.FindMaterialCodeApplicationAsync(applicationId, default));
        Assert.Equal(MaterialCodeApplicationStatus.Pending, retained.Status);
        Assert.Equal(MaterialCodeWorkflowState.PendingApproval, retained.WorkflowState);
        Assert.Equal(project.Code, retained.ProjectCode);
        Assert.Equal(item.Name, retained.RequestSnapshot?.Name);
        var retainedSelfCheck = retained.ApprovalWorkflow!.Nodes[0];
        Assert.Equal(selfCheck.Id, retainedSelfCheck.Id);
        Assert.Equal(selfCheck.Decision, retainedSelfCheck.Decision);
        Assert.Equal(selfCheck.DecisionBy, retainedSelfCheck.DecisionBy);
        Assert.Equal(selfCheck.Comment, retainedSelfCheck.Comment);
        Assert.Equal(selfCheck.DecidedAt, retainedSelfCheck.DecidedAt);
        Assert.Null(retained.ApprovalWorkflow.Nodes[1].Decision);
        var pendingRows = (await isolatedClient.GetFromJsonAsync<JsonElement[]>(pendingEndpoint))!;
        Assert.Equal(2, pendingRows.Length);
        Assert.All(pendingRows, row => Assert.True(row.GetProperty("canDecide").GetBoolean()));
        Assert.Equal(MaterialCodeApplicationStatus.Pending,
            (await materials.FindMaterialCodeApplicationAsync(retainedApplicationId, default))!.Status);
        using var approvalResponse = await isolatedClient.PostAsJsonAsync($"{applicationEndpoint}/{applicationId}/decision",
            new { expectedRowVersion = pending.RowVersion, approved = true, comment = "批准独立料品" });
        Assert.True(approvalResponse.IsSuccessStatusCode, await approvalResponse.Content.ReadAsStringAsync());
        var approved = (await materials.FindMaterialCodeApplicationAsync(applicationId, default))!;
        Assert.Equal(MaterialCodeApplicationStatus.Approved, approved.Status);
        Assert.Equal(item.Id, approved.BomItemId);
        var material = await materials.FindMaterialAsync(approved.MaterialId!.Value, default);
        Assert.Equal(item.Name, material?.Name);
        Assert.Null(material?.SourceBomItemId);
        Assert.Empty((await repository.FindBomItemAsync(project.Id, item.Id, default))!.DrawingNumber);
        Assert.NotNull(approved.SyncTaskId);

        using var restored = await isolatedClient.PostAsJsonAsync($"{bomEndpoint}/batch-restore",
            new { itemIds = new[] { item.Id }, mode = "Original" });
        Assert.True(restored.IsSuccessStatusCode, await restored.Content.ReadAsStringAsync());
        Assert.Equal(MaterialCodeApplicationStatus.Approved,
            (await materials.FindMaterialCodeApplicationAsync(applicationId, default))!.Status);
    }
}
