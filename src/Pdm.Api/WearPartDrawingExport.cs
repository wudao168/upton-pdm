using System.IO.Compression;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

internal sealed class WearPartDrawingExport(IPdmRepository repository, PdmWorkflowService workflow,
    ProductionDrawingService drawings, BomFileService bomFiles, IFileStorage storage, ILogger<WearPartDrawingExport> logger)
{
    private const string PdfUnavailable = "PDF 不可用";
    private const string NoDownloadPermission = "无图纸下载权限";
    private const string Included = "已打包";

    public static FileStream TemporaryFile(string root)
    {
        Directory.CreateDirectory(root);
        return new FileStream(Path.Combine(root, $"wear-part-bom-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
    }

    public async Task<IReadOnlyList<BomWorkbookDrawingEntry>> AddAsync(ZipArchive archive, string tempRoot, Project project,
        IReadOnlyList<BomItem> items, IReadOnlyList<ReleasePackage> packages, string actor, UserRole role, CancellationToken ct)
    {
        if (items.Count == 0) return [new("", "", null, null, null, "当前项目没有可导出的易损件")];
        if (!await AuthorizationPolicy.CanAsync(repository, project.Id, actor, ProductionCenterPermissions.DrawingDownload, ct))
            return items.Select(row => Entry(row, HistoricalDetailService.IsUnpublishedRecord(row)
                ? "历史基线，图档不适用" : NoDownloadPermission)).Distinct().ToArray();

        var currentDrawings = items.Any(row => row.Kind is BomKind.NonStandard or BomKind.Mechanical)
            ? await drawings.ListAsync(actor, role, false, project.Id, ct, packages) : [];
        var drawingsByMaterial = currentDrawings.Where(drawing => drawing.IsCurrent)
            .SelectMany(drawing => drawing.BomItems.Select(frozen => (Drawing: drawing, Frozen: frozen)))
            .ToLookup(match => BomReleaseAggregation.MaterialKey(match.Frozen));
        var standardByMaterial = packages.Where(package => package.State == ReleasePackageState.Published
                && package.Scope is ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement or ReleaseScope.StandardLongLead or ReleaseScope.LegacyCombined)
            .OrderByDescending(package => package.PublishedAt ?? package.CreatedAt).ThenByDescending(package => package.Id)
            .SelectMany(package => BomFileService.PublishedStandardItems(package).Select(frozen => (Package: package, Frozen: frozen)))
            .ToLookup(match => BomReleaseAggregation.MaterialKey(match.Frozen));

        var entries = new List<BomWorkbookDrawingEntry>();
        var names = new ProductionArchiveEntries();
        var productionFiles = new Dictionary<(Guid PackageId, Guid DeliveryId), FileResult>();
        var documentAccess = new Dictionary<(Guid DocumentId, Guid VersionId), string?>();
        var standardFiles = new Dictionary<Guid, FileResult>();
        var includedDrawings = new List<ProductionDrawingItem>();
        var includedStandardPackages = new HashSet<Guid>();
        var unbound = new List<BomItem>();
        using var scratch = TemporaryFile(tempRoot);

        foreach (var row in items)
        {
            ct.ThrowIfCancellationRequested();
            var key = BomReleaseAggregation.MaterialKey(row);
            if (row.Kind == BomKind.Standard)
            {
                var (package, frozen) = standardByMaterial[key].FirstOrDefault(match => BomDrawingRevision.SamePublishedSource(row, match.Frozen));
                var references = frozen?.Files?.Where(BomFileService.IsDrawing).ToArray() ?? [];
                if (references.Length == 0)
                {
                    unbound.Add(row);
                    continue;
                }
                foreach (var reference in references)
                {
                    var number = Path.GetFileNameWithoutExtension(reference.FileName);
                    var revision = $"V{reference.VersionNumber}";
                    if (!standardFiles.TryGetValue(reference.Id, out var result))
                    {
                        result = new(null, PdfUnavailable);
                        if (Path.GetExtension(reference.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                        {
                            async Task<Stream> Open(CancellationToken token) =>
                                (await bomFiles.OpenPublishedStandardDrawingAsync(package!, reference, actor, token)).Content;
                            var path = names.Add(Guid.Empty, reference.Id, Guid.Empty, FileStem(row, number, revision), ".pdf")!;
                            result = await CopyPdfAsync(scratch, archive, path, Open, reference.Id, reference.FileLength, ct);
                        }
                        standardFiles.Add(reference.Id, result);
                    }
                    if (result.Path is not null) includedStandardPackages.Add(package!.Id);
                    entries.Add(Entry(row, result.Status, number, revision, result.Path));
                }
                continue;
            }

            var matches = drawingsByMaterial[key].Where(match => MatchesDrawing(row, match.Frozen))
                .Select(match => match.Drawing).DistinctBy(drawing => (drawing.ReleasePackageId, drawing.DeliveryId)).ToArray();
            if (matches.Length == 0)
            {
                unbound.Add(row);
                continue;
            }
            foreach (var drawing in matches)
            {
                var delivery = (drawing.ReleasePackageId, drawing.DeliveryId);
                if (!productionFiles.TryGetValue(delivery, out var result))
                {
                    var accessKey = (drawing.DocumentId, drawing.VersionId);
                    if (!documentAccess.TryGetValue(accessKey, out var reason))
                    {
                        reason = await CheckDocumentAsync(drawing, actor, role, ct);
                        documentAccess.Add(accessKey, reason);
                    }
                    result = new(null, reason ?? PdfUnavailable);
                    if (reason is null && drawing.PdfReady && drawing.DeliveryPdf is { } pdf && IsReleasedPdf(pdf))
                    {
                        var path = names.Add(drawing.ReleasePackageId, drawing.DeliveryId, drawing.VersionId,
                            FileStem(row, drawing.DesignDrawingNumber, drawing.Revision), ".pdf")!;
                        async Task<Stream> Open(CancellationToken token)
                        {
                            await storage.VerifyPreviewFileAsync(project, pdf, token);
                            return await storage.OpenReadAsync(StorageLocationPolicy.ResolveUnder(project.VaultLocation, pdf.StorageRelativePath), token);
                        }
                        result = await CopyPdfAsync(scratch, archive, path, Open, drawing.DeliveryId, pdf.FileLength, ct);
                        if (result.Path is not null) includedDrawings.Add(drawing);
                    }
                    productionFiles.Add(delivery, result);
                }
                entries.Add(result.Status == NoDownloadPermission ? Entry(row, result.Status)
                    : Entry(row, result.Status, drawing.DesignDrawingNumber, drawing.Revision, result.Path));
            }
        }

        entries.AddRange(unbound.Where(HistoricalDetailService.IsUnpublishedRecord)
            .Select(row => Entry(row, "历史基线，图档不适用")));
        unbound.RemoveAll(HistoricalDetailService.IsUnpublishedRecord);
        var sourceIds = unbound.Where(row => row.SourceDocumentId.HasValue).Select(row => row.SourceDocumentId!.Value).Distinct().ToArray();
        var relations = sourceIds.Length == 0 ? [] : await repository.ListWorkspaceDocumentRelationsAsync(project.Id, sourceIds, ct);
        var linkedDocuments = relations.SelectMany(link => new[] { link.DrawingDocumentId, link.ModelDocumentId }).ToHashSet();
        var standardDrawingFlags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in unbound)
        {
            var hasDrawing = row.Files?.Any(BomFileService.IsDrawing) == true
                || row.SourceDocumentId is Guid source && linkedDocuments.Contains(source);
            if (!hasDrawing && row.Kind == BomKind.Standard)
            {
                var code = row.DrawingNumber.Trim();
                if (!standardDrawingFlags.TryGetValue(code, out hasDrawing))
                    standardDrawingFlags[code] = hasDrawing = await bomFiles.HasStandardDrawingAsync(row, ct);
            }
            entries.Add(Entry(row, hasDrawing ? "尚未发布" : "无关联图纸"));
        }

        if (includedDrawings.Count > 0 || includedStandardPackages.Count > 0)
        {
            await drawings.RequireDownloadAsync(project.Id, actor, ct);
            if (includedDrawings.Count > 0)
                await drawings.RecheckDeliveryAsync(includedDrawings, actor, role, project.Id, ct, verifyPdf: true);
            foreach (var documentId in includedDrawings.Select(drawing => drawing.DocumentId).Distinct())
                if (!await repository.HasDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Download, ct))
                    throw new UnauthorizedAccessException("导出期间图纸下载权限已变化，请重新导出。");
            foreach (var packageId in includedStandardPackages)
            {
                var current = await repository.FindReleasePackageAsync(packageId, ct);
                if (current is not { State: ReleasePackageState.Published } || current.ProjectId != project.Id)
                    throw new PdmConflictException("导出期间标准件图纸发布状态已变化，请重新导出。");
            }
        }

        return entries.Distinct().ToArray();
    }

    private async Task<FileResult> CopyPdfAsync(FileStream scratch, ZipArchive archive, string path,
        Func<CancellationToken, Task<Stream>> open, Guid identity, long expectedLength, CancellationToken ct)
    {
        scratch.SetLength(0);
        scratch.Position = 0;
        try
        {
            await using var input = await open(ct);
            // 先完成单个文件的读取，避免损坏或中断的输入在压缩包里留下半个文件。
            await input.CopyToAsync(scratch, ct);
        }
        catch (UnauthorizedAccessException error)
        {
            logger.LogWarning(error, "易损件导出无法读取图纸 {Id}", identity);
            return new(null, PdfUnavailable);
        }
        catch (Exception error) when (error is IOException or PdmNotFoundException or PdmConflictException or PdmRuleException)
        {
            logger.LogWarning(error, "易损件导出跳过不可用图纸 {Id}", identity);
            return new(null, PdfUnavailable);
        }
        if (scratch.Length == 0 || scratch.Length != expectedLength) return new(null, PdfUnavailable);
        scratch.Position = 0;
        await using var target = archive.CreateEntry(path, CompressionLevel.NoCompression).Open();
        await scratch.CopyToAsync(target, ct);
        return new(path, Included);
    }

    private async Task<string?> CheckDocumentAsync(ProductionDrawingItem drawing, string actor, UserRole role, CancellationToken ct)
    {
        try
        {
            await workflow.AuditVersionReadAsync(drawing.DocumentId, drawing.VersionId, actor, role, "document.production.download", ct);
            return null;
        }
        catch (UnauthorizedAccessException) { return NoDownloadPermission; }
        catch (PdmNotFoundException) { return PdfUnavailable; }
    }

    private static bool MatchesDrawing(BomItem row, BomItem frozen) => row.Kind is BomKind.NonStandard or BomKind.Mechanical
        && row.CopiedFromBomItemId.HasValue == frozen.CopiedFromBomItemId.HasValue
        && BomDrawingRevision.SamePublishedSource(row, frozen)
        && (row.SourceDocumentId == frozen.SourceDocumentId || row.SourceDocumentId is null || frozen.SourceDocumentId is null)
        && string.Equals(row.SourceConfiguration?.Trim() ?? "", frozen.SourceConfiguration?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)
        && MaterialService.SameManufacturingProcess(row, frozen);

    private static bool IsReleasedPdf(DocumentPreviewArtifact pdf) => pdf.FileLength > 0
        && Path.GetExtension(pdf.StorageRelativePath).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
        && pdf.StorageRelativePath.Split('/', '\\')[0].ToLowerInvariant() is ".release-previews" or ".versions";

    private static BomWorkbookDrawingEntry Entry(BomItem row, string status, string? number = null, string? revision = null, string? path = null) =>
        new(row.DrawingNumber, row.Name, number, revision, path, status);

    private static string FileStem(BomItem material, string drawingNumber, string revision) => "2D图纸/"
        + PdmEndpointExtensions.SafeArchiveSegment($"{(string.IsNullOrWhiteSpace(material.DrawingNumber) ? "无料号" : material.DrawingNumber)}_{drawingNumber}_{revision}");

    private sealed record FileResult(string? Path, string Status);
}
