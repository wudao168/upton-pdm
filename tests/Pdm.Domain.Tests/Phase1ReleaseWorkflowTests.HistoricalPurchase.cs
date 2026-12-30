using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    private static BomItem PurchaseHistoryItem(BomItem item, bool archived, bool phantom) => item with
    {
        Source = "U9History",
        IsSummaryQuantity = true,
        SourceQuantityState = new(null, item.Quantity, null)
        {
            History = new(Guid.NewGuid(), "001", "7", "02010007092", "A1", 1, item.DrawingNumber, item.Unit,
                item.Quantity, "[]", "", DateTimeOffset.UtcNow) { IsArchived = archived, IsPhantomPart = phantom }
        }
    };

    [Theory]
    [InlineData(true, false, "已归档")]
    [InlineData(false, true, "虚拟件")]
    [InlineData(true, true, "已归档、虚拟件")]
    public async Task HistoricalPurchase_OutsideBlocksRowAndBothMasterCodesWithoutBlockingOtherRows(
        bool archived, bool phantom, string label)
    {
        var (repository, _, items) = await SelectionFixtureAsync();
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        var modified = PurchaseHistoryItem(items[0], archived, phantom) with { DrawingNumber = "STD-REPLACED" };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [modified, items[1]], default);
        var codes = new[] { items[0].DrawingNumber, modified.DrawingNumber, items[1].DrawingNumber };
        foreach (var code in codes) await AddApprovedStandardMaterialAsync(materials, code, "M1", "B");
        var masters = (await materials.FindMaterialsByCodesAsync(codes, default)).ToDictionary(m => m.MaterialCode);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(),
            TimeProvider.System, materialRepository: materials);
        Task<ReleasePackage> Create(OutsidePurchaseInputLine line) => workflow.SaveOutsidePurchaseAsync(
            ProjectId, null, new("loss", "", "", [line]), "admin", UserRole.Administrator, default);
        foreach (var blocked in new OutsidePurchaseInputLine[]
        {
            new(modified.Id, null, BomKind.Standard, 1),
            new(null, masters[modified.DrawingNumber].Id, BomKind.Standard, 1),
            new(null, masters[items[0].DrawingNumber].Id, BomKind.Standard, 1)
        })
        {
            var error = await Assert.ThrowsAsync<PdmRuleException>(() => Create(blocked));
            Assert.Contains(label, error.Message);
        }
        var draft = await Create(new(items[1].Id, null, BomKind.Standard, 1));
        Assert.Equal(items[1].DrawingNumber, Assert.Single(draft.StandardBomSnapshot).DrawingNumber);
        Assert.Equal(2, (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).Count);

        var other = await repository.CreateProjectAsync(new("OTHER-HISTORY", "其他项目", "admin", "vault", "release"), "admin", default);
        var separate = await workflow.SaveOutsidePurchaseAsync(other.Id, null,
            new("loss", "", "", [new(null, masters[items[0].DrawingNumber].Id, BomKind.Standard, 1)]),
            "admin", UserRole.Administrator, default);
        Assert.Equal(items[0].DrawingNumber, Assert.Single(separate.StandardBomSnapshot).DrawingNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalPurchase_OutsideRechecksDraftAndApprovalAfterBaselineChange(bool submitted)
    {
        var (repository, _, items) = await SelectionFixtureAsync();
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        await AddApprovedStandardMaterialAsync(materials, items[0].DrawingNumber, "M1", "B");
        var master = Assert.Single(await materials.FindMaterialsByCodesAsync([items[0].DrawingNumber], default));
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(),
            TimeProvider.System, materialRepository: materials);
        var draft = await workflow.SaveOutsidePurchaseAsync(ProjectId, null,
            new("repair", "", "", [new(null, master.Id, BomKind.Standard, 1)]), "admin", UserRole.Administrator, default);
        Task<ReleasePackage> Submit() => workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        var reviewing = submitted ? await Submit() : null;
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [PurchaseHistoryItem(items[0], false, true), items[1]], default);
        if (reviewing is null)
            Assert.Contains("虚拟件", (await Assert.ThrowsAsync<PdmRuleException>(Submit)).Message);
        else
        {
            var task = Assert.Single(reviewing.ApprovalTasks, t => t.Decision is null);
            var error = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.DecideAsync(task.Id,
                task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default));
            Assert.Contains("虚拟件", error.Message);
        }
        Assert.Equal(reviewing?.State ?? draft.State, (await repository.FindReleasePackageAsync(draft.Id, default))!.State);
    }

    [Theory]
    [InlineData(ReleaseScope.StandardFormal)]
    [InlineData(ReleaseScope.StandardSupplement)]
    [InlineData(ReleaseScope.StandardLongLead)]
    public async Task HistoricalPurchase_RestrictedRowsNeverEnterDemandCreditTrackingOrDelivery(ReleaseScope scope)
    {
        var (repository, _, items) = await SelectionFixtureAsync();
        var project = (await repository.FindProjectAsync(ProjectId, default))!;
        var blocked = PurchaseHistoryItem(items[0], true, false) with { Quantity = 90 };
        var phantom = PurchaseHistoryItem(items[0] with { Id = Guid.NewGuid() }, false, true) with
            { DrawingNumber = items[1].DrawingNumber };
        var rows = new[] { blocked, phantom, items[1] };
        var now = DateTimeOffset.UtcNow;
        var package = new ReleasePackage(Guid.NewGuid(), ProjectId, "HISTORY-PURCHASE", ReleasePackageState.Published,
            null, "S-V01", "", [], now, now, null) { Scope = scope, StandardBomSnapshot = rows };

        var summary = BomReleaseAggregation.BuildForHistory(package, []);
        Assert.Equal(items[1].Quantity, Assert.Single(summary.PurchaseDemand).Quantity);
        Assert.Equal(items[1].Id, Assert.Single(Assert.Single(summary.ProductionStructure).SourceBomItemIds));
        Assert.Equal(items[1].Quantity, Assert.Single(ReleaseQuantityComparison.Build(package, BomKind.Standard, [])).NewDemand);
        Assert.Equal(items[1].Quantity, Assert.Single(BomSetReleaseCalculator.Calculate(ProjectId, BomKind.Standard, rows, 1, [])).Quantity);
        Assert.Equal(items[1].Id, Assert.Single(Assert.Single(UnreleasedMaterials.Demand(project, BomKind.Standard, rows, [], [])).SourceBomItemIds));
        Assert.Empty(BomReleaseAggregation.PriorQuantities([blocked, phantom], rows));
        var publisher = new AtomicReleasePackagePublisher(TimeProvider.System);
        await Assert.ThrowsAsync<PdmRuleException>(() => publisher.PrepareAsync(package, project, default));

        await repository.CreateReleasePackageAsync(package, default);
        var tracking = new U9ProcurementService(new InMemoryU9ProcurementRepository(), new InMemoryMaterialRepository(TimeProvider.System),
            repository, new InMemoryProjectPlanningRepository(), null!, null!, null!, TimeProvider.System);
        var observed = await tracking.ListProjectAsync(ProjectId, "admin", UserRole.Administrator, default);
        Assert.Equal(items[1].Quantity, Assert.Single(observed.Items, line => line.ReleasePackageNumber == package.Number).Quantity);
    }
}
