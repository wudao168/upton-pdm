using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    [Fact]
    public async Task DeletingWithdrawnFormal_LeavesNewerWorkVersionAndObsoleteSnapshotAlone()
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, [items[0].Id], "admin", UserRole.Administrator, default);
        await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        items[1] = items[1] with { Quantity = 9 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items, default);
        var newer = await repository.SaveBomDraftAsync(ProjectId, BomKind.Standard, items, "admin", default);
        await workflow.WithdrawReleasePackageAsync(package.Id, "admin", UserRole.Administrator, "取消发布", default);
        var before = await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default);
        Assert.Equal(newer.Id, Assert.Single(before, x => x.State == BomVersionState.Draft).Id);
        Assert.Equal(package.StandardBomVersionId, Assert.Single(before, x => x.State == BomVersionState.Obsolete).Id);
        await workflow.DeleteReleasePackageDraftAsync(package.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(before, await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingPartialSupplement_RestoresDeferredWorkAndRemovesReleaseMetadata(bool submitAndWithdraw)
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        var formal = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, [items[0].Id, items[1].Id], "admin", UserRole.Administrator, default);
        var published = await PublishThroughAllStepsAsync(workflow, formal);
        Assert.Equal(ReleasePackageState.Published, published.State);

        items[0] = items[0] with { Quantity = 6 };
        items[1] = items[1] with { Quantity = 7 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items, default);
        var before = await repository.SaveBomDraftAsync(ProjectId, BomKind.Standard, items, "admin", default);
        var supplement = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null,
            ReleaseScope.StandardSupplement, [items[0].Id], "admin", UserRole.Administrator, default);
        Assert.StartsWith("ECN-", supplement.ChangeNumber);
        Assert.Equal(6, Assert.Single(supplement.StandardBomSnapshot, row => row.Id == items[0].Id).Quantity);
        Assert.Equal(3, Assert.Single(supplement.StandardBomSnapshot, row => row.Id == items[1].Id).Quantity);
        if (submitAndWithdraw)
        {
            await workflow.SubmitReleasePackageAsync(supplement.Id, "admin", UserRole.Administrator, default);
            await workflow.WithdrawReleasePackageAsync(supplement.Id, "admin", UserRole.Administrator, "取消增补", default);
        }
        await workflow.DeleteReleasePackageDraftAsync(supplement.Id, "admin", UserRole.Administrator, default);

        Assert.Null(await repository.FindReleasePackageAsync(supplement.Id, default));
        var versions = await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default);
        var draft = Assert.Single(versions, version => version.State == BomVersionState.Draft);
        Assert.Equal(before.Id, draft.Id);
        Assert.Equal(before.BaseVersionId, draft.BaseVersionId);
        Assert.Equal(before.ChangeNumber, draft.ChangeNumber);
        Assert.Equal(before.ChangeReason, draft.ChangeReason);
        Assert.Equal(before.EffectiveSerialFrom, draft.EffectiveSerialFrom);
        Assert.Equal(before.EffectiveSerialTo, draft.EffectiveSerialTo);
        Assert.Equal(items.Select(row => (row.Id, row.Quantity)), draft.Items.Select(row => (row.Id, row.Quantity)));
        var workRows = await repository.GetBomItemsForUpdateAsync(ProjectId, BomKind.Standard, default);
        Assert.Equal(items.Select(row => (row.Id, row.Quantity)), workRows.Select(row => (row.Id, row.Quantity)));
        var baseline = Assert.Single(versions, version => version.State == BomVersionState.Released);
        Assert.Equal(published.StandardBomVersionId, baseline.Id);
        Assert.Equal(5, Assert.Single(baseline.Items, row => row.Id == items[0].Id).Quantity);
        Assert.Equal(3, Assert.Single(baseline.Items, row => row.Id == items[1].Id).Quantity);
    }
}
