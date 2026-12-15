using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class LocalProjectFileStorage(IOptions<PdmStorageOptions> options, TimeProvider timeProvider) : IProjectFileStorage
{
    private static readonly IReadOnlySet<string> BlockedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".dll", ".scr", ".cpl", ".sys", ".drv", ".ocx", ".pif", ".app", ".jar",
        ".msi", ".msp", ".msix", ".msixbundle", ".appx", ".appxbundle", ".appinstaller", ".apk", ".pkg",
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".ps1xml", ".js", ".jse", ".mjs", ".cjs",
        ".vbs", ".vbe", ".wsf", ".wsh", ".wsc", ".hta", ".sh", ".bash", ".zsh", ".fish", ".command",
        ".py", ".pyw", ".rb", ".pl", ".php", ".reg", ".inf", ".msc", ".lnk", ".url", ".scf", ".desktop"
    };
    private const long MaxFileLength = 2L * 1024 * 1024 * 1024;
    private static readonly MemoryCache VerifiedMedia = new(new MemoryCacheOptions { SizeLimit = 512 });
    private static readonly MemoryCache MediaThumbnails = new(new MemoryCacheOptions { SizeLimit = 32 * 1024 * 1024 });
    private static readonly SemaphoreSlim[] MediaLocks = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly SemaphoreSlim ImageCoverSlots = new(2, 2);
    private static readonly SemaphoreSlim VideoCoverSlots = new(1, 1);
    private static readonly SemaphoreSlim[] ImageCoverLocks = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly SemaphoreSlim[] VideoCoverLocks = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private const int SmallImageBytes = 256 * 1024;
    private readonly PdmStorageOptions settings = options.Value;
    private readonly JsonSerializerOptions jsonOptions = new(JsonSerializerDefaults.Web);

    public bool AcceptsUploadExtension(string extension) => !BlockedExtensions.Contains(extension);
    public long? MaximumUploadBytes => MaxFileLength;

    public async Task<ProjectFileUploadSession> StartAsync(Guid projectId, Guid folderId, string fileName, long totalLength, string sha256, string storageRoot, string actor, CancellationToken cancellationToken, bool downloadOnly = false)
    {
        if (totalLength <= 0 || totalLength > MaxFileLength) throw new PdmRuleException("项目文件必须大于0字节且不能超过2GB。");
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255 || fileName.EndsWith('.') || fileName.EndsWith(' ')
            || fileName.AsSpan().IndexOfAny("<>:\"/\\|?*") >= 0 || fileName.Any(char.IsControl) || DocumentMetadataLimits.IsWindowsDeviceName(fileName))
            throw new PdmRuleException("文件名无效或包含非法字符，请修改后重新上传。");
        if (!downloadOnly && !AcceptsUploadExtension(Path.GetExtension(fileName))) throw new PdmRuleException("项目附件不支持可执行程序、安装包、脚本和快捷方式。");
        if (sha256.Length != 64 || sha256.Any(character => !Uri.IsHexDigit(character))) throw new PdmRuleException("必须提供64位SHA-256。");
        var session = new ProjectFileUploadSession(Guid.NewGuid(), projectId, folderId, fileName, totalLength, settings.ChunkSizeBytes, sha256.ToUpperInvariant(), 0, StorageLocationPolicy.Normalize(storageRoot), actor, timeProvider.GetUtcNow().AddHours(settings.UploadLifetimeHours))
        { DownloadOnly = downloadOnly };
        Directory.CreateDirectory(SessionDirectory(session.Id));
        await WriteMetadataAsync(session, cancellationToken);
        return session;
    }

    public async Task<ProjectFileUploadSession> WriteChunkAsync(Guid sessionId, int chunkIndex, Stream content, string actor, CancellationToken cancellationToken)
    {
        var session = await ReadMetadataAsync(sessionId, cancellationToken);
        RequireOwner(session, actor);
        if (session.ExpiresAt <= timeProvider.GetUtcNow()) throw new PdmConflictException("上传会话已过期。");
        var chunks = (int)Math.Ceiling((double)session.TotalLength / session.ChunkSize);
        if (chunkIndex < 0 || chunkIndex >= chunks) throw new PdmRuleException("分块序号超出范围。");
        var path = Path.Combine(SessionDirectory(sessionId), $"{chunkIndex:D8}.part");
        var temp = path + ".tmp";
        await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            await content.CopyToAsync(output, cancellationToken);
            await output.FlushAsync(cancellationToken);
            if (output.Length > session.ChunkSize || (chunkIndex < chunks - 1 && output.Length != session.ChunkSize)) throw new PdmRuleException("分块大小不符合会话约定。");
        }
        File.Move(temp, path, true);
        var updated = session with { ReceivedLength = Directory.EnumerateFiles(SessionDirectory(sessionId), "*.part").Sum(item => new FileInfo(item).Length) };
        await WriteMetadataAsync(updated, cancellationToken);
        return updated;
    }

    public async Task<StoredProjectFileUpload> CompleteAsync(Guid sessionId, string actor, CancellationToken cancellationToken)
    {
        var staged = await StageUploadAsync(sessionId, actor, cancellationToken);
        Directory.Delete(SessionDirectory(sessionId), true);
        return staged;
    }

    public async Task<IAsyncDisposable> LockUploadAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var locks = Path.Combine(Path.GetDirectoryName(SessionDirectory(sessionId))!, ".locks");
        Directory.CreateDirectory(locks);
        var path = Path.Combine(locks, sessionId.ToString("N"));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 or 11)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
            }
        }
    }

    public bool UploadMayHaveReceipt(Guid sessionId)
    {
        var directory = SessionDirectory(sessionId);
        return !File.Exists(Path.Combine(directory, "session.json")) || File.Exists(PreparedMarker(directory));
    }

    public async Task<StoredProjectFileUpload> StageUploadAsync(Guid sessionId, string actor, CancellationToken cancellationToken)
    {
        var session = await ReadMetadataAsync(sessionId, cancellationToken);
        RequireOwner(session, actor);
        if (session.ExpiresAt <= timeProvider.GetUtcNow()) throw new PdmConflictException("上传会话已过期。");
        if (session.ReceivedLength != session.TotalLength) throw new PdmConflictException($"上传尚未完成：{session.ReceivedLength}/{session.TotalLength}字节。");
        var staged = StagedUpload(session);
        var target = StorageLocationPolicy.ResolveUnder(session.StorageRoot, staged.RelativePath);
        if (File.Exists(target))
        {
            await VerifyFileAsync(target, staged.Length, staged.Sha256, cancellationToken);
            File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
            RememberUploadedMedia(staged, target);
            return staged;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var assembled = Path.Combine(SessionDirectory(sessionId), "assembled.tmp");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var output = new FileStream(assembled, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var chunks = (int)Math.Ceiling((double)session.TotalLength / session.ChunkSize);
            for (var index = 0; index < chunks; index++)
            {
                var chunk = Path.Combine(SessionDirectory(sessionId), $"{index:D8}.part");
                if (!File.Exists(chunk)) throw new PdmConflictException($"缺少分块{index}。");
                await using var input = new FileStream(chunk, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[256 * 1024];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0) { hash.AppendData(buffer, 0, read); await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken); }
            }
            await output.FlushAsync(cancellationToken);
        }
        var actual = Convert.ToHexString(hash.GetHashAndReset());
        if (!actual.Equals(session.ExpectedSha256, StringComparison.OrdinalIgnoreCase)) { File.Delete(assembled); throw new PdmConflictException("文件SHA-256校验失败。"); }
        if (File.Exists(target)) throw new PdmConflictException("目标受控文件已存在。");
        // Persist before moving the file. If the server is interrupted after this point,
        // the next operation checks the database before it can change or remove the staged file.
        using (var marker = File.Create(PreparedMarker(SessionDirectory(sessionId)))) marker.Flush(flushToDisk: true);
        File.Move(assembled, target);
        File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
        RememberUploadedMedia(staged, target);
        return staged;
    }

    public async Task CancelAsync(Guid sessionId, string actor, CancellationToken cancellationToken, bool discardStagedUpload = false)
    {
        var session = await ReadMetadataAsync(sessionId, cancellationToken);
        RequireOwner(session, actor);
        if (discardStagedUpload) await DiscardAsync(StagedUpload(session), cancellationToken);
        Directory.Delete(SessionDirectory(sessionId), true);
    }
    public Task VerifyAsync(ProjectFileVersion version, CancellationToken cancellationToken) =>
        VerifyFileAsync(StorageLocationPolicy.ResolveUnder(version.StorageRoot, version.StorageRelativePath), version.FileLength, version.Sha256, cancellationToken);

    private static async Task VerifyFileAsync(string path, long length, string sha256, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) throw new PdmNotFoundException("项目文件内容不存在。");
        var info = new FileInfo(path);
        if (info.Length != length) throw new PdmConflictException("项目文件长度校验失败。");
        await using var input = File.OpenRead(path);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
        if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase)) throw new PdmConflictException("项目文件SHA-256校验失败。");
    }
    public Task<Stream> OpenReadAsync(ProjectFileVersion version, CancellationToken cancellationToken) => Task.FromResult<Stream>(new FileStream(StorageLocationPolicy.ResolveUnder(version.StorageRoot, version.StorageRelativePath), FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));

    public async Task<Stream> OpenVerifiedMediaAsync(ProjectFileVersion version, CancellationToken cancellationToken)
    {
        var path = StorageLocationPolicy.ResolveUnder(version.StorageRoot, version.StorageRelativePath);
        FileStream stream;
        try { stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { throw new PdmNotFoundException("项目文件内容不存在。"); }
        try
        {
            var key = GetMediaIdentity(version, path);
            if (stream.Length != version.FileLength) throw new PdmConflictException("项目文件长度校验失败。");
            if (VerifiedMedia.TryGetValue(key, out _)) return stream;
            var gate = MediaLocks[(int)((uint)version.Id.GetHashCode() % MediaLocks.Length)];
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (!VerifiedMedia.TryGetValue(key, out _))
                {
                    var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
                    if (!actual.Equals(version.Sha256, StringComparison.OrdinalIgnoreCase) || key != GetMediaIdentity(version, path))
                        throw new PdmConflictException("项目文件SHA-256校验失败。");
                    stream.Position = 0;
                    RememberVerifiedMedia(key);
                }
            }
            finally { gate.Release(); }
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private static void RememberUploadedMedia(StoredProjectFileUpload upload, string path)
    {
        if (!upload.DownloadOnly && ProjectGalleryMedia.ContentType(upload.FileName) is not null)
            RememberVerifiedMedia(GetMediaIdentity(upload.VersionId, path, upload.Sha256, upload.Length));
    }

    private static void RememberVerifiedMedia(MediaIdentity key) =>
        VerifiedMedia.Set(key, true, new MemoryCacheEntryOptions().SetSize(1).SetSlidingExpiration(TimeSpan.FromMinutes(30)));

    private static MediaIdentity GetMediaIdentity(ProjectFileVersion version, string path) =>
        GetMediaIdentity(version.Id, path, version.Sha256, version.FileLength);

    private static MediaIdentity GetMediaIdentity(Guid version, string path, string hash, long length)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new PdmNotFoundException("项目文件内容不存在。");
        if (info.Length != length) throw new PdmConflictException("项目文件长度校验失败。");
        return new(version, path, hash, length, info.LastWriteTimeUtc, info.CreationTimeUtc);
    }

    private sealed record MediaIdentity(Guid Version, string Path, string Hash, long Length, DateTime LastModified, DateTime Created);

    public async Task<ProjectGalleryThumbnail?> ReadMediaThumbnailAsync(ProjectFileVersion version, string contentType, CancellationToken cancellationToken)
    {
        var path = StorageLocationPolicy.ResolveUnder(version.StorageRoot, version.StorageRelativePath);
        var key = GetMediaIdentity(version, path);
        if (MediaThumbnails.TryGetValue(key, out ProjectGalleryThumbnail? cached)) return cached;
        var image = ProjectGalleryMedia.Kind(contentType) == "image";
        if (image && version.FileLength > ProjectGalleryMedia.ImageThumbnailSourceLimit) return null;
        var locks = image ? ImageCoverLocks : VideoCoverLocks;
        var slots = image ? ImageCoverSlots : VideoCoverSlots;
        var gate = locks[(int)((uint)version.Id.GetHashCode() % locks.Length)];
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (MediaThumbnails.TryGetValue(key, out cached)) return cached;
            ProjectGalleryThumbnail? result = null;
            await slots.WaitAsync(cancellationToken);
            try
            {
                await using var source = await OpenVerifiedMediaAsync(version, cancellationToken);
                var bytes = await Task.Run(() => ProjectMediaThumbnailRenderer.TryCreate(path, settings.UploadTempRoot, image, cancellationToken), cancellationToken);
                if (bytes is not null) result = new(bytes, "image/jpeg");
                else if (image && version.FileLength <= SmallImageBytes)
                {
                    bytes = new byte[(int)version.FileLength];
                    await source.ReadExactlyAsync(bytes, cancellationToken);
                    result = new(bytes, contentType);
                }
            }
            finally { slots.Release(); }
            if (key != GetMediaIdentity(version, path)) throw new PdmConflictException("项目文件已变化，请刷新后重试。");
            MediaThumbnails.Set(key, result, new MemoryCacheEntryOptions().SetSize(result?.Bytes.Length ?? 1024)
                .SetSlidingExpiration(TimeSpan.FromMinutes(result is null ? 5 : 30)));
            return result;
        }
        finally { gate.Release(); }
    }
    public Task DiscardAsync(StoredProjectFileUpload upload, CancellationToken cancellationToken)
    {
        var path = StorageLocationPolicy.ResolveUnder(upload.StorageRoot, upload.RelativePath);
        if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); }
        var directory = Path.GetDirectoryName(path); if (directory is not null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        return Task.CompletedTask;
    }
    public Task DeleteVersionsAsync(IReadOnlyList<ProjectFileVersion> versions, CancellationToken cancellationToken)
    {
        foreach (var version in versions)
        {
            var path = StorageLocationPolicy.ResolveUnder(version.StorageRoot, version.StorageRelativePath);
            if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); }
            var directory = Path.GetDirectoryName(path);
            if (directory is not null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
        return Task.CompletedTask;
    }
    public async Task<StoredProjectFileUpload> CopyVersionAsync(
        ProjectFileVersion source,
        Guid targetProjectId,
        Guid targetFolderId,
        string targetStorageRoot,
        string actor,
        CancellationToken cancellationToken)
    {
        await VerifyAsync(source, cancellationToken);
        var versionId = Guid.NewGuid();
        var relative = VersionPath(targetProjectId, versionId, source.FileName, source.DownloadOnly);
        var target = StorageLocationPolicy.ResolveUnder(targetStorageRoot, relative);
        if (File.Exists(target)) throw new PdmConflictException("目标项目文件版本已存在，不能覆盖。");

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".tmp";
        try
        {
            var sourcePath = StorageLocationPolicy.ResolveUnder(source.StorageRoot, source.StorageRelativePath);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[256 * 1024];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
            }

            var actual = Convert.ToHexString(hash.GetHashAndReset());
            var info = new FileInfo(temporary);
            if (info.Length != source.FileLength || !actual.Equals(source.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new PdmConflictException("跨项目复制后的项目文件校验失败。");
            }

            File.Move(temporary, target);
            File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
            return new(versionId, targetProjectId, targetFolderId, source.FileName, StorageLocationPolicy.Normalize(targetStorageRoot), relative,
                source.FileLength, actual, timeProvider.GetUtcNow()) { DownloadOnly = source.DownloadOnly };
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
    private StoredProjectFileUpload StagedUpload(ProjectFileUploadSession session) => new(session.Id, session.ProjectId, session.FolderId,
        session.FileName, session.StorageRoot, VersionPath(session.ProjectId, session.Id, session.FileName, session.DownloadOnly),
        session.TotalLength, session.ExpectedSha256, timeProvider.GetUtcNow()) { DownloadOnly = session.DownloadOnly };

    private static string VersionPath(Guid projectId, Guid versionId, string fileName, bool downloadOnly) =>
        Path.Combine(".project-files", projectId.ToString("N"), "versions", versionId.ToString("N"), downloadOnly ? "content.bin" : fileName);

    private string SessionDirectory(Guid id) => settings.UploadPath(Path.Combine("project-files", id.ToString("N")));
    private static string PreparedMarker(string directory) => Path.Combine(directory, "prepared");
    private async Task<ProjectFileUploadSession> ReadMetadataAsync(Guid id, CancellationToken cancellationToken)
    {
        var path = Path.Combine(SessionDirectory(id), "session.json");
        if (!File.Exists(path)) throw new PdmNotFoundException("项目文件上传会话不存在。");
        await using var input = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<ProjectFileUploadSession>(input, jsonOptions, cancellationToken) ?? throw new InvalidDataException("上传会话元数据损坏。");
    }
    private async Task WriteMetadataAsync(ProjectFileUploadSession session, CancellationToken cancellationToken)
    {
        var path = Path.Combine(SessionDirectory(session.Id), "session.json"); var temp = path + ".tmp";
        Directory.CreateDirectory(SessionDirectory(session.Id));
        await using (var output = File.Create(temp)) { await JsonSerializer.SerializeAsync(output, session, jsonOptions, cancellationToken); await output.FlushAsync(cancellationToken); }
        File.Move(temp, path, true);
    }
    private static void RequireOwner(ProjectFileUploadSession session, string actor) { if (!session.Owner.Equals(actor, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("只能继续本人发起的上传会话。"); }
}
