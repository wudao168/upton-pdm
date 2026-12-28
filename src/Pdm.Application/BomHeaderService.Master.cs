using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record BomMasterApplicationItem(Guid ProjectId, string ProjectCode, string Status, string Message);
public sealed record BomMasterApplicationResult(IReadOnlyList<BomMasterApplicationItem> Items, bool AutomaticProcessingPaused);

public sealed partial class BomHeaderService
{
    private static bool CanReadMaster(AuthorizationPolicy.ProjectGrantSnapshot? grant) =>
        grant is not null && grant.Allows(PermissionCodes.ProjectView)
        && grant.Allows(PermissionCodes.ProjectContentView) && grant.Allows(ProjectCenterPermissions.Tab("bom"));

    private static bool CanApplyMaster(AuthorizationPolicy.ProjectGrantSnapshot? grant) =>
        CanReadMaster(grant) && grant!.Allows(ProjectCenterPermissions.Write) && grant.Allows(PermissionCodes.BomMasterApply);

    public async Task<BomMasterApplicationResult> ApplyMasterAsync(
        Guid projectId, bool includeChildren, string actor, UserRole role, CancellationToken cancellationToken)
    {
        const string denied = "当前账号没有该项目的一级 BOM 料号申请权限。";
        var ct = cancellationToken;
        var selected = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        if (!CanApplyMaster(selected)) throw new UnauthorizedAccessException(denied);
        var rootId = selected!.Resource.Root.Id;
        // 与发布自动申请、原单重试和后台审批共用同一主项目锁。等待后重读项目范围与授权。
        var gate = AutomaticApplicationLocks.GetOrAdd(rootId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var family = includeChildren && projectId == rootId
                ? await repository.ListProjectFamilyHeadersAsync(rootId, ct)
                : await repository.FindProjectsAsync([projectId], ct);
            var projects = family.Where(p => p.Id == projectId || p.ParentProjectId == rootId && (p.RootProjectId ?? rootId) == rootId)
                .OrderBy(p => p.ParentProjectId.HasValue).ThenBy(p => p.ChildSequence).ThenBy(p => p.Code).ToArray();
            var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, projects.Select(p => p.Id).ToArray(), projects, actor, ct);
            var current = grants.GetValueOrDefault(projectId);
            if (!CanApplyMaster(current) || current!.Resource.Root.Id != rootId) throw new UnauthorizedAccessException(denied);

            var outcomes = new Dictionary<Guid, BomMasterApplicationItem>();
            var targets = new List<(Project Project, PdmMaterial? Draft)>();
            foreach (var project in projects)
            {
                var grant = grants.GetValueOrDefault(project.Id);
                if (!CanReadMaster(grant) || grant!.Resource.Root.Id != rootId) continue;
                void Skip(string status, string message) => outcomes[project.Id] = new(project.Id, project.Code, status, message);
                if (!CanApplyMaster(grant)) { Skip("Skipped", denied); continue; }
                if (!project.IsActive) { Skip("Skipped", "项目已停用。"); continue; }
                if (project.BomItemCategoryCode is not ("0301" or "0302")
                    || project.ParentProjectId.HasValue && project.BomItemCategoryCode != "0302")
                {
                    Skip("Failed", "请先核对项目的一级 BOM 料号分类。");
                    continue;
                }
                var (result, draft) = await CheckMasterAsync(project, ct);
                if (result is not null) outcomes.Add(project.Id, result);
                else targets.Add((project, draft));
            }

            var targetProjects = targets.Select(t => t.Project).ToArray();
            var history = historyProtection is null ? null
                : await historyProtection.ReviewMasterApplicationsAsync(targetProjects, actor, ct);
            // 核对 U9C 期间项目和角色分工可能变化，提交前按最新资源核验。
            var targetIds = targetProjects.Select(p => p.Id).ToArray();
            var refreshed = targetIds.Length == 0 ? [] : await repository.FindProjectsAsync(targetIds, ct);
            var latestGrants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, targetIds, refreshed, actor, ct);
            foreach (var (project, draft) in targets)
            {
                ct.ThrowIfCancellationRequested();
                BomMasterApplicationItem Result(string status, string message) => new(project.Id, project.Code, status, message);
                try
                {
                    var grant = latestGrants.GetValueOrDefault(project.Id);
                    if (!CanApplyMaster(grant) || grant!.Resource.Root.Id != rootId)
                    {
                        if (CanReadMaster(grant)) outcomes[project.Id] = Result("Skipped", denied);
                        continue;
                    }
                    var latest = grant.Resource.Project;
                    if (!latest.IsActive || latest.Code != project.Code || latest.OrganizationId != project.OrganizationId
                        || latest.BomItemCategoryCode != project.BomItemCategoryCode || latest.ParentProjectId != project.ParentProjectId)
                        throw new PdmConflictException("项目状态、项目号或分类已变化，请刷新后重试。");
                    var review = history?.GetValueOrDefault(project.Id);
                    if (review?.Status is "NeedsReview" or "VerificationFailed")
                    {
                        outcomes[project.Id] = Result(review.Status, review.Message!);
                        continue;
                    }
                    // 仅在项目之间响应请求取消，避免浏览器关页将同一项目的绑定和持久化排队拆开。
                    if (review is not null)
                    {
                        await historyProtection!.CommitMasterHistoryAsync(latest, review, CancellationToken.None);
                        if (review.Status == "Linked")
                        {
                            outcomes[project.Id] = Result("Linked", review.Message!);
                            continue;
                        }
                    }
                    var application = draft is null
                        ? await GenerateMaterialAsync(latest, ProjectBomHeaderKind.Master, 0, actor, CancellationToken.None)
                        : await CreateHeaderApplicationAsync(latest, ProjectBomHeaderKind.Master, draft, actor, CancellationToken.None);
                    await QueueAutomaticAsync([application], actor, CancellationToken.None);
                    outcomes.Add(project.Id, Result("Queued", materialService.U9WritesPaused ? PausedMasterMessage : "一级 BOM 料号已加入自动处理队列。"));
                }
                catch (UnauthorizedAccessException) { outcomes[project.Id] = Result("Skipped", denied); }
                catch (Exception ex) when (ex is PdmRuleException or PdmConflictException or PdmNotFoundException)
                {
                    outcomes[project.Id] = Result("Failed", ex.Message);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceError("一级 BOM 料号申请失败，项目 {0}：{1}", project.Id, ex);
                    outcomes[project.Id] = Result("Failed", "申请未完成，请刷新后核对料号和处理状态。");
                }
            }
            return new(projects.Where(p => outcomes.ContainsKey(p.Id)).Select(p => outcomes[p.Id]).ToArray(), materialService.U9WritesPaused);
        }
        finally { gate.Release(); }
    }

    private async Task<(BomMasterApplicationItem? Result, PdmMaterial? Draft)> CheckMasterAsync(Project project, CancellationToken ct)
    {
        const ProjectBomHeaderKind kind = ProjectBomHeaderKind.Master;
        var binding = (await repository.ListProjectBomHeaderBindingsAsync(project.Id, ct)).SingleOrDefault(b => b.Kind == kind);
        var material = binding is null ? null : await materials.FindMaterialAsync(binding.MaterialId, ct);
        BomMasterApplicationItem Result(string status, string message) => new(project.Id, project.Code, status, message);
        if (binding is not null && (material is null || material.Kind != MaterialKind.Product
            || material.CategoryCode != project.BomItemCategoryCode || HeaderUsageBlocker(material) is not null))
            return (Result("Failed", "一级 BOM 料号绑定异常，请核对料品状态和分类。"), null);
        if (OfficialMaterialCode(material) is not null)
            return (Result("Existing", "已有一级 BOM 料号。"), null);

        var application = LatestHeaderApplication(await materials.ListMaterialCodeApplicationsAsync(project.Id, null, ct), kind);
        if (application is not null && (material is null || application.MaterialId != material.Id))
            return (Result("Failed", "原申请与一级 BOM 料号绑定不一致，请先核对。"), null);
        if (application is null || application.Status == MaterialCodeApplicationStatus.Rejected)
        {
            if (material is null || material.ApprovalStatus == MaterialApprovalStatus.Draft && material.SupplyMode == MaterialSupplyMode.Manufacture)
                return (null, material);
            return (Result("Failed", "已关联料品尚未取得正式料号，请核对原料品。"), null);
        }
        var state = AutomaticState(material, application, null, await CurrentHeaderSyncBatchAsync(application, ct));
        if (state.Retry) return (Result("RetryRequired", "请核对失败原因后重试原申请。"), null);
        if (state.Status is "Failed" or "WaitingRetry")
            return (Result("Failed", "请核对原申请的同步状态。"), null);
        return (Result("Processing", materialService.U9WritesPaused ? PausedMasterMessage : "一级 BOM 料号正在处理。"), null);
    }
}
