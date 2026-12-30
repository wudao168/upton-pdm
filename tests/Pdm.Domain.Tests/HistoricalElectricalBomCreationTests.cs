using System.Diagnostics;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class HistoricalBomProtectionTests
{
    private const string ExistingElectricalMother = "02010010361";
    private const string ExistingProjectMother = "03020006658";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitHistoricalElectricalCreationUsesFrozenReleaseOnceAndLeavesParentUntouched(bool interrupted)
    {
        var (service, request, parent) = await SeedHistoricalCreationAsync();
        var start = Stopwatch.StartNew();
        var preview = await service.PreviewHistoricalElectricalCreationAsync(id, request, "admin", Admin, default);
        var previewMs = start.Elapsed.TotalMilliseconds;
        Assert.Equal(2, remote.BomQueryCount);
        Assert.Equal(request.ReleasePackageId, preview.ReleasePackageId);
        Assert.Equal(47, preview.WritePreview.AddedComponentCount);
        Assert.Equal(86, preview.TotalQuantity);
        Assert.Equal(U9BomWriteOperation.Create, preview.WritePreview.Operation);
        Assert.Equal(0, remote.BomWriteCount);
        Assert.Empty(await repo.ReadBomLedgersAsync(id, default));
        Assert.False((await repo.FindReleasePackageAsync(request.ReleasePackageId, default))!.EnablesHistoricalBomSync);

        var token = preview.WritePreview.RequestSha256;
        var confirmation = preview.WritePreview.RequiredConfirmation;
        Task<U9BomWriteExecution> Execute() =>
            service.ExecuteHistoricalElectricalCreationAsync(id, request, token, confirmation, "admin", Admin, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ExecuteHistoricalElectricalCreationAsync(id, request, token,
            "错误确认", "admin", Admin, default));
        Assert.Empty(await repo.ReadBomLedgersAsync(id, default));

        remote.FailAfterNextBomWrite = interrupted;
        start.Restart();
        if (interrupted)
        {
            await Assert.ThrowsAsync<PdmRuleException>(Execute);
            var intent = Assert.IsType<U9BomPendingWrite>(Assert.Single(await repo.ReadBomLedgersAsync(id, default)).Pending);
            Assert.Equal(request.ReleasePackageId, Assert.Single(intent.Source!.ReleasePackageIds));
            Assert.Equal(ProjectBomU9AutomaticState.UpToDate,
                (await service.SynchronizeApprovedAsync(id, ProjectBomHeaderKind.Electrical, "admin", default)).State);
        }
        else
        {
            var verification = Assert.Single((await Execute()).Verification.Boms);
            Assert.Equal(ExistingElectricalMother, verification.ItemCode);
            Assert.Equal("A1", verification.BomVersionCode);
            Assert.Equal(47, verification.Components.Count);
            Assert.Equal(86, verification.Components.Sum(row => row.UsageQty));
        }
        output.WriteLine($"47 行预览 {previewMs:F1} ms，确认与回查 {start.Elapsed.TotalMilliseconds:F1} ms，U9C 模拟查询 {remote.BomQueryCount} 次。");
        var receipts = Assert.Single(await repo.ReadBomLedgersAsync(id, default));
        Assert.Null(receipts.Pending);
        Assert.Equal(47, receipts.Rows.Count);
        Assert.Equal(request.ReleasePackageId, Assert.Single(receipts.Source!.ReleasePackageIds));
        Assert.True((await repo.FindReleasePackageAsync(request.ReleasePackageId, default))!.EnablesHistoricalBomSync);
        Assert.Equal(parent, remote.RootBom);
        Assert.Equal(1, remote.BomWriteCount);
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(Execute);
        Assert.Equal(ProjectBomU9SyncState.UpToDate,
            (await service.PreviewAsync(id, ProjectBomHeaderKind.Electrical, "admin", Admin, default)).State);
        Assert.Equal(1, remote.BomWriteCount);
    }

    [Fact]
    public async Task HistoricalElectricalCreationStopsWhenAnotherVersionExistsOrParentLinkChanges()
    {
        var (service, request, parent) = await SeedHistoricalCreationAsync();
        remote.AdditionalExistingBom = parent with { ItemCode = ExistingElectricalMother, BomVersionCode = "A2" };
        var existing = await Assert.ThrowsAsync<U9BomReviewRequiredException>(() =>
            service.PreviewHistoricalElectricalCreationAsync(id, request, "admin", Admin, default));
        Assert.Contains("已存在 BOM 版本", existing.Message);
        remote.AdditionalExistingBom = null;
        var preview = await service.PreviewHistoricalElectricalCreationAsync(id, request, "admin", Admin, default);
        remote.RootBom = parent with { Components = [parent.Components[0] with { Sequence = 40 }] };
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(() => service.ExecuteHistoricalElectricalCreationAsync(id, request,
            preview.WritePreview.RequestSha256, preview.WritePreview.RequiredConfirmation, "admin", Admin, default));
        Assert.Empty(await repo.ReadBomLedgersAsync(id, default));
        Assert.False((await repo.FindReleasePackageAsync(request.ReleasePackageId, default))!.EnablesHistoricalBomSync);
        Assert.Equal(0, remote.BomWriteCount);
    }

    private async Task<(ProjectBomU9SyncService Service, HistoricalElectricalBomCreationRequest Request, U9BomReference Parent)>
        SeedHistoricalCreationAsync()
    {
        const string projectCode = "P702245";
        await Seed(code: projectCode);
        source.History = new([Item(ExistingProjectMother, "气检机") with { U9Specification = projectCode },
                Item(ExistingElectricalMother, "电气件BOM") with { U9Specification = projectCode }],
            [new(ExistingProjectMother, "1", ExistingElectricalMother, true)]);
        var time = DateTimeOffset.UtcNow;
        var effective = new DateTimeOffset(2019, 12, 1, 0, 0, 0, TimeSpan.FromHours(8));
        var parent = remote.RootBom! with { ItemCode = ExistingProjectMother, EffectiveDate = effective,
            Components = [remote.RootBom.Components[0] with { Sequence = 30, ItemCode = ExistingElectricalMother }] };
        remote.RootBom = parent;
        var rows = new List<BomItem>();
        for (var index = 1; index <= 47; index++)
        {
            var code = index == 36 ? "0104070000365" : $"0101{index:D7}";
            await BomHeaderServiceTests.AddMaterial(materials, MaterialKind.Electrical, MaterialApprovalStatus.Approved,
                "0101", code, code, true);
            rows.Add(new(Guid.NewGuid(), id, BomKind.Electrical, index, code, code, index <= 39 ? 2 : 1,
                "001", null, code, "W1", true));
        }
        var packageId = Guid.NewGuid();
        await repo.CreateReleasePackageAsync(Package() with
        {
            Id = packageId, Number = "RP-P702245-0-20261230-0002", Scope = ReleaseScope.ElectricalFormal,
            State = ReleasePackageState.Published, PublishedAt = time, PublishedPath = "qa", ElectricalBomSnapshot = rows,
            ApprovalTasks = [new(Guid.NewGuid(), packageId, ApprovalStage.HardwareEngineer, "admin", "admin",
                ApprovalDecision.Approved, null, time)]
        }, default);
        await headers.EnsureApplicationsAfterBomApprovalAsync(id, ProjectBomHeaderKind.Electrical, "admin", default);
        var service = new ProjectBomU9SyncService(repo, materials, writer, TimeProvider.System, historyProtection: guard);
        var request = new HistoricalElectricalBomCreationRequest(packageId, ExistingElectricalMother, ExistingProjectMother, 30,
            new(2019, 12, 1), "http://u9.example.test", "01", "7", 47, 86);
        return (service, request, parent);
    }
}
