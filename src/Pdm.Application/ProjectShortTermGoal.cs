namespace Upton.Pdm.Application;

public sealed record ProjectShortTermGoal(Guid ProjectId, string Content, DateOnly DueDate, string Recipient,
    string UpdatedBy, DateTimeOffset UpdatedAt, long RowVersion);

public interface IProjectShortTermGoalStore
{
    Task<ProjectShortTermGoal?> ReadShortTermGoalAsync(Guid projectId, CancellationToken ct);
    Task<ProjectShortTermGoal> SaveShortTermGoalAsync(ProjectShortTermGoal goal, string projectCode, long expectedRowVersion, CancellationToken ct);
}

public static class ProjectShortTermGoalRules
{
    public static string TodoKey(Guid projectId) => $"project-short-term-goal:{projectId:N}";

    public static Upton.Pdm.Domain.UserNotification Todo(ProjectShortTermGoal goal, string projectCode) => new(
        Guid.NewGuid(), goal.Recipient, "ProjectTodo", $"{projectCode} 短期目标", goal.Content,
        goal.ProjectId, null, TodoKey(goal.ProjectId), goal.UpdatedAt, null, goal.DueDate);

    public static ProjectShortTermGoal Prepare(ProjectShortTermGoal? previous, ProjectShortTermGoal requested, long expectedRowVersion)
    {
        if (previous is not null && previous.Content == requested.Content && previous.DueDate == requested.DueDate
            && string.Equals(previous.Recipient, requested.Recipient, StringComparison.OrdinalIgnoreCase)) return previous;
        var currentVersion = previous?.RowVersion ?? 0;
        if (currentVersion != expectedRowVersion)
            throw new PdmConflictException("短期目标已被修改，请刷新后重新设置。");
        return requested with { RowVersion = currentVersion + 1 };
    }
}
