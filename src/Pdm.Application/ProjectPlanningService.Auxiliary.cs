using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProjectPlanningService
{
    private async Task<ProjectPlan?> ReadPlanAsync(Guid projectId, Guid? auxiliaryId, CancellationToken ct)
    {
        if (auxiliaryId is not Guid id) return await plans.FindPlanAsync(projectId, ct);
        return await plans.FindAuxiliaryPlanAsync(projectId, id, ct)
            ?? throw new PdmNotFoundException("该项目下没有此副计划，请刷新计划列表。");
    }

    private static AuxiliaryPlanDetails Details(string name, string? owner, string? notes) =>
        new(Required(name, 80, "副计划名称"), Optional(owner, 120), Optional(notes, 500));

    private static void CheckAuxiliaryProject(AuthorizationPolicy.Context target, Guid rootId)
    {
        if (target.Root.Id != rootId || (target.Project.Id != rootId && target.Project.ParentProjectId != rootId))
            throw new PdmRuleException("副计划只能归属当前主项目或其子项目，请重新选择。");
        if (!target.Project.IsActive) throw new PdmRuleException("归属项目已停用。");
    }

    private async Task<HashSet<string>> CheckAuxiliaryOwnerAsync(AuthorizationPolicy.Context resource,
        AuxiliaryPlanDetails details, IEnumerable<ProjectPlanTask> tasks, CancellationToken ct)
    {
        var requested = tasks.Select(t => t.Assignee).Append(details.Owner).OfType<string>()
            .Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested.Count == 0) return requested;
        var eligible = (await ReadAssigneesAsync(resource, requested, ct)).Select(p => p.Username)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (details.Owner is not null && !eligible.Contains(details.Owner))
            throw new PdmRuleException("请选择归属项目中有进度填报权限的在职负责人。");
        return eligible;
    }

    public async Task<ProjectPlan> CreateAuxiliaryAsync(Guid projectId, CreateAuxiliaryPlanCommand command,
        string actor, CancellationToken ct)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, ct, ProjectPlanPermissions.Create);
        await work.RequireRunningAsync(projectId, ct);
        var project = access.Resource.Project;
        CheckAuxiliaryProject(access.Resource, command.RootProjectId ?? access.Resource.Root.Id);
        var details = Details(command.Name, command.Owner, command.Notes);
        ProjectPlan? source = null;
        if (command.TemplateId is Guid templateId)
        {
            if (command.CopySchedule) throw new PdmRuleException("使用模板和复制归属项目计划只能选择一种。");
            if (command.StartDate is not DateOnly start || command.TotalDurationDays is not int days)
                throw new PdmRuleException("请选择模板开始日期并填写交付总工期。");
            var template = await ReadGenerationTemplateAsync(templateId, days, actor, access.Resource.User.Role, ct);
            source = await BuildTemplateDraftAsync(project, template, new(templateId, start, days, false, null), null, actor, ct);
        }
        else if (command.StartDate.HasValue || command.TotalDurationDays.HasValue)
            throw new PdmRuleException("请选择计划模板。");
        else if (command.CopySchedule)
        {
            source = await plans.FindPlanAsync(projectId, ct);
            if (source is null && project.ParentProjectId is Guid parent)
            {
                await RequirePlanAccessAsync(parent, actor, ct);
                source = await plans.FindPlanAsync(parent, ct);
            }
            if (source is null) throw new PdmRuleException("归属项目尚无可复制的计划，请选择空白创建。");
            source = EffectivePlan(source);
        }
        var eligible = await CheckAuxiliaryOwnerAsync(access.Resource, details, source?.Tasks ?? [], ct);
        // 模板生成时已分配新标识，仅复制已有计划时重建任务及依赖关系。
        var ids = command.CopySchedule ? source!.Tasks.ToDictionary(t => t.Id, _ => Guid.NewGuid()) : null;
        var tasks = source?.Tasks.Select(t => t with
        {
            Id = ids is null ? t.Id : ids[t.Id],
            PredecessorTaskIds = ids is null ? t.PredecessorTaskIds : t.PredecessorTaskIds.Select(id => ids[id]).ToArray(),
            TemplateTaskId = null, SourceTaskId = null, WorkflowKey = null, IsCustom = true,
            Assignee = t.Assignee is not null && eligible.Contains(t.Assignee) ? t.Assignee : details.Owner,
            ActualStart = null, ActualFinish = null, BaselineStart = null, BaselineFinish = null,
            CompletionPercent = 0, Status = ProjectPlanTaskStatus.NotStarted
        }).ToArray() ?? [];
        var now = timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime);
        IReadOnlyList<ProjectPlanStageDefinition> stages = command.TemplateId.HasValue ? source!.Stages : source?.Stages
            .Select(stage => new ProjectPlanStageDefinition(stage.Code, stage.Name)).ToArray()
            ?? [new("Tasks", "计划任务")];
        var draft = new ProjectPlan(Guid.NewGuid(), projectId, command.TemplateId ?? Guid.Empty, details.Name, stages[0].Code, null, null,
            source?.PlannedStart ?? today, source?.PlannedFinish ?? today, tasks.Length > 0 ? ForecastFinish(tasks) : today,
            0, tasks, actor, now, actor, now, 0) { Auxiliary = details, Stages = stages };
        if (command.TemplateId.HasValue)
            draft = draft with { StageSchedules = source!.StageSchedules, CurrentStage = source.CurrentStage };
        var saved = await plans.SavePlanAsync(draft, null, null, ct);
        await AuditAsync(actor, "project-plan.auxiliary.create", nameof(ProjectPlan), saved.Id,
            $"{project.Code}；新建副计划 {details.Name}", ct, projectId);
        return saved;
    }

    public async Task<ProjectPlan> UpdateAuxiliaryAsync(Guid projectId, Guid auxiliaryId, UpdateAuxiliaryPlanCommand command,
        string actor, CancellationToken ct)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, ct, ProjectPlanPermissions.Update);
        await work.RequireRunningAsync(projectId, ct);
        var plan = (await ReadPlanAsync(projectId, auxiliaryId, ct))!;
        if (plan.BaselineVersion > 0 || plan.ApprovalStatus != ProjectPlanApprovalStatus.Draft)
            throw new PdmRuleException("已提交基线的副计划不能更改归属和基本信息。");
        if (plan.RowVersion != command.ExpectedRowVersion) throw new PdmConflictException("副计划已更新，请刷新后重试。");
        var target = access;
        if (projectId != command.ProjectId)
        {
            target = await RequirePlanAccessAsync(command.ProjectId, actor, ct, ProjectPlanPermissions.Create);
            if (target.Resource.Project.OrganizationId != access.Resource.Project.OrganizationId)
                throw new PdmRuleException("副计划不能跨公司调整归属。");
            await work.RequireRunningAsync(command.ProjectId, ct);
        }
        CheckAuxiliaryProject(target.Resource, access.Resource.Root.Id);
        var details = Details(command.Name, command.Owner, command.Notes);
        var eligible = await CheckAuxiliaryOwnerAsync(target.Resource, details, plan.Tasks, ct);
        if (projectId != command.ProjectId && plan.Tasks.Any(t => !string.IsNullOrWhiteSpace(t.Assignee) && !eligible.Contains(t.Assignee)))
            throw new PdmRuleException("部分任务责任人无权填报目标项目进度，请先调整任务责任人。");
        var saved = await plans.SavePlanAsync(plan with
        {
            ProjectId = command.ProjectId, Auxiliary = details, TemplateName = details.Name,
            UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow()
        }, command.ExpectedRowVersion, null, ct);
        await AuditAsync(actor, "project-plan.auxiliary.update", nameof(ProjectPlan), saved.Id,
            $"{access.Resource.Project.Code} → {target.Resource.Project.Code}；副计划 {details.Name}", ct, command.ProjectId);
        return saved;
    }
}
