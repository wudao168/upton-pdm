using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public sealed class MaterialU9SyncBatchHostedService(
    IServiceProvider serviceProvider,
    TimeProvider timeProvider,
    ILogger<MaterialU9SyncBatchHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ItemLease = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await ProcessNextAsync(stoppingToken))
                    await Task.Delay(IdleDelay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "U9C material sync batch worker failed; polling will continue.");
                await Task.Delay(IdleDelay, stoppingToken);
            }
        }
    }

    private async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IMaterialRepository>();
        var synchronizer = scope.ServiceProvider.GetRequiredService<MaterialCodeSynchronizationService>();
        var automation = scope.ServiceProvider.GetRequiredService<ApprovalU9AutomationService>();
        var retries = scope.ServiceProvider.GetRequiredService<IBomU9AutomationRetryStore>();
        var processedAny = false;
        for (var index = 0; index < 50; index++)
        {
            var now = timeProvider.GetUtcNow();
            var claim = await repository.ClaimNextSyncBatchItemAsync(now, now.Add(ItemLease), cancellationToken);
            if (claim is null) break;
            processedAny = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ItemLease - TimeSpan.FromMinutes(1));
            try
            {
                if (claim.Reclaimed
                    && await repository.FindSyncTaskAsync(claim.Item.TaskId, timeout.Token) is { Status: MaterialSyncStatus.Pending })
                    throw new PdmRuleException("上次同步已中断，U9C写入结果待核对，请先回查原料号。");
                var result = await SynchronizeAsync(synchronizer, claim, timeout.Token);
                await repository.CompleteSyncBatchItemAsync(
                    claim.Batch.Id,
                    claim.Item.Id,
                    result.Completed ? MaterialSyncBatchItemStatus.Succeeded : MaterialSyncBatchItemStatus.Waiting,
                    result.Message,
                    timeProvider.GetUtcNow(),
                    CancellationToken.None);
                if (result.Completed && claim.BomHeaderApplicationId is null)
                    await ContinueHeaderBomSynchronizationAsync(repository, automation, retries, claim.Item.TaskId,
                        claim.Batch.RequestedBy, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "U9C material sync batch item {BatchItemId} failed.", claim.Item.Id);
                var message = exception switch
                {
                    U9MaterialTemporaryException when claim.BomHeaderApplicationId.HasValue =>
                        MaterialCodeSynchronizationService.BomHeaderTransientPrefix + exception.Message,
                    PdmRuleException or PdmConflictException or PdmNotFoundException or UnauthorizedAccessException
                        or U9MaterialTemporaryException => exception.Message,
                    OperationCanceledException => "本次料品同步已超时，请核对U9C回执后再试。",
                    _ => "料品同步执行失败，请查看同步记录并联系系统管理员。"
                };
                if (claim.Automatic || claim.BomHeaderApplicationId.HasValue || claim.Reclaimed)
                    await synchronizer.RecordAutomaticBlockAsync(claim.Item.TaskId, claim.Batch.RequestedBy, message,
                        claim.Reclaimed ? now : null, CancellationToken.None);
                await repository.CompleteSyncBatchItemAsync(
                    claim.Batch.Id,
                    claim.Item.Id,
                    MaterialSyncBatchItemStatus.Failed,
                    message,
                    timeProvider.GetUtcNow(),
                    CancellationToken.None);
            }
        }
        return processedAny;
    }

    private async Task<MaterialCodeSynchronizationResult> SynchronizeAsync(MaterialCodeSynchronizationService synchronizer,
        MaterialSyncBatchClaim claim, CancellationToken ct)
    {
        if (claim.BomHeaderApplicationId is Guid applicationId)
            return await synchronizer.SynchronizeBomHeaderAsync(applicationId, claim.Item.TaskId, claim.Batch.RequestedBy, ct);
        if (!claim.Automatic)
            return await synchronizer.SynchronizeTaskAsync(claim.Item.TaskId, claim.Batch.RequestedBy, claim.Batch.RequestedRole, ct);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await synchronizer.SynchronizeAutomaticTaskAsync(claim.Item.TaskId, claim.Batch.RequestedBy, ct);
            }
            catch (U9MaterialTemporaryException) when (attempt < 2)
            {
                // 只有确认未发起写入的临时异常允许在当前租约内重试。
                await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 2 : 6), timeProvider, ct);
            }
        }
    }

    private async Task ContinueHeaderBomSynchronizationAsync(
        IMaterialRepository materials,
        ApprovalU9AutomationService automation,
        IBomU9AutomationRetryStore retries,
        Guid syncTaskId,
        string actor,
        CancellationToken cancellationToken)
    {
        var application = (await materials.ListMaterialCodeApplicationsAsync(null, null, cancellationToken))
            .FirstOrDefault(item => item.BomHeaderKind is not null && item.SyncTaskId == syncTaskId);
        if (application is null) return;
        try
        {
            var result = await automation.ContinueAfterMaterialSyncAsync(application.ProjectId, actor, cancellationToken);
            logger.LogInformation("BOM表头料号 {ApplicationId} 同步完成后已续跑 U9C BOM：{Stage}。", application.Id, result.Stage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await retries.ScheduleAsync(application.ProjectId, application.BomHeaderKind!.Value,
                "表头料品已回查，BOM后续处理待重试。", timeProvider.GetUtcNow(), cancellationToken);
            logger.LogWarning(exception, "BOM表头料号 {ApplicationId} 已同步，但自动续跑 U9C BOM 失败。", application.Id);
        }
    }
}
