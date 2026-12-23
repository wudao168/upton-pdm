using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class ProjectWorkGate(IProjectPlanningRepository plans, IPdmRepository projects)
{
    public static bool IsStopped(string? stage) =>
        stage is ProjectPlanStage.Paused or ProjectPlanStage.Cancelled or ProjectPlanStage.Terminated;

    public static bool IsClosed(string? stage) =>
        stage is ProjectPlanStage.Cancelled or ProjectPlanStage.Terminated;

    public async Task<IReadOnlyDictionary<Guid, string>> ReadAsync(IEnumerable<Project> targets, CancellationToken ct)
    {
        var scope = targets.DistinctBy(project => project.Id).ToArray();
        if (scope.Length == 0) return new Dictionary<Guid, string>();

        return EffectiveStages(scope, await ReadOwnStagesAsync(scope, ct));
    }

    public async Task<(IReadOnlyDictionary<Guid, string> Before, IReadOnlyDictionary<Guid, string> After)> ReadChangeAsync(
        Project[] scope, Guid projectId, string? nextStage, CancellationToken ct)
    {
        var stages = await ReadOwnStagesAsync(scope, ct);
        return (EffectiveStages(scope, stages), EffectiveStages(scope, stages, projectId, nextStage));
    }

    private Task<IReadOnlyDictionary<Guid, string>> ReadOwnStagesAsync(Project[] scope, CancellationToken ct) =>
        plans.ListStoppedStagesAsync(scope.SelectMany(project => new[] { project.Id, RootId(project) }).Distinct().ToArray(), ct);

    private static IReadOnlyDictionary<Guid, string> EffectiveStages(Project[] scope, IReadOnlyDictionary<Guid, string> stages,
        Guid? changingProject = null, string? nextStage = null)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var project in scope)
        {
            var own = changingProject == project.Id ? nextStage : stages.GetValueOrDefault(project.Id);
            var rootId = RootId(project);
            var inherited = changingProject == rootId ? nextStage : stages.GetValueOrDefault(rootId);
            var stage = IsClosed(own) ? own : IsClosed(inherited) ? inherited : own ?? inherited;
            if (stage is not null) result[project.Id] = stage;
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> ReadAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var requested = ids.Distinct().ToArray();
        if (requested.Length == 0) return new Dictionary<Guid, string>();
        return await ReadAsync(await projects.FindProjectsAsync(requested, ct), ct);
    }

    public async Task RequireRunningAsync(Guid projectId, CancellationToken ct)
    {
        var stage = (await ReadAsync([projectId], ct)).GetValueOrDefault(projectId);
        if (IsStopped(stage))
            throw new PdmConflictException(IsClosed(stage)
                ? "项目已取消或终止，当前业务不能继续办理。"
                : "项目已暂停，恢复后可继续办理。");
    }

    public static bool IsTaskNotice(UserNotification item) =>
        item.ProjectId is not null && !item.IsSenderReceipt && (item.Category is
            "project-plan" or "project-plan-approval" or "ProjectTodo" or
            "ReleaseApprovalPending" or "ReleaseManagementRisk" or ProjectOplService.AssignmentCategory
            || ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(item.Category));

    public async Task<IReadOnlyList<UserNotification>> ExcludeStoppedNoticesAsync(IReadOnlyList<UserNotification> items, CancellationToken ct)
    {
        var stopped = await ReadAsync(items.Where(IsTaskNotice).Select(item => item.ProjectId!.Value), ct);
        return stopped.Count == 0 ? items : items.Where(item => !IsTaskNotice(item) || !stopped.ContainsKey(item.ProjectId!.Value)).ToArray();
    }

    internal static Guid RootId(Project project) => project.RootProjectId ?? project.ParentProjectId ?? project.Id;
}
