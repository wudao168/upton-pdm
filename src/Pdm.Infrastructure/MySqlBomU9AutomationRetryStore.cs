using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class MySqlBomU9AutomationRetryStore(IOptions<PdmDatabaseOptions> options) : IBomU9AutomationRetryStore
{
    public async Task ScheduleAsync(Guid projectId, ProjectBomHeaderKind kind, string message, DateTimeOffset now,
        CancellationToken ct, bool immediate = false, DateTimeOffset? seedDueAt = null)
    {
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO u9_bom_automation_retry(project_id,bom_kind,message,attempts,updated_at,next_attempt_at)
            SELECT id,@Kind,@Message,0,@Now,@Due FROM project WHERE id=@ProjectId
            ON DUPLICATE KEY UPDATE
                message=IF(@Seed OR u9_bom_automation_retry.updated_at>@Now,u9_bom_automation_retry.message,@Message),
                next_attempt_at=IF(@Immediate AND NOT @Seed AND u9_bom_automation_retry.updated_at<=@Now,
                    LEAST(u9_bom_automation_retry.next_attempt_at,@Due),u9_bom_automation_retry.next_attempt_at),
                updated_at=IF(@Seed,u9_bom_automation_retry.updated_at,GREATEST(u9_bom_automation_retry.updated_at,@Now))
            """, new { ProjectId = projectId, Kind = kind.ToString(), Message = message.Length <= 1000 ? message : message[..1000],
                Now = now.UtcDateTime, Due = (seedDueAt ?? (immediate ? now : now.AddMinutes(1))).UtcDateTime,
                Immediate = immediate, Seed = seedDueAt.HasValue },
            cancellationToken: ct));
    }

    public async Task ClearAsync(Guid projectId, ProjectBomHeaderKind kind, DateTimeOffset checkedAt, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM u9_bom_automation_retry WHERE project_id=@ProjectId AND bom_kind=@Kind AND updated_at<=@CheckedAt
            """, new { ProjectId = projectId, Kind = kind.ToString(), CheckedAt = checkedAt.UtcDateTime }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<BomU9AutomationRetry>> TakeDueAsync(DateTimeOffset now, int maximum, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var due = (await connection.QueryAsync<(Guid ProjectId, string Kind, int Attempts, string Message)>(new CommandDefinition("""
            SELECT project_id,bom_kind,attempts,message FROM u9_bom_automation_retry
            WHERE next_attempt_at<=@Now ORDER BY next_attempt_at LIMIT @Limit FOR UPDATE SKIP LOCKED
            """, new { Now = now.UtcDateTime, Limit = Math.Clamp(maximum, 1, 20) }, transaction, cancellationToken: ct))).ToArray();
        foreach (var item in due)
        {
            var minutes = item.Attempts switch { 0 => 5, 1 => 15, 2 => 30, _ => 60 };
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE u9_bom_automation_retry SET attempts=LEAST(attempts+1,2147483646),next_attempt_at=@Next
                WHERE project_id=@ProjectId AND bom_kind=@Kind
                """, new { item.ProjectId, item.Kind, Next = now.UtcDateTime.AddMinutes(minutes) }, transaction, cancellationToken: ct));
        }
        await transaction.CommitAsync(ct);
        return due.Select(item => new BomU9AutomationRetry(item.ProjectId, Enum.Parse<ProjectBomHeaderKind>(item.Kind),
            item.Attempts + 1, item.Message)).ToArray();
    }
}
