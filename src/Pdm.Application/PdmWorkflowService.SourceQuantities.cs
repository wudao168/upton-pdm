using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    private static IReadOnlyList<BomSourceQuantityDifference> PreviewSourceQuantities(IEnumerable<BomItem> rows,
        IReadOnlyDictionary<Guid, BomItem> existing, Guid snapshot)
    {
        var result = new List<BomSourceQuantityDifference>();
        var accessoryOwners = existing.Values.Where(row => row.RelationMainBomItemId.HasValue && !row.IsManuallyExcluded)
            .Select(row => row.RelationMainBomItemId).ToHashSet();
        foreach (var group in rows.Where(IsQuantitySource).GroupBy(QuantityGroup, StringComparer.OrdinalIgnoreCase))
        {
            var row = group.FirstOrDefault(IsSummary) ?? group.First();
            var state = row.SourceQuantityState;
            if (state is null || (state.Maintained is null || state.Maintained == state.Current)
                && (state.Previous is null || state.Previous == state.Current)) continue;
            var active = group.Where(item => !item.IsPendingRemoval).ToArray();
            var canFollow = active.Length == 1 && IsSummary(row) && !row.EngineeringKitReferenceId.HasValue
                && !accessoryOwners.Contains(row.Id) && row.RelationAllocations.Count == 0
                && row.EngineeringKitRelationAllocations.Count == 0;
            var token = state.Maintained.HasValue ? Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                snapshot, group.Key, state, rows = active.OrderBy(item => item.Id).Select(item => new
                {
                    item.Id, item.Quantity, old = existing.GetValueOrDefault(item.Id)?.SourceQuantityState
                })
            }))) : "";
            result.Add(new(row.Id, row.DrawingNumber, row.Name, state.Previous, state.Current, state.Maintained,
                active.Sum(item => item.Quantity), null, state.Decision, state.Reason, token, canFollow));
        }
        return result;
    }

    // 仅在用户打开差异时查询已发布基线，自动存档和纯来源读取均不扫描发布历史。
    private async Task<BomGenerationResult> WithPublishedSourceQuantitiesAsync(Guid projectId, BomGenerationResult result, CancellationToken ct)
    {
        var rows = result.StandardItems.Concat(result.NonStandardItems).ToDictionary(row => row.Id);
        var published = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in result.QuantityDifferences.Select(diff => rows[diff.ItemId].Kind).Distinct())
        {
            var baseline = await ReleasedBomBaselineAsync(projectId, kind, ct);
            foreach (var group in baseline.Items.Where(IsQuantitySource).GroupBy(QuantityGroup, StringComparer.OrdinalIgnoreCase))
                published[group.Key] = group.Sum(row => row.Quantity);
        }
        return result with { QuantityDifferences = result.QuantityDifferences.Select(diff =>
            published.TryGetValue(QuantityGroup(rows[diff.ItemId]), out var amount) ? diff with { ReleasedQuantity = amount } : diff).ToArray() };
    }

    private async Task<IReadOnlyList<BomItem>> ResolveSourceQuantityAsync(Guid projectId, Guid itemId,
        ResolveBomItemCommand command, string actor, UserRole role, CancellationToken ct)
    {
        await RequireBomEditPermissionAsync(projectId, actor, role, BomKind.Standard, ct, "update");
        var reason = command.Reason?.Trim();
        if (command.Action == "quantity-retain" && (string.IsNullOrEmpty(reason) || reason.Length > 200))
            throw new PdmRuleException("保留人工数量时请填写原因，最多 200 字。");
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, ct)
            ?? throw new PdmRuleException("项目尚无已存档的设计树。");
        if (snapshot.Root.HasPendingStructureIndex) throw new PdmRuleException("图档结构不完整，请在结构更新完成后再处理数量。");
        var source = await repository.ReadArchiveBomSourceAsync(projectId, ct);
        var row = source.Items.SingleOrDefault(item => item.Id == itemId && IsQuantitySource(item) && IsSummary(item) && !item.IsPendingRemoval)
            ?? throw new PdmConflictException("人工汇总行已变化，请重新核对。");
        var preview = await GenerateMechanicalBomFromSnapshotCoreAsync(projectId, snapshot, actor, ct, false, true, false, source);
        var diff = preview.QuantityDifferences.SingleOrDefault(item => item.ItemId == itemId);
        var group = source.Items.Where(item => IsQuantitySource(item) && !item.IsPendingRemoval && IsSummary(item)
            && string.Equals(QuantityGroup(item), QuantityGroup(row), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (diff is null || diff.ManualQuantity != group.Sum(item => item.Quantity) || diff.ExpectedToken != command.ExpectedToken)
            throw new PdmConflictException("图档来源或人工数量已变化，请重新核对。");
        await EnsureBomRowsAvailableAsync(projectId, group, ct);
        var follow = command.Action == "quantity-follow";
        if (follow && (!diff.CanFollow || group.Length != 1 || row.RelationAllocations.Count > 0 || row.EngineeringKitReferenceId.HasValue))
            throw new PdmRuleException("含多个分配行、套件或关联配件，请先核对并在工作BOM调整数量。");
        var remove = follow && diff.SourceQuantity == 0;
        if (remove) await RequireBomEditPermissionAsync(projectId, actor, role, row.Kind, ct, "delete");
        var now = timeProvider.GetUtcNow();
        var decision = command.Action["quantity-".Length..];
        var note = decision switch
        {
            "retain" => $"已保留人工数量 {diff.ManualQuantity:0.####}，原因：{reason}",
            "follow" => remove ? "已确认跟随图档来源，数量为零，转入回收站。" : $"已确认本次跟随图档来源数量 {diff.SourceQuantity:0.####}。",
            _ => $"人工数量 {diff.ManualQuantity:0.####}，图档来源 {diff.SourceQuantity:0.####}，待确认。"
        };
        var ids = group.Select(item => item.Id).ToHashSet();
        var state = new BomSourceQuantityState(diff.PreviousQuantity, diff.SourceQuantity, follow ? diff.SourceQuantity : diff.ManualQuantity,
            decision, decision == "retain" ? reason : null);
        var updated = source.Items.Select(item => !ids.Contains(item.Id) ? item : item with
        {
            Quantity = follow && !remove ? diff.SourceQuantity : item.Quantity,
            IsManuallyExcluded = remove, DeletedAt = remove ? now : null, DeletedBy = remove ? actor : null,
            IsManuallyRetained = !remove, IsManualUnmatched = false, IsPendingClassification = !remove && item.IsPendingClassification,
            DeleteReason = remove ? note : null, SourceQuantityState = state,
            ReconciliationStatus = remove ? ReconcileManuallyExcluded : decision switch { "retain" => "QuantityRetained", "follow" => "SourceMatched", _ => AssemblyQuantityMismatch },
            ReconciliationNote = note, ReconciliationUpdatedBy = actor, ReconciliationUpdatedAt = now
        }).ToLookup(item => item.Kind);
        var draft = new ArchiveBomDraft(row.Kind, updated[row.Kind].Where(IsPublishableBomItem).ToArray(),
            updated[row.Kind].Any(item => !item.IsPendingRemoval && !item.IsManuallyExcluded));
        var audit = new AuditEntry(Guid.NewGuid(), now, actor, "bom.source.quantity", nameof(BomItem), row.Id.ToString(),
            $"{row.DrawingNumber}：图档 {diff.SourceQuantity:0.####}，人工 {diff.ManualQuantity:0.####}。{note}");
        await repository.ApplyBomBatchAsync(projectId, updated[BomKind.Standard].ToArray(), updated[BomKind.NonStandard].ToArray(),
            updated[BomKind.Unclassified].ToArray(), [], updated[BomKind.Virtual].ToArray(), updated[BomKind.ComponentDrawing].ToArray(),
            [], [audit], ct, explicitlyRemovedItems: remove ? ids : null, archive: new ArchiveBomWrite(snapshot.SnapshotId, source, actor, [draft]));
        return updated[row.Kind].ToArray();
    }
}
