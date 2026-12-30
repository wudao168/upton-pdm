using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class HistoricalBomProtectionTests
{
    [Theory]
    [InlineData(BomKind.Standard, ProjectBomHeaderKind.Standard, MaterialKind.Standard, ReleaseScope.StandardFormal, ReleaseScope.StandardSupplement, "0102", "标准件BOM")]
    [InlineData(BomKind.NonStandard, ProjectBomHeaderKind.NonStandard, MaterialKind.NonStandard, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardSupplement, "0204", "非标件BOM")]
    [InlineData(BomKind.Electrical, ProjectBomHeaderKind.Electrical, MaterialKind.Electrical, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement, "0101", "电气件BOM")]
    public async Task NewApprovalWritesOnlyNewDemandOnTheExistingHistoricalA1(
        BomKind kind, ProjectBomHeaderKind headerKind, MaterialKind materialKind, ReleaseScope formal, ReleaseScope supplement,
        string category, string caption)
    {
        const string header = "02010007092";
        await Seed();
        source.History = new([Item("03020004716", "气检机"), Item(header, caption)],
            [new("03020004716", "1", header, true)]);
        var remoteHeader = remote.RootBom!;
        var remoteOriginal = Assert.Single(remoteHeader.Components);
        remote.RootBom = remoteHeader with { Explain = "历史 U9 原说明", OtherId = "old-erp-key" };
        remote.PreserveHistoricalRoot = true;
        var service = new ProjectBomU9SyncService(repo, materials, writer, TimeProvider.System, historyProtection: guard);
        var oldCode = remoteOriginal.ItemCode!;
        var neverSent = category + "0000901";
        var addedCode = category + "0000902";
        await BomHeaderServiceTests.AddMaterial(materials, materialKind, MaterialApprovalStatus.Approved, category, addedCode, addedCode, true);
        BomItem Make(string code, decimal quantity) => new(Guid.NewGuid(), id, kind, 1, code, code, quantity, "001", "钢", code, "W1", true);
        var original = Make(oldCode, 2);
        var historicalOnlyInPlm = Make(neverSent, 3);
        var addition = Make(addedCode, 4);
        var start = DateTimeOffset.UtcNow.AddHours(-1);

        async Task<ReleasePackage> Save(ReleaseScope scope, int offset, BomItem[] items, bool newFlow,
            ReleasePackageState state = ReleasePackageState.Published)
        {
            var publishedAt = start.AddMinutes(offset);
            var package = Package() with
            {
                Id = Guid.NewGuid(), Number = "RP-HISTORY-" + offset, CreatedAt = publishedAt, PublishedPath = "qa",
                State = state, PublishedAt = state == ReleasePackageState.Published ? publishedAt : null, Scope = scope,
                EnablesHistoricalBomSync = newFlow,
                StandardBomSnapshot = kind == BomKind.Standard ? items : [],
                NonStandardBomSnapshot = kind == BomKind.NonStandard ? items : [],
                ElectricalBomSnapshot = kind == BomKind.Electrical ? items : [],
            };
            await repo.CreateReleasePackageAsync(package, default);
            return package;
        }

        await Save(formal, 0, [original, historicalOnlyInPlm], false);
        await headers.EnsureApplicationsAfterBomApprovalAsync(id, headerKind, "admin", default);
        Assert.Equal(ProjectBomU9AutomaticState.HistoricalReadOnly, (await service.SynchronizeApprovedAsync(id, headerKind, "admin", default)).State);
        Assert.Equal(0, remote.BomWriteCount);

        await Save(supplement, 1, [original, historicalOnlyInPlm, addition], true, ReleasePackageState.Approval);
        Assert.Equal(ProjectBomU9AutomaticState.HistoricalReadOnly, (await service.SynchronizeApprovedAsync(id, headerKind, "admin", default)).State);
        Assert.Equal(0, remote.BomWriteCount);

        var released = await Save(supplement, 2, [original, historicalOnlyInPlm, addition], true);
        var preview = await service.PreviewAsync(id, headerKind, "admin", Admin, default);
        Assert.Equal(ProjectBomU9SyncState.ModifyRequired, preview.State);
        Assert.Equal(addedCode, Assert.Single(preview.WritePreview!.ComponentChanges).ItemCode);
        var synchronized = await service.SynchronizeApprovedAsync(id, headerKind, "admin", default);
        Assert.Equal(ProjectBomU9AutomaticState.Modified, synchronized.State);
        Assert.Equal(released.Id, Assert.Single(synchronized.SourceScope!.ReleasePackageIds));
        Assert.Equal(1, remote.BomWriteCount);
        Assert.Equal(remoteOriginal, remote.RootBom!.Components[0]);
        Assert.DoesNotContain(remote.RootBom.Components, component => component.ItemCode == neverSent);
        var ledger = Assert.Single(await repo.ReadBomLedgersAsync(id, default));
        Assert.Equal(addedCode, Assert.Single(ledger.Rows).ItemCode);
        Assert.Equal(ProjectBomU9AutomaticState.UpToDate, (await service.SynchronizeApprovedAsync(id, headerKind, "admin", default)).State);
        Assert.Equal(1, remote.BomWriteCount);

        await Save(supplement, 3, [original, historicalOnlyInPlm, addition with { Quantity = 2 }], true);
        Assert.Equal(ProjectBomU9AutomaticState.Modified, (await service.SynchronizeApprovedAsync(id, headerKind, "admin", default)).State);
        Assert.Equal(2, Assert.Single(remote.RootBom!.Components, component => component.ItemCode == addedCode).UsageQty);
        Assert.Equal(remoteOriginal, remote.RootBom.Components[0]);

        await Save(supplement, 4, [original, historicalOnlyInPlm], true);
        Assert.Equal(ProjectBomU9AutomaticState.Modified, (await service.SynchronizeApprovedAsync(id, headerKind, "admin", default)).State);
        Assert.Equal(remoteOriginal, Assert.Single(remote.RootBom!.Components));
        var writes = remote.BomWriteCount;

        await Save(supplement, 5, [original with { Quantity = 1 }, historicalOnlyInPlm], true);
        var blocked = await Assert.ThrowsAsync<U9BomReviewRequiredException>(() => service.PreviewAsync(id, headerKind, "admin", Admin, default));
        Assert.Contains("减少了历史子件", blocked.Message);
        Assert.Equal(writes, remote.BomWriteCount);
    }
}
