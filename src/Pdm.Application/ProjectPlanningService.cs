using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProjectPlanAssignee(string Username, string DisplayName);

public sealed record PlanTodoItem(Guid ProjectId, string ProjectCode, Guid TaskId);
public sealed record PlanTodoGroup(string ProjectCode, string TaskName, DateOnly DueDate, int DaysLeft,
    DateTimeOffset UpdatedAt, IReadOnlyList<PlanTodoItem> Items)
{
    public string? RootCode { get; init; }
    public string? Stage { get; init; }
}

public sealed partial class ProjectPlanningService(
    IProjectPlanningRepository plans,
    IPdmRepository repository,
    TimeProvider timeProvider,
    IProjectContactInformationRepository? contacts = null,
    IProjectOplRepository? opl = null)
{
    private readonly ProjectWorkGate work = new(plans, repository);
    public async Task<IReadOnlyList<ProjectPlanTemplate>> ListTemplatesAsync(bool includeInactive, string actor, UserRole role, CancellationToken cancellationToken, Guid? projectId = null)
    {
        var canManageSystem = await CanManageTemplatesAsync(actor, role, cancellationToken);
        var canManagePersonal = projectId is Guid id
            && CanWrite(await RequirePlanAccessAsync(id, actor, cancellationToken), ProjectPlanPermissions.Create);
        var templates = await EnsureDefaultTemplateAsync(includeInactive, actor, cancellationToken);
        var visible = templates.Where(template =>
            template.Scope == ProjectPlanTemplateScope.System
                ? template.IsActive || canManageSystem && includeInactive
                : (template.IsActive || includeInactive) && canManagePersonal && string.Equals(template.OwnerUsername, actor, StringComparison.OrdinalIgnoreCase)
                    || canManageSystem && includeInactive).ToArray();
        var result = new List<ProjectPlanTemplate>(visible.Length);
        foreach (var template in visible)
            result.Add(await EffectiveTemplateAsync(NormalizeLegacyWorkflowTasks(template), cancellationToken));
        return result.OrderBy(item => item.Scope).ThenBy(item => item.Name).ToArray();
    }

    public async Task<ProjectPlanTemplate> SaveTemplateAsync(Guid? templateId, SaveProjectPlanTemplateCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var canManageSystem = await CanManageTemplatesAsync(actor, role, cancellationToken);
        var current = templateId is Guid id ? await plans.FindTemplateAsync(id, cancellationToken) : null;
        if (templateId is not null && current is null) throw new PdmNotFoundException("计划模板不存在。");
        current = current is null ? null : NormalizeLegacyWorkflowTasks(current);
        var scope = current?.Scope ?? command.Scope;
        if (scope == ProjectPlanTemplateScope.System && !canManageSystem)
            throw new UnauthorizedAccessException("仅开发者和管理员可修改系统计划模板。");
        if (scope == ProjectPlanTemplateScope.Personal)
        {
            if (!canManageSystem && !string.Equals(current?.OwnerUsername ?? actor, actor, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("只能修改自己的个人计划模板。");
            if (!canManageSystem)
            {
                if (command.ProjectId is not Guid projectId) throw new UnauthorizedAccessException("请从可管理项目的计划页面维护个人模板。");
                await RequireManageAsync(projectId, actor, ProjectPlanPermissions.Create, cancellationToken);
            }
        }
        var name = Required(command.Name, 120, "模板名称");
        var now = timeProvider.GetUtcNow();
        Guid? baseSystemTemplateId = scope == ProjectPlanTemplateScope.Personal
            ? current?.BaseSystemTemplateId ?? command.BaseSystemTemplateId ?? throw new PdmRuleException("个人模板必须由一个系统模板创建。")
            : null;
        var input = new ProjectPlanTemplate(
            templateId ?? Guid.NewGuid(), name, Optional(command.ProjectTypeCode, 64), command.IsActive,
            command.Tasks, current?.CreatedBy ?? actor, current?.CreatedAt ?? now, actor, now, current?.RowVersion ?? 0)
        {
            Stages = command.Stages ?? current?.Stages ?? ProjectPlanStage.Defaults,
            Scope = scope,
            OwnerUsername = scope == ProjectPlanTemplateScope.Personal ? current?.OwnerUsername ?? actor : null,
            BaseSystemTemplateId = baseSystemTemplateId
        };
        if (scope == ProjectPlanTemplateScope.Personal) input = await EffectiveTemplateAsync(input, cancellationToken);
        var normalizedTasks = input.Tasks.OrderBy(item => item.SortOrder).Select(item => item with
        {
            Id = item.Id == Guid.Empty ? Guid.NewGuid() : item.Id,
            Name = Required(item.Name, 160, "任务名称"),
            DurationRatio = Math.Round(item.DurationRatio, 4),
            Weight = Math.Round(item.Weight, 4),
            WorkflowKey = Optional(item.WorkflowKey, 80),
            IsRequired = !string.IsNullOrWhiteSpace(item.WorkflowKey) || item.IsRequired
        }).ToArray();
        ValidateTemplateTasks(normalizedTasks);
        var stages = ValidateStages(input.Stages, normalizedTasks.Select(item => item.Stage));
        ValidateAllocation(stages, normalizedTasks);
        var template = new ProjectPlanTemplate(
            templateId ?? Guid.NewGuid(), name, Optional(command.ProjectTypeCode, 64), command.IsActive,
            normalizedTasks, current?.CreatedBy ?? actor, current?.CreatedAt ?? now, actor, now, current?.RowVersion ?? 0)
        {
            Stages = stages, Scope = scope,
            OwnerUsername = scope == ProjectPlanTemplateScope.Personal ? current?.OwnerUsername ?? actor : null,
            BaseSystemTemplateId = baseSystemTemplateId
        };
        var saved = await plans.SaveTemplateAsync(template, command.ExpectedRowVersion, cancellationToken);
        await AuditAsync(actor, templateId is null ? "project-plan.template.create" : "project-plan.template.update", nameof(ProjectPlanTemplate), saved.Id, $"计划模板：{saved.Name}；{saved.Tasks.Count}项", cancellationToken);
        return saved;
    }

    public async Task<ProjectPlanTemplate> ReplaceSystemDefaultTemplateAsync(Guid sourceTemplateId, long expectedSourceRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await CanManageTemplatesAsync(actor, role, cancellationToken)) throw new UnauthorizedAccessException("当前账号没有系统计划模板维护权限。");
        var source = await plans.FindTemplateAsync(sourceTemplateId, cancellationToken)
            ?? throw new PdmNotFoundException("计划模板不存在。");
        if (source.RowVersion != expectedSourceRowVersion) throw new PdmConflictException("计划模板已被其他用户修改，请刷新后重试。");
        source = await EffectiveTemplateAsync(NormalizeLegacyWorkflowTasks(source), cancellationToken);
        var system = (await EnsureDefaultTemplateAsync(true, actor, cancellationToken))
            .Where(item => item.Scope == ProjectPlanTemplateScope.System)
            .OrderBy(item => item.CreatedAt)
            .FirstOrDefault()
            ?? throw new PdmRuleException("系统默认计划模板不存在。");
        var now = timeProvider.GetUtcNow();
        var replacement = system with
        {
            Name = Required(source.Name, 120, "模板名称"),
            ProjectTypeCode = Optional(source.ProjectTypeCode, 64),
            IsActive = true,
            Tasks = source.Tasks,
            Stages = source.Stages,
            UpdatedBy = actor,
            UpdatedAt = now
        };
        var normalizedTasks = replacement.Tasks.OrderBy(item => item.SortOrder).Select(item => item with
        {
            Id = item.Id == Guid.Empty ? Guid.NewGuid() : item.Id,
            Name = Required(item.Name, 160, "任务名称"),
            DurationRatio = Math.Round(item.DurationRatio, 4),
            Weight = Math.Round(item.Weight, 4),
            WorkflowKey = Optional(item.WorkflowKey, 80),
            IsRequired = !string.IsNullOrWhiteSpace(item.WorkflowKey) || item.IsRequired
        }).ToArray();
        var stages = ValidateStages(replacement.Stages, normalizedTasks.Select(item => item.Stage));
        ValidateTemplateTasks(normalizedTasks);
        ValidateAllocation(stages, normalizedTasks);
        var saved = await plans.SaveTemplateAsync(replacement with { Tasks = normalizedTasks, Stages = stages }, system.RowVersion, cancellationToken);
        await AuditAsync(actor, "project-plan.template.replace-system-default", nameof(ProjectPlanTemplate), saved.Id,
            $"以模板“{source.Name}”替换系统默认模板；{saved.Tasks.Count}项", cancellationToken);
        return saved;
    }

    public async Task<ProjectPlan?> GetPlanAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, cancellationToken);
        var plan = await plans.FindPlanAsync(projectId, cancellationToken);
        if (plan is null) return null;
        var visible = await VisibleSyncProjectsAsync(access, [plan], actor, cancellationToken);
        var stopped = (await work.ReadAsync([access.Resource.Project], cancellationToken)).GetValueOrDefault(projectId);
        var displayed = FilterSyncResults(VisiblePlan(plan, actor), visible);
        return WithTaskBounds(WithWorkStage(displayed, stopped));
    }

    public async Task<ProjectPlan> GenerateAsync(Guid projectId, GenerateProjectPlanCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, cancellationToken, ProjectPlanPermissions.Create);
        var project = access.Resource.Project;
        await work.RequireRunningAsync(projectId, cancellationToken);
        if (command.TotalDurationDays is < 1 or > 3650) throw new PdmRuleException("计划总工期必须为1至3650个自然日。");
        var template = await plans.FindTemplateAsync(command.TemplateId, cancellationToken)
            ?? (await EnsureDefaultTemplateAsync(false, actor, cancellationToken)).FirstOrDefault(item => item.Id == command.TemplateId)
            ?? throw new PdmNotFoundException("计划模板不存在。");
        template = await EffectiveTemplateAsync(NormalizeLegacyWorkflowTasks(template), cancellationToken);
        if (template.Scope == ProjectPlanTemplateScope.Personal && !string.Equals(template.OwnerUsername, actor, StringComparison.OrdinalIgnoreCase) && !await CanManageTemplatesAsync(actor, role, cancellationToken))
            throw new UnauthorizedAccessException("无权使用其他项目经理的个人计划模板。");
        if (!template.IsActive) throw new PdmRuleException("停用模板不能用于生成计划。");
        var current = await plans.FindPlanAsync(projectId, cancellationToken);
        if (current?.ApprovalStatus == ProjectPlanApprovalStatus.Approved) throw new PdmRuleException("已生效计划请通过任务编辑或批量调整修改，不能重新生成首版计划。");
        if (current is not null && !command.ReplaceExisting) throw new PdmConflictException("项目已经有计划。如需重新生成，请选择替换并填写变更原因。");
        if (current is not null && !access.Allows(ProjectPlanPermissions.Update))
            throw new UnauthorizedAccessException("重新生成已有计划还需要该项目的计划编辑权限。");
        var reason = current is null ? "生成初始草稿" : Optional(command.ChangeReason, 300) ?? "重新生成草稿";
        var now = timeProvider.GetUtcNow();
        ValidateAllocation(template.Stages, template.Tasks);
        var activeTemplate = SelectStagesToGenerate(template, command.DeferredStages);
        if (contacts is not null)
        {
            var contact = await contacts.FindAsync(project.RootProjectId ?? project.ParentProjectId ?? project.Id, cancellationToken);
            if (contact is not null) project = project with { PhaseOwners = new Dictionary<string,string>(project.PhaseOwners) { ["SalesPeople"] = contact.SalesPeople, ["PresalesPeople"] = contact.PresalesPeople } };
        }
        var generatedTasks = Schedule(activeTemplate, command.StartDate, command.TotalDurationDays, project, command.IndependentStages);
        var plan = new ProjectPlan(
            current?.Id ?? Guid.NewGuid(), projectId, template.Id, template.Name,
            EvaluateStage(generatedTasks, null, activeTemplate.Stages), null, null,
            generatedTasks.Min(item => item.PlannedStart), generatedTasks.Max(item => item.PlannedFinish), ForecastFinish(generatedTasks),
            current?.BaselineVersion ?? 0, generatedTasks,
            current?.CreatedBy ?? actor, current?.CreatedAt ?? now, actor, now, current?.RowVersion ?? 0)
        {
            Stages = activeTemplate.Stages,
            HolidayOverrides = current?.HolidayOverrides ?? [],
            StageSchedules = AllocateStageSchedules(activeTemplate.Stages, command.StartDate, command.TotalDurationDays, command.IndependentStages)
        };
        var saved = await SaveWithChildrenAsync(project, plan, current?.RowVersion, null, actor, role, cancellationToken);
        await AuditAsync(actor, current is null ? "project-plan.generate" : "project-plan.regenerate", nameof(ProjectPlan), saved.Id, $"{project.Code}；模板{template.Name}；{reason}", cancellationToken);
        return saved;
    }

    public async Task<ProjectPlan> SupplementStageScheduleAsync(Guid projectId, DateOnly startDate, int totalDurationDays, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var project = await RequireManageAsync(projectId, actor, ProjectPlanPermissions.Schedule, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        if (current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
        if (current.ApprovalStatus == ProjectPlanApprovalStatus.Approved)
            throw new PdmRuleException("已生效计划不能直接补充排期，请发起变更申请。");
        if (current.StageSchedules.Count > 0) throw new PdmRuleException("计划已保存阶段排期，不能重复补充。");
        var stages = current.Stages.Where(stage => stage.ParticipatesInDelivery == true).ToArray();
        if (totalDurationDays is < 1 or > 3650 || stages.Length == 0 || stages.Sum(stage => stage.DurationRatio) != 1)
            throw new PdmRuleException("请确认总工期及原计划的阶段工期比例（合计须为100%）。");
        var schedules = AllocateStageSchedules(stages, startDate, totalDurationDays, null);
        var now = timeProvider.GetUtcNow();
        var reason = $"补充原始交付阶段排期：{startDate:yyyy-MM-dd}开始，{totalDurationDays}自然日；不修改子任务";
        var saved = await plans.SavePlanAsync(current with
        {
            StageSchedules = schedules, UpdatedBy = actor, UpdatedAt = now,
            ApprovalStatus = ProjectPlanApprovalStatus.Draft,
            ApprovalAssignee = null, SubmittedBy = null, SubmittedAt = null
        }, expectedRowVersion, null, cancellationToken);
        await AuditAsync(actor, "project-plan.stage-schedule", nameof(ProjectPlan), saved.Id, $"{project.Code}；{reason}", cancellationToken);
        return FilterSyncResults(saved);
    }

    public async Task DeleteDraftAsync(Guid projectId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken, bool includeIndependentChildren = false)
    {
        var project = await RequireManageAsync(projectId, actor, ProjectPlanPermissions.Delete, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        if (current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
        var deletingApprovedPlan = current.ApprovalStatus == ProjectPlanApprovalStatus.Approved;
        if (deletingApprovedPlan && (current.ChangeDraftSource is null || current.ChangeRequest?.Status != ProjectPlanApprovalStatus.Approved))
            throw new PdmRuleException("已生效计划不能直接删除，请先申请并取得变更权限。");
        if (deletingApprovedPlan && !string.Equals(actor, current.ChangeRequest!.SubmittedBy, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("仅变更申请人可以删除本次变更草稿及原计划。");
        var deleted = new List<(Project Project, ProjectPlan Plan)> { (project, current) };
        if (project.ParentProjectId is null)
        {
            var children = (await repository.ListProjectFamilyHeadersAsync(project.Id, cancellationToken))
                .Where(item => item.ParentProjectId == project.Id).ToDictionary(item => item.Id);
            var childPlans = await plans.ListPlansAsync(children.Keys, cancellationToken);
            var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, children.Keys, [project, .. children.Values], actor, cancellationToken);
            foreach (var childPlan in childPlans.Where(plan => plan.ApprovalStatus != ProjectPlanApprovalStatus.Approved
                && ((plan.FollowsParentPlan && plan.ParentPlanId == current.Id) || (!deletingApprovedPlan && includeIndependentChildren))))
            {
                var child = children[childPlan.ProjectId];
                if (!CanWrite(grants.GetValueOrDefault(child.Id), ProjectPlanPermissions.Delete))
                    throw new UnauthorizedAccessException("存在无权清空计划的子项目，未删除任何计划。");
                deleted.Add((child, childPlan));
            }
        }
        await plans.DeletePlansAsync(deleted.ToDictionary(item => item.Plan.ProjectId, item => item.Plan.RowVersion), cancellationToken);
        foreach (var item in deleted)
            await AuditAsync(actor, "project-plan.delete", nameof(ProjectPlan), item.Plan.Id,
                $"{item.Project.Code}；{(item.Plan.ApprovalStatus == ProjectPlanApprovalStatus.Approved ? "经批准变更权限删除现行计划及变更草稿" : "未批准计划已永久删除")}", cancellationToken);
    }

    public async Task<ProjectPlan> SaveHolidaysAsync(Guid projectId, IReadOnlyList<ProjectPlanHoliday>? holidays, long expectedRowVersion,
        string actor, UserRole role, CancellationToken ct)
    {
        var project = await RequireManageAsync(projectId, actor, ProjectPlanPermissions.Update, ct);
        var current = await plans.FindPlanAsync(projectId, ct) ?? throw new PdmNotFoundException("请先建立当前项目的计划。");
        if (current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划已更新，请刷新后重新编辑假期。");
        if (holidays is null || holidays.Count > 366 || holidays.Any(day => day is null || day.Date.Year is < 2000 or > 2199)
            || holidays.Select(day => day.Date).Distinct().Count() != holidays.Count)
            throw new PdmRuleException("请填写不重复的有效日期（2000至2199年），最多可设置366天。");
        var normalized = holidays.OrderBy(day => day.Date).Select(day => day with { Name = Required(day.Name, 60, "假期说明") }).ToArray();
        if (normalized.SequenceEqual(current.HolidayOverrides)) return FilterSyncResults(VisiblePlan(current, actor));
        var saved = await plans.SavePlanAsync(current with
        {
            HolidayOverrides = normalized, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow()
        }, expectedRowVersion, null, ct);
        await AuditAsync(actor, "project-plan.holidays.update", nameof(ProjectPlan), saved.Id, $"{project.Code}；假期调整 {normalized.Length} 天", ct);
        return FilterSyncResults(VisiblePlan(saved, actor));
    }

    public async Task<ProjectPlan> SaveAsync(Guid projectId, SaveProjectPlanCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, cancellationToken, ProjectPlanPermissions.Update);
        var project = access.Resource.Project;
        await work.RequireRunningAsync(projectId, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        var (next, editingChangeDraft) = await PreparePlanUpdateAsync(access.Resource, current, command, actor, cancellationToken);
        // 变更草稿完成前，继续沿用当前生效的计划联动方式。
        var saved = editingChangeDraft
            ? await plans.SavePlanAsync(next, command.ExpectedRowVersion, null, cancellationToken)
            : await SaveWithChildrenAsync(project, next, command.ExpectedRowVersion, null, actor, role, cancellationToken, command.CreateMissingFollowers);
        var reason = editingChangeDraft ? "保存计划变更草稿" : "修改未批准计划";
        await AuditAsync(actor, "project-plan.update", nameof(ProjectPlan), saved.Id, $"{project.Code}；{reason}", cancellationToken);
        return editingChangeDraft ? FilterSyncResults(saved) : saved;
    }

    private async Task<(ProjectPlan Plan, bool EditingChangeDraft)> PreparePlanUpdateAsync(AuthorizationPolicy.Context resource,
        ProjectPlan current, SaveProjectPlanCommand command, string actor, CancellationToken cancellationToken)
    {
        if (current.RowVersion != command.ExpectedRowVersion) throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
        var editingChangeDraft = current.ApprovalStatus == ProjectPlanApprovalStatus.Approved && current.ChangeDraftSource is not null
            && current.ChangeRequest?.Status == ProjectPlanApprovalStatus.Approved;
        if (current.ApprovalStatus == ProjectPlanApprovalStatus.Approved && !editingChangeDraft)
            throw new PdmRuleException("已生效计划不能直接修改，请先申请并取得变更权限。");
        if (editingChangeDraft && !string.Equals(actor, current.ChangeRequest!.SubmittedBy, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("仅变更申请人可以编辑本次变更草稿。");
        current = current with { Tasks = current.Tasks.Select(NormalizeLegacyWorkflowTask).ToArray() };
        var tasks = NormalizeTasks(command.Tasks);
        var addedTasks = tasks.Where(task => current.Tasks.All(old => old.Id != task.Id)).ToArray();
        if (addedTasks.Any(task => !task.IsCustom))
            throw new PdmRuleException("只能通过任务编辑新增自定义任务。");
        tasks = tasks.Select(task => current.Tasks.FirstOrDefault(old => old.Id == task.Id) is { } existing
            ? task with { IsCustom = existing.IsCustom }
            : task with
            {
                TemplateTaskId = null,
                SourceTaskId = null,
                WorkflowKey = null,
                IsCustom = true,
                ActualStart = null,
                ActualFinish = null,
                CompletionPercent = 0,
                Status = ProjectPlanTaskStatus.NotStarted,
            }).ToArray();
        var removedTasks = current.Tasks.Where(old => tasks.All(task => task.Id != old.Id)).ToArray();
        if (removedTasks.Any(task => task.Status != ProjectPlanTaskStatus.NotStarted || task.ActualStart is not null || task.ActualFinish is not null || task.CompletionPercent != 0))
            throw new PdmRuleException("已有实际进度的任务不能删除。");
        tasks = RewireRemovedDependencies(current.Tasks, tasks);
        ValidatePlanTasks(tasks);
        if (tasks.Any(task => current.Tasks.Any(old => old.Id == task.Id && !old.IsCustom && (old.Name != task.Name || old.Stage != task.Stage || old.Weight != task.Weight))))
            throw new PdmRuleException("任务名称、所属阶段和进度权重采用生成计划时的模板配置，不能在项目计划中修改。");
        if (editingChangeDraft && tasks.Any(task => current.Tasks.Any(old => old.Id == task.Id && old.Status == ProjectPlanTaskStatus.Completed
            && (task.PlannedStart != old.PlannedStart || task.PlannedFinish != old.PlannedFinish || task.Assignee != old.Assignee))))
            throw new PdmRuleException("已完成任务的计划日期和责任人不能在变更草稿中调整。");
        var stages = ValidateStages(command.Stages ?? current.Stages, tasks.Select(item => item.Stage));
        if (current.Stages.All(stage => stage.ParticipatesInDelivery is not null))
        {
            if (stages.Count != current.Stages.Count || stages.Any(stage => !current.Stages.Any(old => old.Code == stage.Code
                && old.ParticipatesInDelivery == stage.ParticipatesInDelivery && old.DurationRatio == stage.DurationRatio
                && old.ProgressRatio == stage.ProgressRatio && old.IndependentDurationDays == stage.IndependentDurationDays)))
                throw new PdmRuleException("阶段分配采用生成计划时的模板快照，不能通过任务编辑修改分配规则。");
            if (stages.Any(stage => tasks.Any(task => task.Stage == stage.Code) && tasks.Where(task => task.Stage == stage.Code).Sum(task => task.Weight) <= 0))
                throw new PdmRuleException("每个阶段的子任务总权重必须大于0。");
        }
        if (tasks.Any(item => item.Status != (current.Tasks.FirstOrDefault(old => old.Id == item.Id)?.Status ?? ProjectPlanTaskStatus.NotStarted)
            || item.CompletionPercent != (current.Tasks.FirstOrDefault(old => old.Id == item.Id)?.CompletionPercent ?? 0)
            || item.ActualStart != current.Tasks.FirstOrDefault(old => old.Id == item.Id)?.ActualStart
            || item.ActualFinish != current.Tasks.FirstOrDefault(old => old.Id == item.Id)?.ActualFinish))
            throw new PdmRuleException("请在首版计划批准生效后，通过进度填报修改任务实际进度。");
        await ValidateAssigneeChangesAsync(resource, current.Tasks, tasks, cancellationToken);
        tasks = tasks.Select(item => current.Tasks.FirstOrDefault(old => old.Id == item.Id) is { } existing
            ? item with
            {
                TemplateTaskId = existing.TemplateTaskId,
                SourceTaskId = existing.SourceTaskId,
                WorkflowKey = existing.WorkflowKey,
                IsCustom = existing.IsCustom,
                BaselineStart = existing.BaselineStart,
                BaselineFinish = existing.BaselineFinish
            }
            : item).ToArray();
        tasks = CascadeDependentTasks(tasks);
        var shiftDays = addedTasks.Length == 0 ? tasks[0].PlannedStart.DayNumber - current.Tasks.First(old => old.Id == tasks[0].Id).PlannedStart.DayNumber : 0;
        var shiftedTogether = shiftDays != 0 && tasks.All(task => current.Tasks.Any(old => old.Id == task.Id
            && task.PlannedStart == old.PlannedStart.AddDays(shiftDays) && task.PlannedFinish == old.PlannedFinish.AddDays(shiftDays)));
        var now = timeProvider.GetUtcNow();
        var planningChanged = tasks.Count != current.Tasks.Count || tasks.Any(task => current.Tasks.Any(old => old.Id == task.Id
            && (task.PlannedStart != old.PlannedStart || task.PlannedFinish != old.PlannedFinish
                || task.IsRequired != old.IsRequired || task.IsMilestone != old.IsMilestone
                || task.SortOrder != old.SortOrder
                || (old.IsCustom && (task.Name != old.Name || task.Stage != old.Stage || task.Weight != old.Weight))
                || !task.PredecessorTaskIds.SequenceEqual(old.PredecessorTaskIds)))) || !stages.SequenceEqual(current.Stages);
        var next = current with
        {
            FollowsParentPlan = current.FollowsParentPlan && !planningChanged,
            CurrentStage = EvaluateStage(tasks, current.ManualStage, stages),
            Stages = stages,
            StageSchedules = shiftedTogether ? current.StageSchedules.Select(stage => stage with { StartDate = stage.StartDate.AddDays(shiftDays) }).ToArray()
                : current.StageSchedules,
            PlannedStart = tasks.Min(item => item.PlannedStart),
            PlannedFinish = tasks.Max(item => item.PlannedFinish),
            ForecastFinish = ForecastFinish(tasks),
            Tasks = tasks,
            ApprovalStatus = editingChangeDraft ? ProjectPlanApprovalStatus.Approved : ProjectPlanApprovalStatus.Draft,
            ApprovalAssignee = editingChangeDraft ? current.ApprovalAssignee : null,
            SubmittedBy = editingChangeDraft ? current.SubmittedBy : null,
            SubmittedAt = editingChangeDraft ? current.SubmittedAt : null,
            ApprovalComment = editingChangeDraft ? current.ApprovalComment : null,
            UpdatedBy = actor,
            UpdatedAt = now
        };
        return (next, editingChangeDraft);
    }

    public async Task<IReadOnlyList<ProjectPlanAssignee>> ListAssigneesAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, ct, ProjectPlanPermissions.Update);
        return await ReadAssigneesAsync(access.Resource, null, ct);
    }

    private async Task<IReadOnlyList<ProjectPlanAssignee>> ReadAssigneesAsync(AuthorizationPolicy.Context resource,
        IReadOnlySet<string>? requested, CancellationToken ct)
    {
        var companyId = resource.Project.OrganizationId;
        if (companyId is null) return [];
        var settings = await repository.GetAuthorizationSettingsAsync(ct);
        var candidates = new List<ProjectPlanAssignee>();
        foreach (var user in await repository.ListUsersAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (!user.IsActive || user.CompanyId != companyId || (requested is not null && !requested.Contains(user.Username))) continue;
            var context = resource with { User = user };
            var permissions = AuthorizationPolicy.Decisions(settings, context).Where(item => item.Allowed).Select(item => item.Permission).ToHashSet();
            if (!CanWrite(new(context, permissions), ProjectPlanPermissions.Progress)) continue;
            var displayName = user.DisplayName?.Trim();
            candidates.Add(new(user.Username, string.IsNullOrEmpty(displayName) || string.Equals(displayName, user.Username, StringComparison.OrdinalIgnoreCase)
                ? "姓名待补充" : displayName));
        }
        return candidates;
    }

    private async Task ValidateAssigneeChangesAsync(AuthorizationPolicy.Context resource, IReadOnlyList<ProjectPlanTask> previous,
        IReadOnlyList<ProjectPlanTask> current, CancellationToken ct)
    {
        var old = previous.ToDictionary(item => item.Id, item => item.Assignee);
        var requested = current.Where(task => !string.IsNullOrWhiteSpace(task.Assignee)
                && !string.Equals(task.Assignee, old.GetValueOrDefault(task.Id), StringComparison.OrdinalIgnoreCase))
            .Select(task => task.Assignee!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested.Count == 0) return;
        var eligible = await ReadAssigneesAsync(resource, requested, ct);
        if (eligible.Count != requested.Count) throw new PdmRuleException("请选择项目所属公司内有该项目计划进度填报权限的启用人员。");
    }

    private async Task<ProjectPlan> SaveWithChildrenAsync(Project project, ProjectPlan source, long? expectedRowVersion,
        ProjectPlanVersion? version, string actor, UserRole role, CancellationToken cancellationToken, bool createMissingFollowers = false)
    {
        if (project.ParentProjectId is not null)
            return await plans.SavePlanAsync(source, expectedRowVersion, version, cancellationToken);
        var writes = new List<ProjectPlanWrite>();
        var results = new List<ProjectPlanSyncResult>();
        var children = (await repository.ListProjectFamilyHeadersAsync(project.Id, cancellationToken))
            .Where(item => item.ParentProjectId == project.Id).ToArray();
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, children.Select(child => child.Id).ToArray(),
            [project, .. children], actor, cancellationToken);
        foreach (var child in children)
        {
            var access = grants.GetValueOrDefault(child.Id);
            if (!CanRead(access)) continue;
            var current = await plans.FindPlanAsync(child.Id, cancellationToken, includeDeleted: true);
            var skip = current is null && expectedRowVersion is not null && !createMissingFollowers ? "尚未建立计划，保留当前状态"
                : current?.IsDeleted == true ? "已删除的计划不自动恢复"
                : current?.ApprovalStatus == ProjectPlanApprovalStatus.Approved ? "已生效，保留原计划"
                : current is not null && (!current.FollowsParentPlan || current.ParentPlanId != source.Id) ? "独立计划，保留原计划"
                : !CanWrite(access, current is null ? ProjectPlanPermissions.Create : ProjectPlanPermissions.Update)
                    ? current is null ? "无子项目计划创建权限" : "无子项目计划编辑权限"
                    : null;
            var matches = source.Tasks.ToDictionary(task => task.Id, task => current?.Tasks.FirstOrDefault(old =>
                old.SourceTaskId == task.Id || (task.TemplateTaskId is not null && old.TemplateTaskId == task.TemplateTaskId)));
            var retained = matches.Values.Where(task => task is not null).Select(task => task!.Id).ToHashSet();
            if (skip is null && current is not null && current.Tasks.Any(task => !retained.Contains(task.Id)
                && (task.ActualStart is not null || task.ActualFinish is not null || task.CompletionPercent != 0)))
                skip = "任务结构变化涉及实际记录，保留原计划";
            if (skip is not null)
            {
                results.Add(new(child.Id, child.Code, skip, PlanDifferences(source, current is null ? null : VisiblePlan(current, actor))));
                continue;
            }
            var taskIds = source.Tasks.ToDictionary(task => task.Id, task => matches[task.Id]?.Id ?? Guid.NewGuid());
            var tasks = source.Tasks.Select(task =>
            {
                var old = matches[task.Id];
                return task with
                {
                    Id = taskIds[task.Id], SourceTaskId = task.Id,
                    Assignee = old is not null ? old.Assignee : ResolveAssigneeForStage(task.Stage, child),
                    ActualStart = old?.ActualStart, ActualFinish = old?.ActualFinish,
                    CompletionPercent = old?.CompletionPercent ?? 0, Status = old?.Status ?? ProjectPlanTaskStatus.NotStarted,
                    BaselineStart = old?.BaselineStart, BaselineFinish = old?.BaselineFinish,
                    PredecessorTaskIds = task.PredecessorTaskIds.Select(id => taskIds[id]).ToArray()
                };
            }).ToArray();
            var copied = source with
            {
                Id = current?.Id ?? Guid.NewGuid(), ProjectId = child.Id, Tasks = tasks,
                HolidayOverrides = current?.HolidayOverrides ?? [],
                FollowsParentPlan = true, ParentPlanId = source.Id, ParentPlanRowVersion = (expectedRowVersion ?? 0) + 1,
                ChildSyncResults = [], CurrentStage = EvaluateStage(tasks, current?.ManualStage, source.Stages),
                ManualStage = current?.ManualStage, ManualStageReason = current?.ManualStageReason,
                PlannedStart = tasks.Min(item => item.PlannedStart), PlannedFinish = tasks.Max(item => item.PlannedFinish),
                ForecastFinish = ForecastFinish(tasks), BaselineVersion = current?.BaselineVersion ?? 0,
                ApprovalStatus = ProjectPlanApprovalStatus.Draft, ApprovalAssignee = null,
                SubmittedBy = null, SubmittedAt = null, ApprovedBy = null, ApprovedAt = null, ApprovalComment = null,
                CreatedBy = current?.CreatedBy ?? actor, CreatedAt = current?.CreatedAt ?? source.UpdatedAt,
                RowVersion = current?.RowVersion ?? 0
            };
            writes.Add(new(copied, current?.RowVersion, null));
            results.Add(new(child.Id, child.Code, current is null ? "已新建跟随草稿" : "已同步（草稿）", []));
        }
        writes.Insert(0, new(source with { ChildSyncResults = results }, expectedRowVersion, version));
        // Parent, children and their version snapshots succeed or roll back together.
        return (await plans.SavePlansAsync(writes, cancellationToken))[0];
    }

    private static IReadOnlyList<string> PlanDifferences(ProjectPlan source, ProjectPlan? target)
    {
        if (target is null || target.IsDeleted) return ["未建立有效计划"];
        var differences = ComparePlanSchedules(source, target);
        return differences.Count == 0 ? ["任务日期与主项目一致，仍保留独立/审批状态"] : differences;
    }

    private static IReadOnlyList<string> ComparePlanSchedules(ProjectPlan source, ProjectPlan target)
    {
        var differences = new List<string>();
        var matches = new Dictionary<Guid, ProjectPlanTask>();
        var unmatched = target.Tasks.ToDictionary(task => task.Id);
        foreach (var task in source.Tasks.OrderBy(task => task.SortOrder))
        {
            var match = unmatched.Values.FirstOrDefault(item => item.SourceTaskId == task.Id)
                ?? unmatched.Values.FirstOrDefault(item => task.TemplateTaskId is Guid templateId && item.TemplateTaskId == templateId)
                ?? unmatched.Values.FirstOrDefault(item => item.Name == task.Name && item.Stage == task.Stage);
            if (match is null)
            {
                differences.Add($"缺少任务：{task.Name}");
                continue;
            }
            matches[task.Id] = match;
            unmatched.Remove(match.Id);
            if (match.PlannedStart != task.PlannedStart || match.PlannedFinish != task.PlannedFinish)
                differences.Add($"{task.Name}：子项目 {match.PlannedStart:yyyy-MM-dd} ～ {match.PlannedFinish:yyyy-MM-dd}，主项目 {task.PlannedStart:yyyy-MM-dd} ～ {task.PlannedFinish:yyyy-MM-dd}");
            if (match.Name != task.Name || match.Stage != task.Stage || match.IsMilestone != task.IsMilestone || match.IsRequired != task.IsRequired)
                differences.Add($"{task.Name}的名称、阶段或任务类型有差异");
        }
        foreach (var task in source.Tasks)
            if (matches.TryGetValue(task.Id, out var match)
                && !match.PredecessorTaskIds.ToHashSet().SetEquals(task.PredecessorTaskIds.Select(id => matches.GetValueOrDefault(id)?.Id ?? Guid.Empty)))
                differences.Add($"{task.Name}的前置任务有差异");
        if (!matches.Values.Select(task => task.SortOrder).SequenceEqual(matches.Values.Select(task => task.SortOrder).Order()))
            differences.Add("任务顺序不同");
        foreach (var task in unmatched.Values)
            differences.Add($"子项目独有任务：{task.Name}");
        if (!source.StageSchedules.SequenceEqual(target.StageSchedules)) differences.Add("阶段计划区间不同");
        return differences;
    }

    public async Task<ProjectPlan> SetBaselineAsync(Guid projectId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var project = await RequireManageAsync(projectId, actor, ProjectPlanPermissions.Baseline, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        RequireEffective(current);
        if (current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
        var now = timeProvider.GetUtcNow();
        var nextBaseline = current.BaselineVersion + 1;
        var saved = await plans.SavePlanAsync(current with
        {
            BaselineVersion = nextBaseline,
            Tasks = current.Tasks.Select(item => item with { BaselineStart = item.PlannedStart, BaselineFinish = item.PlannedFinish }).ToArray(),
            UpdatedBy = actor,
            UpdatedAt = now
        }, expectedRowVersion, NewVersion(current, $"设置基线V{nextBaseline}", actor, now), cancellationToken);
        await AuditAsync(actor, "project-plan.baseline", nameof(ProjectPlan), saved.Id, $"{project.Code}；基线V{nextBaseline}", cancellationToken);
        return FilterSyncResults(saved);
    }

    public async Task<ProjectPlan> UpdateProgressAsync(Guid projectId, Guid taskId, UpdateProjectPlanTaskProgressCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var project = await RequireManageAsync(projectId, actor, ProjectPlanPermissions.Progress, cancellationToken);
        await work.RequireRunningAsync(projectId, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        RequireEffective(current);
        if (current.RowVersion != command.ExpectedRowVersion) throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
        var task = current.Tasks.FirstOrDefault(item => item.Id == taskId) ?? throw new PdmNotFoundException("计划任务不存在。");
        if (command.CompletionPercent is < 0 or > 100) throw new PdmRuleException("完成比例必须为0至100。");
        var today = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime);
        if (command.ActualStart > today || command.ActualFinish > today) throw new PdmRuleException("实际开始和实际完成不能晚于今天。");
        if (command.ActualFinish is not null && command.ActualStart is null) throw new PdmRuleException("填写实际完成日期前必须填写实际开始日期。");
        if (command.ActualStart is not null && command.ActualFinish < command.ActualStart) throw new PdmRuleException("实际完成日期不能早于实际开始日期。");
        var status = command.CompletionPercent switch { 0 => ProjectPlanTaskStatus.NotStarted, 100 => ProjectPlanTaskStatus.Completed, _ => ProjectPlanTaskStatus.InProgress };
        var updatedTask = task with
        {
            CompletionPercent = command.CompletionPercent,
            ActualStart = command.ActualStart ?? (command.CompletionPercent > 0 ? DateOnly.FromDateTime(timeProvider.GetUtcNow().LocalDateTime) : null),
            ActualFinish = command.CompletionPercent == 100 ? command.ActualFinish ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().LocalDateTime) : null,
            Status = status
        };
        var tasks = current.Tasks.Select(item => item.Id == taskId ? updatedTask : item).ToArray();
        var now = timeProvider.GetUtcNow();
        var source = current.ChangeDraftSource;
        if (source is not null)
        {
            var sourceTasks = source.Tasks.Select(item => item.Id == taskId ? item with
            {
                CompletionPercent = updatedTask.CompletionPercent, ActualStart = updatedTask.ActualStart,
                ActualFinish = updatedTask.ActualFinish, Status = updatedTask.Status
            } : item).ToArray();
            source = source with { Tasks = sourceTasks, CurrentStage = EvaluateStage(sourceTasks, source.ManualStage, source.Stages),
                ForecastFinish = ForecastFinish(sourceTasks), UpdatedBy = actor, UpdatedAt = now, ChangeDraftSource = null };
        }
        var saved = await plans.SavePlanAsync(current with
        {
            Tasks = tasks,
            CurrentStage = EvaluateStage(tasks, current.ManualStage, current.Stages),
            ForecastFinish = ForecastFinish(tasks),
            ChangeDraftSource = source,
            UpdatedBy = actor,
            UpdatedAt = now
        }, command.ExpectedRowVersion, NewVersion(EffectivePlan(current), $"填报“{task.Name}”实际进度{command.CompletionPercent}%", actor, now), cancellationToken);
        await AuditAsync(actor, "project-plan.progress", nameof(ProjectPlanTask), taskId, $"{project.Code}；{task.Name}；{command.CompletionPercent}%", cancellationToken, projectId);
        return FilterSyncResults(saved);
    }

    public async Task SyncReleasedBomProgressAsync(Guid projectId, CancellationToken cancellationToken)
    {
        if ((await work.ReadAsync([projectId], cancellationToken)).ContainsKey(projectId)) return;
        var current = await plans.FindPlanAsync(projectId, cancellationToken);
        if (current?.ApprovalStatus != ProjectPlanApprovalStatus.Approved) return;
        var published = (await repository.ListReleasePackagesAsync(projectId, cancellationToken))
            .Where(item => item.State == ReleasePackageState.Published && item.PublishedAt.HasValue).ToArray();
        DateOnly? FirstPublication(ReleaseScope scope, Func<ReleasePackage, bool> legacyHasKind) => published
            .Where(item => item.Scope == scope || (item.Scope == ReleaseScope.LegacyCombined && legacyHasKind(item)))
            .Select(item => (DateOnly?)DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(item.PublishedAt!.Value, timeProvider.LocalTimeZone).DateTime))
            .OrderBy(date => date).FirstOrDefault();
        var standard = FirstPublication(ReleaseScope.StandardFormal, item => item.StandardBomVersionId.HasValue);
        var nonStandard = FirstPublication(ReleaseScope.NonStandardWithDrawing, item => item.NonStandardBomVersionId.HasValue);
        var electricalDrawing = FirstPublication(ReleaseScope.ElectricalDrawing, _ => false);
        var today = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime);
        ProjectPlanTask[] ApplyBomProgress(IReadOnlyList<ProjectPlanTask> sourceTasks) => sourceTasks.Select(task =>
        {
            DateOnly? finish = task.Name.Trim() switch
            {
                _ when task.WorkflowKey == ProjectPlanWorkflowTask.StandardBom => standard,
                _ when task.WorkflowKey == ProjectPlanWorkflowTask.NonStandardBom => nonStandard,
                _ when task.WorkflowKey == ProjectPlanWorkflowTask.ElectricalDrawing => electricalDrawing,
                _ when task.WorkflowKey == ProjectPlanWorkflowTask.MechanicalDesign && standard.HasValue && nonStandard.HasValue => standard > nonStandard ? standard : nonStandard,
                "标准件BOM" => standard,
                "非标件BOM" or "非标件BOM+图纸" => nonStandard,
                "电气图纸发布" when string.IsNullOrEmpty(task.WorkflowKey) => electricalDrawing,
                "机械设计" when standard.HasValue && nonStandard.HasValue => standard > nonStandard ? standard : nonStandard,
                _ => null
            };
            // Keep existing actual records; do not invent completion for unrelated or conflicting tasks.
            if (finish is null || finish > today || task.CompletionPercent == 100 || task.ActualStart > finish) return task;
            return task with { CompletionPercent = 100, Status = ProjectPlanTaskStatus.Completed,
                ActualStart = task.ActualStart ?? finish, ActualFinish = finish };
        }).ToArray();
        var tasks = ApplyBomProgress(current.Tasks);
        if (tasks.SequenceEqual(current.Tasks)) return;
        var now = timeProvider.GetUtcNow();
        const string actor = "system:bom-release";
        var changed = string.Join("、", tasks.Where((task, index) => task != current.Tasks[index]).Select(task => task.Name));
        var source = current.ChangeDraftSource;
        if (source is not null)
        {
            var sourceTasks = ApplyBomProgress(source.Tasks);
            source = source with { Tasks = sourceTasks, CurrentStage = EvaluateStage(sourceTasks, source.ManualStage, source.Stages),
                ForecastFinish = ForecastFinish(sourceTasks), UpdatedBy = actor, UpdatedAt = now, ChangeDraftSource = null };
        }
        var saved = await plans.SavePlanAsync(current with { Tasks = tasks,
            CurrentStage = EvaluateStage(tasks, current.ManualStage, current.Stages), ForecastFinish = ForecastFinish(tasks),
            ChangeDraftSource = source, UpdatedBy = actor, UpdatedAt = now }, current.RowVersion,
            NewVersion(EffectivePlan(current), $"正式发布自动完成：{changed}", actor, now), cancellationToken);
        await AuditAsync(actor, "project-plan.bom-release", nameof(ProjectPlan), saved.Id, $"正式发布自动完成：{changed}", cancellationToken, projectId);
    }

    internal async Task TrySyncReleasedBomProgressAsync(Guid projectId, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await SyncReleasedBomProgressAsync(projectId, ct); return; }
            catch (PdmConflictException) when (attempt < 2) { }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                await AuditAsync("system:bom-release", "project-plan.release-writeback-failed", nameof(ProjectPlan),
                    projectId, $"正式发布已完成，项目计划回写失败：{error.Message}", ct, projectId);
                return;
            }
        }
    }

    public async Task<ProjectPlan> SetStageAsync(Guid projectId, SetProjectPlanStageCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var project = await RequireManageAsync(projectId, actor, ProjectPlanPermissions.Stage, cancellationToken);
        if (await plans.FindWorkControlAsync(projectId, cancellationToken) is not null)
            throw new PdmConflictException("请在项目设置中调整项目执行状态。");
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        RequireEffective(current);
        if (current.RowVersion != command.ExpectedRowVersion) throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
        if (command.Stage is not null && command.Stage is not (ProjectPlanStage.Paused or ProjectPlanStage.Cancelled or ProjectPlanStage.Terminated))
            throw new PdmRuleException("人工状态仅用于暂停、取消或终止；正常阶段由任务完成条件自动判断。");
        var reason = Required(command.Reason, 300, "阶段调整原因");
        if (ProjectWorkGate.IsClosed(current.ManualStage))
            throw new PdmConflictException("项目已取消或终止，原待办不能直接恢复。");
        if (current.ManualStage == command.Stage) return FilterSyncResults(current);
        if (current.PendingWorkNotice is not null)
        {
            await SendPendingStageNoticeAsync(project, current.PendingWorkNotice, cancellationToken);
        }
        var family = await ReadWorkScopeAsync(project, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var changed = await ReadWorkChangesAsync(project, family, command.Stage, cancellationToken);
        var notice = changed.Length == 0 ? null : new ProjectWorkNotice(Guid.NewGuid(), changed, StageNoticeTitle(command.Stage), reason, actor, now);
        var source = current.ChangeDraftSource is null ? null : current.ChangeDraftSource with
        {
            ManualStage = command.Stage, ManualStageReason = command.Stage is null ? null : reason,
            CurrentStage = EvaluateStage(current.ChangeDraftSource.Tasks, command.Stage, current.ChangeDraftSource.Stages),
            UpdatedBy = actor, UpdatedAt = now, ChangeDraftSource = null
        };
        var saved = await plans.SavePlanAsync(current with
        {
            ManualStage = command.Stage,
            ManualStageReason = command.Stage is null ? null : reason,
            CurrentStage = EvaluateStage(current.Tasks, command.Stage, current.Stages),
            ChangeDraftSource = source,
            ClosePendingWork = ProjectWorkGate.IsClosed(command.Stage),
            PendingWorkNotice = notice,
            UpdatedBy = actor,
            UpdatedAt = now
        }, command.ExpectedRowVersion, NewVersion(EffectivePlan(current), reason, actor, now), cancellationToken);
        await AuditAsync(actor, "project-plan.stage", nameof(ProjectPlan), saved.Id, $"{project.Code}；{saved.CurrentStage}；{reason}", cancellationToken);
        return FilterSyncResults(saved) with { PendingWorkNotice = saved.PendingWorkNotice };
    }

    public async Task<IReadOnlyList<ProjectPlan>> ReuseAsync(Guid rootProjectId, ReuseProjectPlanCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var root = await RequireManageAsync(rootProjectId, actor, ProjectPlanPermissions.Reuse, cancellationToken);
        if (root.ParentProjectId is not null) throw new PdmRuleException("请在主项目中批量套用子项目计划。");
        var family = await repository.ListProjectFamilyHeadersAsync(rootProjectId, cancellationToken);
        var children = family.Where(item => item.ParentProjectId == rootProjectId).ToDictionary(item => item.Id);
        if (!children.TryGetValue(command.SourceProjectId, out var sourceProject)) throw new PdmRuleException("来源必须是当前主项目下的子项目。");
        var targetIds = command.TargetProjectIds.Distinct().Where(item => item != command.SourceProjectId).ToArray();
        if (targetIds.Length == 0) throw new PdmRuleException("请至少选择一个目标子项目。");
        if (targetIds.Any(id => !children.ContainsKey(id))) throw new PdmRuleException("目标项目必须属于当前主项目。");
        var ids = targetIds.Append(command.SourceProjectId).ToArray();
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, ids, family, actor, cancellationToken);
        if (ids.Any(id => !CanWrite(grants.GetValueOrDefault(id), ProjectPlanPermissions.Reuse)))
            throw new UnauthorizedAccessException("来源和所有目标子项目都需要计划复用权限，未套用任何计划。");
        var existing = (await plans.ListPlansAsync(ids, cancellationToken)).ToDictionary(plan => plan.ProjectId);
        if (!existing.TryGetValue(command.SourceProjectId, out var original)) throw new PdmRuleException("来源子项目尚未生成计划。");
        var source = VisiblePlan(original, actor);
        var reason = Required(command.ChangeReason, 300, "套用原因");
        var targets = new List<(Project Project, ProjectPlan? Current)>();
        foreach (var targetId in targetIds)
        {
            var target = children[targetId];
            var current = existing.GetValueOrDefault(targetId);
            if (!grants[targetId].Allows(current is null ? ProjectPlanPermissions.Create : ProjectPlanPermissions.Update))
                throw new UnauthorizedAccessException("套用新计划需要目标项目的计划创建权限，覆盖已有计划需要编辑权限。未套用任何计划。");
            if (current?.ApprovalStatus == ProjectPlanApprovalStatus.Approved) throw new PdmRuleException($"子项目“{target.Code}”已批准生效，不能覆盖为首版草稿。");
            if (current is not null && !command.ReplaceExisting) throw new PdmConflictException($"子项目“{target.Code}”已有计划；如需替换请勾选覆盖现有计划。");
            targets.Add((target, current));
        }

        var now = timeProvider.GetUtcNow();
        var writes = new List<ProjectPlanWrite>();
        foreach (var (target, current) in targets)
        {
            var taskIds = source.Tasks.ToDictionary(item => item.Id, _ => Guid.NewGuid());
            var tasks = source.Tasks.Select(item => item with
            {
                Id = taskIds[item.Id],
                Assignee = ResolveAssigneeForStage(item.Stage, target),
                BaselineStart = null,
                BaselineFinish = null,
                ActualStart = null,
                ActualFinish = null,
                CompletionPercent = 0,
                Status = ProjectPlanTaskStatus.NotStarted,
                PredecessorTaskIds = item.PredecessorTaskIds.Select(id => taskIds[id]).ToArray()
            }).ToArray();
            var copied = new ProjectPlan(
                current?.Id ?? Guid.NewGuid(), target.Id, source.TemplateId, $"{source.TemplateName}（套用自{sourceProject.Code}）",
                EvaluateStage(tasks, null, source.Stages), null, null,
                tasks.Min(item => item.PlannedStart), tasks.Max(item => item.PlannedFinish), ForecastFinish(tasks), 0, tasks,
                current?.CreatedBy ?? actor, current?.CreatedAt ?? now, actor, now, current?.RowVersion ?? 0)
                { Stages = source.Stages, StageSchedules = source.StageSchedules, HolidayOverrides = current?.HolidayOverrides ?? [] };
            writes.Add(new(copied, current?.RowVersion, null));
        }
        var savedPlans = await plans.SavePlansAsync(writes, cancellationToken);
        foreach (var saved in savedPlans)
            await AuditAsync(actor, "project-plan.reuse", nameof(ProjectPlan), saved.Id, $"{children[saved.ProjectId].Code}；来源{sourceProject.Code}；{reason}", cancellationToken);
        return savedPlans;
    }

    public async Task<IReadOnlyList<ProjectPlanVersion>> ListVersionsAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, cancellationToken);
        var plan = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        var versions = await plans.ListVersionsAsync(plan.Id, cancellationToken);
        var visible = await VisibleSyncProjectsAsync(access, versions.Select(item => item.Snapshot), actor, cancellationToken);
        return versions.Select(item => item with { Snapshot = FilterSyncResults(item.Snapshot, visible) }).ToArray();
    }

    public async Task<ProjectPlanPortfolio> GetPortfolioAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, cancellationToken);
        var rootId = access.Resource.Root.Id;
        var family = await repository.ListProjectFamilyHeadersAsync(rootId, cancellationToken);
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, family.Select(item => item.Id).ToArray(),
            family, actor, cancellationToken, access.Resource.Directory);
        var projects = family.Where(item => (item.Id == rootId || item.ParentProjectId == rootId)
                && CanRead(grants.GetValueOrDefault(item.Id)))
            .OrderBy(item => item.ParentProjectId is null ? 0 : 1)
            .ThenBy(item => item.ChildSequence ?? 0)
            .ToArray();
        var visible = projects.Where(item => item.ParentProjectId == rootId).Select(item => item.Id).ToHashSet();
        var loaded = (await plans.ListPlansAsync(projects.Select(item => item.Id).ToArray(), cancellationToken))
            .Select(plan => WithTaskBounds(plan)!).ToDictionary(item => item.ProjectId);
        var master = loaded.GetValueOrDefault(rootId);
        var stopped = await work.ReadAsync(projects, cancellationToken);
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().LocalDateTime);
        var items = projects.Select(project =>
        {
            loaded.TryGetValue(project.Id, out var plan);
            var effective = plan?.ApprovalStatus == ProjectPlanApprovalStatus.Approved;
            var stop = stopped.GetValueOrDefault(project.Id);
            var operational = plan is null ? null : WithWorkStage(EffectivePlan(plan), stop);
            var percent = effective ? CompletionPercent(operational!.Tasks, operational.Stages) : 0;
            var lagging = stop is null && effective && operational!.Tasks.Any(task => task.Status != ProjectPlanTaskStatus.Completed && task.PlannedFinish < today);
            var atRisk = stop is null && !lagging && effective && operational!.Tasks.Any(task => task.Status != ProjectPlanTaskStatus.Completed && task.PlannedFinish >= today && task.PlannedFinish <= today.AddDays(7));
            var visiblePlan = plan is null ? null : WithWorkStage(FilterSyncResults(VisiblePlan(plan, actor), visible), stop);
            var differences = master is not null && visiblePlan is not null && project.Id != rootId
                && !IsFollowingPlan(visiblePlan, master) ? ComparePlanSchedules(EffectivePlan(master), visiblePlan) : null;
            return new ProjectPlanPortfolioItem(project.Id, project.Code, project.Name, project.Id == rootId, plan is not null, stop ?? (effective ? operational!.CurrentStage : null), percent,
                operational?.PlannedStart, operational?.PlannedFinish, operational?.ForecastFinish, lagging, atRisk,
                visiblePlan)
            {
                ScheduleDifferences = differences,
                BatchEditBlockedReason = differences is { Count: > 0 }
                    ? ChildPlanEditBlock(plan!, actor, stop, CanWrite(grants.GetValueOrDefault(project.Id), ProjectPlanPermissions.Update)) : null,
            };
        }).ToArray();
        var active = items.Where(item => item.Plan?.ApprovalStatus == ProjectPlanApprovalStatus.Approved && item.CurrentStage is not (ProjectPlanStage.Cancelled or ProjectPlanStage.Terminated)).ToArray();
        var stage = stopped.GetValueOrDefault(rootId) ?? (active.Any(item => item.CurrentStage == ProjectPlanStage.Paused)
            ? ProjectPlanStage.Paused
            : active.OrderBy(item => Array.FindIndex(item.Plan!.Stages.ToArray(), stage => stage.Code == item.CurrentStage)).Select(item => item.CurrentStage!).FirstOrDefault(ProjectPlanStage.Design));
        var weighted = active.Length == 0 ? 0 : (int)Math.Round(active.Average(item => item.CompletionPercent));
        return new ProjectPlanPortfolio(rootId, stage, weighted, items.Count(item => item.IsLagging), items.Count(item => item.IsAtRisk), active.MinOrDefault(item => item.PlannedStart), active.MaxOrDefault(item => item.PlannedFinish), items);
    }

    private static ProjectPlan WithWorkStage(ProjectPlan plan, string? stop)
    {
        if (stop is not null) return plan with { CurrentStage = stop };
        return ProjectWorkGate.IsStopped(plan.ManualStage)
            ? plan with { ManualStage = null, ManualStageReason = null, CurrentStage = EvaluateStage(plan.Tasks, null, plan.Stages) }
            : plan;
    }

    // 只投影本人现行任务。已读、消息分页及提醒设置不能改变待办状态。
    public async Task<IReadOnlyList<PlanTodoGroup>> ListMyPlanTodosAsync(string actor, Guid? companyId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actor)) return [];
        var today = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime);
        var through = today.AddDays(7);
        var sources = await plans.ListPlanTodoSourcesAsync(ct);
        var pending = sources.SelectMany(plan => plan.Tasks.Where(task => task.PlannedFinish <= through
                && string.Equals(task.Assignee, actor, StringComparison.OrdinalIgnoreCase))
                .Select(task => (plan, task)))
            .DistinctBy(x => (x.plan.ProjectId, x.task.Id)).ToArray();
        if (pending.Length == 0) return [];
        var projects = (await repository.FindProjectsAsync(pending.Select(x => x.plan.ProjectId).Distinct().ToArray(), ct))
            .Where(p => p.IsActive && (companyId is null || p.OrganizationId == companyId)).ToDictionary(p => p.Id);
        if (projects.Count == 0) return [];
        var stopped = await work.ReadAsync(projects.Values, ct);
        var visible = projects.Values.Where(p => !stopped.ContainsKey(p.Id)).ToArray();
        if (visible.Length == 0) return [];
        var resources = visible.ToDictionary(p => p.Id);
        var missing = visible.Select(ProjectWorkGate.RootId).Distinct().Except(resources.Keys).ToArray();
        if (missing.Length > 0)
            foreach (var root in await repository.FindProjectsAsync(missing, ct))
                if (root.IsActive && (companyId is null || root.OrganizationId == companyId)) resources[root.Id] = root;
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, resources.Keys.ToArray(), resources.Values, actor, ct);
        var allowed = visible.Where(p => CanRead(grants.GetValueOrDefault(p.Id))).Select(p => p.Id).ToHashSet();
        return pending.Where(x => allowed.Contains(x.plan.ProjectId))
            .Select(x => (project: resources[x.plan.ProjectId], x.task, x.plan.UpdatedAt, x.plan.Stages))
            .GroupBy(x => (Root: ProjectWorkGate.RootId(x.project), x.task.Stage, x.task.WorkflowKey,
                Name: x.task.Name.Trim(), x.task.PlannedFinish))
            .Select(group =>
            {
                var items = group.OrderBy(x => x.project.ChildSequence ?? 0).ThenBy(x => x.project.Code).ThenBy(x => x.task.SortOrder)
                    .Select(x => new PlanTodoItem(x.project.Id, x.project.Code, x.task.Id)).ToArray();
                var root = CanRead(grants.GetValueOrDefault(group.Key.Root)) ? resources[group.Key.Root].Code : null;
                var code = items.Length == 1 ? items[0].ProjectCode : root ?? "同组项目";
                return new PlanTodoGroup(code, group.Key.Name, group.Key.PlannedFinish,
                    group.Key.PlannedFinish.DayNumber - today.DayNumber, group.Max(x => x.UpdatedAt), items)
                    { RootCode = root, Stage = group.First().Stages.FirstOrDefault(s => s.Code == group.Key.Stage)?.Name };
            })
            .OrderBy(group => group.DueDate).ThenBy(group => group.ProjectCode).ThenBy(group => group.TaskName).ToArray();
    }

    public async Task<ProjectPlan> SubmitChangeAsync(Guid projectId, SubmitProjectPlanChangeCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, cancellationToken, ProjectPlanPermissions.Change);
        var project = access.Resource.Project;
        await work.RequireRunningAsync(projectId, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        RequireEffective(current);
        if (current.RowVersion != command.ExpectedRowVersion) throw new PdmConflictException("计划已被修改，请刷新后重新申请。");
        if (current.ChangeRequest?.Status == ProjectPlanApprovalStatus.Pending) throw new PdmRuleException("已有变更申请待审批，请勿重复提交。");
        if (current.ChangeDraftSource is not null) throw new PdmRuleException("已有变更草稿，请先完成或放弃后再发起新的申请。");
        var reason = Required(command.Reason, 300, "变更原因");
        // New requests only ask for permission. Retain valid task changes solely for backward compatibility
        // with requests submitted by an older UI before this workflow was introduced.
        if (command.Tasks.Select(task => task.TaskId).Distinct().Count() != command.Tasks.Count
            || command.Tasks.Any(task => !current.Tasks.Any(old => old.Id == task.TaskId)))
            throw new PdmRuleException("变更申请包含无效或重复的计划任务。");
        var assignee = current.ApprovedBy ?? ResolveApprovalAssignee(access.Resource);
        var now = timeProvider.GetUtcNow();
        // 变更权限不再走审批：提交即生效（必须填写原因），系统直接基于现行计划创建变更草稿；草稿完成前原计划继续生效。
        var request = new ProjectPlanChangeRequest(Guid.NewGuid(), command.Tasks, reason, actor, now, assignee,
            ProjectPlanApprovalStatus.Approved, actor, now, "免审批：提交即取得变更权限");
        var source = current with { ChangeRequest = request, ChangeDraftSource = null };
        var saved = await plans.SavePlanAsync(current with { ChangeRequest = request, ChangeDraftSource = source, UpdatedBy = actor, UpdatedAt = now },
            current.RowVersion, NewVersion(source, $"授予计划变更权限（免审批）：{reason}", actor, now), cancellationToken);
        await AuditAsync(actor, "project-plan.change.grant", nameof(ProjectPlan), saved.Id, reason, cancellationToken);
        return FilterSyncResults(saved);
    }

    private static ProjectPlanTask[] ApplyScheduleChanges(IReadOnlyList<ProjectPlanTask> tasks, IReadOnlyList<ProjectPlanScheduleChange> changes)
        => tasks.Select(task => changes.FirstOrDefault(change => change.TaskId == task.Id) is { } change
            ? task with { PlannedStart = change.PlannedStart, PlannedFinish = change.PlannedFinish,
                DurationDays = task.IsMilestone ? 0 : change.PlannedFinish.DayNumber - change.PlannedStart.DayNumber + 1,
                Assignee = Optional(change.Assignee, 120) }
            : task).ToArray();

    private async Task<ProjectPlan> DecideChangeAsync(Project project, ProjectPlan current, bool approve, string? comment,
        string actor, UserRole role, CancellationToken cancellationToken)
    {
        var request = current.ChangeRequest!;
        if (!string.Equals(actor, request.ApprovalAssignee, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("仅原计划审批负责人可审批此变更。");
        var reason = approve ? Optional(comment, 280) ?? "同意授予计划变更权限" : Required(comment, 280, "退回原因");
        var tasks = approve ? CascadeDependentTasks(ApplyScheduleChanges(current.Tasks, request.Tasks)) : current.Tasks;
        ValidatePlanTasks(tasks);
        if (approve && tasks.Any(task => current.Tasks.Any(old => old.Id == task.Id && old.Status == ProjectPlanTaskStatus.Completed
            && (task.PlannedStart != old.PlannedStart || task.PlannedFinish != old.PlannedFinish || task.Assignee != old.Assignee))))
            throw new PdmRuleException("旧版申请包含已完成任务的排期变更，请先退回该申请，再重新提交变更权限申请。");
        var now = timeProvider.GetUtcNow();
        var decided = request with { Status = approve ? ProjectPlanApprovalStatus.Approved : ProjectPlanApprovalStatus.Rejected,
            DecidedBy = actor, DecidedAt = now, Comment = reason };
        var source = current with { ChangeRequest = decided, ChangeDraftSource = null };
        var next = current with { Tasks = tasks, PlannedStart = tasks.Min(task => task.PlannedStart), PlannedFinish = tasks.Max(task => task.PlannedFinish),
            ForecastFinish = ForecastFinish(tasks), CurrentStage = EvaluateStage(tasks, current.ManualStage, current.Stages),
            ChangeDraftSource = approve ? source : null, ChangeRequest = decided, UpdatedBy = actor, UpdatedAt = now };
        var saved = await plans.SavePlanAsync(next, current.RowVersion,
            approve ? NewVersion(source, $"批准变更权限并保留原计划：{request.Reason}", actor, now) : null, cancellationToken);
        await repository.CreateUserNotificationsAsync([new UserNotification(Guid.NewGuid(), request.SubmittedBy, "project-plan-approval",
            approve ? "计划变更权限已批准" : "计划变更权限已退回", approve ? $"{project.Code} · {reason}；请进入变更草稿编辑，完成前原计划继续生效。" : $"{project.Code} · {reason}", project.Id, null,
            $"project-plan-change-decision:{request.Id:N}", now, null)], cancellationToken);
        await AuditAsync(actor, approve ? "project-plan.change.approve" : "project-plan.change.reject", nameof(ProjectPlan), saved.Id, reason, cancellationToken);
        return FilterSyncResults(saved);
    }

    public async Task<ProjectPlan> CompleteChangeAsync(Guid projectId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var project = await RequireManageAsync(projectId, actor, ProjectPlanPermissions.ChangeComplete, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        if (current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划数据已更新，请刷新后重新确认。");
        var source = current.ChangeDraftSource ?? throw new PdmRuleException("当前没有可完成的变更草稿。");
        var request = current.ChangeRequest ?? throw new PdmRuleException("变更申请记录不存在。");
        if (!string.Equals(actor, request.SubmittedBy, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("仅变更申请人可以完成本次变更。");
        var sourceById = source.Tasks.ToDictionary(task => task.Id);
        var tasks = current.Tasks.Select(task => sourceById.TryGetValue(task.Id, out var active) ? task with
        {
            ActualStart = active.ActualStart, ActualFinish = active.ActualFinish,
            CompletionPercent = active.CompletionPercent, Status = active.Status
        } : task).ToArray();
        ValidatePlanTasks(tasks);
        var now = timeProvider.GetUtcNow();
        var nextBaseline = current.BaselineVersion + 1;
        tasks = tasks.Select(task => task with { BaselineStart = task.PlannedStart, BaselineFinish = task.PlannedFinish }).ToArray();
        var activated = current with
        {
            Tasks = tasks, PlannedStart = tasks.Min(task => task.PlannedStart), PlannedFinish = tasks.Max(task => task.PlannedFinish),
            ForecastFinish = ForecastFinish(tasks), CurrentStage = EvaluateStage(tasks, current.ManualStage, current.Stages),
            BaselineVersion = nextBaseline,
            ChangeDraftSource = null, FollowsParentPlan = false,
            ChangeRequest = request with { Comment = $"变更已完成并生效，形成基线V{nextBaseline}" }, UpdatedBy = actor, UpdatedAt = now
        };
        var saved = await SaveWithChildrenAsync(project, activated, expectedRowVersion,
            NewVersion(source, $"变更计划生效并形成基线V{nextBaseline}：{request.Reason}", actor, now), actor, role, cancellationToken);
        var notifications = new List<UserNotification>
        {
            new(Guid.NewGuid(), request.ApprovalAssignee, "project-plan-approval", "计划变更已完成并生效",
                $"{project.Code} · 基线V{nextBaseline} · {request.Reason}", project.Id, null,
                $"project-plan-change-complete:{request.Id:N}", now, null)
        };
        // 变更生效后自动通知各阶段负责人（阶段内任务负责人去重），让他们知道排期与责任人已调整。
        notifications.AddRange(BuildStageOwnerChangeNotifications(project, saved, request, nextBaseline, now));
        await repository.CreateUserNotificationsAsync(notifications, cancellationToken);
        await AuditAsync(actor, "project-plan.change.complete", nameof(ProjectPlan), saved.Id, $"基线V{nextBaseline}；{request.Reason}", cancellationToken);
        await ProjectActivityFeed.EmitAsync(repository, project, "Plan", "项目计划变更已生效",
            $"计划完成日期：{source.PlannedFinish:yyyy/MM/dd} → {saved.PlannedFinish:yyyy/MM/dd} · 基线V{nextBaseline} · {request.Reason}",
            actor, request.Id.ToString("N"), now, cancellationToken,
            extraRecipients: source.Tasks.Concat(saved.Tasks).Select(task => task.Assignee ?? ""));
        return saved;
    }

    private static IEnumerable<UserNotification> BuildStageOwnerChangeNotifications(Project project, ProjectPlan plan,
        ProjectPlanChangeRequest request, int baselineVersion, DateTimeOffset now)
    {
        var stageNames = plan.Stages
            .GroupBy(stage => stage.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in plan.Tasks.Where(task => !string.IsNullOrWhiteSpace(task.Assignee))
            .GroupBy(task => task.Stage, StringComparer.OrdinalIgnoreCase))
        {
            var stageName = stageNames.TryGetValue(stage.Key, out var name) ? name : stage.Key;
            foreach (var assignee in stage.Select(task => task.Assignee!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!seen.Add($"{stage.Key}:{assignee}")) continue;
                yield return new UserNotification(Guid.NewGuid(), assignee, "project-plan", $"{stageName}阶段计划已变更",
                    $"{project.Code} · 变更原因：{request.Reason}；计划变更已生效并形成基线V{baselineVersion}，请核对该阶段任务的排期与责任人。",
                    plan.ProjectId, null, $"project-plan-change-stage:{request.Id:N}:{stage.Key}:{assignee.ToLowerInvariant()}", now, null);
            }
        }
    }

    public async Task<ProjectPlan> AbandonChangeAsync(Guid projectId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var project = await RequireManageAsync(projectId, actor, ProjectPlanPermissions.ChangeAbandon, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        if (current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划数据已更新，请刷新后重新确认。");
        var source = current.ChangeDraftSource ?? throw new PdmRuleException("当前没有可放弃的变更草稿。");
        var request = current.ChangeRequest ?? throw new PdmRuleException("变更申请记录不存在。");
        if (!string.Equals(actor, request.SubmittedBy, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("仅变更申请人可以放弃本次变更。");
        var now = timeProvider.GetUtcNow();
        var restored = source with { ChangeDraftSource = null, HolidayOverrides = current.HolidayOverrides,
            ChangeRequest = request with { Comment = "申请人已放弃本次变更" }, UpdatedBy = actor, UpdatedAt = now };
        var saved = await plans.SavePlanAsync(restored, expectedRowVersion, null, cancellationToken);
        await AuditAsync(actor, "project-plan.change.abandon", nameof(ProjectPlan), saved.Id, $"{project.Code}；{request.Reason}", cancellationToken);
        return FilterSyncResults(saved);
    }

    public async Task<ProjectPlan> SubmitApprovalAsync(Guid projectId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, cancellationToken, ProjectPlanPermissions.Submit);
        var project = access.Resource.Project;
        await work.RequireRunningAsync(projectId, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        if (current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划已被修改，请刷新后重新提交。");
        if (current.ApprovalStatus is ProjectPlanApprovalStatus.Approved or ProjectPlanApprovalStatus.Pending) throw new PdmRuleException("仅草稿或已退回的首版计划可以提交审批。");
        ValidatePlanTasks(current.Tasks);
        var assignee = ResolveApprovalAssignee(access.Resource);
        if (!CanWrite(await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, assignee, cancellationToken), ProjectCenterPermissions.Write))
            throw new PdmRuleException("执行事业部主负责人缺少该项目的计划查看或项目写入权限，请先核对授权。");
        var now = timeProvider.GetUtcNow();
        var saved = await plans.SavePlanAsync(current with
        {
            ApprovalStatus = ProjectPlanApprovalStatus.Pending, ApprovalAssignee = assignee,
            SubmittedBy = actor, SubmittedAt = now, ApprovalComment = null, UpdatedBy = actor, UpdatedAt = now
        }, expectedRowVersion, null, cancellationToken);
        await repository.CreateUserNotificationsAsync([new UserNotification(Guid.NewGuid(), assignee, "project-plan-approval", "首版项目计划待审批",
            $"{project.Code} · {project.Name}，请进入项目计划审阅并批准或退回。", project.Id, null, $"project-plan-approval:{saved.Id:N}:{saved.RowVersion}", now, null)], cancellationToken);
        await AuditAsync(actor, "project-plan.approval.submit", nameof(ProjectPlan), saved.Id, $"{project.Code}；审批人{assignee}", cancellationToken);
        return FilterSyncResults(saved);
    }

    public async Task<ProjectPlan> DecideApprovalAsync(Guid projectId, long expectedRowVersion, bool approve, string? comment, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, cancellationToken, ProjectCenterPermissions.Write);
        var project = access.Resource.Project;
        await work.RequireRunningAsync(projectId, cancellationToken);
        var current = await plans.FindPlanAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目计划不存在。");
        if (current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划已被修改，请刷新后重新审阅。");
        if (current.ApprovalStatus == ProjectPlanApprovalStatus.Approved && current.ChangeRequest?.Status == ProjectPlanApprovalStatus.Pending)
            return await DecideChangeAsync(project, current, approve, comment, actor, role, cancellationToken);
        if (current.ApprovalStatus != ProjectPlanApprovalStatus.Pending) throw new PdmRuleException("当前计划不在待审批状态。");
        var assignee = ResolveApprovalAssignee(access.Resource);
        if (!string.Equals(actor, assignee, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(actor, current.ApprovalAssignee, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("仅当前项目执行事业部的主负责人可以审批首版计划。负责人变更后请修改草稿并重新提交。");
        var reason = approve ? Optional(comment, 280) ?? "批准首版计划" : Required(comment, 280, "退回原因");
        var now = timeProvider.GetUtcNow();
        var saved = await plans.SavePlanAsync(current with
        {
            ApprovalStatus = approve ? ProjectPlanApprovalStatus.Approved : ProjectPlanApprovalStatus.Rejected,
            ApprovedBy = approve ? actor : null, ApprovedAt = approve ? now : null, ApprovalComment = reason,
            BaselineVersion = approve ? 1 : current.BaselineVersion,
            Tasks = approve ? current.Tasks.Select(item => item with { BaselineStart = item.PlannedStart, BaselineFinish = item.PlannedFinish }).ToArray() : current.Tasks,
            UpdatedBy = actor, UpdatedAt = now
        }, expectedRowVersion, NewVersion(current, approve ? "批准首版计划并冻结基线V1" : $"退回首版计划：{reason}", actor, now), cancellationToken);
        await repository.CreateUserNotificationsAsync([new UserNotification(Guid.NewGuid(), current.SubmittedBy!, "project-plan-approval",
            approve ? "首版项目计划已生效" : "首版项目计划已退回", $"{project.Code} · {reason}", project.Id, null,
            $"project-plan-decision:{saved.Id:N}:{saved.RowVersion}", now, null)], cancellationToken);
        await AuditAsync(actor, approve ? "project-plan.approval.approve" : "project-plan.approval.reject", nameof(ProjectPlan), saved.Id, $"{project.Code}；{reason}", cancellationToken);
        if (approve)
        {
            try
            {
                await SyncReleasedBomProgressAsync(projectId, cancellationToken);
                return (await plans.FindPlanAsync(projectId, cancellationToken))!;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                await AuditAsync(actor, "project-plan.bom-release-failed", nameof(ProjectPlan), saved.Id, $"计划已生效，BOM进度待后台重试：{exception.Message}", cancellationToken);
            }
        }
        return FilterSyncResults(saved);
    }

    private static string ResolveApprovalAssignee(AuthorizationPolicy.Context context)
    {
        var (root, directory) = (context.Root, context.Directory);
        var unit = directory.Units.FirstOrDefault(item => item.Id == root.ExecutionUnitId && item.IsActive
            && item.OrganizationId == root.OrganizationId && item.Kind == OrganizationUnitKind.BusinessDivision);
        var assignee = unit is null ? null : directory.Managers.FirstOrDefault(item => item.UnitId == unit.Id)?.PrimaryManager;
        if (string.IsNullOrWhiteSpace(assignee) || !directory.Organizations.Any(item => item.Id == root.OrganizationId && item.IsActive)
            || !directory.Users.Any(item => item.IsActive && item.CompanyId == root.OrganizationId && string.Equals(item.Username, assignee, StringComparison.OrdinalIgnoreCase)))
            throw new PdmRuleException("请先配置主项目执行事业部及其启用的主负责人（事业部总经理），再提交计划审批。");
        return assignee;
    }

    private static void RequireEffective(ProjectPlan plan)
    {
        if (plan.ApprovalStatus != ProjectPlanApprovalStatus.Approved) throw new PdmRuleException("首版计划须经事业部总经理批准生效后才能执行或设置基线。");
    }

    private async Task<IReadOnlyList<ProjectPlanTemplate>> EnsureDefaultTemplateAsync(bool includeInactive, string actor, CancellationToken cancellationToken)
    {
        var templates = await plans.ListTemplatesAsync(includeInactive, cancellationToken);
        if (templates.Count > 0) return templates;
        await plans.SaveTemplateAsync(DefaultTemplate(actor, timeProvider.GetUtcNow()), null, cancellationToken);
        return await plans.ListTemplatesAsync(includeInactive, cancellationToken);
    }

    private async Task<ProjectPlanTemplate> EffectiveTemplateAsync(ProjectPlanTemplate template, CancellationToken cancellationToken)
    {
        if (template.Scope != ProjectPlanTemplateScope.Personal || template.BaseSystemTemplateId is not Guid baseId) return template;
        var system = await plans.FindTemplateAsync(baseId, cancellationToken)
            ?? throw new PdmRuleException($"个人模板“{template.Name}”关联的系统模板已不存在。");
        system = NormalizeLegacyWorkflowTasks(system);
        if (system.Scope != ProjectPlanTemplateScope.System) throw new PdmRuleException("个人模板关联的基础模板不是系统模板。");
        var tasks = template.Tasks.ToList();
        var stages = template.Stages.ToList();
        foreach (var required in system.Tasks.Where(IsWorkflowTask))
        {
            var existingIndex = tasks.FindIndex(item => string.Equals(item.WorkflowKey, required.WorkflowKey, StringComparison.OrdinalIgnoreCase));
            if (!stages.Any(stage => stage.Code == required.Stage))
            {
                var stage = system.Stages.First(item => item.Code == required.Stage);
                stages.Add(stage);
            }
            if (existingIndex >= 0)
            {
                var existing = tasks[existingIndex];
                tasks[existingIndex] = existing with
                {
                    Name = required.Name, Stage = required.Stage, IsRequired = true,
                    WorkflowKey = required.WorkflowKey
                };
            }
            else
            {
                var nextOrder = (tasks.Count == 0 ? 0 : tasks.Max(item => item.SortOrder)) + 10;
                tasks.Add(required with { SortOrder = nextOrder, PredecessorSortOrders = [] });
            }
        }
        return template with { Tasks = tasks.OrderBy(item => item.SortOrder).ToArray(), Stages = stages };
    }

    private static ProjectPlanTemplate NormalizeLegacyWorkflowTasks(ProjectPlanTemplate template) => template with
    {
        Tasks = template.Tasks.Select(NormalizeLegacyWorkflowTask).ToArray()
    };

    private static ProjectPlanTemplateTask NormalizeLegacyWorkflowTask(ProjectPlanTemplateTask task) =>
        string.IsNullOrWhiteSpace(task.WorkflowKey) && LegacyWorkflowKey(task.Name) is { } workflowKey
            ? task with { WorkflowKey = workflowKey, IsRequired = true }
            : task;

    private static ProjectPlanTask NormalizeLegacyWorkflowTask(ProjectPlanTask task) =>
        string.IsNullOrWhiteSpace(task.WorkflowKey) && LegacyWorkflowKey(task.Name) is { } workflowKey
            ? task with { WorkflowKey = workflowKey, IsRequired = true }
            : task;

    private static string? LegacyWorkflowKey(string name) => name.Trim() switch
    {
        "项目启动" or "项目启动会" => ProjectPlanWorkflowTask.ProjectStart,
        "机械设计" or "机械设计与内部评审" => ProjectPlanWorkflowTask.MechanicalDesign,
        "图纸审核" => ProjectPlanWorkflowTask.DrawingReview,
        "标准件BOM" => ProjectPlanWorkflowTask.StandardBom,
        "非标件BOM" or "非标件BOM+图纸" => ProjectPlanWorkflowTask.NonStandardBom,
        "电气BOM" or "电气件BOM" => ProjectPlanWorkflowTask.ElectricalBom,
        "电气图纸发布" => ProjectPlanWorkflowTask.ElectricalDrawing,
        "验证计划" => ProjectPlanWorkflowTask.ValidationPlan,
        _ => null
    };

    private static bool IsWorkflowTask(ProjectPlanTemplateTask task) => !string.IsNullOrWhiteSpace(task.WorkflowKey);
    private static bool IsWorkflowTask(ProjectPlanTask task) => !string.IsNullOrWhiteSpace(task.WorkflowKey) || LegacyWorkflowKey(task.Name) is not null;

    private static ProjectPlanTemplate DefaultTemplate(string actor, DateTimeOffset now)
    {
        ProjectPlanTemplateTask Task(int order, string name, string stage, decimal ratio, int[] predecessors, string role, decimal weight, bool milestone = false) =>
            new(Guid.NewGuid(), name, stage, ratio, predecessors, role, weight, milestone, true, order);
        return new ProjectPlanTemplate(Guid.NewGuid(), "专业设备交付标准模板", null, true,
        [
            Task(10, "项目启动会", ProjectPlanStage.Design, 0, [], "ProjectManager", 2) with { FixedDurationDays = 1, WorkflowKey = ProjectPlanWorkflowTask.ProjectStart },
            Task(20, "机械设计与内部评审", ProjectPlanStage.Design, .6m, [], "DesignLead", 15) with { WorkflowKey = ProjectPlanWorkflowTask.MechanicalDesign },
            Task(30, "电气设计与图纸", ProjectPlanStage.Design, .6m, [], "Designer", 10),
            Task(40, "BOM与长交期物料下发", ProjectPlanStage.Design, .2m, [20, 30], "DesignLead", 8),
            Task(50, "标准件采购", ProjectPlanStage.MaterialPreparation, 1, [], "ProjectManager", 14),
            Task(60, "加工件采购", ProjectPlanStage.MaterialPreparation, 1, [], "ProjectManager", 14),
            Task(70, "设备装配", ProjectPlanStage.Assembly, 1, [], "ProjectManager", 12),
            Task(80, "厂内调试", ProjectPlanStage.Commissioning, 1, [], "ProjectManager", 10),
            Task(90, "验收发货", ProjectPlanStage.FinalAcceptance, 1, [], "ProjectManager", 2),
            Task(100, "客户端调试", ProjectPlanStage.ClientCommissioning, 1, [], "ProjectManager", 6),
            Task(110, "验收推进与终验收", ProjectPlanStage.AcceptanceProgress, 1, [], "ProjectManager", 7)
        ], actor, now, actor, now, 0) { Stages = [
            new(ProjectPlanStage.Design, "设计") { ParticipatesInDelivery = true, DurationRatio = .3m, ProgressRatio = .3m },
            new(ProjectPlanStage.MaterialPreparation, "备料") { ParticipatesInDelivery = true, DurationRatio = .3m, ProgressRatio = .2m },
            new(ProjectPlanStage.Assembly, "装配") { ParticipatesInDelivery = true, DurationRatio = .2m, ProgressRatio = .25m },
            new(ProjectPlanStage.Commissioning, "调试") { ParticipatesInDelivery = true, DurationRatio = .1m, ProgressRatio = .15m },
            new(ProjectPlanStage.FinalAcceptance, "验收发货") { ParticipatesInDelivery = true, DurationRatio = .1m, ProgressRatio = .1m },
            new(ProjectPlanStage.ClientCommissioning, "客户端调试") { ParticipatesInDelivery = false, IndependentDurationDays = 15 },
            new(ProjectPlanStage.AcceptanceProgress, "验收推进") { ParticipatesInDelivery = false, IndependentDurationDays = 15 }
        ] };
    }

    private static ProjectPlanTemplate SelectStagesToGenerate(ProjectPlanTemplate template, IReadOnlyList<string>? deferredStages)
    {
        var deferred = (deferredStages ?? []).ToHashSet();
        if (deferred.Count != (deferredStages?.Count ?? 0) || deferred.Any(code => !template.Stages.Any(stage => stage.Code == code && stage.ParticipatesInDelivery == false)))
            throw new PdmRuleException("暂不建立仅适用于交付后阶段，且不能重复或包含未知阶段。");
        var skipped = false;
        foreach (var stage in template.Stages.Where(stage => stage.ParticipatesInDelivery == false))
        {
            if (deferred.Contains(stage.Code)) skipped = true;
            else if (skipped) throw new PdmRuleException("交付后阶段连续推进，前一阶段暂不建立时，后续阶段也须暂不建立。");
        }
        var tasks = template.Tasks.Where(task => !deferred.Contains(task.Stage)).ToArray();
        var includedOrders = tasks.Select(task => task.SortOrder).ToHashSet();
        if (tasks.Any(task => task.PredecessorSortOrders.Any(order => !includedOrders.Contains(order))))
            throw new PdmRuleException("保留任务依赖暂不建立阶段中的任务，请先调整模板前置关系，不能忽略依赖。");
        return template with { Stages = template.Stages.Where(stage => !deferred.Contains(stage.Code)).ToArray(), Tasks = tasks };
    }

    private static IReadOnlyList<ProjectPlanStageSchedule> AllocateStageSchedules(IReadOnlyList<ProjectPlanStageDefinition> stages, DateOnly start, int totalDays, IReadOnlyList<ProjectPlanStageSchedule>? independentStages)
    {
        var overrides = independentStages ?? [];
        if (overrides.GroupBy(item => item.Stage).Any(group => group.Count() > 1)
            || overrides.Any(item => !stages.Any(stage => stage.Code == item.Stage && stage.ParticipatesInDelivery == false) || item.DurationDays is < 1 or > 3650))
            throw new PdmRuleException("交付后阶段排期无效，请检查阶段、工期及重复配置（暂不建立阶段不能同时提交排期）。");
        var windows = new Dictionary<string, (DateOnly Start, int Days)>();
        decimal cumulative = 0;
        var allocated = 0;
        var nextPostDeliveryStart = start.AddDays(totalDays);
        var firstPostDeliveryStage = true;
        foreach (var stage in stages)
        {
            if (stage.ParticipatesInDelivery == true)
            {
                cumulative += stage.DurationRatio;
                var boundary = (int)Math.Round(totalDays * cumulative, MidpointRounding.AwayFromZero);
                var days = boundary - allocated;
                if (days < 1) throw new PdmRuleException($"交付总工期过短，阶段“{stage.Name}”不足1天，请增加总工期或调整阶段比例。");
                windows[stage.Code] = (start.AddDays(allocated), days);
                allocated = boundary;
            }
            else
            {
                var custom = overrides.FirstOrDefault(item => item.Stage == stage.Code);
                var stageStart = custom?.StartDate ?? nextPostDeliveryStart;
                if (firstPostDeliveryStage ? stageStart < nextPostDeliveryStart : stageStart != nextPostDeliveryStart)
                    throw new PdmRuleException(firstPostDeliveryStage ? "客户端调试等交付后阶段不能早于交付完成次日。" : $"阶段“{stage.Name}”须接在上一交付后阶段完成次日开始。");
                var days = custom?.DurationDays ?? stage.IndependentDurationDays;
                windows[stage.Code] = (stageStart, days);
                nextPostDeliveryStart = stageStart.AddDays(days);
                firstPostDeliveryStage = false;
            }
        }
        return windows.Select(item => new ProjectPlanStageSchedule(item.Key, item.Value.Start, item.Value.Days)).ToArray();
    }

    private static IReadOnlyList<ProjectPlanTask> Schedule(ProjectPlanTemplate template, DateOnly start, int totalDays, Project project, IReadOnlyList<ProjectPlanStageSchedule>? independentStages)
    {
        var windows = AllocateStageSchedules(template.Stages, start, totalDays, independentStages)
            .ToDictionary(item => item.Stage, item => (Start: item.StartDate, Days: item.DurationDays));
        var result = new List<ProjectPlanTask>();
        var scheduled = new Dictionary<int, ProjectPlanTask>();
        var sources = template.Tasks.ToDictionary(item => item.SortOrder);
        var visiting = new HashSet<int>();
        ProjectPlanTask ScheduleTask(ProjectPlanTemplateTask source)
        {
            if (scheduled.TryGetValue(source.SortOrder, out var existing)) return existing;
            if (!visiting.Add(source.SortOrder)) throw new PdmRuleException("模板任务存在循环前置依赖。");
            var predecessors = source.PredecessorSortOrders.Select(order => sources.TryGetValue(order, out var predecessor)
                ? ScheduleTask(predecessor) : throw new PdmRuleException($"模板任务“{source.Name}”的前置任务不存在。")).ToArray();
            var window = windows[source.Stage];
            var taskStart = window.Start.AddDays(source.StartOffsetDays);
            if (predecessors.Length > 0) taskStart = taskStart > predecessors.Max(item => item.PlannedFinish)
                ? taskStart : predecessors.Max(item => item.PlannedFinish).AddDays(1);
            var duration = source.IsMilestone ? 0 : source.FixedDurationDays ?? Math.Max(1, (int)Math.Floor(window.Days * source.DurationRatio));
            var finish = source.IsMilestone ? taskStart : taskStart.AddDays(duration - 1);
            if (finish > window.Start.AddDays(window.Days - 1)) throw new PdmRuleException($"任务“{source.Name}”超出所属阶段的分配工期，请调整阶段工期、任务固定天数/比例、开始偏移或前置关系（并行任务不必设置前置）。");
            var id = Guid.NewGuid();
            var task = new ProjectPlanTask(id, source.Name, source.Stage, ResolveAssignee(source.DefaultAssigneeRole, project), duration, taskStart, finish, null, null, null, null, 0,
                ProjectPlanTaskStatus.NotStarted, predecessors.Select(item => item.Id).ToArray(), source.Weight, source.IsMilestone, source.IsRequired, source.SortOrder)
            { TemplateTaskId = source.Id, WorkflowKey = source.WorkflowKey };
            scheduled.Add(source.SortOrder, task);
            visiting.Remove(source.SortOrder);
            return task;
        }
        foreach (var source in template.Tasks.OrderBy(item => item.SortOrder)) result.Add(ScheduleTask(source));
        return result;
    }

    private static string? ResolveAssignee(string? role, Project project) => role switch
    {
        "DesignLead" => project.DesignLead ?? project.DesignLeads.FirstOrDefault() ?? project.Designers.FirstOrDefault() ?? project.PrimaryProjectManager,
        "Designer" => project.Designers.FirstOrDefault() ?? project.DesignLead ?? project.PrimaryProjectManager,
        "ProjectManager" or null or "" => project.PrimaryProjectManager ?? project.CollaborativeProjectManagers.FirstOrDefault() ?? project.Owner,
        "CollaborativeProjectManager" => project.CollaborativeProjectManagers.FirstOrDefault(),
        _ when role.StartsWith("Custom:", StringComparison.Ordinal) => project.CustomPositionMembers.GetValueOrDefault(role[7..], []).FirstOrDefault(),
        _ => project.PhaseOwners.GetValueOrDefault(role)?.Split('、', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
    };

    private static string? ResolveAssigneeForStage(string stage, Project project) => stage == ProjectPlanStage.Design
        ? project.DesignLead ?? project.DesignLeads.FirstOrDefault() ?? project.Designers.FirstOrDefault() ?? project.PrimaryProjectManager ?? project.Owner
        : project.PrimaryProjectManager ?? project.CollaborativeProjectManagers.FirstOrDefault() ?? project.Owner;

    private static IReadOnlyList<ProjectPlanTask> NormalizeTasks(IReadOnlyList<ProjectPlanTask> tasks) => tasks.OrderBy(item => item.SortOrder).Select(item => item with
    {
        Name = Required(item.Name, 160, "任务名称"),
        DurationDays = item.IsMilestone ? 0 : item.PlannedFinish.DayNumber - item.PlannedStart.DayNumber + 1,
        CompletionPercent = Math.Clamp(item.CompletionPercent, 0, 100),
        Status = item.CompletionPercent switch { 0 => ProjectPlanTaskStatus.NotStarted, 100 => ProjectPlanTaskStatus.Completed, _ => ProjectPlanTaskStatus.InProgress },
        Weight = Math.Round(item.Weight, 4)
    }).ToArray();

    private static void ValidateTemplateTasks(IReadOnlyList<ProjectPlanTemplateTask> tasks)
    {
        if (tasks.Count == 0) throw new PdmRuleException("计划模板至少需要一个任务。");
        if (tasks.Count > 200) throw new PdmRuleException("计划模板最多包含200个任务。");
        if (tasks.GroupBy(item => item.SortOrder).Any(group => group.Count() > 1)) throw new PdmRuleException("模板任务排序号不能重复。");
        if (tasks.Where(item => item.Id != Guid.Empty).GroupBy(item => item.Id).Any(group => group.Count() > 1)) throw new PdmRuleException("模板任务标识不能重复。");
        if (tasks.Where(IsWorkflowTask).GroupBy(item => item.WorkflowKey!, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new PdmRuleException("同一流程节点在一个模板中只能配置一次。");
        foreach (var task in tasks)
        {
            if (task.DurationRatio < 0 || task.DurationRatio > 1) throw new PdmRuleException("任务工期比例必须在0至1之间。");
            if (task.Weight < 0) throw new PdmRuleException("任务权重不能为负数。");
            if (task.StartOffsetDays is < 0 or > 3650) throw new PdmRuleException("任务开始偏移必须为0至3650天。");
            if (task.FixedDurationDays is < 1 or > 3650) throw new PdmRuleException("固定工期必须为1至3650天；里程碑按0天计算。");
            if (task.PredecessorSortOrders.Contains(task.SortOrder)) throw new PdmRuleException("任务不能将自身设为前置任务。");
            if (task.PredecessorSortOrders.Any(order => !tasks.Any(item => item.SortOrder == order))) throw new PdmRuleException("前置任务序号不存在。");
            if (task.WorkflowKey is not null && !ProjectPlanWorkflowTask.Supported.Contains(task.WorkflowKey)) throw new PdmRuleException("模板包含不支持的流程节点标识。");
        }
        var byOrder = tasks.ToDictionary(item => item.SortOrder);
        var visiting = new HashSet<int>();
        var visited = new HashSet<int>();
        void Visit(int order)
        {
            if (visited.Contains(order)) return;
            if (!visiting.Add(order)) throw new PdmRuleException("模板任务存在循环前置依赖。");
            foreach (var predecessor in byOrder[order].PredecessorSortOrders) Visit(predecessor);
            visiting.Remove(order);
            visited.Add(order);
        }
        foreach (var task in tasks) Visit(task.SortOrder);
    }

    private static void ValidatePlanTasks(IReadOnlyList<ProjectPlanTask> tasks)
    {
        if (tasks.Count == 0) throw new PdmRuleException("计划至少需要一个任务。");
        if (tasks.GroupBy(item => item.Id).Any(group => group.Count() > 1)) throw new PdmRuleException("计划任务标识不能重复。");
        var ids = tasks.Select(item => item.Id).ToHashSet();
        foreach (var task in tasks)
        {
            if (task.Weight < 0) throw new PdmRuleException("任务权重不能为负数。");
            if (task.PlannedFinish < task.PlannedStart) throw new PdmRuleException($"任务“{task.Name}”的计划完成日期不能早于开始日期。");
            if (task.PredecessorTaskIds.Any(id => !ids.Contains(id))) throw new PdmRuleException($"任务“{task.Name}”存在无效前置任务。");
        }
    }

    private static ProjectPlanTask[] RewireRemovedDependencies(IReadOnlyList<ProjectPlanTask> current, IReadOnlyList<ProjectPlanTask> submitted)
    {
        var retained = submitted.Select(item => item.Id).ToHashSet();
        var currentById = current.ToDictionary(item => item.Id);
        IReadOnlyList<Guid> Expand(Guid id, HashSet<Guid> visiting)
        {
            if (retained.Contains(id)) return [id];
            if (!currentById.TryGetValue(id, out var removed)) return [];
            if (!visiting.Add(id)) throw new PdmRuleException("计划任务存在循环前置依赖。");
            var result = removed.PredecessorTaskIds.SelectMany(predecessor => Expand(predecessor, visiting)).Distinct().ToArray();
            visiting.Remove(id);
            return result;
        }
        return submitted.Select(task => task with
        {
            PredecessorTaskIds = task.PredecessorTaskIds
                .SelectMany(id => Expand(id, []))
                .Where(id => id != task.Id)
                .Distinct()
                .ToArray()
        }).ToArray();
    }

    private static ProjectPlanTask[] CascadeDependentTasks(IReadOnlyList<ProjectPlanTask> tasks)
    {
        var byId = tasks.ToDictionary(task => task.Id);
        var resolved = new Dictionary<Guid, ProjectPlanTask>();
        var visiting = new HashSet<Guid>();
        ProjectPlanTask Resolve(ProjectPlanTask task)
        {
            if (resolved.TryGetValue(task.Id, out var existing)) return existing;
            if (!visiting.Add(task.Id)) throw new PdmRuleException("计划任务存在循环前置依赖。");
            var predecessors = task.PredecessorTaskIds.Select(id => Resolve(byId[id])).ToArray();
            var result = task;
            if (predecessors.Length > 0)
            {
                var earliestStart = predecessors.Max(item => item.PlannedFinish).AddDays(1);
                if (result.PlannedStart < earliestStart)
                {
                    var duration = result.IsMilestone ? 0 : result.PlannedFinish.DayNumber - result.PlannedStart.DayNumber + 1;
                    result = result with
                    {
                        PlannedStart = earliestStart,
                        PlannedFinish = result.IsMilestone ? earliestStart : earliestStart.AddDays(duration - 1),
                        DurationDays = duration
                    };
                }
            }
            visiting.Remove(task.Id);
            resolved.Add(task.Id, result);
            return result;
        }
        return tasks.Select(Resolve).ToArray();
    }

    private static string EvaluateStage(IReadOnlyList<ProjectPlanTask> tasks, string? manualStage, IReadOnlyList<ProjectPlanStageDefinition> stages)
    {
        if (manualStage is not null) return manualStage;
        foreach (var stage in stages)
        {
            if (tasks.Any(item => item.IsRequired && item.Stage == stage.Code && item.Status != ProjectPlanTaskStatus.Completed)) return stage.Code;
        }
        return stages.Last().Code;
    }

    private DateOnly ForecastFinish(IReadOnlyList<ProjectPlanTask> tasks)
    {
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().LocalDateTime);
        return tasks.Max(item => item.Status == ProjectPlanTaskStatus.Completed ? item.ActualFinish ?? item.PlannedFinish : item.PlannedFinish < today ? today.AddDays(item.PlannedFinish.DayNumber - item.PlannedStart.DayNumber) : item.PlannedFinish);
    }

    internal static int CompletionPercent(IReadOnlyList<ProjectPlanTask> tasks, IReadOnlyList<ProjectPlanStageDefinition> stages)
    {
        if (stages.All(stage => stage.ParticipatesInDelivery is not null))
        {
            var activeStages = stages.Where(stage => stage.ParticipatesInDelivery == true && tasks.Any(task => task.Stage == stage.Code)).ToArray();
            var activeRatio = activeStages.Sum(stage => stage.ProgressRatio);
            if (activeRatio <= 0) return 0;
            return (int)Math.Round(activeStages.Sum(stage =>
            {
                var children = tasks.Where(task => task.Stage == stage.Code).ToArray();
                var weight = children.Sum(task => task.Weight);
                return weight > 0 ? stage.ProgressRatio / activeRatio * children.Sum(task => task.Weight * task.CompletionPercent) / weight : 0;
            }), MidpointRounding.AwayFromZero);
        }
        var totalWeight = tasks.Sum(item => item.Weight > 0 ? item.Weight : 1);
        return totalWeight <= 0 ? 0 : (int)Math.Round(tasks.Sum(item => (item.Weight > 0 ? item.Weight : 1) * item.CompletionPercent) / totalWeight);
    }

    private static IReadOnlyList<ProjectPlanStageDefinition> ValidateStages(IReadOnlyList<ProjectPlanStageDefinition> stages, IEnumerable<string> taskStages)
    {
        if (stages.Count is < 1 or > 50) throw new PdmRuleException("请配置1至50个项目阶段。");
        var normalized = stages.Select(item => item with { Code = Required(item.Code, 40, "阶段标识"), Name = Required(item.Name, 60, "阶段名称") }).ToArray();
        if (normalized.Select(item => item.Code).Distinct().Count() != normalized.Length || normalized.Select(item => item.Name).Distinct().Count() != normalized.Length)
            throw new PdmRuleException("阶段名称或标识不能重复。");
        if (normalized.Any(item => item.Code is ProjectPlanStage.Paused or ProjectPlanStage.Cancelled or ProjectPlanStage.Terminated)) throw new PdmRuleException("暂停、取消、终止为保留的例外状态。");
        if (taskStages.Any(code => !normalized.Any(item => item.Code == code))) throw new PdmRuleException("任务引用了未配置的阶段，请先调整任务阶段再删除阶段。");
        return normalized;
    }

    private static void ValidateAllocation(IReadOnlyList<ProjectPlanStageDefinition> stages, IReadOnlyList<ProjectPlanTemplateTask> tasks)
    {
        if (stages.Any(stage => stage.ParticipatesInDelivery is null)) throw new PdmRuleException("请管理员在项目计划模板中补齐大阶段工期占比、进度占比及交付后排期配置。");
        var delivery = stages.Where(stage => stage.ParticipatesInDelivery == true).ToArray();
        if (delivery.Length == 0 || delivery.Sum(stage => stage.DurationRatio) != 1 || delivery.Sum(stage => stage.ProgressRatio) != 1)
            throw new PdmRuleException("交付阶段工期占比和进度占比必须分别合计100%。");
        foreach (var stage in stages)
        {
            if (stage.ParticipatesInDelivery == true && (stage.DurationRatio <= 0 || stage.DurationRatio > 1 || stage.ProgressRatio <= 0 || stage.ProgressRatio > 1))
                throw new PdmRuleException($"阶段“{stage.Name}”的工期占比和进度占比必须大于0且不超过100%。");
            if (stage.ParticipatesInDelivery == false && (stage.IndependentDurationDays is < 1 or > 3650 || stage.DurationRatio != 0 || stage.ProgressRatio != 0))
                throw new PdmRuleException($"交付后阶段“{stage.Name}”须设置1至3650天工期，且不占用交付工期和进度比例。");
            if (tasks.Where(task => task.Stage == stage.Code).Sum(task => task.Weight) <= 0)
                throw new PdmRuleException($"阶段“{stage.Name}”的子任务总权重必须大于0。");
        }
    }

    private static ProjectPlan EffectivePlan(ProjectPlan plan) => plan.ChangeDraftSource ?? plan;

    // 同步差异写在主计划及历史版本中，读取时按当前子项目授权过滤，原记录保留。
    private static ProjectPlan FilterSyncResults(ProjectPlan plan, IReadOnlySet<Guid>? visible = null)
    {
        var source = plan.ChangeDraftSource is null ? null : FilterSyncResults(plan.ChangeDraftSource, visible);
        var results = plan.ChildSyncResults;
        if (results.Count != 0 && (visible is null || results.Any(item => !visible.Contains(item.ProjectId))))
            results = visible is null ? [] : results.Where(item => visible.Contains(item.ProjectId)).ToArray();
        return ReferenceEquals(results, plan.ChildSyncResults) && ReferenceEquals(source, plan.ChangeDraftSource) && plan.PendingWorkNotice is null
            ? plan : plan with { ChildSyncResults = results, ChangeDraftSource = source, PendingWorkNotice = null };
    }

    private async Task<IReadOnlySet<Guid>?> VisibleSyncProjectsAsync(AuthorizationPolicy.ProjectGrantSnapshot access,
        IEnumerable<ProjectPlan> snapshots, string actor, CancellationToken ct)
    {
        if (access.Resource.Project.ParentProjectId is not null
            || !snapshots.Any(plan => plan.ChildSyncResults.Count != 0 || plan.ChangeDraftSource?.ChildSyncResults.Count > 0))
            return null;
        var rootId = access.Resource.Project.Id;
        var family = await repository.ListProjectFamilyHeadersAsync(rootId, ct);
        var ids = family.Where(item => item.ParentProjectId == rootId).Select(item => item.Id).ToArray();
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, ids, family, actor, ct, access.Resource.Directory);
        return ids.Where(id => CanRead(grants.GetValueOrDefault(id))).ToHashSet();
    }

    private static ProjectPlan VisiblePlan(ProjectPlan plan, string actor)
    {
        if (plan.ChangeDraftSource is null || string.Equals(plan.ChangeRequest?.SubmittedBy, actor, StringComparison.OrdinalIgnoreCase)) return plan;
        return plan.ChangeDraftSource with
        {
            RowVersion = plan.RowVersion, ChangeRequest = plan.ChangeRequest, ChangeDraftSource = null,
            HolidayOverrides = plan.HolidayOverrides,
            UpdatedBy = plan.UpdatedBy, UpdatedAt = plan.UpdatedAt
        };
    }

    private static ProjectPlanVersion NewVersion(ProjectPlan snapshot, string reason, string actor, DateTimeOffset now) =>
        new(Guid.NewGuid(), snapshot.Id, 0, reason, snapshot with { ChangeDraftSource = null }, actor, now);

    private static ProjectPlan? WithTaskBounds(ProjectPlan? plan)
        => plan is null || plan.Tasks.Count == 0 ? plan : plan with
        {
            PlannedStart = plan.Tasks.Min(task => task.PlannedStart),
            PlannedFinish = plan.Tasks.Max(task => task.PlannedFinish)
        };

    private static bool CanRead(AuthorizationPolicy.ProjectGrantSnapshot? access) =>
        access is not null && access.Allows(PermissionCodes.ProjectView)
            && access.Allows(ProjectCenterPermissions.Tab("project-plan")) && access.Allows(ProjectPlanPermissions.View);

    private static bool CanWrite(AuthorizationPolicy.ProjectGrantSnapshot? access, string operation) =>
        CanRead(access) && access!.Allows(ProjectCenterPermissions.Write) && access.Allows(operation);

    private async Task<AuthorizationPolicy.ProjectGrantSnapshot> RequirePlanAccessAsync(Guid projectId, string actor,
        CancellationToken cancellationToken, string? operation = null)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, cancellationToken);
        if (access is null || !CanRead(access)) throw new UnauthorizedAccessException("无权查看该项目计划。");
        if (operation is not null && !CanWrite(access, operation))
            throw new UnauthorizedAccessException("当前账号没有该项目的相应计划操作权限，请核对项目分工与授权。");
        return access;
    }

    private async Task<Project> RequireManageAsync(Guid projectId, string actor, string operation, CancellationToken cancellationToken)
    {
        var access = await RequirePlanAccessAsync(projectId, actor, cancellationToken, operation);
        if (operation != ProjectPlanPermissions.Stage) await work.RequireRunningAsync(projectId, cancellationToken);
        return access.Resource.Project;
    }

    private Task<bool> CanManageTemplatesAsync(string actor, UserRole role, CancellationToken ct) =>
        repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectPlanTemplateManage, ct);

    private static string Required(string? value, int maxLength, string field)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length == 0 || normalized.Length > maxLength) throw new PdmRuleException($"{field}必须为1至{maxLength}个字符。");
        return normalized;
    }

    private static string? Optional(string? value, int maxLength)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized)) return null;
        if (normalized.Length > maxLength) throw new PdmRuleException($"内容不能超过{maxLength}个字符。");
        return normalized;
    }

    private Task AuditAsync(string actor, string action, string entityType, Guid id, string details, CancellationToken cancellationToken, Guid? projectScopeId = null) =>
        repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, action, entityType, id.ToString(), details)
        { ProjectScopeId = projectScopeId }, cancellationToken);
}

internal static class ProjectPlanningEnumerableExtensions
{
    public static DateOnly? MinOrDefault<T>(this IEnumerable<T> source, Func<T, DateOnly?> selector)
    {
        var values = source.Select(selector).Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        return values.Length == 0 ? null : values.Min();
    }

    public static DateOnly? MaxOrDefault<T>(this IEnumerable<T> source, Func<T, DateOnly?> selector)
    {
        var values = source.Select(selector).Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        return values.Length == 0 ? null : values.Max();
    }
}
