using System.Security.Cryptography;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>转图明细：发布包内每个需要转出的图档及其转出结果（STEP/PDF）。</summary>
public sealed record ReleasePreviewItem(
    Guid ReleasePackageId,
    string ReleasePackageNumber,
    Guid DocumentId,
    string DrawingNumber,
    string FileName,
    DocumentKind Kind,
    DocumentPreviewFormat Format,
    bool Succeeded,
    long FileLength,
    string PreviewRelativePath,
    string Sha256,
    string? Error);

/// <summary>
/// 按审批冻结来源生成或复用交付件。独立料号的图纸必须按本包快照重签，不能用原正式图代替副本。
/// </summary>
public sealed class ReleasePreviewService(
    IPdmRepository repository,
    IServerPreviewConverter previewConverter,
    TimeProvider timeProvider,
    ReleaseDeliveryArchiveService? releaseDeliveryArchive = null,
    IPdfReleaseStampProcessor? pdfReleaseStamp = null)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> PackageLocks = new();
    private static SemaphoreSlim PackageGate(Guid id) => PackageLocks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
    public const int MaxAttempts = 5;
    public static DateTimeOffset? NextPreviewAttempt(ReleasePackage package)
    {
        if (package.PreviewAttempts <= 0 || package.PreviewAttempts >= MaxAttempts ||
            package.PreviewState is not (ReleasePreviewState.Pending or ReleasePreviewState.Failed) ||
            package.PreviewState == ReleasePreviewState.Failed && package.PreviewError?.StartsWith(ItemErrorPrefix, StringComparison.Ordinal) == true)
            return null;
        return package.PreviewUpdatedAt?.AddSeconds(package.PreviewAttempts switch { 1 => 15, 2 => 60, _ => 180 });
    }
    // 等待轮询会重写 PreviewUpdatedAt。显示本进程连续观察到的等待下限，避免将发布时间算作排队时间。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTimeOffset> Waiting = new();
    public static DateTimeOffset? ObservedWait(ReleasePackage package) =>
        package.PreviewState == ReleasePreviewState.WaitingForServer && Waiting.TryGetValue(package.Id, out var start) ? start : null;
    internal static bool LongWait(ReleasePackage package, DateTimeOffset now)
    {
        if (package.PreviewState != ReleasePreviewState.WaitingForServer) { EndWait(package.Id); return false; }
        return now - Waiting.GetOrAdd(package.Id, now) >= TimeSpan.FromMinutes(10);
    }
    internal static void EndWait(Guid id) => Waiting.TryRemove(id, out _);
    private const int BatchSize = 5;

    /// <summary>启动巡检历史成功状态，发现实际文件缺失或归档未完成时重新排队。</summary>
    public async Task<int> ReconcileDeliveryAsync(Guid packageId, CancellationToken cancellationToken)
    {
        // 正在转图的包由转换流程补登记，启动巡检不得拿旧状态覆盖正在执行的重试。
        var gate = PackageGate(packageId);
        if (!await gate.WaitAsync(0, cancellationToken)) return 0;
        try { return await ReconcileDeliveryCoreAsync(packageId, cancellationToken); }
        finally { gate.Release(); }
    }

    private async Task<int> ReconcileDeliveryCoreAsync(Guid packageId, CancellationToken cancellationToken)
    {
        var package = await repository.FindReleasePackageAsync(packageId, cancellationToken);
        if (package is null || package.State != ReleasePackageState.Published) return 0;
        var archived = await ArchiveDeliveryAsync(package, "system", cancellationToken);
        await ReleaseManagementNotifications.ReconcileRiskAsync(repository, package.Id, timeProvider.GetUtcNow(), cancellationToken, archiveVerified: archived.Verified);
        if (!ReleasePreviewPolicy.RequiresConversion(package))
        {
            if (package.PreviewState != ReleasePreviewState.None || package.PreviewAttempts != 0 || package.PreviewError is not null)
            {
                await repository.MarkReleasePreviewStateAsync(packageId, ReleasePreviewState.None, null, 0, timeProvider.GetUtcNow(), cancellationToken);
                await repository.AppendAuditAsync(new(Guid.NewGuid(), timeProvider.GetUtcNow(), "system", "release-package.preview-state-corrected",
                    nameof(ReleasePackage), packageId.ToString(), $"{package.Number}；{package.Scope}不产生转图任务，已撤销历史{package.PreviewState}状态，原尝试次数{package.PreviewAttempts}。"), cancellationToken);
            }
            return archived.Count;
        }
        if (package.PreviewState == ReleasePreviewState.Failed && package.PreviewError?.StartsWith(ItemErrorPrefix, StringComparison.Ordinal) == true) return archived.Count;
        // 巡检不能把已耗尽次数的任务改回 Pending，造成“自动重试”假象。
        if (package.PreviewAttempts >= MaxAttempts)
        {
            if (package.PreviewState != ReleasePreviewState.Failed && package.PreviewState != ReleasePreviewState.Succeeded)
            {
                await repository.MarkReleasePreviewStateAsync(packageId, ReleasePreviewState.Failed,
                    package.PreviewError, package.PreviewAttempts, timeProvider.GetUtcNow(), cancellationToken);
                await repository.AppendAuditAsync(new(Guid.NewGuid(), timeProvider.GetUtcNow(), "system", "release-package.preview-state-corrected",
                    nameof(ReleasePackage), packageId.ToString(), $"{package.Number}；已尝试{package.PreviewAttempts}次，恢复为暂停状态，保留原失败原因。"), cancellationToken);
            }
            await NotifyIncompleteAsync(packageId, cancellationToken);
            return archived.Count;
        }
        string? error = null;
        try
        {
            if ((await ListItemsAsync(packageId, cancellationToken)).Any(item => !item.Succeeded))
                error = "生产资料巡检发现预览缺失或尚未投放，已重新排队补齐。";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            error = await RecordFailureAsync(packageId, exception);
        }
        if (error is not null && package.PreviewState is not (ReleasePreviewState.Pending or ReleasePreviewState.WaitingForServer or ReleasePreviewState.Running))
            await repository.MarkReleasePreviewStateAsync(packageId, ReleasePreviewState.Pending, error,
                package.PreviewState is ReleasePreviewState.Succeeded or ReleasePreviewState.None ? 0 : package.PreviewAttempts,
                timeProvider.GetUtcNow(), cancellationToken);
        await NotifyIncompleteAsync(packageId, cancellationToken);
        return archived.Count;
    }

    public static DocumentPreviewFormat? FrozenDeliveryFormat(ReleasePackage package, ReleaseVersionBinding binding, DocumentKind? kind)
    {
        if (kind is DocumentKind.Part or DocumentKind.Assembly) return DocumentPreviewFormat.Step;
        if (kind == DocumentKind.Drawing && ReleasePreviewPolicy.DeliversFrozenDrawings(package)
            && package.DrawingReview?.Items.Any(item => item.DocumentId == binding.DocumentId && item.VersionId == binding.VersionId
                && string.Equals(item.Sha256, binding.Sha256, StringComparison.OrdinalIgnoreCase)) == true)
            return DocumentPreviewFormat.Pdf;
        return null;
    }

    public static void RequireFrozenDrawings(ReleasePackage package, IReadOnlyList<ReleasePreviewSource> sources)
    {
        if (!ReleasePreviewPolicy.RequiresConversion(package)) return;
        if (package.DrawingReview is not { } review) return;
        var drawingIds = sources.Where(source => source.Kind == DocumentKind.Drawing).Select(source => source.DocumentId).ToHashSet();
        if (!drawingIds.SetEquals(review.Items.Select(item => item.DocumentId)))
            throw new PdmConflictException("发布包的转图来源不完整，请核对冻结的审核图纸。");
    }

    public static void RequireMaterialCopySources(ReleasePackage package, IReadOnlyList<ReleasePreviewSource> sources)
    {
        var snapshot = package.PdfTitleBlockSnapshot;
        MaterialCopyDelivery.RequireCoverage(package, snapshot, true);
        if (snapshot is null || !snapshot.Drawings.Values.Any(drawing => drawing.StrictMaterialCopy)) return;
        var selected = MaterialCopyDelivery.Selected(package).Select(row => row.Id).ToHashSet();
        var bindings = (package.VersionBindings ?? []).ToLookup(item => item.DocumentId);
        var previewSources = sources.ToLookup(item => item.DocumentId);
        foreach (var (key, drawing) in snapshot.Drawings.Where(pair => pair.Value.StrictMaterialCopy))
        {
            var id = drawing.DrawingDocumentId ?? key;
            var binding = bindings[id].FirstOrDefault();
            var source = previewSources[id].FirstOrDefault();
            if (drawing.SourceBomItemIds.Count != 1 || !selected.Contains(drawing.SourceBomItemIds[0])
                || bindings[id].Count() != 1 || previewSources[id].Count() != 1
                || binding is not { Publish: true } || binding.VersionId != drawing.SourceVersionId
                || source is not { Kind: DocumentKind.Drawing } || source.AlreadyReleased == binding.RequiresPromotion
                || binding.RequiresPromotion && drawing.DrawingDocumentId is null
                || (package.State != ReleasePackageState.Published || !binding.RequiresPromotion) && source.SourceVersionId != drawing.SourceVersionId
                || (drawing.DrawingDocumentId.HasValue || drawing.Values.ContainsKey("revision"))
                    && source.ExpectedFormalRevision != drawing.Values.GetValueOrDefault("revision")
                || !string.Equals(binding.Sha256, drawing.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(source.Sha256, drawing.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(source.SourceSha256, drawing.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException("物料副本缺少与冻结快照一致的正式原图，已停止下发，请核对发布图纸。");
        }
    }

    private static string MaterialCopySuffix(PdfDrawingTitleBlockSnapshot drawing)
    {
        var code = drawing.Values.GetValueOrDefault("materialCode");
        if (string.IsNullOrWhiteSpace(code)) throw new PdmRuleException("物料副本缺少正式料号，禁止下发。");
        return "_" + string.Concat(code.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c));
    }

    public static bool IsCurrentMaterialCopy(ReleasePackage package, Guid drawingId, DocumentPreviewArtifact? artifact,
        string path, IPdfReleaseStampProcessor? processor)
    {
        if (package.PdfTitleBlockSnapshot?.Drawings.GetValueOrDefault(drawingId) is not { StrictMaterialCopy: true } drawing)
            return true;
        return artifact is { Format: DocumentPreviewFormat.Pdf }
            && string.Equals(artifact.SourceSha256, drawing.SourceSha256, StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(artifact.StorageRelativePath).EndsWith(MaterialCopySuffix(drawing) + ".pdf", StringComparison.OrdinalIgnoreCase)
            && processor?.IsCurrent(path, package, drawing.SourceVersionId) == true;
    }

    private async Task<bool> LinkedPdfsReadyAsync(ReleasePackage package, string vaultRoot, Guid documentId, bool checkDelivery, CancellationToken ct)
    {
        if (package.PdfTitleBlockSnapshot?.Drawings.GetValueOrDefault(documentId)?.RequiresMaterialFields != true) return true;
        foreach (var key in MaterialCopyDelivery.DeliveryIds(package, documentId).Skip(1))
        {
            if (!package.PdfDeliveryArtifacts.TryGetValue(key, out var preview)) return false;
            var path = StorageLocationPolicy.ResolveUnder(vaultRoot, preview.StorageRelativePath);
            if (!await ReleaseDeliveryFiles.MatchesAsync(path, preview.FileLength, preview.Sha256, ct)
                || !IsCurrentMaterialCopy(MaterialCopyDelivery.ForDelivery(package, key), documentId, preview, path, pdfReleaseStamp)
                || checkDelivery && (string.IsNullOrWhiteSpace(package.PublishedPath)
                    || !await ReleaseDeliveryFiles.IsDeliveredAsync(package.PublishedPath, preview, ct))) return false;
        }
        return true;
    }

    private bool PreviewUpToDate(ReleasePackage package, string vaultRoot, DocumentVersion version)
    {
        if (version.Preview is not { Format: DocumentPreviewFormat.Pdf } preview) return true;
        var input = StorageLocationPolicy.ResolveUnder(vaultRoot, preview.StorageRelativePath);
        if (package.PdfTitleBlockSnapshot?.Drawings.GetValueOrDefault(version.DocumentId)?.StrictMaterialCopy == true)
            return IsCurrentMaterialCopy(package, version.DocumentId, preview, input, pdfReleaseStamp);
        var bindingId = package.VersionBindings?.FirstOrDefault(binding => binding.DocumentId == version.DocumentId)?.VersionId
            ?? version.SourceVersionId ?? version.Id;
        return pdfReleaseStamp is null || pdfReleaseStamp.IsCurrent(input, package, bindingId);
    }

    public async Task<int> ProcessPendingAsync(CancellationToken cancellationToken)
    {
        var pending = await repository.ListReleasePackagesAwaitingPreviewAsync(MaxAttempts, BatchSize, cancellationToken);
        if (pending.Count == 0) return 0;
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var workerCount = settings.PreviewConversion.Mode == PreviewConversionMode.Remote
            ? settings.PreviewConversion.GetConfiguredServers().Count(server => !server.Disabled)
            : 1;
        await Parallel.ForEachAsync(pending, new ParallelOptions {
            MaxDegreeOfParallelism = Math.Clamp(workerCount, 1, BatchSize), CancellationToken = cancellationToken
        }, async (package, token) => { await ProcessAsync(package, token); });
        return pending.Count;
    }

    /// <summary>处理单个发布包的转图；返回是否成功（失败会记录原因并按剩余次数继续排队）。</summary>
    public async Task<bool> ProcessAsync(ReleasePackage package, CancellationToken cancellationToken)
    {
        var gate = PackageGate(package.Id);
        await gate.WaitAsync(cancellationToken);
        try
        {
            package = await repository.FindReleasePackageAsync(package.Id, cancellationToken) ?? package;
            if (package.State != ReleasePackageState.Published) return false;
            if (!ReleasePreviewPolicy.RequiresConversion(package))
            {
                if (package.PreviewState != ReleasePreviewState.None || package.PreviewAttempts != 0 || package.PreviewError is not null)
                    await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.None, null, 0, timeProvider.GetUtcNow(), cancellationToken);
                return true;
            }
            if (package.PreviewAttempts >= MaxAttempts && package.PreviewState != ReleasePreviewState.Succeeded)
            {
                if (package.PreviewState != ReleasePreviewState.Failed)
                    await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Failed, package.PreviewError,
                        package.PreviewAttempts, timeProvider.GetUtcNow(), cancellationToken);
                return false;
            }
            return await ProcessCoreAsync(package, cancellationToken);
        }
        finally { gate.Release(); }
    }

    private async Task<bool> ProcessCoreAsync(ReleasePackage package, CancellationToken cancellationToken)
    {
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken);
        if (project is null) return false;
        var attempts = package.PreviewAttempts + 1;
        var now = timeProvider.GetUtcNow();
        await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Running, package.PreviewError, package.PreviewAttempts, now, cancellationToken);
        try
        {
            package = await PdfTitleBlockSnapshotBuilder.RestoreMissingLongLeadSnapshotAsync(repository, package, project, cancellationToken);
            var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
            var completed = new HashSet<Guid>();
            foreach (var version in await ReleasedVersionsAsync(package.Id, cancellationToken))
            {
                if (!await PreviewReadableAsync(vaultRoot, version, cancellationToken)) continue;
                if (!PreviewUpToDate(package, vaultRoot, version)
                    || !await LinkedPdfsReadyAsync(package, vaultRoot, version.DocumentId, false, cancellationToken)) continue;
                completed.Add(version.DocumentId);
            }
            var frozenSources = await repository.ListReleasePreviewSourcesAsync(package.Id, cancellationToken);
            RequireFrozenDrawings(package, frozenSources);
            RequireMaterialCopySources(package, frozenSources);
            if (ReleasePreviewPolicy.DeliversFrozenDrawings(package) && !frozenSources.Any(source => source.Kind == DocumentKind.Drawing))
                throw new PdmRuleException("该历史长交期发布包缺少可以核实的冻结图纸，无法补转。");
            var sources = frozenSources.Where(source => !completed.Contains(source.DocumentId)).ToArray();
            var stagingDirectory = StorageLocationPolicy.ResolveUnder(vaultRoot, Path.Combine(".release-staging", package.Number));
            Directory.CreateDirectory(stagingDirectory);
            // A mixed response can contain both permanent drawing errors and unconfirmed host work.
            // Resume only the latter after a standby host becomes free.
            var held = new Dictionary<Guid,string>();
            if (package.PreviewState == ReleasePreviewState.WaitingForServer && package.PreviewError?.StartsWith(ItemErrorPrefix, StringComparison.Ordinal) == true)
                foreach (var source in sources)
                {
                    var reason = ItemError(package.PreviewError, source.FileName);
                    if (package.PreviewError.Contains("\n" + source.FileName + "：", StringComparison.Ordinal)
                        && !reason.StartsWith(PartialPreviewConversionException.WaitingForHost, StringComparison.Ordinal))
                        held[source.DocumentId] = reason;
                }
            var ready = sources.Where(s => !held.ContainsKey(s.DocumentId)).ToArray();
            var (previews, failures) = ready.Length == 0
                ? (new Dictionary<Guid, DocumentPreviewArtifact>(), (PartialPreviewConversionException?)null)
                : await ConvertPreviewsAsync(package, project, ready, stagingDirectory, cancellationToken);
            if (held.Count > 0)
            {
                foreach (var pair in failures?.Errors ?? new Dictionary<Guid,string>()) held[pair.Key] = pair.Value;
                failures = new PartialPreviewConversionException(previews, held, string.Join("\n", sources.Where(s => held.ContainsKey(s.DocumentId)).Select(s => $"{s.FileName}：{held[s.DocumentId]}")));
            }
            if (failures is not null && package.PdfTitleBlockSnapshot?.Drawings.Values.Any(d => d.RequiresMaterialFields) == true) throw failures;
            if (previews.Count > 0) await repository.AttachReleasePreviewArtifactsAsync(package.Id, previews, cancellationToken);
            package = await repository.FindReleasePackageAsync(package.Id, cancellationToken) ?? package;
            await CopyPreviewsIntoPublishedPathAsync(package, vaultRoot, await ReleasedVersionsAsync(package.Id, cancellationToken), cancellationToken);
            // 转图补齐后发布目录多了 STEP/PDF，这里顺带把新增成品登记到"机械发布/电气发布"目录。
            var archiveVerified = true;
            if (releaseDeliveryArchive is not null)
            {
                var archiveActor = package.ApprovalTasks
                    .Where(task => task.DecisionBy is not null)
                    .OrderBy(task => task.StepOrder)
                    .LastOrDefault()?.DecisionBy
                    ?? project.PrimaryProjectManager
                    ?? "system";
                archiveVerified = (await ArchiveDeliveryAsync(package, archiveActor, cancellationToken)).Verified;
            }
            if (failures is not null) throw failures;
            if ((await ListItemsAsync(package.Id, cancellationToken)).Any(item => !item.Succeeded))
                throw new PdmRuleException("发布资料尚未齐套，请检查失败图档并重试转图。");
            await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Succeeded, null, attempts, timeProvider.GetUtcNow(), cancellationToken);
            await NotifyAsync(package, project, "图纸转换已完成", $"本发布包的 STEP/PDF 已生成并投放（第{attempts}次处理）", "completed", cancellationToken, archiveVerified);
            return true;
        }
        catch (PreviewServerUnavailableException exception)
        {
            if (package.PreviewState != ReleasePreviewState.WaitingForServer || package.PreviewError != exception.Message)
                await RecordFailureAsync(package.Id, exception, "release-package.preview-waiting");
            await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.WaitingForServer,
                package.PreviewError?.Contains(PartialPreviewConversionException.WaitingForHost, StringComparison.Ordinal) == true ? package.PreviewError : exception.Message,
                package.PreviewAttempts, timeProvider.GetUtcNow(), CancellationToken.None);
            await NotifyIncompleteAsync(package.Id, cancellationToken);
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (exception is PartialPreviewConversionException mixed && mixed.Errors.Values.Any(reason => reason.StartsWith(PartialPreviewConversionException.WaitingForHost, StringComparison.Ordinal)))
            {
                await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.WaitingForServer, mixed.Message, package.PreviewAttempts, timeProvider.GetUtcNow(), CancellationToken.None);
                await NotifyIncompleteAsync(package.Id, cancellationToken);
                return false;
            }
            var needsRepair = exception is PartialPreviewConversionException perFile && perFile.Errors.Values.All(reason =>
                !reason.Contains("转图服务器") && !reason.Contains("启动") && !reason.Contains("心跳中断"));
            var exhausted = needsRepair || attempts >= MaxAttempts;
            var error = await RecordFailureAsync(package.Id, exception);
            await repository.MarkReleasePreviewStateAsync(package.Id,
                exhausted ? ReleasePreviewState.Failed : ReleasePreviewState.Pending, error, attempts, timeProvider.GetUtcNow(), CancellationToken.None);
            if (!exhausted) await NotifyIncompleteAsync(package.Id, cancellationToken);
            if (exhausted)
                await NotifyAsync(package, project, needsRepair ? "图纸转换需要处理" : "图纸转换多次失败",
                    $"已重试{attempts}次，生产资料仍未全部投放：{error}；可在发布面板手动重试转图", "failed", cancellationToken);
            return false;
        }
        catch (OperationCanceledException)
        {
            // 服务重启或整批运行超时会打断转图；必须落回可重排队的状态，否则发布面板会一直停在"转换中"并显示上一次的旧错误。
            // 打断不是转换本身失败，因此不消耗重试次数。
            await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Pending,
                "转图处理被中断（服务停止或整批运行超时），已重新排队。",
                package.PreviewAttempts, timeProvider.GetUtcNow(), CancellationToken.None);
            throw;
        }
    }

    /// <summary>列出某个发布包的转图明细（图档 + 目标格式 + 成功/失败），用于发布总览的图纸转出列表。</summary>
    public async Task<IReadOnlyList<ReleasePreviewItem>> ListItemsAsync(Guid releasePackageId, CancellationToken cancellationToken)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        return await ListPackageItemsAsync(package, cancellationToken);
    }

    private async Task<IReadOnlyList<ReleasePreviewItem>> ListPackageItemsAsync(ReleasePackage package, CancellationToken cancellationToken)
    {
        if (!ReleasePreviewPolicy.RequiresConversion(package)) return [];
        var releasePackageId = package.Id;
        var sources = await repository.ListReleasePreviewSourcesAsync(releasePackageId, cancellationToken);
        if (package.State == ReleasePackageState.Published) RequireMaterialCopySources(package, sources);
        if (sources.Count == 0) return [];
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包对应的项目不存在。");
        var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
        var released = (await ReleasedVersionsAsync(releasePackageId, cancellationToken)).ToDictionary(version => version.DocumentId);
        var items = new List<ReleasePreviewItem>();
        foreach (var source in sources)
        {
            released.TryGetValue(source.DocumentId, out var version);
            var preview = version?.Preview;
            var readable = await PreviewReadableAsync(vaultRoot, version, cancellationToken)
                && (package.PdfTitleBlockSnapshot?.Drawings.GetValueOrDefault(source.DocumentId)?.RequiresMaterialFields != true
                    || PreviewUpToDate(package, vaultRoot, version!));
            var delivered = readable && !string.IsNullOrWhiteSpace(package.PublishedPath)
                && await ReleaseDeliveryFiles.IsDeliveredAsync(package.PublishedPath, preview!, cancellationToken)
                && await LinkedPdfsReadyAsync(package, vaultRoot, source.DocumentId, true, cancellationToken);
            var error = delivered ? null
                : package.PreviewState == ReleasePreviewState.Running ? "正在转换…"
                : version is null ? "该图档没有随本次发布转为正式版本，需要重新发布后才能转出。"
                : readable ? "预览已生成，但生产目录尚未投放或文件校验未通过，请重试转图。"
                : preview is not null ? "预览文件缺失或内容校验未通过，请重试转图。"
                : ItemError(package.PreviewError, source.FileName);
            items.Add(new ReleasePreviewItem(package.Id, package.Number, source.DocumentId, source.DrawingNumber,
                source.FileName, source.Kind, ExpectedFormat(source.Kind), delivered, preview?.FileLength ?? 0,
                preview?.StorageRelativePath ?? string.Empty, preview?.Sha256 ?? string.Empty, error));
        }
        return items.OrderBy(item => item.DrawingNumber, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task<IReadOnlyList<DocumentVersion>> ReleasedVersionsAsync(Guid packageId, CancellationToken cancellationToken)
    {
        var result = new List<DocumentVersion>();
        var package = await repository.FindReleasePackageAsync(packageId, cancellationToken) ?? throw new PdmNotFoundException("发布包不存在。");
        foreach (var source in await repository.ListReleasePreviewSourcesAsync(packageId, cancellationToken))
        {
            var version = (await repository.ListDocumentVersionsAsync(source.DocumentId, cancellationToken))
                .Where(item => item.ReleasePackageId == packageId || source.AlreadyReleased && item.Id == source.SourceVersionId)
                .OrderByDescending(item => item.ReleasePackageId == packageId).ThenByDescending(item => item.CreatedAt).FirstOrDefault();
            var binding = package.VersionBindings?.FirstOrDefault(item => item.DocumentId == source.DocumentId);
            if (binding is { Publish: false })
            {
                var frozenDeliveryDrawing = source.Kind == DocumentKind.Drawing && ReleasePreviewPolicy.DeliversFrozenDrawings(package);
                if (frozenDeliveryDrawing || source.Kind is DocumentKind.Part or DocumentKind.Assembly)
                {
                    var frozen = await repository.FindDocumentVersionAsync(binding.DocumentId, binding.VersionId, cancellationToken);
                    if (frozen?.Sha256 == binding.Sha256)
                        version = frozen with { Preview = (frozenDeliveryDrawing ? package.PdfDeliveryArtifacts : package.ModelDeliveryArtifacts)
                            .GetValueOrDefault(source.DocumentId) };
                }
            }
            if (version is not null) result.Add(PdfTitleBlockSnapshotBuilder.DeliveryVersion(package, version));
        }
        return result;
    }

    private async Task<bool> PreviewReadableAsync(string vaultRoot, DocumentVersion? version, CancellationToken cancellationToken)
    {
        if (version?.Preview is not { } preview) return false;
        var document = await repository.FindDocumentAsync(version.DocumentId, cancellationToken);
        if (document is null || preview.Format != ExpectedFormat(document.Kind)) return false;
        var legacy = false;
        if (document.Kind == DocumentKind.Drawing)
        {
            var original = version.SourceVersionId.HasValue
                ? await repository.FindDocumentVersionAsync(version.DocumentId, version.SourceVersionId.Value, cancellationToken) : null;
            legacy = original is null || string.Equals(original.StorageRelativePath, version.StorageRelativePath, StringComparison.OrdinalIgnoreCase);
        }
        if (!legacy && !string.Equals(preview.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        return await ReleaseDeliveryFiles.MatchesAsync(StorageLocationPolicy.ResolveUnder(vaultRoot, preview.StorageRelativePath),
            preview.FileLength, preview.Sha256, cancellationToken);
    }

    /// <summary>按项目列出转图明细，可按发布包筛选（不传则列出该项目所有有转图记录的发布包）。</summary>
    public async Task<IReadOnlyList<ReleasePreviewItem>> ListProjectItemsAsync(Guid projectId, Guid? releasePackageId, CancellationToken cancellationToken)
    {
        static bool Visible(ReleasePackage package) => package.State == ReleasePackageState.Published &&
            ReleasePreviewPolicy.RequiresConversion(package) && package.PreviewState != ReleasePreviewState.None;
        if (releasePackageId is Guid id)
        {
            var target = await repository.FindReleasePackageAsync(id, cancellationToken);
            return target is not null && target.ProjectId == projectId && Visible(target)
                ? await ListPackageItemsAsync(target, cancellationToken) : [];
        }
        var packages = (await repository.ListReleasePackagesAsync(projectId, cancellationToken))
            .Where(Visible)
            .OrderByDescending(package => package.PublishedAt ?? package.CreatedAt)
            .ToArray();
        var items = new List<ReleasePreviewItem>();
        foreach (var package in packages) items.AddRange(await ListPackageItemsAsync(package, cancellationToken));
        return items;
    }

    /// <summary>
    /// 单项重试：只重新转换指定图档，保留同包其它已转好的预览；完成后按整体结果刷新发布包的转图状态。
    /// </summary>
    public async Task<ReleasePreviewItem> RetryItemAsync(Guid releasePackageId, Guid documentId, string actor, CancellationToken cancellationToken)
    {
        var items = await RetryItemsAsync(releasePackageId, [documentId], actor, cancellationToken);
        return items.First(item => item.DocumentId == documentId);
    }

    /// <summary>
    /// 批量重试：多个图档在同一个转换请求里一次性转出（引用树只下发、只解析一次），
    /// 比逐条重试快一个数量级；同样保留同包其它已转好的预览。
    /// </summary>
    public async Task<IReadOnlyList<ReleasePreviewItem>> RetryItemsAsync(Guid releasePackageId, IReadOnlyList<Guid> documentIds, string actor, CancellationToken cancellationToken, bool stampOnly = false)
    {
        var gate = PackageGate(releasePackageId);
        await gate.WaitAsync(cancellationToken);
        try { return await RetryItemsCoreAsync(releasePackageId, documentIds, actor, cancellationToken, stampOnly); }
        catch (OperationCanceledException)
        {
            var package = await repository.FindReleasePackageAsync(releasePackageId, CancellationToken.None);
            if (package?.PreviewState == ReleasePreviewState.Running)
                await repository.MarkReleasePreviewStateAsync(releasePackageId, ReleasePreviewState.Pending,
                    "转图处理被中断（服务停止或整批运行超时），已重新排队。", package.PreviewAttempts, timeProvider.GetUtcNow(), CancellationToken.None);
            throw;
        }
        finally { gate.Release(); }
    }

    private async Task<IReadOnlyList<ReleasePreviewItem>> RetryItemsCoreAsync(Guid releasePackageId, IReadOnlyList<Guid> documentIds, string actor, CancellationToken cancellationToken, bool stampOnly)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        if (package.State != ReleasePackageState.Published) throw new PdmRuleException("只有已发布的发布包可以重试转图。");
        if (!ReleasePreviewPolicy.RequiresConversion(package)) throw new PdmRuleException("该发布类型不支持转图。");
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包对应的项目不存在。");
        package = await PdfTitleBlockSnapshotBuilder.RestoreMissingLongLeadSnapshotAsync(repository, package, project, cancellationToken);
        var sources = await repository.ListReleasePreviewSourcesAsync(releasePackageId, cancellationToken);
        RequireMaterialCopySources(package, sources);
        var wanted = documentIds.ToHashSet();
        var targets = sources.Where(item => wanted.Contains(item.DocumentId)).ToArray();
        if (targets.Length == 0) throw new PdmRuleException("所选图档不在本次转图范围内。");
        var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
        var stagingDirectory = StorageLocationPolicy.ResolveUnder(vaultRoot, Path.Combine(".release-staging", package.Number));
        Directory.CreateDirectory(stagingDirectory);
        var previousItems = await ListItemsAsync(package.Id, cancellationToken);
        PartialPreviewConversionException? failures;
        await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Running, package.PreviewError, package.PreviewAttempts, timeProvider.GetUtcNow(), cancellationToken);
        try
        {
            IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews;
            var versions = (await ReleasedVersionsAsync(package.Id, cancellationToken)).ToDictionary(version => version.DocumentId);
            var missingTargets = new List<ReleasePreviewSource>();
            foreach (var target in targets)
                if (!versions.TryGetValue(target.DocumentId, out var version) || !await PreviewReadableAsync(vaultRoot, version, cancellationToken)
                    || !PreviewUpToDate(package, vaultRoot, version)
                    || !await LinkedPdfsReadyAsync(package, vaultRoot, version.DocumentId, false, cancellationToken))
                    missingTargets.Add(target);
            (previews, failures) = missingTargets.Count == 0
                ? (new Dictionary<Guid, DocumentPreviewArtifact>(), (PartialPreviewConversionException?)null)
                : await ConvertPreviewsAsync(package, project, missingTargets, stagingDirectory, cancellationToken, stampOnly);
            if (failures is not null && package.PdfTitleBlockSnapshot?.Drawings.Values.Any(d => d.RequiresMaterialFields) == true) throw failures;
            var releasedVersions = await repository.AttachReleasePreviewArtifactsAsync(package.Id, previews, cancellationToken);
            if (missingTargets.Count > 0 && releasedVersions.Count == 0 && failures is null)
                throw new PdmRuleException("该图档的交付件无法绑定，请核对发布包冻结版本后重试。");
            await CopyPreviewsIntoPublishedPathAsync(package, vaultRoot, await ReleasedVersionsAsync(package.Id, cancellationToken), cancellationToken);
            await ArchiveDeliveryAsync(package, actor, cancellationToken);
            var items = await ListItemsAsync(package.Id, cancellationToken);
            var pending = items.Where(item => !item.Succeeded).ToArray();
            var errors = pending.Select(item => $"{item.FileName}：{(failures?.Errors.GetValueOrDefault(item.DocumentId)
                ?? previousItems.FirstOrDefault(previous => previous.DocumentId == item.DocumentId)?.Error
                ?? "尚未生成预览，请单独重试。").ReplaceLineEndings(" ")}");
            await repository.MarkReleasePreviewStateAsync(package.Id,
                pending.Length == 0 ? ReleasePreviewState.Succeeded : failures?.Errors.Values.Any(reason => reason.StartsWith(PartialPreviewConversionException.WaitingForHost, StringComparison.Ordinal)) == true
                    ? ReleasePreviewState.WaitingForServer : ReleasePreviewState.Failed,
                pending.Length == 0 ? null : ItemErrorPrefix + string.Join("\n", errors),
                pending.Length == 0 ? 0 : package.PreviewAttempts,
                timeProvider.GetUtcNow(), cancellationToken);
            // 手动补转走相同的完成/失败回执，通知异常不能反写已提交的投放结果。
            try
            {
                if (pending.Length == 0)
                    await NotifyAsync(package, project, "图纸转换已完成", "补转完成，全部生产资料已投放。", "completed", cancellationToken);
                else await NotifyIncompleteAsync(package.Id, cancellationToken);
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("补转通知未送达：{0}", ex); }
            return await ListItemsAsync(package.Id, cancellationToken);
        }
        catch (PreviewServerUnavailableException exception)
        {
            await RecordFailureAsync(package.Id, exception, "release-package.preview-waiting");
            await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.WaitingForServer,
                exception.Message, package.PreviewAttempts, timeProvider.GetUtcNow(), CancellationToken.None);
            await NotifyIncompleteAsync(package.Id, cancellationToken);
            throw new PdmRuleException(exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var error = await RecordFailureAsync(package.Id, exception);
            await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Failed, error, package.PreviewAttempts, timeProvider.GetUtcNow(), CancellationToken.None);
            await NotifyIncompleteAsync(package.Id, cancellationToken);
            throw new PdmRuleException(error);
        }
        catch (OperationCanceledException)
        {
            await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Pending,
                "转图处理被中断（服务停止或整批运行超时），已重新排队。", package.PreviewAttempts, timeProvider.GetUtcNow(), CancellationToken.None);
            throw;
        }
    }

    private const string ItemErrorPrefix = PartialPreviewConversionException.ItemErrorPrefix;

    private async Task<string> RecordFailureAsync(Guid packageId, Exception exception, string action = "release-package.preview-diagnostic")
    {
        try
        {
            await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), "system",
                action, nameof(ReleasePackage), packageId.ToString(), exception.ToString()), CancellationToken.None);
        }
        catch (Exception diagnosticFailure)
        {
            // 诊断写入失败也必须继续尝试恢复任务状态，避免一次瞬时数据库故障把任务留在 Running。
            System.Diagnostics.Trace.TraceError("发布包 {0} 转图异常：{1}；诊断写入失败：{2}", packageId, exception, diagnosticFailure);
        }
        return exception switch
        {
            PdmRuleException or PdmConflictException or PartialPreviewConversionException => exception.Message,
            IOException or UnauthorizedAccessException => "生产资料写入或读取失败，请检查磁盘空间、共享目录连接和读写权限后重试。",
            _ => "生产资料处理失败，请重试；如仍失败，请联系管理员检查转图诊断日志。"
        };
    }

    private static string ItemError(string? error, string fileName)
    {
        if (error is null) return "尚未生成预览。";
        if (!error.StartsWith(ItemErrorPrefix, StringComparison.Ordinal)) return error;
        var prefix = fileName + "：";
        return error[ItemErrorPrefix.Length..].Split('\n').FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..]
            ?? "该图档尚未完成转换，请单独重试。";
    }

    private async Task<(IReadOnlyDictionary<Guid, DocumentPreviewArtifact> Artifacts, PartialPreviewConversionException? Failure)> ConvertPreviewsAsync(
        ReleasePackage package, Project project, IReadOnlyList<ReleasePreviewSource> sources, string stagingDirectory, CancellationToken cancellationToken, bool stampOnly = false)
    {
        var artifacts = new Dictionary<Guid, DocumentPreviewArtifact>();
        var errors = new Dictionary<Guid, string>();
        var copies = MaterialCopyDelivery.Selected(package).ToLookup(row => row.SourceDocumentId);
        foreach (var source in sources)
        {
            try
            {
                if (source.AlreadyReleased)
                    artifacts[source.DocumentId] = await ReusePublishedPreviewAsync(package, project, source, stagingDirectory, cancellationToken);
                else if (source.Kind == DocumentKind.Part && copies[source.DocumentId].FirstOrDefault() is { } copy
                    && await TryReuseMaterialCopyStepAsync(package, project, source, copy, stagingDirectory, cancellationToken) is { } step)
                    artifacts[source.DocumentId] = step;
            }
            catch (Exception error) when (error is PdmRuleException or PdmConflictException or IOException)
            {
                errors[source.DocumentId] = error is IOException ? "原正式预览文件无法读取，未调用转图，请检查存储连接。" : error.Message;
            }
        }
        var pending = sources.Where(source => !source.AlreadyReleased && !artifacts.ContainsKey(source.DocumentId) && !errors.ContainsKey(source.DocumentId)).ToArray();
        try
        {
            if (pending.Length > 0)
            {
                var generated = stampOnly
                    ? await previewConverter.StampCachedAsync(package, project, pending, stagingDirectory, cancellationToken)
                    : await previewConverter.GenerateAsync(package, project, pending, stagingDirectory, cancellationToken, keepExistingPreviews: true);
                foreach (var pair in generated) artifacts[pair.Key] = pair.Value;
            }
        }
        catch (PartialPreviewConversionException exception)
        {
            foreach (var pair in exception.Artifacts) artifacts[pair.Key] = pair.Value;
            foreach (var pair in exception.Errors) errors[pair.Key] = pair.Value;
        }
        catch (PdmRuleException exception) when (stampOnly)
        {
            foreach (var source in pending) errors[source.DocumentId] = "PDF发布标识待处理：" + exception.Message;
        }
        if (errors.Count == 0) await AddLinkedPdfsAsync(package, project, sources, artifacts, stagingDirectory, cancellationToken);
        return (artifacts, errors.Count == 0 ? null : new PartialPreviewConversionException(artifacts, errors,
            string.Join("\n", sources.Where(source => errors.ContainsKey(source.DocumentId)).Select(source => $"{source.FileName}：{errors[source.DocumentId]}"))));
    }

    // 正式包可以只发布工程图。关联零件仍是工作版，但同版 STEP 已由原包单独冻结。
    // 同一次批准只转换一次几何设计。依照各物料冻结的图签，从已核验的原件派生独立的生产图。
    public async Task AddLinkedPdfsAsync(ReleasePackage package, Project project, IReadOnlyList<ReleasePreviewSource> sources,
        IDictionary<Guid, DocumentPreviewArtifact> artifacts, string stagingDirectory, CancellationToken ct)
    {
        if (package.PdfTitleBlockSnapshot is not { } snapshot) return;
        var variants = snapshot.Drawings.Where(pair => pair.Value.DrawingDocumentId.HasValue)
            .ToLookup(pair => pair.Value.DrawingDocumentId!.Value, pair => pair.Key);
        if (variants.Count == 0) return;
        var root = StorageLocationPolicy.Normalize(project.VaultLocation);
        var versions = new Dictionary<Guid, DocumentVersion>();
        var origins = new Dictionary<Guid, ReleasePackage>();
        foreach (var source in sources.Where(s => s.Kind == DocumentKind.Drawing))
        {
            if (!variants.Contains(source.DocumentId)) continue;
            if (snapshot.Drawings.GetValueOrDefault(source.DocumentId) is not { RequiresMaterialFields: true } frozen
                || pdfReleaseStamp is null || !artifacts.TryGetValue(source.DocumentId, out var primary)
                || primary.Format != DocumentPreviewFormat.Pdf
                || !string.Equals(primary.SourceSha256, frozen.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || !pdfReleaseStamp.IsCurrent(StorageLocationPolicy.ResolveUnder(root, primary.StorageRelativePath), package, frozen.SourceVersionId))
                throw new PdmConflictException($"图纸{source.DrawingNumber}的主交付图签未通过校验，已停止生成关联生产图。");
            foreach (var key in variants[source.DocumentId])
            {
                var projected = MaterialCopyDelivery.ForDelivery(package, key);
                // 首份也是副本时，其他副本直接复用各自冻结的正式原图，避免串用首份的名称、型号和工艺。
                var file = frozen.StrictMaterialCopy
                    ? await ReusePublishedPreviewAsync(projected, project, source, stagingDirectory, ct, versions, origins)
                    : await CopyPreviewAsync(projected, project, source, stagingDirectory, primary, null, null, snapshot.Drawings[key], ct);
                var target = ReleaseDeliveryFiles.PreviewPath(stagingDirectory, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(StorageLocationPolicy.ResolveUnder(root, file.StorageRelativePath), target, true);
                if (!await ReleaseDeliveryFiles.MatchesAsync(target, file.FileLength, file.Sha256, ct))
                    throw new PdmConflictException("关联生产图暂存校验失败，已停止下发。");
                artifacts.Add(key, file);
            }
        }
    }

    public async Task<DocumentPreviewArtifact?> TryReuseMaterialCopyStepAsync(ReleasePackage package, Project project,
        ReleasePreviewSource source, BomItem copy, string stagingDirectory, CancellationToken cancellationToken)
    {
        if (source.Kind != DocumentKind.Part || source.AlreadyReleased || source.DocumentId != copy.SourceDocumentId
            || copy.CopiedFromReleasePackageId is not Guid originalId || !copy.CopiedFromBomItemId.HasValue
            || package.ProjectId != project.Id || copy.ProjectId != project.Id || !package.SelectedBomItemIds.Contains(copy.Id))
            throw new PdmConflictException("复制件与冻结的零件来源不匹配。");
        var original = await repository.FindReleasePackageAsync(originalId, cancellationToken);
        if (original is null || original.Id == package.Id || original.ProjectId != project.Id || original.State != ReleasePackageState.Published
            || !original.NonStandardBomSnapshot.Any(row => row.Id == copy.CopiedFromBomItemId && row.SourceDocumentId == source.DocumentId
                && row.SourceConfiguration == copy.SourceConfiguration))
            throw new PdmConflictException("无法核对复制件的原始发布包。");
        var linked = package.PdfTitleBlockSnapshot?.Drawings.Values.Any(item => item.DrawingDocumentId.HasValue
            && item.SourceBomItemIds.Contains(copy.Id)) == true;
        if (!linked) original = await MaterialCopyDelivery.EffectiveOriginAsync(repository, package, copy, original, cancellationToken);
        // 老包没有单独保存 STEP 时，保留原有的转图流程。
        if (!original.ModelDeliveryArtifacts.TryGetValue(source.DocumentId, out var step)) return null;
        bool Bound(ReleasePackage p) => p.VersionBindings?.Any(b => b.DocumentId == source.DocumentId
            && b.VersionId == source.SourceVersionId && string.Equals(b.Sha256, source.Sha256, StringComparison.OrdinalIgnoreCase)) == true;
        // 图纸单独升版时允许复用已验证的同一模型。模型也变更时，交给转换器生成新 STEP。
        if (linked && !Bound(original)) return null;
        if (!Bound(original) || !Bound(package) || step.Format != DocumentPreviewFormat.Step
            || !string.Equals(step.SourceSha256, source.Sha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(step.SourceSha256, source.SourceSha256, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("原件 STEP 与本次冻结的模型版本或内容不一致，已停止下发。");
        return await CopyPreviewAsync(package, project, source, stagingDirectory, step, original, null, null, cancellationToken);
    }

    public Task<DocumentPreviewArtifact> ReusePublishedPreviewAsync(ReleasePackage package, Project project,
        ReleasePreviewSource source, string stagingDirectory, CancellationToken cancellationToken)
        => ReusePublishedPreviewAsync(package, project, source, stagingDirectory, cancellationToken, null, null);

    private async Task<DocumentPreviewArtifact> ReusePublishedPreviewAsync(ReleasePackage package, Project project,
        ReleasePreviewSource source, string stagingDirectory, CancellationToken cancellationToken,
        Dictionary<Guid, DocumentVersion>? versions, Dictionary<Guid, ReleasePackage>? origins)
    {
        var version = versions?.GetValueOrDefault(source.DocumentId)
            ?? await repository.FindDocumentVersionAsync(source.DocumentId, source.SourceVersionId, cancellationToken)
            ?? throw new PdmRuleException("固定的正式图纸不存在，未调用转图，请核对发布来源。");
        if (version.Status != DocumentVersionStatus.Released || version.Id != source.SourceVersionId || version.DocumentId != source.DocumentId
            || !string.Equals(version.Sha256, source.Sha256, StringComparison.OrdinalIgnoreCase)
            || package.PdfTitleBlockSnapshot?.Drawings.GetValueOrDefault(source.DocumentId)?.RequiresMaterialFields == true
                && source.ExpectedFormalRevision != version.Revision.Display)
            throw new PdmConflictException("复用预览与固定正式来源不一致，未调用转图。");
        var drawing = package.PdfTitleBlockSnapshot?.Drawings.GetValueOrDefault(source.DocumentId);
        var strict = drawing?.StrictMaterialCopy == true;
        // 原正式版本可能只有发布包独立保存的PDF，或已被后续增补复用。优先采用原包冻结交付件。
        ReleasePackage? original = null;
        if (strict)
        {
            var copyId = MaterialCopyDelivery.CopyId(package, source.DocumentId);
            var copy = package.NonStandardBomSnapshot.FirstOrDefault(row => row.Id == copyId);
            if (copy?.CopiedFromReleasePackageId is not Guid originalId)
                throw new PdmConflictException("物料副本缺少原件的正式发布包，已停止下发。");
            original = origins?.GetValueOrDefault(originalId) ?? await repository.FindReleasePackageAsync(originalId, cancellationToken);
            if (original is not null)
            {
                // 缓存仅限本次同源交付，升版后的实际来源仍按每个副本独立核对。
                if (origins is not null) origins[originalId] = original;
                versions ??= [];
                versions[source.DocumentId] = version;
                original = await MaterialCopyDelivery.EffectiveOriginAsync(repository, package, copy, original, cancellationToken, versions);
            }
            if (original is null || original.Id == package.Id || original.ProjectId != project.Id || original.State != ReleasePackageState.Published
                || original.VersionBindings?.Any(binding => binding.Publish && binding.DocumentId == source.DocumentId
                    && (binding.VersionId == version.Id || binding.VersionId == version.SourceVersionId)) != true)
                throw new PdmConflictException("原正式图的发布包与当前项目或副本不匹配，已停止下发。");
        }
        if (drawing?.LinkedOriginal == true && version.ReleasePackageId.HasValue)
            original = await repository.FindReleasePackageAsync(version.ReleasePackageId.Value, cancellationToken);
        if (original?.PdfTitleBlockSnapshot?.Drawings.GetValueOrDefault(source.DocumentId) is { LinkedOriginal: true } prior)
            package = package with { PdfTitleBlockSnapshot = package.PdfTitleBlockSnapshot! with
                { ReplacedMaterialCode = prior.Values.GetValueOrDefault("materialCode") } };
        var preview = original is null ? version.Preview : original.PdfDeliveryArtifacts.GetValueOrDefault(source.DocumentId)
            ?? PdfTitleBlockSnapshotBuilder.DeliveryVersion(original, version).Preview;
        if (preview is null || preview.Format != ExpectedFormat(source.Kind)
            || !string.Equals(preview.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("原正式预览尚未就绪，未调用转图，请先恢复原发布资料。");
        return await CopyPreviewAsync(package, project, source, stagingDirectory, preview, original, version.ReleasePackageId, drawing, cancellationToken);
    }

    private async Task<DocumentPreviewArtifact> CopyPreviewAsync(ReleasePackage package, Project project,
        ReleasePreviewSource source, string stagingDirectory, DocumentPreviewArtifact preview, ReleasePackage? original,
        Guid? releaseId, PdfDrawingTitleBlockSnapshot? drawing, CancellationToken cancellationToken)
    {
        var strict = drawing?.StrictMaterialCopy == true;
        var frozenStep = original is not null && preview.Format == DocumentPreviewFormat.Step;
        var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
        var input = StorageLocationPolicy.ResolveUnder(vaultRoot, preview.StorageRelativePath);
        if (!await ReleaseDeliveryFiles.MatchesAsync(input, preview.FileLength, preview.Sha256, cancellationToken))
        {
            original ??= releaseId.HasValue ? await repository.FindReleasePackageAsync(releaseId.Value, cancellationToken) : null;
            if (string.IsNullOrWhiteSpace(original?.PublishedPath)) throw new PdmRuleException("原正式预览文件不可用，未调用转图，请恢复原发布资料。");
            input = ReleaseDeliveryFiles.PreviewPath(original.PublishedPath, preview);
            if (!File.Exists(input)) input = Path.Combine(original.PublishedPath, "previews", Path.GetFileName(preview.StorageRelativePath));
            if (!File.Exists(input)) input = Path.Combine(original.PublishedPath, Path.GetFileName(preview.StorageRelativePath));
            if (!await ReleaseDeliveryFiles.MatchesAsync(input, preview.FileLength, preview.Sha256, cancellationToken))
                throw new PdmRuleException("原正式预览及交付副本校验未通过，未调用转图，请恢复原发布资料。");
        }
        Directory.CreateDirectory(stagingDirectory);
        var temporary = Path.Combine(stagingDirectory, $"reuse-{source.DocumentId:N}-{Guid.NewGuid():N}{(preview.Format == DocumentPreviewFormat.Pdf ? ".pdf" : ".step")}");
        try
        {
            File.Copy(input, temporary, false);
            if (strict && !await ReleaseDeliveryFiles.MatchesAsync(temporary, preview.FileLength, preview.Sha256, cancellationToken))
                throw new PdmConflictException("复制过程中原正式PDF已变化，请核对后重试。");
            if (preview.Format == DocumentPreviewFormat.Pdf && pdfReleaseStamp is not null)
            {
                if (package.PdfTitleBlockSnapshot?.ActiveDeliveryId is not null)
                    await pdfReleaseStamp.ApplyAsync(package, project, source, temporary, cancellationToken);
                else await pdfReleaseStamp.ReissueAsync(package, project, source, temporary, cancellationToken);
            }
            else if (preview.Format == DocumentPreviewFormat.Pdf && package.PdfTitleBlockSnapshot is { Enabled: true })
                throw new PdmRuleException("PDF属性处理组件不可用，未调用转图，请联系管理员。");
            await using var stream = File.OpenRead(temporary);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            if (frozenStep && (stream.Length != preview.FileLength || !hash.Equals(preview.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("复制过程中原件 STEP 已变化，已停止下发。");
            var suffix = strict ? MaterialCopySuffix(drawing!) : "";
            var relative = Path.Combine(".release-previews", package.Id.ToString("N"), hash,
                $"{source.DocumentId:N}_{Path.GetFileNameWithoutExtension(source.FileName)}{suffix}{Path.GetExtension(temporary)}");
            var destination = StorageLocationPolicy.ResolveUnder(vaultRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(temporary, destination, true);
            var artifact = new DocumentPreviewArtifact(preview.Format, relative, stream.Length, hash, source.SourceSha256);
            if (strict && (!await ReleaseDeliveryFiles.MatchesAsync(destination, stream.Length, hash, cancellationToken)
                || !IsCurrentMaterialCopy(package, source.DocumentId, artifact, destination, pdfReleaseStamp)))
                throw new PdmConflictException("物料副本的PDF与本次冻结内容不一致，已停止下发。");
            return artifact;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>转出目标格式：三维零件/装配体出STEP，2D工程图出PDF。</summary>
    private static DocumentPreviewFormat ExpectedFormat(DocumentKind kind) =>
        kind == DocumentKind.Drawing ? DocumentPreviewFormat.Pdf : DocumentPreviewFormat.Step;

    private async Task CopyPreviewsIntoPublishedPathAsync(ReleasePackage package, string vaultRoot, IReadOnlyList<DocumentVersion> releasedVersions, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(package.PublishedPath) || !Directory.Exists(package.PublishedPath))
            throw new PdmRuleException("生产发布目录不可访问，请检查共享目录连接和权限后重试转图。");
        if (package.PdfTitleBlockSnapshot?.Drawings.Values.Any(d => d.DrawingDocumentId.HasValue) == true)
        {
            var current = await repository.FindReleasePackageAsync(package.Id, cancellationToken);
            if (current is null || current.ProjectId != package.ProjectId || current.PublishedPath != package.PublishedPath)
                throw new PdmConflictException("关联生产图的发布记录已变化，请重新核对。");
            var expanded = releasedVersions.ToList();
            foreach (var (key, item) in package.PdfTitleBlockSnapshot!.Drawings)
            {
                if (item.DrawingDocumentId is not Guid doc) continue;
                var version = releasedVersions.SingleOrDefault(v => v.DocumentId == doc);
                if (version is null || !current.PdfDeliveryArtifacts.TryGetValue(key, out var pdf))
                    throw new PdmConflictException("关联生产图交付件缺失，未投放生产目录。");
                expanded.Add(version with { DocumentId = key, Preview = pdf });
            }
            releasedVersions = expanded;
        }
        // 先校验全部副本，再写生产目录和清单，避免补转时把残缺副本当成可交付文件。
        var copies = new HashSet<Guid>();
        foreach (var (id, drawing) in package.PdfTitleBlockSnapshot?.Drawings.AsEnumerable() ?? [])
        {
            if (!drawing.RequiresMaterialFields) continue;
            var version = releasedVersions.FirstOrDefault(item => item.DocumentId == id);
            var physical = drawing.DrawingDocumentId.HasValue && version is not null ? version with { DocumentId = drawing.DrawingDocumentId.Value } : version;
            if (physical?.Preview is null || !await PreviewReadableAsync(vaultRoot, physical, cancellationToken)
                || !PreviewUpToDate(MaterialCopyDelivery.ForDelivery(package, id), vaultRoot, physical))
                throw new PdmConflictException("物料副本的PDF缺失或与冻结快照不一致，请重新生成副本。");
            copies.Add(id);
        }
        var delivered = new Dictionary<Guid, DocumentPreviewArtifact>();
        foreach (var version in releasedVersions)
        {
            var preview = version.Preview;
            if (preview is null || !copies.Contains(version.DocumentId) && !await PreviewReadableAsync(vaultRoot, version, cancellationToken)) continue;
            var source = StorageLocationPolicy.ResolveUnder(vaultRoot, preview.StorageRelativePath);
            var target = ReleaseDeliveryFiles.PreviewPath(package.PublishedPath, preview);
            if (!await ReleaseDeliveryFiles.MatchesAsync(target, preview.FileLength, preview.Sha256, cancellationToken))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var temporary = target + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    File.Copy(source, temporary, false);
                    if (!await ReleaseDeliveryFiles.MatchesAsync(temporary, preview.FileLength, preview.Sha256, cancellationToken))
                        throw new PdmRuleException("预览文件投放后校验不一致，请检查生产目录并重试转图。");
                    File.Move(temporary, target, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            delivered[version.DocumentId] = preview;
        }
        await ReleaseDeliveryFiles.RefreshManifestAsync(package, delivered, cancellationToken);
    }

    private async Task<(int Count, bool Verified)> ArchiveDeliveryAsync(ReleasePackage package, string actor, CancellationToken cancellationToken)
    {
        if (releaseDeliveryArchive is null) return (0, true);
        int count;
        try { count = await releaseDeliveryArchive.ArchiveAsync(package.Id, actor, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var error = await RecordFailureAsync(package.Id, exception, "release-package.delivery-archive-diagnostic");
            var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken);
            if (project is not null)
                await NotifyAsync(package, project, "发布资料归档未完成", $"BOM及发布资料归档异常：{error}", "archive", cancellationToken);
            return (0, false);
        }
        await repository.ResolveUserNotificationsAsync([ReleasePreviewNotifications.Source(package.Id, "archive"), $"release-package:{package.Id:N}:archive"], timeProvider.GetUtcNow(), cancellationToken);
        return (count, true);
    }

    private async Task NotifyIncompleteAsync(Guid packageId, CancellationToken ct)
    {
        var package = await repository.FindReleasePackageAsync(packageId, ct);
        if (package is null) return;
        var project = await repository.FindProjectAsync(package.ProjectId, ct);
        if (project is not null) await ReleasePreviewNotifications.NotifyIncompleteAsync(repository, package, project, timeProvider.GetUtcNow(), ct);
    }

    private async Task NotifyAsync(
        ReleasePackage package, Project project, string title, string detail, string kind, CancellationToken cancellationToken, bool archiveVerified = false)
    {
        await ReleasePreviewNotifications.NotifyAsync(repository, package, project, title, detail, kind, timeProvider.GetUtcNow(), cancellationToken, archiveVerified);
    }
}
