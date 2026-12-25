using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    private const string PendingAssemblyClassification = "PendingAssemblyClassification";
    private const string InsideWholeAssembly = "InsideWholeAssembly";
    private const string AssemblyQuantityMismatch = "AssemblyQuantityMismatch";

    private static bool IsSummary(BomItem row) => !row.CopiedFromBomItemId.HasValue && (row.IsSummaryQuantity || row.Source == "Summary");

    private static BomItem? SourceRow(DocumentReferenceNode node, IEnumerable<BomItem> rows) =>
        rows.FirstOrDefault(row => SameBomSource(node.DocumentId, node.Configuration, node.InstancePath, row))
        ?? rows.FirstOrDefault(row => IsSummary(row)
            && string.Equals(row.SourceConfiguration?.Trim() ?? "", node.Configuration?.Trim() ?? "", StringComparison.OrdinalIgnoreCase));

    private static bool HasManualKind(BomItem? row) =>
        row is { IsManuallyOverridden: true, IsPendingClassification: false,
            Kind: BomKind.Standard or BomKind.NonStandard or BomKind.Virtual or BomKind.ComponentDrawing };

    private static BomKind? EffectiveMechanicalKind(DocumentReferenceNode node, BomKind? sourceKind,
        IEnumerable<BomItem> rows)
    {
        if (node.Status == ReferenceNodeStatus.Virtual) return BomKind.Virtual;
        var row = SourceRow(node, rows);
        return HasManualKind(row) ? row!.Kind : sourceKind;
    }

    private static BomSourceVersionProperties? BomSourceVersion(
        DocumentReferenceNode node, IEnumerable<BomSourceVersionProperties> history, bool partialStructure)
    {
        var pinned = node.Revision is null ? null
            : history.FirstOrDefault(version => version.Revision.Display == node.Revision.Value.Display);
        // 旧的完整结构可能早于第一个正式版本。未补全的索引不得用其他版本猜测来源。
        return pinned ?? (partialStructure ? null : history.FirstOrDefault());
    }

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
        var previous = new MechanicalSourceIndex(existing);
        var retainedSources = partial ? existing.ToLookup(row => row.SourceDocumentId) : null;
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var classification = BomPropertyMappingCatalog.SolidWorksProperty(settings, "kind", "物料分类");

        void Visit(DocumentReferenceNode node)
        {
            if (MechanicalBomRules.Skip(node) || node.DocumentId is not Guid id || !documents.ContainsKey(id)) return;
            var version = BomSourceVersion(node, versions[id], partial);
            if (partial && version is null) return;
            var properties = version?.PropertySnapshot;
            var kind = MechanicalBomRules.Kind(node, PropertyValue(properties, node.Configuration, classification));
            var rows = previous.For(node);
            var effective = EffectiveMechanicalKind(node, kind, rows);
            // 未完成的索引仅可补充新来源，已有实例仍以工作 BOM 为准。
            var retained = partial && (SourceRow(node, rows) is not null || retainedSources![id].Any(row =>
                string.Equals(row.SourceConfiguration, node.Configuration, StringComparison.OrdinalIgnoreCase)));
            if (!retained && effective is not (BomKind.Virtual or BomKind.ComponentDrawing)
                && PropertyValue(properties, node.Configuration, settings.BomDrawingNumberProperty) is { Length: > 0 } code)
                codes.Add(code);
            if (node.Kind == DocumentKind.Assembly && !MechanicalBomRules.StopAt(effective))
                foreach (var child in node.Children) Visit(child);
        }

        foreach (var root in ProjectReferenceForest.Roots(snapshot)) Visit(root);
        if (partial) codes.UnionWith(BomSourceCodes(existing.Where(row => !row.IsPendingRemoval && !row.IsManuallyExcluded)));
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
            .ToArray();
        if (sources.Length == 0) return matched;
        var sourceIndex = new MechanicalSourceIndex(sources);
        if (draft is not null)
            snapshot = draft.RootDocumentId is Guid root
                ? await repository.GetProjectReferenceRootAsync(projectId, root, ct)
                : await repository.GetLatestReferenceSnapshotAsync(projectId, ct);
        if (snapshot is null || snapshot.ProjectId != projectId) return matched;

        var nodes = new List<(DocumentReferenceNode Node, BomItem Item, DocumentReferenceNode[] Parents)>();
        var parents = new Stack<DocumentReferenceNode>();
        void Collect(DocumentReferenceNode node)
        {
            if (node.Role == ReferenceRole.ExternalFileDependency || node.Kind is not (DocumentKind.Assembly or DocumentKind.Part)) return;
            if (node.DocumentId is Guid id)
                foreach (var item in sourceIndex.For(node))
                    if (SameBomSource(id, node.Configuration, node.InstancePath, item)
                        || IsSummary(item)
                        && string.Equals(item.SourceConfiguration?.Trim() ?? "", node.Configuration?.Trim() ?? "", StringComparison.OrdinalIgnoreCase))
                        nodes.Add((node, item, parents.ToArray()));
            if (node.Kind != DocumentKind.Assembly) return;
            parents.Push(node);
            foreach (var child in node.Children) Collect(child);
            parents.Pop();
        }

        foreach (var root in ProjectReferenceForest.Roots(snapshot)) Collect(root);
        if (nodes.Count == 0) return matched;
        var ids = nodes.Select(source => source.Node.DocumentId!.Value)
            .Concat(nodes.SelectMany(source => source.Parents).Where(node => node.DocumentId.HasValue)
                .Select(node => node.DocumentId!.Value)).Distinct().ToArray();
        var versions = (await repository.ListBomSourceVersionPropertiesAsync(ids, ct)).ToLookup(version => version.DocumentId);
        var maintained = new MechanicalSourceIndex((await repository.ReadArchiveBomSourceAsync(projectId, ct)).Items);
        var partial = snapshot.Root.HasPendingStructureIndex;
        var documents = identityCheck ? (await repository.ListDocumentsAsync(projectId, ct)).Select(doc => doc.Id).ToHashSet() : null;
        var classification = BomPropertyMappingCatalog.SolidWorksProperty(settings, "kind", "物料分类");
        BomSourceVersionProperties? Version(DocumentReferenceNode node) =>
            BomSourceVersion(node, versions[node.DocumentId!.Value], partial);
        var kinds = new Dictionary<DocumentReferenceNode, BomKind?>(ReferenceEqualityComparer.Instance);
        BomKind? Kind(DocumentReferenceNode node)
        {
            if (!kinds.TryGetValue(node, out var kind))
            {
                var value = node.DocumentId.HasValue ? PropertyValue(Version(node)?.PropertySnapshot, node.Configuration, classification) : null;
                kind = EffectiveMechanicalKind(node, MechanicalBomRules.Kind(node, value), maintained.For(node));
                kinds.Add(node, kind);
            }
            return kind;
        }
        var checkedUnits = new Dictionary<(Guid, string?, string), string?>();
        var excluded = new Dictionary<Guid, (BomItem Item, string Reason)>();
        var eligible = new HashSet<Guid>();
        bool Unverified(DocumentReferenceNode node) =>
            MechanicalBomRules.Skip(node) || !node.DocumentId.HasValue || partial && Version(node) is null;
        foreach (var (node, item, ancestors) in nodes)
        {
            var blocked = ancestors.FirstOrDefault(parent => Unverified(parent) || MechanicalBomRules.StopAt(Kind(parent)));
            if (blocked is not null || Unverified(node) || Kind(node) is not (BomKind.Standard or BomKind.NonStandard))
            {
                var reason = Unverified(blocked ?? node)
                    ? "当前实例或其上级已压缩、排除或尚未核实"
                    : blocked is null ? Kind(node) is null ? "来源图档待分类" : "虚拟件或部件图不独立下单"
                    : Kind(blocked) is null ? "上级装配体待分类" : "该实例已包含在上级整件或虚拟件中";
                excluded[item.Id] = (item, reason);
                continue;
            }
            eligible.Add(item.Id);
            var version = Version(node);
            if (documents is not null && documents.Contains(node.DocumentId!.Value) && (!partial || version is not null))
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
        // 汇总维护行可包含同一图档的多个实例。只要仍有有效的外部实例，就不以内部实例阻断整行。
        if (!frozenReview)
            foreach (var (item, reason) in excluded.Values.Where(entry => !eligible.Contains(entry.Item.Id)))
            {
                var issue = $"{reason}，请重新生成并核对 BOM 后再发布。";
                if (releaseIssues is not null) AddFormalReleaseIssue(releaseIssues, item.Id, issue);
                else throw new PdmRuleException($"物料“{item.DrawingNumber}”无法发布。{issue}");
            }
        return matched;
    }
}
