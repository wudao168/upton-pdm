using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProjectCopyService(
    IPdmRepository repository,
    IFileStorage documentStorage,
    IProjectFileRepository projectFiles,
    IProjectFileStorage projectFileStorage,
    IValidationPlanRepository validationPlans,
    TimeProvider timeProvider,
    MaterialRelationService? materialRelations = null)
{
    private static readonly BomKind[] CopiedBomKinds =
        [BomKind.Standard, BomKind.NonStandard, BomKind.Unclassified, BomKind.Virtual, BomKind.Electrical];

    private const decimal MaximumBomQuantity = 99_999_999_999_999.9999m;

    public async Task<ProjectCopyPreview> PreviewAsync(
        Guid sourceProjectId,
        Guid targetProjectId,
        ProjectCopyOptions options,
        string actor,
        UserRole role,
        CancellationToken cancellationToken) =>
        (await PrepareAsync(sourceProjectId, targetProjectId, options, actor, role, cancellationToken)).Preview;

    private async Task<(ProjectCopyPreview Preview, Project Source, Project Target, BomItem[] SourceBom, CopyDocuments Documents,
        MaterialRelationService.CopyPlan? Relations)> PrepareAsync(
        Guid sourceProjectId,
        Guid targetProjectId,
        ProjectCopyOptions options,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        if (sourceProjectId == targetProjectId) throw new PdmRuleException("源项目和目标项目不能相同。");
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectCreate, cancellationToken);
        var source = await RequireProjectAsync(sourceProjectId, cancellationToken);
        var target = await RequireProjectAsync(targetProjectId, cancellationToken);
        if (!source.IsActive || !target.IsActive) throw new PdmConflictException("源项目和目标项目都必须处于启用状态。");
        if (!await repository.HasProjectContentReadAccessAsync(source.Id, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有源项目内容读取权限。");
        if (!await repository.HasProjectContentReadAccessAsync(target.Id, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有目标项目内容权限。");

        await repository.EnsureProjectFolderTreeAsync(source.Id, cancellationToken);
        await repository.EnsureProjectFolderTreeAsync(target.Id, cancellationToken);
        var sourceFolders = await repository.ListProjectFoldersAsync(source.Id, actor, role, cancellationToken);
        var targetFolders = await repository.ListProjectFoldersAsync(target.Id, actor, role, cancellationToken);
        var sourceRootId = source.RootProjectId ?? source.Id;
        var targetRootId = target.RootProjectId ?? target.Id;
        var eligibleFolders = sourceFolders
            .Where(folder => folder.Purpose == ProjectFolderPurpose.Standard
                && (folder.EffectiveAccess & FolderAccess.Download) == FolderAccess.Download)
            .ToArray();
        var selectedFolderIds = ExpandedSelectedFolderIds(eligibleFolders, options.FolderIds);
        var folderOptions = new List<ProjectCopyFolderOption>(eligibleFolders.Length);
        var selectedSourceFiles = new List<ProjectFile>();
        foreach (var folder in eligibleFolders.OrderBy(item => FolderPath(item, sourceFolders), StringComparer.CurrentCultureIgnoreCase))
        {
            var files = await projectFiles.ListAsync(sourceRootId, folder.Id, false, cancellationToken);
            var current = files.Where(file => file.CurrentVersion is not null).ToArray();
            var defaultSelected = IsDefaultGasSequenceFolder(folder);
            folderOptions.Add(new(folder.Id, folder.Name, FolderPath(folder, sourceFolders), folder.TemplateKey,
                current.Length, current.Sum(file => file.CurrentVersion!.FileLength), defaultSelected));
            if (selectedFolderIds.Contains(folder.Id)) selectedSourceFiles.AddRange(current);
        }

        var blocking = new List<string>();
        var warnings = new List<string>();
        var design = await ReadCopyDesignAsync(source.Id, target.Id, options, actor, blocking, warnings, cancellationToken);
        var documents = await ReadCopyDocumentsAsync(source.Id, options, design, blocking, cancellationToken);
        var latestVersions = documents.Versions;
        var selectedDocuments = documents.Selected;
        var missingLatest = selectedDocuments.Count(document => !latestVersions.ContainsKey(document.Id));
        var copyableDocuments = selectedDocuments.Where(document => latestVersions.ContainsKey(document.Id)).ToArray();
        var sourcePlan = options.CopyValidationItems ? await validationPlans.FindPlanAsync(source.Id, cancellationToken) : null;
        var sourceBom = design.Items;
        var plannedOutsideRows = design.PlannedOutside;
        if (!options.CopyModels && !options.CopyDrawings && !options.CopyBom && !options.CopyValidationItems && selectedFolderIds.Count == 0)
            blocking.Add("请至少选择一项要复制的内容。");
        if (missingLatest > 0) blocking.Add($"源项目有{missingLatest}个所选图档尚无存档版本，不能复制。");
        if (copyableDocuments.Any(document => latestVersions[document.Id].ReferenceSnapshot.HasBlockingIssue))
            blocking.Add("所选图档版本存在缺失引用，不能复制。");
        var copiedIds = copyableDocuments.Select(document => document.Id).ToHashSet();
        var externalReferenceCount = copyableDocuments
            .SelectMany(document => Enumerate(latestVersions[document.Id].ReferenceSnapshot))
            .Select(node => node.DocumentId)
            .Where(id => id.HasValue && !copiedIds.Contains(id.Value))
            .Distinct()
            .Count();
        if (externalReferenceCount > 0) blocking.Add($"所选3D/2D图档包含{externalReferenceCount}个未纳入复制的受控引用，请同时复制全部依赖图档。");

        var targetDocuments = await repository.ListDocumentsAsync(target.Id, cancellationToken);
        if (options.CopyModels && targetDocuments.Any(document => document.Kind != DocumentKind.Drawing)) blocking.Add("目标项目已经包含3D图档。");
        if (options.CopyDrawings && targetDocuments.Any(document => document.Kind == DocumentKind.Drawing)) blocking.Add("目标项目已经包含2D图档。");
        if (options.CopyBom && (await ReadBomKindsAsync(target.Id, cancellationToken)).Any(items => items.Count > 0))
            blocking.Add("目标项目已经包含BOM数据。");
        if (options.CopyValidationItems && await validationPlans.FindPlanAsync(target.Id, cancellationToken) is not null)
            blocking.Add("目标项目已经包含验证计划。");

        foreach (var sourceFolderId in selectedFolderIds)
        {
            var sourceFolder = eligibleFolders.First(folder => folder.Id == sourceFolderId);
            var targetFolder = FindTargetFolder(sourceFolder, targetFolders, target.Id);
            if (targetFolder is null)
            {
                if (sourceFolder.IsSystem) blocking.Add($"目标项目缺少对应目录：{FolderPath(sourceFolder, sourceFolders)}。");
                continue;
            }
            if ((targetFolder.EffectiveAccess & FolderAccess.Upload) != FolderAccess.Upload)
                blocking.Add($"当前用户没有目标目录上传权限：{FolderPath(targetFolder, targetFolders)}。");
            if ((await projectFiles.ListAsync(targetRootId, targetFolder.Id, false, cancellationToken)).Count > 0)
                blocking.Add($"目标目录已有文件：{FolderPath(targetFolder, targetFolders)}。");
        }

        if (options.CopyModels && copyableDocuments.All(document => document.Kind == DocumentKind.Drawing)) warnings.Add("源项目没有可复制的3D图档。");
        if (options.CopyDrawings && copyableDocuments.All(document => document.Kind != DocumentKind.Drawing)) warnings.Add("源项目没有可复制的2D图档。");
        MaterialRelationService.CopyPlan? relationPlan = null;
        if (options.CopyBom && sourceBom.Any(MaterialRelationService.IsConfiguredRow))
        {
            if (materialRelations is null) blocking.Add("无法核实关联物料，请联系管理员检查关联配置服务。");
            else
            {
                try
                {
                    relationPlan = await materialRelations.PrepareCopyAsync(sourceBom, cancellationToken);
                    warnings.Add("关联配件随所选版本一并复制，目标项目须重新核对选配后才能发布。");
                }
                catch (PdmRuleException error) { blocking.Add(error.Message); }
            }
        }
        var copyableBomCount = sourceBom.Length - plannedOutsideRows.Count(row => row.DesignQuantity == 0);
        if (options.CopyBom && copyableBomCount == 0) warnings.Add("源项目没有可复制的设计BOM数据。");
        if (options.CopyValidationItems && (sourcePlan is null || sourcePlan.Items.Count == 0)) warnings.Add("源项目没有可复制的验证检查项目。");

        var documentBytes = copyableDocuments.Sum(document => latestVersions[document.Id].FileLength);
        var projectFileBytes = selectedSourceFiles.Sum(file => file.CurrentVersion!.FileLength);
        var preview = new ProjectCopyPreview(source.Id, target.Id,
            copyableDocuments.Count(document => document.Kind != DocumentKind.Drawing),
            copyableDocuments.Count(document => document.Kind == DocumentKind.Drawing),
            copyableBomCount,
            sourcePlan?.Items.Count ?? 0,
            selectedSourceFiles.Count,
            documentBytes + projectFileBytes,
            folderOptions,
            blocking.Distinct().ToArray(),
            warnings)
        {
            DesignSources = design.Sources,
            RequiresDesignConfirmation = design.RequiresConfirmation,
            DesignReviewToken = design.Token,
            PlannedOutsideRows = plannedOutsideRows,
            PlannedOutsideReviewToken = plannedOutsideRows.Any(row => row.RequiresReview)
                ? Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    SourceProjectId = source.Id,
                    TargetProjectId = target.Id,
                    Rows = plannedOutsideRows.OrderBy(row => row.SourceBomItemId)
                })))
                : null
        };
        return (preview, source, target, sourceBom, documents, relationPlan);
    }

    public async Task<ProjectCopyResult> ExecuteAsync(
        Guid sourceProjectId,
        Guid targetProjectId,
        ProjectCopyOptions options,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        var (preview, source, target, sourceBom, documents, relationPlan) = await PrepareAsync(sourceProjectId, targetProjectId, options, actor, role, cancellationToken);
        if (!preview.CanExecute) throw new PdmConflictException(string.Join("；", preview.BlockingReasons));
        if (options.CopyModels || options.CopyDrawings) await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        if (options.CopyValidationItems) await ProjectPermissionPolicy.RequireAsync(repository, targetProjectId, actor, role, PermissionCodes.ValidationPlanEdit, cancellationToken);
        if ((preview.RequiresDesignConfirmation || options.DesignReviewToken is not null)
            && !string.Equals(preview.DesignReviewToken, options.DesignReviewToken, StringComparison.Ordinal))
            throw new PdmConflictException("请重新预检并确认复制依据。未定版的分类须明确确认采用最新正式版本。");
        var designQuantities = ResolveDesignQuantities(preview, options);
        if (relationPlan is not null && sourceBom.Any(row => MaterialRelationService.IsConfiguredRow(row)
            && designQuantities.TryGetValue(row.Id, out var amount) && amount != row.Quantity))
            throw new PdmConflictException("计划外数量调整涉及已选配主料或配件，请先在源项目核对设计数量并重新定版。");
        if (options.CopyBom)
        {
            var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, targetProjectId, actor, cancellationToken);
            if (access is null || !access.Allows(PermissionCodes.BomEdit))
                throw new UnauthorizedAccessException("当前账号没有目标项目的BOM复制权限。");
            var copiedKinds = sourceBom.Where(item => !designQuantities.TryGetValue(item.Id, out var quantity) || quantity != 0)
                .Select(item => item.Kind).ToHashSet();
            if (copiedKinds.Contains(BomKind.Electrical) && !access.Allows("bom.electrical.row.create"))
                throw new UnauthorizedAccessException("复制电气件BOM需要目标项目的电气件明细新增权限。");
            if (copiedKinds.Any(kind => kind != BomKind.Electrical) && !access.Allows("bom.mechanical.row.create"))
                throw new UnauthorizedAccessException("复制机械BOM需要目标项目的标准件／非标件明细新增权限。");
        }

        var sourceFolders = await repository.ListProjectFoldersAsync(source.Id, actor, role, cancellationToken);
        var targetFolders = (await repository.ListProjectFoldersAsync(target.Id, actor, role, cancellationToken)).ToList();
        var sourceRelations = documents.Relations.ToLookup(relation => relation.DrawingDocumentId);
        var latestVersions = documents.Versions;
        var nativeIndexes = await repository.ListNativeReferenceIndexesAsync(source.Id, cancellationToken);
        StoredFile NativeFile(PdmDocument document, DocumentVersion version)
        {
            var independent = ArchiveSafety.NativeCopy(nativeIndexes, document.Id, version);
            return new(independent?.RelativePath ?? version.StorageRelativePath, independent?.Length ?? version.FileLength,
                independent?.Sha256 ?? version.Sha256, version.CreatedAt);
        }
        var selectedDocuments = documents.Selected
            .OrderBy(document => document.Kind == DocumentKind.Drawing ? 1 : 0)
            .ThenBy(document => document.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var sourceDocument in selectedDocuments)
        {
            var version = latestVersions[sourceDocument.Id];
            await documentStorage.VerifyVersionReadAsync(source, NativeFile(sourceDocument, version), cancellationToken);
        }
        var eligibleProjectFolders = sourceFolders.Where(folder => folder.Purpose == ProjectFolderPurpose.Standard).ToArray();
        var selectedProjectFolderIds = ExpandedSelectedFolderIds(eligibleProjectFolders, options.FolderIds);
        var sourceRootId = source.RootProjectId ?? source.Id;
        foreach (var folder in eligibleProjectFolders.Where(folder => selectedProjectFolderIds.Contains(folder.Id)))
        {
            foreach (var file in await projectFiles.ListAsync(sourceRootId, folder.Id, false, cancellationToken))
            {
                if (file.CurrentVersion is not null) await projectFileStorage.VerifyAsync(file.CurrentVersion, cancellationToken);
            }
        }
        var documentMap = new Dictionary<Guid, Guid>();
        foreach (var sourceDocument in selectedDocuments.Where(document => document.Kind != DocumentKind.Drawing))
        {
            var registered = await RegisterCopyAsync(sourceDocument, null, target, sourceFolders, targetFolders, latestVersions[sourceDocument.Id], actor, cancellationToken);
            documentMap[sourceDocument.Id] = registered.Id;
        }
        foreach (var sourceDocument in selectedDocuments.Where(document => document.Kind == DocumentKind.Drawing))
        {
            var relatedModelIds = sourceRelations[sourceDocument.Id]
                .Select(relation => documentMap.GetValueOrDefault(relation.ModelDocumentId))
                .Where(id => id != Guid.Empty).Distinct().ToArray();
            var registered = await RegisterCopyAsync(sourceDocument, relatedModelIds.Length == 0 ? null : relatedModelIds[0], target, sourceFolders, targetFolders, latestVersions[sourceDocument.Id], actor, cancellationToken);
            foreach (var relatedModelId in relatedModelIds.Skip(1))
                await RegisterCopyAsync(sourceDocument, relatedModelId, target, sourceFolders, targetFolders, latestVersions[sourceDocument.Id], actor, cancellationToken);
            documentMap[sourceDocument.Id] = registered.Id;
        }

        var sourceRootIds = documents.Roots;
        long documentBytes = 0;
        foreach (var sourceDocument in selectedDocuments)
        {
            var sourceVersion = latestVersions[sourceDocument.Id];
            var targetDocumentId = documentMap[sourceDocument.Id];
            var copiedFile = await documentStorage.CopyVersionAsync(
                source,
                target,
                NativeFile(sourceDocument, sourceVersion),
                Path.Combine(".versions", targetDocumentId.ToString("N"), "W1", sourceDocument.FileName),
                cancellationToken);
            var checkoutSessionId = Guid.NewGuid();
            await repository.CheckoutAsync(targetDocumentId, actor, checkoutSessionId, "PROJECT-COPY", timeProvider.GetUtcNow().AddMinutes(30), cancellationToken);
            var sourceReference = nativeIndexes.FirstOrDefault(index => index.DocumentId == sourceDocument.Id
                && index.Revision == sourceVersion.Revision && index.Configuration == sourceVersion.ReferenceSnapshot.Configuration)
                ?? sourceVersion.ReferenceSnapshot;
            var remappedRoot = RemapReference(sourceReference, documentMap) with
                { NativeIsolationVerified = sourceReference.NativeIsolationVerified || ArchiveSafety.NativeCopy(nativeIndexes, sourceDocument.Id, sourceVersion) != null };
            var targetSnapshot = new CadReferenceSnapshot(
                Guid.NewGuid(), target.Id, targetDocumentId, timeProvider.GetUtcNow(), actor, remappedRoot, HashReference(remappedRoot));
            await repository.CheckInVersionAsync(targetDocumentId, actor, checkoutSessionId, new DocumentVersionCommit(
                copiedFile,
                $"从项目{source.Code}复制受控版本{sourceVersion.Revision.Display}",
                sourceVersion.PropertySnapshot,
                targetSnapshot,
                [],
                [],
                SourceVersionId: sourceVersion.Id,
                SourceDescription: $"复制自{source.Code} · {sourceVersion.Revision.Display}",
                IsProjectRoot: sourceRootIds.Contains(sourceDocument.Id),
                ForceVersion: true,
                DrawingNumber: sourceDocument.DrawingNumber,
                Name: sourceDocument.Name,
                FileName: sourceDocument.FileName), cancellationToken);
            documentBytes += copiedFile.Length;
        }

        var copiedBomCount = 0;
        var newBomIds = sourceBom.Where(item => !designQuantities.TryGetValue(item.Id, out var qty) || qty > 0)
            .Select(item => item.Id).Concat(sourceBom.Where(item => item.EngineeringKitReferenceId.HasValue)
                .Select(item => item.EngineeringKitReferenceId!.Value)).Distinct().ToDictionary(id => id, _ => Guid.NewGuid());
        if (options.CopyBom)
        {
            var copiedRows = new List<BomItem>();
            foreach (var group in sourceBom.ToLookup(item => item.Kind))
            {
                var copied = new List<BomItem>();
                foreach (var item in group)
                {
                    var quantity = item.Quantity;
                    if (designQuantities.TryGetValue(item.Id, out var designQuantity))
                    {
                        if (designQuantity == 0) continue;
                        quantity = designQuantity;
                    }
                    var id = newBomIds[item.Id];
                    var copiedDocumentId = item.SourceDocumentId is Guid sourceDocumentId
                        && documentMap.TryGetValue(sourceDocumentId, out var targetDocumentId)
                        ? targetDocumentId : (Guid?)null;
                    copied.Add(item with
                    {
                        Id = id,
                        ReleaseTrackingId = id,
                        EngineeringKitReferenceId = item.EngineeringKitReferenceId is Guid kit ? newBomIds[kit] : null,
                        RelationMainBomItemId = item.RelationMainBomItemId is Guid parentId && newBomIds.TryGetValue(parentId, out var newParentId)
                            ? newParentId : null,
                        // 复制不得把受限历史物料转换为可采购、可正式发布的普通行。
                        SourceQuantityState = item.IsHistoricalRestricted ? item.SourceQuantityState : null,
                        LongLeadSourceQuantity = null,
                        MaintainedItem = null,
                        SummaryItemIds = null,
                        SummaryFingerprint = null,
                        ProjectId = target.Id,
                        Quantity = quantity,
                        Revision = copiedDocumentId.HasValue ? "W1" : item.Revision,
                        SourceDocumentId = copiedDocumentId,
                        DisplayRevision = null,
                        IsPublishedInBom = null,
                        BomPublishedVersion = null,
                        ReleaseReviewToken = null,
                        ReleaseReviewTokens = null,
                        ReleaseConfirmation = null,
                        PropertyWritebackStatus = null,
                        ReconciliationStatus = null,
                        ReconciliationNote = null,
                        ReconciliationUpdatedBy = null,
                        ReconciliationUpdatedAt = null,
                        DeletedAt = null,
                        DeletedBy = null,
                        DeleteReason = null
                    });
                }
                if (relationPlan is not null) copiedRows.AddRange(copied);
                else if (copied.Count > 0) await repository.ReplaceBomAsync(target.Id, group.Key, copied, cancellationToken);
                copiedBomCount += copied.Count;
            }
            if (relationPlan is not null)
                await materialRelations!.CommitCopyAsync(target.Id, actor, copiedRows, newBomIds, relationPlan, cancellationToken);
        }

        var copiedValidationCount = 0;
        if (options.CopyValidationItems && await validationPlans.FindPlanAsync(source.Id, cancellationToken) is { } sourcePlan)
        {
            var now = timeProvider.GetUtcNow();
            var copiedItems = sourcePlan.Items.Select(item => item with
            {
                Id = Guid.NewGuid(),
                ValidationDate = null,
                Result = null,
                Reviewer = null,
                ResponsiblePerson = null,
                Remark = null
            }).ToArray();
            if (copiedItems.Length > 0)
            {
                await validationPlans.SavePlanAsync(new ProjectValidationPlan(
                    Guid.NewGuid(), target.Id, 1, ProjectValidationPlanState.Draft,
                    null, null, copiedItems, [], [], actor, now, actor, now, 1), null, cancellationToken);
                copiedValidationCount = copiedItems.Length;
            }
        }

        var copiedProjectFiles = await CopySelectedProjectFilesAsync(source, target, options.FolderIds, sourceFolders, targetFolders, actor, role, cancellationToken);
        await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
            "project.content.copy", nameof(Project), target.Id.ToString(),
            $"从{source.Code}复制到{target.Code}：图档{documentMap.Count}，BOM{copiedBomCount}，验证检查项{copiedValidationCount}，项目文件{copiedProjectFiles.Count}。{string.Join("、", preview.DesignSources)}"), cancellationToken);
        return new(source.Id, target.Id, documentMap.Count, copiedBomCount, copiedValidationCount, copiedProjectFiles.Count,
            documentBytes + copiedProjectFiles.Sum(item => item.CurrentVersion?.FileLength ?? 0));
    }

    private Task<IReadOnlyList<BomItem>[]> ReadBomKindsAsync(Guid projectId, CancellationToken cancellationToken) =>
        Task.WhenAll(CopiedBomKinds.Select(kind => repository.GetBomItemsForUpdateAsync(projectId, kind, cancellationToken)));

    private static IReadOnlyDictionary<Guid, decimal> ResolveDesignQuantities(ProjectCopyPreview preview, ProjectCopyOptions options)
    {
        if (!string.Equals(preview.PlannedOutsideReviewToken, options.PlannedOutsideReviewToken, StringComparison.Ordinal))
            throw new PdmConflictException(options.PlannedOutsideReviewToken is null
                ? "请先预检并逐项确认计划外物料的设计用量。"
                : "计划外物料或发布记录已变化，请重新预检并确认设计用量。");

        var quantities = preview.PlannedOutsideRows.Where(row => !row.RequiresReview)
            .ToDictionary(row => row.SourceBomItemId, row => row.DesignQuantity!.Value);
        var pending = preview.PlannedOutsideRows.Where(row => row.RequiresReview)
            .ToDictionary(row => row.SourceBomItemId);
        foreach (var confirmation in options.PlannedOutsideConfirmations ?? [])
        {
            if (confirmation is null || !pending.Remove(confirmation.SourceBomItemId, out var row))
                throw new PdmRuleException("只可逐项确认本次预检中待核对的计划外物料，每项只能确认一次。");
            if (confirmation.Quantity is not decimal quantity || quantity < 0 || quantity > MaximumBomQuantity
                || quantity != decimal.Round(quantity, 4))
                throw new PdmRuleException($"请为物料“{row.MaterialCode}”填写有效的设计用量，最多保留4位小数，填写0表示本次不复制。");
            U9UnitCatalog.RequireWholeQuantity(quantity, row.UnitCode, $"物料“{row.MaterialCode}”的设计用量");
            quantities.Add(row.SourceBomItemId, quantity);
        }
        if (pending.Count != 0)
            throw new PdmRuleException("请逐项确认所有待核对的计划外物料，填写0可跳过相应物料。");
        return quantities;
    }

    private async Task<PdmDocument> RegisterCopyAsync(
        PdmDocument sourceDocument,
        Guid? relatedModelId,
        Project target,
        IReadOnlyList<ProjectFolder> sourceFolders,
        IReadOnlyList<ProjectFolder> targetFolders,
        DocumentVersion sourceVersion,
        string actor,
        CancellationToken cancellationToken)
    {
        var sourceFolder = sourceFolders.FirstOrDefault(folder => folder.Id == sourceDocument.FolderId);
        var targetFolder = sourceFolder is null ? null : FindTargetFolder(sourceFolder, targetFolders, target.Id);
        var sourceFingerprint = sourceVersion.PropertySnapshot.GetValueOrDefault("SourceFileSha256") ?? sourceVersion.Sha256;
        return await repository.RegisterDocumentAsync(new RegisterDocumentCommand(
            target.Id, sourceDocument.DrawingNumber, sourceDocument.Name, sourceDocument.FileName, sourceDocument.Kind,
            targetFolder?.Id, relatedModelId, sourceFingerprint, true,
            $"从项目复制实施：{sourceDocument.ProjectId}"), actor, cancellationToken);
    }

    private async Task<IReadOnlyList<ProjectFile>> CopySelectedProjectFilesAsync(
        Project source,
        Project target,
        IReadOnlyList<Guid>? folderIds,
        IReadOnlyList<ProjectFolder> sourceFolders,
        List<ProjectFolder> targetFolders,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        var eligible = sourceFolders.Where(folder => folder.Purpose == ProjectFolderPurpose.Standard).ToArray();
        var selected = ExpandedSelectedFolderIds(eligible, folderIds);
        var sourceRootId = source.RootProjectId ?? source.Id;
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var copied = new List<ProjectFile>();
        var presales = ProjectApplicationPresales.FolderIds(sourceFolders);
        foreach (var sourceFolder in eligible.Where(folder => selected.Contains(folder.Id)).OrderBy(folder => FolderDepth(folder, sourceFolders)))
        {
            var targetFolder = await EnsureTargetFolderAsync(sourceFolder, sourceFolders, targetFolders, target, cancellationToken);
            if ((targetFolder.EffectiveAccess & FolderAccess.Upload) != FolderAccess.Upload)
                throw new UnauthorizedAccessException($"当前用户没有目标目录上传权限：{targetFolder.Name}。");
            foreach (var sourceFile in await projectFiles.ListAsync(sourceRootId, sourceFolder.Id, false, cancellationToken))
            {
                if (sourceFile.CurrentVersion is not { } version) continue;
                if (!version.DownloadOnly && presales.Contains(sourceFolder.Id)) version = version with { DownloadOnly = true };
                var upload = await projectFileStorage.CopyVersionAsync(version, target.RootProjectId ?? target.Id,
                    targetFolder.Id, settings.VaultRoot, actor, cancellationToken);
                try
                {
                    copied.Add(await projectFiles.AddVersionAsync(upload, actor, $"从项目{source.Code}复制最新版本", cancellationToken));
                }
                catch
                {
                    await projectFileStorage.DiscardAsync(upload, cancellationToken);
                    throw;
                }
            }
        }
        return copied;
    }

    private async Task<ProjectFolder> EnsureTargetFolderAsync(ProjectFolder sourceFolder, IReadOnlyList<ProjectFolder> sourceFolders,
        List<ProjectFolder> targetFolders, Project target, CancellationToken cancellationToken)
    {
        var existing = FindTargetFolder(sourceFolder, targetFolders, target.Id);
        if (existing is not null) return existing;
        if (sourceFolder.IsSystem) throw new PdmConflictException($"目标项目缺少系统目录：{sourceFolder.Name}。");
        var sourceParent = sourceFolders.First(folder => folder.Id == sourceFolder.ParentFolderId);
        var targetParent = await EnsureTargetFolderAsync(sourceParent, sourceFolders, targetFolders, target, cancellationToken);
        var created = await repository.CreateProjectFolderAsync(target.Id, targetParent.Id, sourceFolder.Name, cancellationToken);
        targetFolders.Add(created);
        return created;
    }

    private static ProjectFolder? FindTargetFolder(ProjectFolder source, IReadOnlyList<ProjectFolder> targets, Guid targetProjectId)
    {
        if (source.Purpose == ProjectFolderPurpose.ProjectContainer)
            return targets.FirstOrDefault(folder => folder.TemplateKey == source.TemplateKey && folder.TargetProjectId == targetProjectId);
        if (!string.Equals(source.TemplateKey, "custom", StringComparison.OrdinalIgnoreCase))
            return targets.FirstOrDefault(folder => string.Equals(folder.TemplateKey, source.TemplateKey, StringComparison.OrdinalIgnoreCase));
        return null;
    }

    private static HashSet<Guid> ExpandedSelectedFolderIds(IReadOnlyList<ProjectFolder> folders, IReadOnlyList<Guid>? requested)
    {
        var selected = requested is null
            ? folders.Where(IsDefaultGasSequenceFolder).Select(folder => folder.Id).ToHashSet()
            : requested.ToHashSet();
        if (selected.Any(id => folders.All(folder => folder.Id != id))) throw new PdmRuleException("包含不可复制或无权限的源文件夹。");
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var folder in folders.Where(folder => folder.ParentFolderId.HasValue && selected.Contains(folder.ParentFolderId.Value)))
                changed |= selected.Add(folder.Id);
        }
        return selected;
    }

    private static bool IsDefaultGasSequenceFolder(ProjectFolder folder) =>
        string.Equals(folder.TemplateKey, "mechanical.air-sequence", StringComparison.OrdinalIgnoreCase)
        || string.Equals(folder.Name, "气路时序", StringComparison.OrdinalIgnoreCase);

    private static string FolderPath(ProjectFolder folder, IReadOnlyList<ProjectFolder> folders)
    {
        var names = new Stack<string>();
        for (ProjectFolder? current = folder; current is not null; current = current.ParentFolderId.HasValue ? folders.FirstOrDefault(item => item.Id == current.ParentFolderId) : null)
            names.Push(current.Name);
        return string.Join(" / ", names);
    }

    private static int FolderDepth(ProjectFolder folder, IReadOnlyList<ProjectFolder> folders)
    {
        var depth = 0;
        for (ProjectFolder? current = folder; current?.ParentFolderId is Guid parentId; current = folders.FirstOrDefault(item => item.Id == parentId)) depth++;
        return depth;
    }

    private static IEnumerable<DocumentReferenceNode> Enumerate(DocumentReferenceNode root)
    {
        var pending = new Stack<DocumentReferenceNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            yield return node;
            foreach (var child in node.Children) pending.Push(child);
        }
    }

    private static DocumentReferenceNode RemapReference(DocumentReferenceNode source, IReadOnlyDictionary<Guid, Guid> map)
    {
        Guid? documentId = null;
        if (source.DocumentId.HasValue)
        {
            if (!map.TryGetValue(source.DocumentId.Value, out var mapped))
                throw new PdmConflictException($"图档引用{source.FileName}未纳入复制范围。");
            documentId = mapped;
        }
        return source with
        {
            NodeId = Guid.NewGuid(),
            DocumentId = documentId,
            Revision = source.DocumentId.HasValue ? RevisionLabel.InitialWork() : source.Revision,
            CheckedOutBy = null,
            NativeIsolation = null,
            Children = source.Children.Select(child => RemapReference(child, map)).ToArray()
        };
    }

    private static string HashReference(DocumentReferenceNode root) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(root))));

    private async Task<Project> RequireProjectAsync(Guid projectId, CancellationToken cancellationToken) =>
        await repository.FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目不存在。");

    private async Task RequirePermissionAsync(string actor, UserRole role, string permission, CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, permission, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有执行项目复制所需的权限。");
    }
}
