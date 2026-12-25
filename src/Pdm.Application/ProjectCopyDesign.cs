using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProjectCopyService
{
    private sealed record CopySource(BomKind Kind, ReleasePackage Package, Guid? FinalizationId);
    private sealed record CopyDesign(List<CopySource> Selections, ReleasePackage[] History, BomItem[] Items,
        ProjectCopyPlannedOutsideRow[] PlannedOutside, string[] Sources, string? Token)
    {
        public bool RequiresConfirmation => Selections.Any(item => item.FinalizationId is null);
    }

    private async Task<CopyDesign> ReadCopyDesignAsync(Guid source, Guid target, ProjectCopyOptions options, string actor,
        List<string> blocking, List<string> warnings, CancellationToken ct)
    {
        if (!options.CopyBom && !options.CopyModels && !options.CopyDrawings)
            return new([], [], [], [], [], null);

        var store = (IBomFinalizationStore)repository;
        var readFinal = store.ReadFinalizationsAsync(source, ct);
        var readPackages = store.ReadCopyHistoryAsync(source, ct);
        await Task.WhenAll(readFinal, readPackages);
        var finalizations = (await readFinal).ToDictionary(entry => entry.Kind);
        var history = (await readPackages).Where(p => p.ProjectId == source && p.State == ReleasePackageState.Published && p.PublishedAt.HasValue)
            .OrderBy(p => p.PublishedAt).ThenBy(p => p.CreatedAt).ThenBy(p => p.Number, StringComparer.Ordinal).ToArray();
        var selections = new List<CopySource>();
        var sources = new List<string>();
        var rows = new List<BomItem>();
        var planned = new List<ProjectCopyPlannedOutsideRow>();
        var excluded = 0;

        foreach (var kind in BomFinalizationService.Kinds)
        {
            var label = BomFinalizationService.KindLabel(kind);
            var selected = finalizations.GetValueOrDefault(kind);
            var index = Array.FindLastIndex(history, p => (selected is null || p.Id == selected.ReleasePackageId)
                && BomFinalizationService.Covers(p, kind));
            if (index < 0)
            {
                if (selected is not null) blocking.Add($"{label}定版记录失效，须重新定版，不能自动改用其他版本。");
                continue;
            }
            var package = history[index];
            selections.Add(new(kind, package, selected?.Id));
            sources.Add($"{label} · {(selected is null ? "未定版，采用最新正式版" : "已定版")} · {package.Number}");
            var frozen = ReleaseQuantityComparison.FrozenItems(package, kind);
            if (BomFinalizationService.SnapshotError(package, kind, frozen) is {} error)
            {
                blocking.Add(error);
                continue;
            }
            var items = frozen.Where(row => row.DeletedAt is null && row.CopiedFromBomItemId is null)
                .Select(row => row.Kind == kind ? row : row with { Kind = kind }).ToArray();
            excluded += frozen.Count(row => row.CopiedFromBomItemId.HasValue);
            // 只核对所选版本及更早的旧式计划外增补。定版后的维修补购不能反向扣减原有设计用量。
            var scope = history[..(index + 1)];
            if (scope.Any(PlannedOutsideReleaseProjection.IsPublishedPlannedOutside))
            {
                var byId = items.ToDictionary(item => item.Id);
                foreach (var evidence in PlannedOutsideReleaseProjection.Build(scope, items))
                {
                    var item = byId[evidence.BomItemId];
                    planned.Add(new(item.Id, kind, item.Sequence, item.DrawingNumber, item.Name, item.Specification,
                        item.SourceConfiguration, item.Unit, item.Quantity, evidence.DesignQuantity,
                        evidence.Releases.OrderByDescending(release => release.PublishedAt).ThenBy(release => release.ReleasePackageId).ToArray()));
                }
            }
            rows.AddRange(items);
        }

        if (selections.Count > 0)
        {
            var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, source, actor, ct);
            if (access is null || selections.Any(s => !access.Allows(BomFinalizationService.ReadPermission(s.Kind))
                || !access.Allows("release.view") && (s.Kind != BomKind.Electrical || !access.Allows(ElectricalReleasePermissions.View))))
                throw new UnauthorizedAccessException("查看复制依据需要源项目的发布记录和对应分类的 BOM 查看权限。");
        }
        if (options.CopyBom && selections.Count < BomFinalizationService.Kinds.Length)
        {
            var missing = BomFinalizationService.Kinds.Where(kind => selections.All(source => source.Kind != kind)).ToArray();
            var pending = await Task.WhenAll(missing.Select(kind => repository.GetBomItemsForUpdateAsync(source, kind, ct)));
            var missingLabels = missing.Where((_, i) => pending[i].Any(item => item.DeletedAt is null))
                .Select(BomFinalizationService.KindLabel).ToArray();
            if (missingLabels.Length > 0)
            {
                var note = $"{string.Join("、", missingLabels)}尚无正式发布版本，工作稿不会复制。";
                if (selections.Count == 0) blocking.Add(note);
                else warnings.Add(note);
            }
        }
        if (options.CopyBom && excluded > 0)
            warnings.Add($"有 {excluded} 项非标复制件绑定源项目的正式图纸，不会跨项目复制。请在目标项目原件发布后按需新增。");
        if (rows.Select(item => item.Id).Distinct().Count() != rows.Count)
            blocking.Add("所选版本包含重复的物料明细标识，请核对分类和定版记录。");
        var token = selections.Count == 0 ? null : Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            source, target, options.CopyBom, options.CopyModels, options.CopyDrawings,
            versions = selections.Select(s => new { s.Kind, s.FinalizationId, s.Package.Id, s.Package.PublishedAt, s.Package.ReferenceSnapshotId })
        })));
        return new(selections, history, options.CopyBom ? rows.ToArray() : [], options.CopyBom ? planned.ToArray() : [], sources.ToArray(), token);
    }

    private sealed record CopyDocuments(PdmDocument[] Selected, Dictionary<Guid, DocumentVersion> Versions,
        IReadOnlyList<DocumentModelDrawingRelation> Relations, HashSet<Guid> Roots);

    private async Task<CopyDocuments> ReadCopyDocumentsAsync(Guid projectId, ProjectCopyOptions options,
        CopyDesign design, List<string> blocking, CancellationToken ct)
    {
        if (!options.CopyDrawings && !options.CopyModels) return new([], [], [], []);
        var documents = await repository.ListDocumentsAsync(projectId, ct);
        if (documents.Count == 0 && design.Selections.Count == 0) return new([], [], [], []);
        var versions = await repository.ListProjectDocumentVersionsAsync(projectId, ct);
        bool Included(PdmDocument doc) => doc.Kind == DocumentKind.Drawing ? options.CopyDrawings : options.CopyModels;
        // 保留无 BOM 发布历史项目的独立图档复制能力。
        if (design.Selections.Count == 0)
        {
            var latest = await repository.GetLatestReferenceSnapshotAsync(projectId, ct);
            var roots = latest is null ? [] : ProjectReferenceForest.Roots(latest)
                .Where(node => node.DocumentId.HasValue).Select(node => node.DocumentId!.Value).ToHashSet();
            return new(documents.Where(Included).ToArray(), versions.GroupBy(v => v.DocumentId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.CreatedAt).First()),
                await repository.ListDocumentRelationsAsync(projectId, ct), roots);
        }
        var docs = documents.ToDictionary(doc => doc.Id);
        var byId = versions.ToDictionary(v => v.Id);
        var byRevision = versions.ToLookup(v => (v.DocumentId, v.Revision));
        var selected = new Dictionary<Guid, DocumentVersion>();
        var rootsById = new HashSet<Guid>();
        var relations = new HashSet<DocumentModelDrawingRelation>();
        var queue = new Queue<DocumentVersion>();
        const string incomplete = "所选发布版本缺少可核对的图档版本，请核对存档或取消勾选相关图档。";
        void Bind(Guid docId, DocumentVersion? version)
        {
            if (docs.TryGetValue(docId, out var doc) && !Included(doc)) return;
            if (doc is null || version is null || version.DocumentId != docId)
            {
                blocking.Add(incomplete);
                return;
            }
            if (!selected.TryAdd(docId, version))
            {
                var known = selected[docId];
                if (known.Id != version.Id && (known.Sha256 != version.Sha256
                    || known.SourceVersionId != version.Id && version.SourceVersionId != known.Id))
                    blocking.Add($"所选版本中的图档「{doc.FileName}」版本不一致，请重新核对定版或取消复制图档。");
                return;
            }
            queue.Enqueue(version);
        }

        void BindNode(DocumentReferenceNode node)
        {
            if (node.DocumentId is not Guid id || node.Revision is not {} revision) return;
            var matches = byRevision[(id, revision)].Take(2).ToArray();
            Bind(id, matches.Length == 1 ? matches[0] : null);
        }

        var snapshots = design.Selections.Where(s => s.Kind != BomKind.Electrical && s.Package.ReferenceSnapshotId.HasValue)
            .Select(s => s.Package.ReferenceSnapshotId!.Value).Distinct().ToArray();
        foreach (var snapshotId in snapshots)
        {
            var snapshot = await repository.FindReferenceSnapshotAsync(snapshotId, ct);
            if (snapshot?.ProjectId != projectId) { blocking.Add(incomplete); continue; }
            foreach (var root in ProjectReferenceForest.Roots(snapshot))
            {
                if (root.DocumentId is Guid rootId) rootsById.Add(rootId);
                foreach (var node in Enumerate(root)) BindNode(node);
            }
        }

        var mechanical = design.Selections.FirstOrDefault(s => s.Kind == BomKind.NonStandard);
        if (mechanical is not null)
        {
            // 变更发布只冻结本次涉及的图纸，其余图纸按相同模型回溯到所选版本之前最近的一次冻结。
            var pending = ReleaseQuantityComparison.FrozenItems(mechanical.Package, mechanical.Kind)
                .Where(row => row.SourceDocumentId.HasValue && row.CopiedFromBomItemId is null)
                .Select(row => row.SourceDocumentId!.Value).ToHashSet();
            foreach (var release in design.History.TakeWhile(p => p.Id != mechanical.Package.Id).Append(mechanical.Package)
                         .Reverse().Where(p => BomFinalizationService.Covers(p, BomKind.NonStandard)))
            {
                var bindings = release.VersionBindings ?? [];
                var modelIds = bindings.Where(b => b.DrawingModelDocumentId is Guid model && pending.Contains(model))
                    .Select(b => b.DrawingModelDocumentId!.Value).ToHashSet();
                foreach (var binding in bindings.Where(b => release.Id == mechanical.Package.Id
                    || modelIds.Contains(b.DocumentId) || b.DrawingModelDocumentId is Guid model && modelIds.Contains(model)))
                {
                    var version = byId.GetValueOrDefault(binding.VersionId);
                    Bind(binding.DocumentId, version?.Sha256 == binding.Sha256 ? version : null);
                    if (binding.DrawingModelDocumentId is Guid modelId) relations.Add(new(modelId, binding.DocumentId));
                }
                pending.ExceptWith(modelIds);
                if (pending.Count == 0) break;
            }
        }
        while (queue.TryDequeue(out var version))
        {
            if (docs[version.DocumentId].Kind == DocumentKind.Drawing)
                foreach (var direct in version.ReferenceSnapshot.Children)
                    if (direct.DocumentId is Guid modelId && modelId != version.DocumentId)
                        relations.Add(new(modelId, version.DocumentId));
            foreach (var child in Enumerate(version.ReferenceSnapshot).Where(node => node.DocumentId != version.DocumentId))
                BindNode(child);
        }
        if (options.CopyModels && design.Items.Any(item => item.SourceDocumentId is Guid id && !selected.ContainsKey(id)
            && !design.PlannedOutside.Any(row => row.SourceBomItemId == item.Id && row.DesignQuantity == 0)))
            blocking.Add(incomplete);
        var results = documents.Where(doc => selected.ContainsKey(doc.Id)).Select(doc =>
        {
            var root = selected[doc.Id].ReferenceSnapshot;
            return root.DocumentId == doc.Id && !string.IsNullOrWhiteSpace(root.FileName)
                ? doc with { FileName = Path.GetFileName(root.FileName) } : doc;
        }).ToArray();
        return new(results, selected, relations.ToArray(), rootsById);
    }
}
