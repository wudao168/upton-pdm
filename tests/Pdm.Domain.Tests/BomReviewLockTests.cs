using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomReviewLockTests
{
    private readonly Guid project = Guid.NewGuid();
    private BomItem Row(BomKind kind = BomKind.Standard) =>
        new(Guid.NewGuid(), project, kind, 1, "ST-01", "同料不同实例", 3, "001", null, "A", "V1", true);

    private ReleasePackage Package(ReleaseScope scope) =>
        new(Guid.NewGuid(), project, "RP-01", ReleasePackageState.Approval, null, "", "", [], DateTimeOffset.UtcNow, null, null) { Scope = scope };

    [Fact]
    public void SelectedAndRemovedInstancesStayProtectedWithoutFreezingTheBaseline()
    {
        var selected = Row();
        var earlier = Row();
        var removed = Row();
        var review = BomReleaseLock.From(Package(ReleaseScope.StandardSupplement) with
        {
            StandardBomSnapshot = [earlier, selected],
            SelectedBomItemIds = [selected.Id], ConfirmedRemovedBomItemIds = [removed.Id]
        });
        Assert.True(review.Contains(selected));
        Assert.True(review.Contains(removed));
        Assert.False(review.Contains(earlier));
        Assert.False(review.Contains(selected with { ProjectId = Guid.NewGuid() }));
        Assert.True(review.Contains(selected with { Id = Guid.NewGuid(), ReleaseTrackingId = selected.Id }));
        Assert.False(review.LocksAll(BomKind.Standard));
        BomReleaseLock.EnsureUnchanged([review], [earlier, selected], [selected with { Sequence = 3 }, Row()]);
        Assert.Throws<PdmConflictException>(() => BomReleaseLock.EnsureUnchanged([review], [selected], [selected with { Quantity = 4 }]));
        Assert.Throws<PdmConflictException>(() => BomReleaseLock.EnsureUnchanged([review], [selected], [selected with { Kind = BomKind.NonStandard }]));
        Assert.Throws<PdmConflictException>(() => BomReleaseLock.EnsureUnchanged([review], [selected], []));
        Assert.Throws<PdmConflictException>(() => BomReleaseLock.EnsureUnchanged([review], [], [removed]));
    }

    [Theory]
    [InlineData(ReleaseScope.StandardLongLead, BomKind.Standard)]
    [InlineData(ReleaseScope.ElectricalFormal, BomKind.Electrical)]
    [InlineData(ReleaseScope.NonStandardWithDrawing, BomKind.NonStandard)]
    public void IdentityAndKindAreCheckedIndependently(ReleaseScope scope, BomKind kind)
    {
        var item = Row(kind);
        var review = BomReleaseLock.From(Package(scope) with { SelectedBomItemIds = [item.Id] });
        Assert.True(review.Contains(item));
        Assert.False(review.Contains(Row(kind)));
        foreach (var unrelated in new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical }.Where(other => other != kind))
            Assert.False(review.Contains(item with { Kind = unrelated }));
        Assert.True(BomReleaseLock.From(Package(scope)).LocksAll(kind));
        foreach (var standalone in new[] { ReleaseScope.ElectricalDrawing, ReleaseScope.Nameplate })
            Assert.False(BomReleaseLock.From(Package(standalone) with { SelectedBomItemIds = [item.Id] }).Contains(item));
    }

    [Theory]
    [InlineData(ReleasePackageState.ProcessReview)]
    [InlineData(ReleasePackageState.Approval)]
    [InlineData(ReleasePackageState.Publishing)]
    public async Task WholeTableSaveKeepsTheSelectedInstanceAndChecksConflictingChangesAtomically(ReleasePackageState state)
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, null!, null!, TimeProvider.System);
        var actual = await repository.CreateProjectAsync(new("T-BOM-01", "送审实例验证", "admin", "vault", "release"), "admin", default);
        var id = actual.Id;
        Task Save(params BomItemInput[] inputs) => workflow.ReplaceBomAsync(id, BomKind.Standard, inputs, "admin", UserRole.Administrator, default);
        var a = new BomItemInput(1, "ST-01", "选中", 5, "001", null, "A", "V1", true);
        var b = a with { Sequence = 2, DrawingNumber = "ST-02", Name = "可修改" };
        await Save(a, b);
        var original = (await repository.GetBomAsync(id, BomKind.Standard, default)).OrderBy(x => x.Sequence).ToArray();
        a = a with { Id = original[0].Id };
        b = b with { Id = original[1].Id };
        await repository.CreateReleasePackageAsync(Package(ReleaseScope.StandardLongLead) with
        {
            ProjectId = id, State = state, StandardBomSnapshot = [original[0] with { Quantity = 1 }], SelectedBomItemIds = [original[0].Id]
        }, default);
        await Save(a, b with { Quantity = 22 });
        await Assert.ThrowsAsync<PdmConflictException>(() => Save(a with { Quantity = 10 }, b));
        await Assert.ThrowsAsync<PdmConflictException>(() => Save(b));
        var result = await repository.GetBomAsync(id, BomKind.Standard, default);
        Assert.Equal(5, result.Single(x => x.Id == a.Id).Quantity);
        Assert.Equal(22, result.Single(x => x.Id == b.Id).Quantity);
        await Save(a, b with { Id = null, DrawingNumber = "ST-03" });
        Assert.Contains(await repository.GetBomAsync(id, BomKind.Standard, default), x => x.DrawingNumber == "ST-03");
    }
}
