using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

/// <summary>
/// 持续补排队：料品批准与批次创建之间中断，或非标发布仅生成预览时，自动恢复首次同步。
/// 已发布的冻结非标件可恢复未执行过的权限拒绝任务。旧版误拦的已批准料号仅补排队一次。
/// </summary>
public sealed class MaterialU9PendingSyncSeederHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<MaterialU9PendingSyncSeederHostedService> logger,
    TimeProvider timeProvider) : BackgroundService
{
    private const string SystemActor = "system:u9-material-sync";
    private const int BatchSize = 200;
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ScanInterval, timeProvider, stoppingToken);
                await SeedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "U9C material sync recovery failed; the next scan will continue.");
            }
        }
    }

    private async Task SeedAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var materials = scope.ServiceProvider.GetRequiredService<IMaterialRepository>();
        var batches = scope.ServiceProvider.GetRequiredService<MaterialSyncBatchService>();
        var candidates = new List<Guid>();
        var recoveredProjects = new HashSet<Guid>();
        foreach (var task in await materials.ListSyncTasksAsync(cancellationToken))
        {
            if (task.BomHeaderKind is not null) continue;
            if (task.AttemptCount != 0 || task.Status != MaterialSyncStatus.PreviewReady
                && (task.Status != MaterialSyncStatus.Failed || task.LastError != MaterialCodeSynchronizationService.LegacySourceLookupFailure)) continue;
            var material = await materials.FindMaterialAsync(task.MaterialId, cancellationToken);
            if (material is null) continue;
            if (task.Operation == MaterialSyncOperation.Create && (material.IsArchived || material.U9SyncConfirmed)) continue;
            if (task.Operation != MaterialSyncOperation.SetAvailability && (material.IsArchived || material.ApprovalStatus != MaterialApprovalStatus.Approved)) continue;
            if (task.Operation != MaterialSyncOperation.Create && material.MasterOwner != MaterialMasterOwner.Pdm) continue;
            if (task.MaterialCodeApplicationId.HasValue
                && !await MaterialCodeSynchronizationService.HasApprovedMaterialRequestAsync(materials, task, material, cancellationToken)) continue;
            var attempted = await materials.ListSyncBatchItemsForTaskAsync(task.Id, cancellationToken);
            if (task.Operation == MaterialSyncOperation.Create && material.MasterOwner == MaterialMasterOwner.Pdm
                && (task.LastError == MaterialCodeSynchronizationService.LegacySourceLookupFailure || attempted.Count > 0)
                && attempted.All(item => item.Status == MaterialSyncBatchItemStatus.Failed
                    && item.Message == MaterialCodeSynchronizationService.LegacySourceLookupFailure)
                && await MaterialCodeSynchronizationService.HasApprovedMaterialRequestAsync(materials, task, material, cancellationToken))
            {
                candidates.Add(task.Id);
                continue;
            }
            if (task.Status != MaterialSyncStatus.PreviewReady) continue;
            if (attempted.Count > 0)
            {
                if (!attempted.All(item => item.Status == MaterialSyncBatchItemStatus.Failed
                    && item.Message == MaterialCodeSynchronizationService.SyncPermissionDenied)) continue;
                var synchronization = scope.ServiceProvider.GetRequiredService<MaterialCodeSynchronizationService>();
                try
                {
                    if (await synchronization.TrySynchronizePublishedMaterialAsync(task, material, SystemActor, cancellationToken) is Guid projectId)
                    {
                        recoveredProjects.Add(projectId);
                        logger.LogInformation("Recovered U9C creation task {TaskId} from an approved publication.", task.Id);
                    }
                    else
                    {
                        await synchronization.RecordAutomaticBlockAsync(task.Id, SystemActor,
                            "此前批次在权限校验时中止，未执行U9C写入。缺少可核实的原发布依据，待核对后恢复。",
                            null, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "U9C creation task {TaskId} could not be recovered from its publication.", task.Id);
                }
                continue;
            }
            candidates.Add(task.Id);
        }

        foreach (var projectId in recoveredProjects)
        {
            var automation = scope.ServiceProvider.GetRequiredService<ApprovalU9AutomationService>();
            try { await automation.ContinueAfterMaterialSyncAsync(projectId, SystemActor, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                var retries = scope.ServiceProvider.GetRequiredService<IBomU9AutomationRetryStore>();
                await retries.ScheduleAsync(projectId, ProjectBomHeaderKind.NonStandard,
                    "料品已回查，BOM后续处理待重试。", timeProvider.GetUtcNow(), cancellationToken);
                logger.LogWarning(exception, "Unable to continue U9C BOM synchronization after recovering published materials for {ProjectId}.", projectId);
            }
        }

        if (candidates.Count == 0) return;
        var queued = 0;
        foreach (var chunk in candidates.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await batches.CreateAutomaticAsync(chunk, SystemActor, cancellationToken);
                queued += chunk.Length;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Queueing one recovered U9C material sync batch failed; the next scan will retry unscheduled tasks.");
            }
        }
        if (queued > 0)
            logger.LogInformation("Queued {Count} previously unscheduled U9C material sync task(s).", queued);
    }
}
