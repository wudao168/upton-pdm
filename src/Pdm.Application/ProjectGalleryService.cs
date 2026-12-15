using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProjectGalleryItem(Guid Id, Guid VersionId, string FileName, string? Description, string Kind,
    string ContentType, long FileLength, DateTimeOffset UploadedAt, string FolderPath, bool? HasThumbnail, bool CanRename, bool CanDelete)
{
    public bool IsPinned { get; init; }
    public bool CanPin { get; init; }
}

public sealed record ProjectGalleryPage(Guid? FolderId, string? FolderName, IReadOnlyList<ProjectGalleryItem> Items, int Page,
    int PageSize, int Total)
{
    public DateTimeOffset? MediaExpiresAt { get; init; }
    public DateTimeOffset SelectionAsOf { get; init; }
    public bool CanPin { get; init; }
    public bool CanBatchRecycle { get; init; }
    public bool CanUpload { get; init; }
    public long? MaxUploadBytes { get; init; }
    public IReadOnlyList<string> AcceptedUploadExtensions { get; init; } = [];
}

public sealed record ProjectGalleryContent(ProjectFileVersion Version, string ContentType, Stream Stream);
public sealed record ProjectGalleryThumbnail(byte[] Bytes, string ContentType);

public sealed record ProjectGalleryFilePage(IReadOnlyList<ProjectFile> Files, int Total)
{
    public IReadOnlySet<Guid> PinnedFileIds { get; init; } = new HashSet<Guid>();
}

public enum ProjectGalleryAction { Pin, Unpin, Recycle }
public static class ProjectGalleryActions
{
    public static FolderAccess RequiredFolderAccess(ProjectGalleryAction action) =>
        action == ProjectGalleryAction.Recycle ? FolderAccess.Delete : FolderAccess.View;
}

public sealed record ProjectGallerySelection(IReadOnlyList<Guid>? FileIds = null, bool AllMatching = false,
    IReadOnlyList<Guid>? ExcludedIds = null, string? Kind = null, DateTimeOffset? SelectionAsOf = null, Guid? OperationId = null);
public sealed record ProjectGalleryBatchResult(int Matched, int Changed, int Skipped);
public sealed record ProjectGalleryBatch(Guid ProjectId, Guid RootProjectId, ProjectGalleryAction Action, Guid[] VisibleFolders,
    Guid[] ActionFolders, string[] Extensions, Guid[]? FileIds, Guid[] ExcludedIds, DateTimeOffset? SelectionAsOf, Guid? OperationId,
    IReadOnlyDictionary<Guid, Guid?> FolderParents)
{
    public string Fingerprint() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { Action, Extensions, FileIds, ExcludedIds, SelectionAsOf = SelectionAsOf?.UtcTicks })));
}

public static class ProjectGalleryMedia
{
    public const string FolderKey = "media";
    public const long ImageThumbnailSourceLimit = 64 * 1024 * 1024;
    private static readonly IReadOnlyDictionary<string, string> Types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg", ["png"] = "image/png", ["gif"] = "image/gif", ["webp"] = "image/webp", ["bmp"] = "image/bmp",
        ["mp4"] = "video/mp4", ["m4v"] = "video/mp4", ["mov"] = "video/quicktime", ["webm"] = "video/webm", ["ogv"] = "video/ogg",
        ["avi"] = "video/x-msvideo", ["mkv"] = "video/x-matroska"
    };

    public static string Extension(string fileName) => Path.GetExtension(fileName).TrimStart('.');
    public static string? ContentType(string fileName) => Types.GetValueOrDefault(Extension(fileName));
    public static string Kind(string contentType) => contentType.StartsWith("image/", StringComparison.Ordinal) ? "image" : "video";
    public static string[] Extensions(string? kind) => Types.Where(item => kind is null || Kind(item.Value) == kind).Select(item => item.Key).ToArray();
}

public sealed class ProjectGalleryService(IPdmRepository repository, IProjectFileRepository files, IProjectFileStorage storage, TimeProvider timeProvider)
{
    private const string Recycle = "project.file.recycle";
    private const int MaximumSelectedIds = 2000;

    public async Task<ProjectGalleryPage> ListAsync(Guid projectId, int page, int pageSize, string? kind,
        string actor, UserRole role, CancellationToken ct)
    {
        ValidateKind(kind);
        if (page < 1 || pageSize is < 1 or > 60) throw new PdmRuleException("图库分页范围无效。");
        var (root, folders, grant, _) = await ReadFoldersAsync(projectId, actor, role, ct);
        var selectionAsOf = timeProvider.GetUtcNow();
        var showRoot = root is not null && folders.ContainsKey(root.Id);
        if (root is null || folders.Count == 0) return new(null, null, [], page, pageSize, 0) { SelectionAsOf = selectionAsOf };

        var canMaintain = grant.Allows(ProjectCenterPermissions.Tab("files")) && grant.Allows(ProjectCenterPermissions.Write);
        var canRename = canMaintain && grant.Allows("project.file.rename");
        var canDelete = CanPerform(grant, ProjectGalleryAction.Recycle);
        var canPin = CanPerform(grant, ProjectGalleryAction.Pin);
        var canUpload = showRoot && canMaintain && grant.Allows("project.file.upload") && folders[root.Id].Allows(FolderAccess.Upload);

        var result = await files.ListGalleryMediaAsync(projectId, root.RootProjectId, folders.Keys.ToArray(), ProjectGalleryMedia.Extensions(kind), (long)(page - 1) * pageSize, pageSize, selectionAsOf, ct);
        var items = result.Files.Select(file =>
        {
            var version = file.CurrentVersion!;
            var type = ProjectGalleryMedia.ContentType(version.FileName)!;
            var mediaKind = ProjectGalleryMedia.Kind(type);
            var folder = folders[file.FolderId];
            return new ProjectGalleryItem(file.Id, version.Id, file.FileName, file.Description, mediaKind, type,
                version.FileLength, version.UploadedAt, folder.Path,
                mediaKind == "image" && version.FileLength > ProjectGalleryMedia.ImageThumbnailSourceLimit ? false : null,
                canRename && folder.Allows(FolderAccess.Edit), canDelete && folder.Allows(FolderAccess.Delete))
            {
                IsPinned = result.PinnedFileIds.Contains(file.Id),
                CanPin = canPin
            };
        }).ToArray();
        return new(showRoot ? root.Id : null, showRoot ? root.Name : null, items, page, pageSize, result.Total)
        {
            CanUpload = canUpload,
            SelectionAsOf = selectionAsOf,
            CanPin = canPin,
            CanBatchRecycle = canDelete && folders.Values.Any(folder => folder.Allows(FolderAccess.Delete)),
            MaxUploadBytes = canUpload ? storage.MaximumUploadBytes : null,
            AcceptedUploadExtensions = canUpload ? ProjectGalleryMedia.Extensions(null).Select(extension => "." + extension)
                .Where(storage.AcceptsUploadExtension).ToArray() : []
        };
    }

    public async Task<ProjectGalleryBatchResult> ApplyAsync(Guid projectId, ProjectGalleryAction action, ProjectGallerySelection selection,
        string actor, UserRole role, CancellationToken ct)
    {
        ValidateKind(selection.Kind);
        var ids = selection.FileIds ?? [];
        var excluded = selection.ExcludedIds ?? [];
        if (ids.Count > MaximumSelectedIds || excluded.Count > MaximumSelectedIds)
            throw new PdmRuleException("单次提交最多选择或排除 2000 项，请用按筛选全选或分批操作。");
        if (ids.Contains(Guid.Empty) || excluded.Contains(Guid.Empty) || selection.OperationId == Guid.Empty)
            throw new PdmRuleException("图库选择中包含无效标识，请重新选择。");
        if (selection.AllMatching ? ids.Count > 0 || selection.SelectionAsOf is null || selection.SelectionAsOf > timeProvider.GetUtcNow()
            : ids.Count == 0 || excluded.Count > 0 || selection.SelectionAsOf is not null)
            throw new PdmRuleException("图库选择已失效，请重新选择要处理的文件。");

        var (root, folders, grant, folderParents) = await ReadFoldersAsync(projectId, actor, role, ct);
        if (!CanPerform(grant, action)) throw new UnauthorizedAccessException("当前账号没有该项目的图库操作权限。");
        var requested = selection.AllMatching ? null : ids.Distinct().Order().ToArray();
        if (root is null || folders.Count == 0) return new(0, 0, requested?.Length ?? 0);
        var visible = folders.Keys.ToArray();
        var allowed = action == ProjectGalleryAction.Recycle
            ? folders.Where(entry => entry.Value.Allows(FolderAccess.Delete)).Select(entry => entry.Key).ToArray()
            : visible;
        return await files.ApplyGalleryBatchAsync(new(projectId, root.RootProjectId, action, visible, allowed,
            ProjectGalleryMedia.Extensions(selection.Kind), requested, excluded.Distinct().Order().ToArray(), selection.SelectionAsOf, selection.OperationId, folderParents), actor, role, ct);
    }

    private static bool CanPerform(AuthorizationPolicy.ProjectGrantSnapshot grant, ProjectGalleryAction action) =>
        action == ProjectGalleryAction.Recycle
            ? grant.Allows(ProjectCenterPermissions.Write) && grant.Allows(ProjectCenterPermissions.Tab("files")) && grant.Allows(Recycle)
            : grant.Allows(PermissionCodes.ProjectGalleryPin);

    private static void ValidateKind(string? kind)
    {
        if (kind is not (null or "image" or "video")) throw new PdmRuleException("图库类型必须是图片或视频。");
    }

    public async Task<ProjectGalleryContent> OpenOriginalAsync(Guid projectId, Guid fileId, Guid versionId, string actor,
        UserRole role, CancellationToken ct)
    {
        var (version, type) = await RequireMediaAsync(projectId, fileId, versionId, actor, role, ct);
        return new(version, type, await storage.OpenVerifiedMediaAsync(version, ct));
    }

    public async Task<ProjectGalleryThumbnail?> ReadThumbnailAsync(Guid projectId, Guid fileId, Guid versionId, string actor,
        UserRole role, CancellationToken ct)
    {
        var (version, type) = await RequireMediaAsync(projectId, fileId, versionId, actor, role, ct);
        return await storage.ReadMediaThumbnailAsync(version, type, ct);
    }

    private async Task<(ProjectFileVersion Version, string ContentType)> RequireMediaAsync(Guid projectId, Guid fileId, Guid versionId,
        string actor, UserRole role, CancellationToken ct)
    {
        var (root, folders, _, _) = await ReadFoldersAsync(projectId, actor, role, ct);
        var file = root is null || folders.Count == 0 ? null
            : await files.FindGalleryMediaAsync(root.RootProjectId, fileId, ct);
        if (file?.CurrentVersion is not { DownloadOnly: false } version || version.Id != versionId || !folders.ContainsKey(file.FolderId)
            || ProjectGalleryMedia.ContentType(version.FileName) is not { } type)
            throw new PdmNotFoundException("当前图库中没有此文件版本，请刷新后重试。");
        return (version, type);
    }

    private sealed record VisibleFolder(string Path, FolderAccess Access)
    {
        public bool Allows(FolderAccess permission) => (Access & permission) == permission;
    }

    private async Task<(ProjectFolder? Root, Dictionary<Guid, VisibleFolder> Folders, AuthorizationPolicy.ProjectGrantSnapshot Grant,
        Dictionary<Guid, Guid?> FolderParents)> ReadFoldersAsync(Guid projectId, string actor,
        UserRole role, CancellationToken ct)
    {
        var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        if (grant is null || !grant.Allows(ProjectCenterPermissions.GalleryView)) throw new UnauthorizedAccessException("当前账号没有查看项目图库的权限。");
        var rows = await repository.ListProjectGalleryFoldersAsync(projectId, actor, role, ct);
        var root = rows.FirstOrDefault(folder => folder.IsSystem && folder.FolderKey == ProjectGalleryMedia.FolderKey);
        var result = new Dictionary<Guid, VisibleFolder>();
        var parents = new Dictionary<Guid, Guid?>();
        if (root is null) return (root, result, grant, parents);

        var children = rows.ToLookup(folder => folder.ParentFolderId);
        var discovered = new HashSet<Guid>();
        var pending = new Queue<(ProjectFolder Folder, string Path)>();
        pending.Enqueue((root, ""));
        while (pending.TryDequeue(out var entry))
        {
            var (folder, parentPath) = entry;
            if (!discovered.Add(folder.Id) || folder.Purpose != ProjectFolderPurpose.Standard
                || folder.TargetProjectId is Guid target && target != projectId) continue;
            parents.Add(folder.Id, folder.ParentFolderId);
            var path = parentPath;
            if ((folder.EffectiveAccess & FolderAccess.View) == FolderAccess.View)
            {
                path = parentPath.Length == 0 ? folder.Name : $"{parentPath} / {folder.Name}";
                result.Add(folder.Id, new(path, folder.EffectiveAccess));
            }
            foreach (var child in children[folder.Id]) pending.Enqueue((child, path));
        }
        return (root, result, grant, parents);
    }
}
