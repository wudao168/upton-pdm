using Upton.Pdm.Application;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class BomAssemblyClassificationTests
{
    private static async Task<ApprovalTask> ReviewAsync(Fixture fixture, BomItem selected)
    {
        var id = Guid.NewGuid();
        var task = new ApprovalTask(Guid.NewGuid(), id, ApprovalStage.Approval, Actor, null, null, null, null);
        await fixture.Repository.CreateReleasePackageAsync(new(id, fixture.ProjectId, $"RP-{id:N}",
            ReleasePackageState.Approval, null, "M1", "E1", [task], DateTimeOffset.UtcNow, null, null)
            {
                Scope = selected.Kind == BomKind.Standard ? ReleaseScope.StandardFormal : ReleaseScope.NonStandardWithDrawing,
                SelectedBomItemIds = [selected.Id],
                StandardBomSnapshot = selected.Kind == BomKind.Standard ? [selected] : [],
                NonStandardBomSnapshot = selected.Kind == BomKind.NonStandard ? [selected] : []
            }, default);
        return task;
    }

    [Fact]
    public async Task ManualAssemblyChangeCanAffectOtherOccurrencesButCannotRemoveReviewChild()
    {
        var f = await Fixture.Create();
        var part = await f.Add("B", "标准件");
        var a = await f.Add("A", "部件图", [part with { InstancePath = "TOP/A/B", Quantity = 4 }]);
        var c = await f.Add("C", "部件图", [part with { InstancePath = "TOP/C/B", Quantity = 2 }]);
        await f.Add("TOP", "部件图", [a with { InstancePath = "TOP/A" }, c with { InstancePath = "TOP/C" }], true);
        var generated = await f.Generate();
        var held = Assert.Single(generated.StandardItems, row => row.Quantity == 4);
        await ReviewAsync(f, held);
        Assert.Null((await f.Generate()).DeferredMessage);
        await Assert.ThrowsAsync<PdmConflictException>(() =>
            f.Edit(Assert.Single(generated.ComponentDrawingItems, row => row.DrawingNumber == "A").Id, BomKind.NonStandard));
        Assert.Equal(6, (await f.Active(BomKind.Standard)).Sum(row => row.Quantity));
        await f.Edit(Assert.Single(generated.ComponentDrawingItems, row => row.DrawingNumber == "C").Id, BomKind.NonStandard);
        var saved = Assert.Single(await f.Active(BomKind.Standard));
        Assert.Equal(held.Id, saved.Id);
        Assert.Equal(4, saved.Quantity);
        Assert.Equal("C", Assert.Single(await f.Active(BomKind.NonStandard)).DrawingNumber);
    }

    [Fact]
    public async Task AWholeAssemblyInReviewDoesNotDoubleCountItsNewlyExposedChildren()
    {
        var f = await Fixture.Create();
        var part = await f.Add("B", "标准件");
        var assembly = await f.Add("A", "部件图", [part with { InstancePath = "TOP/A/B", Quantity = 4 }]);
        await f.Add("TOP", "部件图", [assembly with { InstancePath = "TOP/A", Quantity = 2 },
            part with { InstancePath = "TOP/B", Quantity = 3 }], true);
        var source = await f.Generate();
        var oldAssembly = Assert.Single(source.ComponentDrawingItems, row => row.DrawingNumber == "A")
            with { Kind = BomKind.NonStandard, Sequence = 1 };
        var outside = Assert.Single(source.StandardItems, row => row.SourceInstancePath == "TOP/B")
            with { Quantity = 1, Sequence = 1 };
        var root = Assert.Single(source.ComponentDrawingItems, row => row.DrawingNumber == "TOP");
        await f.Repository.ApplyBomBatchAsync(f.ProjectId, [outside], [oldAssembly], [], [], [], [root], [], [], default);
        var task = await ReviewAsync(f, oldAssembly);
        var pending = await f.Generate();
        Assert.Contains("自动重新对账", pending.DeferredMessage);
        Assert.Equal(2, Assert.Single(await f.Active(BomKind.NonStandard)).Quantity);
        Assert.Equal(3, Assert.Single(await f.Active(BomKind.Standard)).Quantity);
        Assert.Single(await f.Active(BomKind.ComponentDrawing));
        await f.Repository.DecideApprovalAsync(task.Id, Actor, ApprovalDecision.Rejected, "退回", false, null, default);
        var next = Assert.Single(await f.Repository.ListArchiveBatchFollowupsAsync(1, default));
        Assert.Null(await f.Workflow.CompleteArchiveBatchFollowupsAsync([next], default));
        Assert.Empty(await f.Active(BomKind.NonStandard));
        Assert.Equal(11, (await f.Active(BomKind.Standard)).Sum(row => row.Quantity));
    }
}
