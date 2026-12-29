using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class HistoricalBomProtectionTests
{
    private const string OldNonStandard = "02010010370";
    private const string OldMaster = "03020006658";

    // 仅在内存模拟截图中已关联三项、缺一项的历史项目。不会创建实际测试项目。
    private async Task PrepareSingleLinkAsync(ReleaseScope scope = ReleaseScope.StandardFormal)
    {
        const string project = "P702245";
        await Seed(code: project);
        U9ItemReference Old(string number, string title) => Item(number, title) with { U9Specification = project };
        var first = new HistoricalBomSnapshot(
            [Old(OldMaster, "设备"), Old("02010010366", "标准件BOM"), Old("02010010361", "电气件BOM")],
            [new(OldMaster, "A1", "02010010366", true), new(OldMaster, "A1", "02010010361", true)]);
        source.History = first;
        var preview = Assert.Single(await sync.RunAsync(new(Company, [new(id)]), false, "admin", Admin, default));
        Assert.Equal(3, preview.Count);
        await sync.RunAsync(new(Company, [new(id, preview.Stamp)]), true, "admin", Admin, default);
        await repo.CreateReleasePackageAsync(Package() with { Scope = scope, State = ReleasePackageState.Published,
            PublishedAt = DateTimeOffset.UtcNow }, default);
        source.History = new([.. first.Items, Old(OldNonStandard, "非标机加件合集")],
            [.. first.Edges, new(OldMaster, "A1", OldNonStandard, true)]);
    }

    private Task<HistoricalBomReviewRow[]> LinkAsync(HistoricalBomReviewRow row, string? code = OldNonStandard) =>
        guard.ReviewAsync(new(Company, id, row.Kind, row.Stamp, true) { LinkCode = code }, true, "admin", Admin, default);

    [Fact]
    public async Task ManualLinkPreservesThreeExistingBindingsAndHistoryAndCannotReplay()
    {
        await PrepareSingleLinkAsync();
        var previous = await repo.ListProjectBomHeaderBindingsAsync(id, default);
        var audits = await repo.ListProjectAuditAsync(id, 100, default);
        var reads = source.HistoryReadCount;
        var view = await Review();
        var candidate = Assert.Single(view, r => r.Stamp != null);
        Assert.Equal(("NonStandard", "existing", OldNonStandard), (candidate.Kind, candidate.State, candidate.SourceCode));
        Assert.Null(candidate.CurrentCode);
        var linked = await LinkAsync(candidate);
        Assert.Equal(reads + 2, source.HistoryReadCount);
        Assert.All(linked, r => { Assert.Equal("linked", r.State); Assert.Equal(r.SourceCode, r.CurrentCode); Assert.Null(r.Stamp); });
        await Assert.ThrowsAsync<PdmConflictException>(() => LinkAsync(candidate));
        var after = await repo.ListProjectBomHeaderBindingsAsync(id, default);
        Assert.Equal(4, after.Count);
        Assert.All(previous, b => Assert.Contains(b, after));
        var added = Assert.Single(after.Except(previous));
        Assert.Equal(ProjectBomHeaderKind.NonStandard, added.Kind);
        var now = await repo.ListProjectAuditAsync(id, 100, default);
        Assert.All(audits, a => Assert.Contains(a, now));
        var audit = Assert.Single(now.Except(audits));
        Assert.Equal("bom.header.history.sync", audit.Action);
        Assert.Contains(OldNonStandard, audit.Detail);
        Assert.Empty(await materials.ListSyncTasksAsync(default));
        Assert.Equal(0, remote.BomWriteCount);
        Assert.All(await Review(), r => Assert.Equal("linked", r.State));
    }

    [Theory]
    [InlineData(ReleaseScope.NonStandardWithDrawing)]
    [InlineData(ReleaseScope.NonStandardLongLead)]
    [InlineData(ReleaseScope.NonStandardSupplement)]
    [InlineData(ReleaseScope.LegacyCombined)]
    public async Task SameKindHistoryProtectsOnlyUnboundAffectedHeader(ReleaseScope scope)
    {
        await PrepareSingleLinkAsync(scope);
        var rows = await Review();
        var blocked = Assert.Single(rows, r => r.State == "conflict");
        Assert.Equal("NonStandard", blocked.Kind);
        Assert.Contains("发布包", blocked.Message);
        Assert.Null(blocked.Stamp);
        await Assert.ThrowsAsync<PdmConflictException>(() => LinkAsync(blocked));
        var bulk = Assert.Single(await sync.RunAsync(new(Company, [new(id)]), false, "admin", Admin, default));
        Assert.Equal("conflict", bulk.State);
        Assert.Equal(3, (await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count);
    }

    [Fact]
    public async Task StaleOrWrongActionAndChangedA1CannotLink()
    {
        await PrepareSingleLinkAsync(ReleaseScope.ElectricalLongLead);
        var target = Assert.Single(await Review(), r => r.State == "existing");
        await Assert.ThrowsAsync<PdmConflictException>(() => LinkAsync(target, "02010010361"));
        await Assert.ThrowsAsync<PdmConflictException>(() => LinkAsync(target with { Kind = "Standard" }));
        await Assert.ThrowsAsync<PdmConflictException>(() => Confirm(target));
        var good = source.History!;
        source.History = good with { Edges = good.Edges.Where(e => e.Component != OldNonStandard).ToArray() };
        await Assert.ThrowsAsync<PdmConflictException>(() => LinkAsync(target));
        source.History = good with { Edges = good.Edges.Select(e => e with { Approved = false }).ToArray() };
        await Assert.ThrowsAsync<PdmConflictException>(() => LinkAsync(target));
        source.History = good with { Edges = good.Edges.Select(e => e with { BomId = "changed" }).ToArray() };
        await Assert.ThrowsAsync<PdmConflictException>(() => LinkAsync(target));
        source.History = good;
        await repo.CreateReleasePackageAsync(Package() with { Scope = ReleaseScope.NonStandardLongLead }, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => LinkAsync(target));
        Assert.Equal(3, (await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count);
        Assert.Empty(await materials.ListSyncTasksAsync(default));
    }

    [Fact]
    public async Task OutsidePurchaseOnlyProtectsClassesInItsFrozenRows()
    {
        await PrepareSingleLinkAsync();
        BomItem Line(BomKind kind) => new(Guid.NewGuid(), id, kind, 1, "01000000001", "隔离样件", 1, "个", null, null, "1", true);
        await repo.CreateReleasePackageAsync(Package() with { Scope = ReleaseScope.PlannedOutsidePurchase,
            ElectricalBomSnapshot = [Line(BomKind.Electrical)] }, default);
        var target = Assert.Single(await Review(), r => r.Stamp is not null);
        Assert.Equal("NonStandard", target.Kind);
        await repo.CreateReleasePackageAsync(Package() with { Scope = ReleaseScope.PlannedOutsidePurchase,
            NonStandardBomSnapshot = [Line(BomKind.NonStandard)] }, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => LinkAsync(target));
        Assert.Equal(3, (await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count);
    }

    [Fact]
    public async Task ManualReviewIsolatesUnrelatedInactiveCollectionAndStillRequiresPermission()
    {
        await PrepareSingleLinkAsync();
        var good = source.History!;
        source.History = good with { Items = good.Items.Select(i => i.U9ItemCode == "02010010361"
            ? i with { CreationAttributes = new Dictionary<string, string?> { ["Effective.IsEffective"] = "false" } } : i).ToArray() };
        var rows = await Review();
        Assert.Equal("conflict", rows.Single(r => r.Kind == "Electrical").State);
        var target = Assert.Single(rows, r => r.Stamp is not null);
        Assert.Equal("NonStandard", target.Kind);
        var access = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(access with { Templates = access.Templates.Select(t => t with
            { Grants = t.Grants.Where(g => g.Permission != PermissionCodes.HistoricalBomSync).ToArray() }).ToArray() }, access.Revision, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => LinkAsync(target));
        Assert.Equal(3, (await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count);
    }
}
