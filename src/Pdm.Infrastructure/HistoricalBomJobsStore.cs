using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IHistoricalBomJobs
{
    public async Task<HistoricalBomJob?> FindHistoryJobAsync(Guid company, Guid user, Guid? project, Guid? job, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var json = await db.QueryFirstOrDefaultAsync<string>(new CommandDefinition("""
            SELECT header_json FROM historical_bom_job
            WHERE company_id=@Company AND actor_id=@User AND scope_id=@Scope AND (@Job IS NULL OR id=@Job)
            ORDER BY active DESC, updated_at DESC, id DESC LIMIT 1
            """, new { Company = company, User = user, Scope = project ?? Guid.Empty, Job = job }, cancellationToken: ct));
        return json is null ? null : JsonSerializer.Deserialize<HistoricalBomJob>(json);
    }

    public async Task<HistoricalBomJob?> PendingHistoryJobAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var json = await db.QueryFirstOrDefaultAsync<string>(new CommandDefinition("""
            SELECT header_json FROM historical_bom_job WHERE next_at<=@Now ORDER BY next_at,id LIMIT 1
            """, new { Now = now.UtcDateTime }, cancellationToken: ct));
        return json is null ? null : JsonSerializer.Deserialize<HistoricalBomJob>(json);
    }

    public async Task<Guid[]> HistoryJobIdsAsync(Guid id, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<Guid>(new CommandDefinition("""
            SELECT project_id FROM historical_bom_job_item WHERE job_id=@Id ORDER BY position_no
            """, new { Id = id }, cancellationToken: ct))).ToArray();
    }

    public async Task<HistoricalBomInput[]> NextHistoryInputsAsync(Guid id, int limit, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var items = await db.QueryAsync<string>(new CommandDefinition("""
            SELECT input_json FROM historical_bom_job_item
            WHERE job_id=@Id AND result_version=0 ORDER BY position_no LIMIT @Limit
            """, new { Id = id, Limit = limit }, cancellationToken: ct));
        return items.Select(s => JsonSerializer.Deserialize<HistoricalBomInput>(s)!).ToArray();
    }

    public async Task<HistoricalBomRow[]> HistoryJobRowsAsync(Guid id, long after, long through, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var items = await db.QueryAsync<string>(new CommandDefinition("""
            SELECT result_json FROM historical_bom_job_item
            WHERE job_id=@Id AND result_version>@After AND result_version<=@Through ORDER BY position_no
            """, new { Id = id, After = after, Through = through }, cancellationToken: ct));
        return items.Select(s => JsonSerializer.Deserialize<HistoricalBomRow>(s)!).ToArray();
    }

    public async Task<bool> SaveHistoryJobAsync(HistoricalBomJob job, HistoricalBomInput[]? inputs, HistoricalBomRow[]? rows,
        bool retry, AuditEntry? audit, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var sql = inputs is not null ? """
            INSERT INTO historical_bom_job(id,company_id,actor_id,scope_id,active,next_at,updated_at,row_version,header_json)
            VALUES(@Id,@CompanyId,@UserId,@Scope,@Active,@Next,@Updated,@Version,@Header)
            """ : """
            UPDATE historical_bom_job SET active=@Active,next_at=@Next,updated_at=@Updated,row_version=@Version,header_json=@Header
            WHERE id=@Id AND company_id=@CompanyId AND actor_id=@UserId AND scope_id=@Scope AND row_version=@Previous
            """;
        try
        {
            if (await db.ExecuteAsync(new CommandDefinition(sql, new
            {
                job.Id, job.CompanyId, job.UserId, Scope = job.ProjectId ?? Guid.Empty, job.Version, Previous = job.Version - 1,
                Active = job.Active ? 1 : (int?)null, Updated = job.UpdatedAt.UtcDateTime,
                Next = job.Status == "queued" ? job.UpdatedAt.UtcDateTime : job.LeaseUntil?.UtcDateTime,
                Header = JsonSerializer.Serialize(job)
            }, tx, cancellationToken: ct)) != 1) return false;
        }
        catch (MySqlException ex) when (ex.Number == 1062) { return false; }
        if (inputs is not null)
        {
            // 一批一次写入，不因项目数增加而逐条往返数据库。
            var offset = 0;
            foreach (var part in inputs.Chunk(500))
            {
                await db.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO historical_bom_job_item(job_id,position_no,project_id,input_json)
                    SELECT @Id,@Offset+j.pos,UUID_TO_BIN(j.pid),j.payload
                    FROM JSON_TABLE(@Items,'$[*]' COLUMNS(pos FOR ORDINALITY,pid CHAR(36) PATH '$.ProjectId',
                        payload LONGTEXT PATH '$.Payload' ERROR ON ERROR)) AS j
                    """, new { job.Id, Offset = offset, Items = JsonSerializer.Serialize(part.Select(p =>
                        new { p.Selection.ProjectId, Payload = JsonSerializer.Serialize(p) })) }, tx, cancellationToken: ct));
                offset += part.Length;
            }
        }
        if (retry)
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE historical_bom_job_item SET result_json=NULL,result_version=0,is_failed=0
                WHERE job_id=@Id AND is_failed=1
                """, new { job.Id }, tx, cancellationToken: ct));
        if (rows is { Length: > 0 })
        {
            var saved = await db.ExecuteAsync(new CommandDefinition("""
                UPDATE historical_bom_job_item AS i JOIN JSON_TABLE(@Items,'$[*]' COLUMNS(
                    pid CHAR(36) PATH '$.ProjectId',outcome VARCHAR(32) PATH '$.State',payload LONGTEXT PATH '$.Payload' ERROR ON ERROR
                )) AS j ON i.project_id=UUID_TO_BIN(j.pid)
                SET i.result_json=j.payload,i.result_version=@Version,i.is_failed=(j.outcome='failed')
                WHERE i.job_id=@Id AND i.result_version=0
                """, new { job.Id, job.Version, Items = JsonSerializer.Serialize(rows.Select(r =>
                    new { r.ProjectId, r.State, Payload = JsonSerializer.Serialize(r) })) }, tx, cancellationToken: ct));
            if (saved != rows.Length) throw new PdmConflictException("任务明细已变化，请重新核对。");
        }
        if (audit is not null) await InsertAuditAsync(db, tx, AuditParameters(audit), ct);
        await tx.CommitAsync(ct);
        return true;
    }
}

public sealed partial class InMemoryPdmRepository : IHistoricalBomJobs
{
    private sealed class MemoryHistoryJob(HistoricalBomJob job, HistoricalBomInput[] inputs)
    {
        public HistoricalBomJob Job { get; set; } = job;
        public HistoricalBomInput[] Inputs { get; } = inputs;
        public Dictionary<Guid, (long Version, HistoricalBomRow Row)> Results { get; } = [];
    }
    private readonly Dictionary<Guid, MemoryHistoryJob> historyJobs = [];

    public Task<HistoricalBomJob?> FindHistoryJobAsync(Guid company, Guid user, Guid? project, Guid? job, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(historyJobs.Values.Select(x => x.Job)
            .Where(j => j.UserId == user && j.CompanyId == company && j.ProjectId == project && (job == null || j.Id == job))
            .OrderByDescending(j => j.Active).ThenByDescending(j => j.UpdatedAt).FirstOrDefault());
    }

    public Task<HistoricalBomJob?> PendingHistoryJobAsync(DateTimeOffset now, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(historyJobs.Values.Select(x => x.Job)
            .Where(j => j.Status == "queued" || j.LeaseUntil <= now).OrderBy(j => j.UpdatedAt).FirstOrDefault());
    }

    public Task<Guid[]> HistoryJobIdsAsync(Guid id, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(historyJobs[id].Inputs.Select(p => p.Selection.ProjectId).ToArray());
    }

    public Task<HistoricalBomInput[]> NextHistoryInputsAsync(Guid id, int limit, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(historyJobs[id].Inputs
            .Where(i => !historyJobs[id].Results.ContainsKey(i.Selection.ProjectId)).Take(limit).ToArray());
    }

    public Task<HistoricalBomRow[]> HistoryJobRowsAsync(Guid id, long after, long through, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(historyJobs[id].Inputs.Select(i => historyJobs[id].Results.GetValueOrDefault(i.Selection.ProjectId))
            .Where(t => t.Version > after && t.Version <= through).Select(t => t.Row).ToArray());
    }

    public Task<bool> SaveHistoryJobAsync(HistoricalBomJob job, HistoricalBomInput[]? inputs, HistoricalBomRow[]? rows,
        bool retry, AuditEntry? audit, CancellationToken ct)
    {
        lock (gate)
        {
            if (job.Active && historyJobs.Values.Select(x => x.Job).Any(j => j.Id != job.Id && j.Active && j.CompanyId == job.CompanyId &&
                j.UserId == job.UserId && j.ProjectId == job.ProjectId)) return Task.FromResult(false);
            if (inputs is not null) historyJobs.Add(job.Id, new(job, inputs));
            var item = historyJobs[job.Id];
            if (inputs is null && item.Job.Version != job.Version - 1) return Task.FromResult(false);
            item.Job = job;
            if (retry)
                foreach (var key in item.Results.Where(p => p.Value.Row.State == "failed").Select(p => p.Key).ToArray())
                    item.Results.Remove(key);
            foreach (var row in rows ?? []) item.Results.Add(row.ProjectId, (job.Version, row));
            if (audit is not null) audits.Enqueue(audit);
            return Task.FromResult(true);
        }
    }
}
