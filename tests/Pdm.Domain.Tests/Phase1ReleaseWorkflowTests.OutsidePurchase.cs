using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    [Fact]
    public async Task OutsidePurchase_ReferencesAndMasterRows_FrozenAndAdditiveWithoutChangingDesign()
    {
        var (repository, _, items) = await SelectionFixtureAsync();
        UseTemporaryPreviewVault(repository);
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        await AddApprovedStandardMaterialAsync(materials, items[0].DrawingNumber, "M1", "B");
        await AddApprovedStandardMaterialAsync(materials, "01020909876", "M2", "B");
        var extra = Assert.Single(await materials.FindMaterialsByCodesAsync(["01020909876"], default));
        var service = new PdmWorkflowService(repository, new UnusedFileStorage(),
            new AtomicReleasePackagePublisher(TimeProvider.System, new RecordingPreviewConverter(TimeProvider.System), repository),
            TimeProvider.System, materialRepository: materials);
        var input = new OutsidePurchaseInput("customer", "备件", "售后",
            [new(items[0].Id, null, BomKind.Standard, 1), new(null, extra.Id, BomKind.Standard, 3)]);
        var versions = await repository.ListBomVersionsAsync(ProjectId, null, default);
        var draft = await service.SaveOutsidePurchaseAsync(ProjectId, null, input, "admin", UserRole.Administrator, default);
        Assert.False(draft.CreatesManufacturingBaseline);
        Assert.False(draft.LocksDocuments);
        Assert.Empty(BomReleaseLock.From(draft).ItemIds);
        Assert.All(draft.StandardBomSnapshot, row => Assert.DoesNotContain(items, item => item.Id == row.Id));
        var reviewing = await service.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        Assert.Equal("planned-outside-purchase", reviewing.WorkflowCode);
        AssertSubmitterSkipped(reviewing.ApprovalTasks.Single(t => t.Stage == ApprovalStage.MainDesigner));
        var pending = Assert.Single(reviewing.ApprovalTasks, t => t.Decision is null);
        Assert.Equal("mechanical-supervisor", pending.Assignee);
        Assert.Equal(pending.Id, Assert.Single(await PendingForAsync(repository, draft)).Id);
        Assert.Empty(PdmWorkflowService.ReviewVersions(reviewing));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.SaveOutsidePurchaseAsync(
            ProjectId, reviewing.Id, input, "admin", UserRole.Administrator, default));
        await service.WithdrawReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, "调整", default);
        draft = await service.SaveOutsidePurchaseAsync(ProjectId, draft.Id, input with
            { Items = [input.Items[0] with { Quantity = 2 }, input.Items[1]] }, "admin", UserRole.Administrator, default);
        var released = await PublishThroughAllStepsAsync(service, draft);
        Assert.Equal(ReleasePackageState.Published, released.State);
        Assert.Equal(2, released.PlannedOutsidePurchase!.Items.Count);
        Assert.Equal(2, released.PlannedOutsidePurchase.Items[0].Quantity);
        Assert.Single(Directory.GetFiles(released.PublishedPath!, "*.xlsx"));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(items),
            System.Text.Json.JsonSerializer.Serialize(await repository.GetBomAsync(ProjectId, BomKind.Standard, default)));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(versions),
            System.Text.Json.JsonSerializer.Serialize(await repository.ListBomVersionsAsync(ProjectId, null, default)));
        Assert.Empty(await repository.ListBomVersionsAsync(ProjectId, BomKind.NonStandard, default));
        await repository.CreateReleasePackageAsync(new ReleasePackage(Guid.NewGuid(), ProjectId, "BASE-NEW",
            ReleasePackageState.Published, null, "A", "", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)
            { Scope = ReleaseScope.StandardFormal, WholeSetMultiplier = 2, StandardBomSnapshot = [items[0]] }, default);
        var tracking = new U9ProcurementService(new InMemoryU9ProcurementRepository(), materials, repository,
            new InMemoryProjectPlanningRepository(), null!, null!, null!, TimeProvider.System);
        var rows = (await tracking.ListProjectAsync(ProjectId, "admin", UserRole.Administrator, default)).Items;
        Assert.Equal(items[0].Quantity * 2 + 2, rows.Where(row => row.MaterialCode == items[0].DrawingNumber).Sum(row => row.Quantity));
        Assert.Equal(3, Assert.Single(rows, row => row.MaterialCode == extra.MaterialCode).Quantity);
    }

    [Fact]
    public async Task OutsidePurchase_MixedKinds_OneReviewWithControlledDrawingAndNoProductionBatch()
    {
        var (repository, _, items) = await SelectionFixtureAsync();
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        await AddApprovedStandardMaterialAsync(materials, items[0].DrawingNumber, "M1", "B");
        var standard = Assert.Single(await materials.FindMaterialsByCodesAsync([items[0].DrawingNumber], default));
        var category = await materials.FindCategoryAsync("0204", default);
        var model = Guid.NewGuid();
        var detail = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "02040001234", "夹爪", 2, "001",
            "铝", "J", "V01", true) { SourceDocumentId = model };
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [detail], default);
        await materials.CreateMaterialAsync(standard with { Id = Guid.NewGuid(), Kind = MaterialKind.NonStandard,
            MaterialCode = detail.DrawingNumber, Name = detail.Name, U9ItemCode = detail.DrawingNumber, SourceBomItemId = detail.Id },
            category!, default);
        var electrical = standard with { Id = Guid.NewGuid(), MaterialCode = "01010001234", U9ItemCode = "01010001234",
            Kind = MaterialKind.Electrical, Name = "接触器" };
        await materials.CreateMaterialAsync(electrical, (await materials.FindCategoryAsync("0101", default))!, default);
        var service = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System,
            materialRepository: materials);
        var input = new OutsidePurchaseInput("repair", "", "", [new(items[0].Id, null, BomKind.Standard, 1),
            new(detail.Id, null, BomKind.NonStandard, 3), new(null, electrical.Id, BomKind.Electrical, 2)]);
        Task<ReleasePackage> Create() => service.SaveOutsidePurchaseAsync(ProjectId, null, input, "admin", UserRole.Administrator, default);
        var missing = await Assert.ThrowsAsync<PdmRuleException>(Create);
        Assert.Contains("受控发布图纸", missing.Message);
        var version = Guid.NewGuid();
        await repository.CreateReleasePackageAsync(new ReleasePackage(Guid.NewGuid(), ProjectId, "NS",
            ReleasePackageState.Published, null, "A", "", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)
            { Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [detail],
                VersionBindings = [new(Guid.NewGuid(), version, "V01", "file", true, DrawingModelDocumentId: model)] }, default);
        var draft = await Create();
        Assert.Equal(version, Assert.Single(draft.NonStandardBomSnapshot).OutsidePurchaseOrigin!.DrawingVersionId);
        var approved = await PublishThroughAllStepsAsync(service, draft);
        Assert.Equal(ReleasePackageState.Published, approved.State);
        Assert.Equal("planned-outside-purchase", approved.WorkflowCode);
        Assert.Equal(3, approved.PlannedOutsidePurchase!.Items.Count);
        var tracking = new U9ProcurementService(new InMemoryU9ProcurementRepository(), materials, repository,
            new InMemoryProjectPlanningRepository(), null!, null!, null!, TimeProvider.System);
        var result = await tracking.ListProjectAsync(ProjectId, "admin", UserRole.Administrator, default);
        Assert.Equal(3, result.Items.Count(row => row.ReleasePackageNumber == approved.Number && row.Manufacturing is null));
        Assert.Single(result.Items, row => row.Manufacturing is not null);
    }

    [Fact]
    public async Task OutsidePurchase_DeniesInvalidSourcesQuantitiesAndReasons()
    {
        var (repository, _, items) = await SelectionFixtureAsync();
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        await AddApprovedStandardMaterialAsync(materials, items[0].DrawingNumber, "M1", "B");
        var service = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(),
            TimeProvider.System, materialRepository: materials);
        var valid = new OutsidePurchaseInputLine(items[0].Id, null, BomKind.Standard, 1);
        var input = new OutsidePurchaseInput("loss", "", "", [valid]);
        Task<ReleasePackage> Create(OutsidePurchaseInput request) =>
            service.SaveOutsidePurchaseAsync(ProjectId, null, request, "admin", UserRole.Administrator, default);
        foreach (var bad in new[] { input with { ReasonCode = "other" }, input with { Items = [] },
            input with { Items = [valid, valid] }, input with { Items = [valid with { Quantity = 0 }] },
            input with { Items = [valid with { MaterialId = Guid.NewGuid() }] } })
            await Assert.ThrowsAsync<PdmRuleException>(() => Create(bad));
        await Assert.ThrowsAsync<PdmConflictException>(() => Create(input with { Items = [valid with { BomItemId = Guid.NewGuid() }] }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveOutsidePurchaseAsync(
            ProjectId, null, input, "mechanical-supervisor", UserRole.Approver, default));
    }
}
