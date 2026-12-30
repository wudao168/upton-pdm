using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed record OpenNotificationPopup(Guid Id, DateTimeOffset OpenedAt, Guid? SyntheticProjectId = null);

public sealed class NotificationPopupStateStore(IOptions<PdmDatabaseOptions> options)
{
    private readonly object gate = new();
    private readonly Dictionary<(Guid Company, Guid User, Guid Id), State> memory = [];
    private bool UsesMySql => options.Value.Provider.Equals("MySql", StringComparison.OrdinalIgnoreCase);

    public async Task<(DateTimeOffset StartedAt, OpenNotificationPopup[] Open)> ReadAsync(CurrentTenant tenant, DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!UsesMySql)
        {
            lock (gate)
            {
                var key = (tenant.CompanyId, tenant.UserId, Guid.Empty);
                if (!memory.TryGetValue(key, out var start))
                    memory[key] = start = new(new(Guid.Empty, now), false);
                return (start.Popup.OpenedAt, memory.Where(pair => pair.Key.Company == key.CompanyId
                    && pair.Key.User == key.UserId && pair.Key.Id != Guid.Empty && !pair.Value.Dismissed)
                    .Select(pair => pair.Value.Popup).ToArray());
            }
        }

        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        async Task<Row[]> ReadRows() => (await connection.QueryAsync<Row>(new CommandDefinition("""
            SELECT notification_id Id, opened_at OpenedAt, synthetic_project_id SyntheticProjectId
            FROM notification_popup_state
            WHERE company_id=@CompanyId AND user_id=@UserId AND dismissed_at IS NULL
            """, new { tenant.CompanyId, tenant.UserId }, cancellationToken: ct))).ToArray();

        var rows = await ReadRows();
        if (!rows.Any(row => row.Id == Guid.Empty))
        {
            await InsertAsync(connection, tenant, [new(Guid.Empty, now)], ct);
            rows = await ReadRows();
        }
        return (rows.Single(row => row.Id == Guid.Empty).AsPopup().OpenedAt,
            rows.Where(row => row.Id != Guid.Empty).Select(row => row.AsPopup()).ToArray());
    }

    public async Task<HashSet<Guid>> AdmitAsync(CurrentTenant tenant, IReadOnlyList<OpenNotificationPopup> newPopups, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (newPopups.Count == 0) return [];
        if (!UsesMySql)
        {
            lock (gate)
            {
                var admitted = new HashSet<Guid>();
                foreach (var popup in newPopups)
                {
                    var key = (tenant.CompanyId, tenant.UserId, popup.Id);
                    memory.TryAdd(key, new(popup, false));
                    if (!memory[key].Dismissed) admitted.Add(popup.Id);
                }
                return admitted;
            }
        }

        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        var active = new HashSet<Guid>();
        foreach (var batch in newPopups.Chunk(200))
        {
            await InsertAsync(connection, tenant, batch, ct);
            active.UnionWith(await connection.QueryAsync<Guid>(new CommandDefinition("""
                SELECT notification_id FROM notification_popup_state
                WHERE company_id=@CompanyId AND user_id=@UserId AND dismissed_at IS NULL AND notification_id IN @Ids
                """, new { tenant.CompanyId, tenant.UserId, Ids = batch.Select(p => p.Id).ToArray() }, cancellationToken: ct)));
        }
        return active;
    }

    public async Task DismissAsync(CurrentTenant tenant, Guid notificationId, DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (notificationId == Guid.Empty) return;
        if (!UsesMySql)
        {
            lock (gate)
            {
                var key = (tenant.CompanyId, tenant.UserId, notificationId);
                if (memory.TryGetValue(key, out var state)) memory[key] = state with { Dismissed = true };
            }
            return;
        }

        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE notification_popup_state SET dismissed_at=@DismissedAt
            WHERE company_id=@CompanyId AND user_id=@UserId AND notification_id=@Id AND dismissed_at IS NULL
            """, new { tenant.CompanyId, tenant.UserId, Id = notificationId, DismissedAt = now.UtcDateTime }, cancellationToken: ct));
    }

    private static Task InsertAsync(MySqlConnection connection, CurrentTenant tenant, OpenNotificationPopup[] batch, CancellationToken ct)
    {
        var parameters = new DynamicParameters(new { tenant.CompanyId, tenant.UserId });
        var values = new string[batch.Length];
        for (var i = 0; i < batch.Length; i++)
        {
            parameters.Add($"id{i}", batch[i].Id);
            parameters.Add($"opened{i}", batch[i].OpenedAt.UtcDateTime);
            parameters.Add($"project{i}", batch[i].SyntheticProjectId);
            values[i] = $"(@CompanyId,@UserId,@id{i},@opened{i},@project{i})";
        }
        return connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO notification_popup_state (company_id,user_id,notification_id,opened_at,synthetic_project_id)
            VALUES
            """ + " " + string.Join(",", values) + " ON DUPLICATE KEY UPDATE opened_at=notification_popup_state.opened_at",
            parameters, cancellationToken: ct));
    }

    private sealed record State(OpenNotificationPopup Popup, bool Dismissed);

    private sealed class Row
    {
        public Guid Id { get; set; }
        public DateTime OpenedAt { get; set; }
        public Guid? SyntheticProjectId { get; set; }
        public OpenNotificationPopup AsPopup() => new(Id, new(DateTime.SpecifyKind(OpenedAt, DateTimeKind.Utc)), SyntheticProjectId);
    }
}
