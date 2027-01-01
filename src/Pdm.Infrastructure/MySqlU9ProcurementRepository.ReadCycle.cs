using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlU9ProcurementRepository
{
    private sealed class ReadState
    {
        public string ScopeKey { get; init; } = "";
        public Guid CycleId { get; init; }
        public Guid? BaselineId { get; init; }
        public bool Completed { get; init; }
        public bool FullRead { get; init; }
        public DateTime? LastFullAt { get; init; }
    }

    public async Task<ProcurementReadCycle> BeginReadAsync(Guid runId, string scopeKey, Guid? baseline,
        DateTimeOffset now, U9ProcurementSyncTuning tuning, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var current = await connection.QuerySingleAsync<Guid?>(new CommandDefinition(
            "SELECT current_snapshot_run_id FROM u9_procurement_sync_setting WHERE id=1 FOR UPDATE", transaction: tx, cancellationToken: ct));
        if (current != baseline) throw new PdmRuleException("采购快照已更新，请刷新同步状态。");
        var previous = await connection.QuerySingleOrDefaultAsync<ReadState>(new CommandDefinition(
            "SELECT * FROM u9_procurement_read_cycle WHERE id=1 FOR UPDATE", transaction: tx, cancellationToken: ct));
        var same = previous?.ScopeKey == scopeKey && previous.BaselineId == baseline;
        var lastFull = same ? previous!.LastFullAt : null;
        var hours = Math.Clamp(tuning.FullCheckHours, 1, 24 * 365);
        var full = !tuning.UseVersionIndex || !baseline.HasValue || !lastFull.HasValue ||
            now.UtcDateTime < lastFull || now.UtcDateTime - lastFull >= TimeSpan.FromHours(hours);
        var resume = same && !previous!.Completed && previous.FullRead == full;
        var cycleId = resume ? previous!.CycleId : runId;
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO u9_procurement_read_cycle(id,scope_key,cycle_id,attempt_id,baseline_id,full_read,completed,last_full_at)
            VALUES(1,@scopeKey,@cycleId,@runId,@baseline,@full,0,@lastFull)
            ON DUPLICATE KEY UPDATE scope_key=@scopeKey,cycle_id=@cycleId,attempt_id=@runId,
                baseline_id=@baseline,full_read=@full,completed=0,last_full_at=@lastFull
            """, new { scopeKey, cycleId, runId, baseline, full, lastFull }, tx, cancellationToken: ct));
        if (!same)
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM u9_procurement_read_page", transaction: tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return new(this, runId, cycleId, scopeKey, baseline, full, resume, hours);
    }

    public async Task<ProcurementCachedPage?> FindPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct)
    {
        if (cycle.Full && !cycle.Resuming) return null;
        await using var connection = await OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<ProcurementCachedPage>(new CommandDefinition("""
            SELECT payload AS Payload, checksum AS Checksum FROM u9_procurement_read_page
            WHERE query_key=@queryKey AND page_number=@page AND (@incremental OR cycle_id=@CycleId)
            """, new { queryKey, page, incremental = !cycle.Full, cycle.CycleId }, cancellationToken: ct));
    }

    // 命名锁之外再核对本次执行所有权。失去执行权的旧进程不能更新新一轮的页。
    public async Task TouchPageAsync(ProcurementReadCycle cycle, string queryKey, int page, byte[] checksum, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE u9_procurement_read_page p JOIN u9_procurement_read_cycle c ON c.id=1
            SET p.cycle_id=c.cycle_id
            WHERE p.query_key=@queryKey AND p.page_number=@page AND p.checksum=@checksum
                AND c.attempt_id=@RunId AND c.cycle_id=@CycleId AND c.completed=0
            """, new { queryKey, page, checksum, cycle.CycleId, cycle.RunId }, cancellationToken: ct));
    }

    public async Task SavePageAsync(ProcurementReadCycle cycle, string queryKey, int page, ProcurementCachedPage data, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO u9_procurement_read_page(query_key,page_number,cycle_id,payload,checksum)
            SELECT @queryKey,@page,@CycleId,@Payload,@Checksum FROM u9_procurement_read_cycle
            WHERE id=1 AND attempt_id=@RunId AND cycle_id=@CycleId AND completed=0
            ON DUPLICATE KEY UPDATE cycle_id=@CycleId,payload=@Payload,checksum=@Checksum
            """, new { queryKey, page, cycle.CycleId, cycle.RunId, data.Payload, data.Checksum }, cancellationToken: ct));
    }

    private static async Task CompleteReadAsync(MySqlConnection connection, MySqlTransaction tx, ProcurementReadCycle cycle,
        DateTimeOffset refreshedAt, CancellationToken ct)
    {
        var current = await connection.QuerySingleAsync<Guid?>(new CommandDefinition(
            "SELECT current_snapshot_run_id FROM u9_procurement_sync_setting WHERE id=1 FOR UPDATE", transaction: tx, cancellationToken: ct));
        if (current != cycle.Baseline || await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE u9_procurement_read_cycle SET completed=1,baseline_id=@RunId,
                last_full_at=IF(full_read,@refreshedAt,last_full_at)
            WHERE id=1 AND attempt_id=@RunId AND cycle_id=@CycleId AND completed=0 AND scope_key=@ScopeKey
            """, new { cycle.RunId, cycle.CycleId, cycle.ScopeKey, refreshedAt }, tx, cancellationToken: ct)) != 1)
            throw new PdmRuleException("采购同步批次或快照已变化，请刷新同步状态。");
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM u9_procurement_read_page WHERE cycle_id<>@CycleId", new { cycle.CycleId }, tx, cancellationToken: ct));
    }

    private static string? ProgressJson(U9ProcurementSyncRun run) =>
        run.SavedProgress is null ? null : JsonSerializer.Serialize(run.SavedProgress);
    private static U9ProcurementProgress? ReadProgress(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<U9ProcurementProgress>(json); }
        catch (JsonException) { return null; }
    }
}
