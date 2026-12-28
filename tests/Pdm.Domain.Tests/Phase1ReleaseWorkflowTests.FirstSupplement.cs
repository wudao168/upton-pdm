using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    private const string DesignChangeReason = "设计问题 / 设计变更";

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardLongLead, ReleaseScope.StandardFormal, ReleaseScope.StandardSupplement)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardLongLead, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardSupplement)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalLongLead, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement)]
    public async Task FirstSupplement_PartialReleaseRequiresNormalApprovalAndBecomesBaseline(
        BomKind kind, ReleaseScope earlyScope, ReleaseScope formalScope, ReleaseScope supplementScope)
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        if (kind == BomKind.Electrical) await SetElectricalProjectCompanyAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        if (kind == BomKind.NonStandard)
            await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow, independentReview: false);

        var selected = (await repository.GetBomAsync(ProjectId, kind, default)).First() with { Quantity = 4, IsManuallyOverridden = true };
        var deferred = new BomItem(Guid.NewGuid(), ProjectId, kind, 2, "DEFER", "暂不增补", 3, "001",
            kind == BomKind.NonStandard ? "Q235B" : null, "DEFER-M", "W1", true);
        await repository.ReplaceBomAsync(ProjectId, kind, [selected, deferred], default);
        const int multiplier = 2;
        await workflow.UpdateBomMultiplierAsync(ProjectId, kind, multiplier, 1, "admin", UserRole.Administrator, default);

        Task<ReleasePackage> Create(ReleaseScope scope, Guid[]? ids, string reason = DesignChangeReason) =>
            workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", reason, "未指定", null, scope, ids,
                "admin", UserRole.Administrator, default, wholeSetMultiplier: scope == earlyScope ? 1 : multiplier);

        var before = await repository.ListReleasePackagesAsync(ProjectId, default);
        foreach (var ids in new Guid[]?[] { null, [] })
        {
            var empty = await Assert.ThrowsAsync<PdmRuleException>(() => Create(supplementScope, ids));
            Assert.Contains("请选择本次发布的物料", empty.Message);
        }
        await Assert.ThrowsAsync<PdmRuleException>(() => Create(supplementScope, [selected.Id], ""));
        await Assert.ThrowsAsync<PdmRuleException>(() => Create(supplementScope, [selected.Id], "正式补充"));
        Assert.Equal(before.Count, (await repository.ListReleasePackagesAsync(ProjectId, default)).Count);

        var draft = await Create(supplementScope, [selected.Id]);
        Assert.StartsWith("ECN-", draft.ChangeNumber);
        Assert.Equal(selected.Id, Assert.Single(SimulationSnapshot(draft, kind)).Id);
        Assert.Equal(selected.Id, Assert.Single(draft.SelectedBomItemIds));
        Assert.Equal(ReleasePackageState.Draft, draft.State);
        var submitted = await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        Assert.Contains(submitted.ApprovalTasks, task => task.Decision is null);
        Assert.Equal(selected.Id, Assert.Single(SimulationSnapshot(submitted, kind)).Id);
        if (kind == BomKind.NonStandard)
        {
            Assert.NotNull(submitted.DrawingReview);
            Assert.Contains(submitted.DrawingReview.Items, item => item.Required);
            var task = submitted.ApprovalTasks.OrderBy(t => t.StepOrder).First(t => t.Decision is null);
            await Assert.ThrowsAsync<PdmRuleException>(() => workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver,
                ApprovalDecision.Approved, "未审核图纸", default));
        }
        var withdrawn = await workflow.WithdrawReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, "复核增补", default);
        Assert.Equal(ReleasePackageState.Draft, withdrawn.State);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateReleasePackageDraftAsync(draft.Id,
            DesignChangeReason, [], null, "admin", UserRole.Administrator, default, wholeSetMultiplier: multiplier));
        var revised = await workflow.UpdateReleasePackageDraftAsync(draft.Id, DesignChangeReason, [selected.Id], null,
            "admin", UserRole.Administrator, default, wholeSetMultiplier: multiplier);
        var first = await PublishThroughAllStepsAsync(workflow, revised, repository);
        Assert.Equal(ReleasePackageState.Published, first.State);
        Assert.Equal(supplementScope, first.Scope);
        Assert.Equal(selected.Id, Assert.Single(SimulationSnapshot(first, kind)).Id);
        var firstHistory = await repository.ListReleasePackagesAsync(ProjectId, default);
        Assert.Equal(8, Assert.Single(BomReleaseAggregation.BuildForHistory(first, firstHistory).PurchaseDemand).Quantity);
        var work = await repository.GetBomAsync(ProjectId, kind, default);
        Assert.Equal(3, Assert.Single(work, row => row.Id == deferred.Id).Quantity);

        foreach (var blocked in new[] { formalScope, earlyScope })
        {
            var error = await Assert.ThrowsAsync<PdmRuleException>(() => Create(blocked, [selected.Id], ""));
            Assert.Contains("增补/变更", error.Message);
        }
        await repository.ReplaceBomAsync(ProjectId, kind, work.Select(row => row.Id == selected.Id ? row with { Quantity = 5 } : row).ToArray(), default);
        var second = await PublishThroughAllStepsAsync(workflow, await Create(supplementScope, [selected.Id]), repository);
        Assert.Equal(ReleasePackageState.Published, second.State);
        var history = await repository.ListReleasePackagesAsync(ProjectId, default);
        var change = Assert.Single(ReleaseQuantityComparison.Build(second, kind, history));
        Assert.Equal((8m, 10m, 2m), (change.PreviousBaselineQuantity, change.TargetQuantity, change.NewDemand));
        Assert.Equal(2, Assert.Single(BomReleaseAggregation.BuildForHistory(second, history).PurchaseDemand).Quantity);
        Assert.Equal(4, Assert.Single(SimulationSnapshot(history.Single(p => p.Id == first.Id), kind)).Quantity);
    }

    [Fact]
    public async Task FirstSupplement_StandaloneReleasedVersionDoesNotIncludeUnselectedItems()
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var version = Assert.Single(await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default));
        await repository.SetBomVersionStateAsync([version.Id], BomVersionState.Released, "admin", DateTimeOffset.UtcNow, default);
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", DesignChangeReason, "未指定", null,
            ReleaseScope.StandardSupplement, [items[0].Id], "admin", UserRole.Administrator, default);
        var published = await PublishThroughAllStepsAsync(workflow, draft);
        Assert.Equal(items[0].Id, Assert.Single(published.StandardBomSnapshot).Id);
        var history = await repository.ListReleasePackagesAsync(ProjectId, default);
        var demand = Assert.Single(BomReleaseAggregation.BuildForHistory(published, history).PurchaseDemand);
        Assert.Equal(items[0].Quantity, demand.Quantity);
        Assert.Equal(items[0].Id, Assert.Single(demand.SourceBomItemIds));
        Assert.Contains(await repository.GetBomAsync(ProjectId, BomKind.Standard, default), item => item.Id == items[1].Id);
    }

    [Fact]
    public async Task FirstSupplement_DeferredItemsRemainSelectableAndEarlierPurchasesAreDeductedOnce()
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var early = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardLongLead, [items[0].Id], "admin", UserRole.Administrator, default,
            new Dictionary<Guid, decimal> { [items[0].Id] = 2 });
        await PublishThroughAllStepsAsync(workflow, early);
        foreach (var item in items)
        {
            var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", DesignChangeReason, "未指定", null,
                ReleaseScope.StandardSupplement, [item.Id], "admin", UserRole.Administrator, default);
            var published = await PublishThroughAllStepsAsync(workflow, draft);
            var history = await repository.ListReleasePackagesAsync(ProjectId, default);
            var demand = Assert.Single(BomReleaseAggregation.BuildForHistory(published, history).PurchaseDemand);
            Assert.Equal(item.Id, Assert.Single(demand.SourceBomItemIds));
            Assert.Equal(3, demand.Quantity);
            var change = ReleaseQuantityComparison.Build(published, BomKind.Standard, history).Single(line => line.SourceBomItemIds.Contains(items[0].Id));
            Assert.Equal(item.Id == items[0].Id ? 2 : 0, change.EarlyReleasedCredit);
        }
    }

    [Fact]
    public async Task FirstSupplement_RevokedPublishGrantCannotSubmitAndOldEarlyDraftCannotBypassBaseline()
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var early = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardLongLead, [items[1].Id], "admin", UserRole.Administrator, default);
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", DesignChangeReason, "未指定", null,
            ReleaseScope.StandardSupplement, [items[0].Id], "admin", UserRole.Administrator, default);

        await PermissionTestUsers.Revoke(repository, "Administrator", "release.mechanical");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default));
        Assert.Equal(ReleasePackageState.Draft, (await repository.FindReleasePackageAsync(draft.Id, default))!.State);
        await PermissionTestUsers.Scope(repository, "Administrator", "release.mechanical", "company");

        var published = await PublishThroughAllStepsAsync(workflow, draft);
        Assert.Equal(ReleasePackageState.Published, published.State);
        var denied = await Assert.ThrowsAsync<PdmRuleException>(() =>
            workflow.SubmitReleasePackageAsync(early.Id, "admin", UserRole.Administrator, default));
        Assert.Contains("增补/变更", denied.Message);
        Assert.Equal(ReleasePackageState.Draft, (await repository.FindReleasePackageAsync(early.Id, default))!.State);
    }
}
