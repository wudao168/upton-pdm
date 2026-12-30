using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class AtomicReleasePackagePublisher : IReleasePackagePublisher
{
    private static readonly HashSet<string> NativeExtensions = new(StringComparer.OrdinalIgnoreCase) { ".SLDPRT", ".SLDASM", ".SLDDRW" };
    private static readonly HashSet<string> RetiredReleaseExtensions = new(StringComparer.OrdinalIgnoreCase) { ".DWG" };
    private readonly TimeProvider timeProvider;
    private readonly IServerPreviewConverter previewConverter;
    private readonly IPdmRepository? repository;
    private readonly IPdfReleaseStampProcessor? pdfReleaseStamp;
    private readonly BomFileService? bomFiles;
    private readonly IProjectFileRepository? projectFiles;
    private readonly IProjectFileStorage? projectFileStorage;

    public AtomicReleasePackagePublisher(TimeProvider timeProvider, IServerPreviewConverter previewConverter,
        IPdmRepository? repository = null, IPdfReleaseStampProcessor? pdfReleaseStamp = null, BomFileService? bomFiles = null,
        IProjectFileRepository? projectFiles = null, IProjectFileStorage? projectFileStorage = null)
    {
        this.timeProvider = timeProvider;
        this.previewConverter = previewConverter;
        this.repository = repository;
        this.pdfReleaseStamp = pdfReleaseStamp;
        this.bomFiles = bomFiles;
        this.projectFiles = projectFiles;
        this.projectFileStorage = projectFileStorage;
    }

    public AtomicReleasePackagePublisher(TimeProvider timeProvider)
        : this(timeProvider, new MissingServerPreviewConverter())
    {
    }

    public Task PrepareAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) =>
        PrepareFilesAsync(package, project, null, cancellationToken);

    private async Task PrepareFilesAsync(ReleasePackage package, Project project, HashSet<string>? purchaseLists, CancellationToken cancellationToken)
    {
        HistoricalReleaseGuard.RequireAllowed(package);
        var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
        var stagingDirectory = StorageLocationPolicy.ResolveUnder(vaultRoot, Path.Combine(".release-staging", package.Number));
        Directory.CreateDirectory(stagingDirectory);
        if (package.Scope == ReleaseScope.ElectricalDrawing)
        {
            await PrepareElectricalDrawingsAsync(package, project, stagingDirectory, cancellationToken);
            return;
        }
        if (bomFiles is not null) await bomFiles.PrepareReleaseFilesAsync(package, stagingDirectory, cancellationToken);
        var standard = package.StandardBomVersionId.HasValue
            ? package.StandardBomSnapshot.ToArray()
            : package.MechanicalBomSnapshot.Where(item => item.Kind == BomKind.Standard).ToArray();
        var nonStandard = package.NonStandardBomVersionId.HasValue
            ? package.NonStandardBomSnapshot.ToArray()
            : package.MechanicalBomSnapshot.Where(item => item.Kind is BomKind.NonStandard or BomKind.Mechanical).ToArray();
        BomItem[] ReleaseQuantities(IEnumerable<BomItem> items) => items
            .Where(item => !item.IsManuallyExcluded && !item.IsReleaseExcluded && !item.IsPendingRemoval)
            .Select(item => item with { Quantity = package.DemandQuantity(item) })
            .ToArray();
        IReadOnlyDictionary<string, decimal> PriorIssued(BomKind kind, IEnumerable<ReleasePackage> history, BomItem[] items) =>
            package.SetSelection?.Configuration is null
                ? BomReleaseAggregation.PriorQuantities(BomReleaseAggregation.PriorLongLeadItems(package, history), items)
                : ReleaseQuantityComparison.Build(package, kind, history)
                    .ToDictionary(line => line.MaterialKey, line => line.PreviousBaselineQuantity + line.EarlyReleasedCredit);
        standard = ReleaseQuantities(standard);
        nonStandard = ReleaseQuantities(nonStandard);
        var electrical = ReleaseQuantities(package.ElectricalBomSnapshot);
        standard = BomDrawingRevision.ForPackage(standard, package, preparingPublication: true).ToArray();
        nonStandard = BomDrawingRevision.ForPackage(nonStandard, package, preparingPublication: true).ToArray();
        electrical = BomDrawingRevision.ForPackage(electrical, package, preparingPublication: true).ToArray();
        var supplementKind=package.Scope switch{ReleaseScope.StandardSupplement=>BomKind.Standard,
            ReleaseScope.NonStandardSupplement=>BomKind.NonStandard,ReleaseScope.ElectricalSupplement=>BomKind.Electrical,_=>(BomKind?)null};
        var supplementHistory=supplementKind.HasValue && repository is not null
            ?await repository.ListReleasePackagesAsync(package.ProjectId,cancellationToken):[];
        var supplementQuantities=supplementKind.HasValue?ReleaseQuantityComparison.Build(package,supplementKind.Value,supplementHistory):[];
        switch (package.Scope)
        {
            case ReleaseScope.PlannedOutsidePurchase:
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "outside-purchase.xlsx"),
                    BomWorkbook.Write(OutsidePurchaseDetails.Rows(package).OrderBy(item => item.Sequence).ToArray()), cancellationToken);
                break;
            case ReleaseScope.StandardLongLead:
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "long-lead-standard-parts-bom.xlsx"), BomWorkbook.Write(standard), cancellationToken);
                break;
            case ReleaseScope.StandardFormal:
                var history = repository is null ? [] : await repository.ListReleasePackagesAsync(package.ProjectId, cancellationToken);
                if (history.Any(previous => previous.Scope == ReleaseScope.StandardLongLead
                    && previous.State is not (ReleasePackageState.Published or ReleasePackageState.Rejected)))
                    throw new PdmRuleException("存在尚未完成的长交期发布，请完成或撤销后再进行正式发布。");
                var prior = PriorIssued(BomKind.Standard, history, standard);
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "standard-parts-bom.xlsx"), BomWorkbook.WriteStandardRelease(standard, prior), cancellationToken);
                break;
            case ReleaseScope.StandardSupplement:
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "standard-parts-bom.xlsx"), BomWorkbook.WriteSupplementRelease(standard,supplementQuantities), cancellationToken);
                break;
            case ReleaseScope.NonStandardLongLead:
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "long-lead-nonstandard-parts-bom.xlsx"), BomWorkbook.Write(nonStandard), cancellationToken);
                break;
            case ReleaseScope.ElectricalLongLead:
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "long-lead-electrical-bom.xlsx"), BomWorkbook.Write(electrical), cancellationToken);
                break;
            case ReleaseScope.NonStandardSupplement:
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "nonstandard-parts-bom.xlsx"), BomWorkbook.WriteSupplementRelease(nonStandard,supplementQuantities), cancellationToken);
                break;
            case ReleaseScope.ElectricalSupplement:
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "electrical-bom.xlsx"), BomWorkbook.WriteSupplementRelease(electrical,supplementQuantities), cancellationToken);
                break;
            case ReleaseScope.ElectricalFormal:
                var electricalHistory = repository is null ? [] : await repository.ListReleasePackagesAsync(package.ProjectId, cancellationToken);
                if (electricalHistory.Any(previous => previous.Scope == ReleaseScope.ElectricalLongLead
                    && previous.State is not (ReleasePackageState.Published or ReleasePackageState.Rejected)))
                    throw new PdmRuleException("存在尚未完成的电气件长交期发布，请完成或撤销后再进行正式发布。");
                var priorElectrical = PriorIssued(BomKind.Electrical, electricalHistory, electrical);
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "electrical-bom.xlsx"), BomWorkbook.WriteStandardRelease(electrical, priorElectrical), cancellationToken);
                break;
            case ReleaseScope.NonStandardWithDrawing:
                var nonStandardHistory = repository is null ? [] : await repository.ListReleasePackagesAsync(package.ProjectId, cancellationToken);
                if (nonStandardHistory.Any(previous => previous.Scope == ReleaseScope.NonStandardLongLead
                    && previous.State is not (ReleasePackageState.Published or ReleasePackageState.Rejected)))
                    throw new PdmRuleException("存在尚未完成的非标件长交期发布，请完成或撤销后再进行正式发布。");
                var priorNonStandard = PriorIssued(BomKind.NonStandard, nonStandardHistory, nonStandard);
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "nonstandard-parts-bom.xlsx"), BomWorkbook.WriteStandardRelease(nonStandard, priorNonStandard), cancellationToken);
                break;
            default:
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "standard-parts-bom.xlsx"), BomWorkbook.Write(standard), cancellationToken);
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "nonstandard-parts-bom.xlsx"), BomWorkbook.Write(nonStandard), cancellationToken);
                await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "electrical-bom.xlsx"), BomWorkbook.Write(electrical), cancellationToken);
                break;
        }
        var main = repository is null ? project : await repository.FindProjectAsync(project.RootProjectId ?? project.ParentProjectId ?? project.Id, cancellationToken) ?? project;
        var directory = repository is null ? null : await repository.GetOrganizationDirectoryAsync(cancellationToken);
        foreach (var path in Directory.GetFiles(stagingDirectory, "*.xlsx", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(path);
            var title = package.Scope == ReleaseScope.PlannedOutsidePurchase ? "计划外购买清单"
                : fileName.Contains("nonstandard", StringComparison.Ordinal) ? "非标件BOM"
                : fileName.Contains("electrical", StringComparison.Ordinal) ? "电气件BOM" : "标准件BOM";
            var metadata = ProjectWorkbookMetadata.ForProject(project, main, directory, title, "发布包版本", package.Number,
                timeProvider.GetUtcNow().ToOffset(TimeSpan.FromHours(8)), "—", "发布冻结BOM");
            var releaseCount = package.SetSelection?.Configuration is { } configuration
                ? $"{configuration.Name} · V{configuration.Revision} · 本批{package.SetSelection.ReleaseSets}套"
                : package.SetSelection?.DemandQuantities is not null ? "按物料发布" : $"{Math.Max(1, package.WholeSetMultiplier)}套";
            metadata = metadata with { Fields = metadata.Fields.Select(field => field.Key == "整套数量"
                ? new KeyValuePair<string, string>(field.Key, releaseCount) : field).ToArray() };
            if (package.Scope == ReleaseScope.PlannedOutsidePurchase)
                metadata = metadata with { Notes = package.ChangeReason ?? "计划外购买，数量为本次额外需求" };
            if(supplementKind.HasValue) metadata=metadata with{Notes="完整目标基线（含未变更项）；需求净变更＝目标总量－前次基线－首次提前抵扣。负数表示减少需求，不代表已退料。"};
            var content = await File.ReadAllBytesAsync(path, cancellationToken);
            var frozenWorkbook = ProjectWorkbookHeader.Apply(content, metadata);
            await File.WriteAllBytesAsync(path, frozenWorkbook, cancellationToken);
            var pdfName = ReleaseDeliveryFiles.PurchaseListFileName(package.Number, fileName);
            await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, pdfName),
                BomPurchaseListPdf.Write(frozenWorkbook, project, package, title), cancellationToken);
            purchaseLists?.Add(pdfName);
        }
    }

    public Task DiscardDraftAsync(ReleasePackage package, Project project, CancellationToken cancellationToken)
    {
        if (package.State == ReleasePackageState.PublishFailed)
        {
            var releaseRoot = StorageLocationPolicy.Normalize(project.ReleaseLocation);
            var failedDirectory = StorageLocationPolicy.ResolveUnder(releaseRoot, package.Number);
            if (Directory.Exists(failedDirectory))
            {
                var backup = StorageLocationPolicy.ResolveUnder(releaseRoot,
                    Path.Combine(".withdrawn-releases", package.Number + "-" + Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                Directory.Move(failedDirectory, backup);
            }
        }
        var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
        var stagingDirectory = StorageLocationPolicy.ResolveUnder(vaultRoot, Path.Combine(".release-staging", package.Number));
        if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, true);
        return Task.CompletedTask;
    }

    private async Task PrepareElectricalDrawingsAsync(ReleasePackage package, Project project, string directory, CancellationToken ct)
    {
        if (repository is null || projectFiles is null || projectFileStorage is null)
            throw new PdmRuleException("电气图纸文件服务不可用。");
        var root = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
        var folder = await repository.FindProjectFolderByKeyAsync(root, "electrical", ct)
            ?? throw new PdmRuleException("主项目电气图纸目录不存在。");
        var current = (await projectFiles.ListAsync(root, folder.Id, false, ct)).Select(file => file.CurrentVersion)
            .OfType<ProjectFileVersion>().ToDictionary(version => version.Id);
        foreach (var file in package.ElectricalDrawingFiles)
        {
            if (!current.TryGetValue(file.VersionId, out var version) || version.ProjectFileId != file.FileId
                || version.FileName != file.FileName || version.FileLength != file.FileLength || version.Sha256 != file.Sha256)
                throw new PdmConflictException($"电气图纸“{file.FileName}”的版本已变化，请刷新后重新选择。");
            var target = ElectricalDrawingPath(directory, file);
            if (await ReleaseDeliveryFiles.MatchesAsync(target, file.FileLength, file.Sha256, ct)) continue;
            var temporary = target + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var source = await projectFileStorage.OpenReadAsync(version, ct))
                await using (var output = File.Create(temporary))
                    await source.CopyToAsync(output, ct);
                if (!await ReleaseDeliveryFiles.MatchesAsync(temporary, file.FileLength, file.Sha256, ct))
                    throw new PdmConflictException($"电气图纸“{file.FileName}”的读取校验失败，请重新上传。");
                File.Move(temporary, target, true);
            }
            finally { File.Delete(temporary); }
        }
    }

    private static string ElectricalDrawingPath(string directory, ElectricalDrawingReleaseFile file)
    {
        if (file.FileName != Path.GetFileName(file.FileName) || file.FileName.Contains('\r') || file.FileName.Contains('\n')
            || !Path.GetExtension(file.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("电气图纸发布仅接受文件名有效的PDF图纸。");
        return StorageLocationPolicy.ResolveUnder(directory, file.FileName);
    }

    public Task ValidateAsync(ReleasePackage package, Project project, CancellationToken cancellationToken)
    {
        var stagingDirectory = StorageLocationPolicy.ResolveUnder(StorageLocationPolicy.Normalize(project.VaultLocation), Path.Combine(".release-staging", package.Number));
        if (!Directory.Exists(stagingDirectory)) throw new PdmRuleException("发布包暂存目录不存在，请重新准备发布包。");
        ValidateFiles(
            package.Scope,
            Directory.GetFiles(stagingDirectory, "*", SearchOption.AllDirectories),
            [],
            new Dictionary<Guid, DocumentPreviewArtifact>());
        return Task.CompletedTask;
    }

    public async Task<ReleasePublication> PublishAsync(
        ReleasePackage package,
        Project project,
        IReadOnlyList<ReleasePreviewSource> previewSources,
        CancellationToken cancellationToken)
    {
        var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
        var releaseRoot = StorageLocationPolicy.Normalize(project.ReleaseLocation);
        var finalDirectory = StorageLocationPolicy.ResolveUnder(releaseRoot, package.Number);
        if (Directory.Exists(finalDirectory))
        {
            HistoricalReleaseGuard.RequireAllowed(package);
            ReleasePublishingProgress.Set(package.Id, "复核生产资料投放");
            ReleasePreviewService.RequireMaterialCopySources(package, previewSources);
            return await RestorePublicationAsync(package, vaultRoot, finalDirectory, previewSources, cancellationToken);
        }
        var stagingDirectory = StorageLocationPolicy.ResolveUnder(vaultRoot, Path.Combine(".release-staging", package.Number));
        if (package.Scope == ReleaseScope.PlannedOutsidePurchase) Directory.CreateDirectory(stagingDirectory);
        if (!Directory.Exists(stagingDirectory))
        {
            throw new PdmRuleException($"发布暂存目录不存在：{stagingDirectory}");
        }

        if (repository is not null)
            package = await PdfTitleBlockSnapshotBuilder.RestoreMissingLongLeadSnapshotAsync(repository, package, project, cancellationToken);
        var publishedAt = package.PublishedAt ?? timeProvider.GetUtcNow();
        var conversionPackage = package with { PublishedAt = publishedAt };
        var purchaseLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Refresh legacy in-review packages as well; the approved full BOM snapshot is unchanged.
        if (package.Scope != ReleaseScope.ElectricalDrawing)
        {
            ReleasePublishingProgress.Set(package.Id, "生成BOM发布文件");
            await PrepareFilesAsync(package with { State = ReleasePackageState.Publishing }, project, purchaseLists, cancellationToken);
        }
        if (repository is not null && package.PdfTitleBlockSnapshot is { QuantitiesFrozen: false })
        {
            // 长交期发布须先全部完成，数量才能与本次发布BOM一同冻结。
            package = await repository.SaveReleasePdfTitleBlockAsync(package.Id,
                await PdfTitleBlockSnapshotBuilder.FreezeForPublicationAsync(repository, conversionPackage,
                    await repository.ListReleasePackagesAsync(package.ProjectId, cancellationToken), cancellationToken), cancellationToken);
            conversionPackage = package with { PublishedAt = publishedAt };
        }
        ReleasePreviewService.RequireMaterialCopySources(conversionPackage, previewSources);
        var hasCopies = conversionPackage.PdfTitleBlockSnapshot?.Drawings.Values.Any(drawing => drawing.RequiresMaterialFields) == true;

        // 核对审批冻结的工程图，原文件直接作为正式版本和PDF转换来源。
        Dictionary<Guid, FormalDrawingSource> formalDrawings;
        ReleasePublishingProgress.Set(package.Id, "核对冻结图纸并转换 STEP/PDF");
        try
        {
            var workSources = previewSources.Where(source => package.LocksDocuments && !source.AlreadyReleased).ToArray();
            formalDrawings = workSources.Length == 0
                ? new Dictionary<Guid, FormalDrawingSource>()
                : new Dictionary<Guid, FormalDrawingSource>(await previewConverter.FinalizeDrawingsAsync(
                    package, project, workSources, stagingDirectory, cancellationToken));
        }
        catch (Exception exception) when (exception is not PdmConflictException && !cancellationToken.IsCancellationRequested)
        {
            throw new ReleaseConversionPendingException(exception.Message, exception);
        }
        var conversionSources = previewSources.Select(source => formalDrawings.TryGetValue(source.DocumentId, out var formal)
            ? source with { StorageRelativePath = formal.StorageRelativePath, FileLength = formal.FileLength, Sha256 = formal.Sha256, SourceSha256 = formal.Sha256 }
            : source).ToArray();
        string? previewError = null;
        var previews = new Dictionary<Guid, DocumentPreviewArtifact>();
        var copyModels = MaterialCopyDelivery.Selected(conversionPackage).ToLookup(row => row.SourceDocumentId);
        var reuse = repository is null ? null : new ReleasePreviewService(repository, previewConverter, timeProvider, pdfReleaseStamp: pdfReleaseStamp);
        if (reuse is not null)
        foreach (var source in conversionSources)
        {
            try
            {
                var existing = source.AlreadyReleased
                    ? await reuse.ReusePublishedPreviewAsync(conversionPackage, project, source, stagingDirectory, cancellationToken)
                    : source.Kind == DocumentKind.Part && copyModels[source.DocumentId].FirstOrDefault() is { } copy
                        ? await reuse.TryReuseMaterialCopyStepAsync(conversionPackage, project, source, copy, stagingDirectory, cancellationToken)
                        : null;
                if (existing is null) continue;
                var sourcePath = StorageLocationPolicy.ResolveUnder(vaultRoot, existing.StorageRelativePath);
                var targetPath = ReleaseDeliveryFiles.PreviewPath(stagingDirectory, existing);
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                File.Copy(sourcePath, targetPath, true);
                if (!await ReleaseDeliveryFiles.MatchesAsync(targetPath, existing.FileLength, existing.Sha256, cancellationToken)) throw new PdmConflictException("已发布图纸的复制校验失败，未生成新版本。");
                previews[source.DocumentId] = existing;
            }
            catch (Exception exception) when (exception is PdmRuleException or PdmConflictException or IOException)
            {
                if (hasCopies)
                    throw new ReleaseConversionPendingException("物料副本的生产资料核验失败，已停止下发。", exception);
                previewError = string.Join("\n", new[] { previewError, exception is IOException ? "已发布预览文件无法读取，未调用转图，请检查存储。" : exception.Message }.Where(value => !string.IsNullOrEmpty(value)));
            }
        }
        try
        {
            var pendingSources = conversionSources.Where(source => !source.AlreadyReleased && !previews.ContainsKey(source.DocumentId)).ToArray();
            if (pendingSources.Length > 0)
                foreach (var preview in await previewConverter.GenerateAsync(conversionPackage, project, pendingSources, stagingDirectory, cancellationToken)) previews[preview.Key] = preview.Value;
            if (reuse is not null)
                await reuse.AddLinkedPdfsAsync(conversionPackage, project, conversionSources, previews, stagingDirectory, cancellationToken);
        }
        catch (PreviewServerUnavailableException exception) when (package.DrawingReview is not null && !cancellationToken.IsCancellationRequested)
        {
            throw new ReleaseConversionPendingException(exception.Message, exception);
        }
        catch (PartialPreviewConversionException exception) when (!cancellationToken.IsCancellationRequested)
        {
            previewError = exception.Message;
            foreach (var preview in exception.Artifacts) previews[preview.Key] = preview.Value;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            previewError = exception.Message;
        }
        if ((package.DrawingReview is not null || hasCopies) && conversionSources.Any(source => source.Kind == DocumentKind.Drawing)
            && (previewError is not null || conversionSources.Where(source => source.Kind == DocumentKind.Drawing).Any(source => !previews.ContainsKey(source.DocumentId))))
            throw new ReleaseConversionPendingException("审批已通过，正式PDF尚未全部生成，BOM与图纸暂未发布。请检查转图服务后重试；已通过的审批记录保留。"
                , new PdmRuleException(previewError ?? "缺少正式PDF。"));
        var activePreviewFiles = previews.Values.Select(preview =>
        {
            var path = ReleaseDeliveryFiles.PreviewPath(stagingDirectory, preview);
            return File.Exists(path) ? path : Path.Combine(stagingDirectory, "previews", Path.GetFileName(preview.StorageRelativePath));
        }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ReleasePublishingProgress.Set(package.Id, "投放生产资料");
        // 只放行本次由冻结工作簿生成的采购清单，防止旧暂存文件或同名图纸混入。
        bool IncludeFile(string path)
        {
            if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
            var relative = Path.GetRelativePath(stagingDirectory, path);
            if (ReleaseDeliveryFiles.IsPurchaseList(relative)) return purchaseLists.Remove(relative);
            return !ReleaseDeliveryFiles.IsPreview(relative) || activePreviewFiles.Contains(path);
        }
        var sourceFiles = package.Scope == ReleaseScope.ElectricalDrawing
            ? package.ElectricalDrawingFiles.Select(file => ElectricalDrawingPath(stagingDirectory, file)).ToArray()
            : Directory.EnumerateFiles(stagingDirectory, "*", SearchOption.AllDirectories).Where(IncludeFile).ToArray();
        if (purchaseLists.Count > 0)
            throw new PdmConflictException("本次冻结的采购清单缺失，已停止发布。请检查暂存目录后重试。");
        ValidateFiles(package.Scope, sourceFiles, previewSources, previews, requirePreviews: previewError is null);

        Directory.CreateDirectory(releaseRoot);
        var temporaryDirectory = StorageLocationPolicy.ResolveUnder(releaseRoot, $".{package.Number}.publishing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            foreach (var sourceFile in sourceFiles)
            {
                var relative = Path.GetRelativePath(stagingDirectory, sourceFile);
                var target = StorageLocationPolicy.ResolveUnder(temporaryDirectory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(sourceFile, target, false);
            }

            var manifest = new
            {
                package.Id,
                package.Number,
                package.ProjectId,
                package.ReferenceSnapshotId,
                package.Scope,
                package.WorkflowCode,
                package.WorkflowVersion,
                package.WholeSetMultiplier,
                package.SetSelection,
                package.CreatesManufacturingBaseline,
                package.LocksDocuments,
                package.SelectedBomItemIds,
                package.ConfirmedRemovedBomItemIds,
                package.VersionBindings,
                package.ElectricalDrawingFiles,
                package.ChangeNumber,
                package.ChangeReason,
                package.EffectiveSerialFrom,
                package.EffectiveSerialTo,
                package.StandardBomVersionId,
                package.NonStandardBomVersionId,
                package.ElectricalBomVersionId,
                package.StandardBomRevision,
                package.NonStandardBomRevision,
                package.MechanicalBomRevision,
                package.ElectricalBomRevision,
                Previews = previews,
                FormalDrawings = formalDrawings,
                PreviewError = previewError,
                PublishedAt = publishedAt,
                Files = sourceFiles.Select(path => Path.GetRelativePath(stagingDirectory, path).Replace('\\', '/')).OrderBy(path => path).ToArray()
            };
            await File.WriteAllTextAsync(Path.Combine(temporaryDirectory, "manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(temporaryDirectory, "approval.json"), JsonSerializer.Serialize(package.ApprovalTasks, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), cancellationToken);

            var checksums = new List<string>();
            var requiredPdfs = VerifyMaterialCopyPdfs(conversionPackage, temporaryDirectory, previewSources, previews);
            var drawingFiles = package.ElectricalDrawingFiles.ToDictionary(file => file.FileName, StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.GetFiles(temporaryDirectory, "*", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                await using var input = File.OpenRead(file);
                var sha256 = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
                if (requiredPdfs.Remove(file, out var pdf) && (input.Length != pdf.FileLength
                    || !string.Equals(sha256, pdf.Sha256, StringComparison.OrdinalIgnoreCase)))
                    throw new PdmConflictException("物料副本的生产PDF与交付文件不一致，已停止下发。");
                if (drawingFiles.TryGetValue(Path.GetFileName(file), out var frozen)
                    && (input.Length != frozen.FileLength || !string.Equals(sha256, frozen.Sha256, StringComparison.OrdinalIgnoreCase)))
                    throw new PdmConflictException($"电气图纸“{frozen.FileName}”与审批冻结版本不一致。");
                checksums.Add($"{sha256}  {Path.GetRelativePath(temporaryDirectory, file).Replace('\\', '/')}");
            }

            if (requiredPdfs.Count != 0) throw new PdmConflictException("生产目录缺少物料副本的PDF，已停止下发。");
            await File.WriteAllLinesAsync(Path.Combine(temporaryDirectory, "checksums.sha256"), checksums, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(temporaryDirectory, finalDirectory);
            return new ReleasePublication(finalDirectory, previews, previewError, formalDrawings) { PublishedAt = publishedAt };
        }
        catch
        {
            if (Directory.Exists(temporaryDirectory))
            {
                Directory.Delete(temporaryDirectory, true);
            }

            throw;
        }
    }

    // 含独立料号的包必须整批核对实际生产目录。不能用旧包原图、缺图清单或同名文件恢复成功状态。
    private Dictionary<string, DocumentPreviewArtifact> VerifyMaterialCopyPdfs(ReleasePackage package, string directory,
        IReadOnlyList<ReleasePreviewSource> sources, IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews)
    {
        var files = new Dictionary<string, DocumentPreviewArtifact>(StringComparer.OrdinalIgnoreCase);
        if (package.PdfTitleBlockSnapshot?.Drawings.Values.Any(drawing => drawing.RequiresMaterialFields) != true) return files;
        foreach (var source in sources.Where(item => item.Kind == DocumentKind.Drawing))
        foreach (var key in MaterialCopyDelivery.DeliveryIds(package, source.DocumentId))
        {
            var projected = MaterialCopyDelivery.ForDelivery(package, key);
            if (!previews.TryGetValue(key, out var preview) || preview.Format != DocumentPreviewFormat.Pdf)
                throw new PdmConflictException($"物料副本发布包缺少图纸{source.DrawingNumber}的PDF，已停止下发。");
            var target = ReleaseDeliveryFiles.PreviewPath(directory, preview);
            var frozen = package.PdfTitleBlockSnapshot.Drawings.GetValueOrDefault(key);
            if (!File.Exists(target) || !files.TryAdd(target, preview)
                || (frozen?.StrictMaterialCopy == true
                    ? !ReleasePreviewService.IsCurrentMaterialCopy(projected, source.DocumentId, preview, target, pdfReleaseStamp)
                    : pdfReleaseStamp?.IsCurrent(target, projected, frozen?.SourceVersionId ?? source.SourceVersionId) != true))
                throw new PdmConflictException($"图纸{source.DrawingNumber}的生产PDF与本次冻结快照不一致，已停止下发。");
        }
        return files;
    }

    private async Task<ReleasePublication> RestorePublicationAsync(ReleasePackage package, string vaultRoot, string directory,
        IReadOnlyList<ReleasePreviewSource> sources, CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(directory, "manifest.json");
        if (!File.Exists(manifestPath)) throw new PdmConflictException("生产目录已存在，但缺少发布包清单，不能安全恢复发布。");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, cancellationToken));
        var manifest = document.RootElement;
        if (!manifest.TryGetProperty("id", out var id) || !id.TryGetGuid(out var savedId) || savedId != package.Id
            || !manifest.TryGetProperty("projectId", out var projectId) || projectId.GetGuid() != package.ProjectId)
            throw new PdmConflictException("生产目录已存在同名但身份不同的发布包。");
        await ReleaseDeliveryFiles.VerifyChecksumsAsync(directory, cancellationToken);
        if (package.Scope == ReleaseScope.ElectricalDrawing
            && (!manifest.TryGetProperty("electricalDrawingFiles", out var frozen)
                || !(frozen.Deserialize<ElectricalDrawingReleaseFile[]>(ReleaseDeliveryFiles.JsonOptions) ?? [])
                    .SequenceEqual(package.ElectricalDrawingFiles)))
            throw new PdmConflictException("生产目录的图纸清单与审批快照不一致。");
        var previews = manifest.TryGetProperty("previews", out var previewNode)
            ? previewNode.Deserialize<Dictionary<Guid, DocumentPreviewArtifact>>(ReleaseDeliveryFiles.JsonOptions) ?? [] : [];
        var formal = manifest.TryGetProperty("formalDrawings", out var formalNode)
            ? formalNode.Deserialize<Dictionary<Guid, FormalDrawingSource>>(ReleaseDeliveryFiles.JsonOptions) ?? [] : [];
        var requiredPdfs = VerifyMaterialCopyPdfs(package, directory, sources, previews);
        if (requiredPdfs.Count > 0)
        {
            if (!manifest.TryGetProperty("files", out var listed))
                throw new PdmConflictException("物料副本发布包缺少文件清单，已停止恢复发布。");
            var pdfs = listed.EnumerateArray().Select(entry => entry.GetString()!)
                .Where(file => ReleaseDeliveryFiles.IsPreview(file) && Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                .Select(file => StorageLocationPolicy.ResolveUnder(directory, file)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!pdfs.SetEquals(requiredPdfs.Keys))
                throw new PdmConflictException("物料副本发布包的生产PDF清单与冻结图纸不一致，已停止恢复发布。");
        }
        foreach (var source in sources)
        {
            // 兼容升级前生成的清单：只复用经过指纹核对的正式版本和正式源图旁清单。
            if (repository is not null && !previews.ContainsKey(source.DocumentId))
            {
                var released = (await repository.ListDocumentVersionsAsync(source.DocumentId, cancellationToken))
                    .FirstOrDefault(version => (version.ReleasePackageId == package.Id || source.AlreadyReleased && version.Id == source.SourceVersionId) && version.Preview is not null);
                if (released is not null)
                {
                    var delivery = PdfTitleBlockSnapshotBuilder.DeliveryVersion(package, released);
                    if (delivery.Preview is not null) previews[source.DocumentId] = delivery.Preview;
                }
            }
            if (package.LocksDocuments && source.Kind == DocumentKind.Drawing && !source.AlreadyReleased && !formal.ContainsKey(source.DocumentId))
            {
                var formalManifest = StorageLocationPolicy.ResolveUnder(vaultRoot, Path.Combine(".release-formal", package.Id.ToString("N"), $"{source.DocumentId:N}.slddrw.json"));
                if (!File.Exists(formalManifest)) throw new PdmConflictException($"工程图{source.DrawingNumber}缺少正式源图清单，不能安全恢复发布。");
                using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(formalManifest, cancellationToken));
                formal[source.DocumentId] = saved.RootElement.GetProperty("formal").Deserialize<FormalDrawingSource>(ReleaseDeliveryFiles.JsonOptions)
                    ?? throw new PdmConflictException("正式源图清单无效，不能安全恢复发布。");
            }
            if (formal.TryGetValue(source.DocumentId, out var drawing)
                && !await ReleaseDeliveryFiles.MatchesAsync(StorageLocationPolicy.ResolveUnder(vaultRoot, drawing.StorageRelativePath), drawing.FileLength, drawing.Sha256, cancellationToken))
                throw new PdmConflictException($"工程图{source.DrawingNumber}的正式源文件缺失或校验失败，已停止恢复发布。");
            foreach (var key in MaterialCopyDelivery.DeliveryIds(package, source.DocumentId))
            {
                if (!previews.TryGetValue(key, out var preview)) continue;
                var target = ReleaseDeliveryFiles.PreviewPath(directory, preview);
                if (!File.Exists(target)) target = Path.Combine(directory, "previews", Path.GetFileName(preview.StorageRelativePath));
                if (!await ReleaseDeliveryFiles.MatchesAsync(StorageLocationPolicy.ResolveUnder(vaultRoot, preview.StorageRelativePath), preview.FileLength, preview.Sha256, cancellationToken)
                    || !await ReleaseDeliveryFiles.MatchesAsync(target, preview.FileLength, preview.Sha256, cancellationToken))
                    throw new PdmConflictException($"图档{source.DrawingNumber}的预览与生产目录不一致，已停止恢复发布。");
            }
        }
        var error = sources.Any(source => !previews.ContainsKey(source.DocumentId)) ? "发布资料尚未齐套，等待后台补齐预览。" : null;
        if (package.DrawingReview is not null && sources.Any(source => source.Kind == DocumentKind.Drawing && !previews.ContainsKey(source.DocumentId)))
            throw new PdmConflictException("发布目录缺少已审批工程图的PDF，请核对发布文件后重试。");
        return new ReleasePublication(directory, previews, error, formal)
        {
            PublishedAt = manifest.TryGetProperty("publishedAt", out var publishedAt) && publishedAt.TryGetDateTimeOffset(out var value) ? value : null
        };
    }

    private static void RequireFile(IEnumerable<string> files, Func<string, bool> predicate, string description)
    {
        if (!files.Any(predicate))
        {
            throw new PdmRuleException($"发布暂存目录缺少{description}。 ");
        }
    }

    private static void ValidateFiles(
        ReleaseScope scope,
        IReadOnlyList<string> sourceFiles,
        IReadOnlyList<ReleasePreviewSource> previewSources,
        IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews,
        bool requirePreviews = true)
    {
        if (scope == ReleaseScope.ElectricalDrawing && sourceFiles.Count == 0)
            throw new PdmRuleException("电气图纸发布至少需要一份冻结的图纸。");
        if (sourceFiles.Any(path => NativeExtensions.Contains(Path.GetExtension(path))))
            throw new PdmRuleException("生产发布包不能包含SolidWorks源文件。 ");
        if (sourceFiles.Any(path => RetiredReleaseExtensions.Contains(Path.GetExtension(path))))
            throw new PdmRuleException("新发布包不能包含DWG文件；历史DWG保留在原位置且不会自动删除。");
        foreach (var source in previewSources)
        {
            if (!previews.TryGetValue(source.DocumentId, out var preview))
            {
                // 转图失败时允许先发布：预览留待后台转图任务补齐，不阻塞发布流程。
                if (requirePreviews) throw new PdmRuleException($"图档{source.DrawingNumber}缺少服务器生成的发布预览。");
                continue;
            }
            var requiredFormat = source.Kind == DocumentKind.Drawing ? DocumentPreviewFormat.Pdf : DocumentPreviewFormat.Step;
            if (preview.Format != requiredFormat)
                throw new PdmRuleException($"图档{source.DrawingNumber}的服务器预览格式不正确。");
            var requiredExtension = requiredFormat == DocumentPreviewFormat.Pdf ? ".pdf" : ".step";
            RequireFile(sourceFiles, path => string.Equals(Path.GetExtension(path), requiredExtension, StringComparison.OrdinalIgnoreCase)
                && Path.GetFileNameWithoutExtension(path).Contains(source.DocumentId.ToString("N"), StringComparison.OrdinalIgnoreCase),
                $"{source.DrawingNumber}的{requiredExtension.TrimStart('.').ToUpperInvariant()}文件");
        }
        if (scope == ReleaseScope.PlannedOutsidePurchase)
            RequireFile(sourceFiles, path => Path.GetFileName(path) == "outside-purchase.xlsx", "计划外购买清单 XLSX");
        if (scope == ReleaseScope.StandardLongLead)
            RequireFile(sourceFiles, path => string.Equals(Path.GetFileName(path), "long-lead-standard-parts-bom.xlsx", StringComparison.OrdinalIgnoreCase), "长交期标准件BOM XLSX");
        if (scope == ReleaseScope.NonStandardLongLead)
            RequireFile(sourceFiles, path => string.Equals(Path.GetFileName(path), "long-lead-nonstandard-parts-bom.xlsx", StringComparison.OrdinalIgnoreCase), "长交期非标件BOM XLSX");
        if (scope == ReleaseScope.ElectricalLongLead)
            RequireFile(sourceFiles, path => string.Equals(Path.GetFileName(path), "long-lead-electrical-bom.xlsx", StringComparison.OrdinalIgnoreCase), "长交期电气件BOM XLSX");
        if (scope is ReleaseScope.LegacyCombined or ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement)
            RequireFile(sourceFiles, path => string.Equals(Path.GetFileName(path), "standard-parts-bom.xlsx", StringComparison.OrdinalIgnoreCase), "标准件BOM XLSX");
        if (scope is ReleaseScope.LegacyCombined or ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement)
            RequireFile(sourceFiles, path => string.Equals(Path.GetFileName(path), "nonstandard-parts-bom.xlsx", StringComparison.OrdinalIgnoreCase), "非标件BOM XLSX");
        if (scope is ReleaseScope.LegacyCombined or ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement)
            RequireFile(sourceFiles, path => string.Equals(Path.GetFileName(path), "electrical-bom.xlsx", StringComparison.OrdinalIgnoreCase), "电气件BOM XLSX");
    }

    private sealed class MissingServerPreviewConverter : IServerPreviewConverter
    {
        public Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(
            ReleasePackage package,
            Project project,
            IReadOnlyList<ReleasePreviewSource> sources,
            string stagingDirectory,
            CancellationToken cancellationToken) =>
            throw new PdmRuleException("服务器未配置SolidWorks发布转换进程，不能生成STEP/PDF。");
    }
}
