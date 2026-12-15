using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

/// <summary>仅在已重新核准范围的报表快照上投影。投屏契约不接受业务标识、名称、备注或自定义阶段文字。</summary>
public static partial class ProjectReportBoards
{
    internal enum Stage { Unknown, Design, MaterialPreparation, Assembly, Commissioning, ClientCommissioning, AcceptanceProgress, FinalAcceptance }

    internal enum Gate { MechanicalDesign, DrawingReview, StandardBom, NonStandardBom, ElectricalBom, Design }

    public sealed record View(DateTimeOffset? GeneratedAt, bool SnapshotRefreshing, bool SnapshotRefreshFailed,
        bool CanViewCompany, string Period, DateOnly WeekStart, DateOnly AsOf, ProjectSummary Project, DesignSummary? Design);
    public sealed record Sample(int OnTime, int Total);

    private const int ScheduleDays = 7;
    private const int PeriodDays = 30;
    internal static DateOnly BusinessDate(DateTimeOffset value) => DateOnly.FromDateTime(value.ToOffset(TimeSpan.FromHours(8)).DateTime);
    internal static bool Finished(ProjectPlanTask task) => task.ActualFinish.HasValue || task.Status == ProjectPlanTaskStatus.Completed;
    private static bool HasAccess(Project project, string tab, string permission) =>
        project.EffectiveProjectPermissions.Contains(ProjectCenterPermissions.Tab(tab))
        && project.EffectiveProjectPermissions.Contains(permission);
    internal static Stage KnownStage(string? code) => code switch
    {
        ProjectPlanStage.Design => Stage.Design,
        ProjectPlanStage.MaterialPreparation or "Preparation" => Stage.MaterialPreparation,
        ProjectPlanStage.Assembly => Stage.Assembly,
        ProjectPlanStage.Commissioning => Stage.Commissioning,
        ProjectPlanStage.ClientCommissioning => Stage.ClientCommissioning,
        ProjectPlanStage.AcceptanceProgress => Stage.AcceptanceProgress,
        ProjectPlanStage.FinalAcceptance or "Acceptance" => Stage.FinalAcceptance,
        _ => Stage.Unknown
    };

    private static Gate? DesignGate(ProjectPlanTask task) => task.WorkflowKey switch
    {
        ProjectPlanWorkflowTask.MechanicalDesign => Gate.MechanicalDesign,
        ProjectPlanWorkflowTask.DrawingReview => Gate.DrawingReview,
        ProjectPlanWorkflowTask.StandardBom => Gate.StandardBom,
        ProjectPlanWorkflowTask.NonStandardBom => Gate.NonStandardBom,
        ProjectPlanWorkflowTask.ElectricalBom => Gate.ElectricalBom,
        _ => task.Stage == ProjectPlanStage.Design ? Gate.Design : null
    };

    internal sealed record Source(WorkbenchProject Item, ProjectPlan? Plan)
    {
        public Project Project => Item.Project;
        public bool Cancelled => IsClosed(Project.BusinessStatus) || IsClosed(Plan?.CurrentStage);
        public bool Active => !Cancelled && !IsInactive(Project.BusinessStatus) && !IsInactive(Plan?.CurrentStage);
        private static bool IsClosed(string? value) => value is "Cancelled" or "已取消" or "取消" or "Terminated" or "已终止" or "终止";
        private static bool IsInactive(string? value) => value is "Completed" or "已完成" or "Paused" or "暂停" or "已暂停";

        public static Source Read(WorkbenchProject item)
        {
            var plan = item.Plan?.ChangeDraftSource ?? item.Plan;
            return new(item, HasAccess(item.Project, "project-plan", "project.plan.view")
                && plan is { IsDeleted: false, ApprovalStatus: ProjectPlanApprovalStatus.Approved } ? plan : null);
        }
    }

    internal sealed record Work(ProjectPlanTask Task, bool Delivery, bool Blocked, bool Active);
    internal sealed record Family(Source Root, IReadOnlyList<Work> Work, IReadOnlyList<ProjectWorkbenchRisk> Risks);

    // 主项目去重。只有主项目和子项目都获授权时，才将子项目纳入同一组。
    internal static IEnumerable<Family> Families(ProjectReportingView report, DateOnly today)
    {
        var risks = report.Workbench.Risks.DistinctBy(risk => risk.Id).ToLookup(risk => risk.ProjectId);
        var sources = report.Workbench.Projects.Where(item => item.Project.IsActive && item.Project.CanReadContent)
            .DistinctBy(item => item.Project.Id).Select(Source.Read).Where(source => !source.Cancelled).ToArray();
        var children = sources.Where(s => s.Project.ParentProjectId.HasValue)
            .ToLookup(s => s.Project.RootProjectId ?? s.Project.ParentProjectId!.Value);

        foreach (var root in sources.Where(s => s.Project.ParentProjectId is null))
        {
            var work = new Dictionary<Guid, Work>();
            var records = new List<ProjectWorkbenchRisk>();
            foreach (var source in children[root.Project.Id].Prepend(root))
            {
                records.AddRange(risks[source.Project.Id]);
                if (source.Plan is not { } plan) continue;
                var deliveryStages = plan.Stages.Where(stage => stage.ParticipatesInDelivery == true).Select(stage => stage.Code).ToHashSet();
                var unfinished = plan.Tasks.Where(task => !Finished(task)).Select(task => task.Id).ToHashSet();
                foreach (var task in plan.Tasks)
                {
                    // 同一任务传播到子项目后只计一次，优先使用可见原件。
                    if (task.SourceTaskId is Guid original && work.ContainsKey(original)) continue;
                    var blocked = task.PlannedStart != default && task.PlannedStart <= today && task.PredecessorTaskIds.Any(unfinished.Contains);
                    work[task.SourceTaskId ?? task.Id] = new(task, deliveryStages.Contains(task.Stage), blocked, source.Active);
                }
            }
            yield return new(root, work.Values.ToArray(), records);
        }
    }
}
