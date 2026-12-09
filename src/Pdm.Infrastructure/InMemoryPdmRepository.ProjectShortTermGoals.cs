using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository : IProjectShortTermGoalStore
{
    private readonly Dictionary<Guid, ProjectShortTermGoal> shortTermGoals = [];

    public Task<ProjectShortTermGoal?> ReadShortTermGoalAsync(Guid projectId, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(shortTermGoals.GetValueOrDefault(projectId));
    }

    public Task<ProjectShortTermGoal> SaveShortTermGoalAsync(ProjectShortTermGoal requested, string projectCode, long expectedRowVersion, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (!projects.TryGetValue(requested.ProjectId, out var project) || !project.IsActive)
                throw new PdmNotFoundException("项目不存在或已停用。");
            var previous = shortTermGoals.GetValueOrDefault(requested.ProjectId);
            var goal = ProjectShortTermGoalRules.Prepare(previous, requested, expectedRowVersion);
            if (goal == previous) return Task.FromResult(goal);
            var todo = ProjectShortTermGoalRules.Todo(goal, projectCode);
            if (previous is not null && !string.Equals(previous.Recipient, goal.Recipient, StringComparison.OrdinalIgnoreCase))
            {
                var priorTodo = userNotifications.Values.FirstOrDefault(item => item.SourceKey == todo.SourceKey
                    && item.Recipient.Equals(previous.Recipient, StringComparison.OrdinalIgnoreCase) && item.ResolvedAt is null);
                if (priorTodo is not null) userNotifications[priorTodo.Id] = priorTodo with
                {
                    ResolvedAt = goal.UpdatedAt,
                    ReadAt = priorTodo.ReadAt ?? goal.UpdatedAt
                };
            }
            UpsertNotification(todo);
            shortTermGoals[goal.ProjectId] = goal;
            return Task.FromResult(goal);
        }
    }
}
