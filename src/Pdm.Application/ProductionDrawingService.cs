using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProductionDrawingProject(Guid Id, string Code, string Name)
{
    public string? Division { get; init; }
    public string? ProjectManager { get; init; }
}

public sealed record ProductionDrawingModelFile(
    Guid DocumentId,
    Guid? VersionId,
    string DrawingNumber,
    string Name,
    string Revision,
    bool StepReady);

public sealed record ProductionDrawingItem(
    Guid ProjectId,
    string ProjectCode,
    string ProjectName,
    Guid DocumentId,
    Guid VersionId,
    Guid ReleasePackageId,
    string ReleasePackageNumber,
    string DrawingNumber,
    string Model,
    string Name,
    string Revision,
    DateTimeOffset PublishedAt,
    string Priority,
    DateOnly? RequiredOn,
    bool IsCurrent,
    bool PdfReady,
    bool LegacyUnverified,
    DateTimeOffset? SupersededAt)
{
    // Export and download endpoints retain the full, freshly authorized frozen BOM.
    public object ForTable() => new
    {
        ProjectId, ProjectCode, ProjectName, DocumentId, VersionId, ReleasePackageId, ReleasePackageNumber,
        DrawingNumber, Model, Name, Revision, PublishedAt, Priority, RequiredOn, IsCurrent, PdfReady,
        LegacyUnverified, SupersededAt, BomQuantities, ModelFiles, PublishedBy, QrContent, Division, ProjectManager,
        BomItems = BomItems.Select(item => new
        {
            item.Id, item.Kind, item.Sequence, item.DrawingNumber, item.Name, item.Quantity, item.Unit,
            item.ParentDrawingNumber, item.Specification, item.Revision, item.Remark, item.Brand, item.Material,
            item.SurfaceTreatment, item.HeatTreatment, item.Weight, item.IsWearPart, item.ImpactStage,
            Complete = item.IsComplete, ManualUnmatched = item.IsManualUnmatched,
            PendingRemoval = item.IsPendingRemoval, ReleaseExcluded = item.IsReleaseExcluded
        })
    };

    public IReadOnlyList<BomItem> BomItems { get; init; } = [];
    public IReadOnlyList<ProductionDrawingBomQuantity> BomQuantities { get; init; } = [];
    public IReadOnlyList<ProductionDrawingModelFile> ModelFiles { get; init; } = [];
    public string PublishedBy { get; init; } = string.Empty;
    public string QrContent { get; init; } = string.Empty;
    public string? Division { get; init; }
    public string? ProjectManager { get; init; }
}

/// <summary>按不可变正式版本列出生产图纸；工作版永远不影响当前正式版的选择。</summary>
public sealed class ProductionDrawingService(IPdmRepository repository)
{
    public async Task RequireDownloadAsync(Guid projectId, string actor, CancellationToken ct)
    {
        if (!await AuthorizationPolicy.CanAsync(repository, projectId, actor, ProductionCenterPermissions.DrawingDownload, ct))
            throw new UnauthorizedAccessException("当前账号无权下载该项目的生产图纸资料。");
    }

    public Task<IReadOnlyList<ProductionDrawingItem>> ListIndexAsync(string actor, UserRole role, bool includeHistory, CancellationToken cancellationToken)
        => repository.ListProductionDrawingIndexAsync(actor, role, includeHistory, cancellationToken);

    public async Task<IReadOnlyList<ProductionDrawingItem>> ListAsync(
        string actor, UserRole role, bool includeHistory, Guid? projectId, CancellationToken cancellationToken)
    {
        var projects = await repository.ListProductionDrawingProjectsAsync(actor, role, projectId, cancellationToken);
        var results = new List<ProductionDrawingItem>();
        foreach (var project in projects.Where(item => !projectId.HasValue || item.Id == projectId.Value))
        {
            var allDocuments = (await repository.ListDocumentsAsync(project.Id, cancellationToken))
                .ToDictionary(document => document.Id);
            var documents = allDocuments.Values.Where(document => document.Kind == DocumentKind.Drawing
                    && document.State != DocumentLifecycleState.Obsolete)
                .ToDictionary(document => document.Id);
            if (documents.Count == 0) continue;
            var packageHistory = await repository.ListProductionDrawingPackagesAsync(project.Id, cancellationToken);
            var packages = packageHistory
                .Where(package => package.State == ReleasePackageState.Published
                    && package.Scope is (ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement or ReleaseScope.LegacyCombined))
                .ToDictionary(package => package.Id);
            var relatedModels = (await repository.ListDocumentRelationsAsync(project.Id, cancellationToken))
                .GroupBy(relation => relation.DrawingDocumentId)
                .ToDictionary(group => group.Key, group => group.Select(relation => relation.ModelDocumentId).ToHashSet());
            var frozenBomItems = packages.ToDictionary(entry => entry.Key, entry => ProductionDrawingQuantities.FrozenItems(entry.Value));
            var packageQuantities = packages.ToDictionary(entry => entry.Key, entry => ProductionDrawingQuantities.Build(entry.Value, packageHistory));
            var packageBomItems = packages.ToDictionary(entry => entry.Key, entry => frozenBomItems[entry.Key]
                .Where(item => item.SourceDocumentId.HasValue)
                .GroupBy(item => item.SourceDocumentId!.Value)
                .ToDictionary(group => group.Key, group => group.OrderBy(item => item.Sequence).ToArray()));
            var frozenVersionIds = packages.Values.SelectMany(package => package.VersionBindings ?? [])
                .Where(binding => !binding.Publish && !documents.ContainsKey(binding.DocumentId))
                .Select(binding => binding.VersionId).Distinct().ToArray();
            var allVersions = await repository.ListProductionDrawingVersionsAsync(project.Id, frozenVersionIds, cancellationToken);
            var versionsById = allVersions.ToDictionary(version => version.Id);
            var uses = allVersions
                .Where(version => version.Status == DocumentVersionStatus.Released
                    && version.ReleasePackageId.HasValue
                    && packages.ContainsKey(version.ReleasePackageId.Value))
                .GroupBy(version => (PackageId: version.ReleasePackageId!.Value, version.DocumentId))
                .ToDictionary(group => group.Key, group => group
                    .OrderByDescending(version => version.CreatedAt).ThenByDescending(version => version.Id).First());
            foreach (var package in packages.Values.Where(value => value.VersionBindings is not null))
            foreach (var binding in package.VersionBindings!)
            {
                if (!binding.Publish && documents.ContainsKey(binding.DocumentId)) continue;
                if (!uses.ContainsKey((package.Id, binding.DocumentId)) && versionsById.TryGetValue(binding.VersionId, out var reusable)
                    && reusable.Status == DocumentVersionStatus.Released && reusable.Sha256 == binding.Sha256)
                    uses[(package.Id, binding.DocumentId)] = reusable;
            }
            var modelVersionsByPackage = uses.Where(entry => allDocuments.TryGetValue(entry.Value.DocumentId, out var model)
                && model.Kind is DocumentKind.Assembly or DocumentKind.Part).ToDictionary(entry => entry.Key, entry => entry.Value);
            foreach (var package in packages.Values)
            foreach (var binding in package.VersionBindings?.Where(binding => !binding.Publish) ?? [])
            {
                if (!allDocuments.TryGetValue(binding.DocumentId, out var model)
                    || model.Kind is not (DocumentKind.Part or DocumentKind.Assembly)) continue;
                if (versionsById.TryGetValue(binding.VersionId, out var frozen)
                    && frozen.DocumentId == binding.DocumentId && frozen.Sha256 == binding.Sha256)
                    modelVersionsByPackage[(package.Id, model.Id)] = frozen with
                    { Preview = package.ModelDeliveryArtifacts.GetValueOrDefault(model.Id) };
            }
            var versions = uses.Where(entry => documents.ContainsKey(entry.Value.DocumentId))
                .Select(entry => (Package: packages[entry.Key.PackageId], Version: entry.Value)).GroupBy(entry => entry.Version.DocumentId);
            foreach (var group in versions)
            {
                var ordered = group.OrderByDescending(entry => entry.Version.Revision.BaseRevision)
                    .ThenByDescending(entry => entry.Version.CreatedAt).ThenByDescending(entry => entry.Version.Id)
                    .ThenByDescending(entry => entry.Package.PublishedAt).ToArray();
                var current = ordered[0];
                foreach (var use in includeHistory ? ordered : [current])
                {
                    var version = use.Version;
                    var document = documents[version.DocumentId];
                    var package = use.Package;
                    version = PdfTitleBlockSnapshotBuilder.DeliveryVersion(package, version);
                    package.DrawingDeliveryOverrides.TryGetValue(document.Id, out var delivery);
                    var source = version.SourceVersionId.HasValue
                        && versionsById.TryGetValue(version.SourceVersionId.Value, out var foundSource)
                        && foundSource.DocumentId == document.Id ? foundSource : null;
                    // Direct conversion keeps the approved source path; provenance is
                    // established by the source-version link, not by rewriting CAD files.
                    var legacy = source is null;
                    var pairedModelId = package.VersionBindings?.SingleOrDefault(binding => binding.DocumentId == document.Id)?.DrawingModelDocumentId;
                    // A later change to the live relation must not rewrite an earlier delivery.
                    IEnumerable<Guid> modelIds = pairedModelId is Guid paired ? [paired]
                        : relatedModels.GetValueOrDefault(document.Id) ?? [];
                    var bomItems = modelIds.SelectMany(id => packageBomItems[package.Id].GetValueOrDefault(id, [])).ToArray();
                    if (bomItems.Length == 0)
                        bomItems = frozenBomItems[package.Id]
                            .Where(item => string.Equals(item.DrawingNumber, document.DrawingNumber, StringComparison.OrdinalIgnoreCase))
                            .OrderBy(item => item.Sequence).ToArray();
                    var modelFiles = modelIds
                            .Where(modelId => packageBomItems[package.Id].ContainsKey(modelId)
                                && allDocuments.TryGetValue(modelId, out var modelDocument)
                                && modelDocument.Kind is DocumentKind.Assembly or DocumentKind.Part)
                            .OrderBy(modelId => allDocuments[modelId].DrawingNumber, StringComparer.OrdinalIgnoreCase)
                            .Select(modelId =>
                            {
                                var modelDocument = allDocuments[modelId];
                                modelVersionsByPackage.TryGetValue((package.Id, modelId), out var modelVersion);
                                var stepReady = modelDocument.State != DocumentLifecycleState.Obsolete
                                    && modelVersion?.Preview is { Format: DocumentPreviewFormat.Step } preview
                                    && string.Equals(preview.SourceSha256, modelVersion.Sha256, StringComparison.OrdinalIgnoreCase);
                                return new ProductionDrawingModelFile(modelId, modelVersion?.Id,
                                    modelDocument.DrawingNumber, modelDocument.Name, modelVersion?.Revision.Display ?? "—", stepReady);
                            }).ToArray();
                    var qrSource = source ?? version;
                    var qrModels = ReleaseBoundSourceReader.ModelDocumentIds(package, document.Id, qrSource.ReferenceSnapshot).ToHashSet();
                    if (qrModels.Count == 0 && relatedModels.TryGetValue(document.Id, out var qrRelatedModels)) qrModels.UnionWith(qrRelatedModels);
                    results.Add(new ProductionDrawingItem(
                        project.Id, project.Code, project.Name, document.Id, version.Id, package.Id, package.Number,
                        document.DrawingNumber, Model(version.PropertySnapshot, document), document.Name, version.Revision.Display,
                        package.PublishedAt ?? version.CreatedAt,
                        delivery?.Priority ?? package.DrawingPriority,
                        delivery?.RequiredOn ?? package.DrawingRequiredOn,
                        version.Id == current.Version.Id && package.Id == current.Package.Id,
                        version.Preview?.Format == DocumentPreviewFormat.Pdf
                            && (legacy || string.Equals(version.Preview.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase)),
                        legacy,
                        version.Id == current.Version.Id && package.Id == current.Package.Id ? null : current.Package.PublishedAt ?? current.Version.CreatedAt)
                    {
                        QrContent = PdfReleaseIdentity.Display(ReleaseBoundSourceReader.DrawingModel(package, qrSource, qrModels, document.DrawingNumber), version.Revision.Display, package.Id),
                        BomItems = bomItems,
                        BomQuantities = packageQuantities[package.Id].Where(quantity =>
                            bomItems.Any(item => quantity.SourceBomItemIds.Contains(item.Id))).ToArray(),
                        ModelFiles = modelFiles, PublishedBy = package.ApprovalTasks.OrderByDescending(task => task.StepOrder)
                            .FirstOrDefault(task => task.Decision == ApprovalDecision.Approved)?.DecisionBy ?? version.CreatedBy,
                        Division = project.Division, ProjectManager = project.ProjectManager
                    });
                }
            }
        }
        return results
            .OrderBy(item => item.IsCurrent ? 0 : 1)
            .ThenBy(item => item.Priority == "Urgent" ? 0 : item.Priority == "Priority" ? 1 : 2)
            .ThenBy(item => item.RequiredOn ?? DateOnly.MaxValue)
            .ThenByDescending(item => item.PublishedAt)
            .ToArray();
    }

    /// <summary>生产取用时重新检查当前作废状态，不影响工程历史版本的查阅。</summary>
    public async Task<DocumentVersion> EnsureProductionModelAllowedAsync(Guid packageId, Guid documentId, Guid versionId, CancellationToken ct)
    {
        var package = await repository.FindReleasePackageAsync(packageId, ct)
            ?? throw new PdmNotFoundException("发布包不存在。");
        var binding = package.VersionBindings?.FirstOrDefault(item => item.DocumentId == documentId);
        if (binding is not { Publish: false }) return await EnsureProductionUseAllowedAsync(documentId, versionId, ct);
        var document = await repository.FindDocumentAsync(documentId, ct)
            ?? throw new PdmNotFoundException("冻结模型不存在，请刷新图纸列表。");
        if (document.State == DocumentLifecycleState.Obsolete)
            throw new PdmConflictException($"图档 {document.DrawingNumber} 已作废，不能用于生产。");
        var source = await repository.FindDocumentVersionAsync(documentId, versionId, ct);
        var artifact = package.ModelDeliveryArtifacts.GetValueOrDefault(documentId);
        if (package.State != ReleasePackageState.Published || package.ProjectId != document.ProjectId
            || !ReleasePreviewPolicy.RequiresConversion(package)
            || document.Kind is not (DocumentKind.Part or DocumentKind.Assembly)
            || binding.VersionId != versionId || source?.Sha256 != binding.Sha256
            || artifact?.Format != DocumentPreviewFormat.Step
            || !string.Equals(artifact.SourceSha256, binding.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("STEP交付产物与发布包冻结模型版本不一致或尚未就绪，请刷新后重试。");
        return source with { Preview = artifact };
    }

    public async Task<DocumentVersion> EnsureProductionUseAllowedAsync(
        Guid documentId, Guid versionId, CancellationToken cancellationToken)
    {
        var document = await repository.FindDocumentAsync(documentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在或已删除，不能用于生产，请刷新图纸列表。");
        if (document.State == DocumentLifecycleState.Obsolete)
            throw new PdmConflictException($"图档 {document.DrawingNumber} 已作废，不能用于生产，请联系项目负责人确认替代图纸。");
        var version = await repository.FindDocumentVersionAsync(documentId, versionId, cancellationToken)
            ?? throw new PdmNotFoundException("正式版本不存在，请刷新图纸列表。");
        if (document.Kind is not (DocumentKind.Drawing or DocumentKind.Part or DocumentKind.Assembly)
            || version.Status != DocumentVersionStatus.Released || !version.ReleasePackageId.HasValue)
            throw new PdmConflictException("所选文件不是已发布的正式生产版本，请刷新图纸列表。");
        var package = await repository.FindReleasePackageAsync(version.ReleasePackageId.Value, cancellationToken);
        if (package is null || package.ProjectId != document.ProjectId || package.State != ReleasePackageState.Published
            || package.Scope is not (ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement or ReleaseScope.LegacyCombined))
            throw new PdmConflictException("所选文件的发布包尚未生效或已失效，不能用于生产，请刷新图纸列表。");
        return PdfTitleBlockSnapshotBuilder.DeliveryVersion(package, version);
    }

    public async Task<ReleasePackage> UpdateDeliveryAsync(Guid releasePackageId, Guid documentId,
        DrawingDeliveryOverride delivery, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken)
            || !await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, PermissionCodes.ProductionDrawingManage, cancellationToken))
            throw new UnauthorizedAccessException("没有调整生产图纸发图信息的权限。");
        if (delivery.Priority is not ("Normal" or "Priority" or "Urgent"))
            throw new PdmRuleException("图纸紧急程度只能是普通、优先或紧急。");
        return await repository.UpdatePublishedDrawingDeliveryAsync(releasePackageId, documentId, delivery, actor, cancellationToken);
    }

    private static string Model(IReadOnlyDictionary<string, string?> properties, PdmDocument document)
    {
        var found = properties.FirstOrDefault(item => item.Key.Split('/').Last().Equals("型号", StringComparison.OrdinalIgnoreCase)).Value;
        return string.IsNullOrWhiteSpace(found) ? document.DrawingNumber : found.Trim();
    }
}
