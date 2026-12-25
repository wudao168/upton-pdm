using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record BomClassificationRoot(Guid DocumentId, string FileName, string Classification);
public sealed record BomClassificationIssue(string Status, string Reason, string InstancePath, string FileName,
    string Classification, string? DrawingNumber, decimal? SourceQuantity, decimal? EffectiveQuantity);
public sealed record BomClassificationReport(Guid? SnapshotId, IReadOnlyList<BomClassificationRoot> Roots,
    IReadOnlyList<BomClassificationIssue> Items);

public sealed partial class PdmWorkflowService
{
    private async Task<CadReferenceSnapshot?> ReadMechanicalSourceAsync(Guid projectId, Guid? rootDocumentId,
        string actor, UserRole role, CancellationToken ct)
    {
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, "bom.mechanical.row.view", ct);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, ct))
            throw new UnauthorizedAccessException("当前账号没有该项目的图档查看权限。");
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, ct);
        if (snapshot is null || rootDocumentId is not Guid rootId) return snapshot;
        var selected = ProjectReferenceForest.Roots(snapshot).FirstOrDefault(node => node.DocumentId == rootId)
            ?? throw new PdmNotFoundException("所选装配体不属于当前项目的独立根结构。");
        return snapshot with { Root = selected, RootDocumentId = rootId };
    }

    // This read-only view deliberately follows even stopped paths for traceability.
    // Never pass these diagnostic rows to a working BOM, a release or a purchase order.
    public async Task<BomClassificationReport> CheckMechanicalClassificationAsync(Guid projectId, Guid? rootDocumentId,
        string actor, UserRole role, CancellationToken ct)
    {
        var snapshot = await ReadMechanicalSourceAsync(projectId, rootDocumentId, actor, role, ct);
        if (snapshot is null) return new(null, [], []);
        var settings = await repository.GetSystemSettingsAsync(ct);
        var classificationKey = BomPropertyMappingCatalog.SolidWorksProperty(settings, "kind", "物料分类");
        var documents = (await repository.ListDocumentsAsync(projectId, ct)).ToDictionary(item => item.Id);
        var versions = await ReadMechanicalSourcePropertiesAsync(snapshot, documents, ct);
        var current = (await repository.ReadArchiveBomSourceAsync(projectId, ct)).Items;
        var index = new MechanicalSourceIndex(current);
        var partial = snapshot.Root.HasPendingStructureIndex;
        var roots = new List<BomClassificationRoot>();
        var issues = new List<BomClassificationIssue>();
        var drawingsNeeded = new List<(Guid Id, BomClassificationIssue Row)>();
        var codes = new Dictionary<string, List<(BomClassificationIssue Row, BomKind? Kind, string Unit, string Model, string Brand)>>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var branch = new HashSet<(Guid Id, string Configuration)>();
        var reported = new HashSet<Guid>();

        void Visit(DocumentReferenceNode node, decimal parentQuantity, bool root, string? excluded, string? explanation)
        {
            ct.ThrowIfCancellationRequested();
            if (node.Role == ReferenceRole.ExternalFileDependency || node.Kind is not (DocumentKind.Assembly or DocumentKind.Part)) return;
            var id = node.DocumentId;
            var version = id.HasValue && documents.ContainsKey(id.Value) ? BomSourceVersion(node, versions[id.Value], partial) : null;
            string? Value(string key) => PropertyValue(version?.PropertySnapshot, node.Configuration, key);
            var raw = Value(classificationKey);
            var sourceKind = MechanicalBomRules.Kind(node, raw);
            var rows = index.For(node);
            var kind = id.HasValue ? EffectiveMechanicalKind(node, sourceKind, rows) : sourceKind;
            var label = MechanicalBomRules.Label(kind);
            if (root && id.HasValue) roots.Add(new(id.Value, node.FileName, label));
            var quantity = parentQuantity * Math.Max(1, node.Quantity);
            var partNumber = Value(settings.BomDrawingNumberProperty);
            var item = new BomClassificationIssue("", "", node.InstancePath, node.FileName, label, partNumber, quantity, null);
            void Report(string status, string reason, decimal? effective = null) =>
                issues.Add(item with { Status = status, Reason = reason, EffectiveQuantity = effective });

            if (!string.IsNullOrWhiteSpace(node.InstancePath) && !visited.Add(node.InstancePath))
            {
                Report("重复实例", "同一实例路径被重复读取，请核对装配引用。", 0);
                return;
            }
            var key = (id.GetValueOrDefault(), node.Configuration);
            var assembly = node.Kind == DocumentKind.Assembly && id.HasValue;
            if (assembly && !branch.Add(key))
            {
                Report("循环引用", "同一装配配置重复引用自身，请核对设计树。");
                return;
            }

            if (excluded is null)
            {
                if (node.IsSuppressed || node.Status == ReferenceNodeStatus.Suppressed)
                    (excluded, explanation) = ("压缩排除", $"「{node.FileName}」在当前配置中已压缩。");
                else if (node.IsExcludedFromBom)
                    (excluded, explanation) = ("BOM排除", $"「{node.FileName}」已明确排除出材料明细表。");
                else if (node.BomExclusionPending)
                    (excluded, explanation) = ("状态待核实", $"「{node.FileName}」的材料明细表排除状态未能读取，请核对配置。");
                else if (node.Status == ReferenceNodeStatus.Missing || (version is null && node.Status != ReferenceNodeStatus.Virtual))
                    (excluded, explanation) = ("来源待核实", $"「{node.FileName}」缺少可核实的引用或存档版本，请补全后再核对。");
            }
            if (excluded is not null)
            {
                Report(excluded, explanation!, excluded is "压缩排除" or "BOM排除" or "整件包含" or "虚拟件排除" ? 0 : null);
            }
            else
            {
                var maintained = id.HasValue ? SourceRow(node, rows) : null;
                var manualExclusion = maintained is { IsManuallyExcluded: true } or { IsReleaseExcluded: true };
                if (kind != sourceKind)
                    Report("分类差异", $"图档为「{MechanicalBomRules.Label(sourceKind)}」，工作BOM为「{label}」，请核对人工分类。");
                if (node.StructureIndexPending || node.ReferenceTypeUnverified)
                    Report("结构待补全", "参考结构尚未读取完整，原有可信数量保留。");
                if (kind is null or BomKind.Unclassified)
                {
                    Report("待分类", string.IsNullOrWhiteSpace(raw) ? "未填写有效的物料分类，请核对属性卡。" : $"无法识别物料分类「{raw}」，请改为标准件、非标件、虚拟件或部件图。");
                    (excluded, explanation) = ("上级待分类", $"上级「{node.FileName}」分类未确定，下级暂不计量。");
                }
                else if (kind == BomKind.Virtual)
                {
                    (excluded, explanation) = ("虚拟件排除", $"「{node.FileName}」为虚拟件，本身和全部下级均不单独下单。");
                    Report(excluded, explanation, 0);
                }
                else if (MechanicalBomRules.StopAt(kind))
                {
                    if (manualExclusion) Report("BOM排除", "已在工作BOM中移除或设置为不发布。", 0);
                    else if (id.HasValue)
                    {
                        item = item with { EffectiveQuantity = quantity };
                        if (kind == BomKind.NonStandard) drawingsNeeded.Add((id.Value, item));
                        if (string.IsNullOrWhiteSpace(partNumber))
                        {
                            if (string.IsNullOrWhiteSpace(maintained?.DrawingNumber))
                                Report("料号待补充", kind == BomKind.Standard ? "请核对标准件料号或申请新料号。" : "请按非标件流程准备料号。", quantity);
                        }
                        else
                        {
                            if (!codes.TryGetValue(partNumber, out var sameCode)) codes[partNumber] = sameCode = [];
                            sameCode.Add((item, kind, Value(settings.BomUnitProperty) ?? "个",
                                Value(settings.BomSpecificationProperty) ?? "", Value(settings.BomBrandProperty) ?? ""));
                        }
                        if (Value(settings.BomUnitProperty) is { } unit && !U9UnitCatalog.TryNormalizeBomUnit(unit, out _))
                            Report("单位待核实", $"计量单位「{unit}」无法匹配，请核对后重算。");
                    }
                    (excluded, explanation) = ("整件包含", $"上级「{node.FileName}」作为{label}整件计量，内部件不单独下单。");
                }
                else if (node.Kind == DocumentKind.Part)
                    Report("分类待核实", "零件标为部件图将不产生独立需求，请核对分类。", 0);
            }
            if (id.HasValue)
                foreach (var row in rows.Where(row => row.ReconciliationStatus is "AssemblyQuantityMismatch" or "ManualOverrideMismatch"
                    or "InsideWholeAssembly" or "PendingAssemblyClassification" or "PendingRemoval" or "ManualUnmatched"))
                {
                    if (!SameBomSource(id, node.Configuration, node.InstancePath, row)
                        && !(IsSummary(row) && string.Equals(row.SourceConfiguration?.Trim() ?? "", node.Configuration.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
                    if (!reported.Add(row.Id)) continue;
                    Report(row.ReconciliationStatus == "AssemblyQuantityMismatch" ? "数量差异" : "工作BOM待核对",
                        row.ReconciliationNote ?? "请核对工作BOM与图档来源的差异。");
                }
            if (node.Kind == DocumentKind.Assembly)
                foreach (var child in node.Children) Visit(child, quantity, false, excluded, explanation);
            if (assembly) branch.Remove(key);
        }

        foreach (var root in ProjectReferenceForest.Roots(snapshot)) Visit(root, 1, true, null, null);
        if (rootDocumentId is null)
            foreach (var row in current.Where(row => row.SourceDocumentId.HasValue && !reported.Contains(row.Id)
                && row.ReconciliationStatus is InsideWholeAssembly or PendingAssemblyClassification or AssemblyQuantityMismatch or "PendingRemoval" or "ManualUnmatched"))
            {
                var name = documents.GetValueOrDefault(row.SourceDocumentId!.Value)?.FileName ?? "";
                issues.Add(new(row.ReconciliationStatus == AssemblyQuantityMismatch ? "数量差异" : "工作BOM待核对",
                    row.ReconciliationNote ?? "旧工作BOM行未匹配当前来源，请核对。", row.SourceInstancePath ?? "", name,
                    MechanicalBomRules.Label(row.Kind), row.DrawingNumber, null, row.IsPendingRemoval ? 0 : null));
            }
        foreach (var group in codes.Values.Where(list => list.Count > 1))
        {
            static bool Conflict(IEnumerable<string> values) => values.Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
            if (group.Select(x => x.Kind).Distinct().Count() < 2 && !Conflict(group.Select(x => x.Model))
                && !Conflict(group.Select(x => x.Brand)) && !Conflict(group.Select(x =>
                    U9UnitCatalog.TryNormalizeBomUnit(x.Unit, out var unit) ? unit : x.Unit))) continue;
            foreach (var entry in group)
                issues.Add(entry.Row with { Status = "料号冲突", Reason = "相同料号的分类、单位、型号或品牌不一致，请核对主档与图档。" });
        }
        if (drawingsNeeded.Count > 0)
        {
            var paired = (await DrawingModelPairing.ReadAsync(repository, projectId, ct, documents))
                .Where(pair => pair.ModelDocumentId.HasValue).Select(pair => pair.ModelDocumentId!.Value).ToHashSet();
            foreach (var (id, row) in drawingsNeeded.Where(entry => !paired.Contains(entry.Id)))
                issues.Add(row with { Status = "图纸待核实", Reason = "未找到唯一关联的非标件工程图，请在正式发布前核对。" });
        }
        return new(snapshot.SnapshotId, roots, issues);
    }
}
