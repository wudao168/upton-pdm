using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public class BomConcurrentWriteTests
{
    public class BeforeCommit : DispatchProxy
    {
        public IPdmRepository Target = null!;
        public Func<Task>? Change;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name is nameof(IPdmRepository.ApplyBomBatchAsync) or nameof(IPdmRepository.ReplaceBomAsync)
                && Interlocked.Exchange(ref Change, null) is { } change)
                change().GetAwaiter().GetResult();
            return method.Invoke(Target, args);
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("restore")]
    [InlineData("exclude")]
    [InlineData("purge")]
    [InlineData("remove")]
    [InlineData("batch")]
    [InlineData("save")]
    [InlineData("summary")]
    public async Task OverlappingEditsDoNotUndoAnInterveningQuantityChange(string op)
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var id = Assert.Single(await repo.ListProjectsAsync(default)).Id;
        const BomKind kind = BomKind.Standard;
        BomItem MakeRow(int n) => new(Guid.NewGuid(), id, kind, n, $"PN-{n}", $"物料{n}", 1, "001", null, null, "V1", true);
        var first = MakeRow(1);
        var target = MakeRow(2) with { IsManuallyExcluded = op is "restore" or "purge" };
        await repo.ReplaceBomAsync(id, kind, [first, target], default);
        var proxy = DispatchProxy.Create<IPdmRepository, BeforeCommit>();
        var before = (BeforeCommit)proxy;
        before.Target = repo;
        before.Change = () => repo.ReplaceBomAsync(id, kind, [first with { Quantity = 9 }, target], default);
        var workflow = new PdmWorkflowService(proxy, null!, null!, TimeProvider.System);
        const string actor = "admin";
        const UserRole role = UserRole.Administrator;
        var rules = (await repo.GetSystemSettingsAsync(default)).ValidationRules;
        var refreshed = false;
        Task Act() => op switch
        {
            "remove" => workflow.ResolveBomItemAsync(id, target.Id, new(" Remove ", Reason: "单行移除"), actor, role, default),
            "batch" => workflow.BatchUpdateBomItemsAsync(id, new([target.Id], ["remark"], Remark: "新备注"), actor, role, default),
            "summary" => workflow.ReplaceBomAsync(id, kind, [], actor, role, default, summarySave: new([
                new([target.Id], BomSummaryProjection.Fingerprint([target with { IsComplete = BomValidationFieldCatalog.IsComplete(target, kind, rules) }]),
                    ["remark"], BomSummaryProjection.Input(target) with { Remark = "新备注" })])),
            "save" => workflow.ReplaceBomAsync(id, kind, [BomSummaryProjection.Input(first with { Quantity = refreshed ? 9 : 1 }),
                BomSummaryProjection.Input(target) with { Remark = "新备注" }], actor, role, default),
            "delete" => workflow.BatchDeleteBomItemsAsync(id, new([target.Id], "删除记录"), actor, role, default),
            "restore" => workflow.BatchRestoreBomItemsAsync(id, new([target.Id]), actor, role, default),
            "exclude" => workflow.SetBomReleaseExclusionAsync(id, new([target.Id], true, "无需发布"), actor, role, default),
            _ => workflow.PermanentlyDeleteManualBomItemsAsync(id, new([target.Id]), actor, role, default)
        };
        var exception = await Record.ExceptionAsync(Act);
        var current = await repo.GetBomAsync(id, kind, default);
        Assert.True(before.Change is null, exception?.ToString());
        Assert.Equal(9, current.Single(row => row.Id == first.Id).Quantity);
        Assert.IsType<PdmConflictException>(exception);
        Assert.Equal(target.IsManuallyExcluded, current.Single(row => row.Id == target.Id).IsManuallyExcluded);
        refreshed = true;
        await Act();
        Assert.Equal(9, (await repo.GetBomAsync(id, kind, default)).Single(row => row.Id == first.Id).Quantity);
    }

    [Theory]
    [InlineData(BomKind.Standard, "mechanical")]
    [InlineData(BomKind.NonStandard, "mechanical")]
    [InlineData(BomKind.Electrical, "electrical")]
    public async Task ResolveCannotRemoveWithoutCategoryDeleteGrant(BomKind kind, string category)
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var id = Assert.Single(await repo.ListProjectsAsync(default)).Id;
        var row = new BomItem(Guid.NewGuid(), id, kind, 1, "PN", "物料", 1, "001", null, null, "V1", true);
        await repo.ReplaceBomAsync(id, kind, [row], default);
        await PermissionTestUsers.Revoke(repo, "Administrator", $"bom.{category}.row.delete");
        var workflow = new PdmWorkflowService(repo, null!, null!, TimeProvider.System);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.ResolveBomItemAsync(id, row.Id,
            new(" Remove ", Reason: "单行移除"), "admin", UserRole.Administrator, default));
        if (kind != BomKind.Electrical)
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.ResolveBomItemAsync(id, row.Id,
                new("merge-source"), "admin", UserRole.Administrator, default));
        Assert.Equal(row.Id, Assert.Single(await repo.GetBomAsync(id, kind, default)).Id);
        await PermissionTestUsers.Grant(repo, "Administrator", $"bom.{category}.row.delete");
        var result = await workflow.ResolveBomItemAsync(id, row.Id, new("remove", Reason: "  不再使用  "), "admin", UserRole.Administrator, default);
        Assert.True(Assert.Single(result).IsManuallyExcluded);
        var deleted = Assert.Single(await repo.GetBomAsync(id, kind, default));
        Assert.True(deleted.IsManuallyExcluded);
        Assert.Equal("不再使用", deleted.DeleteReason);
        Assert.Equal("admin", deleted.DeletedBy);
        Assert.NotNull(deleted.DeletedAt);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.ResolveBomItemAsync(id, row.Id, new("remove", Reason: "重复删除"),
            "admin", UserRole.Administrator, default));
        Assert.Equal("不再使用", Assert.Single(await repo.GetBomAsync(id, kind, default)).DeleteReason);
        await workflow.BatchRestoreBomItemsAsync(id, new([row.Id]), "admin", UserRole.Administrator, default);
        Assert.False(Assert.Single(await repo.GetBomAsync(id, kind, default)).IsManuallyExcluded);
    }

    [Fact]
    public async Task SingleRemovalPreservesArchivedRowsAndRequiresAReason()
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var id = Assert.Single(await repo.ListProjectsAsync(default)).Id;
        var row = new BomItem(Guid.NewGuid(), id, BomKind.Standard, 1, "PN", "物料", 1, "001", null, null, "V1", true)
            { Source = "Auto", SourceDocumentId = Guid.NewGuid(), IsPendingRemoval = true };
        await repo.ReplaceBomAsync(id, row.Kind, [row], default);
        var workflow = new PdmWorkflowService(repo, null!, null!, TimeProvider.System);
        Task Remove(string? reason) => workflow.ResolveBomItemAsync(id, row.Id, new("remove", Reason: reason),
            "admin", UserRole.Administrator, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => Remove(null));
        await Assert.ThrowsAsync<PdmRuleException>(() => Remove(new string('测', 501)));
        Assert.False(Assert.Single(await repo.GetBomAsync(id, row.Kind, default)).IsManuallyExcluded);
        await Remove("不再下发");
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.PermanentlyDeleteManualBomItemsAsync(id, new([row.Id]),
            "admin", UserRole.Administrator, default));
        var recycled = Assert.Single(await repo.GetBomAsync(id, row.Kind, default));
        Assert.True(recycled.IsManuallyExcluded);
        Assert.False(recycled.IsPendingRemoval);
        Assert.Equal(row.SourceDocumentId, recycled.SourceDocumentId);
        Assert.Equal("不再下发", recycled.DeleteReason);
    }

    [Fact]
    public async Task PendingApprovalAcquiredDuringDeleteStopsTheWrite()
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var id = Assert.Single(await repo.ListProjectsAsync(default)).Id;
        var row = new BomItem(Guid.NewGuid(), id, BomKind.Standard, 1, "PN", "物料", 1, "001", null, null, "V1", true);
        await repo.ReplaceBomAsync(id, row.Kind, [row], default);
        var proxy = DispatchProxy.Create<IPdmRepository, BeforeCommit>();
        var before = (BeforeCommit)proxy;
        before.Target = repo;
        before.Change = () => repo.CreateReleasePackageAsync(new ReleasePackage(Guid.NewGuid(), id,
            "RP-01", ReleasePackageState.Approval, null, "", "", [], DateTimeOffset.UtcNow, null, null)
            { Scope = ReleaseScope.StandardSupplement, StandardBomSnapshot = [row], SelectedBomItemIds = [row.Id] }, default);
        var workflow = new PdmWorkflowService(proxy, null!, null!, TimeProvider.System);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.BatchDeleteBomItemsAsync(id, new([row.Id], "移除"),
            "admin", UserRole.Administrator, default));
        Assert.False(Assert.Single(await repo.GetBomAsync(id, row.Kind, default)).IsManuallyExcluded);
    }
}
