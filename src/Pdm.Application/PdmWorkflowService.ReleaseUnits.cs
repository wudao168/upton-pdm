using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    private static bool SkipMechanicalSource(DocumentReferenceNode node) =>
        node.Role == ReferenceRole.ExternalFileDependency || node.IsSuppressed
        || node.Status is ReferenceNodeStatus.Suppressed or ReferenceNodeStatus.Missing
        || node.Kind == DocumentKind.Drawing;

    private static BomSourceVersionProperties? BomSourceVersion(
        DocumentReferenceNode node, IEnumerable<BomSourceVersionProperties> history, bool partialStructure)
    {
        var pinned = node.Revision is null ? null
            : history.FirstOrDefault(version => version.Revision.Display == node.Revision.Value.Display);
        // 旧的完整结构可能早于第一个正式版本。未补全的索引不得用其他版本猜测来源。
        return pinned ?? (partialStructure ? null : history.FirstOrDefault());
    }

    private static BomKind? MechanicalSourceKind(DocumentReferenceNode node, string? classification) =>
        node.Status == ReferenceNodeStatus.Virtual || string.Equals(classification, "虚拟件", StringComparison.OrdinalIgnoreCase)
            ? BomKind.Virtual
            : string.Equals(classification, "标准件", StringComparison.OrdinalIgnoreCase) ? BomKind.Standard
            : string.Equals(classification, "部件图", StringComparison.OrdinalIgnoreCase) ? BomKind.ComponentDrawing
            : string.Equals(classification, "非标件", StringComparison.OrdinalIgnoreCase) ? BomKind.NonStandard
            : null;

    private async Task<ILookup<Guid, BomSourceVersionProperties>> ReadMechanicalSourcePropertiesAsync(
        CadReferenceSnapshot snapshot, IReadOnlyDictionary<Guid, PdmDocument> documents, CancellationToken ct)
    {
        var ids = FlattenOpenNodes(snapshot.Root)
            .Where(node => node.DocumentId.HasValue && documents.ContainsKey(node.DocumentId.Value)
                && node.Kind != DocumentKind.Drawing && node.Role != ReferenceRole.ExternalFileDependency)
            .Select(node => node.DocumentId!.Value).Distinct().ToArray();
        return (await repository.ListBomSourceVersionPropertiesAsync(ids, ct)).ToLookup(version => version.DocumentId);
    }

    // 手工项只按料号查重。即使单位待核实也要识别同号来源，不构造或写入任何候选 BOM 行。
    private async Task<HashSet<string>> ReadDuplicateSourceCodesAsync(CadReferenceSnapshot snapshot,
        PdmSystemSettings settings, IEnumerable<BomItem> existing, CancellationToken ct)
    {
        var documents = (await repository.ListDocumentsAsync(snapshot.ProjectId, ct)).ToDictionary(doc => doc.Id);
        var versions = await ReadMechanicalSourcePropertiesAsync(snapshot, documents, ct);
        var partial = snapshot.Root.HasPendingStructureIndex;
        var previous = existing.Where(row => row.SourceDocumentId.HasValue).ToLookup(row => row.SourceDocumentId!.Value);
        var matched = new HashSet<Guid>();
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var classification = BomPropertyMappingCatalog.SolidWorksProperty(settings, "kind", "物料分类");

        void Visit(DocumentReferenceNode node, bool root)
        {
            if (SkipMechanicalSource(node)) return;
            if (!root && node.DocumentId is Guid id && documents.ContainsKey(id))
            {
                var version = BomSourceVersion(node, versions[id], partial);
                var properties = version?.PropertySnapshot;
                var kind = MechanicalSourceKind(node, PropertyValue(properties, node.Configuration, classification));
                if (!partial || version is not null)
                {
                    var rows = previous[id];
                    var original = rows.FirstOrDefault(row => !matched.Contains(row.Id)
                        && SameBomSource(id, node.Configuration, node.InstancePath, row));
                    if (!partial && original is not null) matched.Add(original.Id);
                    // 未完成的索引仅可补充新来源，已有实例仍以工作 BOM 为准。
                    var retained = partial && (original is not null || rows.Any(row =>
                        string.Equals(row.SourceConfiguration, node.Configuration, StringComparison.OrdinalIgnoreCase)));
                    if (!retained && kind is not (BomKind.Virtual or BomKind.ComponentDrawing)
                        && PropertyValue(properties, node.Configuration, settings.BomDrawingNumberProperty) is { Length: > 0 } code)
                        codes.Add(code);
                }
                if (node.Kind == DocumentKind.Assembly && kind == BomKind.Standard) return;
            }
            foreach (var child in node.Children) Visit(child, false);
        }

        foreach (var root in ProjectReferenceForest.Roots(snapshot)) Visit(root, root.Kind != DocumentKind.Part);
        codes.UnionWith(BomSourceCodes(existing.Where(row => !matched.Contains(row.Id))));
        return codes;
    }

    // 工作 BOM 在存档后异步核对。只检查本次选中的图档来源，不能凭上次保留的单位发布新版本。
    // 旧式审批另需核对来源身份。已冻结的审批只核对身份，不能用后来属性覆盖冻结值。
    private async Task<HashSet<Guid>> RequireReleaseSourceUnitsAsync(Guid projectId, IEnumerable<BomItem> selected,
        PdmSystemSettings settings, CancellationToken ct, CadReferenceSnapshot? snapshot = null, ReleasePackage? draft = null,
        bool frozenReview = false, Dictionary<Guid, List<string>>? releaseIssues = null)
    {
        var matched = new HashSet<Guid>();
        var identityCheck = frozenReview || draft?.Scope == ReleaseScope.LegacyCombined;
        var sources = selected.Where(item => item.ProjectId == projectId && item.SourceDocumentId.HasValue
                && item.Kind is (BomKind.Standard or BomKind.NonStandard or BomKind.Mechanical) && (frozenReview || IsPublishableBomItem(item)))
            .ToLookup(item => item.SourceDocumentId!.Value);
        if (sources.Count == 0) return matched;
        if (draft is not null)
            snapshot = draft.RootDocumentId is Guid root
                ? await repository.GetProjectReferenceRootAsync(projectId, root, ct)
                : await repository.GetLatestReferenceSnapshotAsync(projectId, ct);
        if (snapshot is null || snapshot.ProjectId != projectId) return matched;

        var nodes = new List<(DocumentReferenceNode Node, BomItem Item, DocumentReferenceNode[] Parents)>();
        var parents = new Stack<DocumentReferenceNode>();
        void Collect(DocumentReferenceNode node, bool root)
        {
            if (SkipMechanicalSource(node)) return;
            if ((!root || node.Kind == DocumentKind.Part) && node.DocumentId is Guid id)
                foreach (var item in sources[id])
                    if (SameBomSource(id, node.Configuration, node.InstancePath, item)
                        || !identityCheck && (item.IsSummaryQuantity || item.Source == "Summary")
                        && string.Equals(item.SourceConfiguration?.Trim() ?? "", node.Configuration?.Trim() ?? "", StringComparison.OrdinalIgnoreCase))
                        nodes.Add((node, item, parents.ToArray()));
            var assembly = identityCheck && !root && node.Kind == DocumentKind.Assembly && node.DocumentId.HasValue;
            if (assembly) parents.Push(node);
            foreach (var child in node.Children) Collect(child, false);
            if (assembly) parents.Pop();
        }

        foreach (var root in ProjectReferenceForest.Roots(snapshot)) Collect(root, true);
        if (nodes.Count == 0) return matched;
        var ids = nodes.Select(source => source.Node.DocumentId!.Value)
            .Concat(nodes.SelectMany(source => source.Parents).Select(node => node.DocumentId!.Value)).Distinct().ToArray();
        var versions = (await repository.ListBomSourceVersionPropertiesAsync(ids, ct)).ToLookup(version => version.DocumentId);
        var partial = snapshot.Root.HasPendingStructureIndex;
        var documents = identityCheck ? (await repository.ListDocumentsAsync(projectId, ct)).Select(doc => doc.Id).ToHashSet() : null;
        var classification = BomPropertyMappingCatalog.SolidWorksProperty(settings, "kind", "物料分类");
        BomSourceVersionProperties? Version(DocumentReferenceNode node) =>
            BomSourceVersion(node, versions[node.DocumentId!.Value], partial);
        BomKind? Kind(DocumentReferenceNode node) =>
            MechanicalSourceKind(node, PropertyValue(Version(node)?.PropertySnapshot, node.Configuration, classification));
        var checkedUnits = new Dictionary<(Guid, string?, string), string?>();
        foreach (var (node, item, ancestors) in nodes)
        {
            var version = Version(node);
            if (documents is not null && documents.Contains(node.DocumentId!.Value) && (!partial || version is not null)
                && Kind(node) is not (BomKind.Virtual or BomKind.ComponentDrawing)
                && !ancestors.Any(parent => Kind(parent) == BomKind.Standard))
                matched.Add(item.Id);
            if (frozenReview) continue;
            var key = (node.DocumentId!.Value, node.Revision?.Display, node.Configuration);
            if (!checkedUnits.TryGetValue(key, out var issue))
            {
                var unit = PropertyValue(version?.PropertySnapshot, node.Configuration, settings.BomUnitProperty);
                if (unit is not null && !U9UnitCatalog.TryNormalizeBomUnit(unit, out _))
                {
                    var configuration = string.IsNullOrWhiteSpace(node.Configuration) ? "默认配置" : node.Configuration;
                    issue = $"来源图档（{version!.Revision.Display}，{configuration}）计量单位待核实";
                }
                checkedUnits.Add(key, issue);
            }
            if (issue is null) continue;
            if (releaseIssues is not null)
            {
                AddFormalReleaseIssue(releaseIssues, item.Id, issue);
                continue;
            }
            throw new PdmRuleException($"物料“{item.DrawingNumber}”的{issue}。"
                + "图档和原有 BOM 已保留。请核对来源单位并更新 BOM 后再发布该项，其他独立物料可另行发布。");
        }
        return matched;
    }
}
