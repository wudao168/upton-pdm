using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    private static async Task<(InMemoryPdmRepository Repository, PdmWorkflowService Workflow, BomItem[] Items)> SelectionFixtureAsync()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
        [
            new BomItemInput(1, "STD-PICK-1", "选中件", 5, "个", null, "M1", "W1", true),
            new BomItemInput(2, "STD-PICK-2", "未选件", 3, "个", null, "M2", "W1", true)
        ], "admin", UserRole.Administrator, default);
        return (repository, workflow, (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).ToArray());
    }

    [Theory]
    [InlineData("主设缺失", "尚未配置审批人")]
    [InlineData("紧急程度无效", "图纸紧急程度")]
    [InlineData("图档标识缺失", "逐图发图信息缺少图档标识")]
    [InlineData("明细紧急程度无效", "图纸紧急程度")]
    public async Task SelectedRelease_InvalidDraftKeepsFullWorkingVersion(string invalid, string message)
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        if (invalid == "主设缺失")
            await repository.SetMainProjectStaffingAsync(ProjectId, new("admin", [], []), "admin", default);
        var original = Assert.Single(await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default));
        Assert.Equal(2, original.Items.Count);
        var existing = await repository.ListReleasePackagesAsync(ProjectId, default);
        var date = new DateOnly(2026, 12, 25);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", "部分送审", "未指定", null,
            ReleaseScope.StandardFormal, [items[0].Id], "admin", UserRole.Administrator, default,
            drawingPriority: invalid == "紧急程度无效" ? "invalid" : "Normal",
            drawingDeliveryOverrides: invalid == "图档标识缺失"
                ? new Dictionary<Guid, DrawingDeliveryOverride> { [Guid.Empty] = new("Normal", date) } : null,
            bomItemDeliveryOverrides: invalid == "明细紧急程度无效"
                ? new Dictionary<Guid, DrawingDeliveryOverride> { [items[0].Id] = new("invalid", date) } : null));
        Assert.Contains(message, error.Message);
        Assert.Equal(existing.Select(p => p.Id), (await repository.ListReleasePackagesAsync(ProjectId, default)).Select(p => p.Id));
        var after = Assert.Single(await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default));
        Assert.Equal(original.Items, after.Items);
        Assert.Equal(original, after);

        if (invalid == "主设缺失")
            await repository.SetMainProjectStaffingAsync(ProjectId, new("admin", [], ["admin"]), "admin", default);
        var retry = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "部分送审", "未指定", null,
            ReleaseScope.StandardFormal, [items[0].Id], "admin", UserRole.Administrator, default);
        Assert.EndsWith("-0001", retry.Number);
        Assert.Equal(items[0].Id, Assert.Single(retry.StandardBomSnapshot).Id);
    }

    [Fact]
    public async Task SelectedRelease_InvalidNewDeliveryOverrideDoesNotRebindDraft()
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, [items[0].Id], "admin", UserRole.Administrator, default);
        var original = Assert.Single(await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default));
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateReleasePackageDraftAsync(package.Id,
            "改选另一条", [items[1].Id], null, "admin", UserRole.Administrator, default,
            bomItemDeliveryOverrides: new Dictionary<Guid, DrawingDeliveryOverride>
                { [items[1].Id] = new("invalid", new DateOnly(2026, 12, 25)) }));
        Assert.Contains("图纸紧急程度", error.Message);
        Assert.Equal(original, Assert.Single(await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default)));
        Assert.Equal(package, await repository.FindReleasePackageAsync(package.Id, default));
    }

    [Theory]
    [InlineData("withdraw")]
    [InlineData("reject")]
    [InlineData("publish")]
    public async Task SelectedRelease_IndependentEditsRemainInOneWorkingDraft(string transition)
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, [items[0].Id], "admin", UserRole.Administrator, default);
        items[1] = items[1] with { Quantity = 7 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items, default);
        await repository.SaveBomDraftAsync(ProjectId, BomKind.Standard, items, "admin", default);
        var submitted = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        var frozen = (await repository.FindBomVersionAsync(ProjectId, submitted.StandardBomVersionId!.Value, default))!;
        Assert.Equal(BomVersionState.InReview, frozen.State);
        Assert.Equal(items[0].Id, Assert.Single(frozen.Items).Id);

        items[1] = items[1] with { Quantity = 9 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items, default);
        var working = await repository.SaveBomDraftAsync(ProjectId, BomKind.Standard, items, "admin", default);
        Assert.NotEqual(frozen.Id, working.Id);
        if (transition == "withdraw")
            await workflow.WithdrawReleasePackageAsync(submitted.Id, "admin", UserRole.Administrator, "取消发布", default);
        else
        {
            var decision = transition == "reject" ? ApprovalDecision.Rejected : ApprovalDecision.Approved;
            foreach (var task in submitted.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            {
                submitted = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, decision, "核对完成", default);
                if (decision == ApprovalDecision.Rejected) break;
            }
            Assert.Equal(transition == "reject" ? ReleasePackageState.Rejected : ReleasePackageState.Published, submitted.State);
        }
        var versions = await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default);
        var draft = Assert.Single(versions, version => version.State == BomVersionState.Draft);
        Assert.Equal(working.Id, draft.Id);
        Assert.Equal(9, Assert.Single(draft.Items, row => row.Id == items[1].Id).Quantity);
        Assert.Equal(9, Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.Standard, default), row => row.Id == items[1].Id).Quantity);
        Assert.Equal(items[0].Id, Assert.Single(versions.Single(version => version.Id == frozen.Id).Items).Id);
        if (transition == "withdraw")
        {
            var revised = await workflow.UpdateReleasePackageDraftAsync(package.Id, "", [items[0].Id], null,
                "admin", UserRole.Administrator, default);
            var bound = (await repository.FindBomVersionAsync(ProjectId, revised.StandardBomVersionId!.Value, default))!;
            Assert.NotEqual(frozen.Id, bound.BaseVersionId);
            Assert.Equal(versions.FirstOrDefault(v => v.State == BomVersionState.Released)?.Id, bound.BaseVersionId);
        }
    }

    [Fact]
    public async Task SelectedRelease_PartialLongLeadDetectsStaleSourceEvenWhenRequestedQuantityFits()
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardLongLead, [items[0].Id], "admin", UserRole.Administrator, default,
            new Dictionary<Guid, decimal> { [items[0].Id] = 2 });
        Assert.Equal(2, Assert.Single(package.StandardBomSnapshot).Quantity);
        Assert.Equal(5, Assert.Single(package.StandardBomSnapshot).LongLeadSourceQuantity);
        items[0] = items[0] with { Quantity = 4 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.SubmitReleasePackageAsync(package.Id, "admin", default));
        Assert.Equal(ReleasePackageState.Draft, (await repository.FindReleasePackageAsync(package.Id, default))!.State);
        items[0] = items[0] with { Quantity = 5 };
        items[1] = items[1] with { Quantity = 8 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items, default);
        Assert.Equal(ReleasePackageState.Published, (await PublishThroughAllStepsAsync(workflow, package)).State);
    }

    [Fact]
    public async Task SelectedRelease_SubmissionRechecksConcurrentPackagesByMaterialAndVersionStream()
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var longLead = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardLongLead, [items[0].Id], "admin", UserRole.Administrator, default);
        var formal = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, [items[0].Id], "admin", UserRole.Administrator, default);
        await repository.SubmitReleasePackageAsync(longLead.Id, "admin", default);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.SubmitReleasePackageAsync(formal.Id, "admin", default));
        await repository.WithdrawReleasePackageAsync(longLead.Id, "admin", default);
        var active = await repository.SubmitReleasePackageAsync(formal.Id, "admin", default);
        var other = formal with { Id = Guid.NewGuid(), SelectedBomItemIds = [items[1].Id], StandardBomSnapshot = [items[1]] };
        PdmWorkflowService.RequireReviewScopeAvailable(other with { Scope = ReleaseScope.StandardLongLead }, [BomReleaseLock.From(active)]);
        Assert.Throws<PdmConflictException>(() => PdmWorkflowService.RequireReviewScopeAvailable(
            other with { Scope = ReleaseScope.StandardSupplement }, [BomReleaseLock.From(active)]));
    }

    [Fact]
    public async Task SelectedRelease_ConcurrentSubmissionsOnlyAcquireTheMaterialOnce()
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardLongLead, [items[0].Id], "admin", UserRole.Administrator, default);
        var second = package with { Id = Guid.NewGuid(), Number = "RP-SECOND", ApprovalTasks = [] };
        await repository.CreateReleasePackageAsync(second, default);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Submit(Guid id)
        {
            await ready.Task;
            try
            {
                await repository.SubmitReleasePackageAsync(id, "admin", default);
                return true;
            }
            catch (PdmConflictException) { return false; }
        }
        var results = Task.WhenAll(Submit(package.Id), Submit(second.Id));
        ready.SetResult();
        Assert.Single(await results, submitted => submitted);
    }

    [Fact]
    public async Task SelectedRelease_NewManufacturingBaselineKeepsOtherKindsLatestWithoutChangingPackage()
    {
        var (repository, _, items) = await SelectionFixtureAsync();
        var oldStandard = await repository.SaveBomDraftAsync(ProjectId, BomKind.Standard, items, "admin", default);
        var electrical = await repository.SaveBomDraftAsync(ProjectId, BomKind.Electrical, [], "admin", default);
        var nonStandard = await repository.SaveBomDraftAsync(ProjectId, BomKind.NonStandard, [], "admin", default);
        await repository.SetBomVersionStateAsync([oldStandard.Id, electrical.Id], BomVersionState.Released, "admin", DateTimeOffset.UtcNow, default);
        await repository.SetBomVersionStateAsync([nonStandard.Id], BomVersionState.InReview, "admin", null, default);
        var package = new ReleasePackage(Guid.NewGuid(), ProjectId, "RP-OTHER-KIND", ReleasePackageState.Publishing,
            Guid.NewGuid(), "W1", "W1", [], DateTimeOffset.UtcNow, null, null)
        {
            Scope = ReleaseScope.NonStandardWithDrawing, CreatesManufacturingBaseline = true,
            StandardBomVersionId = oldStandard.Id, NonStandardBomVersionId = nonStandard.Id,
            ElectricalBomVersionId = electrical.Id
        };
        await repository.CreateReleasePackageAsync(package, default);
        var latest = await repository.SaveBomDraftAsync(ProjectId, BomKind.Standard, [items[0]], "admin", default);
        await repository.SetBomVersionStateAsync([latest.Id], BomVersionState.Released, "admin", DateTimeOffset.UtcNow, default);
        var baseline = await repository.MarkPublishedWithBomBaselineAsync(package, "test", DateTimeOffset.UtcNow, "admin", default);
        Assert.Equal(latest.Id, baseline.StandardBomVersionId);
        Assert.Equal(nonStandard.Id, baseline.NonStandardBomVersionId);
        Assert.Equal(electrical.Id, baseline.ElectricalBomVersionId);
        Assert.Equal(oldStandard.Id, (await repository.FindReleasePackageAsync(package.Id, default))!.StandardBomVersionId);
    }
}
