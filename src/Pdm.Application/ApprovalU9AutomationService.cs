using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public enum ApprovalU9AutomationStage
{
    NotRequested,
    ItemSyncFailed,
    WaitingForDependencies,
    BomSyncFailed,
    Completed
}

public sealed record ApprovalU9BomOutcome(
    Guid ProjectId,
    string ProjectCode,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ProjectBomHeaderKind Kind,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ProjectBomU9AutomaticState? State,
    string Message,
    bool Failed = false);

public sealed record ApprovalU9AutomationResult(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ApprovalU9AutomationStage Stage,
    string Message,
    MaterialSyncExecutionResult? ItemSync,
    IReadOnlyList<ApprovalU9BomOutcome> Boms);

public sealed class ApprovalU9AutomationService(
    IMaterialRepository materials,
    IPdmRepository repository,
    U9MaterialIntegrationService materialIntegration,
    ProjectBomU9SyncService bomSync,
    TimeProvider timeProvider,
    IReleaseDeliveryObserver? releaseDeliveryObserver = null,
    IBomU9AutomationRetryStore? retryStore = null,
    U9RuntimePolicy? u9Policy = null)
{
    private readonly IBomU9AutomationRetryStore retries = retryStore ?? BomU9AutomationRetryQueue.Fallback;
    private static readonly ProjectBomHeaderKind[] SyncOrder =
    [
        ProjectBomHeaderKind.Standard,
        ProjectBomHeaderKind.NonStandard,
        ProjectBomHeaderKind.Electrical,
        ProjectBomHeaderKind.Master
    ];

    public async Task<ApprovalU9AutomationResult> RunAfterApprovalAsync(
        MaterialCodeApplication application,
        PdmMaterial? material,
        MaterialSyncTask? task,
        string actor,
        CancellationToken cancellationToken)
    {
        if (application.Status != MaterialCodeApplicationStatus.Approved || material is null)
            return new(ApprovalU9AutomationStage.NotRequested, "本次处理未批准料号，不执行U9C自动串联。", null, []);

        if (u9Policy?.ReadOnly == true)
            return new(ApprovalU9AutomationStage.NotRequested, U9RuntimePolicy.PausedMessage, null, []);
        MaterialSyncExecutionResult? itemSync = null;
        try
        {
            if (task is not null && task.Status != MaterialSyncStatus.Succeeded)
                itemSync = await materialIntegration.ExecuteApprovedTaskAsync(task.Id, actor, cancellationToken);
            else if (!material.U9SyncConfirmed)
                return await RecordAsync(application, actor, new(
                    ApprovalU9AutomationStage.ItemSyncFailed,
                    "料号已批准，但未找到可执行的U9C料品同步任务；请在同步任务页修复后重试。",
                    null,
                    []), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return await RecordAsync(application, actor, new(
                ApprovalU9AutomationStage.ItemSyncFailed,
                $"料号已批准，U9C料品同步失败：{exception.Message}",
                null,
                []), cancellationToken);
        }

        ApprovalU9AutomationResult result;
        try
        {
            var pipeline = await ContinueAfterMaterialSyncAsync(application.ProjectId, actor, cancellationToken);
            result = pipeline with { ItemSync = itemSync };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            result = new(
                ApprovalU9AutomationStage.BomSyncFailed,
                $"U9C料品已同步，但BOM自动串联失败：{exception.Message}",
                itemSync,
                []);
        }
        return await RecordAsync(application, actor, result, cancellationToken);
    }

    public Task<ApprovalU9AutomationResult> ContinueAfterMaterialSyncAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken,
        ProjectBomHeaderKind? retryKind = null,
        int attempt = 0) =>
        ContinueAsync(projectId, actor, cancellationToken, retryKind, attempt, null);

    public Task<ApprovalU9AutomationResult> ContinueAfterReleaseAsync(Guid projectId, string actor,
        ProjectBomHeaderKind[] releasedKinds, CancellationToken ct) =>
        ContinueAsync(projectId, actor, ct, null, 0, releasedKinds);

    private async Task<ApprovalU9AutomationResult> ContinueAsync(Guid projectId, string actor, CancellationToken cancellationToken,
        ProjectBomHeaderKind? retryKind, int attempt, ProjectBomHeaderKind[]? releasedKinds)
    {
        if (u9Policy?.ReadOnly == true)
            return new(ApprovalU9AutomationStage.NotRequested, U9RuntimePolicy.PausedMessage, null, []);
        var targets = new List<(Project Project, bool MasterOnly)>();
        var current = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("同步任务对应的项目不存在。");
        targets.Add((current, false));
        var visited = new HashSet<Guid> { current.Id };
        while (!retryKind.HasValue && current.ParentProjectId is Guid parentId && visited.Add(parentId))
        {
            current = await repository.FindProjectAsync(parentId, cancellationToken)
                ?? throw new PdmNotFoundException("上级项目不存在。");
            targets.Add((current, true));
        }

        var outcomes = new List<ApprovalU9BomOutcome>();
        var hasPendingHeaders = false;
        foreach (var (project, masterOnly) in targets)
        {
            bool InScope(ProjectBomHeaderKind kind) => (!masterOnly || kind == ProjectBomHeaderKind.Master)
                && (!retryKind.HasValue || retryKind == kind)
                && (releasedKinds is null || kind == ProjectBomHeaderKind.Master || releasedKinds.Contains(kind));
            hasPendingHeaders |= (await materials.ListMaterialCodeApplicationsAsync(
                project.Id, MaterialCodeApplicationStatus.Pending, cancellationToken))
                .Any(application => application.BomHeaderKind is { } kind && InScope(kind));
            var bindings = await repository.ListProjectBomHeaderBindingsAsync(project.Id, cancellationToken);

            foreach (var kind in SyncOrder.Where(InScope))
            {
                var checkedAt = timeProvider.GetUtcNow();
                var binding = bindings.SingleOrDefault(item => item.Kind == kind);
                try
                {
                    var headerMaterial = binding is null ? null : await materials.FindMaterialAsync(binding.MaterialId, cancellationToken);
                    if (headerMaterial?.U9SyncConfirmed != true || string.IsNullOrWhiteSpace(headerMaterial.U9ItemCode))
                    {
                        var source = await bomSync.FindApprovedSourceAsync(project.Id, kind, cancellationToken);
                        var message = binding is null ? "等待生成本级BOM表头料号。" : "等待本级BOM表头料号在U9C回写。";
                        if (source is not null)
                        {
                            outcomes.Add(new(project.Id, project.Code, kind, ProjectBomU9AutomaticState.WaitingForDependencies, message));
                            await RecordDeliveryOutcomeAsync(project.Id, kind, source, "WaitingForDependencies", message, cancellationToken);
                        }
                        if (source is not null || binding is not null)
                            await retries.ScheduleAsync(project.Id, kind, message, timeProvider.GetUtcNow(), cancellationToken);
                        else
                            await retries.ClearAsync(project.Id, kind, checkedAt, cancellationToken);
                        continue;
                    }

                    var synchronized = await bomSync.SynchronizeApprovedAsync(project.Id, kind, actor, cancellationToken, checkedAt);
                    outcomes.Add(new(project.Id, project.Code, kind, synchronized.State, synchronized.Message));
                    if (synchronized.SourceScope is not null)
                        await RecordDeliveryOutcomeAsync(project.Id, kind, synchronized.SourceScope, synchronized.State.ToString(), synchronized.Message, cancellationToken);
                    if (synchronized.State is ProjectBomU9AutomaticState.WaitingForDependencies or ProjectBomU9AutomaticState.AwaitingApproval)
                        await retries.ScheduleAsync(project.Id, kind, synchronized.Message, timeProvider.GetUtcNow(), cancellationToken);
                    else
                        await retries.ClearAsync(project.Id, kind, checkedAt, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    var message = exception is PdmRuleException or PdmConflictException or UnauthorizedAccessException
                        ? exception.Message : "U9C BOM同步或回查未完成，请查看集成日志。";
                    var pending = await bomSync.PendingWriteAsync(project.Id, kind, cancellationToken);
                    var pendingReadback = pending is not null;
                    if (pending?.FirstFailure is not null)
                        message = exception is U9BomReviewRequiredException && !message.Contains(pending.FirstFailure, StringComparison.Ordinal)
                            ? pending.FirstFailure + message : pending.ReviewMessage;
                    outcomes.Add(new(project.Id, project.Code, kind, null, message, Failed: true));
                    var ambiguous = exception is U9BomReviewRequiredException || pendingReadback ||
                        exception is PdmRuleException && (message.Contains("回查不一致", StringComparison.Ordinal)
                        || message.Contains("人工复核", StringComparison.Ordinal) || message.Contains("无法确认成功", StringComparison.Ordinal));
                    // Read back first. Only an unchanged, provably absent initial create can be replayed once.
                    var shouldRetry = (!ambiguous || pendingReadback) && attempt < 5 && exception is not UnauthorizedAccessException
                        && exception is not HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden };
                    if (shouldRetry)
                        await retries.ScheduleAsync(project.Id, kind, message, timeProvider.GetUtcNow(), cancellationToken);
                    else
                        await retries.ClearAsync(project.Id, kind, checkedAt, cancellationToken);
                    await repository.AppendAuditAsync(new(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "u9.bom-auto-failed",
                        nameof(ProjectBomHeaderBinding), $"{project.Id}:{kind}", exception.ToString()), cancellationToken);
                    var source = await bomSync.FindApprovedSourceAsync(project.Id, kind, cancellationToken);
                    if (source is not null)
                        await RecordDeliveryOutcomeAsync(project.Id, kind, source,
                            ambiguous ? "Unknown" : shouldRetry ? "WaitingRetry" : "Failed", message, cancellationToken);
                }
            }
        }

        if (outcomes.Any(outcome => outcome.Failed))
            return new(ApprovalU9AutomationStage.BomSyncFailed,
                "U9C 料品已同步，部分 BOM 尚未核实。请在多级总览查看同步记录，先核对再操作。",
                null,
                outcomes);
        if (hasPendingHeaders)
            return new(ApprovalU9AutomationStage.WaitingForDependencies,
                "BOM表头料号尚未完成自动审批；请在多级总览查看后台进度或失败原因，无需人工审批。", null, outcomes);
        if (outcomes.Any(outcome => outcome.State == ProjectBomU9AutomaticState.WaitingForDependencies))
            return new(ApprovalU9AutomationStage.WaitingForDependencies,
                outcomes.First(outcome => outcome.State == ProjectBomU9AutomaticState.WaitingForDependencies).Message,
                null,
                outcomes);
        if (outcomes.Any(outcome => outcome.State == ProjectBomU9AutomaticState.AwaitingApproval))
            return new(ApprovalU9AutomationStage.Completed,
                "U9C料品和空A1 BOM档案已自动创建；未写入工作区子件，等待BOM审核发布后自动同步。",
                null,
                outcomes);
        if (outcomes.Count > 0 && outcomes.All(o => o.State == ProjectBomU9AutomaticState.HistoricalReadOnly))
            return new(ApprovalU9AutomationStage.Completed, HistoricalBomProtectionService.ReadOnlyMessage, null, outcomes);
        return new(ApprovalU9AutomationStage.Completed,
            outcomes.Count == 0
                ? "U9C料品已同步；当前没有已批准且需要同步的BOM。"
                : "U9C料品及已满足依赖的A1 BOM均已自动同步并回查确认。",
            null,
            outcomes);
    }

    private async Task<ApprovalU9AutomationResult> RecordAsync(
        MaterialCodeApplication application,
        string actor,
        ApprovalU9AutomationResult result,
        CancellationToken cancellationToken)
    {
        await repository.AppendAuditAsync(new AuditEntry(
            Guid.NewGuid(),
            timeProvider.GetUtcNow(),
            actor,
            "u9.approval-automation",
            nameof(MaterialCodeApplication),
            application.Id.ToString(),
            $"审批后U9C自动串联：{result.Stage}；{result.Message}"), cancellationToken);
        return result;
    }

    private async Task RecordDeliveryOutcomeAsync(Guid projectId, ProjectBomHeaderKind kind, U9ReleaseScope sourceScope, string state, string message, CancellationToken ct)
    {
        if (releaseDeliveryObserver is null) return;
        try { await releaseDeliveryObserver.U9ResultAsync(projectId, kind, sourceScope, state, message, ct); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await repository.AppendAuditAsync(new(Guid.NewGuid(), timeProvider.GetUtcNow(), "system", "release.u9-receipt.pending", "Project", projectId.ToString(), "U9处理结果已返回，发布执行回执尚未写入；保留自动回查任务。"), ct);
            throw new PdmRuleException("U9已处理，发布执行回执尚未写入；后台将重新回查，不会直接重复写入ERP。");
        }
    }
}
