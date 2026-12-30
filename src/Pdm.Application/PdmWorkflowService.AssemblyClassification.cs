using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    // 按实例路径缩小匹配范围。旧版本空路径、单根移入多根及跨实例人工汇总仍由 SameBomSource / SourceRow 核实。
    private sealed class MechanicalSourceIndex
    {
        private readonly ILookup<Guid?, BomItem> byDocument;
        private readonly ILookup<string, BomItem> byPath;
        private readonly ILookup<Guid?, BomItem> fallback;

        public MechanicalSourceIndex(IEnumerable<BomItem> source)
        {
            var rows = source.Where(row => row.SourceDocumentId.HasValue).ToArray();
            byDocument = rows.ToLookup(row => row.SourceDocumentId);
            byPath = rows.Where(row => !string.IsNullOrWhiteSpace(row.SourceInstancePath))
                .ToLookup(row => LegacyPath(row.SourceInstancePath!.Trim()), StringComparer.OrdinalIgnoreCase);
            fallback = rows.Where(row => string.IsNullOrWhiteSpace(row.SourceInstancePath) || IsSummary(row))
                .ToLookup(row => row.SourceDocumentId);
        }

        public IEnumerable<BomItem> For(Guid? id, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return byDocument[id];
            var key = LegacyPath(path.Trim());
            return byPath[key].Where(row => row.SourceDocumentId == id)
                .Concat(fallback[id].Where(row => string.IsNullOrWhiteSpace(row.SourceInstancePath)
                    || !string.Equals(key, LegacyPath(row.SourceInstancePath.Trim()), StringComparison.OrdinalIgnoreCase)));
        }

        public IEnumerable<BomItem> For(DocumentReferenceNode node) => For(node.DocumentId, node.InstancePath);
        public IEnumerable<BomItem> For(BomItem row) => For(row.SourceDocumentId, row.SourceInstancePath);
    }

    private static string LegacyPath(string path)
    {
        if (!path.StartsWith("roots/", StringComparison.OrdinalIgnoreCase)) return path;
        var boundary = path.IndexOf('/', 6);
        return boundary < 0 ? path : path[(boundary + 1)..];
    }

    private static bool IsBlockedAssemblyRow(BomItem row) =>
        row.ReconciliationStatus is InsideWholeAssembly or PendingAssemblyClassification;

    // 图档来源和人工汇总分开。仅按同类同单位的实际可下单来源核对人工数，不能按父件扣除同号外部用量。
    private static string QuantityGroup(BomItem row)
    {
        var key = $"{row.Kind}|{BomReleaseAggregation.MaterialKey(row)}";
        return !string.IsNullOrWhiteSpace(row.DrawingNumber)
            ? key : $"{key}|{row.SourceDocumentId:N}|{row.SourceConfiguration?.Trim()}";
    }

    private static bool IsQuantitySource(BomItem row) => row.Kind is BomKind.Standard or BomKind.NonStandard
        && row.HistoricalOrigin is null && row.SourceDocumentId.HasValue && !row.IsManuallyExcluded && !row.CopiedFromBomItemId.HasValue;

    private static void TrackSourceQuantities(BomItem[] standard, BomItem[] nonStandard,
        IEnumerable<BomItem> generated, IEnumerable<BomItem> existing, string actor, DateTimeOffset now)
    {
        var totals = generated.Where(row => row.Kind is BomKind.Standard or BomKind.NonStandard)
            .GroupBy(QuantityGroup, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(row => row.Quantity), StringComparer.OrdinalIgnoreCase);
        var history = existing.Where(IsQuantitySource).GroupBy(QuantityGroup, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.FirstOrDefault(row => row.SourceQuantityState is not null)?.SourceQuantityState,
                StringComparer.OrdinalIgnoreCase);
        foreach (var rows in new[] { standard, nonStandard })
        {
            var maintained = rows.Where(row => IsQuantitySource(row) && IsSummary(row) && !row.IsPendingRemoval)
                .GroupBy(QuantityGroup, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Sum(row => row.Quantity), StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                if (!IsQuantitySource(row)) continue;
                var key = QuantityGroup(row);
                var expected = totals.GetValueOrDefault(key);
                var old = history.GetValueOrDefault(key);
                decimal? manual = maintained.TryGetValue(key, out var actual) ? actual : null;
                var state = old is not null && old.Current == expected && old.Maintained == manual
                    ? old : new BomSourceQuantityState(old?.Current == expected ? old.Previous : old?.Current, expected, manual);
                rows[i] = row = row with { SourceQuantityState = state };
                if (!IsSummary(row) || row.IsPendingRemoval) continue;
                if (expected == actual || state.Decision == "retain")
                {
                    if (state.Decision == "retain" || row.ReconciliationStatus == AssemblyQuantityMismatch)
                        rows[i] = row with
                        {
                            ReconciliationStatus = state.Decision == "retain" ? "QuantityRetained" : "SourceMatched",
                            ReconciliationNote = state.Decision == "retain" ? $"已保留人工数量 {actual:0.####}，原因：{state.Reason}" : "人工汇总数量与图档有效数量一致。",
                            ReconciliationUpdatedBy = actor,
                            ReconciliationUpdatedAt = now
                        };
                    continue;
                }
                rows[i] = row with
                {
                    ReconciliationStatus = AssemblyQuantityMismatch,
                    ReconciliationNote = $"人工汇总数量 {actual:0.####}，当前图档有效数量 {expected:0.####}，差额 {actual - expected:0.####}。已保留人工数量，请核对整件范围及额外需求。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = now
                };
            }
        }
    }

    private static DocumentReferenceNode[] ChangedAssemblies(CadReferenceSnapshot snapshot,
        IReadOnlyDictionary<Guid, BomItem> originals, IEnumerable<BomItem> updates)
    {
        var changed = updates.Where(row => row.SourceDocumentId.HasValue && originals[row.Id].Kind != row.Kind).ToArray();
        if (changed.Length == 0) return [];
        var sources = new MechanicalSourceIndex(changed);
        return ProjectReferenceForest.Roots(snapshot).SelectMany(FlattenOpenNodes)
            .Where(node => node.Kind == DocumentKind.Assembly && node.DocumentId.HasValue
                && SourceRow(node, sources.For(node)) is not null).ToArray();
    }

    // 手工改变装配体分类时，父行和受影响的子行必须一起切换。取最新工作行并沿用存档对账的并发保护。
    private async Task<bool> TryApplyAssemblyClassificationAsync(Guid projectId, CadReferenceSnapshot? snapshot,
        IReadOnlyDictionary<Guid, BomItem> originals, IEnumerable<BomItem> updates, string actor, UserRole role,
        IReadOnlyList<CadPropertyWriteback> writebacks, IReadOnlyList<AuditEntry> audits, CancellationToken ct,
        DocumentReferenceNode[]? assemblies = null)
    {
        var changes = updates.ToDictionary(item => item.Id);
        snapshot ??= await repository.GetLatestReferenceSnapshotAsync(projectId, ct);
        if (snapshot is null) return false;
        assemblies ??= ChangedAssemblies(snapshot, originals, changes.Values);
        if (assemblies.Length == 0) return false;
        if (snapshot.Root.HasPendingStructureIndex)
            throw new PdmRuleException("当前装配结构仍待补全，暂不能改变装配体分类。请补全后再核对下级用量。");
        if (changes.Values.Any(row => row.Kind == BomKind.Electrical || originals[row.Id].Kind == BomKind.Electrical))
            throw new PdmRuleException("请将装配体分类调整与电气件维护分开提交。");

        var baseline = await repository.ReadArchiveBomSourceAsync(projectId, ct);
        var before = baseline.Items.ToDictionary(row => row.Id);
        if (changes.Keys.Any(id => !before.TryGetValue(id, out var current)
            || current.Kind != originals[id].Kind || current.SourceInstancePath != originals[id].SourceInstancePath
            || current.SourceDocumentId != originals[id].SourceDocumentId || current.Revision != originals[id].Revision
            || current.IsManuallyExcluded != originals[id].IsManuallyExcluded || current.Quantity != originals[id].Quantity
            || CadWritableValuesChanged(current, originals[id])))
            throw new PdmConflictException("装配体或工作 BOM 已变化，请刷新后重新确认分类。");
        var next = baseline.Items.Select(item => changes.GetValueOrDefault(item.Id) ?? item).ToArray();
        var rebuilt = await GenerateMechanicalBomFromSnapshotCoreAsync(projectId, snapshot, actor, ct,
            apply: false, preserveManualOverrides: true, batchReadSourceProperties: true, archiveSource: new(next));
        var descendants = assemblies.SelectMany(assembly => assembly.Children).SelectMany(FlattenOpenNodes)
            .Where(node => node.DocumentId.HasValue).ToLookup(node => node.DocumentId);
        bool Affected(BomItem item) => item.SourceDocumentId.HasValue && descendants[item.SourceDocumentId]
            .Any(node => SameBomSource(node.DocumentId, node.Configuration, node.InstancePath, item)
                || IsSummary(item) && string.Equals(node.Configuration, item.SourceConfiguration, StringComparison.OrdinalIgnoreCase));
        var generated = rebuilt.StandardItems.Concat(rebuilt.NonStandardItems).Concat(rebuilt.UnclassifiedItems)
            .Concat(rebuilt.VirtualItems).Concat(rebuilt.ComponentDrawingItems).Where(Affected).ToArray();
        if (generated.Any(item => !before.ContainsKey(item.Id)))
            await RequireBomEditPermissionAsync(projectId, actor, role, BomKind.Standard, ct, "create");
        var rows = next.Where(item => !Affected(item)).Concat(generated).ToLookup(row => row.Kind);
        BomItem[] Items(BomKind kind) => rows[kind].OrderBy(row => row.DrawingNumber, StringComparer.OrdinalIgnoreCase)
            .Select((item, i) => item with { Sequence = i + 1 }).ToArray();
        var standard = Items(BomKind.Standard);
        var nonStandard = Items(BomKind.NonStandard);
        static ArchiveBomDraft Draft(BomKind kind, BomItem[] items) => new(kind, items.Where(IsPublishableBomItem).ToArray(),
            items.Any(item => !item.IsPendingRemoval && !item.IsManuallyExcluded));
        // 整个分支必须原子切换，不能让新分类与锁定的下级数量同时生效。
        BomReleaseLock.EnsureUnchanged(await repository.ListActiveBomLocksAsync(projectId, ct), baseline.Items,
            rows.SelectMany(group => group));
        var archive = new ArchiveBomWrite(snapshot.SnapshotId, baseline, actor,
            [Draft(BomKind.Standard, standard), Draft(BomKind.NonStandard, nonStandard)]);
        await repository.ApplyBomBatchAsync(projectId, standard, nonStandard, Items(BomKind.Unclassified), [],
            Items(BomKind.Virtual), Items(BomKind.ComponentDrawing), writebacks, audits, ct, archive: archive);
        return true;
    }
}
