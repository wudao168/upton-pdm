using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    public async Task<ElectricalDrawingReleasePanel> ReadElectricalDrawingReleasesAsync(
        Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var grant = await RequireReleaseScopeAsync(projectId, ReleaseScope.ElectricalDrawing, actor, null, ct);
        var canSubmit = grant.Allows(ElectricalDrawingReleasePermissions.Submit);
        IReadOnlyList<ElectricalDrawingReleaseFile> candidates = [];
        var canReadSource = canSubmit;
        if (canSubmit)
        {
            try { candidates = await ReadElectricalDrawingSourceAsync(grant.Resource.Project, actor, role, ct); }
            catch (UnauthorizedAccessException) { canReadSource = false; }
        }
        var packages = (await repository.ListReleasePackagesAsync(projectId, ct))
            .Where(package => package.Scope == ReleaseScope.ElectricalDrawing)
            .Select(package => new ElectricalDrawingReleaseSummary(package.Id, package.Number, package.State.ToString(),
                package.CreatedAt, package.PublishedAt, package.DrawingDocumentCount, package.ChangeReason,
                package.ApprovalTasks.FirstOrDefault(task => task.Stage == ApprovalStage.HardwareEngineer)?.Assignee
                    .Equals(actor, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
        return new(canSubmit, canReadSource, candidates, packages);
    }

    public async Task<(Guid FolderId, IReadOnlyList<ProjectFile> Files)> ReadPublishedElectricalDrawingsAsync(
        Guid projectId, Guid packageId, string actor, UserRole role, CancellationToken ct)
    {
        var grant = await RequireReleaseScopeAsync(projectId, ReleaseScope.ElectricalDrawing, actor, null, ct);
        if (!grant.Allows(ProjectCenterPermissions.Tab("files")) || !grant.Allows("project.file.view"))
            throw new UnauthorizedAccessException("当前账号无权查看该项目的文件。");
        var package = await repository.FindReleasePackageAsync(packageId, ct);
        if (package is null || package.ProjectId != projectId || package.Scope != ReleaseScope.ElectricalDrawing || package.State != ReleasePackageState.Published)
            throw new PdmNotFoundException("该项目没有此已发布的电气图纸记录。");
        if (string.IsNullOrWhiteSpace(package.PublishedPath) || package.ElectricalDrawingFiles.Count == 0)
            throw new PdmConflictException("本次发布没有可定位的归档图纸，请联系管理员核对发布记录。");

        var service = projectFileService ?? throw new PdmRuleException("电气图纸文件服务不可用，请联系管理员。");
        var (folderId, archived) = await service.ListArchivedReleaseFilesAsync(projectId,
            ReleaseDeliveryArchiveService.ElectricalReleaseFolderKey, package.Number, actor, role, ct);
        var (directory, drawings) = ReleaseDeliveryArchiveService.DescribeElectricalDrawings(package);
        var versions = archived.Where(file => file.CurrentVersion is not null)
            .ToLookup(file => file.CurrentVersion!.StorageRelativePath.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
        var result = new List<ProjectFile>(drawings.Length);
        foreach (var drawing in drawings)
        {
            var matches = versions[drawing.StorageRelativePath.Replace('\\', '/')].Where(file => file.CurrentVersion is { } version
                && string.Equals(version.StorageRoot, directory, StringComparison.OrdinalIgnoreCase)
                && string.Equals(version.FileName, drawing.FileName, StringComparison.OrdinalIgnoreCase)
                && version.FileLength == drawing.FileLength && string.Equals(version.Sha256, drawing.Sha256, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) throw new PdmConflictException("本次发布的归档图纸版本不完整，请联系管理员核对发布记录。");
            var file = matches[0];
            result.Add(file with { FileName = drawing.FileName, UpdatedAt = file.CurrentVersion!.UploadedAt });
        }
        return (folderId, result);
    }

    public async Task<ReleasePackage> CreateElectricalDrawingDraftAsync(
        Guid projectId, IReadOnlyList<Guid>? versionIds, string? note, string actor, UserRole role, CancellationToken ct)
    {
        var grant = await RequireReleaseScopeAsync(projectId, ReleaseScope.ElectricalDrawing, actor, "release.submit", ct);
        await RequireProjectWorkAsync(projectId, ct);
        var project = grant.Resource.Project;
        var ids = versionIds?.ToHashSet() ?? [];
        if (ids.Count == 0) throw new PdmRuleException("请至少选择一份电气图纸。");
        var candidates = await ReadElectricalDrawingSourceAsync(project, actor, role, ct);
        var files = candidates.Where(file => ids.Contains(file.VersionId)).ToArray();
        if (files.Length != ids.Count) throw new PdmConflictException("所选图纸版本已更新或不可访问，请刷新后重新选择。");
        if (files.Select(file => file.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            throw new PdmRuleException("同一发布包内的图纸文件名不能重复。");
        var settings = ReleaseApprovalSettings.UseOrganizationHierarchy((await repository.GetSystemSettingsAsync(ct)).ApprovalWorkflows);
        var workflow = settings.ElectricalDrawing!;
        var id = Guid.NewGuid();
        var now = timeProvider.GetUtcNow();
        var number = $"ED-{ProjectNumberPolicy.BusinessCode(project)}-{now.ToOffset(TimeSpan.FromHours(8)):yyyyMMdd}-{id.ToString("N")[..12]}";
        var package = new ReleasePackage(id, project.Id, number, ReleasePackageState.Draft, null, "", "",
            await BuildApprovalTasksAsync(id, workflow, project, actor, ct), now, null, null)
        {
            Scope = ReleaseScope.ElectricalDrawing, WorkflowCode = workflow.Code, WorkflowVersion = workflow.Version,
            CreatesManufacturingBaseline = false, LocksDocuments = false, DrawingDocumentCount = files.Length,
            ElectricalDrawingFiles = files, ChangeReason = NullIfWhiteSpace(note)
        };
        var created = await repository.CreateReleasePackageAsync(package, ct);
        await AuditAsync(actor, "release-package.create", nameof(ReleasePackage), id.ToString(), $"{number}；电气图纸 {files.Length} 份", ct);
        return created;
    }

    private async Task<ElectricalDrawingReleaseFile[]> ReadElectricalDrawingSourceAsync(
        Project project, string actor, UserRole role, CancellationToken ct)
    {
        var service = projectFileService ?? throw new PdmRuleException("电气图纸文件服务不可用，请联系管理员。");
        var root = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
        var folder = await repository.FindProjectFolderByKeyAsync(root, "electrical", ct)
            ?? throw new PdmRuleException("主项目电气图纸目录不存在。");
        var files = await service.ListAsync(root, folder.Id, false, actor, role, ct);
        return files.Select(file => file.CurrentVersion)
            .OfType<ProjectFileVersion>()
            .Where(version => version.FileLength > 0 && Path.GetExtension(version.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            .Select(version => new ElectricalDrawingReleaseFile(version.ProjectFileId, version.Id, version.VersionNumber,
                version.FileName, version.FileLength, version.Sha256)).ToArray();
    }

    private async Task<ReleasePackage> SubmitElectricalDrawingReleaseAsync(ReleasePackage package, Project project,
        string actor, UserRole role, IReadOnlyList<ApprovalTask> tasks, CancellationToken ct)
    {
        RequireElectricalDrawingPublisher(package, actor);
        if (package.State == ReleasePackageState.PublishFailed)
            throw new PdmConflictException("本单已通过终审，请使用重试发布。");
        var candidates = (await ReadElectricalDrawingSourceAsync(project, actor, role, ct)).ToHashSet();
        if (package.ElectricalDrawingFiles.Count == 0 || !package.ElectricalDrawingFiles.All(candidates.Contains))
            throw new PdmConflictException("草稿所选电气图纸已更新或不可访问，请按最新版本重新创建发布草稿。");
        await publisher.PrepareAsync(package, project, ct);
        var submitted = await repository.SubmitReleasePackageAsync(package.Id, actor, ct, tasks);
        await AuditAsync(actor, "release-package.submit", nameof(ReleasePackage), package.Id.ToString(),
            $"{package.Number}；发布人员自审", ct);
        await NotifyPendingReleaseApprovalAsync(submitted, package.State == ReleasePackageState.Rejected, ct);
        if (workflowNotifications is not null) await workflowNotifications.CaptureReleaseAsync(submitted, ct, restart: true);
        return submitted;
    }

    private static void RequireElectricalDrawingPublisher(ReleasePackage package, string actor)
    {
        if (package.Scope == ReleaseScope.ElectricalDrawing && !package.ApprovalTasks.Any(task =>
            task.Stage == ApprovalStage.HardwareEngineer && task.Assignee.Equals(actor, StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("只有本次电气图纸发布人员可以操作此发布包。");
    }

    public async Task QueueElectricalDrawingReleaseRetryAsync(ReleasePackage package, string actor, CancellationToken ct)
    {
        await RequireProjectWorkAsync(package.ProjectId, ct);
        await RequireReleaseScopeAsync(package.ProjectId, package.Scope, actor, "release.submit", ct);
        RequireElectricalDrawingPublisher(package, actor);
        await repository.QueueElectricalDrawingReleaseRetryAsync(package.Id, package.RowVersion, ct);
        await AuditAsync(actor, "release-package.retry", nameof(ReleasePackage), package.Id.ToString(), package.Number, ct);
    }

    private async Task<ReleasePackage> PublishElectricalDrawingReleaseAsync(
        ReleasePackage package, Project project, string actor, CancellationToken ct)
    {
        var archive = releaseDeliveryArchive ?? throw new PdmRuleException("电气图纸发布归档服务不可用，请联系管理员。");
        try
        {
            var publication = await publisher.PublishAsync(package, project, [], ct);
            var completed = package with { State = ReleasePackageState.Published, PublishedPath = publication.PublishedPath,
                PublishedAt = publication.PublishedAt ?? timeProvider.GetUtcNow() };
            await archive.ArchivePackageAsync(completed, project, actor, ct);
            await repository.MarkPublishedAsync(package.Id, publication.PublishedPath, completed.PublishedAt.Value, ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await repository.MarkPublishFailedAsync(package.Id, "电气图纸发布或归档失败，请检查文件与目录后重试。", ct);
            await AuditAsync(actor, "release-package.publish-failed", nameof(ReleasePackage), package.Id.ToString(), error.Message, ct);
            throw;
        }
        await AuditAsync(actor, "release-package.publish", nameof(ReleasePackage), package.Id.ToString(), package.Number, ct);
        if (projectPlanningService is not null)
            await projectPlanningService.TrySyncReleasedBomProgressAsync(project.Id, ct);
        return (await repository.FindReleasePackageAsync(package.Id, ct))!;
    }
}

public sealed record ElectricalDrawingReleasePanel(bool CanSubmit, bool CanReadSource,
    IReadOnlyList<ElectricalDrawingReleaseFile> Candidates, IReadOnlyList<ElectricalDrawingReleaseSummary> Packages);

public sealed record ElectricalDrawingReleaseSummary(Guid Id, string Number, string State, DateTimeOffset CreatedAt,
    DateTimeOffset? PublishedAt, int DrawingDocumentCount, string? ChangeReason, bool IsPublisher);
