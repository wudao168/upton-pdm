using System.Text.Json.Serialization;

namespace Upton.Pdm.Domain;

public static class ProjectPlanStage
{
    public const string Design = "Design";
    public const string MaterialPreparation = "MaterialPreparation";
    public const string Assembly = "Assembly";
    public const string Commissioning = "Commissioning";
    public const string ClientCommissioning = "ClientCommissioning";
    public const string AcceptanceProgress = "AcceptanceProgress";
    public const string FinalAcceptance = "FinalAcceptance";
    public const string Paused = "Paused";
    public const string Cancelled = "Cancelled";
    public const string Terminated = "Terminated";
    public static IReadOnlyList<ProjectPlanStageDefinition> Defaults { get; } =
    [
        new(Design, "设计"), new(MaterialPreparation, "备料"), new(Assembly, "装配"),
        new(Commissioning, "调试"), new(ClientCommissioning, "客户端调试"),
        new(AcceptanceProgress, "验收推进"), new(FinalAcceptance, "终验收")
    ];
}

public sealed record ProjectPlanStageDefinition(string Code, string Name)
{
    // null identifies legacy snapshots; their scheduling and progress remain unchanged.
    public bool? ParticipatesInDelivery { get; init; }
    public decimal DurationRatio { get; init; }
    public decimal ProgressRatio { get; init; }
    public int IndependentDurationDays { get; init; }
}

public sealed record ProjectPlanStageSchedule(string Stage, DateOnly StartDate, int DurationDays);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProjectPlanTaskStatus
{
    NotStarted,
    InProgress,
    Completed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProjectPlanApprovalStatus { Draft, Pending, Rejected, Approved }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProjectPlanTemplateScope { System, Personal }

public static class ProjectPlanWorkflowTask
{
    public const string ProjectStart = "project.start";
    public const string MechanicalDesign = "design.mechanical";
    public const string DrawingReview = "drawing.review";
    public const string StandardBom = "bom.standard";
    public const string NonStandardBom = "bom.non-standard";
    public const string ElectricalBom = "bom.electrical";
    public const string ElectricalDrawing = "drawing.electrical.release";
    public const string ValidationPlan = "validation-plan";

    public static IReadOnlySet<string> Supported { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ProjectStart, MechanicalDesign, DrawingReview, StandardBom, NonStandardBom, ElectricalBom, ElectricalDrawing, ValidationPlan
    };
}

public sealed record ProjectPlanTemplateTask(
    Guid Id,
    string Name,
    string Stage,
    decimal DurationRatio,
    IReadOnlyList<int> PredecessorSortOrders,
    string? DefaultAssigneeRole,
    decimal Weight,
    bool IsMilestone,
    bool IsRequired,
    int SortOrder)
{
    public int StartOffsetDays { get; init; }
    public int? FixedDurationDays { get; init; }
    public string? WorkflowKey { get; init; }
}

public sealed record ProjectPlanTemplate(
    Guid Id,
    string Name,
    string? ProjectTypeCode,
    bool IsActive,
    IReadOnlyList<ProjectPlanTemplateTask> Tasks,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string UpdatedBy,
    DateTimeOffset UpdatedAt,
    long RowVersion)
{
    public IReadOnlyList<ProjectPlanStageDefinition> Stages { get; init; } = ProjectPlanStage.Defaults;
    public ProjectPlanTemplateScope Scope { get; init; } = ProjectPlanTemplateScope.System;
    public string? OwnerUsername { get; init; }
    public Guid? BaseSystemTemplateId { get; init; }
}

public sealed record ProjectPlanTask(
    Guid Id,
    string Name,
    string Stage,
    string? Assignee,
    int DurationDays,
    DateOnly PlannedStart,
    DateOnly PlannedFinish,
    DateOnly? BaselineStart,
    DateOnly? BaselineFinish,
    DateOnly? ActualStart,
    DateOnly? ActualFinish,
    int CompletionPercent,
    ProjectPlanTaskStatus Status,
    IReadOnlyList<Guid> PredecessorTaskIds,
    decimal Weight,
    bool IsMilestone,
    bool IsRequired,
    int SortOrder)
{
    public Guid? TemplateTaskId { get; init; }
    public Guid? SourceTaskId { get; init; }
    public string? WorkflowKey { get; init; }
    public bool IsCustom { get; init; }
}

public sealed record ProjectPlanSyncResult(Guid ProjectId, string ProjectCode, string Result, IReadOnlyList<string> Differences);

public sealed record ProjectPlanScheduleChange(Guid TaskId, DateOnly PlannedStart, DateOnly PlannedFinish, string? Assignee);
public sealed record ProjectPlanChangeRequest(Guid Id, IReadOnlyList<ProjectPlanScheduleChange> Tasks, string Reason,
    string SubmittedBy, DateTimeOffset SubmittedAt, string ApprovalAssignee, ProjectPlanApprovalStatus Status,
    string? DecidedBy = null, DateTimeOffset? DecidedAt = null, string? Comment = null);

public sealed record ProjectPlanHoliday(DateOnly Date, string Name, bool IsOffDay);
public sealed record ProjectWorkNotice(Guid Id, Guid[] AffectedIds, string Title, string Reason, string Actor, DateTimeOffset CreatedAt);

public sealed record AuxiliaryPlanDetails(string Name, string? Owner, string? Notes);

public sealed record ProjectPlan(
    Guid Id,
    Guid ProjectId,
    Guid TemplateId,
    string TemplateName,
    string CurrentStage,
    string? ManualStage,
    string? ManualStageReason,
    DateOnly PlannedStart,
    DateOnly PlannedFinish,
    DateOnly ForecastFinish,
    int BaselineVersion,
    IReadOnlyList<ProjectPlanTask> Tasks,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string UpdatedBy,
    DateTimeOffset UpdatedAt,
    long RowVersion)
{
    public AuxiliaryPlanDetails? Auxiliary { get; init; }
    public IReadOnlyList<ProjectPlanHoliday> HolidayOverrides { get; init; } = [];
    public bool FollowsParentPlan { get; init; }
    public ProjectPlanChangeRequest? ChangeRequest { get; init; }
    // 原基线仍为执行计划，直到变更草稿提交为新基线。
    public ProjectPlan? ChangeDraftSource { get; init; }
    public Guid? ParentPlanId { get; init; }
    public long? ParentPlanRowVersion { get; init; }
    public int? ParentBaselineVersion { get; init; }
    public IReadOnlyList<ProjectPlanSyncResult> ChildSyncResults { get; init; } = [];
    public IReadOnlyList<ProjectPlanStageSchedule> StageSchedules { get; init; } = [];
    public IReadOnlyList<ProjectPlanStageDefinition> Stages { get; init; } = ProjectPlanStage.Defaults;
    public ProjectPlanApprovalStatus ApprovalStatus { get; init; } = ProjectPlanApprovalStatus.Draft;
    public string? ApprovalAssignee { get; init; }
    public string? SubmittedBy { get; init; }
    public DateTimeOffset? SubmittedAt { get; init; }
    public string? ApprovedBy { get; init; }
    public DateTimeOffset? ApprovedAt { get; init; }
    public string? ApprovalComment { get; init; }
    public bool IsDeleted { get; init; }
    public bool ClosePendingWork { get; init; }
    public ProjectWorkNotice? PendingWorkNotice { get; init; }
    public string? WorkNoticeMessage { get; init; }
}

public sealed record ProjectPlanVersion(
    Guid Id,
    Guid PlanId,
    int VersionNumber,
    string ChangeReason,
    ProjectPlan Snapshot,
    string CreatedBy,
    DateTimeOffset CreatedAt);

public sealed record ProjectPlanPortfolioItem(
    Guid ProjectId,
    string ProjectCode,
    string ProjectName,
    bool IsRoot,
    bool HasPlan,
    string? CurrentStage,
    int CompletionPercent,
    DateOnly? PlannedStart,
    DateOnly? PlannedFinish,
    DateOnly? ForecastFinish,
    bool IsLagging,
    bool IsAtRisk,
    ProjectPlan? Plan)
{
    public IReadOnlyList<string>? ScheduleDifferences { get; init; }
    public string? BatchEditBlockedReason { get; init; }
}

public sealed record ProjectPlanPortfolio(
    Guid RootProjectId,
    string CurrentStage,
    int CompletionPercent,
    int LaggingProjectCount,
    int RiskProjectCount,
    DateOnly? PlannedStart,
    DateOnly? PlannedFinish,
    IReadOnlyList<ProjectPlanPortfolioItem> Projects)
{
    public IReadOnlyList<ProjectPlanPortfolioItem> AuxiliaryPlans { get; init; } = [];
}
