using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProjectPlanningService
{
    public async Task<ProjectPlan> CompleteWorkClosureAsync(ProjectPlan plan, PdmWorkflowService workflow, CancellationToken ct)
    {
        var currentPlan = await plans.FindPlanAsync(plan.ProjectId, ct) ?? throw new PdmNotFoundException("项目计划不存在。");
        if (currentPlan.RowVersion != plan.RowVersion) return FilterSyncResults(currentPlan);
        plan = currentPlan;
        if (plan.PendingWorkNotice is null && !plan.ClosePendingWork) return plan;
        if (plan.PendingWorkNotice is { } notice && await repository.FindProjectAsync(plan.ProjectId, ct) is { } owner)
            await SendPendingStageNoticeAsync(owner, notice, ct);
        if (plan.ClosePendingWork && ProjectWorkGate.IsClosed(plan.ManualStage))
        {
            await workflow.CloseStoppedReleaseApprovalsAsync(plan.ProjectId, plan.ManualStage, plan.UpdatedBy, ct);
            var project = await repository.FindProjectAsync(plan.ProjectId, ct);
            if (project is not null)
                await ClosePendingPlanApprovalsAsync(await ReadWorkScopeAsync(project, ct), plan.ManualStage, plan.UpdatedBy, ct);
        }
        try { return FilterSyncResults(await plans.SavePlanAsync(plan with { PendingWorkNotice = null, ClosePendingWork = false }, plan.RowVersion, null, ct)); }
        catch (PdmConflictException)
        {
            var current = await plans.FindPlanAsync(plan.ProjectId, ct);
            if (current is { ClosePendingWork: false, PendingWorkNotice: null }) return FilterSyncResults(current);
            throw;
        }
    }

    private async Task ClosePendingPlanApprovalsAsync(Project[] projects, string? stage, string actor, CancellationToken ct)
    {
        var pending = await plans.ListPlansAsync(projects.Select(project => project.Id).ToArray(), ct);
        var writes = new List<ProjectPlanWrite>();
        var now = timeProvider.GetUtcNow();
        var reason = StageNoticeTitle(stage);
        foreach (var item in pending)
        {
            var approval = item.ApprovalStatus == ProjectPlanApprovalStatus.Pending;
            var change = item.ChangeRequest?.Status == ProjectPlanApprovalStatus.Pending;
            if (!approval && !change) continue;
            writes.Add(new(item with
            {
                ApprovalStatus = approval ? ProjectPlanApprovalStatus.Rejected : item.ApprovalStatus,
                ApprovalComment = approval ? reason : item.ApprovalComment,
                ChangeRequest = change ? item.ChangeRequest! with
                {
                    Status = ProjectPlanApprovalStatus.Rejected, DecidedBy = actor, DecidedAt = now, Comment = reason
                } : item.ChangeRequest,
                UpdatedBy = actor,
                UpdatedAt = now
            }, item.RowVersion, NewVersion(EffectivePlan(item), reason, actor, now)));
        }
        if (writes.Count > 0) await plans.SavePlansAsync(writes, ct);
    }
    private async Task<Project[]> ReadWorkScopeAsync(Project project, CancellationToken ct) =>
        project.ParentProjectId is not null ? [project] : (await repository.ListProjectFamilyHeadersAsync(project.Id, ct))
            .Where(member => member.OrganizationId == project.OrganizationId && member.IsActive)
            .Prepend(project).DistinctBy(member => member.Id).ToArray();

    public async Task<ProjectWorkImpact> PreviewWorkImpactAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, ct, ProjectPlanPermissions.Stage);
        var plan = await plans.FindPlanAsync(projectId, ct) ?? throw new PdmNotFoundException("项目计划不存在。");
        RequireEffective(plan);
        return await BuildWorkImpactAsync(access, plan.RowVersion, actor, ct);
    }

    public async Task<ProjectWorkControlView> GetWorkControlAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var access = await RequireWorkControlAccessAsync(projectId, actor, ct);
        var control = await ReadWorkControlAsync(projectId, ct);
        var impact = await BuildWorkImpactAsync(access, control.RowVersion, actor, ct);
        return new(control.Stage, impact.Projects.FirstOrDefault(item => item.Id == projectId)?.CurrentStop, control.Reason, impact);
    }

    public async Task<ProjectWorkControl> SetWorkControlAsync(Guid projectId, SetProjectPlanStageCommand command, string actor, CancellationToken ct)
    {
        var access = await RequireWorkControlAccessAsync(projectId, actor, ct);
        var project = access.Resource.Project;
        var current = await ReadWorkControlAsync(projectId, ct);
        if (current.RowVersion != command.ExpectedRowVersion) throw new PdmConflictException("项目执行状态已更新，请刷新后重新确认。");
        if (command.Stage is not null && !ProjectWorkGate.IsStopped(command.Stage))
            throw new PdmRuleException("请选择暂停、取消、终止或恢复项目。");
        if (ProjectWorkGate.IsClosed(current.Stage))
            throw new PdmConflictException("项目已取消或终止，原待办不能直接恢复。");
        var reason = Required(command.Reason, 300, "状态调整原因");
        if (current.Stage == command.Stage) return current;
        if (current.PendingNotice is { } pending) await SendPendingStageNoticeAsync(project, pending, ct);

        var family = await ReadWorkScopeAsync(project, ct);
        var changes = await ReadWorkChangesAsync(project, family, command.Stage, ct);
        var now = timeProvider.GetUtcNow();
        var notice = changes.Length == 0 ? null : new ProjectWorkNotice(Guid.NewGuid(), changes, StageNoticeTitle(command.Stage), reason, actor, now);
        var saved = await plans.SaveWorkControlAsync(new(project.Id, command.Stage, reason, actor, now, current.RowVersion,
            notice, ProjectWorkGate.IsClosed(command.Stage)), ct);
        await AuditAsync(actor, "project.execution-stage", nameof(Project), projectId, $"{project.Code} {StageNoticeTitle(saved.Stage)}：{reason}", ct);
        return saved;
    }

    public async Task CompleteWorkControlAsync(ProjectWorkControl control, PdmWorkflowService workflow, CancellationToken ct)
    {
        if (await plans.FindWorkControlAsync(control.ProjectId, ct) is not { } current || current.RowVersion != control.RowVersion) return;
        if (await repository.FindProjectAsync(current.ProjectId, ct) is not { } project) return;
        if (current.PendingNotice is { } notice) await SendPendingStageNoticeAsync(project, notice, ct);
        if (current.ClosePendingWork && ProjectWorkGate.IsClosed(current.Stage))
        {
            await workflow.CloseStoppedReleaseApprovalsAsync(project.Id, current.Stage, current.UpdatedBy, ct);
            await ClosePendingPlanApprovalsAsync(await ReadWorkScopeAsync(project, ct), current.Stage, current.UpdatedBy, ct);
        }
        await plans.CompleteWorkControlEffectsAsync(current.ProjectId, current.RowVersion, ct);
    }

    private async Task<AuthorizationPolicy.ProjectGrantSnapshot> RequireWorkControlAccessAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        if (access is null || !access.Allows(PermissionCodes.ProjectContentView) || !access.Allows(ProjectCenterPermissions.Write)
            || !access.Allows(ProjectPlanPermissions.Stage))
            throw new UnauthorizedAccessException("无权调整该项目执行状态，请核对权限中心的授权范围。");
        return access;
    }

    private async Task<ProjectWorkControl> ReadWorkControlAsync(Guid projectId, CancellationToken ct)
    {
        if (await plans.FindWorkControlAsync(projectId, ct) is { } saved) return saved;
        var legacy = await plans.FindPlanAsync(projectId, ct);
        return new(projectId, legacy?.ManualStage, legacy?.ManualStageReason, legacy?.UpdatedBy ?? "", legacy?.UpdatedAt ?? default, 0);
    }

    private async Task<Guid[]> ReadWorkChangesAsync(Project project, Project[] family, string? stage, CancellationToken ct)
    {
        var (before, after) = await work.ReadChangeAsync(family, project.Id, stage, ct);
        if (project.ParentProjectId is not null && ProjectWorkGate.IsClosed(before.GetValueOrDefault(project.Id)))
            throw new PdmConflictException("主项目已取消或终止，子项目不能继续调整执行状态。");
        return family.Where(item => before.GetValueOrDefault(item.Id) != after.GetValueOrDefault(item.Id)).Select(item => item.Id).ToArray();
    }

    private async Task<ProjectWorkImpact> BuildWorkImpactAsync(AuthorizationPolicy.ProjectGrantSnapshot access, long rowVersion, string actor, CancellationToken ct)
    {
        var project = access.Resource.Project;
        var family = await ReadWorkScopeAsync(project, ct);
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, family.Select(item => item.Id).ToArray(),
            family, actor, ct, access.Resource.Directory);
        var visible = family.Where(item => grants.GetValueOrDefault(item.Id)?.Allows(PermissionCodes.ProjectContentView) == true).ToArray();
        var ids = visible.Select(item => item.Id).ToArray();
        var counts = await ReadWorkItemsAsync(project, ids, ct);
        var stages = await work.ReadAsync(visible, ct);
        return new(visible.Select(item =>
        {
            var grant = grants[item.Id];
            return new ProjectWorkImpactItem(item.Id, item.Code, item.Name, stages.GetValueOrDefault(item.Id),
                grant.Allows(ProjectPlanPermissions.View) && grant.Allows(ProjectCenterPermissions.Tab("project-plan")) ? counts.Plan[item.Id].Count() : 0,
                grant.Allows("project.opl.view") && grant.Allows(ProjectCenterPermissions.Tab("opl")) ? counts.Opl[item.Id].Count() : 0,
                grant.Allows(ProjectCenterPermissions.Tab("release")) ? counts.Release[item.Id].Count(task => grant.Allows("release.view")
                    || task.ElectricalApproval && grant.Allows(ElectricalReleasePermissions.View)) : 0,
                grant.Allows(ProjectCenterPermissions.Tab("records")) ? counts.Record[item.Id].Count() : 0);
        }).ToArray(), family.Length - visible.Length, rowVersion);
    }

    private async Task SendPendingStageNoticeAsync(Project project, ProjectWorkNotice notice, CancellationToken ct)
    {
        var changed = (await repository.FindProjectsAsync(notice.AffectedIds, ct))
            .Where(item => item.OrganizationId == project.OrganizationId && (item.Id == project.Id
                || project.ParentProjectId is null && ProjectWorkGate.RootId(item) == project.Id)).ToArray();
        if (changed.Length == 0) return;
        var pending = await ReadWorkItemsAsync(project, changed.Select(item => item.Id).ToArray(), ct);
        var recipients = changed.ToDictionary(item => item.Id, item =>
            ProjectActivityFeed.Members(item).Concat(pending.Plan[item.Id].Select(task => task.Assignee ?? ""))
                .Concat(pending.Opl[item.Id].Select(issue => issue.Owner))
                .Concat(pending.Release[item.Id].SelectMany(task => task.Participants?.Remaining() ?? [task.Assignee]))
                .Concat(pending.Record[item.Id].Select(task => task.Recipient)));
        await ProjectActivityFeed.EmitStatusAsync(repository, changed, recipients, notice.Title, notice.Reason, notice.Actor,
            $"stage:{project.Id:N}:{notice.Id:N}", notice.CreatedAt, ct);
    }

    public static string StageNoticeTitle(string? stage) => stage switch
    {
        ProjectPlanStage.Paused => "项目已暂停",
        ProjectPlanStage.Cancelled => "项目已取消",
        ProjectPlanStage.Terminated => "项目已终止",
        _ => "项目已恢复"
    };

    private async Task<(ILookup<Guid, ProjectPlanTask> Plan, ILookup<Guid, OplIssue> Opl,
        ILookup<Guid, PendingApprovalTask> Release, ILookup<Guid, UserNotification> Record)> ReadWorkItemsAsync(Project project, Guid[] ids, CancellationToken ct)
    {
        var projectIds = ids.ToHashSet();
        var projectPlans = plans.ListPlansAsync(ids, ct);
        var auxiliary = plans.ListAuxiliaryPlansAsync(ids, ct);
        var approvals = repository.ListPendingApprovalTasksByProjectAsync(ids, ct);
        var records = repository.ListPendingProjectRecordTodosAsync(ids, ct);
        var issues = opl?.ListAsync(ProjectWorkGate.RootId(project), ct) ?? Task.FromResult<IReadOnlyList<OplIssue>>([]);
        await Task.WhenAll(projectPlans, auxiliary, approvals, records, issues);
        return (
            (await projectPlans).Concat(await auxiliary).SelectMany(item => EffectivePlan(item).Tasks.Where(task => task.Status != ProjectPlanTaskStatus.Completed)
                .Select(task => (item.ProjectId, Task: task))).ToLookup(item => item.ProjectId, item => item.Task),
            (await issues).Where(item => ProjectOplService.Open(item) && projectIds.Contains(item.RelatedProjectId ?? item.ProjectId))
                .ToLookup(item => item.RelatedProjectId ?? item.ProjectId),
            await approvals, (await records).ToLookup(item => item.ProjectId!.Value));
    }
}
