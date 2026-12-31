using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class HistoricalBomProtectionTests
{
    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardSupplement, true, false)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardSupplement, false, true)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalSupplement, true, true)]
    public async Task RestrictedHistoryBlocksFrozenPackagesAndUnboundU9Commands(
        BomKind kind, ReleaseScope scope, bool archived, bool phantom)
    {
        var (service, _, request) = await PrepareDetails(kind);
        var view = Assert.Single(await service.RunAsync(request, "admin", Admin, false, default));
        await service.RunAsync(Choose(request, view), "admin", Admin, true, default);
        var normal = Assert.Single(await repo.GetBomAsync(id, kind, default));
        var original = normal.HistoricalOrigin!;
        var restricted = normal with
        {
            SourceQuantityState = normal.SourceQuantityState! with
            {
                History = original with { IsArchived = archived, IsPhantomPart = phantom }
            }
        };
        Assert.True(restricted.IsHistoricalRestricted);
        Assert.False(BomReleaseLock.SameContent(normal, restricted));
        var draft = Package() with
        {
            Scope = scope, SelectedBomItemIds = [normal.Id],
            StandardBomSnapshot = kind == BomKind.Standard ? [normal] : [],
            NonStandardBomSnapshot = kind == BomKind.NonStandard ? [normal] : [],
            ElectricalBomSnapshot = kind == BomKind.Electrical ? [normal] : []
        };
        PdmWorkflowService.RequireFrozenSelection(draft, [normal], raw: true);
        var stale = Assert.Throws<PdmRuleException>(() => PdmWorkflowService.RequireFrozenSelection(draft, [restricted], raw: true));
        Assert.Contains(restricted.HistoricalRestrictionLabel!, stale.Message);
        var frozen = draft with
        {
            StandardBomSnapshot = kind == BomKind.Standard ? [restricted] : [],
            NonStandardBomSnapshot = kind == BomKind.NonStandard ? [restricted] : [],
            ElectricalBomSnapshot = kind == BomKind.Electrical ? [restricted] : []
        };
        Assert.Throws<PdmRuleException>(() => PdmWorkflowService.RequireFrozenSelection(frozen, [normal]));
        HistoricalReleaseGuard.RequireAllowed(frozen with
            { Scope = kind == BomKind.Standard ? ReleaseScope.ElectricalFormal : ReleaseScope.StandardFormal });
        var workflow = new PdmWorkflowService(repo, null!, null!, TimeProvider.System, materialRepository: materials);
        await repo.CreateReleasePackageAsync(frozen, default);
        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SubmitReleasePackageAsync(frozen.Id, "admin", Admin, default));
        Assert.Contains(restricted.HistoricalRestrictionLabel!, blocked.Message);
        Assert.Equal(ReleasePackageState.Draft, (await repo.FindReleasePackageAsync(frozen.Id, default))!.State);

        var edited = restricted with { DrawingNumber = "NEW-CODE", Quantity = 5 };
        await repo.ReplaceBomAsync(id, kind, [edited], default);
        var problems = await workflow.ReadFormalReleaseIssuesAsync(id, kind, null, "admin", default);
        Assert.Contains(problems[normal.Id], issue => issue.Contains(restricted.HistoricalRestrictionLabel!));
        var lookup = (IHistoricalBomWriteRestrictions)repo;
        var codes = new HashSet<string> { original.Code };
        Assert.False(await lookup.ContainsRestrictedComponentsAsync("other", "7", original.Mother, "A1", codes, default));
        Assert.False(await lookup.ContainsRestrictedComponentsAsync("01", "9", original.Mother, "A1", codes, default));
        Assert.False(await lookup.ContainsRestrictedComponentsAsync("01", "7", "OTHER", "A1", codes, default));
        foreach (var code in new[] { original.Code, edited.DrawingNumber })
        {
            var command = new U9BomWriteCommand(U9BomWriteOperation.Modify,
                original.Mother, "A1", "001", 1, [new(10, code, 1, "001")]);
            var preview = await Assert.ThrowsAsync<PdmRuleException>(() => writer.PreviewAsync(command, "admin", Admin, default));
            Assert.Contains("历史基线", preview.Message);
            var execution = await Assert.ThrowsAsync<PdmRuleException>(() => writer.ExecuteAsync(command, "", "", "admin", Admin, default));
            Assert.Contains("历史基线", execution.Message);
        }
        Assert.Equal(0, remote.BomWriteCount);
    }
}
