using System.Security.Cryptography;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class ProjectFileService(
    IPdmRepository repository,
    IProjectFileRepository files,
    IProjectFileStorage storage,
    TimeProvider timeProvider,
    IServerStoragePaths? paths = null)
{
    private static readonly SemaphoreSlim SpreadsheetPreviewSlots = new(2);

    public async Task<IReadOnlyList<ProjectFile>> ListAsync(Guid projectId, Guid? folderId, bool includeDeleted, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var folders = await VisibleFoldersAsync(projectId, actor, role, cancellationToken);
        if (folderId is Guid id) RequireFolder(folders, id, FolderAccess.View);
        var rootId = folders.First().RootProjectId;
        var result = await files.ListAsync(rootId, folderId, includeDeleted, cancellationToken);
        var visible = folders.Where(item => Has(item, FolderAccess.View)).Select(item => item.Id).ToHashSet();
        var presales = ProjectApplicationPresales.FolderIds(folders);
        return result.Where(item => visible.Contains(item.FolderId)).Select(item =>
            presales.Contains(item.FolderId) && item.CurrentVersion is { DownloadOnly: false } version
                ? item with { CurrentVersion = version with { DownloadOnly = true } }
                : item).ToArray();
    }

    internal async Task<(Guid FolderId, IReadOnlyList<ProjectFile> Files)> ListArchivedReleaseFilesAsync(Guid projectId,
        string folderKey, string releaseNumber, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var folders = await VisibleFoldersAsync(projectId, actor, role, cancellationToken);
        var folder = folders.FirstOrDefault(item => item.IsSystem && item.Purpose == ProjectFolderPurpose.Release && item.FolderKey == folderKey);
        if (folder is null || !Has(folder, FolderAccess.View)) throw new UnauthorizedAccessException("当前账号无权查看电气发布目录。");
        return (folder.Id, await files.ListArchivedReleaseFilesAsync(folder.RootProjectId, folder.Id, releaseNumber, cancellationToken));
    }

    public async Task<ProjectFolder> CreateFolderAsync(Guid projectId, Guid parentFolderId, string name, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var folders = await VisibleFoldersAsync(projectId, actor, role, cancellationToken);
        var parent = RequireBusinessFolder(folders, parentFolderId, FolderAccess.Edit);
        var folder = await repository.CreateProjectFolderAsync(projectId, parent.Id, NormalizeName(name, "文件夹名称"), cancellationToken);
        await AuditAsync(actor, "project.folder.create", nameof(ProjectFolder), folder.Id, $"新建文件夹：{folder.Name}", cancellationToken);
        return folder;
    }

    public async Task<ProjectFolder> RenameFolderAsync(Guid projectId, Guid folderId, string name, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var folders = await VisibleFoldersAsync(projectId, actor, role, cancellationToken);
        var folder = RequireBusinessFolder(folders, folderId, FolderAccess.Edit);
        if (folder.IsSystem) throw new PdmRuleException("系统预置目录不能重命名。");
        var saved = await repository.RenameProjectFolderAsync(projectId, folderId, NormalizeName(name, "文件夹名称"), cancellationToken);
        await AuditAsync(actor, "project.folder.rename", nameof(ProjectFolder), folderId, $"重命名文件夹：{folder.Name} -> {saved.Name}", cancellationToken);
        return saved;
    }

    public async Task<ProjectFolder> MoveFolderAsync(Guid projectId, Guid folderId, Guid parentFolderId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var folders = await VisibleFoldersAsync(projectId, actor, role, cancellationToken);
        var folder = RequireBusinessFolder(folders, folderId, FolderAccess.Edit);
        RequireBusinessFolder(folders, parentFolderId, FolderAccess.Edit);
        if (folder.IsSystem) throw new PdmRuleException("系统预置目录不能移动。");
        var saved = await repository.MoveProjectFolderAsync(projectId, folderId, parentFolderId, cancellationToken);
        await AuditAsync(actor, "project.folder.move", nameof(ProjectFolder), folderId, $"移动文件夹：{folder.Name}", cancellationToken);
        return saved;
    }

    public async Task DeleteFolderAsync(Guid projectId, Guid folderId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var folders = await VisibleFoldersAsync(projectId, actor, role, cancellationToken);
        var folder = RequireBusinessFolder(folders, folderId, FolderAccess.Delete);
        if (folder.IsSystem) throw new PdmRuleException("系统预置目录不能删除。");
        if (folders.Any(item => item.ParentFolderId == folderId) || await files.FolderHasFilesAsync(folderId, cancellationToken))
            throw new PdmConflictException("只能删除没有子目录和文件的空文件夹。");
        await repository.DeleteProjectFolderAsync(projectId, folderId, cancellationToken);
        await AuditAsync(actor, "project.folder.delete", nameof(ProjectFolder), folderId, $"删除空文件夹：{folder.Name}", cancellationToken);
    }

    public async Task<ProjectFileUploadSession> StartUploadAsync(Guid projectId, Guid folderId, string fileName, long totalLength, string sha256, string actor, UserRole role, CancellationToken cancellationToken, bool electricalDrawings = false)
    {
        var downloadOnly = await RequireUploadAccessAsync(projectId, folderId, actor, role, cancellationToken, electricalDrawings);
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var root = string.IsNullOrWhiteSpace(paths?.ProjectFileRoot) ? settings.VaultRoot : paths.ProjectFileRoot;
        return await storage.StartAsync(projectId, folderId, NormalizeName(fileName, "文件名"), totalLength, sha256, root, actor, cancellationToken, downloadOnly);
    }

    public async Task<ProjectFileUploadSession> WriteChunkAsync(Guid sessionId, int chunkIndex, Stream content, string actor, CancellationToken cancellationToken)
    {
        await using var uploadLock = await storage.LockUploadAsync(sessionId, cancellationToken);
        return await storage.WriteChunkAsync(sessionId, chunkIndex, content, actor, cancellationToken);
    }

    public async Task<ProjectFile> CompleteUploadAsync(Guid sessionId, string? comment, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await using var uploadLock = await storage.LockUploadAsync(sessionId, cancellationToken);
        var receipt = storage.UploadMayHaveReceipt(sessionId)
            ? await files.FindUploadReceiptAsync(sessionId, actor, cancellationToken) : null;
        if (receipt is not null)
        {
            await RequireUploadAccessAsync(receipt.ProjectId, receipt.File.FolderId, actor, role, cancellationToken);
            await RemoveCompletedSessionAsync(sessionId, actor);
            return receipt.File;
        }

        var upload = await storage.StageUploadAsync(sessionId, actor, cancellationToken);
        var presales = await RequireUploadAccessAsync(upload.ProjectId, upload.FolderId, actor, role, cancellationToken);
        if (upload.DownloadOnly && !presales) throw new PdmConflictException("售前资料目录已移动，请在正确目录重新上传。");
        var saved = await files.CommitUploadAsync(upload with { DownloadOnly = presales }, actor, comment?.Trim(), cancellationToken);
        await RemoveCompletedSessionAsync(sessionId, actor);
        return saved;
    }

    public async Task CancelUploadAsync(Guid sessionId, string actor, CancellationToken cancellationToken)
    {
        await using var uploadLock = await storage.LockUploadAsync(sessionId, cancellationToken);
        if (storage.UploadMayHaveReceipt(sessionId) && await files.FindUploadReceiptAsync(sessionId, actor, cancellationToken) is not null)
        {
            await RemoveCompletedSessionAsync(sessionId, actor);
            return;
        }
        await storage.CancelAsync(sessionId, actor, cancellationToken, discardStagedUpload: true);
    }

    private async Task<bool> RequireUploadAccessAsync(Guid projectId, Guid folderId, string actor, UserRole role, CancellationToken ct, bool? electricalDrawings = null)
    {
        var folders = await VisibleFoldersAsync(projectId, actor, role, ct);
        var folder = RequireFolder(folders, folderId, FolderAccess.Upload);
        var isElectrical = folder is { Purpose: ProjectFolderPurpose.ElectricalRoot, IsSystem: true };
        if (electricalDrawings is bool expected && expected != isElectrical)
            throw new PdmRuleException("上传入口与目标目录不匹配，请重新选择目录。");
        if (isElectrical)
        {
            if (projectId != folder.RootProjectId || !Has(folder, FolderAccess.View))
                throw new UnauthorizedAccessException("当前账号无权上传到该主项目的电气图纸目录。");
            await ProjectPermissionPolicy.RequireAsync(repository, folder.RootProjectId, actor, role, PermissionCodes.ElectricalDrawingUpload, ct);
            return false;
        }

        if (folder.Purpose != ProjectFolderPurpose.Standard)
            throw new PdmRuleException("受控图档和发布目录不能通过网页维护普通文件。");
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, "project.file.upload", ct);
        return ProjectApplicationPresales.FolderIds(folders).Contains(folderId);
    }

    public static async Task<IReadOnlyList<ProjectFolder>> ApplyElectricalDrawingUploadCapabilityAsync(
        IPdmRepository repository, IReadOnlyList<ProjectFolder> folders, string actor, UserRole role, CancellationToken ct)
    {
        var electrical = folders.FirstOrDefault(folder => folder is { Purpose: ProjectFolderPurpose.ElectricalRoot, IsSystem: true });
        if (electrical is null || !Has(electrical, FolderAccess.View | FolderAccess.Upload)
            || !await ProjectPermissionPolicy.CanAsync(repository, electrical.RootProjectId, actor, role, PermissionCodes.ElectricalDrawingUpload, ct))
            return folders;
        return folders.Select(folder => folder.Id == electrical.Id ? folder with { CanUploadElectricalDrawings = true } : folder).ToArray();
    }

    private async Task RemoveCompletedSessionAsync(Guid sessionId, string actor)
    {
        try { await storage.CancelAsync(sessionId, actor, CancellationToken.None); }
        catch (PdmNotFoundException) { }
    }

    internal async Task<StoredProjectFileUpload> PrepareGeneratedFileAsync(Guid projectId, Guid folderId, string name,
        byte[] content, string actor, UserRole role, CancellationToken ct)
    {
        var upload = await StartUploadAsync(projectId, folderId, name, content.LongLength,
            Convert.ToHexString(SHA256.HashData(content)), actor, role, ct);
        try
        {
            for (var offset = 0; offset < content.Length; offset += upload.ChunkSize)
            {
                using var chunk = new MemoryStream(content, offset, Math.Min(upload.ChunkSize, content.Length - offset), writable: false);
                await storage.WriteChunkAsync(upload.Id, offset / upload.ChunkSize, chunk, actor, ct);
            }
            return await storage.CompleteAsync(upload.Id, actor, ct);
        }
        catch
        {
            try { await storage.CancelAsync(upload.Id, actor, CancellationToken.None); }
            catch (PdmNotFoundException) { }
            throw;
        }
    }

    internal Task DiscardGeneratedFileAsync(StoredProjectFileUpload upload) => storage.DiscardAsync(upload, CancellationToken.None);

    public async Task<IReadOnlyList<ProjectFileVersion>> ListVersionsAsync(Guid projectId, Guid fileId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var file = await RequireFileAsync(projectId, fileId, actor, role, FolderAccess.View, cancellationToken);
        return await files.ListVersionsAsync(file.Id, cancellationToken);
    }

    public async Task<ProjectFileDownload> OpenDownloadAsync(Guid projectId, Guid fileId, Guid? versionId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var (file, folders) = await RequireFileAccessAsync(projectId, fileId, actor, role, FolderAccess.Download, cancellationToken);
        if (file.DeletedAt is not null) throw new PdmConflictException("回收站文件需恢复后才能下载。");
        var version = versionId is Guid id ? await files.FindVersionAsync(fileId, id, cancellationToken) : file.CurrentVersion;
        if (version is null) throw new PdmNotFoundException("文件版本不存在。");
        if (!version.DownloadOnly && ProjectApplicationPresales.FolderIds(folders).Contains(file.FolderId))
            version = version with { DownloadOnly = true };
        return await OpenContentAsync(file, version, actor, preview: false, cancellationToken);
    }

    public async Task<(ProjectFileDownload File, string ContentType)> OpenPreviewAsync(Guid projectId, Guid fileId, Guid? versionId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var (file, version) = await RequirePreviewAsync(projectId, fileId, versionId, actor, role, cancellationToken);
        var contentType = Path.GetExtension(version.FileName).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif",
            ".webp" => "image/webp", ".bmp" => "image/bmp",
            ".mp4" => "video/mp4", ".webm" => "video/webm", ".ogv" => "video/ogg", ".mov" => "video/quicktime",
            ".txt" or ".csv" or ".md" => "text/plain; charset=utf-8",
            _ => throw new PdmRuleException("此文件格式暂不支持在线预览。")
        };
        return (await OpenContentAsync(file, version, actor, preview: true, cancellationToken), contentType);
    }

    public async Task<ProjectSpreadsheetPreview> ReadSpreadsheetPreviewAsync(Guid projectId, Guid fileId, Guid? versionId,
        Guid? expectedVersionId, int sheet, int firstRow, int firstColumn, string actor, UserRole role, CancellationToken ct)
    {
        var (file, version) = await RequirePreviewAsync(projectId, fileId, versionId, actor, role, ct);
        if (!string.Equals(Path.GetExtension(version.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("此文件格式不支持 Excel 在线预览。");
        if (expectedVersionId.HasValue && expectedVersionId != version.Id)
            throw new PdmConflictException("文件版本已更新，请重新打开预览。");
        if (version.FileLength > ProjectSpreadsheetReader.MaximumFileBytes)
            throw new PdmRuleException("此 Excel 文件超过在线预览大小上限（24 MB）。");
        await SpreadsheetPreviewSlots.WaitAsync(ct);
        ProjectSpreadsheetPreview preview;
        try
        {
            await using var content = await storage.OpenVerifiedMediaAsync(version, ct);
            preview = ProjectSpreadsheetReader.Read(content, sheet, firstRow, firstColumn, ct);
        }
        finally { SpreadsheetPreviewSlots.Release(); }
        await AuditAsync(actor, "project.file.preview", nameof(ProjectFile), file.Id,
            $"预览项目文件：{version.FileName} · V{version.VersionNumber}", ct);
        return preview;
    }

    private async Task<(ProjectFile File, ProjectFileVersion Version)> RequirePreviewAsync(Guid projectId, Guid fileId,
        Guid? versionId, string actor, UserRole role, CancellationToken ct)
    {
        var (file, folders) = await RequireFileAccessAsync(projectId, fileId, actor, role, FolderAccess.View, ct);
        if (file.DeletedAt is not null) throw new PdmConflictException("回收站文件需恢复后才能预览。");
        if (versionId.HasValue && !folders.Any(folder => folder.Id == file.FolderId && folder.IsSystem
            && folder.FolderKey == ReleaseDeliveryArchiveService.ElectricalReleaseFolderKey))
            throw new PdmRuleException("仅电气发布目录支持按归档版本预览图纸。");
        var version = (versionId is Guid id ? await files.FindVersionAsync(fileId, id, ct) : file.CurrentVersion)
            ?? throw new PdmNotFoundException("文件版本不存在。");
        if (version.DownloadOnly || ProjectApplicationPresales.FolderIds(folders).Contains(file.FolderId))
            throw new PdmRuleException("售前资料只提供原件下载。");
        return (file, version);
    }

    private async Task<ProjectFileDownload> OpenContentAsync(ProjectFile file, ProjectFileVersion version, string actor,
        bool preview, CancellationToken cancellationToken)
    {
        await storage.VerifyAsync(version, cancellationToken);
        var content = await storage.OpenReadAsync(version, cancellationToken);
        try
        {
            await AuditAsync(actor, preview ? "project.file.preview" : "project.file.download", nameof(ProjectFile), file.Id,
                $"{(preview ? "预览" : "下载")}项目文件：{version.FileName} · V{version.VersionNumber}", cancellationToken);
            return new(file, version, content);
        }
        catch
        {
            await content.DisposeAsync();
            throw;
        }
    }

    public async Task<ProjectFile> RenameAsync(Guid projectId, Guid fileId, string fileName, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var file = await RequireFileAsync(projectId, fileId, actor, role, FolderAccess.Edit, cancellationToken);
        var normalized = NormalizeName(fileName, "文件名");
        if (!string.Equals(Path.GetExtension(file.FileName), Path.GetExtension(normalized), StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("重命名不能改变文件扩展名。");
        var saved = await files.RenameAsync(fileId, normalized, actor, cancellationToken);
        await AuditAsync(actor, "project.file.rename", nameof(ProjectFile), fileId, $"重命名文件：{file.FileName} -> {saved.FileName}", cancellationToken);
        return saved;
    }

    public async Task<ProjectFile> UpdateDescriptionAsync(Guid projectId, Guid fileId, string? description, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var file = await RequireFileAsync(projectId, fileId, actor, role, FolderAccess.Edit, cancellationToken);
        var value = description?.Trim();
        if (value?.Length > 500) throw new PdmRuleException("文件说明不能超过500个字符。");
        var saved = await files.UpdateDescriptionAsync(fileId, string.IsNullOrWhiteSpace(value) ? null : value, actor, cancellationToken);
        await AuditAsync(actor, "project.file.description.update", nameof(ProjectFile), fileId, $"更新项目文件说明：{file.FileName}", cancellationToken);
        return saved;
    }

    public async Task<ProjectFile> MoveAsync(Guid projectId, Guid fileId, Guid folderId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var file = await RequireFileAsync(projectId, fileId, actor, role, FolderAccess.Edit, cancellationToken);
        var folders = await VisibleFoldersAsync(projectId, actor, role, cancellationToken);
        RequireBusinessFolder(folders, folderId, FolderAccess.Edit);
        var saved = await files.MoveAsync(fileId, folderId, actor, cancellationToken);
        await AuditAsync(actor, "project.file.move", nameof(ProjectFile), fileId, $"移动文件：{file.FileName}", cancellationToken);
        return saved;
    }

    public async Task<ProjectFile> SetDeletedAsync(Guid projectId, Guid fileId, bool deleted, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var file = await RequireFileAsync(projectId, fileId, actor, role, FolderAccess.Delete, cancellationToken);
        var saved = await files.SetDeletedAsync(fileId, deleted, actor, cancellationToken);
        await AuditAsync(actor, deleted ? "project.file.delete" : "project.file.restore", nameof(ProjectFile), fileId, $"{(deleted ? "删除" : "恢复")}项目文件：{file.FileName}", cancellationToken);
        return saved;
    }

    private async Task<ProjectFile> RequireFileAsync(Guid projectId, Guid fileId, string actor, UserRole role, FolderAccess access, CancellationToken cancellationToken) =>
        (await RequireFileAccessAsync(projectId, fileId, actor, role, access, cancellationToken)).File;

    private async Task<(ProjectFile File, IReadOnlyList<ProjectFolder> Folders)> RequireFileAccessAsync(
        Guid projectId, Guid fileId, string actor, UserRole role, FolderAccess access, CancellationToken cancellationToken)
    {
        var file = await files.FindAsync(fileId, cancellationToken) ?? throw new PdmNotFoundException("项目文件不存在。");
        var folders = await VisibleFoldersAsync(projectId, actor, role, cancellationToken);
        var folder = RequireFolder(folders, file.FolderId, access);
        if (file.RootProjectId != folder.RootProjectId) throw new PdmNotFoundException("项目文件不存在。");
        return (file, folders);
    }

    private async Task<IReadOnlyList<ProjectFolder>> VisibleFoldersAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) throw new UnauthorizedAccessException("无权访问该项目内容。");
        var folders = await repository.ListProjectFoldersAsync(projectId, actor, role, cancellationToken);
        if (folders.Count == 0) throw new PdmNotFoundException("项目文件夹不存在。");
        return folders;
    }

    private static ProjectFolder RequireFolder(IReadOnlyList<ProjectFolder> folders, Guid folderId, FolderAccess access)
    {
        var folder = folders.FirstOrDefault(item => item.Id == folderId) ?? throw new PdmNotFoundException("项目文件夹不存在。");
        if (!Has(folder, access)) throw new UnauthorizedAccessException("当前目录权限不足。");
        return folder;
    }

    private static ProjectFolder RequireBusinessFolder(IReadOnlyList<ProjectFolder> folders, Guid folderId, FolderAccess access)
    {
        var folder = RequireFolder(folders, folderId, access);
        if (folder.Purpose != ProjectFolderPurpose.Standard) throw new PdmRuleException("受控图档和发布目录不能通过网页维护普通文件。");
        return folder;
    }

    private static bool Has(ProjectFolder folder, FolderAccess access) => (folder.EffectiveAccess & access) == access;

    internal static string NormalizeName(string value, string field)
    {
        var name = value?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
            throw new PdmRuleException($"{field}无效或包含非法字符。");
        return name;
    }

    private Task AuditAsync(string actor, string action, string entityType, Guid id, string details, CancellationToken cancellationToken) =>
        repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, action, entityType, id.ToString(), details), cancellationToken);
}
