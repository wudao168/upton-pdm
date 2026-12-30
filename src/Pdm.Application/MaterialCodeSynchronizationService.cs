using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record MaterialCodeSynchronizationResult(
    PdmMaterial Material,
    MaterialSyncTask Task,
    MaterialSyncExecutionResult? ItemSync,
    ApprovalU9AutomationResult? Automation,
    IReadOnlyList<MaterialCodeApplication> Applications,
    bool Completed,
    string Message);

public sealed class U9MaterialTemporaryException(string message) : PdmRuleException(message)
{
    internal static bool IsTransportFailure(Exception error) => error is TimeoutException or OperationCanceledException or IOException
        || error is HttpRequestException http && (http.StatusCode is null || (int)http.StatusCode is 408 or 429 or >= 500);
}

public sealed class MaterialCodeSynchronizationService(
    IMaterialRepository materials,
    IPdmRepository repository,
    MaterialService materialService,
    U9MaterialIntegrationService integration,
    ApprovalU9AutomationService automation,
    PdmWorkflowService workflow,
    TimeProvider timeProvider)
{
    public const string SyncPermissionDenied = "当前角色无权执行料号同步。";
    public const string LegacySourceLookupFailure = "料品来源项目已不存在，已停止自动同步。";
    public const string BomHeaderTransientPrefix = "U9C临时故障，后台将退避重试：";
    private U9MaterialExecutionSession? executionSession;
    private readonly Dictionary<Guid, IReadOnlyList<ReleasePackage>> publishedByProject = new();

    public async Task<MaterialCodeSynchronizationResult> SynchronizeTaskAsync(
        Guid taskId,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ApprovalDecide, cancellationToken)
            && !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken))
            throw new UnauthorizedAccessException(SyncPermissionDenied);

        return await SynchronizeAuthorizedTaskAsync(taskId, actor, role, cancellationToken);
    }

    public async Task<MaterialCodeSynchronizationResult> SynchronizeBomHeaderAsync(Guid applicationId, Guid taskId, string actor, CancellationToken ct)
    {
        var application = await materials.FindMaterialCodeApplicationAsync(applicationId, ct);
        var task = await materials.FindSyncTaskAsync(taskId, ct);
        if (application is not { Status: MaterialCodeApplicationStatus.Approved, BomHeaderKind: { } kind, BomItemId: null, DecidedAt: not null }
            || task is not { Operation: MaterialSyncOperation.Create } || application.SyncTaskId != task.Id || application.MaterialId != task.MaterialId)
            throw new PdmConflictException("表头批准记录或原同步任务已经变化，请核对后重试。");

        var bindings = await repository.ListProjectBomHeaderBindingsAsync(application.ProjectId, ct);
        var latest = (await materials.ListMaterialCodeApplicationsAsync(application.ProjectId, null, ct))
            .Where(item => item.BomHeaderKind == kind && item.BomItemId is null).MaxBy(item => item.RequestedAt);
        var material = await materials.FindMaterialAsync(task.MaterialId, ct);
        if (bindings.SingleOrDefault(item => item.Kind == kind)?.MaterialId != task.MaterialId || latest?.Id != application.Id
            || material is not { Kind: MaterialKind.Product, ApprovalStatus: MaterialApprovalStatus.Approved, MasterOwner: MaterialMasterOwner.Pdm, IsArchived: false }
            || !string.Equals(material.MaterialCode, application.MaterialCode, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("项目表头绑定、批准料号或申请已变化，请核对后重试。");

        return await SynchronizeAuthorizedTaskAsync(task.Id, actor, null, ct);
    }

    public async Task<MaterialCodeSynchronizationResult> SynchronizeAutomaticTaskAsync(Guid taskId, string actor, CancellationToken ct)
    {
        var task = await materials.FindSyncTaskAsync(taskId, ct)
            ?? throw new PdmNotFoundException("U9C同步任务不存在。");
        var material = await materials.FindMaterialAsync(task.MaterialId, ct)
            ?? throw new PdmNotFoundException("同步任务对应的料品已不存在。");
        if (task.BomHeaderKind is not null || task.Status == MaterialSyncStatus.Superseded
            || material.MasterOwner != MaterialMasterOwner.Pdm
            || task.Operation != MaterialSyncOperation.SetAvailability
                && (material.ApprovalStatus != MaterialApprovalStatus.Approved || material.IsArchived))
            throw new PdmConflictException("料品或同步任务已变化，请核对当前有效的PLM决定。");

        if (task.Operation == MaterialSyncOperation.Create && (material.SourceBomItemId.HasValue || task.MaterialCodeApplicationId.HasValue))
        {
            if (!await HasApprovedMaterialRequestAsync(materials, task, material, ct)
                && (task.MaterialCodeApplicationId.HasValue || await FindPublishedSourceAsync(task, material, ct) is null))
                throw new PdmConflictException("未找到与当前料品和同步任务匹配的批准记录或正式发布记录，请核对后重试。");
        }

        return await SynchronizeAuthorizedTaskAsync(task.Id, actor, null, ct);
    }

    public static async Task<bool> HasApprovedMaterialRequestAsync(IMaterialRepository materials, MaterialSyncTask task,
        PdmMaterial material, CancellationToken ct) =>
        (await materials.ListApprovedMaterialCodeApplicationsForMaterialAsync(material.Id, ct)).Any(application =>
            application.BomItemId.HasValue && application.BomHeaderKind is null
            && application.SyncTaskId == task.Id && application.MaterialId == material.Id
            && application.DecidedAt is not null
            && string.Equals(application.MaterialCode, material.MaterialCode, StringComparison.OrdinalIgnoreCase));

    public async Task RecordAutomaticBlockAsync(Guid taskId, string actor, string message, DateTimeOffset? previousClaimAt, CancellationToken ct)
    {
        var task = await materials.FindSyncTaskAsync(taskId, ct);
        var status = task?.Status switch
        {
            MaterialSyncStatus.PreviewReady => MaterialSyncStatus.Failed,
            MaterialSyncStatus.Failed when task.AttemptCount == 0 && task.LastError == LegacySourceLookupFailure => MaterialSyncStatus.Failed,
            MaterialSyncStatus.Pending when previousClaimAt.HasValue && task.UpdatedAt < previousClaimAt =>
                MaterialSyncStatus.NeedsReview,
            _ => (MaterialSyncStatus?)null
        };
        if (!status.HasValue) return;
        try
        {
            await materials.FailSyncTaskAsync(taskId, status.Value, message, null,
                new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "u9.material.sync.automatic-blocked",
                    nameof(MaterialSyncTask), taskId.ToString(), message), ct);
        }
        catch (PdmConflictException) { /* A completed or superseded task keeps its actual result. */ }
    }

    // The background seeder may recover only a creation task approved through the frozen publication.
    // Manual synchronization continues to require the caller's current permission.
    public async Task<Guid?> TrySynchronizePublishedMaterialAsync(MaterialSyncTask task, PdmMaterial material, string actor, CancellationToken ct)
    {
        if (task.Status != MaterialSyncStatus.PreviewReady || task.AttemptCount != 0 || material.U9SyncConfirmed) return null;
        var package = await FindPublishedSourceAsync(task, material, ct);
        if (package is null) return null;
        await SynchronizeAuthorizedTaskAsync(task.Id, actor, null, ct);
        return package.ProjectId;
    }

    private async Task<ReleasePackage?> FindPublishedSourceAsync(MaterialSyncTask task, PdmMaterial material, CancellationToken ct)
    {
        if (task.MaterialId != material.Id || task.Operation != MaterialSyncOperation.Create
            || material.Kind != MaterialKind.NonStandard || material.MasterOwner != MaterialMasterOwner.Pdm
            || material.IsArchived || material.ApprovalStatus != MaterialApprovalStatus.Approved
            || material.SourceBomItemId is not Guid sourceId || string.IsNullOrWhiteSpace(material.ApprovedBy)
            || material.ApprovedAt != task.CreatedAt) return null;
        var projectId = await materials.FindMaterialSourceProjectAsync(sourceId, ct);
        if (!projectId.HasValue) return null;
        if (!publishedByProject.TryGetValue(projectId.Value, out var published))
        {
            published = (await repository.ListReleasePackagesAsync(projectId.Value, ct))
                .Where(package => package.State == ReleasePackageState.Published && package.PublishedAt.HasValue).ToArray();
            publishedByProject[projectId.Value] = published;
        }
        foreach (var package in published.Where(release => IsApprovedSource(release, material, task.CreatedAt, sourceId)))
        {
            var decidedAt = package.ApprovalTasks.MaxBy(approval => approval.StepOrder)!.DecidedAt!.Value;
            if (!await materials.HasReleaseMaterialSyncEvidenceAsync(package.Id, material.Id, decidedAt, task.CreatedAt, ct)) continue;
            return package;
        }
        return null;
    }

    private static bool IsApprovedSource(ReleasePackage package, PdmMaterial material, DateTimeOffset taskCreatedAt, Guid sourceId)
        => taskCreatedAt <= package.PublishedAt
            && MaterialService.HasApprovedReleaseDecision(package, material.ApprovedBy!)
            && taskCreatedAt >= package.ApprovalTasks.MaxBy(task => task.StepOrder)!.DecidedAt
            && PdmWorkflowService.NonStandardReleaseMaterialRows(package).Any(row => row.Id == sourceId && row.ProjectId == package.ProjectId
                && string.Equals(row.DrawingNumber, material.MaterialCode, StringComparison.OrdinalIgnoreCase));

    private async Task<MaterialCodeSynchronizationResult> SynchronizeAuthorizedTaskAsync(Guid taskId, string actor,
        UserRole? role, CancellationToken cancellationToken)
    {
        try
        {
            var session = executionSession ??= await integration.CreateExecutionSessionAsync(cancellationToken);
            return await SynchronizeTaskCoreAsync(taskId, actor, role, session, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var task = await materials.FindSyncTaskAsync(taskId, CancellationToken.None);
            if (task?.Status == MaterialSyncStatus.PreviewReady
                || task is { Status: MaterialSyncStatus.Failed, AttemptCount: 0, LastError: LegacySourceLookupFailure })
            {
                var message = error is PdmRuleException ? error.Message : "U9C连接或认证失败，PLM决定已保留，请核对连接后重试同步。";
                await materials.FailSyncTaskAsync(taskId, MaterialSyncStatus.Failed, message, null,
                    new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "u9.material.sync.preflight-failed",
                        nameof(MaterialSyncTask), taskId.ToString(), error.ToString()), CancellationToken.None);
                if (U9MaterialTemporaryException.IsTransportFailure(error)) throw new U9MaterialTemporaryException(message);
                throw new PdmRuleException(message);
            }
            throw;
        }
    }

    private async Task<MaterialCodeSynchronizationResult> SynchronizeTaskCoreAsync(
        Guid taskId,
        string actor,
        UserRole? role,
        U9MaterialExecutionSession session,
        CancellationToken cancellationToken)
    {
        var task = await materials.FindSyncTaskAsync(taskId, cancellationToken)
            ?? throw new PdmNotFoundException("U9C同步任务不存在。");
        if (task.Status == MaterialSyncStatus.Superseded)
            throw new PdmRuleException("当前同步任务已废止，请刷新后选择最新任务。");
        var material = await materials.FindMaterialAsync(task.MaterialId, cancellationToken)
            ?? throw new PdmNotFoundException("同步任务对应的料品不存在。");
        var applications = task.Operation == MaterialSyncOperation.Create
            ? await materials.ListApprovedMaterialCodeApplicationsForMaterialAsync(material.Id, cancellationToken) : [];

        try
        {
            MaterialSyncExecutionResult? itemSync = null;
            if (!material.U9SyncConfirmed || task.Status != MaterialSyncStatus.Succeeded)
            {
                var previewRefreshes = 0;
                while (true)
                {
                    try
                    {
                        itemSync = await integration.ExecuteApprovedTaskCoreAsync(task.Id, actor, session, cancellationToken);
                        material = itemSync.Material;
                        task = itemSync.Task;
                        break;
                    }
                    catch (PdmRuleException exception) when (role.HasValue && previewRefreshes < 1 && IsStaleSyncPreview(exception))
                    {
                        // 请求预览是在旧规则/旧单位编码下生成的：按当前规则重新生成预览与SHA-256后自动重试，
                        // 不再要求人工先点“重试”。仍失败时按普通失败暴露给第二步列表。
                        previewRefreshes++;
                        task = await materialService.RetrySyncTaskAsync(task.Id, actor, role.Value, cancellationToken);
                        material = await materials.FindMaterialAsync(task.MaterialId, cancellationToken)
                            ?? throw new PdmNotFoundException("同步任务对应的料品主档不存在。");
                    }
                    catch (U9MaterialCodeConflictException)
                    {
                        throw new PdmRuleException("U9C已存在同料号，请核对关联及属性差异；系统不会自动换号或覆盖已有料品。");
                    }
                }
                if (!material.U9SyncConfirmed || task.Status != MaterialSyncStatus.Succeeded)
                    throw new PdmRuleException("U9C料品同步未完成，请刷新后重试。");
            }

            if (task.Operation != MaterialSyncOperation.Create)
                return new(material, task, itemSync, null, [], true, "PLM料品变更已同步U9C，并已回查确认。");

            var referenceMessages = new Dictionary<Guid, string>();
            foreach (var application in applications.Where(application => application.BomItemId is not null && application.BomHeaderKind is null))
                referenceMessages[application.Id] = await CompleteSourceReferenceAsync(application, material.MaterialCode, actor, cancellationToken);

            var automationResults = new List<ApprovalU9AutomationResult>();
            foreach (var projectId in applications.Where(application => application.BomHeaderKind is not null).Select(application => application.ProjectId)
                         .Append(task.BomHeaderKind is not null ? task.ProjectId ?? Guid.Empty : Guid.Empty)
                         .Where(projectId => projectId != Guid.Empty)
                         .Distinct())
                automationResults.Add(await automation.ContinueAfterMaterialSyncAsync(projectId, actor, cancellationToken));

            var affectedApplications = applications.ToDictionary(application => application.Id);
            var completedApplicationIds = applications
                .Where(application => application.BomHeaderKind is null)
                .Select(application => application.Id)
                .ToHashSet();
            foreach (var outcome in automationResults.SelectMany(result => result.Boms)
                         .Where(outcome => !outcome.Failed
                             && outcome.State is ProjectBomU9AutomaticState.UpToDate
                                 or ProjectBomU9AutomaticState.Created
                                 or ProjectBomU9AutomaticState.Modified))
            {
                foreach (var application in await materials.ListMaterialCodeApplicationsAsync(
                             outcome.ProjectId, MaterialCodeApplicationStatus.Approved, cancellationToken))
                {
                    if (application.BomHeaderKind == outcome.Kind)
                    {
                        affectedApplications[application.Id] = application;
                        completedApplicationIds.Add(application.Id);
                    }
                }
            }

            var automationFailure = automationResults.FirstOrDefault(result => result.Stage == ApprovalU9AutomationStage.BomSyncFailed);
            var automationMessage = automationFailure?.Message
                ?? automationResults.FirstOrDefault(result => result.Stage == ApprovalU9AutomationStage.WaitingForDependencies)?.Message
                ?? automationResults.LastOrDefault()?.Message
                ?? "U9C料品同步成功。";
            foreach (var application in affectedApplications.Values)
            {
                var state = completedApplicationIds.Contains(application.Id)
                    ? MaterialCodeWorkflowState.Completed
                    : automationFailure is not null
                        ? MaterialCodeWorkflowState.BomSyncFailed
                        : MaterialCodeWorkflowState.PendingBomSync;
                await materials.RecordMaterialCodeApplicationWorkflowAsync(
                    application.Id, state, actor, timeProvider.GetUtcNow(),
                    state == MaterialCodeWorkflowState.Completed
                        ? referenceMessages.GetValueOrDefault(application.Id, "U9C料品及适用的A1 BOM均已同步并回查确认。")
                        : automationMessage,
                    cancellationToken);
            }

            var refreshedApplications = await materials.ListApprovedMaterialCodeApplicationsForMaterialAsync(material.Id, cancellationToken);
            var completed = refreshedApplications.All(application => application.WorkflowState == MaterialCodeWorkflowState.Completed);
            return new(material, task, itemSync, automationResults.LastOrDefault(), refreshedApplications, completed,
                completed ? "料号审批与U9C同步流程已完成。" : automationMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var current = await materials.FindMaterialAsync(task.MaterialId, CancellationToken.None);
            var state = current?.U9SyncConfirmed == true
                ? MaterialCodeWorkflowState.BomSyncFailed
                : MaterialCodeWorkflowState.MaterialSyncFailed;
            foreach (var application in applications.Where(_ => task.Operation == MaterialSyncOperation.Create))
                await materials.RecordMaterialCodeApplicationWorkflowAsync(
                    application.Id, state, actor, timeProvider.GetUtcNow(), exception.Message, CancellationToken.None);
            throw;
        }
    }

    private async Task<string> CompleteSourceReferenceAsync(MaterialCodeApplication application, string code, string actor, CancellationToken ct)
    {
        const string synchronized = "U9C料品已同步并回查确认。";
        if (await repository.FindProjectAsync(application.ProjectId, ct) is not { IsActive: true } project
            || application.CompanyId.HasValue && project.OrganizationId != application.CompanyId
            || await repository.FindBomItemAsync(application.ProjectId, application.BomItemId!.Value, ct) is not { } source
            || BomMaterialCodeApplicationRules.IsRemoved(source) || source.IsPendingRemoval)
            return synchronized + "来源BOM行已失效，保留申请来源记录。";
        if (!string.Equals(source.DrawingNumber.Trim(), code, StringComparison.OrdinalIgnoreCase)
            && (source.DrawingNumber.Trim().Length > 0 || application.RequestSnapshot is { } snapshot
                && snapshot != MaterialCodeRequestSnapshot.Capture(source)))
            return synchronized + "来源BOM已更新，请按需引用本料品。";
        try
        {
            await workflow.CompleteApprovedMaterialCodeAsync(application.ProjectId, source.Id, code, actor, ct);
            return synchronized;
        }
        catch (Exception error) when (error is PdmRuleException or PdmConflictException or PdmNotFoundException)
        {
            return synchronized + "来源BOM引用待核对。";
        }
    }

    /// <summary>
    /// 判断“请求预览已过期”类失败：此时需要按当前规则重新生成预览与SHA-256，而不是把任务判死。
    /// </summary>
    private static bool IsStaleSyncPreview(PdmRuleException exception) =>
        exception.Message.Contains("料品创建规则已更新", StringComparison.Ordinal)
        || exception.Message.Contains("重新生成请求预览和SHA-256", StringComparison.Ordinal);
}
