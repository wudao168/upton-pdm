using Dapper;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IProjectShortTermGoalStore
{
    private const string ShortTermGoalSelect = """
        SELECT project_id ProjectId,content,due_date DueDate,recipient,updated_by UpdatedBy,updated_at UpdatedAt,row_version RowVersion
        FROM project_short_term_goal WHERE project_id=@ProjectId
        """;

    public async Task<ProjectShortTermGoal?> ReadShortTermGoalAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<ShortTermGoalRow>(new CommandDefinition(ShortTermGoalSelect, new { ProjectId = projectId }, cancellationToken: ct));
        return row?.ToGoal();
    }

    public async Task<ProjectShortTermGoal> SaveShortTermGoalAsync(ProjectShortTermGoal requested, string projectCode, long expectedRowVersion, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var project = new { requested.ProjectId };
        var activeProjectId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM project WHERE id=@ProjectId AND is_active=1 FOR UPDATE", project, transaction, cancellationToken: ct));
        if (activeProjectId is null) throw new PdmNotFoundException("项目不存在或已停用。");

        var row = await connection.QuerySingleOrDefaultAsync<ShortTermGoalRow>(new CommandDefinition(ShortTermGoalSelect + " FOR UPDATE", project, transaction, cancellationToken: ct));
        var previous = row?.ToGoal();
        var goal = ProjectShortTermGoalRules.Prepare(previous, requested, expectedRowVersion);
        if (goal == previous) return goal;

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO project_short_term_goal(project_id,content,due_date,recipient,updated_by,updated_at,row_version)
            VALUES(@ProjectId,@Content,@DueDate,@Recipient,@UpdatedBy,@UpdatedAt,@RowVersion)
            ON DUPLICATE KEY UPDATE content=@Content,due_date=@DueDate,recipient=@Recipient,
                updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=@RowVersion
            """, new { goal.ProjectId, goal.Content, DueDate = goal.DueDate.ToDateTime(TimeOnly.MinValue), goal.Recipient,
                goal.UpdatedBy, UpdatedAt = goal.UpdatedAt.UtcDateTime, goal.RowVersion }, transaction, cancellationToken: ct));
        var todo = ProjectShortTermGoalRules.Todo(goal, projectCode);
        if (previous is not null && !string.Equals(previous.Recipient, goal.Recipient, StringComparison.OrdinalIgnoreCase))
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE user_notification SET resolved_at=@UpdatedAt,read_at=COALESCE(read_at,@UpdatedAt)
                WHERE recipient_username=@Recipient AND source_key=@SourceKey AND resolved_at IS NULL
                """, new { UpdatedAt = goal.UpdatedAt.UtcDateTime, previous.Recipient, todo.SourceKey }, transaction, cancellationToken: ct));
        await UpsertNotificationsAsync(connection, [todo], transaction, ct);
        await transaction.CommitAsync(ct);
        return goal;
    }

    private sealed record ShortTermGoalRow(Guid ProjectId, string Content, DateTime DueDate, string Recipient,
        string UpdatedBy, DateTime UpdatedAt, long RowVersion)
    {
        public ProjectShortTermGoal ToGoal() => new(ProjectId, Content, DateOnly.FromDateTime(DueDate), Recipient,
            UpdatedBy, new DateTimeOffset(DateTime.SpecifyKind(UpdatedAt, DateTimeKind.Utc)), RowVersion);
    }
}
