using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>增补快照是累计基线，同一张图本次只交付明确选择的物料。</summary>
public static class MaterialCopyDelivery
{
    // 交付键只用于定位同一包内的文件。CAD 版本、审批及访问权限仍按实际图档核对。
    public static Guid VariantId(Guid drawingId, Guid copyId)
    {
        Span<byte> input = stackalloc byte[32];
        drawingId.TryWriteBytes(input);
        copyId.TryWriteBytes(input[16..]);
        return new Guid(System.Security.Cryptography.SHA256.HashData(input).AsSpan(0, 16));
    }

    public static IEnumerable<Guid> DeliveryIds(ReleasePackage package, Guid drawingDocumentId)
    {
        yield return drawingDocumentId;
        if (package.PdfTitleBlockSnapshot is not { } snapshot) yield break;
        foreach (var (key, item) in snapshot.Drawings)
            if (item.DrawingDocumentId == drawingDocumentId) yield return key;
    }

    public static ReleasePackage ForDelivery(ReleasePackage package, Guid deliveryId)
    {
        var snapshot = package.PdfTitleBlockSnapshot;
        if (snapshot is null || !snapshot.Drawings.TryGetValue(deliveryId, out var target)
            || !target.RequiresMaterialFields) return package;
        var documentId = target.DrawingDocumentId ?? deliveryId;
        var primary = snapshot.Drawings.GetValueOrDefault(documentId);
        if (primary is not { RequiresMaterialFields: true, DrawingDocumentId: null } || primary.SourceVersionId != target.SourceVersionId
            || primary.SourceSha256 != target.SourceSha256)
            throw new PdmConflictException("关联生产图的版本不一致，请核对交付记录。");
        var drawings = snapshot.Drawings.Where(x => x.Value.DrawingDocumentId is null).ToDictionary();
        drawings[documentId] = target;
        var artifacts = new Dictionary<Guid, DocumentPreviewArtifact>(package.PdfDeliveryArtifacts);
        if (artifacts.TryGetValue(deliveryId, out var file)) artifacts[documentId] = file;
        else artifacts.Remove(documentId);
        var selected = package.SelectedBomItemIds.ToHashSet();
        foreach (var key in DeliveryIds(package, documentId))
            selected.ExceptWith(snapshot.Drawings[key].SourceBomItemIds);
        selected.UnionWith(target.SourceBomItemIds);
        return package with
        {
            SelectedBomItemIds = selected.ToArray(), PdfDeliveryArtifacts = artifacts,
            PdfTitleBlockSnapshot = snapshot with
            {
                Drawings = drawings, ActiveDeliveryId = deliveryId == documentId ? null : deliveryId,
                ReplacedMaterialCode = primary.LinkedOriginal ? primary.Values.GetValueOrDefault("materialCode") : null
            }
        };
    }

    public static void AttachVariants(ReleasePackage package, IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews,
        IDictionary<Guid, DocumentPreviewArtifact> target)
    {
        if (package.PdfTitleBlockSnapshot is not { } snapshot) return;
        var hashes = new HashSet<(Guid DocumentId, string Sha256)>();
        var verified = new Dictionary<Guid, DocumentPreviewArtifact>();
        foreach (var (key, drawing) in snapshot.Drawings)
        {
            if (drawing.DrawingDocumentId is not Guid doc || !previews.ContainsKey(doc) && !previews.ContainsKey(key)) continue;
            if (!previews.TryGetValue(doc, out var primary) || !previews.TryGetValue(key, out var file)
                || file.Format != DocumentPreviewFormat.Pdf || string.IsNullOrWhiteSpace(file.Sha256)
                || file.Sha256.Equals(primary.Sha256, StringComparison.OrdinalIgnoreCase)
                || !hashes.Add((doc, file.Sha256.ToUpperInvariant()))
                || !string.Equals(file.SourceSha256, drawing.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException("关联生产图不完整或来源不符，未挂接。");
            verified.Add(key, file);
        }
        foreach (var (key, file) in verified) target[key] = file;
    }

    // 保留最初复制来源。关联升版后再单独增补，使用同时交付过该副本的正式图纸和模型。
    public static async Task<ReleasePackage> EffectiveOriginAsync(IPdmRepository repository, ReleasePackage package,
        BomItem copy, ReleasePackage origin, CancellationToken ct, Dictionary<Guid, DocumentVersion>? versionCache = null)
    {
        if (copy.SourceDocumentId is not Guid model || origin.ProjectId != package.ProjectId || origin.State != ReleasePackageState.Published)
            throw new PdmConflictException("无法核实复制件的原始发布包。");
        var bindings = (package.VersionBindings ?? []).Where(b => b.Publish && b.DrawingModelDocumentId == model).ToArray();
        if (bindings.Length == 0 || bindings.Any(b => b.RequiresPromotion)) return origin;
        var versions = new Dictionary<Guid, DocumentVersion>();
        foreach (var b in bindings)
        {
            var version = versionCache?.GetValueOrDefault(b.DocumentId);
            if (version?.Id != b.VersionId)
                version = await repository.FindDocumentVersionAsync(b.DocumentId, b.VersionId, ct);
            if (version is not { Status: DocumentVersionStatus.Released } || version.DocumentId != b.DocumentId
                || version.Id != b.VersionId || version.Sha256 != b.Sha256)
                throw new PdmConflictException("物料副本所选的正式版本与冻结图纸不一致。");
            if (versionCache is not null) versionCache[b.DocumentId] = version;
            versions[b.DocumentId] = version;
        }
        bool Matches(ReleasePackage p)
        {
            // 早期正式包未记录模型键，只接受完全相同的文档和版本，避免回查当前模型。
            var previous = (p.VersionBindings ?? []).Where(b => b.Publish && (b.DrawingModelDocumentId == model
                || !b.DrawingModelDocumentId.HasValue && versions.ContainsKey(b.DocumentId))).ToArray();
            return previous.Length == versions.Count && previous.All(b => versions.TryGetValue(b.DocumentId, out var v)
                && (v.Id == b.VersionId || v.SourceVersionId == b.VersionId));
        }
        if (Matches(origin)) return origin;
        var history = await repository.ListProductionDrawingPackagesAsync(package.ProjectId, ct);
        var linked = history.Where(p => p.Id != package.Id && p.ProjectId == package.ProjectId
            && p.State == ReleasePackageState.Published && p.NonStandardBomSnapshot.Any(r => r.Id == copy.Id
                && r.CopiedFromReleasePackageId == origin.Id && r.SourceDocumentId == model && r.SourceConfiguration == copy.SourceConfiguration)
            && Matches(p)).OrderByDescending(p => p.PublishedAt);
        foreach (var candidate in linked)
        {
            var saved = await repository.FindReleasePackageAsync(candidate.Id, ct);
            if (saved is { State: ReleasePackageState.Published } && saved.ProjectId == package.ProjectId && Matches(saved)
                // 仅副本包的主交付物也是副本，不能拿它作为下一批的正式原图。
                && bindings.All(b => saved.PdfTitleBlockSnapshot?.Drawings.GetValueOrDefault(b.DocumentId)
                        is { LinkedOriginal: true, StrictMaterialCopy: false }
                    && CopyId(saved, VariantId(b.DocumentId, copy.Id)) == copy.Id
                    && saved.PdfDeliveryArtifacts.ContainsKey(b.DocumentId))) return saved;
        }
        throw new PdmConflictException("原件已升版，请同时选择原件和对应副本进行关联发布。需要保留原尺寸时，请先分离设计并分配新图号。");
    }

    public static BomItem[] Selected(ReleasePackage package)
    {
        if (package.Scope is not (ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement or ReleaseScope.NonStandardLongLead)
            || !package.NonStandardBomSnapshot.Any(row => row.CopiedFromBomItemId.HasValue)) return [];
        var selected = package.SelectedBomItemIds.ToHashSet();
        return package.NonStandardBomSnapshot.Where(row => row.CopiedFromBomItemId.HasValue && selected.Contains(row.Id)).ToArray();
    }

    public static BomItem[] ForModel(ReleasePackage package, IEnumerable<BomItem> items)
    {
        var rows = items.ToArray();
        if (!rows.Any(row => row.CopiedFromBomItemId.HasValue)) return rows;
        var selectedIds = package.SelectedBomItemIds.ToHashSet();
        var selected = rows.Where(row => selectedIds.Contains(row.Id)).ToArray();
        if (!selected.Any(row => row.CopiedFromBomItemId.HasValue))
            return rows.Where(row => !row.CopiedFromBomItemId.HasValue).ToArray();
        if (selected.Length == 1) return selected;
        // 有原件时沿用原图交付键。仅增补多个副本时，第一份使用原图键，其余按物料行派生交付键。
        var originals = selected.Where(row => !row.CopiedFromBomItemId.HasValue).ToArray();
        if (originals.Length > 0) return originals;
        var ids = selected.Select(row => row.Id).ToHashSet();
        var primary = package.PdfTitleBlockSnapshot?.Drawings.Values.FirstOrDefault(d =>
            d is { DrawingDocumentId: null, StrictMaterialCopy: true } && ids.Contains(d.SourceBomItemIds.Single()));
        var primaryId = primary?.SourceBomItemIds.Single() ?? package.NonStandardBomSnapshot.First(row => ids.Contains(row.Id)).Id;
        return [selected.Single(row => row.Id == primaryId)];
    }

    public static Guid CopyId(ReleasePackage package, Guid drawingDocumentId) =>
        package.PdfTitleBlockSnapshot?.Drawings.GetValueOrDefault(drawingDocumentId) is { StrictMaterialCopy: true } drawing
            ? drawing.SourceBomItemIds.Single() : Guid.Empty;

    public static void RequireCoverage(ReleasePackage package, PdfTitleBlockSnapshot? snapshot, bool final)
    {
        var copies = Selected(package);
        if (copies.Length == 0) return;
        var selected = package.SelectedBomItemIds.ToHashSet();
        var originals = package.NonStandardBomSnapshot.Where(row => !row.CopiedFromBomItemId.HasValue && selected.Contains(row.Id))
            .ToLookup(row => row.SourceDocumentId, row => row.Id);
        var bindings = (package.VersionBindings ?? []).Where(b => b.Publish).ToLookup(b => b.DrawingModelDocumentId);
        foreach (var copy in copies)
        {
            if (copy.SourceDocumentId is null || !bindings.Contains(copy.SourceDocumentId) || snapshot is null)
                throw new PdmRuleException("复制件缺少绑定的工程图或图签快照，禁止下发。");
            foreach (var binding in bindings[copy.SourceDocumentId])
            {
                var primary = snapshot.Drawings.GetValueOrDefault(binding.DocumentId);
                if (primary is not { RequiresMaterialFields: true, DrawingDocumentId: null }
                    || primary.LinkedOriginal == primary.StrictMaterialCopy
                    || primary.LinkedOriginal != originals.Contains(copy.SourceDocumentId)
                    || primary.LinkedOriginal && !primary.SourceBomItemIds.ToHashSet().SetEquals(originals[copy.SourceDocumentId]))
                    throw new PdmConflictException("生产图与本次选择的原件或复制件不一致，禁止下发。");
                var extra = !primary.SourceBomItemIds.Contains(copy.Id);
                var key = extra ? VariantId(binding.DocumentId, copy.Id) : binding.DocumentId;
                if (!snapshot.Drawings.TryGetValue(key, out var drawing) || !drawing.StrictMaterialCopy
                    || drawing.DrawingDocumentId != (extra ? binding.DocumentId : (Guid?)null)
                    || drawing.SourceSha256 != binding.Sha256
                    || drawing.SourceVersionId != binding.VersionId || !drawing.SourceBomItemIds.SequenceEqual([copy.Id])
                    || final && (!snapshot.QuantitiesFrozen || PdfTitleBlockFields.MaterialCopyRequired.Any(key =>
                        !drawing.Values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                        || drawing.Values["materialCode"] != copy.DrawingNumber
                        || drawing.Values["material"] != copy.Material?.Trim()
                        || drawing.Values["surfaceTreatment"] != copy.SurfaceTreatment?.Trim()
                        || drawing.Values["heatTreatment"] != copy.HeatTreatment?.Trim()
                        || package.NonStandardBomSnapshot.Any(other => other.Id != copy.Id &&
                            string.Equals(other.DrawingNumber, copy.DrawingNumber, StringComparison.OrdinalIgnoreCase))))
                    throw new PdmConflictException("复制件的图纸、独立料号或图签属性未正确冻结，禁止下发。");
            }
        }
    }
}
