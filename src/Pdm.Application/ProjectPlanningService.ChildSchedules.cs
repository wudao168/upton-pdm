using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProjectPlanningService
{
    public async Task<IReadOnlyList<ChildPlanDatePreview>> PreviewChildPlanDatesAsync(Guid rootId,
        BatchEditChildPlanDatesCommand command, string actor, CancellationToken ct)
        => (await PrepareChildPlanDatesAsync(rootId, command, actor, ct)).Previews;

    public async Task<IReadOnlyList<ProjectPlan>> SaveChildPlanDatesAsync(Guid rootId,
        BatchEditChildPlanDatesCommand command, string actor, CancellationToken ct)
    {
        var batch = await PrepareChildPlanDatesAsync(rootId, command, actor, ct);
        var saved = await plans.SavePlansAsync(batch.Writes, ct, batch.MasterGuard);
        foreach (var (plan, index) in saved.Select((item, index) => (item, index)))
            await AuditAsync(actor, "project-plan.update", nameof(ProjectPlan), plan.Id,
                $"{batch.Previews[index].ProjectCode}；批量调整子项目排期", ct);
        return saved.Select(plan => FilterSyncResults(VisiblePlan(plan, actor))).ToArray();
    }

    private async Task<(IReadOnlyList<ProjectPlanWrite> Writes, IReadOnlyList<ChildPlanDatePreview> Previews,
        ProjectPlanReadGuard MasterGuard)> PrepareChildPlanDatesAsync(Guid rootId,
        BatchEditChildPlanDatesCommand command, string actor, CancellationToken ct)
    {
        var rootAccess = await RequirePlanAccessAsync(rootId, actor, ct);
        if (rootAccess.Resource.Project.ParentProjectId is not null)
            throw new PdmRuleException("请在主项目中批量编辑独立子计划。");
        if (command.Projects is not { Count: > 0 }) throw new PdmRuleException("请至少选择一个子项目。");
        var projectIds = command.Projects.Select(item => item.ProjectId).ToArray();
        if (projectIds.Distinct().Count() != projectIds.Length) throw new PdmRuleException("同一个子项目只能提交一次。");

        var family = await repository.ListProjectFamilyHeadersAsync(rootId, ct);
        var children = family.Where(item => item.ParentProjectId == rootId).ToDictionary(item => item.Id);
        if (projectIds.Any(id => !children.ContainsKey(id))) throw new PdmRuleException("所选项目必须属于当前主项目。");
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, projectIds, family, actor, ct, rootAccess.Resource.Directory);
        if (projectIds.Any(id => !CanRead(grants.GetValueOrDefault(id))))
            throw new UnauthorizedAccessException("部分子项目计划已超出查看范围，请刷新后重新选择。");
        var current = (await plans.ListPlansAsync(projectIds.Append(rootId).ToArray(), ct)).ToDictionary(item => item.ProjectId);
        if (!current.TryGetValue(rootId, out var master)) throw new PdmRuleException("主项目没有可供比对的计划。");
        if (master.RowVersion != command.ExpectedRootRowVersion) throw new PdmConflictException("主项目计划已更新，请刷新后重新比对。");
        var effectiveMaster = EffectivePlan(master);
        var stopped = await work.ReadAsync(projectIds.Select(id => children[id]), ct);
        var writes = new List<ProjectPlanWrite>(projectIds.Length);
        var previews = new List<ChildPlanDatePreview>(projectIds.Length);

        foreach (var edit in command.Projects)
        {
            var code = children[edit.ProjectId].Code;
            string Detail(string message) => $"子项目 {code}：{message}";
            if (!CanWrite(grants[edit.ProjectId], ProjectPlanPermissions.Update))
                throw new UnauthorizedAccessException(Detail("没有计划编辑权限。"));
            if (!current.TryGetValue(edit.ProjectId, out var child) || child.RowVersion != edit.ExpectedRowVersion)
                throw new PdmConflictException(Detail("计划已更新，请刷新后重新选择。"));
            if (IsFollowingPlan(child, master) || ComparePlanSchedules(effectiveMaster, VisiblePlan(child, actor)).Count == 0)
                throw new PdmRuleException(Detail("当前没有与主计划不同的独立排期。"));
            if (ChildPlanEditBlock(child, actor, stopped.GetValueOrDefault(child.ProjectId), true) is { } block)
                throw new PdmConflictException(Detail(block));
            try
            {
                var submitted = ApplyChildPlanDates(child, edit);
                var (next, changeDraft) = await PreparePlanUpdateAsync(grants[edit.ProjectId].Resource, child,
                    new(submitted, "批量调整子项目排期", edit.ExpectedRowVersion), actor, ct);
                var oldTasks = child.Tasks.ToDictionary(item => item.Id);
                var affected = next.Tasks
                    .Where(task => task.PlannedStart != oldTasks[task.Id].PlannedStart || task.PlannedFinish != oldTasks[task.Id].PlannedFinish)
                    .ToArray();
                if (changeDraft && affected.Any(task => oldTasks[task.Id].Status == ProjectPlanTaskStatus.Completed))
                    throw new PdmRuleException("前置联动会调整已完成任务，请重新选择日期。");
                if (affected.Length == 0) throw new PdmRuleException("没有可保存的日期变化。");
                previews.Add(new(child.ProjectId, code, child.Tasks.Min(task => task.PlannedStart), child.Tasks.Max(task => task.PlannedFinish),
                    next.PlannedStart, next.PlannedFinish, affected.Select(task => new ChildPlanTaskDateDifference(task.Id, task.Name,
                        oldTasks[task.Id].PlannedStart, oldTasks[task.Id].PlannedFinish, task.PlannedStart, task.PlannedFinish)).ToArray()));
                writes.Add(new(next, edit.ExpectedRowVersion, null, code));
            }
            catch (PdmRuleException error) { throw new PdmRuleException(Detail(error.Message)); }
            catch (ArgumentOutOfRangeException) { throw new PdmRuleException(Detail("调整后的日期超出有效范围。")); }
        }
        return (writes, previews, new(rootId, master.Id, master.RowVersion));
    }

    private static ProjectPlanTask[] ApplyChildPlanDates(ProjectPlan child, ChildPlanDateEdit edit)
    {
        if (edit.StartDate is DateOnly start)
        {
            if (edit.Tasks is { Count: > 0 }) throw new PdmRuleException("请分别使用整份平移和单项任务调整。");
            if (start == default) throw new PdmRuleException("请填写有效的计划开始日期。");
            var days = start.DayNumber - child.Tasks.Min(item => item.PlannedStart).DayNumber;
            return child.Tasks.Select(task => task with
            {
                PlannedStart = task.PlannedStart.AddDays(days), PlannedFinish = task.PlannedFinish.AddDays(days)
            }).ToArray();
        }
        if (edit.Tasks is not { Count: > 0 }) throw new PdmRuleException("请填写调整日期。");
        var taskIds = child.Tasks.Select(item => item.Id).ToHashSet();
        var changes = new Dictionary<Guid, ChildPlanTaskDateEdit>();
        foreach (var item in edit.Tasks)
        {
            if (item.PlannedStart == default || item.PlannedFinish == default)
                throw new PdmRuleException("请填齐任务的开始和完成日期。");
            if (!taskIds.Contains(item.TaskId) || !changes.TryAdd(item.TaskId, item))
                throw new PdmRuleException("任务不存在或重复，请刷新后重新选择。");
        }
        return child.Tasks.Select(task => changes.TryGetValue(task.Id, out var change)
            ? task with { PlannedStart = change.PlannedStart, PlannedFinish = change.PlannedFinish }
            : task).ToArray();
    }

    private static bool IsFollowingPlan(ProjectPlan child, ProjectPlan master)
        => IsFollowingPlan(EffectivePlan(child), master.Id);

    private static bool IsFollowingPlan(ProjectPlan child, Guid? parentPlanId)
        => child.FollowsParentPlan && child.ParentPlanId == parentPlanId && parentPlanId is not null
            && (child.ApprovalStatus != ProjectPlanApprovalStatus.Approved || child.ParentBaselineVersion is not null);

    private static string? ChildPlanEditBlock(ProjectPlan plan, string actor, string? stop, bool canWrite)
    {
        if (!canWrite) return "没有计划编辑权限。";
        if (ProjectWorkGate.IsStopped(stop)) return "项目已暂停、取消或终止。";
        if (plan.ApprovalStatus == ProjectPlanApprovalStatus.Approved && !(plan.ChangeDraftSource is not null
            && plan.ChangeRequest is { Status: ProjectPlanApprovalStatus.Approved } request
            && string.Equals(request.SubmittedBy, actor, StringComparison.OrdinalIgnoreCase)))
            return "已生效，请先通过现有流程取得变更权限。";
        if (plan.Tasks.Count == 0 || (plan.ChangeDraftSource is not null && plan.Tasks.All(task => task.Status == ProjectPlanTaskStatus.Completed)))
            return "没有可调整日期的任务。";
        return null;
    }
}
