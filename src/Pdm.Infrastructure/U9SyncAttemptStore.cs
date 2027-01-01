using System.Collections.Concurrent;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed class U9SyncAttemptStore(IOptions<PdmDatabaseOptions> options) : IU9SyncAttemptStore
{
    private readonly ConcurrentDictionary<Guid, U9SyncAttempt> memory = new();
    private bool UsesMySql => options.Value.Provider.Equals("MySql", StringComparison.OrdinalIgnoreCase);
    private static string Company(U9SyncJob job) => job.Company?.ToString("N") ?? "";
    private MySqlConnection Connection() => new(options.Value.ConnectionString);

    public async Task<IReadOnlyList<U9SyncAttempt>> ListAsync(U9SyncJob job, int limit, CancellationToken ct,
        bool allLanes = false, bool automaticOnly = false)
    {
        limit = Math.Clamp(limit, 1, 50);
        if (!UsesMySql)
            return memory.Values.Where(row => row.Job.Name == job.Name && row.Job.Company == job.Company &&
                (allLanes || row.Job.Lane == job.Lane) && (!automaticOnly || row.Automatic))
                .OrderByDescending(row => row.StartedAt).Take(limit).ToArray();

        await using var connection = Connection();
        var rows = await connection.QueryAsync<Row>(new CommandDefinition("""
            SELECT id Id, lane Lane, started_at Started, finished_at Finished, status Status,
                automatic Automatic, retry_number RetryNumber, scheduled_at ScheduledAt,
                error_text Error, stages_json Stages
            FROM u9_sync_attempt WHERE job=@Name AND company_key=@CompanyKey
                AND (@allLanes OR lane=@Lane) AND (NOT @automaticOnly OR automatic)
            ORDER BY started_at DESC LIMIT @limit
            """, new { job.Name, job.Lane, CompanyKey = Company(job), allLanes, automaticOnly, limit }, cancellationToken: ct));
        return rows.Select(row => new U9SyncAttempt(row.Id, job with { Lane = row.Lane }, Utc(row.Started),
            row.Finished is { } finished ? Utc(finished) : null, row.Status, row.Automatic, row.RetryNumber,
            Utc(row.ScheduledAt), row.Error, row.Stages is null ? [] : JsonSerializer.Deserialize<U9SyncStage[]>(row.Stages) ?? [])).ToArray();
    }

    public async Task StartAsync(U9SyncAttempt run, CancellationToken ct)
    {
        if (!UsesMySql)
        {
            foreach (var previous in memory.Values.Where(item => item.Job.Name == run.Job.Name &&
                item.Job.Company == run.Job.Company && item.Status == "Running"))
                memory.TryUpdate(previous.Id, previous with { Status = "Interrupted", FinishedAt = run.StartedAt, Error = Recovery }, previous);
            memory[run.Id] = run;
            return;
        }
        await using var connection = Connection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var p = new { run.Id, run.Job.Name, run.Job.Lane, CompanyKey = Company(run.Job), run.Automatic,
            run.RetryNumber, Scheduled = run.ScheduledAt.UtcDateTime, Started = run.StartedAt.UtcDateTime, Recovery };
        // The coordinator already holds the job's execution lock, so an earlier unfinished attempt has lost its owner.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE u9_sync_attempt SET status='Interrupted', finished_at=@Started,error_text=@Recovery
            WHERE job=@Name AND company_key=@CompanyKey AND status='Running'
            """, p, transaction, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO u9_sync_attempt
                (id,job,company_key,lane,automatic,retry_number,scheduled_at,started_at,status)
            VALUES(@Id,@Name,@CompanyKey,@Lane,@Automatic,@RetryNumber,@Scheduled,@Started,'Running')
            """, p, transaction, cancellationToken: ct));
        await transaction.CommitAsync(ct);
    }

    public async Task CompleteAsync(U9SyncAttempt run, CancellationToken ct)
    {
        if (!UsesMySql) { memory[run.Id] = run; return; }
        await using var connection = Connection();
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE u9_sync_attempt SET status=@Status,finished_at=@Finished,error_text=@Error,stages_json=@Stages
            WHERE id=@Id AND status='Running'
            """, new { run.Id, run.Status, Finished = run.FinishedAt?.UtcDateTime, run.Error,
                Stages = JsonSerializer.Serialize(run.Stages) }, cancellationToken: ct));
    }

    public async Task ProgressAsync(Guid id, IReadOnlyList<U9SyncStage> stages, CancellationToken ct)
    {
        if (!UsesMySql)
        {
            if (memory.TryGetValue(id, out var run) && run.Status == "Running")
                memory.TryUpdate(id, run with { Stages = stages }, run);
            return;
        }
        await using var connection = Connection();
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE u9_sync_attempt SET stages_json=@stages WHERE id=@id AND status='Running'
            """, new { id, stages = JsonSerializer.Serialize(stages) }, cancellationToken: ct));
    }

    private const string Recovery = "上次执行已中断，已保留最新成功数据。";
    private static DateTimeOffset Utc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));
    private sealed class Row
    {
        public Guid Id { get; init; }
        public string Lane { get; init; } = "";
        public DateTime Started { get; init; }
        public DateTime? Finished { get; init; }
        public string Status { get; init; } = "";
        public bool Automatic { get; init; }
        public int RetryNumber { get; init; }
        public DateTime ScheduledAt { get; init; }
        public string? Error { get; init; }
        public string? Stages { get; init; }
    }
}
