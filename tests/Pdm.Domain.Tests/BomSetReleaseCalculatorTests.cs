using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomSetReleaseCalculatorTests
{
    private static readonly Guid ProjectId = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardLongLead, ReleaseScope.StandardFormal, ReleaseScope.StandardSupplement)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardLongLead, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardSupplement)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalLongLead, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement)]
    public void EarlyCreditCarriesAcrossConfigurationsAndOnlyTheUncoveredBalanceIsIssued(
        BomKind kind, ReleaseScope earlyScope, ReleaseScope formalScope, ReleaseScope supplementScope)
    {
        var item = Item("SHARED", 2, kind);
        var early = Package(1, earlyScope, kind, [item with { Quantity = 5, Unit = "个" }]);
        var first = BomSetReleaseCalculator.Calculate(ProjectId, kind, [item], 1, [early]);
        var line = Assert.Single(first);
        Assert.Equal((2m, 2m, 0m, 5m), (line.TargetQuantity, line.CreditedQuantity, line.Quantity, line.PublishedQuantity));
        var initial = Configured(Package(2, formalScope, kind, [item]), first, new() { [item.Id] = 5 });
        var consumed = Assert.Single(ReleaseQuantityComparison.Build(initial, kind, [early, initial]));
        Assert.Equal((5m, 5m, 0m, 0m), (consumed.TargetQuantity, consumed.EarlyReleasedCredit, consumed.NewDemand, consumed.ReducedDemand));
        Assert.Empty(BomReleaseAggregation.BuildForHistory(initial, [early]).PurchaseDemand);

        // 第二种配置改为每套 3 件，原来 1 套仍按 2 件冻结。预发的 5 件扣完后只补 3 件。
        var updated = item with { Quantity = 3, Revision = "B" };
        var second = BomSetReleaseCalculator.Calculate(ProjectId, kind, [updated], 2, [initial, early]);
        var next = Assert.Single(second);
        Assert.Equal((6m, 8m, 5m, 3m), (next.BatchQuantity, next.TargetQuantity, next.CreditedQuantity, next.Quantity));
        var changed = Configured(Package(3, supplementScope, kind, [updated]), second, new() { [item.Id] = 8 }, 2);
        var summary = BomReleaseAggregation.BuildForHistory(changed, [early, initial, changed]);
        Assert.Equal(8, Assert.Single(summary.ProductionStructure).Quantity);
        Assert.Equal(3, Assert.Single(summary.PurchaseDemand).Quantity);
        Assert.Equal(3, Assert.Single(BomReleaseAggregation.Build(changed).PurchaseDemand).Quantity);
        Assert.Equal(3, Assert.Single(summary.DemandChanges).NewDemand);
        Assert.Equal(8, BomSetReleaseCalculator.PublishedQuantities(ProjectId, kind, [updated], [initial, early, changed])["SHARED|001"]);
        if (kind == BomKind.NonStandard)
        {
            var drawing = Assert.Single(ProductionDrawingQuantities.Build(changed, [early, initial]));
            Assert.Equal((8m, 5m, 3m), (drawing.TotalQuantity, drawing.PriorReleasedQuantity, drawing.NetIssueQuantity));
            Assert.Equal((3m, 2), (drawing.SingleSetQuantity, drawing.WholeSetMultiplier));
        }
    }

    [Fact]
    public async Task ProcurementRetainsOnlyUncoveredEarlyMaterialsAndUsesActualFrozenDemand()
    {
        var time = TimeProvider.System;
        var repository = BusinessTestRepository.Create(time);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        var first = Item("FROZEN", 2) with { ProjectId = project.Id };
        var other = Item("PENDING", 5) with { ProjectId = project.Id };
        var early = Package(1, ReleaseScope.StandardLongLead, BomKind.Standard, [first, other]) with { ProjectId = project.Id };
        var preview = BomSetReleaseCalculator.Calculate(project.Id, BomKind.Standard, [first], 2, [early]);
        var formal = Configured(Package(2, ReleaseScope.StandardFormal, BomKind.Standard, [first]), preview,
            new() { [first.Id] = 4 }, 2) with { ProjectId = project.Id };
        await repository.CreateReleasePackageAsync(early, default);
        await repository.CreateReleasePackageAsync(formal, default);
        var service = new U9ProcurementService(new InMemoryU9ProcurementRepository(), new InMemoryMaterialRepository(time),
            repository, new InMemoryProjectPlanningRepository(), null!, null!, null!, time);
        var result = await service.ListProjectAsync(project.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(new decimal?[] { 4, 5 }, result.Items.Select(row => row.Quantity).Order().ToArray());
    }

    [Fact]
    public void FullProjectDemandAddsRemainingConfigurationsUsingFrozenQuantitiesForEarlierBatches()
    {
        var shared = Item("A", 2);
        var extra = Item("B", 1);
        var preview = BomSetReleaseCalculator.Calculate(ProjectId, BomKind.Standard, [shared], 1, []);
        var first = Configured(Package(1, ReleaseScope.StandardFormal, BomKind.Standard, [shared]), preview,
            new() { [shared.Id] = 2 });
        var settings = new BomSetConfigurations(2, 5, [
            new(first.SetSelection!.Configuration!.ConfigurationId, "甲", 3, [new(shared.Id, 3)]),
            new(Guid.NewGuid(), "乙", 2, [new(shared.Id, 4), new(extra.Id, 1)])
        ], "BOM");
        var rows = BomSetReleaseCalculator.ProjectDemand(ProjectId, BomKind.Standard, [shared, extra], settings,
            [first, first]).ToDictionary(line => line.MaterialCode);
        Assert.Equal((16m, 2m, 14m), (rows["A"].TargetQuantity, rows["A"].PublishedQuantity, rows["A"].Quantity));
        Assert.Equal(2, rows["B"].Quantity);
        Assert.Throws<PdmConflictException>(() =>
            BomSetReleaseCalculator.ProjectDemand(ProjectId, BomKind.Standard, [shared], settings, [first]));
    }

    [Fact]
    public void IndependentPublicationAndDeferredEarlyItemsAreCreditedOncePerMaterialAndUnit()
    {
        var first = Item("A", 2);
        var second = Item("A", 1);
        var box = Item("A", 3) with { Unit = "004" };
        var other = Item("B", 4);
        var early = Package(1, ReleaseScope.StandardLongLead, BomKind.Standard, [first, other]);
        var formal = Package(2, ReleaseScope.StandardFormal, BomKind.Standard, [first]) with { WholeSetMultiplier = 2 };
        var independent = Package(3, ReleaseScope.StandardSupplement, BomKind.Standard, [first, second]) with { WholeSetMultiplier = 2 };
        ReleasePackage[] history = [early, formal, independent, independent,
            early with { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() },
            early with { Id = Guid.NewGuid(), State = ReleasePackageState.Rejected },
            early with { Id = Guid.NewGuid(), State = ReleasePackageState.Approval },
            early with { Id = Guid.NewGuid(), PublishedAt = null },
            early with { Id = Guid.NewGuid(), Scope = ReleaseScope.ElectricalLongLead },
            early with { Id = Guid.NewGuid(), Scope = ReleaseScope.PlannedOutsidePurchase }];
        var rows = BomSetReleaseCalculator.Calculate(ProjectId, BomKind.Standard, [first, second, box, other], 3, history)
            .ToDictionary(row => row.MaterialKey);
        Assert.Equal(3, rows.Count);
        Assert.Equal((9m, 6m, 2m, 1m), Quantities(rows["A|001"]));
        Assert.Equal(2, rows["A|001"].SourceBomItemIds.Count);
        Assert.Equal((9m, 0m, 0m, 9m), Quantities(rows["A|004"]));
        Assert.Equal((12m, 4m, 4m, 4m), Quantities(rows["B|001"]));
    }

    [Fact]
    public void SupplementReservesOnlySelectedIncreasesAndKeepsEachUnnumberedCopySeparate()
    {
        const BomKind kind = BomKind.NonStandard;
        var original = Item("02041000316", 2, kind);
        var copy = Item("", 1, kind) with { CopiedFromBomItemId = original.Id };
        var unchanged = Item("02041000315", 2, kind);
        var other = Item("OTHER", 2, kind);
        var later = Item("", 1, kind) with { CopiedFromBomItemId = original.Id };
        var first = Package(1, ReleaseScope.NonStandardWithDrawing, kind,
            [original with { Quantity = 1 }, unchanged, other with { Quantity = 1 }]);
        var supplement = Package(2, ReleaseScope.NonStandardSupplement, kind,
            [original, copy, unchanged with { Revision = "B" }, other with { Quantity = 1 }]) with
        {
            SelectedBomItemIds = [original.Id, copy.Id, unchanged.Id],
            State = ReleasePackageState.ProcessReview, PublishedAt = null
        };
        BomItem[] current = [original, copy, unchanged, other, later];
        var settings = new BomSetConfigurations(1, 1, [new(Guid.NewGuid(), "标准配置", 1,
            current.Select(item => new BomSetConfigurationItem(item.Id, item.Quantity)).ToArray())], "BOM");
        var rows = BomSetReleaseCalculator.ProjectDemand(ProjectId, kind, current, settings, [supplement, first, supplement])
            .ToDictionary(row => row.SourceBomItemIds.Single());
        Assert.Equal((2m, 1m, 1m, 0m), Quantities(rows[original.Id]));
        Assert.Equal((1m, 0m, 1m, 0m), Quantities(rows[copy.Id]));
        Assert.Equal((2m, 2m, 0m, 0m), Quantities(rows[unchanged.Id]));
        Assert.Equal((2m, 1m, 0m, 1m), Quantities(rows[other.Id]));
        Assert.Equal((1m, 0m, 0m, 1m), Quantities(rows[later.Id]));
        var assigned = copy with { DrawingNumber = "COPY-2" };
        var line = Assert.Single(BomSetReleaseCalculator.Calculate(ProjectId, kind, [assigned], 1, [first, supplement]));
        Assert.Equal((1m, 0m, 1m, 0m), Quantities(line));
    }

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardLongLead, ReleaseScope.StandardFormal)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardLongLead, ReleaseScope.NonStandardWithDrawing)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalLongLead, ReleaseScope.ElectricalFormal)]
    public void ActiveQuantitiesFollowStateAndFrozenMultiplierWithoutReusingEarlyCredit(
        BomKind kind, ReleaseScope earlyScope, ReleaseScope formalScope)
    {
        var item = Item("SHARED", 3, kind);
        var early = Package(1, earlyScope, kind, [item with { Quantity = 2, Unit = "个" }]);
        var review = Package(2, formalScope, kind, [item]) with
        {
            State = ReleasePackageState.Approval, PublishedAt = null, WholeSetMultiplier = 2
        };
        BomSetReleaseLine Line(params ReleasePackage[] packages) =>
            Assert.Single(BomSetReleaseCalculator.Calculate(ProjectId, kind, [item], 3, [early, .. packages]));
        foreach (var state in BomReleaseLock.ActiveStates)
            Assert.Equal((9m, 2m, 4m, 3m), Quantities(Line(review with { State = state })));
        foreach (var state in new[] { ReleasePackageState.Draft, ReleasePackageState.Rejected, ReleasePackageState.PublishFailed })
            Assert.Equal((9m, 2m, 0m, 7m), Quantities(Line(review with { State = state })));
        Assert.Equal((9m, 6m, 0m, 3m), Quantities(Line(review with { State = ReleasePackageState.Published, PublishedAt = Start.AddMinutes(3) })));
        var partial = early with { Id = Guid.NewGuid(), State = ReleasePackageState.Publishing, PublishedAt = null };
        Assert.Equal((9m, 2m, 4m, 3m), Quantities(Line(partial, partial, partial with { Id = Guid.NewGuid() },
            partial with { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() },
            partial with { Id = Guid.NewGuid(), Scope = ReleaseScope.PlannedOutsidePurchase })));
        var small = Assert.Single(BomSetReleaseCalculator.Calculate(ProjectId, kind, [item], 1, [early, review]));
        Assert.Equal((3m, 2m, 4m, 0m), Quantities(small));
    }

    [Fact]
    public void ConfiguredReviewUsesFrozenNetQuantityAndDoesNotCountItsSetsAsPublished()
    {
        var item = Item("PART", 2);
        var early = Package(1, ReleaseScope.StandardLongLead, item.Kind, [item with { Quantity = 5 }]);
        var first = Configured(Package(2, ReleaseScope.StandardFormal, item.Kind, [item]),
            BomSetReleaseCalculator.Calculate(ProjectId, item.Kind, [item], 1, [early]), new() { [item.Id] = 5 });
        var current = item with { Quantity = 3 };
        var preview = BomSetReleaseCalculator.Calculate(ProjectId, item.Kind, [current], 2, [early, first]);
        var review = Configured(Package(3, ReleaseScope.StandardSupplement, item.Kind, [current]), preview,
            new() { [item.Id] = 8 }, 2) with { PublishedAt = null, State = ReleasePackageState.Approval };
        var settings = new BomSetConfigurations(2, 4, [new(first.SetSelection!.Configuration!.ConfigurationId,
            "配置", 4, [new(item.Id, 3)])], "BOM");
        var demand = Assert.Single(BomSetReleaseCalculator.ProjectDemand(ProjectId, item.Kind,
            [current], settings, [early, first, review]));
        Assert.Equal((11m, 5m, 3m, 3m), Quantities(demand));
        var next = Assert.Single(BomSetReleaseCalculator.Calculate(ProjectId, item.Kind, [current], 2, [early, first, review]));
        Assert.Equal((8m, 5m, 3m, 0m), Quantities(next));
        Assert.Equal((6m, 5m), (next.BatchQuantity, next.CreditedQuantity));
    }

    [Fact]
    public void MaterialChangeWithCarriedInstancesUsesFrozenTotalAndHistoricalBaselineOnlyOnce()
    {
        var item = Item("SHARED", 4);
        var retained = Item("shared", 3);
        var carried = Item("CARRIED", 5);
        var previous = new BomVersion(Guid.NewGuid(), ProjectId, item.Kind, 1, "V01", BomVersionState.Released,
            null, null, null, null, null, [item with { Quantity = 2 }, retained], "qa", Start, "qa", Start, Start)
            { WholeSetMultiplier = 2 };
        var early = Package(1, ReleaseScope.StandardLongLead, item.Kind, [item]);
        var review = Package(2, ReleaseScope.StandardSupplement, item.Kind, [item, retained, carried]) with
        {
            SelectedBomItemIds = [item.Id], State = ReleasePackageState.Approval, PublishedAt = null,
            SetSelection = new ReleaseSetSelection(2, 2, 0, null)
            {
                DemandQuantities = new Dictionary<Guid, decimal> { [item.Id] = 7, [retained.Id] = 6, [carried.Id] = 9 }
            }
        };
        var rows = BomSetReleaseCalculator.Calculate(ProjectId, item.Kind, [item, retained, carried], 2,
            [early, review], previous).ToDictionary(row => row.MaterialCode);
        Assert.Equal((14m, 10m, 3m, 1m), Quantities(rows["SHARED"]));
        Assert.Equal((10m, 0m, 0m, 10m), Quantities(rows["CARRIED"]));
        Assert.DoesNotContain("InReviewQuantity", System.Text.Json.JsonSerializer.Serialize(rows["CARRIED"]));
    }

    [Fact]
    public void LaterMaterialOnlyChangePreservesDeferredAndAttributeOnlyDemandAndReducesFromTheFrozenTotal()
    {
        var retained = Item("R", 2);
        var altered = Item("A", 1);
        var removed = Item("D", 3);
        BomItem[] original = [retained, altered, removed];
        var first = BomSetReleaseCalculator.Calculate(ProjectId, BomKind.Standard, original, 4, []);
        var initial = Configured(Package(1, ReleaseScope.StandardFormal, BomKind.Standard, original), first,
            new() { [retained.Id] = 8, [altered.Id] = 4, [removed.Id] = 12 }, 4);
        var supplement = Package(2, ReleaseScope.StandardSupplement, BomKind.Standard,
            [retained with { Revision = "B" }, altered with { Quantity = 2 }]) with
        {
            SetSelection = new ReleaseSetSelection(4, 4, 0, initial.Id)
            {
                DemandQuantities = new Dictionary<Guid, decimal> { [retained.Id] = 8, [altered.Id] = 2 }
            },
            ConfirmedRemovedBomItemIds = [removed.Id]
        };
        var summary = BomReleaseAggregation.BuildForHistory(supplement, [initial]);
        Assert.Empty(summary.PurchaseDemand);
        var changes = summary.DemandChanges.ToDictionary(row => row.MaterialCode);
        Assert.Equal(0, changes["R"].DemandChange);
        Assert.Equal(2, changes["A"].ReducedDemand);
        Assert.Equal(12, changes["D"].ReducedDemand);
        var totals = BomSetReleaseCalculator.PublishedQuantities(ProjectId, BomKind.Standard, original, [initial, supplement]);
        Assert.Equal(8, totals["R|001"]);
        Assert.Equal(2, totals["A|001"]);
        Assert.DoesNotContain("D|001", totals.Keys);
    }

    [Fact]
    public void ACodeAssignedAfterPreviewResolvesByFrozenInstanceAndRetainsPriorBatchQuantity()
    {
        var left = Item("", 2, BomKind.NonStandard);
        var right = Item("", 3, BomKind.NonStandard) with { CopiedFromBomItemId = left.Id };
        var rows = BomSetReleaseCalculator.Calculate(ProjectId, BomKind.NonStandard, [left, right], 1, []);
        Assert.Equal(2, rows.Count);
        var numbered = left with { DrawingNumber = "NS-1" };
        var copy = right with { DrawingNumber = "NS-2" };
        var frozen = Configured(Package(1, ReleaseScope.NonStandardWithDrawing, BomKind.NonStandard, [numbered, copy]),
            rows, new() { [left.Id] = 2, [right.Id] = 3 });
        var demand = BomReleaseAggregation.Build(frozen).PurchaseDemand.ToDictionary(row => row.MaterialCode);
        Assert.Equal(2, demand["NS-1"].Quantity);
        Assert.Equal(3, demand["NS-2"].Quantity);
        var preview = Assert.Single(BomSetReleaseCalculator.Calculate(ProjectId, BomKind.NonStandard, [copy], 1, [frozen]));
        Assert.Equal((6m, 3m, 3m), (preview.TargetQuantity, preview.PublishedQuantity, preview.Quantity));
    }

    private static (decimal Target, decimal Published, decimal InReview, decimal Pending) Quantities(BomSetReleaseLine row) =>
        (row.TargetQuantity, row.PublishedQuantity, row.InReviewQuantity, row.Quantity);

    private static BomItem Item(string code, decimal quantity, BomKind kind = BomKind.Standard) =>
        new(Guid.NewGuid(), ProjectId, kind, 1, code, "测试物料", quantity, "001", null, null, "A", true);

    private static ReleasePackage Package(int index, ReleaseScope scope, BomKind kind, IReadOnlyList<BomItem> items) =>
        new(Guid.NewGuid(), ProjectId, $"RP-{index}", ReleasePackageState.Published, null, "M", "E", [],
            Start.AddMinutes(index), Start.AddMinutes(index), null)
        {
            Scope = scope,
            StandardBomSnapshot = kind == BomKind.Standard ? items : [],
            NonStandardBomSnapshot = kind == BomKind.NonStandard ? items : [],
            ElectricalBomSnapshot = kind == BomKind.Electrical ? items : []
        };

    private static ReleasePackage Configured(ReleasePackage package, IReadOnlyList<BomSetReleaseLine> rows,
        Dictionary<Guid, decimal> demand, int sets = 1) => package with
    {
        SetSelection = new ReleaseSetSelection(5, 0, sets, null)
        {
            Configuration = new BomSetReleaseSnapshot(Guid.NewGuid(), "配置", 1, "BOM", "预览", [], rows),
            DemandQuantities = demand
        }
    };
}
