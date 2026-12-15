using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed class InMemoryWorkshopStore : IWorkshopStore
{
    private readonly Dictionary<Guid, List<WorkshopRevision>> revisions = [];

    public Task<WorkshopRevision?> LatestAsync(Guid company, DateOnly? through, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (revisions) return Task.FromResult(revisions.GetValueOrDefault(company)?
            .LastOrDefault(r => through is null || r.BusinessDate <= through));
    }

    public Task<IReadOnlyList<WorkshopHistory>> HistoryAsync(Guid company, long throughVersion, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (revisions) return Task.FromResult<IReadOnlyList<WorkshopHistory>>(
            (revisions.GetValueOrDefault(company) ?? []).Take((int)throughVersion)
                .TakeLast(100).Reverse().Select(r => r.Change).ToArray());
    }

    public Task<WorkshopRevision?> PreviousAsync(Guid company, long version, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (revisions) return Task.FromResult(revisions.GetValueOrDefault(company)?.ElementAtOrDefault((int)version - 2));
    }

    public Task<bool> AppendAsync(Guid company, WorkshopRevision revision, CancellationToken ct)
    {
        lock (revisions)
        {
            ct.ThrowIfCancellationRequested();
            if (!revisions.TryGetValue(company, out var versions)) revisions.Add(company, versions = []);
            if (versions.Count + 1 != revision.Change.Version) return Task.FromResult(false);
            versions.Add(revision);
            return Task.FromResult(true);
        }
    }
}

public sealed class MySqlWorkshopStore(IOptions<PdmDatabaseOptions> options) : IWorkshopStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public Task<WorkshopRevision?> LatestAsync(Guid company, DateOnly? through, CancellationToken ct) =>
        ReadAsync(company, through, null, ct);

    public Task<WorkshopRevision?> PreviousAsync(Guid company, long version, CancellationToken ct) =>
        ReadAsync(company, null, version - 1, ct);

    private async Task<WorkshopRevision?> ReadAsync(Guid company, DateOnly? through, long? version, CancellationToken ct)
    {
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        var predicate = version.HasValue ? "AND row_version=@version" : through.HasValue ? "AND business_date<=@through" : "";
        var payload = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            $"""
            SELECT snapshot_json FROM workshop_layout_revision
            WHERE company_id=@company {predicate} ORDER BY row_version DESC LIMIT 1
            """, new { company, through = through?.ToDateTime(TimeOnly.MinValue), version }, cancellationToken: ct));
        return payload == null ? null : JsonSerializer.Deserialize<WorkshopRevision>(payload, Json)
            ?? throw new InvalidDataException("车间布局记录不可读取，请核对历史版本。");
    }

    public async Task<IReadOnlyList<WorkshopHistory>> HistoryAsync(Guid company, long throughVersion, CancellationToken ct)
    {
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        var changes = await db.QueryAsync<string>(new CommandDefinition(
            """
            SELECT change_json FROM workshop_layout_revision
            WHERE company_id=@company AND row_version<=@throughVersion ORDER BY row_version DESC LIMIT 100
            """, new { company, throughVersion }, cancellationToken: ct));
        return changes.Select(c => JsonSerializer.Deserialize<WorkshopHistory>(c, Json)!).ToArray();
    }

    public async Task<bool> AppendAsync(Guid company, WorkshopRevision revision, CancellationToken ct)
    {
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        // A unique company/version key makes the layout, all allocation changes and their audit entry one atomic insert.
        try
        {
            return await db.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO workshop_layout_revision(company_id, row_version, business_date, change_json, snapshot_json)
                VALUES(@company, @version, @day, @change, @snapshot)
                """, new
                {
                    company, revision.Change.Version, day = revision.BusinessDate.ToDateTime(TimeOnly.MinValue),
                    change = JsonSerializer.Serialize(revision.Change, Json), snapshot = JsonSerializer.Serialize(revision, Json)
                }, cancellationToken: ct)) == 1;
        }
        catch (MySqlException ex) when (ex.Number == 1062) { return false; }
    }
}
