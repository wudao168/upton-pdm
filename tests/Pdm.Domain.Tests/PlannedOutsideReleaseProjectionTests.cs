using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Pdm.Domain.Tests;

public sealed class PlannedOutsideReleaseProjectionTests
{
    private static readonly ReleaseChangeReasonSelection Repair = new("Other", "custom-repair-replacement", "计划外", "维修更换");
    private static readonly ReleaseChangeReasonSelection Reorder = new("Other", "custom-loss-reorder", "计划外", "丢失补订");
    private static readonly ReleaseChangeReasonSelection Design = new("DesignIssue", "Change", "设计原因", "设计变更");

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardFormal, ReleaseScope.StandardSupplement)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardSupplement)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement)]
    public void CompletedPlansRecordActualBatchQuantitiesAndKeepUnchangedDesignQuantity(BomKind kind, ReleaseScope formalScope,
        ReleaseScope supplementScope)
    {
        var original = Item("A", 10, kind);
        var unchanged = Item("B", 5, kind, original.ProjectId);
        var repair = original with { Quantity = 12 };
        var reorder = repair with { Quantity = 13 };
        var formal = Package(1, formalScope, [original, unchanged], multiplier: 2);
        var first = Package(2, supplementScope, [repair, unchanged], [repair.Id], [Repair], 2);
        var second = Package(3, supplementScope, [reorder, unchanged], [reorder.Id], [Reorder], 2);
        var pending = Package(4, supplementScope, [reorder, unchanged], [unchanged.Id], [Repair], 2)
            with { State = ReleasePackageState.Approval };

        var item = Assert.Single(PlannedOutsideReleaseProjection.Build([pending, second, formal, first], [reorder, unchanged]));

        Assert.Equal(reorder.Id, item.BomItemId);
        Assert.Equal(10m, item.DesignQuantity);
        Assert.Equal([(second.Number, "丢失补订", 2m), (first.Number, "维修更换", 4m)],
            item.Releases.Select(record => (record.PackageNumber, record.Reason, record.PublishedQuantity!.Value)));
    }

    [Fact]
    public void NewTemporaryMaterialKeepsZeroDesignQuantityWhileCurrentEditsRequireReview()
    {
        var original = Item("A", 10);
        var oneOff = Item("SPARE", 2, project: original.ProjectId);
        var formal = Package(1, ReleaseScope.StandardFormal, [original]);
        var other = Package(2, ReleaseScope.StandardSupplement, [original, oneOff], [oneOff.Id], [Repair]);

        var onlyOutside = Assert.Single(PlannedOutsideReleaseProjection.Build([formal, other], [original, oneOff]));
        Assert.Equal(0m, onlyOutside.DesignQuantity);
        Assert.Equal(2m, Assert.Single(onlyOutside.Releases).PublishedQuantity);

        var edited = oneOff with { Quantity = 3 };
        Assert.Null(Assert.Single(PlannedOutsideReleaseProjection.Build([formal, other], [original, edited])).DesignQuantity);
        var regular = Package(3, ReleaseScope.StandardSupplement, [original, oneOff], [oneOff.Id], [Design]);
        Assert.Null(Assert.Single(PlannedOutsideReleaseProjection.Build([formal, other, regular], [original, oneOff])).DesignQuantity);
    }

    [Fact]
    public void ExactSelectedAndCarriedRowsRemainSeparateEvenIfLegacyTrackingIdentityIsShared()
    {
        var original = Item("A", 10);
        var carried = original with { Id = Guid.NewGuid(), DrawingNumber = "B", Quantity = 5 };
        var updated = original with { Quantity = 12 };
        var formal = Package(1, ReleaseScope.StandardFormal, [original, carried]);
        var outside = Package(2, ReleaseScope.StandardSupplement, [updated, carried], [original.Id], [Repair]);
        var item = Assert.Single(PlannedOutsideReleaseProjection.Build([formal, outside], [updated, carried]));

        Assert.Equal(original.Id, item.BomItemId);
        Assert.Equal(10m, item.DesignQuantity);
        Assert.Equal(2m, Assert.Single(item.Releases).PublishedQuantity);
        var changes = ReleaseQuantityComparison.Build(outside, BomKind.Standard, [formal, outside]);
        Assert.Equal([2m, 0m], changes.Select(line => line.DemandChange));
    }

    [Fact]
    public void SelectionCanFollowUniqueTrackingIdentityWhenSnapshotRowIdChanges()
    {
        var original = Item("A", 10);
        var regenerated = original with { Id = Guid.NewGuid(), Quantity = 12 };
        var formal = Package(1, ReleaseScope.StandardFormal, [original]);
        var outside = Package(2, ReleaseScope.StandardSupplement, [regenerated], [original.Id], [Repair]);

        var item = Assert.Single(PlannedOutsideReleaseProjection.Build([formal, outside], [regenerated]));

        Assert.Equal(regenerated.Id, item.BomItemId);
        Assert.Equal(10m, item.DesignQuantity);
        Assert.Equal(2m, Assert.Single(item.Releases).PublishedQuantity);
    }

    [Fact]
    public void RemovedRowWithReusedTrackingIdentityDoesNotAlterSurvivingMaterial()
    {
        var original = Item("A", 10);
        var removed = original with { Id = Guid.NewGuid(), DrawingNumber = "B", Quantity = 5 };
        var formal = Package(1, ReleaseScope.StandardFormal, [original, removed]);
        var outside = Package(2, ReleaseScope.StandardSupplement, [original], reasons: [Repair])
            with { ConfirmedRemovedBomItemIds = [removed.Id] };

        Assert.Empty(PlannedOutsideReleaseProjection.Build([formal, outside], [original]));
        var changes = ReleaseQuantityComparison.Build(outside, BomKind.Standard, [formal, outside]);
        Assert.Equal([0m, -5m], changes.Select(line => line.DemandChange));
    }

    [Fact]
    public void LegacyMissingSelectionAndMixedReasonsRequireReviewOnAffectedRowsOnly()
    {
        var original = Item("A", 10);
        var untouched = Item("B", 4, project: original.ProjectId);
        var changed = original with { Quantity = 12 };
        var formal = Package(1, ReleaseScope.StandardFormal, [original, untouched]);
        var legacy = Package(2, ReleaseScope.StandardSupplement, [changed, untouched]) with { ChangeReason = "其他 / 误领补发" };
        var mixed = Package(3, ReleaseScope.StandardSupplement, [changed with { Quantity = 13 }, untouched], [changed.Id], [Repair, Design]);
        var item = Assert.Single(PlannedOutsideReleaseProjection.Build([formal, legacy, mixed], [changed with { Quantity = 13 }, untouched]));

        Assert.Equal(changed.Id, item.BomItemId);
        Assert.Null(item.DesignQuantity);
        Assert.Equal(["维修更换", "误领补发"], item.Releases.Select(record => record.Reason));
        Assert.All(item.Releases, record => Assert.Null(record.PublishedQuantity));
    }

    [Fact]
    public void SplitAndConsolidatedRowsConserveActualDemandAndUseStableLineage()
    {
        var first = Item("A", 4);
        var second = Item("A", 6, project: first.ProjectId);
        var splitFirst = first with { Quantity = 5 };
        var splitSecond = second with { Quantity = 7 };
        var merged = splitFirst with { IsSummaryQuantity = true, Quantity = 14 };
        var formal = Package(1, ReleaseScope.StandardFormal, [first, second]);
        var split = Package(2, ReleaseScope.StandardSupplement, [splitFirst, splitSecond], [splitFirst.Id, splitSecond.Id], [Repair]);
        var consolidated = Package(3, ReleaseScope.StandardSupplement, [merged], [merged.Id], [Reorder]);
        var splitItems = PlannedOutsideReleaseProjection.Build([formal, split], [splitFirst, splitSecond]);
        Assert.Equal([4m, 6m], splitItems.Select(item => item.DesignQuantity!.Value));
        Assert.Equal(2m, splitItems.Sum(item => Assert.Single(item.Releases).PublishedQuantity));

        var supersededId = merged with { Id = Guid.NewGuid() };
        var oneMerged = Package(2, ReleaseScope.StandardSupplement, [merged], [merged.Id], [Reorder]);
        var result = Assert.Single(PlannedOutsideReleaseProjection.Build([formal, oneMerged], [supersededId]));
        Assert.Equal(supersededId.Id, result.BomItemId);
        Assert.Equal(10m, result.DesignQuantity);
        Assert.Equal(4m, Assert.Single(result.Releases).PublishedQuantity);

        // A later merge without an explicit link from the prior planned-out rows requires review.
        var mergedHistory = Assert.Single(PlannedOutsideReleaseProjection.Build([formal, split, consolidated], [supersededId]));
        Assert.Null(mergedHistory.DesignQuantity);
    }

    [Fact]
    public void CreditsOrUnitsDoNotTurnActualBatchDemandIntoAnInferredDesignQuantity()
    {
        var original = Item("A", 4);
        var separate = Item("SPARE", 6, project: original.ProjectId);
        var formal = Package(2, ReleaseScope.StandardFormal, [original]);
        var early = Package(1, ReleaseScope.StandardLongLead, [separate with { Quantity = 4 }]);
        var outside = Package(3, ReleaseScope.StandardSupplement, [original, separate], [separate.Id], [Repair]);

        var result = Assert.Single(PlannedOutsideReleaseProjection.Build([early, formal, outside], [original, separate with { Unit = "004" }]));
        Assert.Null(result.DesignQuantity);
        var entry = Assert.Single(result.Releases);
        Assert.Equal(2m, entry.PublishedQuantity);
        Assert.Equal("001", entry.UnitCode);
    }

    [Fact]
    public void ObsoleteUnitsStillExposeLinkedLegacyChangesAndConfirmedRemovalsForReview()
    {
        var obsolete = Item("A", 4) with { Unit = "历史单位" };
        var removed = Item("B", 5, project: obsolete.ProjectId);
        var edited = obsolete with { Quantity = 6 };
        var formal = Package(1, ReleaseScope.StandardFormal, [obsolete, removed]);
        var added = Package(2, ReleaseScope.StandardSupplement, [edited, removed]) with { ChangeReason = "其他 / 维修" };
        var dropped = Package(3, ReleaseScope.StandardSupplement, [edited], reasons: [Repair]) with { ConfirmedRemovedBomItemIds = [removed.Id] };

        var evidence = PlannedOutsideReleaseProjection.Build([formal, added, dropped], [edited, removed]);

        Assert.Equal([edited.Id, removed.Id], evidence.Select(item => item.BomItemId));
        Assert.All(evidence, item =>
        {
            Assert.Null(item.DesignQuantity);
            Assert.Null(Assert.Single(item.Releases).PublishedQuantity);
        });
    }

    private static BomItem Item(string code, decimal quantity, BomKind kind = BomKind.Standard, Guid? project = null) =>
        new(Guid.NewGuid(), project ?? Guid.NewGuid(), kind, 1, code, code, quantity, "001", null, null, "A", true);

    private static ReleasePackage Package(int order, ReleaseScope scope, BomItem[] items, Guid[]? selected = null,
        ReleaseChangeReasonSelection[]? reasons = null, int multiplier = 1)
    {
        var time = DateTimeOffset.UnixEpoch.AddHours(order);
        return new ReleasePackage(Guid.NewGuid(), items[0].ProjectId, $"RP-{order}", ReleasePackageState.Published, null, "", "", [], time, time, "")
        {
            Scope = scope,
            StandardBomSnapshot = items.Where(item => item.Kind == BomKind.Standard).ToArray(),
            NonStandardBomSnapshot = items.Where(item => item.Kind == BomKind.NonStandard).ToArray(),
            ElectricalBomSnapshot = items.Where(item => item.Kind == BomKind.Electrical).ToArray(),
            WholeSetMultiplier = multiplier,
            SelectedBomItemIds = selected ?? [],
            ChangeReasonSelections = reasons ?? []
        };
    }
}
