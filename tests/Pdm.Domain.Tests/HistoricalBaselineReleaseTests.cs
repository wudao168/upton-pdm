using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    // 固定模拟同步时持久化的字段，避免用被测的判定函数生成预期值。
    private static BomItem ImportedMaterial(BomItem row)
    {
        var fields = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
            row.DrawingNumber, row.Name, row.Unit, quantity = row.Quantity.ToString("G29", CultureInfo.InvariantCulture),
            row.Material, row.Specification, row.Remark, row.Brand, row.SurfaceTreatment, row.HeatTreatment,
            row.Weight, row.IsWearPart, row.ImpactStage, row.Revision })));
        return row with
        {
            Source = "U9History", IsSummaryQuantity = true, IsManuallyRetained = true,
            SourceQuantityState = new(null, row.Quantity, null) {
                History = new(Guid.NewGuid(), "001", "7", "02010007092", "A1", 1, row.DrawingNumber,
                    row.Unit, row.Quantity, "[]", fields, DateTimeOffset.UtcNow)
            }
        };
    }

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardFormal, ReleaseScope.StandardLongLead, ReleaseScope.StandardSupplement)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardLongLead, ReleaseScope.NonStandardSupplement)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalLongLead, ReleaseScope.ElectricalSupplement)]
    public async Task HistoricalBaselineLocksWholeKindButNotAnotherKind(BomKind kind, ReleaseScope formal, ReleaseScope early, ReleaseScope supplement)
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var item = ImportedMaterial(new(Guid.NewGuid(), ProjectId, kind, 1, "01020137275", "相机", 2, "001", "铝", "MV-CL082-92GM", "A1", true));
        var added = item with { Id = Guid.NewGuid(), DrawingNumber = "01020154538", SourceQuantityState = null, Source = "Manual" };
        await repository.ReplaceBomAsync(ProjectId, kind, [item, added], default);
        var before = (await repository.ListReleasePackagesAsync(ProjectId, default)).Select(p => p.Id).ToArray();
        foreach (var scope in new[] { formal, early })
        {
            var blocked = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(ProjectId, null,
                "", "", "", "未指定", null, scope, [added.Id], "admin", UserRole.Administrator, default));
            Assert.Contains("历史基线", blocked.Message);
            HistoricalReleaseGuard.RequireScope(scope, [item with { Kind = kind == BomKind.Standard ? BomKind.Electrical : BomKind.Standard }]);
        }
        var unchanged = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(ProjectId, null,
            "", "", "设计问题 / 设计变更", "未指定", null, supplement, [item.Id], "admin", UserRole.Administrator, default));
        Assert.Contains("无需重复发布", unchanged.Message);
        Assert.Equal(before, (await repository.ListReleasePackagesAsync(ProjectId, default)).Select(p => p.Id));
        var rows = await workflow.GetBomAsync(ProjectId, kind, "admin", UserRole.Administrator, default, false, null, true);
        Assert.True(rows.Single(row => row.Id == item.Id).HistoricalBaselineUnchanged);
        Assert.Null(rows.Single(row => row.Id == added.Id).HistoricalBaselineUnchanged);
        await repository.ReplaceBomAsync(ProjectId, kind, [item with { Specification = "新规格" }], default);
        Assert.False(Assert.Single(await workflow.GetBomAsync(ProjectId, kind, "admin", UserRole.Administrator, default)).HistoricalBaselineUnchanged);
    }

    [Fact]
    public async Task HistoricalBaselineP702137OnlyDeltaThroughApproval()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var publisher = new RecordingPublisher();
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        const BomKind kind = BomKind.Standard;
        var rows = Enumerable.Range(1, 227).Select(n => ImportedMaterial(new BomItem(Guid.NewGuid(), ProjectId, kind, n,
            n == 6 ? "01020137275" : $"01029{n:000000}", n == 6 ? "相机" : $"模拟标准件{n}",
            n == 6 ? 2 : n <= 71 ? 6 : 5, "001", "铝", "MV-CL082-92GM", "A1", true) { Brand = "模拟品牌" })).ToArray();
        Assert.Equal(1202, rows.Sum(row => row.Quantity));
        await repository.ReplaceBomAsync(ProjectId, kind, rows, default);
        var ids = rows.Select(row => row.Id).ToArray();
        Task<ReleasePackage> Draft() => workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更",
            "未指定", null, ReleaseScope.StandardSupplement, ids, "admin", UserRole.Administrator, default);
        var noChange = await Assert.ThrowsAsync<PdmRuleException>(Draft);
        Assert.Contains("无需重复发布", noChange.Message);
        Assert.Equal(0, publisher.PrepareCalls);
        simulationOutput.WriteLine($"P702137 227 行模拟准备与拦截 {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        rows[5] = rows[5] with { Quantity = 3 };
        await repository.ReplaceBomAsync(ProjectId, kind, rows, default);
        var package = await Draft();
        Assert.Equal(rows[5].Id, Assert.Single(package.SelectedBomItemIds));
        Assert.Single(package.StandardBomSnapshot);
        var line = Assert.Single(ReleaseQuantityComparison.Build(package, kind, []));
        Assert.Equal(2, line.PreviousBaselineQuantity);
        Assert.Equal(3, line.TargetQuantity);
        Assert.Equal(1, line.NewDemand);
        Assert.Equal(1, Assert.Single(BomReleaseAggregation.BuildForHistory(package, []).PurchaseDemand).Quantity);
        simulationOutput.WriteLine($"P702137 增补建单与核量 {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        Assert.NotEmpty(package.ApprovalTasks);
        foreach (var task in package.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            package = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "模拟核量", default);
        Assert.Equal(ReleasePackageState.Published, package.State);
        Assert.Equal(1, Assert.Single(BomReleaseAggregation.BuildForHistory(package, []).PurchaseDemand).Quantity);
        Assert.Contains("无需重复发布", (await Assert.ThrowsAsync<PdmRuleException>(Draft)).Message);
        simulationOutput.WriteLine($"P702137 内存审批、差额与防重 {clock.ElapsedMilliseconds} ms");
    }
}
