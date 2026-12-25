using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    // 按实例比较最终工作行（包括料品主档补齐），审批中的原行保持原值。
    // 整件和部件图切换必须与其子树一起生效，以免同时计算整件及其内部用量。
    private static (BomItem[] Rows, ArchiveBomReleaseWait? Wait) PreserveReviewRows(
        CadReferenceSnapshot snapshot, MechanicalSourceIndex existingSources,
        IReadOnlyDictionary<Guid, BomItem> existing, BomItem[] proposed,
        IReadOnlyList<BomReleaseLock> active, bool apply)
    {
        var conflicts = new HashSet<Guid>();
        var held = new HashSet<Guid>();
        var packages = new Dictionary<Guid, BomReleaseLock>();
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in proposed)
        {
            var previous = existing.GetValueOrDefault(row.Id);
            foreach (var package in active)
            {
                if (!package.Contains(row) && (previous is null || !package.Contains(previous))) continue;
                held.Add(row.Id);
                if (previous is not null && BomReleaseLock.SameContent(previous, row)) continue;
                conflicts.Add(row.Id);
                packages.TryAdd(package.PackageId, package);
                if (codes.Count < 3 && !string.IsNullOrWhiteSpace(row.DrawingNumber)) codes.Add(row.DrawingNumber);
            }
        }
        if (held.Count == 0) return (proposed, null);

        ArchiveBomReleaseWait? wait = null;
        if (conflicts.Count > 0)
        {
            var changed = ChangedAssemblies(snapshot, existing, proposed.Where(row => existing.ContainsKey(row.Id)));
            if (changed.Length > 0)
            {
                var nextSources = new MechanicalSourceIndex(proposed);
                foreach (var assembly in changed)
                {
                    var branch = new HashSet<Guid>();
                    foreach (var node in FlattenOpenNodes(assembly))
                    {
                        if (SourceRow(node, existingSources.For(node)) is { } old) branch.Add(old.Id);
                        if (SourceRow(node, nextSources.For(node)) is { } next) branch.Add(next.Id);
                    }
                    if (branch.Overlaps(conflicts)) held.UnionWith(branch);
                }
            }
            // 路径变动可能同时产生旧实例待移除与新实例待新增。旧实例仍计量时，
            // 只暂缓从同一图档同一配置新增的实例，其他已匹配的分支仍可更新。
            var moved = proposed.Where(row => conflicts.Contains(row.Id) && row.IsPendingRemoval
                && row.SourceDocumentId.HasValue && existing.TryGetValue(row.Id, out var old) && !old.IsPendingRemoval)
                .Select(row => (row.SourceDocumentId, row.SourceConfiguration?.Trim().ToUpperInvariant())).ToHashSet();
            if (moved.Count > 0)
                foreach (var row in proposed)
                    if (!existing.ContainsKey(row.Id) && moved.Contains((row.SourceDocumentId, row.SourceConfiguration?.Trim().ToUpperInvariant())))
                        held.Add(row.Id);

            var label = codes.Count == 0 ? "" : $"（{string.Join("、", codes)}）";
            var nextStep = apply ? "已保留原值，流程结束后将自动重新对账。" : "预览保留原值，应用后将在流程结束时自动重新对账。";
            wait = new(packages.Keys.ToArray(), $"有 {conflicts.Count} 条物料{label}正在审批或发布，{nextStep}")
                { BlockingPackage = packages.Values.First() };
        }
        var result = proposed.Where(row => !held.Contains(row.Id) || existing.ContainsKey(row.Id))
            .Select(row => held.Contains(row.Id) ? existing[row.Id] : row).ToArray();
        // 原行的序号不能和本轮新增或改类后的行碰撞。为每类保留审批行原序号，再分配其余空位。
        var taken = result.Where(row => held.Contains(row.Id)).GroupBy(row => row.Kind)
            .ToDictionary(group => group.Key, group => group.Select(row => row.Sequence).ToHashSet());
        var nextSequence = new Dictionary<BomKind, int>();
        for (var index = 0; index < result.Length; index++)
        {
            var row = result[index];
            if (held.Contains(row.Id) || !taken.TryGetValue(row.Kind, out var occupied)) continue;
            var sequence = nextSequence.GetValueOrDefault(row.Kind) + 1;
            while (occupied.Contains(sequence)) sequence++;
            nextSequence[row.Kind] = sequence;
            if (row.Sequence != sequence) result[index] = row with { Sequence = sequence };
        }
        return (result, wait);
    }

    private static ArchiveBatchFollowup DeferredReconciliation(Guid projectId, string actor, ArchiveBomReleaseWait wait) =>
        new(new ArchiveBatchReceipt(Guid.NewGuid(), projectId, actor, "", [])
            { FollowupPending = true, BomUpdateError = wait.Message }, [])
            { HandoffsComplete = true, ReconciliationOnly = true, ReleaseWait = wait };
}
