using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomSnapshotComparisonRegressionTests
{
    // 直接验证发布、保存共用的快照比较，避免在生产代码中额外公开比较方法。
    private static readonly Func<IReadOnlyList<BomItem>, IReadOnlyList<BomItem>, bool> Equal =
        typeof(PdmWorkflowService).GetMethod("BomSnapshotsEqual", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<IReadOnlyList<BomItem>, IReadOnlyList<BomItem>, bool>>();

    private static BomItem Line(Guid project, int sequence) =>
        new(Guid.NewGuid(), project, BomKind.Electrical, sequence, $"P{sequence}", $"端子{sequence}", sequence + 0.25m,
            "个", null, null, "W1", true);

    [Fact]
    public void Review_and_reconciliation_only_changes_do_not_trigger_a_new_version()
    {
        var original = Line(Guid.NewGuid(), 1);
        var review = original with
        {
            Quantity = 1.2500m,
            Files = [],
            ReleaseReviewToken = "复核变更",
            ReleaseReviewTokens = new Dictionary<Guid, string> { [original.Id] = "复核成员变更" },
            IsWearPart = true,
            ImpactStage = "试制",
            IsManuallyOverridden = true,
            ReconciliationStatus = "已核对",
            ReconciliationNote = "无差异",
            ReconciliationUpdatedBy = "测试人员",
            ReconciliationUpdatedAt = DateTimeOffset.UtcNow
        };
        Assert.True(Equal([original], [review]));
        Assert.True(Equal([review], [original]));
        Assert.False(Equal([original], [review with { Quantity = 1.2501m }]));
    }

    [Fact]
    public void A_new_list_order_is_ignored_but_changed_row_sequence_or_contents_are_significant()
    {
        var project = Guid.NewGuid();
        var first = Line(project, 1);
        var second = Line(project, 2);
        BomItem[] rows = [first, second];
        Assert.True(Equal([], []));
        Assert.False(Equal(rows, [first]));
        Assert.False(Equal([first], rows));
        Assert.True(Equal(rows, [second, first]));
        Assert.True(Equal(rows, [second with { IsWearPart = true }, first with { Quantity = 1.250m }]));
        foreach (var changed in new[]
        {
            first with { Sequence = 3 },
            first with { Quantity = 3m },
            first with { Kind = BomKind.Standard },
            first with { IsComplete = false },
            first with { DrawingNumber = "P3" },
            first with { Unit = "件" },
            first with { Revision = "W2" },
            first with { Name = "新名称" },
            first with { Id = Guid.NewGuid() },
            first with { Brand = "更新品牌" },
            first with { Remark = "夹具" }
        })
        {
            Assert.False(Equal(rows, [changed, second]));
            Assert.False(Equal(rows, [second, changed]));
        }
    }

    [Fact]
    public void Nested_lists_are_compared_by_value_and_preserve_member_order()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var first = Line(Guid.NewGuid(), 1) with { SummaryItemIds = [id1, id2] };
        Assert.True(Equal([first], [first with { SummaryItemIds = [id1, id2] }]));
        Assert.False(Equal([first], [first with { SummaryItemIds = [id2, id1] }]));
        Assert.False(Equal([first], [first with { SummaryItemIds = [id1] }]));
    }

    [Fact]
    public void Stable_order_preserves_duplicate_ids_and_timestamp_offsets()
    {
        var header = Line(Guid.NewGuid(), 1);
        var duplicate = header with { Brand = "备选" };
        var last = Line(header.ProjectId, 2);
        Assert.True(Equal([header, duplicate, last], [last, header, duplicate]));
        Assert.False(Equal([header, duplicate, last], [last, duplicate, header]));
        Assert.False(Equal([header], [header with { Id = Guid.NewGuid() }]));
        Assert.False(Equal([header], [header with { Remark = "" }]));
        Assert.False(Equal([header], [header with { Material = "铝" }]));
        Assert.False(Equal([header], [header with { Specification = "M6" }]));
        var stamp = new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.FromHours(8));
        Assert.False(Equal([header with { DeletedAt = stamp }], [header with { DeletedAt = stamp.ToUniversalTime() }]));
        var nested = last with { DeletedAt = stamp };
        Assert.False(Equal([header with { MaintainedItem = nested }],
            [header with { MaintainedItem = nested with { DeletedAt = stamp.ToUniversalTime() } }]));
    }
}
