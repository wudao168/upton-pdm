using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record HistoricalElectricalBomCreationPreview(Guid ReleasePackageId, string PackageNumber,
    string ItemCode, string ProjectMotherCode, int ProjectChildSequence, int ItemCount, decimal TotalQuantity,
    U9BomWritePreview WritePreview);

public sealed partial class ProjectBomU9SyncService
{
    public async Task<HistoricalElectricalBomCreationPreview> PreviewHistoricalElectricalCreationAsync(Guid projectId,
        HistoricalElectricalBomCreationRequest request, string actor, UserRole role, CancellationToken ct)
    {
        var (build, package) = await BuildHistoricalElectricalCreationAsync(projectId, request, actor, role, ct);
        var command = build.Command;
        var preview = await u9BomWriteService.PreviewUpsertAsync(command, ct);
        if (preview.Operation != U9BomWriteOperation.Create || preview.AddedComponentCount != request.ExpectedLines)
            throw new U9BomReviewRequiredException("本次预览不再符合仅补建一张电气件 A1 的范围。");
        return new(package.Id, package.Number, command.ItemCode, request.ProjectMotherCode, request.ProjectChildSequence,
            command.Components.Count, command.Components.Sum(row => row.UsageQty), preview);
    }

    public async Task<U9BomWriteExecution> ExecuteHistoricalElectricalCreationAsync(Guid projectId,
        HistoricalElectricalBomCreationRequest request, string requestSha256, string confirmation, string actor, UserRole role,
        CancellationToken ct)
    {
        var kind = ProjectBomHeaderKind.Electrical;
        var gate = AutomationLocks.GetOrAdd((projectId, kind), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var (build, _) = await BuildHistoricalElectricalCreationAsync(projectId, request, actor, role, ct);
            try
            {
                var execution = await u9BomWriteService.ExecuteAuthorizedAsync(build.Command, requestSha256, confirmation, actor, ct);
                await RecordManualDeliveryAsync(projectId, kind, build.SourceScope, U9BomWriteOperation.Create, actor, ct);
                return execution;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (await PendingWriteAsync(projectId, kind, ct) is not null)
                    await (retryStore ?? BomU9AutomationRetryQueue.Fallback).ScheduleAsync(projectId, kind,
                        "电气件 A1 补建尚待 U9C 回查，请查看原同步回执。", timeProvider.GetUtcNow(), ct);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task<(CommandBuild Build, ReleasePackage Package)> BuildHistoricalElectricalCreationAsync(
        Guid projectId, HistoricalElectricalBomCreationRequest request, string actor, UserRole role, CancellationToken ct)
    {
        const ProjectBomHeaderKind kind = ProjectBomHeaderKind.Electrical;
        await DemandAccessAsync(projectId, kind, actor, role, ct);
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.HistoricalBomSync, ct)
            || !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, ct))
            throw new UnauthorizedAccessException("当前账号没有历史 BOM 核对和 U9C BOM 维护权限。");
        if (u9Policy?.ReadOnly == true) throw new PdmRuleException(U9RuntimePolicy.PausedMessage);
        if (request.ReleasePackageId == Guid.Empty || request.ProjectChildSequence <= 0 || request.ParentEffectiveDate == default
            || request.ExpectedLines <= 0 || request.ExpectedQuantity <= 0 || string.IsNullOrWhiteSpace(request.ItemCode)
            || string.IsNullOrWhiteSpace(request.ProjectMotherCode) || request.ItemCode == request.ProjectMotherCode)
            throw new PdmRuleException("补建必须指定发布包、原料号、主 BOM 引用及已核对的冻结数量。");
        if (await HistoricalCodeAsync(projectId, kind, ct) != request.ItemCode)
            throw new U9BomReviewRequiredException("本项目未关联指定的历史电气件料号，已停止补建。");

        var history = await repository.ListReleasePackagesAsync(projectId, ct);
        HistoricalElectricalBomCreationScope.RequireFirstPublishedPackage(history, request.ReleasePackageId);
        var package = history.Single(item => item.Id == request.ReleasePackageId);
        if (package.ApprovalTasks.Count == 0 || package.ApprovalTasks.Any(task => task.Decision != ApprovalDecision.Approved))
            throw new U9BomReviewRequiredException("已发布包缺少完整审批记录，已停止补建。");
        if (package.EnablesHistoricalBomSync)
            throw new U9BomReviewRequiredException("发布包已登记 U9C 同步，请查看已有回执，避免重复补建。");

        var window = new HistoricalWindow(package.PublishedAt!.Value, new HashSet<Guid> { package.Id }, history);
        var build = await BuildSyncCommandAsync(projectId, kind, ct, manual: true, window,
            new HistoricalElectricalBomCreation(request, package.RowVersion, actor));
        var command = build.Command;
        if (command.Components.Count != request.ExpectedLines || command.Components.Sum(row => row.UsageQty) != request.ExpectedQuantity)
            throw new U9BomReviewRequiredException("冻结明细的实际料号项数或合计与补建确认不符。");
        return (build, package);
    }
}
