using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record BomSummaryEdit(IReadOnlyList<Guid> ItemIds, string Fingerprint, IReadOnlyList<string> Fields, BomItemInput Values,
    IReadOnlyDictionary<Guid, decimal>? QuantityAllocations = null);

public sealed record BomSummarySave(IReadOnlyList<BomSummaryEdit> Edits, IReadOnlyList<Guid>? Order = null,
    IReadOnlySet<Guid>? ConfigurationSources = null);

public static class BomSummaryProjection
{
    public const int LargeEditorRowCount = 1024;

    private static string Normalize(string? value) => value?.Trim().ToUpperInvariant() ?? string.Empty;

    private static object AttributeKey(BomItem item) => new {
        Copy = item.CopiedFromBomItemId.HasValue ? item.Id : (Guid?)null, Heat = Normalize(item.HeatTreatment),
        item.SourceDocumentId, Configuration = Normalize(item.SourceConfiguration), item.Kind, item.IsManuallyExcluded, item.IsPendingRemoval,
        Name = Normalize(item.Name), Model = Normalize(item.Specification), Brand = Normalize(item.Brand), Material = Normalize(item.Material),
        Unit = Normalize(item.Unit), Surface = Normalize(item.SurfaceTreatment), Weight = Normalize(item.Weight), Remark = Normalize(item.Remark), Revision = Normalize(item.Revision)
    };

    public static IReadOnlyList<BomItem> Group(IReadOnlyList<BomItem> items, bool includeFingerprint = true) =>
        Group(items, includeFingerprint, null);

    private static IReadOnlyList<BomItem> Group(IReadOnlyList<BomItem> items, bool includeFingerprint,
        IReadOnlySet<Guid>? fingerprintOwners, EditorRows? editorRows = null)
    {
        // Only unnumbered source rows can inherit a unique code. Conflicting codes stay ambiguous.
        var codesByAttributes = new Dictionary<object, string>();
        if (items.Any(item => item.SourceDocumentId.HasValue && string.IsNullOrWhiteSpace(item.DrawingNumber)))
        {
            foreach (var item in items)
            {
                if (!item.SourceDocumentId.HasValue || string.IsNullOrWhiteSpace(item.DrawingNumber)) continue;
                var key = AttributeKey(item);
                var code = Normalize(item.DrawingNumber);
                if (!codesByAttributes.TryAdd(key, code) && codesByAttributes[key] != code)
                    codesByAttributes[key] = string.Empty;
            }
        }

        // The optional serialized rows belong to this editor read only.
        using var buffer = includeFingerprint ? new SummaryBuffer() : null;
        return items.GroupBy(item =>
        {
            var code = Normalize(item.DrawingNumber);
            object? identity = null;
            if (code.Length == 0)
            {
                identity = item.SourceDocumentId.HasValue ? AttributeKey(item) : item.Id;
                if (item.SourceDocumentId.HasValue) code = codesByAttributes.GetValueOrDefault(identity, string.Empty);
            }
            return new {
                item.Kind, item.IsManuallyExcluded, item.IsPendingRemoval, item.EngineeringKitReferenceId, item.RelationMainBomItemId,
                History = item.HistoricalOrigin is null ? (Guid?)null : item.Id,
                Copy = item.CopiedFromBomItemId.HasValue ? item.Id : (Guid?)null,
                ConfiguredMain = item.RelationAllocations.Count > 0 && !item.EngineeringKitReferenceId.HasValue ? item.Id : (Guid?)null,
                DeletedSource = item.IsManuallyExcluded && item.SourceDocumentId.HasValue,
                Code = code, Unit = Normalize(item.Unit), Revision = Normalize(item.Revision),
                Publication = Normalize(item.DisplayRevision ?? "未发布"),
                item.IsPublishedInBom, item.BomPublishedVersion,
                Identity = code.Length == 0 ? identity : null
            };
        })
        .Select((group, index) => {
            // Preserve stable ordering, but avoid a sorting pipeline for every one- or two-row group.
            var members = group.ToArray();
            if (members.Length == 2)
            {
                if (CompareMembers(members[0], members[1]) > 0)
                    (members[0], members[1]) = (members[1], members[0]);
            }
            else if (members.Length > 2)
                members = members.OrderBy(item => string.IsNullOrWhiteSpace(item.DrawingNumber))
                    .ThenBy(item => item.Sequence).ThenBy(item => item.Id).ToArray();

            var owner = members[0];
            var ids = new Guid[members.Length];
            var tokens = new Dictionary<Guid, string>();
            var complete = true;
            var confirmed = true;
            var replacement = false;
            decimal quantity = 0;
            for (var i = 0; i < members.Length; i++)
            {
                var row = members[i];
                ids[i] = row.Id;
                complete &= row.IsComplete;
                confirmed &= row.ReleaseConfirmation is not null;
                quantity += row.Quantity;
                replacement |= BomInventoryReplacement.IsActive(row);
                if (row.ReleaseReviewTokens is { } existing)
                {
                    if (existing.Count == 1 && existing.TryGetValue(row.Id, out var ownToken))
                        tokens.Add(row.Id, ownToken);
                    else
                        foreach (var token in existing) tokens.Add(token.Key, token.Value);
                }
            }
            var summary = owner with {
                Sequence = index + 1, Quantity = quantity, IsComplete = complete,
                InventoryReplacementMaterialCode = replacement ? owner.DrawingNumber : null,
                SummaryItemIds = ids, ReleaseReviewTokens = tokens,
                ReleaseConfirmation = confirmed ? owner.ReleaseConfirmation : null,
                SummaryFingerprint = buffer is not null && (fingerprintOwners is null || fingerprintOwners.Contains(owner.Id))
                    ? buffer.Compute(members, reuse: editorRows) : null
            };
            return replacement ? BomInventoryReplacement.WithOriginals(summary, members.SelectMany(BomInventoryReplacement.ReadOriginals))
                : BomInventoryReplacement.Normalize(summary);
        }).ToArray();
    }

    private static int CompareMembers(BomItem a, BomItem b)
    {
        var missing = string.IsNullOrWhiteSpace(a.DrawingNumber).CompareTo(string.IsNullOrWhiteSpace(b.DrawingNumber));
        if (missing != 0) return missing;
        var order = a.Sequence.CompareTo(b.Sequence);
        return order != 0 ? order : a.Id.CompareTo(b.Id);
    }

    // A maintained total replaces the old occurrences in its summary group. Reconcile the
    // baseline only for selected owners; deferred groups retain their original frozen rows.
    internal static IReadOnlyList<BomItem> BaselineForSelectedTotals(IReadOnlyList<BomItem> previous,
        IReadOnlyList<BomItem> current, IReadOnlyList<BomItem> selected, IReadOnlyList<Guid>? confirmedRemoved = null)
    {
        var owners = selected.Where(item => item.IsSummaryQuantity && !item.EngineeringKitReferenceId.HasValue
            && !item.RelationMainBomItemId.HasValue && item.RelationAllocations.Count == 0).Select(item => item.Id).ToHashSet();
        if (owners.Count == 0) return previous;
        var retained = current.Select(item => item.Id).Concat(confirmedRemoved ?? []).ToHashSet();
        var absorbed = new HashSet<Guid>();
        var totals = new Dictionary<Guid, decimal>();
        var old = previous.ToDictionary(item => item.Id);
        foreach (var group in Group(previous, includeFingerprint: false))
        {
            var members = group.SummaryItemIds!;
            if (members.Count < 2) continue;
            var selectedOwners = members.Where(owners.Contains).ToArray();
            if (selectedOwners.Length != 1) continue;
            var owner = selectedOwners[0];
            var missing = members.Where(id => !retained.Contains(id)).ToArray();
            if (missing.Length == 0) continue;
            absorbed.UnionWith(missing);
            totals[owner] = old[owner].Quantity + missing.Sum(id => old[id].Quantity);
        }
        if (absorbed.Count == 0) return previous;
        return previous.Where(item => !absorbed.Contains(item.Id)).Select(item =>
            totals.TryGetValue(item.Id, out var quantity) ? item with { Quantity = quantity } : item).ToArray();
    }

    public static void VerifyBatch(IReadOnlyList<BomItem> expectedRows, IReadOnlySet<BomKind>? affectedKinds,
        IEnumerable<BomItem> current)
    {
        // A batch rewrites whole categories, including unselected rows. Ignore unrelated categories.
        var expected = affectedKinds is null ? expectedRows : expectedRows.Where(item => affectedKinds.Contains(item.Kind));
        if (Fingerprint(expected) != Fingerprint(current))
            throw new PdmConflictException("BOM 已被其他操作修改，请刷新后重新选择物料。");
    }

    // Bind the complete persisted working set, including the empty set, to its project and category.
    public static string EditBase(Guid projectId, BomKind kind, string fingerprint) =>
        $"{projectId:N}/{kind}/{fingerprint}";

    // One editor read requires both a working-set fingerprint and group fingerprints.
    // Only the caller that verified the master/attachment inputs are unchanged may reuse
    // rows. Each digest still has its own ID order, array delimiters and SHA-256 computation.
    public static IReadOnlyList<BomItem> GroupEditorRows(IReadOnlyList<BomItem> working,
        IReadOnlyList<BomItem> display, Action<string> capture)
    {
        using var cache = new EditorRows(working.Count);
        using var buffer = new SummaryBuffer();
        capture(buffer.Compute(working, collect: cache));
        return Group(display, true, null, cache);
    }

    private sealed class EditorRows(int count) : IDisposable
    {
        // Cap retained bytes per request. Larger fields simply use the normal serializer.
        private const int MaxRowBytes = 64 * 1024;
        // 大表使用较少的缓冲块，减少同时读取时同一池中反复租用、归还和分配。
        private readonly int blockSize = count >= LargeEditorRowCount ? 512 * 1024 : MaxRowBytes;
        private const int MaxBytes = 8 * 1024 * 1024;
        private readonly Dictionary<Guid, (bool Complete, ReadOnlyMemory<byte> Json)> rows = new(count);
        private readonly List<byte[]> blocks = [];
        private Memory<byte> free;

        public void Add(BomItem item, ReadOnlySpan<byte> json)
        {
            if (!rows.TryAdd(item.Id, default))
            {
                // Never reuse an ambiguous ID, including older data with duplicate IDs.
                rows[item.Id] = default;
                return;
            }
            if (json.Length > MaxRowBytes || json.Length < 2 || json[0] != (byte)'{' || json[^1] != (byte)'}') return;
            if (json.Length > free.Length)
            {
                if (blocks.Count >= MaxBytes / blockSize) return;
                var block = System.Buffers.ArrayPool<byte>.Shared.Rent(blockSize);
                blocks.Add(block);
                free = block.AsMemory(0, blockSize);
            }
            json.CopyTo(free.Span);
            rows[item.Id] = (item.IsComplete, free[..json.Length]);
            free = free[json.Length..];
        }

        public bool Write(Utf8JsonWriter writer, BomItem item)
        {
            if (!rows.TryGetValue(item.Id, out var row) || row.Json.IsEmpty || item.IsComplete != row.Complete)
                return false;
            // The source is the same generated serializer, never client-provided JSON.
            writer.WriteRawValue(row.Json.Span, skipInputValidation: true);
            return true;
        }

        public void Dispose()
        {
            foreach (var block in blocks)
                System.Buffers.ArrayPool<byte>.Shared.Return(block, clearArray: true);
        }
    }

    // Keep the persisted SHA-256 input byte-for-byte compatible. The source-generated writer
    // handles both a complete working BOM and the much smaller individual summary groups.
    private sealed class SummaryBuffer : IDisposable
    {
        private const int FlushThreshold = 16 * 1024;
        private readonly System.Buffers.ArrayBufferWriter<byte> bytes = new();
        private readonly Utf8JsonWriter writer;

        // 仅写入源生成器或本次请求中同一生成器产出的 JSON，字段值仍按原编码器转义。
        public SummaryBuffer() => writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { SkipValidation = true });

        public string Compute(IReadOnlyList<BomItem> items, EditorRows? collect = null, EditorRows? reuse = null)
        {
            var rows = items;
            // 两行组仍按 ID 写入，直接按下标反向取值，保留调用方的显示顺序。
            var reversePair = items.Count == 2 && items[0].Id.CompareTo(items[1].Id) > 0;
            for (var i = 1; items.Count > 2 && i < items.Count; i++)
            {
                if (items[i - 1].Id.CompareTo(items[i].Id) <= 0) continue;
                rows = items.OrderBy(item => item.Id).ToArray();
                break;
            }
            bytes.ResetWrittenCount();
            if (rows.Count >= 16) _ = bytes.GetMemory(FlushThreshold * 2);
            writer.Reset(bytes);
            IncrementalHash? digest = null;
            try
            {
                var json = BomFingerprintJson.Default.BomFingerprintRow;
                var write = json.SerializeHandler;
                writer.WriteStartArray();
                for (var i = 0; i < rows.Count; i++)
                {
                    var item = rows[reversePair ? 1 - i : i];
                    if (reuse is null || !reuse.Write(writer, item))
                    {
                        // Skip the compact writer's leading comma on every non-first row.
                        var start = collect is null ? 0 : bytes.WrittenCount + writer.BytesPending + (i == 0 ? 0 : 1);
                        var row = new BomFingerprintRow(Input(item), item.Kind, item.PropertyWritebackStatus,
                            item.ReconciliationStatus, item.ReconciliationNote, item.ReconciliationUpdatedBy,
                            item.ReconciliationUpdatedAt, item.DeletedAt, item.DeletedBy, item.DeleteReason,
                            item.RelationMainBomItemId, item.SourceQuantityState, item.MasterFilledFields,
                            item.CopiedFromBomItemId, item.CopiedFromReleasePackageId,
                            item.InventoryReplacementOriginalMaterialCodes, item.RelationAllocations,
                            item.EngineeringKitRelationAllocations, item.Source, item.IsManuallyOverridden,
                            item.IsPendingRemoval, item.IsReleaseExcluded, item.ReleaseExclusionReason, item.IsManuallyExcluded);
                        if (write is not null) write(writer, row);
                        else JsonSerializer.Serialize(writer, row, json);
                        if (collect is not null)
                        {
                            writer.Flush();
                            collect.Add(item, bytes.WrittenSpan[start..]);
                        }
                    }
                    if (writer.BytesPending + bytes.WrittenCount < FlushThreshold) continue;
                    digest ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    writer.Flush();
                    digest.AppendData(bytes.WrittenSpan);
                    bytes.ResetWrittenCount();
                }
                writer.WriteEndArray();
                writer.Flush();
                if (digest is null)
                {
                    Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
                    SHA256.HashData(bytes.WrittenSpan, hash);
                    return Convert.ToHexString(hash);
                }
                digest.AppendData(bytes.WrittenSpan);
                return Convert.ToHexString(digest.GetHashAndReset());
            }
            finally { digest?.Dispose(); }
        }

        public void Dispose() => writer.Dispose();
    }

    public static string Fingerprint(IEnumerable<BomItem> items)
    {
        using var buffer = new SummaryBuffer();
        return buffer.Compute(items as IReadOnlyList<BomItem> ?? items.ToArray());
    }

    public static IReadOnlyList<BomItemInput> Expand(IReadOnlyList<BomItem> existing,
        IReadOnlyList<BomSummaryEdit> edits, IReadOnlyList<BomItemInput> additions, IReadOnlyList<Guid>? order = null,
        IReadOnlySet<Guid>? configurationSources = null)
    {
        // Keep full grouping and membership checks for all rows. Only submitted group owners
        // consume the group fingerprint, including removal and quantity changes.
        var owners = edits.Where(edit => edit.ItemIds.Count != 0).Select(edit => edit.ItemIds[0]).ToHashSet();
        var groups = Group(existing, owners.Count != 0, owners).ToDictionary(item => item.Id);
        var updated = existing.Where(item => !item.IsManuallyExcluded).ToDictionary(item => item.Id, Input);
        var seen = new HashSet<Guid>();
        var changedQuantities = new HashSet<Guid>();
        foreach (var edit in edits)
        {
            if (edit.ItemIds.Count == 0 || !groups.TryGetValue(edit.ItemIds[0], out var group)
                || group.IsManuallyExcluded || group.SummaryFingerprint != edit.Fingerprint
                || !group.SummaryItemIds!.ToHashSet().SetEquals(edit.ItemIds))
                throw new PdmConflictException("汇总物料已变化，请刷新BOM后重试。");
            if (edit.Fields.SequenceEqual(["removeEngineeringKit"]))
            {
                if (!group.EngineeringKitReferenceId.HasValue) throw new PdmRuleException("只有套件引用可以通过汇总保存移除。");
                foreach (var id in edit.ItemIds) {
                    if (!seen.Add(id)) throw new PdmRuleException("同一汇总物料不能重复提交。");
                    updated.Remove(id);
                }
                continue;
            }
            var fields = edit.Fields.Where(field => field != "engineeringKitReference").ToArray();
            if (edit.Fields.Contains("engineeringKitReference") && (edit.Values.EngineeringKitReferenceId != group.EngineeringKitReferenceId
                || edit.Values.EngineeringKitRevisionId != group.EngineeringKitRevisionId || edit.Values.EngineeringKitComponentId != group.EngineeringKitComponentId))
                throw new PdmRuleException("已有套件的来源不能改写，请移除整个引用后重新添加。");
            if (fields.Any(field => field is not ("drawingNumber" or "name" or "unit" or "material" or "specification" or "remark" or "brand" or "surfaceTreatment" or "heatTreatment" or "weight" or "isWearPart" or "impactStage" or "inventoryReplacementMaterialCode" or "inventoryReplacementOriginalMaterialCode" or "revision" or "quantity" or "kind")))
                throw new PdmRuleException("汇总BOM包含不支持的修改字段。");
            if (edit.Fields.Contains("quantity"))
            {
                changedQuantities.Add(group.Id);
                var unit = fields.Contains("unit") ? edit.Values.Unit : group.Unit;
                U9UnitCatalog.RequireWholeQuantity(edit.Values.Quantity, unit, $"物料“{group.DrawingNumber}”的汇总数量");
                if (edit.Values.Quantity < 0 || decimal.Round(edit.Values.Quantity, 4) != edit.Values.Quantity)
                    throw new PdmRuleException("数量不能小于0，且最多支持4位小数。");

            }
            for (var index = 0; index < edit.ItemIds.Count; index++)
            {
                var id = edit.ItemIds[index];
                if (!seen.Add(id)) throw new PdmRuleException("同一汇总物料不能重复提交。");
                var value = updated[id];
                foreach (var field in fields)
                    value = field switch {
                        "drawingNumber" => value with { DrawingNumber = edit.Values.DrawingNumber },
                        "name" => value with { Name = edit.Values.Name },
                        "unit" => value with { Unit = edit.Values.Unit },
                        "material" => value with { Material = edit.Values.Material },
                        "specification" => value with { Specification = edit.Values.Specification },
                        "remark" => value with { Remark = edit.Values.Remark },
                        "brand" => value with { Brand = edit.Values.Brand },
                        "surfaceTreatment" => value with { SurfaceTreatment = edit.Values.SurfaceTreatment },
                        "heatTreatment" => value with { HeatTreatment = edit.Values.HeatTreatment },
                        "weight" => value with { Weight = edit.Values.Weight },
                        "isWearPart" => value with { IsWearPart = edit.Values.IsWearPart },
                        "impactStage" => value with { ImpactStage = edit.Values.ImpactStage },
                        "inventoryReplacementMaterialCode" => value with { InventoryReplacementMaterialCode = edit.Values.InventoryReplacementMaterialCode },
                        "inventoryReplacementOriginalMaterialCode" => value with { InventoryReplacementOriginalMaterialCode = edit.Values.InventoryReplacementOriginalMaterialCode },
                        "revision" => value with { Revision = edit.Values.Revision },
                        _ => value
                    };
                if (edit.Fields.Contains("quantity"))
                {
                    var quantity = index == 0 ? edit.Values.Quantity : 0;
                    value = value with { Quantity = quantity };
                }
                updated[id] = value;
            }
        }
        // Working BOM quantities are maintained once per material, independently of CAD occurrences.
        // Archive/reference snapshots remain the source of the original structure and quantities.
        var relationOwners = existing.Where(item => item.RelationMainBomItemId.HasValue).Select(item => item.RelationMainBomItemId!.Value).ToHashSet();
        foreach (var group in groups.Values.Where(group => changedQuantities.Contains(group.Id) && !group.EngineeringKitReferenceId.HasValue
                     && !group.RelationMainBomItemId.HasValue && group.RelationAllocations.Count == 0
                     && !group.SummaryItemIds!.Any(id => relationOwners.Contains(id) || configurationSources?.Contains(id) == true)))
        {
            var members = group.SummaryItemIds!.Where(updated.ContainsKey).ToArray();
            if (members.Length == 0) continue;
            var total = members.Sum(id => updated[id].Quantity);
            U9UnitCatalog.RequireWholeQuantity(total, updated[members[0]].Unit, $"物料“{group.DrawingNumber}”的汇总数量");
            updated[members[0]] = updated[members[0]] with { Quantity = total, IsSummaryQuantity = true, ConsolidatedSourceIds = members };
            foreach (var id in members.Skip(1)) updated.Remove(id);
        }
        if (additions.Any(item => item.Id.HasValue)) throw new PdmRuleException("新增汇总行不能指定已有实例ID。");
        var ranks = new Dictionary<Guid, int>();
        if (order is not null)
        {
            if (order.Distinct().Count() != order.Count) throw new PdmRuleException("汇总排序不能包含重复物料。");
            // order 仅包含已有汇总行。新增行的 Sequence 则是包含新增行在内的位置。
            // 先为新增行留出位置，再把同一汇总行对应的来源实例放在一起。
            var addedPositions = new Queue<int>(additions.Select(item => item.Sequence).Order());
            var position = 1;
            foreach (var groupId in order)
            {
                if (!groups.TryGetValue(groupId, out var group) || group.IsManuallyExcluded)
                    throw new PdmConflictException("汇总排序已变化，请刷新BOM。");
                while (addedPositions.TryPeek(out var addedPosition) && addedPosition <= position)
                {
                    addedPositions.Dequeue();
                    position++;
                }
                foreach (var id in group.SummaryItemIds!) ranks[id] = position;
                position++;
            }
        }
        return updated.Values.Concat(additions).OrderBy(item => item.Id.HasValue && ranks.TryGetValue(item.Id.Value, out var rank) ? rank : item.Sequence)
            .ThenBy(item => item.Sequence)
            .Select((item, index) => item with { Sequence = index + 1 }).ToArray();
    }

    public static BomItemInput Input(BomItem item) => new(item.Sequence, item.DrawingNumber, item.Name, item.Quantity,
        item.Unit, item.Material, item.Specification, item.Revision, item.IsComplete, item.SourceDocumentId,
        item.SourceConfiguration, item.Remark, item.Brand, item.SurfaceTreatment, item.Weight, item.IsPendingClassification,
        item.IsManualUnmatched, item.IsManuallyRetained, item.Id, item.SourceInstancePath, item.ParentDrawingNumber,
        item.HeatTreatment, item.EngineeringKitReferenceId, item.EngineeringKitId, item.EngineeringKitRevisionId,
        item.EngineeringKitCode, item.EngineeringKitVersionNumber, item.EngineeringKitComponentId,
        item.EngineeringKitComponentOptional, item.IsWearPart, item.ImpactStage, item.InventoryReplacementMaterialCode,
        item.IsSummaryQuantity || item.Source == "Summary", InventoryReplacementOriginalMaterialCode: item.InventoryReplacementOriginalMaterialCode);
}

internal readonly record struct BomFingerprintRow(
    BomItemInput Values, BomKind Kind, CadPropertyWritebackStatus? PropertyWritebackStatus,
    string? ReconciliationStatus, string? ReconciliationNote, string? ReconciliationUpdatedBy,
    DateTimeOffset? ReconciliationUpdatedAt, DateTimeOffset? DeletedAt, string? DeletedBy, string? DeleteReason,
    Guid? RelationMainBomItemId, BomSourceQuantityState? SourceQuantityState, BomMasterFields MasterFilledFields,
    Guid? CopiedFromBomItemId, Guid? CopiedFromReleasePackageId,
    IReadOnlyList<string>? InventoryReplacementOriginalMaterialCodes,
    IReadOnlyList<MaterialRelationAllocation> RelationAllocations,
    IReadOnlyList<MaterialRelationAllocation> EngineeringKitRelationAllocations,
    string Source, bool IsManuallyOverridden, bool IsPendingRemoval,
    bool IsReleaseExcluded, string? ReleaseExclusionReason, bool IsManuallyExcluded);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(BomFingerprintRow))]
internal partial class BomFingerprintJson : JsonSerializerContext;
