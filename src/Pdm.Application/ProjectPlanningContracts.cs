using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SaveProjectPlanTemplateCommand(
    string Name,
    string? ProjectTypeCode,
    bool IsActive,
    IReadOnlyList<ProjectPlanTemplateTask> Tasks,
    long? ExpectedRowVersion,
    IReadOnlyList<ProjectPlanStageDefinition>? Stages = null,
    ProjectPlanTemplateScope Scope = ProjectPlanTemplateScope.System,
    Guid? BaseSystemTemplateId = null,
    Guid? ProjectId = null);

public sealed record GenerateProjectPlanCommand(
    Guid TemplateId,
    DateOnly StartDate,
    int TotalDurationDays,
    bool ReplaceExisting,
    string? ChangeReason,
    IReadOnlyList<ProjectPlanStageSchedule>? IndependentStages = null,
    IReadOnlyList<string>? DeferredStages = null);

public sealed record CreateAuxiliaryPlanCommand(string Name, string? Owner, string? Notes, bool CopySchedule)
{
    public Guid? RootProjectId { get; init; }
    public Guid? TemplateId { get; init; }
    public DateOnly? StartDate { get; init; }
    public int? TotalDurationDays { get; init; }
}
public sealed record UpdateAuxiliaryPlanCommand(Guid ProjectId, string Name, string? Owner, string? Notes, long ExpectedRowVersion);

public sealed record SaveProjectPlanCommand(
    IReadOnlyList<ProjectPlanTask> Tasks,
    string ChangeReason,
    long ExpectedRowVersion,
    IReadOnlyList<ProjectPlanStageDefinition>? Stages = null,
    bool CreateMissingFollowers = false);

public sealed record UpdateProjectPlanTaskProgressCommand(
    int CompletionPercent,
    DateOnly? ActualStart,
    DateOnly? ActualFinish,
    long ExpectedRowVersion);

public sealed record SubmitProjectPlanChangeCommand(IReadOnlyList<ProjectPlanScheduleChange> Tasks, string Reason, long ExpectedRowVersion);

public sealed record CompleteProjectPlanChangeCommand(long ExpectedRowVersion);

public sealed record SetProjectPlanStageCommand(
    string? Stage,
    string Reason,
    long ExpectedRowVersion);

public sealed record ProjectWorkImpactItem(Guid Id, string Code, string Name, string? CurrentStop, int PlanTasks, int OplTasks, int ApprovalTasks, int RecordTasks);
public sealed record ProjectWorkImpact(IReadOnlyList<ProjectWorkImpactItem> Projects, int RestrictedProjectCount, long RowVersion);
public sealed record ProjectWorkControl(Guid ProjectId, string? Stage, string? Reason, string UpdatedBy, DateTimeOffset UpdatedAt,
    long RowVersion, ProjectWorkNotice? PendingNotice = null, bool ClosePendingWork = false);
public sealed record ProjectWorkControlView(string? Stage, string? EffectiveStage, string? Reason, ProjectWorkImpact Impact,
    string? Notice = null);

public sealed record ReuseProjectPlanCommand(
    Guid SourceProjectId,
    IReadOnlyList<Guid> TargetProjectIds,
    bool ReplaceExisting,
    string ChangeReason);

public sealed record ChildPlanDateEdit(Guid ProjectId, long ExpectedRowVersion, DateOnly? StartDate,
    IReadOnlyList<ChildPlanTaskDateEdit>? Tasks = null);
public sealed record ChildPlanTaskDateEdit(Guid TaskId, DateOnly PlannedStart, DateOnly PlannedFinish);
public sealed record BatchEditChildPlanDatesCommand(long ExpectedRootRowVersion, IReadOnlyList<ChildPlanDateEdit> Projects);
public sealed record ChildPlanDatePreview(Guid ProjectId, string ProjectCode,
    DateOnly OriginalStart, DateOnly OriginalFinish, DateOnly PlannedStart, DateOnly PlannedFinish,
    IReadOnlyList<ChildPlanTaskDateDifference> Tasks);
public sealed record ChildPlanTaskDateDifference(Guid TaskId, string Name,
    DateOnly OriginalStart, DateOnly OriginalFinish, DateOnly PlannedStart, DateOnly PlannedFinish);
public sealed record ProjectPlanWrite(ProjectPlan Plan, long? ExpectedRowVersion, ProjectPlanVersion? Version,
    string? ProjectCode = null, IReadOnlyList<UserNotification>? Notifications = null);
public sealed record ProjectPlanReadGuard(Guid ProjectId, Guid PlanId, long RowVersion);

public static class ProjectPlanBaseline
{
    public static ProjectPlan RestorePendingDraft(ProjectPlan plan)
    {
        if (plan.IsDeleted) return plan;
        if (plan.ApprovalStatus == ProjectPlanApprovalStatus.Pending)
            return plan with { ApprovalStatus = ProjectPlanApprovalStatus.Draft };
        if (plan is not { ApprovalStatus: ProjectPlanApprovalStatus.Approved, ChangeDraftSource: null,
            ChangeRequest: { Status: ProjectPlanApprovalStatus.Pending } request }) return plan;

        return plan with
        {
            ChangeDraftSource = plan,
            ChangeRequest = request with
            {
                Status = ProjectPlanApprovalStatus.Approved,
                Comment = "原待审批申请已转为变更草稿，请核对申请明细并保存排期后提交基线。"
            }
        };
    }
}

// 只缓存随计划版本变化的未完成任务。日期、人员、项目状态及访问范围由每次请求实时判断。
public sealed record PlanTodoSource(Guid ProjectId, DateTimeOffset UpdatedAt, IReadOnlyList<ProjectPlanTask> Tasks)
{
    public IReadOnlyList<ProjectPlanStageDefinition> Stages { get; init; } = ProjectPlanStage.Defaults;
    public Guid? AuxiliaryId { get; init; }
    public string? AuxiliaryName { get; init; }
    public static PlanTodoSource From(ProjectPlan plan)
    {
        var effective = plan.ChangeDraftSource ?? plan;
        return new(plan.ProjectId, effective.UpdatedAt,
            !plan.IsDeleted && !effective.IsDeleted && plan.ApprovalStatus == ProjectPlanApprovalStatus.Approved
                && effective.ApprovalStatus == ProjectPlanApprovalStatus.Approved
                ? effective.Tasks.Where(t => t.Status != ProjectPlanTaskStatus.Completed).ToArray() : []) {
                    Stages = effective.Stages, AuxiliaryId = plan.Auxiliary is null ? null : plan.Id,
                    AuxiliaryName = effective.Auxiliary?.Name
                };
    }
}

public interface IProjectPlanningRepository
{
    Task<IReadOnlyList<ProjectPlanTemplate>> ListTemplatesAsync(bool includeInactive, CancellationToken cancellationToken);
    Task<ProjectPlanTemplate?> FindTemplateAsync(Guid templateId, CancellationToken cancellationToken);
    Task<ProjectPlanTemplate> SaveTemplateAsync(ProjectPlanTemplate template, long? expectedRowVersion, CancellationToken cancellationToken);
    Task<ProjectPlan?> FindPlanAsync(Guid projectId, CancellationToken cancellationToken, bool includeDeleted = false);
    Task<IReadOnlyList<ProjectPlan>> ListPlansAsync(IReadOnlyCollection<Guid>? projectIds, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectPlan>> ListAuxiliaryPlansAsync(IReadOnlyCollection<Guid>? projectIds, CancellationToken ct);
    Task<ProjectPlan?> FindAuxiliaryPlanAsync(Guid projectId, Guid planId, CancellationToken ct);
    async Task<IReadOnlyList<PlanTodoSource>> ListPlanTodoSourcesAsync(CancellationToken ct) =>
        (await ListPlansAsync(null, ct)).Concat(await ListAuxiliaryPlansAsync(null, ct)).Select(PlanTodoSource.From).Where(s => s.Tasks.Count > 0).ToArray();
    Task<IReadOnlyDictionary<Guid, string>> ListStoppedStagesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct);
    Task<ProjectWorkControl?> FindWorkControlAsync(Guid projectId, CancellationToken ct);
    Task<ProjectWorkControl> SaveWorkControlAsync(ProjectWorkControl control, CancellationToken ct);
    Task<IReadOnlyList<ProjectWorkControl>> ListPendingWorkControlsAsync(CancellationToken ct);
    Task CompleteWorkControlEffectsAsync(Guid projectId, long rowVersion, CancellationToken ct);
    async Task<IReadOnlyList<ProjectPlan>> ListPendingWorkClosuresAsync(CancellationToken ct) =>
        (await ListPlansAsync(null, ct)).Where(plan => plan.ClosePendingWork || plan.PendingWorkNotice is not null).ToArray();
    Task<ProjectPlan> SavePlanAsync(ProjectPlan plan, long? expectedRowVersion, ProjectPlanVersion? version, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectPlan>> SavePlansAsync(IReadOnlyList<ProjectPlanWrite> writes, CancellationToken cancellationToken,
        ProjectPlanReadGuard? readGuard = null);
    Task DeletePlansAsync(IReadOnlyDictionary<Guid, long> expectedRowVersions, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectPlanVersion>> ListVersionsAsync(Guid planId, CancellationToken cancellationToken);
}
