using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomSummaryFingerprintCompatibilityTests
{
    // Unchanged v1 representation, kept independent from the generated serializer.
    private static string Original(IEnumerable<BomItem> items) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(items.OrderBy(item => item.Id).Select(item => new {
            Values = BomSummaryProjection.Input(item), item.Kind, item.PropertyWritebackStatus, item.ReconciliationStatus,
            item.ReconciliationNote, item.ReconciliationUpdatedBy, item.ReconciliationUpdatedAt,
            item.DeletedAt, item.DeletedBy, item.DeleteReason, item.RelationMainBomItemId, item.SourceQuantityState,
            item.MasterFilledFields, item.CopiedFromBomItemId, item.CopiedFromReleasePackageId,
            item.InventoryReplacementOriginalMaterialCodes, item.RelationAllocations, item.EngineeringKitRelationAllocations,
            item.Source, item.IsManuallyOverridden, item.IsPendingRemoval, item.IsReleaseExcluded, item.ReleaseExclusionReason, item.IsManuallyExcluded
        }))));

    [Fact]
    public void PreserveWorkingAndGroupFingerprintsWithHistoryNestedRelationsAndEscaping()
    {
        var project = Guid.NewGuid();
        var allocationGroup = new MaterialRelationAllocationGroup(Guid.NewGuid(), "测试选项", [Guid.NewGuid(), Guid.NewGuid()])
        {
            Options = [new MaterialRelationAllocatedOption(Guid.NewGuid(), "001", "选项", null, "品牌", "个", default, 1.25m, 5m)]
        };
        var allocation = new MaterialRelationAllocation(Guid.NewGuid(), "配置", 1.25m, Guid.NewGuid(), 1, [allocationGroup]);
        var stamp = new DateTimeOffset(2026, 12, 30, 10, 25, 0, TimeSpan.FromHours(8));
        var rows = Enumerable.Range(0, 201).Select(i =>
            new BomItem(Guid.NewGuid(), project, BomKind.Electrical, i + 1, "P" + i / 3, "端子", 1.00m, "001", null, "PLC", "W1", true)
            {
                Remark = "中文 \"\\\r\n<>+&" + new string('板', i),
                ReconciliationUpdatedAt = stamp, DeletedAt = stamp.ToUniversalTime(),
                EngineeringKitRelationAllocations = i % 2 == 0 ? [allocation] : [],
                RelationAllocations = i % 4 == 0 ? [allocation] : [],
                InventoryReplacementOriginalMaterialCodes = i % 3 == 0 ? ["甲", "乙"] : null,
                SourceQuantityState = new BomSourceQuantityState(null, 1, 1.00m)
                {
                    History = i % 11 == 0
                        ? new HistoricalBomOrigin(Guid.NewGuid(), "企业", "组织", "母件", "V1", 2, "编码", "个", 1m, "1", "{}", stamp) { IsArchived = true }
                        : null
                },
                PropertyWritebackStatus = CadPropertyWritebackStatus.Pending,
                MasterFilledFields = BomMasterFields.Brand, IsManuallyOverridden = true, IsPendingRemoval = i % 5 == 0
            }).ToArray();
        var byId = rows.ToDictionary(row => row.Id);
        foreach (var count in new[] { 0, 1, 2, 3, 16, 65, rows.Length })
        {
            var subset = rows.Take(count).Reverse().ToArray();
            Assert.Equal(Original(subset), BomSummaryProjection.Fingerprint(subset));
            Assert.Equal(Original(subset), BomSummaryProjection.Fingerprint(subset.Where(_ => true)));
            foreach (var summary in BomSummaryProjection.Group(subset))
                Assert.Equal(Original(summary.SummaryItemIds!.Select(id => byId[id])), summary.SummaryFingerprint);
            Assert.All(BomSummaryProjection.Group(subset, includeFingerprint: false), summary => Assert.Null(summary.SummaryFingerprint));
        }
    }

    [Fact]
    public void EditingOneGroupStillRequiresItsOwnerCompleteMembershipAndCurrentFingerprint()
    {
        var project = Guid.NewGuid();
        var rows = Enumerable.Range(0, 24).Select(i => new BomItem(Guid.NewGuid(), project, BomKind.Standard, i + 1,
            "P" + i / 2, "端子", 1, "001", null, "PLC", "W1", true)).ToArray();
        var group = BomSummaryProjection.Group(rows)[3];
        var ids = group.SummaryItemIds!;
        var edit = new BomSummaryEdit(ids, group.SummaryFingerprint!, ["remark"], BomSummaryProjection.Input(group) with { Remark = "已复核" });
        var saved = BomSummaryProjection.Expand(rows, [edit], []);
        Assert.Equal(rows.Length, saved.Count);
        foreach (var row in saved)
            Assert.Equal(ids.Contains(row.Id!.Value) ? "已复核" : null, row.Remark);
        foreach (var invalid in new[] {
            edit with { Fingerprint = "stale" }, edit with { ItemIds = [ids[0]] }, edit with { ItemIds = [] },
            edit with { ItemIds = ids.Reverse().ToArray() } })
            Assert.Throws<PdmConflictException>(() => BomSummaryProjection.Expand(rows, [invalid], []));
        var changed = rows.Select(row => row.Id == ids[1] ? row with { Quantity = 5 } : row).ToArray();
        Assert.Throws<PdmConflictException>(() => BomSummaryProjection.Expand(changed, [edit], []));
    }
}
