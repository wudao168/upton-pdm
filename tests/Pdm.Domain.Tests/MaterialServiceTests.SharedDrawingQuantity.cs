using System.Collections.Concurrent;
using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class MaterialServiceTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void SharedDrawing_PendingCopiesOfOneDrawingAreIndependentBeforeCodesAreAllocated(int sets)
    {
        var original = OriginalForCopy();
        var prior = SharedDrawingPackage([original], sets) with { Scope = ReleaseScope.NonStandardWithDrawing };
        var next = original with { Quantity = original.Quantity + 1 };
        var first = NewMaterialCopy(original) with { Quantity = 4, CopiedFromReleasePackageId = prior.Id };
        var second = NewMaterialCopy(original) with { Quantity = 5, HeatTreatment = "淬火", CopiedFromReleasePackageId = prior.Id };
        var draft = SharedDrawingPackage([next, first, second], sets) with { State = ReleasePackageState.Draft, PublishedAt = null };

        var summary = BomSummaryProjection.Group(draft.NonStandardBomSnapshot);
        Assert.Equal(3, summary.Count);
        var comparison = ReleaseQuantityComparison.Build(draft, BomKind.NonStandard, [prior]);
        Assert.Equal(3, comparison.Count);
        var demand = ProductionDrawingQuantities.Build(draft, [prior]).ToDictionary(row => Assert.Single(row.SourceBomItemIds));
        Assert.Equal(sets, demand[original.Id].NetIssueQuantity);
        Assert.Equal(4 * sets, demand[first.Id].NetIssueQuantity);
        Assert.Equal(5 * sets, demand[second.Id].NetIssueQuantity);
        Assert.Equal(10 * sets, demand.Values.Sum(row => row.NetIssueQuantity));
        Assert.Throws<PdmConflictException>(() => BomReleaseAggregation.BuildForHistory(draft, [prior]));
    }

    [Fact]
    public async Task SharedDrawing_FinalApprovalLinksOneCodePerCopyAndReplaysWithoutDuplicateU9Tasks()
    {
        var service = CreateService(out var materials, out var repository, out var u9);
        var original = OriginalForCopy();
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [original], default);
        var parent = Assert.Single(await service.EnsureNonStandardMaterialsAsync(ProjectId, [original.Id], "admin", UserRole.Administrator, default));
        original = await repository.UpdateBomMaterialCodeAsync(ProjectId, original.Id, parent.MaterialCode, default);
        var prior = SharedDrawingPackage([original], 2) with { Scope = ReleaseScope.NonStandardWithDrawing };
        var updated = original with { Quantity = 3 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [updated], default);
        Task<BomItem> Append(string heat, int units) =>
            repository.AppendMaterialCopyAsync(NewMaterialCopy(updated) with
            {
                CopiedFromReleasePackageId = prior.Id, HeatTreatment = heat, Quantity = units
            }, updated, "admin", default);
        var first = await Append("时效", 4);
        var second = await Append("淬火", 5);
        var unselected = await Append("调质", 10);
        var copyIds = new[] { first.Id, second.Id };
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyForMaterialCodesAsync(
            new(ProjectId, copyIds), "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.LinkBomMaterialsAsync(
            ProjectId, copyIds, parent.Id, "admin", UserRole.Administrator, default));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(ProjectId, null, default));
        foreach (var id in copyIds) Assert.Null(await materials.FindMaterialBySourceBomItemAsync(id, default));

        var project = (await repository.FindProjectAsync(ProjectId, default))!;
        var session = Guid.NewGuid();
        var drawing = await repository.RegisterDocumentAsync(new(ProjectId, "QA-SHARED", "安装板工程图", "QA-SHARED.SLDDRW", DocumentKind.Drawing), "admin", default);
        drawing = await repository.CheckoutAsync(drawing.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
        var frozen = Assert.IsType<DocumentVersion>((await repository.CheckInVersionAsync(drawing.Id, "admin", session,
            ArchiveBatchTests.Commit(project, drawing, ArchiveBatchTests.Node(drawing), 'A'), default)).Version);
        var drawings = new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
        {
            [drawing.Id] = new(frozen.Id, frozen.Sha256, new Dictionary<string, string>(), [original.Id]) { LinkedOriginal = true }
        };
        foreach (var id in copyIds)
            drawings[MaterialCopyDelivery.VariantId(drawing.Id, id)] = new(frozen.Id, frozen.Sha256, new Dictionary<string, string>(), [id])
                { DrawingDocumentId = drawing.Id, StrictMaterialCopy = true };
        var draft = SharedDrawingPackage([updated, first, second], 2);
        var approved = draft with
        {
            State = ReleasePackageState.Publishing, PublishedAt = null,
            VersionBindings = [new(drawing.Id, frozen.Id, frozen.Revision.Display, frozen.Sha256, true,
                RequiresPromotion: false, DrawingModelDocumentId: original.SourceDocumentId)],
            PdfTitleBlockSnapshot = new([], drawings),
            ApprovalTasks = [new(Guid.NewGuid(), draft.Id, ApprovalStage.Approval, "admin", "admin", ApprovalDecision.Approved, "通过", DateTimeOffset.UtcNow)]
        };
        var packages = (ConcurrentDictionary<Guid, ReleasePackage>)typeof(InMemoryPdmRepository)
            .GetField("packages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;
        packages[prior.Id] = prior;
        packages[approved.Id] = approved;
        var publisher = new MaterialPreparationPublisher();
        var workflow = new PdmWorkflowService(repository, null!, publisher, TimeProvider.System, materialRepository: materials, materialService: service);
        // 料号准备后中断，模拟工作 BOM 已写入、审批快照需重放的恢复场景。
        async Task<ReleasePackage> Prepare()
        {
            var interrupted = await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.ResumePublishAsync(approved.Id, default));
            Assert.Equal("Stop after material preparation", interrupted.Message);
            return Assert.IsType<ReleasePackage>(publisher.Package);
        }
        var ready = await Prepare();
        packages[approved.Id] = approved;
        var retried = await Prepare();
        Assert.Equal(ready.NonStandardBomSnapshot.Select(row => row.DrawingNumber), retried.NonStandardBomSnapshot.Select(row => row.DrawingNumber));
        Assert.Equal(3, retried.NonStandardBomSnapshot.Select(row => row.DrawingNumber).Distinct().Count());
        Assert.Equal(parent.MaterialCode, retried.NonStandardBomSnapshot[0].DrawingNumber);
        Assert.Null(await materials.FindMaterialBySourceBomItemAsync(unselected.Id, default));
        var tasks = await materials.ListSyncTasksAsync(default);
        Assert.Equal(3, tasks.Count);
        foreach (var row in retried.NonStandardBomSnapshot)
        {
            var linked = Assert.IsType<PdmMaterial>(await materials.FindMaterialBySourceBomItemAsync(row.Id, default));
            Assert.Equal(MaterialApprovalStatus.Approved, linked.ApprovalStatus);
            Assert.Equal(row.Id, linked.SourceBomItemId);
            Assert.Equal(row.DrawingNumber, linked.MaterialCode);
            Assert.Equal(row.DrawingNumber, (await repository.FindBomItemAsync(ProjectId, row.Id, default))!.DrawingNumber);
            Assert.Equal(row.DrawingNumber, Assert.Single(retried.MechanicalBomSnapshot, item => item.Id == row.Id).DrawingNumber);
            var task = Assert.Single(tasks, entry => entry.MaterialId == linked.Id);
            Assert.Equal(MaterialSyncStatus.PreviewReady, task.Status);
            Assert.Contains(row.DrawingNumber, task.PayloadJson);
        }
        Assert.Empty(u9.LastPostPath);
        var changes = BomReleaseAggregation.BuildForHistory(retried, [prior]);
        Assert.Equal([6m, 8m, 10m], changes.ProductionStructure.Select(row => row.Quantity).Order());
        Assert.Equal([2m, 8m, 10m], changes.PurchaseDemand.Select(row => row.Quantity).Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedDrawing_ManufacturingAndU9DemandRemainSeparateAcrossSupplements(bool withProduction)
    {
        _ = CreateService(out var materials, out var repository, out _);
        const int sets = 3;
        var timestamp = DateTimeOffset.UtcNow.AddDays(-1);
        var original = OriginalForCopy() with { DrawingNumber = "02041000101" };
        var prior = SharedDrawingPackage([original], sets) with { Scope = ReleaseScope.NonStandardWithDrawing, PublishedAt = timestamp };
        var first = NewMaterialCopy(original) with
        {
            DrawingNumber = "02041000102", Quantity = 4, CopiedFromReleasePackageId = prior.Id
        };
        var second = NewMaterialCopy(original) with
        {
            DrawingNumber = "02041000103", Quantity = 5, HeatTreatment = "淬火", CopiedFromReleasePackageId = prior.Id
        };
        var updated = original with { Quantity = 3 };
        var joint = SharedDrawingPackage([updated, first, second], sets) with { PublishedAt = timestamp.AddMinutes(1) };
        var later = SharedDrawingPackage([updated, first with { Quantity = 6 }, second], sets) with
        {
            PublishedAt = timestamp.AddMinutes(2), SelectedBomItemIds = [first.Id]
        };
        var noIncrease = SharedDrawingPackage(later.NonStandardBomSnapshot.Select(row => row with { Revision = "C" }).ToArray(), sets)
            with { PublishedAt = timestamp.AddMinutes(3) };
        var history = new[] { prior, joint, later, noIncrease };
        foreach (var package in history) await repository.CreateReleasePackageAsync(package, default);
        var jointDemand = BomReleaseAggregation.BuildForHistory(joint, history).PurchaseDemand
            .ToDictionary(line => Assert.Single(line.SourceBomItemIds));
        Assert.Equal(3, jointDemand.Count);
        Assert.Equal(3, jointDemand[original.Id].Quantity);
        Assert.Equal(12, jointDemand[first.Id].Quantity);
        Assert.Equal(15, jointDemand[second.Id].Quantity);
        var extra = Assert.Single(BomReleaseAggregation.BuildForHistory(later, history).PurchaseDemand);
        Assert.Equal(first.DrawingNumber, extra.MaterialCode);
        Assert.Equal(6, extra.Quantity);
        Assert.Empty(BomReleaseAggregation.BuildForHistory(noIncrease, history).PurchaseDemand);

        var store = new InMemoryProductionTrackingStore(timestamp.AddDays(-1));
        var tracking = new U9ProcurementService(new InMemoryU9ProcurementRepository(), materials, repository,
            new InMemoryProjectPlanningRepository(), null!, null!, null!, TimeProvider.System,
            withProduction ? new ProductionTrackingService(repository, store, TimeProvider.System, null!) : null);
        for (var round = 0; round < 2; ++round)
        {
            var items = (await tracking.ListProjectAsync(ProjectId, "admin", UserRole.Administrator, default)).Items;
            Assert.All(items, item => Assert.NotNull(item.Manufacturing));
            var totals = items.GroupBy(row => row.MaterialCode).ToDictionary(group => group.Key, group => group.Sum(row => row.Quantity));
            Assert.Equal(3, totals.Count);
            Assert.Equal(9, totals[original.DrawingNumber]);
            Assert.Equal(18, totals[first.DrawingNumber]);
            Assert.Equal(15, totals[second.DrawingNumber]);
            Assert.Equal(42, items.Sum(row => row.Quantity));
        }
    }

    private static ReleasePackage SharedDrawingPackage(BomItem[] items, int sets)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        return new(id, ProjectId, $"RP-{id:N}", ReleasePackageState.Published, null, "B", "B", [], now, now, null)
        {
            Scope = ReleaseScope.NonStandardSupplement, WholeSetMultiplier = sets,
            NonStandardBomSnapshot = items, MechanicalBomSnapshot = items,
            SelectedBomItemIds = items.Select(item => item.Id).ToArray()
        };
    }
}
