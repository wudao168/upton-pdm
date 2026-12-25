using System.Diagnostics;
using Upton.Pdm.Application;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class BomAssemblyClassificationTests
{
    [Fact]
    public async Task ReportCountsOnlyIndependentRequirementsAndCannotSelectANestedRoot()
    {
        var f = await Fixture.Create();
        var screw = await f.Add("B", "标准件");
        var group = await f.Add("A", "非标件", [screw with { InstancePath = "TOP/A/B", Quantity = 4 }]);
        var root = await f.Add("TOP", "部件图", [
            group with { InstancePath = "TOP/A", Quantity = 2 },
            screw with { InstancePath = "TOP/B-1", Status = ReferenceNodeStatus.Hidden, Quantity = 3 },
            screw with { InstancePath = "TOP/B-2", IsSuppressed = true },
            screw with { InstancePath = "TOP/B-3", IsExcludedFromBom = true }
        ], true);
        await f.Generate();
        var before = await f.Active(BomKind.Standard);
        Assert.Equal(3, Assert.Single(before).Quantity);
        var report = await f.Workflow.CheckMechanicalClassificationAsync(f.ProjectId, root.DocumentId, Actor, Role, default);
        Assert.Equal("部件图", Assert.Single(report.Roots).Classification);
        var inside = Assert.Single(report.Items, row => row.Status == "整件包含");
        Assert.Equal("TOP/A/B", inside.InstancePath);
        Assert.Equal(8m, inside.SourceQuantity);
        Assert.Equal(0m, inside.EffectiveQuantity);
        Assert.Contains(report.Items, row => row.Status == "压缩排除" && row.EffectiveQuantity == 0);
        Assert.Contains(report.Items, row => row.Status == "BOM排除" && row.EffectiveQuantity == 0);
        Assert.DoesNotContain(report.Items, row => row.InstancePath == "TOP/B-1");
        Assert.Contains(report.Items, row => row.Status == "图纸待核实" && row.EffectiveQuantity == 2);
        await Assert.ThrowsAsync<PdmNotFoundException>(() => f.Workflow.CheckMechanicalClassificationAsync(
            f.ProjectId, group.DocumentId, Actor, Role, default));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before),
            System.Text.Json.JsonSerializer.Serialize(await f.Active(BomKind.Standard)));
        var change = Assert.Single(ReferenceTreeDiff.Compare(screw, screw with { IsExcludedFromBom = true }));
        Assert.Equal("BOM排除", change.CurrentValue);
        Assert.True((screw with { BomExclusionPending = true }).HasPendingStructureIndex);
    }

    [Fact]
    public async Task ComponentRootKeepsTheSameIndependentDemandOnRepeatedGeneration()
    {
        var f = await Fixture.Create();
        var part = await f.Add("ELEMENT", "标准件");
        var group = await f.Add("GROUP", "部件图",
            Enumerable.Range(1, 1000).Select(i => part with { InstancePath = $"ROOT/GROUP/P-{i}" }).ToArray());
        var root = await f.Add("ROOT", "部件图", [group with { InstancePath = "ROOT/GROUP", Quantity = 2 }], true);
        output.WriteLine($"结构大小 {System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(root).Length} 字节");
        for (var i = 0; i < 6; i++)
        {
            var elapsed = Stopwatch.StartNew();
            var result = await f.Generate();
            elapsed.Stop();
            Assert.Equal(2000, result.StandardItems.Sum(row => row.Quantity));
            Assert.Empty(result.NonStandardItems);
            output.WriteLine($"1000 个外部实例，第 {i + 1} 次生成 {elapsed.Elapsed.TotalMilliseconds:F2} ms");
        }
    }

    [Fact]
    public async Task ReportRetainsSeparatePathsForRepeatedReferencesAndCanBeCancelled()
    {
        var f = await Fixture.Create();
        var part = await f.Add("B", "外购件");
        await f.Add("TOP", "部件图", Enumerable.Range(1, 1000)
            .Select(i => part with { InstancePath = $"TOP/B-{i}" }).ToArray(), true);
        await f.Generate();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Workflow.CheckMechanicalClassificationAsync(f.ProjectId, null, Actor, Role, new CancellationToken(true)));
        var elapsed = Stopwatch.StartNew();
        var report = await f.Workflow.CheckMechanicalClassificationAsync(f.ProjectId, null, Actor, Role, default);
        elapsed.Stop();
        output.WriteLine($"1000 个实例，分类核查 {elapsed.Elapsed.TotalMilliseconds:F2} 毫秒");
        Assert.Equal(1000, report.Items.Where(item => item.Status == "待分类").Select(item => item.InstancePath).Distinct().Count());
        Assert.Empty(await f.Active(BomKind.Standard));
    }
}
