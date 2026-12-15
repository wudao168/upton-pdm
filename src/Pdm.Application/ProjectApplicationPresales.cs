using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProjectApplicationPresalesFile(Guid Id, string FileName, long Length);

public sealed record ProjectApplicationPresalesUpload(Guid CompanyId, string Applicant, StoredProjectFileUpload File, Guid? ApplicationId = null)
{
    public ProjectApplicationPresalesFile Summary => new(File.VersionId, File.FileName, File.Length);

    public bool CanAttach(ProjectApplication application) => CompanyId == application.CompanyId
        && Applicant.Equals(application.Applicant, StringComparison.OrdinalIgnoreCase)
        && (ApplicationId is null || ApplicationId == application.Id);
}

public static class ProjectApplicationPresales
{
    public const int MaxFiles = 20;
    public const string FolderKey = "presales";

    public static HashSet<Guid> FolderIds(IReadOnlyList<ProjectFolder> folders)
    {
        var root = folders.FirstOrDefault(folder => folder.IsSystem && folder.TemplateKey == FolderKey);
        if (root is null) return [];
        var children = folders.ToLookup(folder => folder.ParentFolderId);
        var pending = new Queue<ProjectFolder>([root]);
        var result = new HashSet<Guid>();
        while (pending.TryDequeue(out var folder))
        {
            if (!result.Add(folder.Id)) continue;
            foreach (var child in children[folder.Id]) pending.Enqueue(child);
        }
        return result;
    }

    public static ProjectApplicationPresalesUpload[] Resolve(ProjectApplication application, IReadOnlyList<Guid> ids,
        IEnumerable<ProjectApplicationPresalesUpload> uploads)
    {
        var available = uploads.Where(upload => upload.CanAttach(application)).ToDictionary(upload => upload.File.VersionId);
        return ids.Select(id => available.GetValueOrDefault(id)
            ?? throw new PdmConflictException("售前资料尚未上传完成、已移除或属于其他申请，请重新选择。")).ToArray();
    }

    public static IEnumerable<StoredProjectFileUpload> ToProjectFiles(ProjectApplication application, IEnumerable<ProjectApplicationPresalesUpload> uploads,
        Guid projectId, Guid folderId)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var upload in Resolve(application, application.PresalesFiles.Select(file => file.Id).ToArray(), uploads))
        {
            if (upload.ApplicationId != application.Id) throw new PdmConflictException("售前资料未绑定到当前申请，请刷新后重试。");
            var name = upload.File.FileName;
            var extension = Path.GetExtension(name);
            var stem = Path.GetFileNameWithoutExtension(name);
            for (var index = 2; !names.Add(name); index++)
            {
                var suffix = $" ({index})";
                var keptExtension = extension[..Math.Min(extension.Length, 254 - suffix.Length)];
                name = stem[..Math.Min(stem.Length, 255 - suffix.Length - keptExtension.Length)] + suffix + keptExtension;
            }
            yield return upload.File with { ProjectId = projectId, FolderId = folderId, FileName = name, DownloadOnly = true };
        }
    }
}

public sealed class ProjectApplicationPresalesService(IPdmRepository repository, IProjectApplicationRepository applications,
    IProjectFileStorage storage, IServerStoragePaths paths)
{
    public async Task<ProjectFileUploadSession> StartAsync(string fileName, long length, string sha256, string actor, UserRole role, CancellationToken ct)
    {
        var company = await RequireSubmitAsync(actor, role, ct);
        var root = string.IsNullOrWhiteSpace(paths.ProjectFileRoot) ? (await repository.GetSystemSettingsAsync(ct)).VaultRoot : paths.ProjectFileRoot;
        return await storage.StartAsync(company, Guid.Empty, ProjectFileService.NormalizeName(fileName, "文件名"),
            length, sha256 ?? "", root, UploadOwner(company, actor), ct, downloadOnly: true);
    }

    public async Task WriteAsync(Guid id, int index, Stream content, string actor, UserRole role, CancellationToken ct)
    {
        var company = await RequireSubmitAsync(actor, role, ct);
        await using var uploadLock = await storage.LockUploadAsync(id, ct);
        await storage.WriteChunkAsync(id, index, content, UploadOwner(company, actor), ct);
    }

    public async Task<ProjectApplicationPresalesFile> CompleteAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var company = await RequireSubmitAsync(actor, role, ct);
        var owner = UploadOwner(company, actor);
        await using var uploadLock = await storage.LockUploadAsync(id, ct);
        var upload = await applications.FindPresalesUploadAsync(id, company, actor, ct);
        if (upload is null)
        {
            var file = await storage.StageUploadAsync(id, owner, ct);
            upload = new(company, actor, file);
            await applications.SavePresalesUploadAsync(upload, ct);
        }
        if (!ct.IsCancellationRequested)
        {
            try { await storage.CancelAsync(id, owner, ct); }
            catch (Exception error) when (error is PdmNotFoundException or IOException or UnauthorizedAccessException) { }
        }
        return upload.Summary;
    }

    public async Task CancelAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var company = await RequireSubmitAsync(actor, role, ct);
        await using var uploadLock = await storage.LockUploadAsync(id, ct);
        var stored = await applications.FindPresalesUploadAsync(id, company, actor, ct);
        if (stored is not null)
        {
            if (await applications.RemoveUnboundPresalesUploadAsync(id, company, actor, ct))
                await storage.DiscardAsync(stored.File, ct);
            return;
        }
        try { await storage.CancelAsync(id, UploadOwner(company, actor), ct, discardStagedUpload: true); }
        catch (PdmNotFoundException) { }
    }

    private async Task<Guid> RequireSubmitAsync(string actor, UserRole role, CancellationToken ct)
    {
        if (TenantContext.CompanyId is not Guid company
            || !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationSubmit, ct))
            throw new UnauthorizedAccessException("当前账号没有发起立项申请和上传售前资料的权限。");
        return company;
    }

    private static string UploadOwner(Guid company, string actor) => $"project-application:{company:N}:{actor}";
}
