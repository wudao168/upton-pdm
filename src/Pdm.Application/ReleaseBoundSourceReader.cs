using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class ReleaseBoundSourceReader
{
    public static IEnumerable<Guid> ModelDocumentIds(ReleasePackage package, Guid drawingId, DocumentReferenceNode node)
    {
        var model = package.VersionBindings?.SingleOrDefault(binding => binding.DocumentId == drawingId)?.DrawingModelDocumentId;
        return model.HasValue ? [model.Value] : ModelDocumentIds(node);
    }

    public static string DrawingModel(ReleasePackage package, DocumentVersion version, IEnumerable<Guid> modelIds, string fallback)
    {
        var models = modelIds.ToHashSet();
        var names = MaterialCopyDelivery.ForModel(package, ProductionDrawingQuantities.FrozenItems(package)
            .Where(item => item.SourceDocumentId.HasValue && models.Contains(item.SourceDocumentId.Value)))
            .Select(item => item.Specification?.Trim()).Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var model = names.Length == 1 ? names[0] : version.PropertySnapshot
            .FirstOrDefault(item => item.Key.Split('/').Last().Equals("型号", StringComparison.OrdinalIgnoreCase)).Value;
        return string.IsNullOrWhiteSpace(model) ? fallback : model.Trim();
    }

    public static IEnumerable<Guid> ModelDocumentIds(DocumentReferenceNode node)
    {
        if (node.Kind is DocumentKind.Part or DocumentKind.Assembly && node.DocumentId.HasValue)
        {
            yield return node.DocumentId.Value;
            yield break;
        }
        foreach (var child in node.Children) foreach (var id in ModelDocumentIds(child)) yield return id;
    }

    public static string FileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', ':', '\0', '<', '>', '"', '|', '?', '*']) >= 0
            || name.Any(char.IsControl)) throw new PdmRuleException("发布源图档的文件名无效，请核对存档版本的文件信息；系统不会改名或忽略该文件。");
        return name;
    }
    public static async Task<IReadOnlyList<ReleasePreviewSource>> ReadAsync(IPdmRepository repository,
        ReleasePackage package, bool previewsOnly, CancellationToken ct)
    {
        var result = new List<ReleasePreviewSource>();
        var nativeIndexes = await repository.ListNativeReferenceIndexesAsync(package.ProjectId, ct);
        var bomModels = ProductionDrawingQuantities.FrozenItems(package).Where(item => item.SourceDocumentId.HasValue)
            .Select(item => item.SourceDocumentId!.Value).ToHashSet();
        var frozenDelivery = ReleasePreviewPolicy.DeliversFrozenDrawings(package);
        var frozenDrawingIds = frozenDelivery
            ? (package.DrawingReview?.Items ?? []).Select(item => item.DocumentId).ToHashSet() : [];
        foreach (var binding in package.VersionBindings ?? [])
        {
            if (previewsOnly && !binding.Publish && !bomModels.Contains(binding.DocumentId)
                && !frozenDrawingIds.Contains(binding.DocumentId)) continue;
            var document = await repository.FindDocumentAsync(binding.DocumentId, ct)
                ?? throw new PdmRuleException("发布绑定的图档不存在。");
            if (previewsOnly && document.Kind is not (DocumentKind.Part or DocumentKind.Drawing)
                && !(document.Kind == DocumentKind.Assembly && bomModels.Contains(document.Id))) continue;
            var history = await repository.ListDocumentVersionsAsync(binding.DocumentId, ct);
            var original = history.FirstOrDefault(version => version.Id == binding.VersionId);
            if (original is null || original.Sha256 != binding.Sha256)
                throw new PdmConflictException("发布绑定的源版本内容不一致，已停止转图。");
            var deliveryDrawing = frozenDrawingIds.Contains(binding.DocumentId) && document.Kind == DocumentKind.Drawing;
            if (deliveryDrawing && !package.DrawingReview!.Items.Any(item => item.DocumentId == binding.DocumentId
                && item.VersionId == binding.VersionId && string.Equals(item.Sha256, binding.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("发布包冻结转图来源与图纸审核版本不一致。");
            var source = package.State == ReleasePackageState.Published && binding.Publish
                ? history.FirstOrDefault(version => version.ReleasePackageId == package.Id && version.SourceVersionId == binding.VersionId) ?? original
                : original;
            if (package.State == ReleasePackageState.Published && binding.Publish && source.Status != DocumentVersionStatus.Released)
                throw new PdmConflictException("发布图档尚无对应正式版本，不能标记资料齐套。");
            source.PropertySnapshot.TryGetValue("SourceFileSha256", out var originalHash);
            var independent = deliveryDrawing ? null : ArchiveSafety.NativeCopy(nativeIndexes, document.Id, source);
            result.Add(new(document.Id, source.Id, document.DrawingNumber, FileName(string.IsNullOrWhiteSpace(binding.FileName) ? document.FileName : binding.FileName),
                document.Kind, independent?.RelativePath ?? source.StorageRelativePath, independent?.Length ?? source.FileLength, independent?.Sha256 ?? source.Sha256,
                frozenDelivery || source.Status == DocumentVersionStatus.Released || string.IsNullOrWhiteSpace(originalHash) ? source.Sha256 : originalHash,
                deliveryDrawing || source.Status == DocumentVersionStatus.Released ? source.Revision.Display : source.Revision.Release().Display,
                !deliveryDrawing && source.Status == DocumentVersionStatus.Released && source.ReleasePackageId != package.Id
                    && (binding.Publish || source.Preview?.Format == DocumentPreviewFormat.Step)));
        }
        return result;
    }
}
