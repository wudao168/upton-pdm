using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Protocol;

namespace Upton.Pdm.Infrastructure;

public sealed class PdmPreviewWorkerOptions
{
    public const string SectionName = "Pdm:PreviewWorker";

    public string WorkerPath { get; set; } = Path.Combine(
        AppContext.BaseDirectory,
        "preview-worker",
        "Upton.Pdm.SolidWorks.PreviewWorker.exe");

    public int TimeoutMinutes { get; set; } = 30;
    public bool AllowLocalExecution { get; set; } = true;
}

public sealed partial class SolidWorksServerPreviewConverter : IServerPreviewConverter, IAssemblyPreviewConverter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly PdmPreviewWorkerOptions settings;
    private readonly IPdmRepository? repository;
    private readonly HttpClient httpClient;
    private readonly IPdfReleaseStampProcessor? pdfReleaseStamp;
    private readonly PdmStorageOptions storage;

    public SolidWorksServerPreviewConverter(IOptions<PdmPreviewWorkerOptions> options, IPdmRepository? repository = null, HttpClient? httpClient = null,
        IPdfReleaseStampProcessor? pdfReleaseStamp = null, IOptions<PdmStorageOptions>? storageOptions = null)
    {
        settings = options.Value;
        this.repository = repository;
        this.pdfReleaseStamp = pdfReleaseStamp;
        storage = storageOptions?.Value ?? new PdmStorageOptions();
        this.httpClient = httpClient ?? new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15), AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<IReadOnlyDictionary<Guid, FormalDrawingSource>> FinalizeDrawingsAsync(
        ReleasePackage package, Project project, IReadOnlyList<ReleasePreviewSource> sources,
        string stagingDirectory, CancellationToken cancellationToken)
    {
        var drawings = sources.Where(source => source.Kind == DocumentKind.Drawing).ToArray();
        if (drawings.Length == 0) return new Dictionary<Guid, FormalDrawingSource>();
        if (repository is null) throw new PdmRuleException("无法核对正式图纸来源版本。");
        var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
        var result = new Dictionary<Guid, FormalDrawingSource>();
        foreach (var source in drawings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReleasePublishingProgress.Set(package.Id, $"核对审批冻结工程图：{source.FileName}");
            var version = await repository.FindDocumentVersionAsync(source.DocumentId, source.SourceVersionId, cancellationToken)
                ?? throw new PdmConflictException($"工程图{source.DrawingNumber}的审批源版本不存在。");
            if (version.Status != DocumentVersionStatus.Work || !string.Equals(version.Sha256, source.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException($"工程图{source.DrawingNumber}的审批源版本不匹配。");
            var revision = version.Revision.Release().Display;
            BomDrawingRevision.ValidateDrawingProperties(version, revision, source.FileName);
            if (!string.IsNullOrWhiteSpace(source.ExpectedFormalRevision)
                && !string.Equals(source.ExpectedFormalRevision, revision, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException($"工程图{source.DrawingNumber}的冻结版次已变化。");
            await VerifySourceAsync(source, StorageLocationPolicy.ResolveUnder(vaultRoot, source.StorageRelativePath), cancellationToken);
            // 正式版本直接引用批准的不可变源文件；版次保留在PLM记录中，不向工程图写入批注或二维码。
            result.Add(source.DocumentId, new FormalDrawingSource(source.SourceVersionId,
                source.StorageRelativePath, source.FileLength, source.Sha256, revision, string.Empty));
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(
        ReleasePackage package,
        Project project,
        IReadOnlyList<ReleasePreviewSource> sources,
        string stagingDirectory,
        CancellationToken cancellationToken) =>
        await GenerateAsync(package, project, sources, stagingDirectory, cancellationToken, keepExistingPreviews: false);

    public async Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(
        ReleasePackage package,
        Project project,
        IReadOnlyList<ReleasePreviewSource> sources,
        string stagingDirectory,
        CancellationToken cancellationToken,
        bool keepExistingPreviews) => await GenerateCoreAsync(package, project, sources, stagingDirectory, cancellationToken, false);

    public Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> StampCachedAsync(ReleasePackage package, Project project,
        IReadOnlyList<ReleasePreviewSource> sources, string directory, CancellationToken ct) =>
        GenerateCoreAsync(package, project, sources, directory, ct, true);

    public Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateReviewAsync(ReleasePackage package, Project project,
        IReadOnlyList<ReleasePreviewSource> sources, string directory, CancellationToken ct) =>
        GenerateCoreAsync(package, project, sources, directory, ct, false, true);

    private async Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateCoreAsync(ReleasePackage package, Project project,
        IReadOnlyList<ReleasePreviewSource> sources, string stagingDirectory, CancellationToken cancellationToken, bool stampOnly, bool reviewOnly = false)
    {
        var conversionSettings = repository is null
            ? PreviewConversionSettings.Default
            : (await repository.GetSystemSettingsAsync(cancellationToken)).PreviewConversion ?? PreviewConversionSettings.Default;
        conversionSettings = SelectPreviewServers(conversionSettings, project.OrganizationId);
        conversionSettings = await LimitToOwnerAsync(project, package.Id, conversionSettings, cancellationToken);
        var remote = conversionSettings.Mode == PreviewConversionMode.Remote;
        if (!remote && !OperatingSystem.IsWindows())
            throw new PdmRuleException("本机SolidWorks转换只能在Windows服务器运行；如需在其他电脑转图，请在系统设置中选择远程转图服务器。");

        var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
        var previewRelativeRoot = Path.Combine(reviewOnly ? ".review-previews" : ".release-previews", package.Id.ToString("N"));
        var previewRoot = StorageLocationPolicy.ResolveUnder(vaultRoot, previewRelativeRoot);
        var stagingPreviewRoot = StorageLocationPolicy.ResolveUnder(stagingDirectory, "previews");
        var workRoot = Path.Combine(storage.ConversionWorkRoot, "release-preview", package.Id.ToString("N"), Guid.NewGuid().ToString("N"));
        var sourceRoot = Path.Combine(workRoot, "sources");
        var outputRoot = Path.Combine(workRoot, "outputs");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(outputRoot);
        // 正式版本可能已提交而发布状态尚未更新，重入时也不得清空已挂接的不可变预览。
        Directory.CreateDirectory(previewRoot);
        Directory.CreateDirectory(stagingPreviewRoot);

        try
        {
            var jobs = new List<PreviewJob>();
            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourcePath = StorageLocationPolicy.ResolveUnder(vaultRoot, source.StorageRelativePath);
                await VerifySourceAsync(source, sourcePath, cancellationToken);
                var extension = source.Kind == DocumentKind.Drawing ? ".pdf" : ".step";
                var outputFileName = $"{source.DocumentId:N}_{Path.GetFileNameWithoutExtension(source.FileName)}{extension}";
                jobs.Add(new PreviewJob(
                    source.DocumentId,
                    source.Kind,
                    source.FileName,
                    sourcePath,
                    Path.Combine(outputRoot, outputFileName),
                    source.Sha256));
            }

            // 转图范围可能只含部分图档（例如仅非标件BOM物料），但 SolidWorks 打开装配体时必须能解析被引用的其它零件，
            // 而转图代理只解压 manifest 里列出的文件，因此这些图档也要作为任务下发（只提供文件、不转出、不回收结果）。
            var referenceJobs = await ResolveReferenceJobsAsync(package, vaultRoot, jobs, outputRoot, cancellationToken);
            var conversionJobs = jobs.Concat(referenceJobs).ToArray();
            var duplicateFileName = conversionJobs
                .GroupBy(job => job.FileName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicateFileName is not null)
                throw new PdmRuleException($"发布引用树包含重名源文件{duplicateFileName.Key}，无法安全重建SolidWorks引用关系。");

            // 转图结果缓存：同一套源文件（含引用树）指纹相同则直接复用上次生成的 STEP/PDF，
            // 重新发布同一套BOM、或对已转好的图档再点一次重试时不再调用转图电脑。
            var cacheRoot = ResolvePreviewCacheRoot(vaultRoot);
            var cacheFingerprint = package.Id.ToString("N") + "_" + ComputeConversionFingerprint(conversionJobs);
            var pendingJobs = new List<PreviewJob>();
            var cachedReports = new Dictionary<Guid, (DrawingDeliveryEvidence? Evidence, string? Hash, DrawingPdfDeliveryCheck.Report Report)>();
            foreach (var job in jobs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await TryRestoreFromCacheAsync(cacheRoot, cacheFingerprint, job, cancellationToken, cachedReports)) continue;
                pendingJobs.Add(job);
            }

            IReadOnlyDictionary<Guid, string> errors = new Dictionary<Guid, string>();
            if (stampOnly && pendingJobs.Count > 0)
                throw new PdmRuleException("缺少与冻结图纸及引用版本一致的原始PDF缓存，请使用重新转图。");
            if (pendingJobs.Count > 0)
            {
                var runJobs = pendingJobs.Concat(referenceJobs).ToArray();
                if (!remote) await HostAsync(project, package.Id, new(project.Id, project.OrganizationId,
                    PreviewPackageHost.Local, null, Environment.MachineName, null), cancellationToken);
                errors = remote
                    ? await RunRemoteAgentAsync(conversionSettings, runJobs, workRoot, outputRoot, cancellationToken, package.State == ReleasePackageState.Publishing ? package.Id : null,
                        new PreviewAgentContext(null, project.Code, "PLM发布转图", runJobs.FirstOrDefault(job => job.DocumentId == package.RootDocumentId)?.FileName, package.Number, package.Id), waitForServer: false, project: project)
                    : await RunLocalWorkerAsync(conversionSettings, runJobs, sourceRoot, workRoot, outputRoot, cancellationToken);
                PrunePreviewCache(cacheRoot);
            }

            var itemErrors = errors.ToDictionary(item => item.Key, item => item.Value);
            var artifacts = new Dictionary<Guid, DocumentPreviewArtifact>();
            var newlyConverted = pendingJobs.Select(job => job.DocumentId).ToHashSet();
            var byDocument = jobs.ToDictionary(job => job.DocumentId);
            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (errors.ContainsKey(source.DocumentId)) continue;
                var job = byDocument[source.DocumentId];
                if (!File.Exists(job.OutputPath) || new FileInfo(job.OutputPath).Length == 0)
                {
                    itemErrors[source.DocumentId] = remote
                        ? $"转图服务器未生成图档{source.DrawingNumber}的预览文件。"
                        : $"服务器未生成图档{source.DrawingNumber}的预览文件。";
                    continue;
                }
                DrawingDeliveryEvidence? evidence = null;
                DrawingPdfDeliveryCheck.Report? report = null;
                string? rawHash = null;
                if (source.Kind == DocumentKind.Drawing)
                {
                    try
                    {
                        if (cachedReports.TryGetValue(job.DocumentId, out var cachedReport))
                            (evidence, rawHash, report) = cachedReport;
                        else
                            (evidence, rawHash, report) = await ReadRawDeliveryAsync(job, source.DrawingNumber, cancellationToken);
                    }
                    catch (Exception error) when (error is PdmRuleException or PdmConflictException)
                    {
                        itemErrors[source.DocumentId] = error.Message;
                        continue;
                    }
                }
                if (newlyConverted.Contains(source.DocumentId))
                    await StoreToCacheAsync(cacheRoot, cacheFingerprint, job, cancellationToken);
                var outputName = Path.GetFileName(job.OutputPath);
                if (!reviewOnly && source.Kind == DocumentKind.Drawing && pdfReleaseStamp is not null)
                {
                    try
                    {
                        await pdfReleaseStamp.ApplyAsync(package, project, source, job.OutputPath, cancellationToken);
                        rawHash = null;
                        report = DrawingPdfDeliveryCheck.Read(job.OutputPath, source.DrawingNumber, evidence, report);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception error) when (error is PdmRuleException or PdmConflictException)
                    {
                        // Keep the successfully converted PDF available. Only its supplemental stamp needs retrying.
                        itemErrors[source.DocumentId] = (package.PdfTitleBlockSnapshot is { Enabled: true } ? "PDF填写或发布标识待处理：" : "PDF已生成，发布标识待补：") + error.Message;
                        if (package.PdfTitleBlockSnapshot is { Enabled: true }) continue;
                        rawHash = null;
                        try { report = DrawingPdfDeliveryCheck.Read(job.OutputPath, source.DrawingNumber, evidence, report); }
                        catch (PdmRuleException readbackError)
                        {
                            itemErrors[source.DocumentId] = readbackError.Message;
                            continue;
                        }
                    }
                }
                var sha256 = rawHash ?? await ComputeSha256Async(job.OutputPath, cancellationToken);
                var vaultPreviewPath = Path.Combine(previewRoot, sha256, outputName);
                var stagingPreviewPath = Path.Combine(stagingPreviewRoot, sha256, outputName);
                Directory.CreateDirectory(Path.GetDirectoryName(vaultPreviewPath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(stagingPreviewPath)!);
                foreach (var destination in new[] { vaultPreviewPath, stagingPreviewPath })
                {
                    if (await ReleaseDeliveryFiles.MatchesAsync(destination, new FileInfo(job.OutputPath).Length, sha256, cancellationToken)) continue;
                    var temporary = destination + $".{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.Copy(job.OutputPath, temporary, false);
                        if (!await ReleaseDeliveryFiles.MatchesAsync(temporary, new FileInfo(job.OutputPath).Length, sha256, cancellationToken))
                            throw new PdmConflictException($"图档{source.DrawingNumber}的预览写入后校验失败，请检查存储目录。");
                        File.Move(temporary, destination, true);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
                artifacts[source.DocumentId] = new DocumentPreviewArtifact(
                    source.Kind == DocumentKind.Drawing ? DocumentPreviewFormat.Pdf : DocumentPreviewFormat.Step,
                    Path.GetRelativePath(vaultRoot, vaultPreviewPath),
                    new FileInfo(vaultPreviewPath).Length,
                    sha256,
                    source.SourceSha256);
                if (report is not null)
                {
                    try { await WriteDeliveryReviewAsync(vaultPreviewPath, source, sha256, report, evidence, cancellationToken); }
                    catch (PdmRuleException error) { itemErrors[source.DocumentId] = error.Message; }
                }
            }
            if (itemErrors.Count > 0)
                throw new PartialPreviewConversionException(artifacts, itemErrors,
                    string.Join("\n", sources.Where(source => itemErrors.ContainsKey(source.DocumentId))
                        .Select(source => $"{source.FileName}：{itemErrors[source.DocumentId].ReplaceLineEndings(" ")}")));
            return artifacts;
        }
        catch (PartialPreviewConversionException) { throw; }
        finally
        {
            DeleteDirectory(workRoot);
        }
    }

    private static PreviewConversionSettings SelectPreviewServers(PreviewConversionSettings conversion, Guid? companyId)
    {
        if (conversion.Mode != PreviewConversionMode.Remote)
        {
            if (conversion.TimeoutMinutes is < 1 or > 120) throw new PdmRuleException("图纸转换超时必须设置为1到120分钟。");
            return conversion;
        }

        if (conversion.GetConfiguredServers().Count == 0)
            throw new PreviewServerUnavailableException("暂时没有已登记的远程转图服务器，等待登记后重试。");
        var eligible = conversion.GetEnabledServers(companyId);
        if (eligible.Count == 0)
            throw new PreviewServerUnavailableException("当前项目所属公司没有已勾选的转图服务器，等待管理员启用后重试。");
        if (eligible.Any(server => !Uri.TryCreate(server.AgentUrl.Trim(), UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")))
            throw new PdmRuleException("转图服务器地址格式不正确，请在系统设置中核对地址。");
        if (eligible.Any(server => server.TimeoutMinutes is < 1 or > 120))
            throw new PdmRuleException("每台转图服务器的超时必须设置为1到120分钟。");
        return conversion with { Servers = eligible };
    }

    /// <summary>本机转换：把源文件复制到临时工作目录后调用SolidWorks转换程序。</summary>
    private async Task<IReadOnlyDictionary<Guid, string>> RunLocalWorkerAsync(
        PreviewConversionSettings conversion,
        IReadOnlyList<PreviewJob> jobs,
        string sourceRoot,
        string workRoot,
        string outputRoot,
        CancellationToken cancellationToken)
    {
        if (!settings.AllowLocalExecution)
            throw new PreviewServerUnavailableException("本机禁止转图，请登记远程转图服务器并选择远程转换，任务等待远程服务器接单。");
        _ = outputRoot;
        var workerPath = Path.GetFullPath(settings.WorkerPath);
        if (!File.Exists(workerPath)) throw new PdmRuleException($"服务器SolidWorks转换程序不存在：{workerPath}");
        var workerJobs = new List<PreviewWorkerJob>();
        foreach (var job in jobs)
        {
            var workspaceSourcePath = Path.Combine(sourceRoot, job.FileName);
            File.Copy(job.SourcePath, workspaceSourcePath, false);
            if (jobs.Any(item => item.AssemblyPreview))
                File.SetAttributes(workspaceSourcePath, File.GetAttributes(workspaceSourcePath) & ~FileAttributes.ReadOnly);
            workerJobs.Add(new PreviewWorkerJob(job.DocumentId, workspaceSourcePath, job.OutputPath, job.Kind.ToString(), job.Convert, job.ReleaseRevision, job.QrContent, job.AssemblyPreview, job.Configuration));
        }
        var manifestPath = Path.Combine(workRoot, "manifest.json");
        var resultPath = Path.Combine(workRoot, "result.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new PreviewWorkerManifest(workerJobs), JsonOptions), cancellationToken);
        await RunWorkerAsync(workerPath, conversion.TimeoutMinutes, manifestPath, resultPath, cancellationToken);
        var result = JsonSerializer.Deserialize<PreviewWorkerResult>(await File.ReadAllTextAsync(resultPath, cancellationToken), JsonOptions)
            ?? throw new PdmRuleException("服务器转换程序没有返回有效结果。");
        var errors = ValidateWorkerResult(result, jobs);
        await PersistWorkerDeliveryEvidenceAsync(result, jobs, errors, cancellationToken);
        return errors;
    }

    /// <summary>远程转换：把源文件打包发给转图电脑上的转图代理，取回转换结果。</summary>
    private async Task<IReadOnlyDictionary<Guid, string>> RunRemoteAgentAsync(
        PreviewConversionSettings conversion,
        IReadOnlyList<PreviewJob> jobs,
        string workRoot,
        string outputRoot,
        CancellationToken cancellationToken, Guid? publishingPackageId = null, PreviewAgentContext? context = null, bool waitForServer = true, Project? project = null)
    {
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remaining = jobs.Where(job => job.Convert).Select(job => job.DocumentId).ToHashSet();
        var failures = new Dictionary<Guid, string>();
        var multi = context?.PackageId is null && conversion.Servers.Select(server => server.AgentUrl.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        IReadOnlyDictionary<Guid, string> AwaitStandby()
        {
            if (remaining.Count == jobs.Count(job => job.Convert))
                throw new PreviewServerUnavailableException("本批任务等待可用转图服务器，已保留队列。");
            foreach (var id in remaining)
                failures[id] = PartialPreviewConversionException.WaitingForHost + failures[id];
            return failures;
        }
        while (true)
        {
            if (publishingPackageId is Guid waitingId) ReleasePublishingProgress.Set(waitingId, "等待空闲转图服务器");
            PreviewAgentPool.Lease lease;
            try
            {
                lease = await PreviewAgentPool.AcquireAsync(conversion,
                    $"{context?.RequestId} · {remaining.Count} 个图档", httpClient, cancellationToken, waitForServer && tried.Count == 0, tried);
            }
            catch (PreviewServerUnavailableException) when (remaining.Count < jobs.Count(job => job.Convert))
            {
                return AwaitStandby();
            }
            using (lease)
            {
                var settings = lease.Settings;
                var url = settings.NormalizedAgentUrl;
                var serverName = lease.Name;
                if (context?.PackageId is Guid boundId)
                {
                    if (project == null) throw new PdmConflictException("无法确认发布包所属项目。");
                    await HostAsync(project, boundId, new(project.Id, project.OrganizationId, url, lease.AgentId,
                        lease.Machine, lease.WorkerVersion), cancellationToken);
                }
                var attempt = Guid.NewGuid();
                var attemptRoot = Directory.CreateDirectory(Path.Combine(workRoot, attempt.ToString("N"))).FullName;
                var attemptJobs = jobs.Select(job => job with { Convert = remaining.Contains(job.DocumentId) }).ToArray();
                var attemptContext = context is null ? null : context with { DispatchId = attempt.ToString("N"), AgentId = lease.AgentId };
                tried.Add(url);
                using var completed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var monitor = MonitorHostAsync(url, lost, completed.Token);
                var trace = context?.PackageId is Guid packageId ? PreviewDispatchHistory.Start(storage.ConversionWorkRoot, packageId,
                    attempt, serverName, remaining.ToArray()) : null;
                try
                {
                    var result = await SendOrRecoverAsync(settings, attemptJobs, attemptRoot, serverName, publishingPackageId, attemptContext, waitForServer, lost.Token, trace);
                    lost.Token.ThrowIfCancellationRequested();
                    trace?.Finish(result);
                    foreach (var id in remaining.ToArray())
                    {
                        if (!result.TryGetValue(id, out var reason)) { failures.Remove(id); remaining.Remove(id); }
                        else { failures[id] = reason; if (!HostStartupFailure(reason)) remaining.Remove(id); }
                    }
                    if (remaining.Count == 0) return failures;
                    if (!multi)
                    {
                        PreviewAgentPool.ReportFault(url, 15);
                        return failures;
                    }
                    PreviewAgentPool.ReportFault(url);
                    if (tried.Count >= conversion.Servers.Count) return AwaitStandby();
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                    (error is AgentTransportException or PreviewServerUnavailableException or HttpRequestException or HttpIOException || lost.IsCancellationRequested))
                {
                    var reason = lost.IsCancellationRequested ? "转图服务器心跳中断" : error is HttpRequestException or HttpIOException ? "读取代理结果时连接中断" : error.Message;
                    trace?.End(reason);
                    if (!multi)
                    {
                        if (error is PreviewServerUnavailableException) throw;
                        PreviewAgentPool.ReportFault(url, 15);
                        if (lost.IsCancellationRequested)
                            throw new PreviewServerUnavailableException("原转图主机心跳中断，等待原机恢复后继续。", error);
                        if (error is AgentTransportException) throw new PdmRuleException(error.Message);
                        throw;
                    }
                    PreviewAgentPool.ReportFault(url);
                    foreach (var id in remaining) failures[id] = reason;
                    if (tried.Count >= conversion.Servers.Count)
                    {
                        if (remaining.Count < jobs.Count(job => job.Convert)) return AwaitStandby();
                        throw new PreviewServerUnavailableException("本次可用转图服务器均未完成任务，等待空闲服务器后重试。", error);
                    }
                }
                catch (Exception) { trace?.End("任务中断或转换结果未通过校验"); throw; }
                finally { completed.Cancel(); await monitor; }
            }
        }
    }

    private static bool HostStartupFailure(string reason) =>
        reason.StartsWith("转图主机启动失败：", StringComparison.Ordinal) || reason.Contains("专用SolidWorks", StringComparison.OrdinalIgnoreCase) && (reason.Contains("启动") || reason.Contains("未就绪"))
        || reason.Contains("本批次SolidWorks启动失败", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("未找到已安装的SolidWorks程序", StringComparison.OrdinalIgnoreCase);

    private async Task MonitorHostAsync(string url, CancellationTokenSource lost, CancellationToken ct)
    {
        var misses = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probe.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    using var response = await httpClient.GetAsync(url + "/health", probe.Token);
                    misses = response.IsSuccessStatusCode ? 0 : misses + 1;
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { misses++; }
                if (misses >= 3 && !ct.IsCancellationRequested) { lost.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private sealed class AgentTransportException(string message, bool allowReplay = true) : PdmRuleException(message)
    {
        internal bool AllowReplay => allowReplay;
    }

    private async Task<IReadOnlyDictionary<Guid, string>> SendOrRecoverAsync(PreviewConversionSettings conversion,
        IReadOnlyList<PreviewJob> jobs, string workRoot, string serverName, Guid? publishingPackageId,
        PreviewAgentContext? context, bool waitForServer, CancellationToken ct, PreviewDispatchHistory? trace)
    {
        try { return await SendAttemptAsync(conversion, jobs, workRoot, serverName, publishingPackageId, context, waitForServer, ct, trace); }
        catch (Exception error) when (!ct.IsCancellationRequested && context?.AgentId != null && context.DispatchId != null &&
            !string.IsNullOrWhiteSpace(conversion.AgentToken) &&
            error is HttpRequestException or HttpIOException or AgentTransportException { AllowReplay: true }
                or PreviewServerUnavailableException { InnerException: HttpRequestException })
        {
            trace?.Step("回传中断，正在原机取回结果");
            // 派单回执可能已落盘。只向同一主机查询一次，未取到时保留原故障的重试语义。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{conversion.NormalizedAgentUrl}/result/{context.DispatchId}");
            request.Headers.Add("X-UPLM-Preview-Agent", context.AgentId);
            PreviewAgentProtocol.AddToken(request, conversion.AgentToken);
            var path = Path.Combine(workRoot, "recovered.zip");
            try
            {
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    await using (var file = File.Create(path))
                        await response.Content.CopyToAsync(file, timeout.Token);
                    return await MaterializeAgentResponseAsync(path, jobs, context.DispatchId, true, trace, ct);
                }
            }
            catch (Exception recovery) when (!ct.IsCancellationRequested &&
                recovery is HttpRequestException or HttpIOException or OperationCanceledException) { }
            throw;
        }
    }

    private async Task<IReadOnlyDictionary<Guid, string>> SendAttemptAsync(PreviewConversionSettings conversion,
        IReadOnlyList<PreviewJob> jobs, string workRoot, string serverName, Guid? publishingPackageId,
        PreviewAgentContext? context, bool waitForServer, CancellationToken cancellationToken, PreviewDispatchHistory? trace)
    {
        if (publishingPackageId is Guid assignedId) ReleasePublishingProgress.Set(assignedId, $"已分配 {serverName}，准备发送转图文件");
        var requestPath = Path.Combine(workRoot, "request.zip");
        var manifest = new PreviewAgentManifest(jobs
            .Select(job => new PreviewAgentJob(job.DocumentId, job.Kind.ToString(), job.FileName, Path.GetFileName(job.OutputPath), job.Convert, job.ReleaseRevision, job.QrContent, job.AssemblyPreview, job.Configuration))
            .ToArray(), context);
        using (var archive = ZipFile.Open(requestPath, ZipArchiveMode.Create))
        {
            var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Fastest);
            await using (var stream = manifestEntry.Open())
                await JsonSerializer.SerializeAsync(stream, manifest, JsonOptions, cancellationToken);
            foreach (var job in jobs)
            {
                var fileEntry = archive.CreateEntry($"sources/{job.FileName}", CompressionLevel.Fastest);
                await using var target = fileEntry.Open();
                await using var source = File.OpenRead(job.SourcePath);
                await source.CopyToAsync(target, cancellationToken);
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(conversion.TimeoutMinutes));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{conversion.NormalizedAgentUrl}/convert")
        {
            Content = new StreamContent(File.OpenRead(requestPath))
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        if (!string.IsNullOrWhiteSpace(conversion.AgentToken)) PreviewAgentProtocol.AddToken(request, conversion.AgentToken);

        if (context?.AgentId != null) request.Headers.Add("X-UPLM-Preview-Agent", context.AgentId);

        // 只有本方法自己的计时器到点才算“超过N分钟”；HttpClient 自身超时、连接中断等取消按真实耗时和原因反馈，
        // 否则 15 秒的连接超时或 HttpClient 默认 100 秒超时都会被误报成“超过60分钟”。
        var stopwatch = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            if (publishingPackageId is Guid runningId) ReleasePublishingProgress.Set(runningId, $"向 {serverName} 发送文件并等待转换结果");
            trace?.Step("传输至转图主机");
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw RemoteTimeout(conversion);
        }
        catch (OperationCanceledException exception)
        {
            throw new AgentTransportException($"调用转图服务器在{DescribeElapsed(stopwatch.Elapsed)}后被中断（等不到转图电脑响应）：{DescribeReason(exception)}");
        }
        catch (HttpRequestException exception)
        {
            if (waitForServer) throw new AgentTransportException($"无法连接转图服务器{conversion.NormalizedAgentUrl}（等待{DescribeElapsed(stopwatch.Elapsed)}）：{DescribeReason(exception)}");
            throw new PreviewServerUnavailableException($"无法连接转图服务器{conversion.NormalizedAgentUrl}，等待恢复后自动重试。", exception);
        }

        using (response)
        {
            try
            {
                if (!response.IsSuccessStatusCode)
                {
                    var detail = await response.Content.ReadAsStringAsync(timeout.Token);
                    if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                        throw new AgentTransportException($"转图服务器{serverName}拒绝了转换请求，请核对该服务器的访问令牌。", false);
                    if (!waitForServer && response.StatusCode is System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.TooManyRequests)
                        throw new PreviewServerUnavailableException("转图服务器暂时无法接收任务，等待恢复后自动重试。");
                    if ((int)response.StatusCode is 502 or 503 or 504 || HostStartupFailure(PreviewAgentProtocol.DescribeError(detail)))
                        throw new AgentTransportException($"转图主机无法执行本次任务：{PreviewAgentProtocol.DescribeError(detail)}", false);
                    throw new PdmRuleException($"转图服务器返回错误({(int)response.StatusCode})：{PreviewAgentProtocol.DescribeError(detail)}");
                }
                var responsePath = Path.Combine(workRoot, "response.zip");
                await using (var content = await response.Content.ReadAsStreamAsync(timeout.Token))
                await using (var file = File.Create(responsePath))
                    await content.CopyToAsync(file, timeout.Token);
                return await MaterializeAgentResponseAsync(responsePath, jobs, context?.DispatchId, context?.AgentId != null, trace, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw RemoteTimeout(conversion);
            }
            catch (OperationCanceledException exception)
            {
                throw new AgentTransportException($"读取转图服务器结果在{DescribeElapsed(stopwatch.Elapsed)}后被中断：{DescribeReason(exception)}");
            }
        }
    }

    /// <summary>
    /// 收集引用树上的其余图档（不转出、只作为 SolidWorks 解析引用的参考文件）：文件缺失或指纹不符时跳过，
    /// 避免因为与本次转图无关的文件阻断转换。
    /// </summary>
    private async Task<IReadOnlyList<PreviewJob>> ResolveReferenceJobsAsync(
        ReleasePackage package,
        string vaultRoot,
        IReadOnlyList<PreviewJob> jobs,
        string outputRoot,
        CancellationToken cancellationToken)
    {
        if (repository is null) return [];
        var referenceSources = await repository.ListReleaseReferenceSourcesAsync(package.Id, cancellationToken);
        if (referenceSources.Count == 0) return [];
        var jobNames = jobs.Select(job => job.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var referenceJobs = new List<PreviewJob>();
        foreach (var source in referenceSources)
        {
            if (package.State == ReleasePackageState.Publishing) ReleasePublishingProgress.Set(package.Id, $"校验引用文件：{source.FileName}");
            cancellationToken.ThrowIfCancellationRequested();
            if (jobNames.Contains(source.FileName)) continue;
            var path = StorageLocationPolicy.ResolveUnder(vaultRoot, source.StorageRelativePath);
            if (!File.Exists(path)) continue;
            var info = new FileInfo(path);
            if (info.Length != source.FileLength) continue;
            var sha256 = await ComputeSha256Async(path, cancellationToken);
            if (!string.Equals(sha256, source.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
            var extension = source.Kind == DocumentKind.Drawing ? ".pdf" : ".step";
            referenceJobs.Add(new PreviewJob(source.DocumentId, source.Kind, source.FileName, path,
                Path.Combine(outputRoot, $"reference_{source.DocumentId:N}{extension}"), sha256, Convert: false));
        }
        return referenceJobs;
    }

    /// <summary>解析转图代理返回的压缩包：校验 result.json 并把每个图档的 STEP/PDF 落到输出路径。</summary>
    private static async Task<IReadOnlyDictionary<Guid, string>> MaterializeAgentResponseAsync(string responsePath, IReadOnlyList<PreviewJob> jobs, string? dispatchId, bool requireDispatch, PreviewDispatchHistory? trace, CancellationToken cancellationToken)
    {
        trace?.Step("已回传，校验转换结果");
        using (var archive = ZipFile.OpenRead(responsePath))
        {
            var resultEntry = archive.GetEntry("result.json") ?? throw new PdmRuleException("转图服务器没有返回结果文件。");
            PreviewWorkerResult result;
            await using (var stream = resultEntry.Open())
            {
                result = await JsonSerializer.DeserializeAsync<PreviewWorkerResult>(stream, JsonOptions, cancellationToken)
                    ?? throw new PdmRuleException("转图服务器结果文件无效。");
            }
            trace?.Durations(result.DurationMs);
            if ((requireDispatch || result.DispatchId is not null) && result.DispatchId != dispatchId)
                throw new PdmConflictException("返回结果不属于当前派单，已拒绝写入。");
            var errors = ValidateWorkerResult(result, jobs);
            foreach (var job in jobs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!job.Convert || errors.ContainsKey(job.DocumentId)) continue;
                var outputName = Path.GetFileName(job.OutputPath);
                var outputEntry = archive.GetEntry($"outputs/{outputName}")
                    ?? throw new PdmRuleException($"转图服务器未返回预览文件{outputName}。");
                outputEntry.ExtractToFile(job.OutputPath, true);
            }
            await PersistWorkerDeliveryEvidenceAsync(result, jobs, errors, cancellationToken);
            return errors;
        }
    }

    private static IReadOnlyDictionary<Guid, string> ValidateWorkerResult(PreviewWorkerResult result, IReadOnlyList<PreviewJob> jobs)
    {
        if (jobs.Any(job => job.AssemblyPreview) && result.AssemblyPreviewVersion != 1)
            throw new PdmRuleException("转图代理尚不支持最新装配预览，请更新转图代理及转换程序后重试，不能用旧装配显示数据代替最新预览。");
        if (result.Items is null)
        {
            if (!result.Success) throw new PdmRuleException(string.IsNullOrWhiteSpace(result.Error) ? "转图服务器生成STEP/PDF失败。" : result.Error);
            return new Dictionary<Guid, string>();
        }
        var expected = jobs.Where(job => job.Convert).Select(job => job.DocumentId).ToHashSet();
        if (result.Items.Count != expected.Count || !expected.SetEquals(result.Items.Select(item => item.DocumentId)))
            throw new PdmRuleException("转图服务器返回的逐项结果不完整或重复，请升级转图代理后重试。");
        if (result.Success != result.Items.All(item => item.Success))
            throw new PdmRuleException("转图服务器返回的汇总状态与逐项结果不一致，请检查转图代理日志。");
        return result.Items.Where(item => !item.Success).ToDictionary(item => item.DocumentId,
            item => item.FailureKind == "HostStartup" ? "转图主机启动失败：" + item.Error
                : string.IsNullOrWhiteSpace(item.Error) ? "该图档转换失败，请在转图电脑打开检查后单独重试。" : item.Error);
    }

    /// <summary>转图结果缓存目录（与发布包预览目录同级）。</summary>
    private static string ResolvePreviewCacheRoot(string vaultRoot) =>
        StorageLocationPolicy.ResolveUnder(vaultRoot, Path.Combine(".release-previews", "_cache"));

    /// <summary>
    /// 把本次转换的全部输入（需要转出的图档 + 引用文件）折叠成一个指纹：指纹相同说明输入完全一致，
    /// 可以直接复用上次生成的 STEP/PDF，不必再调用转图电脑。
    /// </summary>
    private static string ComputeConversionFingerprint(IReadOnlyList<PreviewJob> jobs)
    {
        var builder = new StringBuilder();
        foreach (var job in jobs.OrderBy(item => item.DocumentId))
        {
            builder.Append(job.DocumentId.ToString("N")).Append('|')
                .Append(job.FileName).Append('|')
                .Append(job.SourceSha256).Append('|').Append(job.Configuration).Append('|')
                .Append(job.ReleaseRevision).Append('|').Append(job.QrContent).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string CacheFilePath(string cacheRoot, string fingerprint, PreviewJob job) =>
        Path.Combine(cacheRoot, $"{fingerprint}_{job.DocumentId:N}{Path.GetExtension(job.OutputPath)}");

    private static async Task<bool> TryRestoreFromCacheAsync(string cacheRoot, string fingerprint, PreviewJob job,
        CancellationToken cancellationToken, IDictionary<Guid, (DrawingDeliveryEvidence? Evidence, string? Hash,
            DrawingPdfDeliveryCheck.Report Report)>? reports = null)
    {
        var cached = CacheFilePath(cacheRoot, fingerprint, job);
        try
        {
            if (!File.Exists(cached) || new FileInfo(cached).Length == 0) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(job.OutputPath)!);
            await using (var source = File.OpenRead(cached))
            await using (var target = File.Create(job.OutputPath))
                await source.CopyToAsync(target, cancellationToken);
            if (job.Kind == DocumentKind.Drawing)
            {
                if (File.Exists(DeliveryEvidencePath(cached)))
                    File.Copy(DeliveryEvidencePath(cached), DeliveryEvidencePath(job.OutputPath), overwrite: true);
                var proof = await ReadRawDeliveryAsync(job, job.FileName, cancellationToken);
                if (reports is not null) reports[job.DocumentId] = proof;
            }
            return true;
        }
        catch (Exception error) when (error is PdmRuleException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("转图缓存复核 {0} · {1}", job.DocumentId, error);
            if (File.Exists(job.OutputPath)) File.Delete(job.OutputPath);
            if (File.Exists(DeliveryEvidencePath(job.OutputPath))) File.Delete(DeliveryEvidencePath(job.OutputPath));
            return false;
        }
    }

    /// <summary>缓存写失败不影响本次转图，下一次可重新生成。</summary>
    private static async Task StoreToCacheAsync(string cacheRoot, string fingerprint, PreviewJob job, CancellationToken cancellationToken)
    {
        var cached = CacheFilePath(cacheRoot, fingerprint, job);
        var temp = cached + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var evidenceTemp = temp + ".json";
        try
        {
            if (!File.Exists(job.OutputPath) || new FileInfo(job.OutputPath).Length == 0) return;
            Directory.CreateDirectory(cacheRoot);
            await using (var source = File.OpenRead(job.OutputPath))
            await using (var target = File.Create(temp))
                await source.CopyToAsync(target, cancellationToken);
            if (job.Kind == DocumentKind.Drawing && File.Exists(DeliveryEvidencePath(job.OutputPath)))
                File.Copy(DeliveryEvidencePath(job.OutputPath), evidenceTemp);
            File.Move(temp, cached, overwrite: true);
            if (job.Kind == DocumentKind.Drawing)
            {
                if (File.Exists(evidenceTemp)) File.Move(evidenceTemp, DeliveryEvidencePath(cached), overwrite: true);
                else if (File.Exists(DeliveryEvidencePath(cached))) File.Delete(DeliveryEvidencePath(cached));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("转图缓存写入 {0} · {1}", job.DocumentId, exception);
        }
        finally
        {
            foreach (var file in new[] { temp, evidenceTemp })
                try { if (File.Exists(file)) File.Delete(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { System.Diagnostics.Trace.TraceWarning("转图缓存临时文件清理 · {0}", error.Message); }
        }
    }

    private const int PreviewCacheMaxFiles = 2000;

    private static void PrunePreviewCache(string cacheRoot)
    {
        try
        {
            var files = new DirectoryInfo(cacheRoot).GetFiles().Where(file =>
                file.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
                file.Extension.Equals(".step", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (files.Length <= PreviewCacheMaxFiles) return;
            foreach (var file in files.OrderBy(item => item.LastWriteTimeUtc).Take(files.Length - PreviewCacheMaxFiles))
            {
                try
                {
                    file.Delete();
                    var evidence = DeliveryEvidencePath(file.FullName);
                    if (File.Exists(evidence)) File.Delete(evidence);
                }
                catch (IOException) { }
            }
        }
        catch (Exception)
        {
        }
    }

    private static AgentTransportException RemoteTimeout(PreviewConversionSettings conversion) =>
        new($"调用转图服务器超过{conversion.TimeoutMinutes}分钟，已终止本次发布转换。");

    private static string DescribeElapsed(TimeSpan elapsed) =>
        elapsed.TotalMinutes >= 1 ? $"{elapsed.TotalMinutes:0.#}分钟" : $"{elapsed.TotalSeconds:0.#}秒";

    private static string DescribeReason(Exception exception) =>
        exception.InnerException is null || exception.InnerException.Message == exception.Message
            ? exception.Message
            : $"{exception.Message}（{exception.InnerException.Message}）";

    private async Task RunWorkerAsync(string workerPath, int timeoutMinutes, string manifestPath, string resultPath, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(workerPath)
        {
            WorkingDirectory = Path.GetDirectoryName(workerPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(manifestPath);
        startInfo.ArgumentList.Add(resultPath);
        using var process = Process.Start(startInfo) ?? throw new PdmRuleException("服务器SolidWorks转换进程无法启动。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(timeoutMinutes));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw new PdmRuleException($"服务器生成STEP/PDF超过{timeoutMinutes}分钟，已终止本次发布转换。");
        }
        var standardOutput = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorOutput = await process.StandardError.ReadToEndAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(errorOutput) ? standardOutput : errorOutput;
            throw new PdmRuleException($"服务器SolidWorks转换失败：{detail.Trim()}");
        }
        if (!File.Exists(resultPath)) throw new PdmRuleException("服务器SolidWorks转换未生成结果文件。");
    }

    private static async Task VerifySourceAsync(ReleasePreviewSource source, string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) throw new PdmRuleException($"发布源文件不存在：{source.FileName}");
        var info = new FileInfo(path);
        if (info.Length != source.FileLength) throw new PdmConflictException($"发布源文件{source.FileName}大小已变化，请重新创建发布包。");
        var sha256 = await ComputeSha256Async(path, cancellationToken);
        if (!string.Equals(sha256, source.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException($"发布源文件{source.FileName}指纹已变化，请重新创建发布包。");
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var input = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
    }

    private void DeleteDirectory(string path)
    {
        var target = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(target);
        var assemblyRoot = Path.GetFullPath(Path.Combine(storage.ConversionWorkRoot, "assembly-preview"));
        var releaseRoot = Path.GetFullPath(Path.Combine(storage.ConversionWorkRoot, "release-preview"));
        var allowedParent = string.Equals(parent, assemblyRoot, StringComparison.OrdinalIgnoreCase)
            || parent is not null && Guid.TryParseExact(Path.GetFileName(parent), "N", out _)
                && string.Equals(Path.GetDirectoryName(parent), releaseRoot, StringComparison.OrdinalIgnoreCase);
        if (!allowedParent || !Guid.TryParseExact(Path.GetFileName(target), "N", out _))
            throw new InvalidOperationException("转图临时目录越界，已停止清理。");
        try
        {
            if (!Directory.Exists(target)) return;
            foreach (var file in Directory.EnumerateFiles(target, "*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(target, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 临时副本清理失败留在诊断中，不能覆盖已完成的转换结果或真正的转图错误。
            Trace.TraceError("转图临时目录清理失败：{0}；{1}", target, error);
        }
    }

    private sealed record PreviewWorkerManifest(IReadOnlyList<PreviewWorkerJob> Jobs);
    private sealed record PreviewWorkerJob(Guid DocumentId, string SourcePath, string OutputPath, string Kind, bool Convert = true, string? ReleaseRevision = null, string? QrContent = null, bool AssemblyPreview = false, string? Configuration = null);
    private sealed record PreviewWorkerResult(bool Success, string? Error, IReadOnlyList<PreviewWorkerItem>? Items = null, int AssemblyPreviewVersion = 0, string? DispatchId = null, IReadOnlyDictionary<Guid,long>? DurationMs = null);
    private sealed record PreviewWorkerItem(Guid DocumentId, bool Success, string? Error, string? FailureKind = null,
        DrawingDeliveryEvidence? Delivery = null);

    private sealed record PreviewJob(Guid DocumentId, DocumentKind Kind, string FileName, string SourcePath, string OutputPath, string SourceSha256, bool Convert = true, string? ReleaseRevision = null, string? QrContent = null, bool AssemblyPreview = false, string? Configuration = null);
    private sealed record PreviewAgentContext(string? Initiator, string ProjectCode, string Source, string? RootFileName, string RequestId, Guid? PackageId = null, string? DispatchId = null, string? AgentId = null);
    private sealed record PreviewAgentManifest(IReadOnlyList<PreviewAgentJob> Jobs, PreviewAgentContext? Context = null);
    private sealed record PreviewAgentJob(Guid DocumentId, string Kind, string FileName, string OutputName, bool Convert = true, string? ReleaseRevision = null, string? QrContent = null, bool AssemblyPreview = false, string? Configuration = null);
}

/// <summary>API服务器与转图电脑上“转图代理”之间的约定（zip 包结构：manifest.json + sources/**；返回 result.json + outputs/**）。</summary>
public static class PreviewAgentProtocol
{
    public const string TokenHeader = PlmHttpContract.AgentTokenHeader;
    public const string HealthPath = "/health";
    public const string ConvertPath = "/convert";

    public static void AddToken(HttpRequestMessage request, string token) => PlmHttpContract.AddAgentToken(request.Headers, token);

    public static string DescribeError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "无错误详情";
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String)
                return Truncate(error.GetString());
        }
        catch (JsonException)
        {
        }
        return Truncate(body);
    }

    private static string Truncate(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length <= 500 ? text : text[..500];
    }
}
