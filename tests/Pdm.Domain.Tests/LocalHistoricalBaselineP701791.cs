using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

// 本地验收可提供脱敏的只读 BOM 查询副本。常规回归不依赖客户数据或数据库。
internal sealed class LocalHistoricalBomFactAttribute : FactAttribute
{
    public const string FixtureVariable = "PDM_HISTORY_FIXTURE";

    public LocalHistoricalBomFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(FixtureVariable)))
            Skip = "未指定 P701791 的只读历史基线副本。";
    }
}

public sealed partial class Phase1ReleaseWorkflowTests
{
    [LocalHistoricalBomFact]
    public async Task HistoricalBaselineLocalReadOnlyP701791()
    {
        var path = Environment.GetEnvironmentVariable(LocalHistoricalBomFactAttribute.FixtureVariable);
        Assert.NotNull(path);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var data = JsonNode.Parse(File.ReadAllText(path))!.AsArray().Select(n =>
        {
            var row = n!.AsObject();
            if (row["QtyJson"] is { } json) row["SourceQuantityState"] = JsonNode.Parse(json.GetValue<string>());
            return row.Deserialize<BomItem>(options)! with { Id = Guid.NewGuid(), ProjectId = ProjectId, IsSummaryQuantity = row["Source"]!.GetValue<string>() == "U9History" };
        }).ToArray();
        simulationOutput.WriteLine($"P701791 反序列化 {data.Length} 行 {sw.ElapsedMilliseconds} ms");
        Assert.Equal(534, data.Length);
        foreach (var (kind, scope, early, count) in new[] {
          (BomKind.Standard,ReleaseScope.StandardFormal,ReleaseScope.StandardLongLead,167),
          (BomKind.NonStandard,ReleaseScope.NonStandardWithDrawing,ReleaseScope.NonStandardLongLead,317),
          (BomKind.Electrical,ReleaseScope.ElectricalFormal,ReleaseScope.ElectricalLongLead,49)})
        {
            sw.Restart();
            var rows = data.Where(a => a.Kind == kind).ToArray();
            var history = rows.Where(a => a.HistoricalOrigin != null).ToArray();
            Assert.Equal(count, history.Length);
            var unchanged = history.Where(HistoricalDetailService.Unchanged).ToArray();
            Assert.Equal(count, unchanged.Length);
            var restricted = history.Count(a => a.IsHistoricalRestricted);
            simulationOutput.WriteLine($"P701791 {kind} 原始 {count}, 未变 {unchanged.Length}, 受限 {restricted}, 手工 {rows.Length - count}, 数量 {history.Sum(a => a.Quantity)}");
            Assert.Throws<PdmRuleException>(() => HistoricalReleaseGuard.RequireScope(scope, rows));
            Assert.Throws<PdmRuleException>(() => HistoricalReleaseGuard.RequireScope(early, rows));
            var repository = BusinessTestRepository.Create(TimeProvider.System);
            await ConfigureApprovalWorkflowsAsync(repository);
            var publisher = new RecordingPublisher();
            var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
            await repository.ReplaceBomAsync(ProjectId, kind, rows, default);
            var projected = await workflow.GetBomAsync(ProjectId, kind, "admin", UserRole.Administrator, default, false, null, true);
            Assert.Equal(unchanged.Length, projected.Count(r => r.HistoricalBaselineUnchanged == true));
            var changed = unchanged.First(a => !a.IsHistoricalRestricted && a.IsComplete);
            Assert.Equal(kind == BomKind.Standard ? 1 : 0, rows.Length - count);
            var ids = unchanged.Where(a => !a.IsHistoricalRestricted).Select(a => a.Id).ToArray();
            var supplement = Enum.Parse<ReleaseScope>(kind + "Supplement");
            Task<ReleasePackage> Draft() => workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null, supplement, ids, "admin", UserRole.Administrator, default);
            var blocked = await Assert.ThrowsAsync<PdmRuleException>(Draft);
            Assert.Contains("无需重复发布", blocked.Message);
            simulationOutput.WriteLine($"P701791 {kind} 核对与拦截 {sw.ElapsedMilliseconds} ms");
            sw.Restart();
            var next = changed with { Quantity = changed.Quantity + 1 };
            var delta = new ReleasePackage(Guid.NewGuid(), ProjectId, "SIM", ReleasePackageState.Draft, null, "", "", [], DateTimeOffset.UtcNow, null, null);
            var frozen = delta with
            {
                Scope = supplement,
                SelectedBomItemIds = [next.Id],
                StandardBomSnapshot = kind == BomKind.Standard ? [next] : [],
                NonStandardBomSnapshot = kind == BomKind.NonStandard ? [next] : [],
                ElectricalBomSnapshot = kind == BomKind.Electrical ? [next] : []
            };
            var comparison = Assert.Single(ReleaseQuantityComparison.Build(frozen, kind, []));
            Assert.Equal(1, comparison.NewDemand);
            Assert.Equal(1, Assert.Single(BomReleaseAggregation.BuildForHistory(frozen, []).PurchaseDemand).Quantity);
            Assert.Equal(0, publisher.PrepareCalls);
            simulationOutput.WriteLine($"P701791 {kind} 模拟 {next.DrawingNumber} {changed.Quantity}→{next.Quantity}, 差额 {comparison.NewDemand}, 用时 {sw.ElapsedMilliseconds} ms");
        }
    }
}
