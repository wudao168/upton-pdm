using System.Collections.Concurrent;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class InMemoryProjectFileRepository(TimeProvider timeProvider, IPdmRepository? projects = null) : IProjectFileRepository
{
    private readonly ConcurrentDictionary<Guid, ProjectFile> files = new();
    private readonly ConcurrentDictionary<Guid, ProjectFileVersion> versions = new();
    private readonly Dictionary<Guid, Guid> uploadProjects = [];
    private readonly Dictionary<(Guid Project, Guid File), long> galleryPins = [];
    private readonly Dictionary<(Guid Project, Guid Operation), GalleryReceipt> galleryReceipts = [];
    private long galleryPinSequence;

    public Task<IReadOnlyList<ProjectFile>> ListAsync(Guid rootProjectId, Guid? folderId, bool includeDeleted, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ProjectFile>>(files.Values.Where(item => item.RootProjectId == rootProjectId && (folderId is null || item.FolderId == folderId) && (includeDeleted || item.DeletedAt is null)).OrderBy(item => item.FileName).ToArray());
    public Task<ProjectFile?> FindAsync(Guid fileId, CancellationToken cancellationToken) => Task.FromResult(files.GetValueOrDefault(fileId));

    public Task<ProjectGalleryFilePage> ListGalleryMediaAsync(Guid projectId, Guid rootProjectId, Guid[] folderIds, string[] extensions,
        long offset, int limit, DateTimeOffset selectionAsOf, CancellationToken cancellationToken)
    {
        lock (files)
        {
            var result = GalleryFiles(rootProjectId, folderIds, extensions, selectionAsOf)
                .OrderByDescending(file => galleryPins.GetValueOrDefault((projectId, file.Id)))
                .ThenByDescending(file => file.UpdatedAt).ThenByDescending(file => file.Id).ToArray();
            var page = offset >= result.Length ? [] : result.Skip((int)offset).Take(limit).ToArray();
            return Task.FromResult(new ProjectGalleryFilePage(page, result.Length)
            {
                PinnedFileIds = page.Where(file => galleryPins.ContainsKey((projectId, file.Id))).Select(file => file.Id).ToHashSet()
            });
        }
    }

    public async Task<ProjectGalleryBatchResult> ApplyGalleryBatchAsync(ProjectGalleryBatch batch, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var live = projects is null ? null : await projects.ListProjectGalleryFoldersAsync(batch.ProjectId, actor, role, cancellationToken);
        var scope = live is null ? batch.VisibleFolders : GalleryFoldersStillInScope(live, batch);
        lock (files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fingerprint = batch.OperationId.HasValue ? batch.Fingerprint() : null;
            if (batch.OperationId is Guid receiptId && galleryReceipts.GetValueOrDefault((batch.ProjectId, receiptId)) is { } previous)
            {
                if (!previous.Actor.Equals(actor, StringComparison.OrdinalIgnoreCase) || previous.Fingerprint != fingerprint)
                    throw new PdmConflictException("该图库操作编号已使用，请重新选择后提交。");
                return previous.Result;
            }

            var ids = batch.FileIds?.ToHashSet();
            var excluded = batch.ExcludedIds.ToHashSet();
            var required = ProjectGalleryActions.RequiredFolderAccess(batch.Action);
            var actionFolders = batch.ActionFolders.ToHashSet();
            if (live is not null) actionFolders.IntersectWith(live.Where(folder => (folder.EffectiveAccess & required) == required).Select(folder => folder.Id));
            var selection = GalleryFiles(batch.RootProjectId, scope, batch.Extensions, batch.SelectionAsOf)
                .Where(file => (ids is null || ids.Contains(file.Id)) && !excluded.Contains(file.Id)).ToArray();
            var matched = selection.Where(file => actionFolders.Contains(file.FolderId)).OrderBy(file => file.UpdatedAt).ThenBy(file => file.Id).ToArray();
            var changed = 0;
            var now = timeProvider.GetUtcNow();
            foreach (var file in matched)
            {
                var pin = (batch.ProjectId, file.Id);
                switch (batch.Action)
                {
                    case ProjectGalleryAction.Pin:
                        if (galleryPins.TryAdd(pin, galleryPinSequence + 1)) { galleryPinSequence++; changed++; }
                        break;
                    case ProjectGalleryAction.Unpin:
                        if (galleryPins.Remove(pin)) changed++;
                        break;
                    case ProjectGalleryAction.Recycle:
                        if (projects is InMemoryPdmRepository memory)
                            memory.AppendAuditAsync(new(Guid.NewGuid(), now, actor, "project.file.delete", nameof(ProjectFile),
                                file.Id.ToString(), $"删除项目文件：{file.FileName}"), default).GetAwaiter().GetResult();
                        files[file.Id] = RecycleState(file, true, actor, now);
                        changed++;
                        break;
                }
            }

            var result = new ProjectGalleryBatchResult(matched.Length, changed, (batch.FileIds?.Length ?? selection.Length) - matched.Length);
            if (batch.OperationId is Guid operationId)
            {
                foreach (var expired in galleryReceipts.Where(entry => entry.Key.Project == batch.ProjectId && entry.Value.CommittedAt < now.AddDays(-2)).Take(100).ToArray())
                    galleryReceipts.Remove(expired.Key);
                galleryReceipts.Add((batch.ProjectId, operationId), new(actor, fingerprint!, result, now));
            }
            return result;
        }
    }

    private IEnumerable<ProjectFile> GalleryFiles(Guid root, Guid[] folders, string[] extensions, DateTimeOffset? asOf)
    {
        var visible = folders.ToHashSet();
        var formats = extensions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return files.Values.Where(file => file.RootProjectId == root && visible.Contains(file.FolderId) && file.DeletedAt is null
            && file.CurrentVersion is { DownloadOnly: false } version && formats.Contains(ProjectGalleryMedia.Extension(file.FileName))
            && (asOf is null || file.CreatedAt <= asOf && file.UpdatedAt <= asOf && version.UploadedAt <= asOf));
    }

    private static Guid[] GalleryFoldersStillInScope(IReadOnlyList<ProjectFolder> live, ProjectGalleryBatch batch)
    {
        var lookup = live.ToDictionary(folder => folder.Id);
        return batch.VisibleFolders.Where(id =>
        {
            var current = lookup.GetValueOrDefault(id);
            if (current is null || (current.EffectiveAccess & FolderAccess.View) == 0) return false;
            var seen = new HashSet<Guid>();
            while (current is not null && seen.Add(current.Id) && current.Purpose == ProjectFolderPurpose.Standard
                   && (current.TargetProjectId is null || current.TargetProjectId == batch.ProjectId)
                   && batch.FolderParents.TryGetValue(current.Id, out var parent) && current.ParentFolderId == parent)
            {
                if (current.IsSystem && current.FolderKey == ProjectGalleryMedia.FolderKey) return true;
                current = parent is Guid parentId ? lookup.GetValueOrDefault(parentId) : null;
            }
            return false;
        }).ToArray();
    }

    private sealed record GalleryReceipt(string Actor, string Fingerprint, ProjectGalleryBatchResult Result, DateTimeOffset CommittedAt);

    public Task<ProjectFile?> FindGalleryMediaAsync(Guid rootProjectId, Guid fileId, CancellationToken cancellationToken) =>
        Task.FromResult(files.GetValueOrDefault(fileId) is { DeletedAt: null } file && file.RootProjectId == rootProjectId ? file : null);
    public Task<IReadOnlyList<ProjectFileVersion>> ListVersionsAsync(Guid fileId, CancellationToken cancellationToken)
    {
        var downloadOnly = files.GetValueOrDefault(fileId)?.CurrentVersion?.DownloadOnly == true;
        return Task.FromResult<IReadOnlyList<ProjectFileVersion>>(versions.Values.Where(item => item.ProjectFileId == fileId)
            .OrderByDescending(item => item.VersionNumber).Select(item => downloadOnly ? item with { DownloadOnly = true } : item).ToArray());
    }

    public Task<ProjectFileVersion?> FindVersionAsync(Guid fileId, Guid versionId, CancellationToken cancellationToken)
    {
        if (!versions.TryGetValue(versionId, out var version) || version.ProjectFileId != fileId)
            return Task.FromResult<ProjectFileVersion?>(null);
        var downloadOnly = files.GetValueOrDefault(fileId)?.CurrentVersion?.DownloadOnly == true;
        return Task.FromResult<ProjectFileVersion?>(downloadOnly ? version with { DownloadOnly = true } : version);
    }

    public Task<IReadOnlyList<ProjectFile>> ListArchivedReleaseFilesAsync(Guid rootProjectId, Guid folderId, string releaseNumber, CancellationToken cancellationToken)
    {
        lock (files)
        {
            var comment = ReleaseArchiveFile.CommentFor(releaseNumber);
            var inFolder = files.Values.Where(file => file.RootProjectId == rootProjectId && file.FolderId == folderId && file.DeletedAt is null)
                .ToDictionary(file => file.Id);
            return Task.FromResult<IReadOnlyList<ProjectFile>>(versions.Values
                .Where(version => version.Comment == comment && inFolder.ContainsKey(version.ProjectFileId))
                .Select(version => inFolder[version.ProjectFileId] with { CurrentVersion = version }).ToArray());
        }
    }
    public Task<ProjectFile> AddVersionAsync(StoredProjectFileUpload upload, string actor, string? comment, CancellationToken cancellationToken) =>
        Task.FromResult(AddVersion(upload, actor, comment));

    public Task<ProjectFileUploadReceipt?> FindUploadReceiptAsync(Guid sessionId, string actor, CancellationToken cancellationToken)
    {
        lock (files)
        {
            if (uploadProjects.TryGetValue(sessionId, out var projectId) && versions.TryGetValue(sessionId, out var version)
                && version.UploadedBy.Equals(actor, StringComparison.OrdinalIgnoreCase) && files.TryGetValue(version.ProjectFileId, out var file))
                return Task.FromResult<ProjectFileUploadReceipt?>(new(projectId, file with { CurrentVersion = version }));
            return Task.FromResult<ProjectFileUploadReceipt?>(null);
        }
    }

    public async Task<ProjectFile> CommitUploadAsync(StoredProjectFileUpload upload, string actor, string? comment, CancellationToken cancellationToken)
    {
        var project = projects is null ? null : await projects.FindProjectAsync(upload.ProjectId, cancellationToken);
        var rootId = project?.RootProjectId ?? upload.ProjectId;
        lock (files)
        {
            var now = timeProvider.GetUtcNow();
            var file = FindActive(upload) ?? new ProjectFile(Guid.NewGuid(), rootId, upload.FolderId, upload.FileName, actor, now, actor, now, null, null);
            if (projects is InMemoryPdmRepository memoryProjects)
                memoryProjects.AppendAuditAsync(ProjectFileUploadReceipt.CreateAudit(upload, file.Id, actor, now), cancellationToken).GetAwaiter().GetResult();
            var saved = AddVersion(upload, rootId, file, actor, comment);
            uploadProjects.Add(upload.VersionId, upload.ProjectId);
            return saved;
        }
    }

    internal ProjectFile AddVersion(StoredProjectFileUpload upload, string actor, string? comment)
    {
        lock (files) return AddVersion(upload, upload.ProjectId, FindActive(upload), actor, comment);
    }

    internal (ProjectFile Workbook, ProjectFile? Evidence) AddFormVersions(Guid rootId, StoredProjectFileUpload workbook,
        StoredProjectFileUpload? evidence, ProjectFileFormSummary form, int expectedVersion, string actor)
    {
        lock (files)
        {
            var target = FindActive(workbook);
            var evidenceTarget = evidence is null ? null : FindActive(evidence);
            if (target?.Id != form.FileId || evidenceTarget?.Id != form.EvidenceFileId || NextVersion(target) != expectedVersion)
                throw new PdmConflictException("存档文件已变动或存在同名文件，请刷新后重试。");
            return (AddVersion(workbook, rootId, target, actor, form.Number),
                evidence is null ? null : AddVersion(evidence, rootId, evidenceTarget, actor, $"{form.Number} · 对应 Excel V{expectedVersion}"));
        }
    }

    private ProjectFile? FindActive(StoredProjectFileUpload upload) => files.Values.FirstOrDefault(item =>
        item.FolderId == upload.FolderId && item.DeletedAt is null && item.FileName.Equals(upload.FileName, StringComparison.OrdinalIgnoreCase));

    private int NextVersion(ProjectFile? file) => file is null ? 1 : versions.Values.Where(item => item.ProjectFileId == file.Id)
        .Select(item => item.VersionNumber).DefaultIfEmpty().Max() + 1;

    private ProjectFile AddVersion(StoredProjectFileUpload upload, Guid rootId, ProjectFile? file, string actor, string? comment)
    {
        var now = timeProvider.GetUtcNow();
        file ??= new ProjectFile(Guid.NewGuid(), rootId, upload.FolderId, upload.FileName, actor, now, actor, now, null, null);
        var version = new ProjectFileVersion(upload.VersionId, file.Id, NextVersion(file), upload.FileName, upload.StorageRoot, upload.RelativePath, upload.Length, upload.Sha256, actor, upload.StoredAt, comment)
        { DownloadOnly = upload.DownloadOnly || file.CurrentVersion?.DownloadOnly == true };
        versions[version.Id] = version;
        file = file with { UpdatedBy = actor, UpdatedAt = now, CurrentVersion = version };
        files[file.Id] = file;
        return file;
    }
    public Task<ProjectFile> RenameAsync(Guid fileId, string fileName, string actor, CancellationToken cancellationToken) => Update(fileId, item => item with { FileName = fileName, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() });
    public Task<ProjectFile> UpdateDescriptionAsync(Guid fileId, string? description, string actor, CancellationToken cancellationToken) => Update(fileId, item => item with { Description = description, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() });
    public Task<ProjectFile> MoveAsync(Guid fileId, Guid folderId, string actor, CancellationToken cancellationToken) => Update(fileId, item => item with { FolderId = folderId, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() });
    public Task<ProjectFile> SetDeletedAsync(Guid fileId, bool deleted, string actor, CancellationToken cancellationToken) =>
        Update(fileId, item => RecycleState(item, deleted, actor, timeProvider.GetUtcNow()));

    private static ProjectFile RecycleState(ProjectFile item, bool deleted, string actor, DateTimeOffset now) =>
        item with { DeletedAt = deleted ? now : null, DeletedBy = deleted ? actor : null, UpdatedBy = actor, UpdatedAt = now };
    public Task<bool> FolderHasFilesAsync(Guid folderId, CancellationToken cancellationToken) => Task.FromResult(files.Values.Any(item => item.FolderId == folderId));
    public Task<int> ArchiveReleaseAsync(
        Guid rootProjectId,
        Guid folderId,
        string storageRoot,
        string releaseNumber,
        IReadOnlyList<ReleaseArchiveFile> archiveFiles,
        string actor,
        DateTimeOffset releasedAt,
        CancellationToken cancellationToken)
    {
        lock (files)
        {
            var archived = 0;
            foreach (var entry in archiveFiles)
            {
                var file = files.Values.FirstOrDefault(item => item.FolderId == folderId && item.DeletedAt is null && item.FileName.Equals(entry.FileName, StringComparison.OrdinalIgnoreCase));
                if (file is not null && versions.Values.Any(item => item.ProjectFileId == file.Id
                    && item.StorageRoot.Equals(storageRoot, StringComparison.OrdinalIgnoreCase)
                    && item.StorageRelativePath.Equals(entry.StorageRelativePath, StringComparison.OrdinalIgnoreCase)
                    && item.Sha256.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))) continue;
                var now = timeProvider.GetUtcNow();
                file ??= new ProjectFile(Guid.NewGuid(), rootProjectId, folderId, entry.FileName, actor, now, actor, now, null, null);
                var number = versions.Values.Where(item => item.ProjectFileId == file.Id).Select(item => item.VersionNumber).DefaultIfEmpty().Max() + 1;
                var version = new ProjectFileVersion(Guid.NewGuid(), file.Id, number, entry.FileName, storageRoot, entry.StorageRelativePath, entry.FileLength, entry.Sha256, actor, releasedAt, ReleaseArchiveFile.CommentFor(releaseNumber));
                versions[version.Id] = version;
                files[file.Id] = file with { UpdatedBy = actor, UpdatedAt = now,
                    CurrentVersion = file.CurrentVersion is { } current && current.UploadedAt > releasedAt ? current : version };
                archived++;
            }
            return Task.FromResult(archived);
        }
    }
    public Task<IReadOnlyList<ProjectFileVersion>> PurgeDeletedBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        lock (files)
        {
            var fileIds = files.Values.Where(item => item.DeletedAt < cutoff).Select(item => item.Id).ToHashSet();
            var removed = versions.Values.Where(item => fileIds.Contains(item.ProjectFileId)).ToArray();
            foreach (var version in removed)
            {
                versions.TryRemove(version.Id, out _);
                uploadProjects.Remove(version.Id);
            }
            foreach (var id in fileIds) files.TryRemove(id, out _);
            return Task.FromResult<IReadOnlyList<ProjectFileVersion>>(removed);
        }
    }
    private Task<ProjectFile> Update(Guid id, Func<ProjectFile, ProjectFile> update)
    {
        if (!files.TryGetValue(id, out var file)) throw new PdmNotFoundException("项目文件不存在。");
        var saved = update(file);
        if (files.Values.Any(item => item.Id != id && item.FolderId == saved.FolderId && item.DeletedAt is null && item.FileName.Equals(saved.FileName, StringComparison.OrdinalIgnoreCase))) throw new PdmConflictException("目标目录已存在同名文件。");
        files[id] = saved;
        return Task.FromResult(saved);
    }
}
