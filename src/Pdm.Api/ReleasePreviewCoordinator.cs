using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

/// <summary>转图（发布预览生成）的单飞协调器：后台定时触发与页面手动重试共用同一次运行。</summary>
public sealed class ReleasePreviewCoordinator(
    IServiceScopeFactory scopeFactory,
    ILogger<ReleasePreviewCoordinator> logger,
    IHostApplicationLifetime applicationLifetime)
{
    /// <summary>整批运行的兜底时长：必须大于单次转图超时，否则单张图纸还没转完就被整批截断。</summary>
    private static readonly TimeSpan ExtraRunDuration = TimeSpan.FromMinutes(5);
    private const int DefaultTimeoutMinutes = 30;
    private readonly object gate = new();
    private Task? activeRun;

    public bool TryStart(string triggerKind)
    {
        lock (gate)
        {
            if (activeRun is { IsCompleted: false }) return false;
            activeRun = RunAsync(triggerKind);
            return true;
        }
    }

    private async Task RunAsync(string triggerKind)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<ReleasePreviewService>();
            var settings = await scope.ServiceProvider.GetRequiredService<IPdmRepository>().GetSystemSettingsAsync(CancellationToken.None);
            var conversion = settings.PreviewConversion;
            var timeoutMinutes = conversion?.Mode == PreviewConversionMode.Remote
                ? conversion.GetConfiguredServers().Where(server => !server.Disabled)
                    .GroupBy(server => server.AgentUrl.Trim().TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
                    .Sum(group => group.Max(server => server.TimeoutMinutes))
                : conversion?.TimeoutMinutes ?? DefaultTimeoutMinutes;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(applicationLifetime.ApplicationStopping);
            timeout.CancelAfter(TimeSpan.FromMinutes(timeoutMinutes) + ExtraRunDuration);
            var processed = await service.ProcessPendingAsync(timeout.Token);
            if (processed > 0) logger.LogInformation("发布转图任务处理完成 {Count} 项（{Trigger}）。", processed, triggerKind);
        }
        catch (OperationCanceledException) when (applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            logger.LogInformation("发布转图任务随应用停止而中断。");
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("发布转图任务达到单次运行上限被终止，剩余任务会在下一轮重试。");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "发布转图任务执行失败，剩余任务会在下一轮重试。");
        }
    }
}

/// <summary>发布审批完成后的单飞协调器：审批接口只落库为“发布中”，实际发布在后台续跑。</summary>
public sealed class ReleasePublishingCoordinator(
    IServiceScopeFactory scopeFactory,
    ILogger<ReleasePublishingCoordinator> logger,
    IHostApplicationLifetime applicationLifetime)
{
    private readonly object gate = new();
    private Task? activeRun;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> activePackages = new();

    public bool TryStart(string triggerKind)
    {
        lock (gate)
        {
            if (activeRun is { IsCompleted: false }) return false;
            activeRun = RunAsync(triggerKind);
            return true;
        }
    }

    private async Task RunAsync(string triggerKind)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
            foreach (var packageId in await repository.ListPublishingReleasePackageIdsAsync(20, applicationLifetime.ApplicationStopping))
            {
                if (activePackages.TryAdd(packageId, 0)) _ = PublishPackageAsync(packageId, triggerKind);
            }
        }
        catch (OperationCanceledException) when (applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            logger.LogInformation("后台发布任务随应用停止而中断。");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "后台发布任务执行失败，下一轮会继续重试。");
        }
    }

    private async Task PublishPackageAsync(Guid packageId, string triggerKind)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var workflow = scope.ServiceProvider.GetRequiredService<PdmWorkflowService>();
            var cancellationToken = applicationLifetime.ApplicationStopping;
            ReleasePublishingProgress.Set(packageId, "读取发布单");
            var publishing = workflow.ResumePublishAsync(packageId, cancellationToken);
            while (!publishing.IsCompleted)
            {
                if (await Task.WhenAny(publishing, Task.Delay(TimeSpan.FromSeconds(30), cancellationToken)) == publishing) break;
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogWarning("后台发布尚未完成 {PackageId}：{Phase}", packageId, ReleasePublishingProgress.Describe(packageId));
            }
            var result = await publishing;
            ReleasePublishingProgress.Set(packageId, result.State == Upton.Pdm.Domain.ReleasePackageState.Published ? "发布完成" : "等待转图重试");
            if (result.State == Upton.Pdm.Domain.ReleasePackageState.Published)
                logger.LogInformation("后台发布完成 {PackageId}（{Trigger}）。", packageId, triggerKind);
        }
        catch (OperationCanceledException) when (applicationLifetime.ApplicationStopping.IsCancellationRequested) { }
        catch (Exception exception) { logger.LogError(exception, "后台发布 {PackageId} 执行失败，下一轮检查状态继续处理。", packageId); }
        finally { activePackages.TryRemove(packageId, out _); }
    }
}

/// <summary>后台恢复重启前中断的转图，补登记归档，并由原发布协调器续跑发布。</summary>
public sealed class PublishRecoveryHostedService(
    IServiceScopeFactory scopeFactory,
    ReleasePublishingCoordinator publishingCoordinator,
    TimeProvider clock,
    IConfiguration configuration,
    ILogger<PublishRecoveryHostedService> logger) : BackgroundService
{
    // 宿主在启动各后台服务之前构造服务列表。在此固定边界，不能在调度执行或重试时重新取时间。
    private readonly DateTimeOffset startedBefore = clock.GetUtcNow();
    private readonly IConfigurationSection settings = PlmConfiguration.GetSection(configuration, "PublishRecovery");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RecoverPreviewsAsync(stoppingToken);
            stoppingToken.ThrowIfCancellationRequested();
            await ReconcileDeliveriesAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "服务启动时补登记发布成品归档失败。");
        }
        finally
        {
            if (!stoppingToken.IsCancellationRequested) publishingCoordinator.TryStart("StartupRecovery");
        }
    }

    private async Task RecoverPreviewsAsync(CancellationToken cancellationToken)
    {
        var retries = Math.Clamp(settings.GetValue("RetryCount", 2), 0, 5);
        var delay = TimeSpan.FromMilliseconds(Math.Clamp(settings.GetValue("RetryDelayMilliseconds", 1000), 1, 30000));
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
                // 只有这条带状态及启动时间条件的更新可以重试。即使上次已提交但回执丢失，也不会再次更新。
                var recovered = await repository.RecoverInterruptedPreviewRunsAsync(
                    "转图处理被服务重启打断，已重新排队。", startedBefore, cancellationToken);
                if (recovered > 0 || attempt > 0)
                    logger.LogInformation("启动转图恢复第 {Attempt} 次检查完成，本次重新排队 {Count} 项。", attempt + 1, recovered);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) when (attempt < retries && !cancellationToken.IsCancellationRequested
                && (MySqlReadResilience.IsConnectionFailure(error) || MySqlReadResilience.IsCommandTimeout(error)))
            {
                logger.LogWarning(error, "启动转图恢复暂时无法访问数据库，将在 {DelayMs} 毫秒后第 {Retry} 次重试。",
                    delay.TotalMilliseconds, attempt + 1);
                await Task.Delay(delay, clock, cancellationToken);
            }
            catch (Exception error)
            {
                logger.LogError(error, "启动转图恢复未完成，保留原任务状态。归档补登记和发布续跑独立继续。");
                return;
            }
        }
    }

    private async Task ReconcileDeliveriesAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        try
        {
            var previewService = scope.ServiceProvider.GetRequiredService<ReleasePreviewService>();
            var archivedPackages = 0;
            foreach (var packageId in await repository.ListRecentPublishedReleasePackageIdsAsync(20, cancellationToken))
            {
                if (await previewService.ReconcileDeliveryAsync(packageId, cancellationToken) > 0) archivedPackages++;
            }
            if (archivedPackages > 0) logger.LogInformation("服务启动时补登记发布成品归档 {Count} 个发布包。", archivedPackages);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "补登记发布成品归档失败。");
            await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), clock.GetUtcNow(),
                "system", "release-package.delivery-archive-backfill-failed", nameof(ReleasePackage), Guid.Empty.ToString(),
                "补登记发布成品归档失败，请核对发布目录及数据库连接。"), cancellationToken);
        }
    }
}

/// <summary>后台定时重试转图：发布不受影响，转图成功或最终失败后由服务本身发消息反馈。</summary>
public sealed class ReleasePreviewRetryHostedService(
    ReleasePreviewCoordinator coordinator,
    ILogger<ReleasePreviewRetryHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                coordinator.TryStart("Scheduled");
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "发布转图定时重试循环异常，下一轮继续。");
            }
        }
    }
}

/// <summary>兜底续跑后台发布，覆盖审批接口触发时已有任务正在执行的情况。</summary>
public sealed class ReleasePublishingRetryHostedService(
    ReleasePublishingCoordinator coordinator,
    ILogger<ReleasePublishingRetryHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                coordinator.TryStart("Scheduled");
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "后台发布定时续跑循环异常，下一轮继续。 ");
            }
        }
    }
}
