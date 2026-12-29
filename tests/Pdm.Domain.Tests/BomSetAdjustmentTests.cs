using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomSetAdjustmentTests
{
    private readonly Guid projectId = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardFormal, ReleaseScope.StandardSupplement)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardSupplement)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement)]
    public void AllSetsIssued_CurrentConfigurationChangesDemand_OnlyPositiveAdjustmentIsReserved(
        BomKind kind, ReleaseScope formal, ReleaseScope supplement)
    {
        // 同一料号有多个 CAD 实例。特殊配置不选 A2、B3，调整标准配置后 B3 仍在工程 BOM 中。
        var items = Items(kind, "A", "A", "B", "B", "B", "C");
        var standard = Config("标准配置", 2, items, 1, 1, 1, 1, 1, 1);
        var special = Config("特殊配置", 1, items, 1, 0, 1, 1, 0, 1);
        var first = Batch(1, formal, items, standard, 2, [], [2, 2, 2, 2, 2, 2]);
        var last = Batch(2, supplement, items, special, 1, [first], [3, 2, 3, 3, 2, 3]);
        var historyBefore = JsonSerializer.Serialize(new[] { first, last });
        var changed = Config("标准配置", 2, items, 2, 1, 1, 1, 0, 1) with { Id = standard.Id };
        var sheet = new BomSetConfigurations(2, 3, [changed, special], "BOM") { AvailableItems = items };
        var adjustment = Package(3, supplement, items) with
        {
            SelectedBomItemIds = items.Take(5).Select(row => row.Id).ToArray(),
            SetSelection = new ReleaseSetSelection(3, 3, 0, last.Id)
            {
                AdjustedSetRevision = sheet.Revision,
                DemandQuantities = Demand(items, [5, 2, 3, 3, 0, 3])
            }
        };

        Dictionary<string, BomSetReleaseLine> Read(params ReleasePackage[] extra) =>
            BomSetReleaseCalculator.ProjectDemand(projectId, kind, items, sheet, [last, .. extra, first])
                .ToDictionary(row => row.MaterialCode);

        var pending = Read();
        Assert.Equal((7m, 5m, 0m, 2m), Counts(pending["A"]));
        Assert.Equal((6m, 8m, 0m, 0m), Counts(pending["B"]));
        Assert.Equal((3m, 3m, 0m, 0m), Counts(pending["C"]));

        var review = adjustment with { State = ReleasePackageState.Approval, PublishedAt = null };
        var locked = Read(review, review);
        Assert.Equal((7m, 5m, 2m, 0m), Counts(locked["A"]));
        Assert.Equal((6m, 8m, 0m, 0m), Counts(locked["B"]));
        Assert.Equal((3m, 3m, 0m, 0m), Counts(locked["C"]));
        Assert.Equal(Counts(pending["A"]), Counts(Read(review with { State = ReleasePackageState.Rejected })["A"]));

        var issued = Read(adjustment);
        Assert.Equal((7m, 7m, 0m, 0m), Counts(issued["A"]));
        Assert.Equal((6m, 6m, 0m, 0m), Counts(issued["B"]));
        Assert.Equal((3m, 3m, 0m, 0m), Counts(issued["C"]));
        Assert.Equal(historyBefore, JsonSerializer.Serialize(new[] { first, last }));
    }

    [Fact]
    public void PartiallyIssued_OnlyPublishedSelectedAdjustmentsResetBase_OtherUnitsAndEarlyCreditStayIndependent()
    {
        const BomKind kind = BomKind.Standard;
        var items = Items(kind, "A", "a", "A", "B");
        items[2] = items[2] with { Unit = "004", Quantity = 3 };
        items[3] = items[3] with { Quantity = 5 };
        var early = Package(1, ReleaseScope.StandardLongLead,
            [items[2] with { Quantity = 4 }, items[3] with { Quantity = 8 }]);
        var original = Config("标准配置", 3, items, 1, 1, 3, 5);
        var first = Batch(2, ReleaseScope.StandardFormal, items, original, 1, [early], [1, 1, 4, 8]);
        var version = Config("标准配置", 3, items, 2, 1, 1, 1) with { Id = original.Id };
        var sheet = new BomSetConfigurations(3, 3, [version], "BOM") { AvailableItems = items };
        var adjusted = Package(3, ReleaseScope.StandardSupplement, items) with
        {
            SelectedBomItemIds = [items[0].Id, items[1].Id],
            SetSelection = new ReleaseSetSelection(1, 1, 0, first.Id)
            {
                AdjustedSetRevision = 2,
                DemandQuantities = Demand(items, [3, 1, 4, 8])
            }
        };
        var unmarked = adjusted with { SetSelection = adjusted.SetSelection! with { AdjustedSetRevision = null } };
        var rejected = adjusted with { State = ReleasePackageState.Rejected, PublishedAt = null };
        var saved = JsonSerializer.Serialize(new[] { early, first, adjusted });
        var configured = items.Select((r, i) => r with { Quantity = version.Items[i].Quantity }).ToArray();
        BomSetReleaseLine Preview(ReleasePackage package) =>
            BomSetReleaseCalculator.Calculate(projectId, kind, configured, 1, [early, package, first])
                .Single(row => row.MaterialKey == "A|001");

        // 尚未发完时，改配置不重算首套冻结用量。普通按物料发布只抵扣实际发放量。
        var previous = BomSetReleaseCalculator.ProjectDemand(projectId, kind, items, sheet, [first, early]);
        Assert.Equal((8m, 2m, 0m, 6m), Counts(previous.Single(row => row.MaterialKey == "A|001")));
        Assert.Equal((5m, 2m, 0m, 3m), Counts(Preview(rejected)));
        Assert.Equal((5m, 4m, 0m, 1m), Counts(Preview(unmarked)));
        Assert.Equal((7m, 4m, 0m, 3m), Counts(Preview(adjusted)));

        // 首套 A 从 2 调至 4，再发布一套增加 3。其他单位和料号未被选中，超发的提前量不能变成单耗。
        var next = Batch(4, ReleaseScope.StandardSupplement, items, version, 1, [adjusted, early, first],
            [5, 2, 4, 8], revision: 3);
        ReleasePackage[] history = [adjusted, early, next, first, adjusted];
        var demand = BomSetReleaseCalculator.ProjectDemand(projectId, kind, items, sheet, history)
            .ToDictionary(row => row.MaterialKey);
        var preview = BomSetReleaseCalculator.Calculate(projectId, kind, configured, 1, history)
            .ToDictionary(row => row.MaterialKey);
        foreach (var rows in new[] { demand, preview })
        {
            Assert.Equal((10m, 7m, 0m, 3m), Counts(rows["A|001"]));
            Assert.Equal((5m, 4m, 0m, 1m), Counts(rows["A|004"]));
            Assert.Equal((7m, 8m, 0m, 0m), Counts(rows["B|001"]));
        }
        Assert.Equal(saved, JsonSerializer.Serialize(new[] { early, first, adjusted }));
    }

    private static (decimal, decimal, decimal, decimal) Counts(BomSetReleaseLine row) =>
        (row.TargetQuantity, row.PublishedQuantity, row.InReviewQuantity, row.Quantity);

    private BomItem[] Items(BomKind kind, params string[] codes) =>
        codes.Select((code, i) => new BomItem(Guid.NewGuid(), projectId, kind, i + 1, code, "测试物料", 1,
            "001", null, null, "A", true)).ToArray();

    private static BomSetConfiguration Config(string name, int sets, BomItem[] items, params decimal[] usage) =>
        new(Guid.NewGuid(), name, sets, items.Select((r, i) => new BomSetConfigurationItem(r.Id, usage[i]))
            .Where(line => line.Quantity > 0).ToArray());

    private static Dictionary<Guid, decimal> Demand(BomItem[] items, decimal[] quantities) =>
        items.Select((r, i) => (r.Id, Quantity: quantities[i])).ToDictionary(p => p.Id, p => p.Quantity);

    private ReleasePackage Package(int index, ReleaseScope scope, BomItem[] items) =>
        new(Guid.NewGuid(), projectId, $"RP-{index}", ReleasePackageState.Published, null, "M", "E", [],
            Start.AddMinutes(index), Start.AddMinutes(index), null)
        {
            Scope = scope,
            SelectedBomItemIds = items.Select(r => r.Id).ToArray(),
            StandardBomSnapshot = items[0].Kind == BomKind.Standard ? items : [],
            NonStandardBomSnapshot = items[0].Kind == BomKind.NonStandard ? items : [],
            ElectricalBomSnapshot = items[0].Kind == BomKind.Electrical ? items : []
        };

    private ReleasePackage Batch(int index, ReleaseScope scope, BomItem[] items, BomSetConfiguration configuration,
        int sets, ReleasePackage[] history, decimal[] totals, long revision = 1)
    {
        var kind = items[0].Kind;
        var configured = configuration.Items.Select(entry =>
            items.Single(item => item.Id == entry.BomItemId) with { Quantity = entry.Quantity }).ToArray();
        var preview = BomSetReleaseCalculator.Calculate(projectId, kind, configured, sets, history);
        var published = PdmWorkflowService.PublishedBomSetCounts(history, projectId, kind).GetValueOrDefault(configuration.Id);
        return Package(index, scope, items) with
        {
            SelectedBomItemIds = configured.Select(row => row.Id).ToArray(),
            SetSelection = new ReleaseSetSelection(configuration.Sets, published, sets, history.MaxBy(p => p.PublishedAt)?.Id)
            {
                Configuration = new BomSetReleaseSnapshot(configuration.Id, configuration.Name, revision, "BOM",
                    $"预览-{index}", configuration.Items, preview),
                DemandQuantities = Demand(items, totals)
            }
        };
    }
}
