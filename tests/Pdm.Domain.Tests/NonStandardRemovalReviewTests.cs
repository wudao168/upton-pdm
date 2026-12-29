using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class NonStandardRemovalReviewTests
{
    private sealed class Clock : TimeProvider
    {
        public int Seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
    }

    [Fact]
    public async Task EmptyDrawingRoundStillRequiresTheConfiguredApprovalOpinion()
    {
        var clock = TimeProvider.System;
        var repository = BusinessTestRepository.Create(clock);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        var id = Guid.NewGuid();
        var task = new ApprovalTask(Guid.NewGuid(), id, ApprovalStage.Approval, "admin", null, null, null, null)
        {
            Participants = new(["admin"], false, []) { Policy = new(RequireOpinion: true) }
        };
        await repository.CreateReleasePackageAsync(new ReleasePackage(id, project.Id, "RP-3",
            ReleasePackageState.Approval, null, "", "", [task], clock.GetUtcNow(), null, null)
        {
            Scope = ReleaseScope.NonStandardSupplement,
            ConfirmedRemovedBomItemIds = [Guid.NewGuid()],
            DrawingReview = new(1, []) { RoundId = Guid.NewGuid() }
        }, default);
        var workflow = new PdmWorkflowService(repository, null!, null!, clock);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.DecideAsync(
            task.Id, "admin", UserRole.Administrator, ApprovalDecision.Approved, " ", default, publishImmediately: false));
        Assert.Contains("填写同意意见", error.Message);
        Assert.Null(Assert.Single((await repository.FindReleasePackageAsync(id, default))!.ApprovalTasks).Decision);
    }

    [Fact]
    public async Task RemovalOnlyReviewsDeletedDemandWithoutConvertingOrReissuingRetainedParts()
    {
        var clock = new Clock();
        var repository = BusinessTestRepository.Create(clock);
        var project = Guid.NewGuid();
        var retained = new BomItem(Guid.NewGuid(), project, BomKind.NonStandard, 1, "M01", "支架", 1, "001", "45", "A", "V01", true);
        var removed = retained with { Id = Guid.NewGuid(), Sequence = 2, DrawingNumber = "M02", Name = "定位销" };
        var baseline = new ReleasePackage(Guid.NewGuid(), project, "RP-1", ReleasePackageState.Published,
            null, "", "", [], clock.GetUtcNow(), clock.GetUtcNow(), null)
        {
            Scope = ReleaseScope.NonStandardWithDrawing,
            NonStandardBomSnapshot = [retained, removed],
            SelectedBomItemIds = [retained.Id, removed.Id],
            SetSelection = new(3, 0, 3, null)
            {
                DemandQuantities = new Dictionary<Guid, decimal> { [retained.Id] = 7, [removed.Id] = 3 }
            }
        };
        await repository.CreateReleasePackageAsync(baseline, default);
        var id = Guid.NewGuid();
        var task = new ApprovalTask(Guid.NewGuid(), id, ApprovalStage.Approval, "reviewer", null, null, null, null);
        var package = new ReleasePackage(id, project, "RP-2", ReleasePackageState.Approval,
            null, "", "", [task], clock.GetUtcNow().AddSeconds(1), null, null)
        {
            Scope = ReleaseScope.NonStandardSupplement,
            NonStandardBomSnapshot = [retained],
            ConfirmedRemovedBomItemIds = [removed.Id],
            SetSelection = new(3, 3, 0, baseline.Id)
            {
                DemandQuantities = new Dictionary<Guid, decimal> { [retained.Id] = 7 }
            }
        };
        var round = await ReleaseDrawingReviewService.CaptureAsync(repository, package, default);
        Assert.Empty(round.Items);
        package = package with { DrawingReview = round };
        Assert.False(ReleasePreviewPolicy.RequiresConversion(package));
        ReleaseDrawingReviewService.RequireComplete(package, task, "reviewer");
        var service = new ReleaseReviewService(repository, clock);
        var status = await service.StatusAsync(package, task.Id, "reviewer", default);
        var entry = Assert.Single(status.Entries, row => row.Kind != "node");
        Assert.Equal(removed.Id, entry.Id);
        Assert.Equal("item", entry.Kind);
        Assert.Contains("删除 3 → 0", entry.Detail);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.RequireNodeAsync(package, task.Id, "reviewer", default));
        foreach (var target in status.Entries)
        {
            for (var second = 0; second <= target.RequiredMs / 1000; second++)
            {
                await service.PulseAsync(package, task.Id, "reviewer", new("browser", target.Key, Revision: status.Revision), default);
                clock.Seconds++;
            }
        }
        Assert.True((await service.RequireNodeAsync(package, task.Id, "reviewer", default)).Complete);

        var delivery = BomReleaseAggregation.BuildForHistory(package, [baseline]);
        Assert.Empty(delivery.PurchaseDemand);
        Assert.Equal(3m, delivery.DemandChanges.Single(line => line.MaterialCode == "M02").ReducedDemand);
        Assert.Equal(0m, delivery.DemandChanges.Single(line => line.MaterialCode == "M01").DemandChange);

        // 混合增删和没有明确选择范围的旧包仍须校验未冻结图纸，矛盾的删除快照须重新保存。
        foreach (var other in new[] { package with { SelectedBomItemIds = [retained.Id] },
                     package with { ConfirmedRemovedBomItemIds = [] } })
        {
            Assert.True(ReleasePreviewPolicy.RequiresConversion(other));
            await Assert.ThrowsAsync<PdmRuleException>(() => ReleaseDrawingReviewService.CaptureAsync(repository, other, default));
        }
        await Assert.ThrowsAsync<PdmConflictException>(() => ReleaseDrawingReviewService.CaptureAsync(
            repository, package with { DrawingDocumentCount = 1 }, default));
    }
}
