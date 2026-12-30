using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public class BomRecycleEditBaseTests
{
    private const string Actor = "admin";
    private const UserRole Role = UserRole.Administrator;

    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.NonStandard)]
    [InlineData(BomKind.Electrical)]
    [InlineData(BomKind.Unclassified)]
    public async Task OldSelectionCannotDeleteReplacementAndFreshSelectionCanRestore(BomKind kind)
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var project = Assert.Single(await repo.ListProjectsAsync(default)).Id;
        var item = new BomItem(Guid.NewGuid(), project, kind, 1, "A", "原件", 1, "001", null, null, "V1", true);
        var service = new PdmWorkflowService(repo, null!, null!, TimeProvider.System);
        var versions = new Dictionary<string, string>();
        async Task Reload() => await service.GetBomAsync(project, kind, Actor, Role, default,
            captureEditBase: value => versions[kind.ToString()] = value);
        Task Delete() => service.BatchDeleteBomItemsAsync(project, new([item.Id], "删除", versions), Actor, Role, default);
        Task Restore() => service.BatchRestoreBomItemsAsync(project, new([item.Id], EditBases: versions), Actor, Role, default);
        await repo.ReplaceBomAsync(project, kind, [item], default);
        await Reload();
        await repo.ReplaceBomAsync(project, kind, [item with { DrawingNumber = "B", Quantity = 7 }], default);
        await Assert.ThrowsAsync<PdmConflictException>(Delete);
        Assert.False(Assert.Single(await repo.GetBomAsync(project, kind, default)).IsManuallyExcluded);
        await Reload();
        await Delete();
        await Assert.ThrowsAsync<PdmConflictException>(Restore);
        await Reload();
        await Restore();
        var result = Assert.Single(await repo.GetBomAsync(project, kind, default));
        Assert.False(result.IsManuallyExcluded);
        Assert.Equal("B", result.DrawingNumber);
        Assert.Equal(7, result.Quantity);
    }

    [Fact]
    public async Task StaleDeletionCannotRestoreOrPurgeAnotherDeletionOfSameId()
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var project = Assert.Single(await repo.ListProjectsAsync(default)).Id;
        const BomKind kind = BomKind.Standard;
        var row = new BomItem(Guid.NewGuid(), project, kind, 1, "A", "原件", 1, "001", null, null, "V1", true);
        var service = new PdmWorkflowService(repo, null!, null!, TimeProvider.System);
        await repo.ReplaceBomAsync(project, kind, [row], default);
        await service.BatchDeleteBomItemsAsync(project, new([row.Id], "首次"), Actor, Role, default);
        var stale = new Dictionary<string, string>();
        await service.GetBomAsync(project, kind, Actor, Role, default, captureEditBase: value => stale["Standard"] = value);
        await service.BatchRestoreBomItemsAsync(project, new([row.Id]), Actor, Role, default);
        await service.BatchDeleteBomItemsAsync(project, new([row.Id], "再次"), Actor, Role, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.BatchRestoreBomItemsAsync(project,
            new([row.Id], EditBases: stale), Actor, Role, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.PermanentlyDeleteManualBomItemsAsync(project,
            new([row.Id], stale), Actor, Role, default));
        Assert.Equal("再次", Assert.Single(await repo.GetBomAsync(project, kind, default)).DeleteReason);
    }

    [Fact]
    public async Task MultiCategoryOperationIsAtomicButUnrelatedCategoryDoesNotBlock()
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var project = Assert.Single(await repo.ListProjectsAsync(default)).Id;
        var service = new PdmWorkflowService(repo, null!, null!, TimeProvider.System);
        var versions = new Dictionary<string, string>();
        async Task<BomItem> Add(BomKind kind)
        {
            var row = new BomItem(Guid.NewGuid(), project, kind, 1, "A", "原件", 1, "001", null, null, "V1", true);
            await repo.ReplaceBomAsync(project, kind, [row], default);
            await service.GetBomAsync(project, kind, Actor, Role, default, captureEditBase: value => versions[kind.ToString()] = value);
            return row;
        }
        var first = await Add(BomKind.Standard);
        var second = await Add(BomKind.Electrical);
        Task Delete(params Guid[] ids) => service.BatchDeleteBomItemsAsync(project, new(ids, "选中项", versions), Actor, Role, default);
        await repo.ReplaceBomAsync(project, second.Kind, [second with { Quantity = 2 }], default);
        await Assert.ThrowsAsync<PdmConflictException>(() => Delete(first.Id, second.Id));
        Assert.False(Assert.Single(await repo.GetBomAsync(project, first.Kind, default)).IsManuallyExcluded);
        Assert.False(Assert.Single(await repo.GetBomAsync(project, second.Kind, default)).IsManuallyExcluded);
        versions.Remove("Electrical");
        await Assert.ThrowsAsync<PdmConflictException>(() => Delete(first.Id, second.Id));
        await Delete(first.Id);
        Assert.True(Assert.Single(await repo.GetBomAsync(project, first.Kind, default)).IsManuallyExcluded);
    }
}
