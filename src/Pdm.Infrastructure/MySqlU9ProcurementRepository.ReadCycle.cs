using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlU9ProcurementRepository
{
    // 按项目调度分开记账。失败、未提交的尝试和手动查询都不能推进复核时间。
    public async Task<DateTimeOffset?> LastCompletedReviewAsync(string trigger, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return Utc(await db.QueryFirstOrDefaultAsync<DateTime?>(new CommandDefinition("""
            SELECT started_at FROM u9_procurement_sync_run
            WHERE trigger_kind=@trigger AND status='Succeeded'
              AND JSON_EXTRACT(progress_json,'$.ReviewCompleted')=true
            ORDER BY started_at DESC LIMIT 1
            """, new { trigger }, cancellationToken: ct)));
    }

    public async Task<IReadOnlySet<string>> ReviewedOrderIdsAsync(string organization, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        // 有过人工退换货判定的行继续跟踪，含待判定和证据已变更的记录。
        var ids = await db.QueryAsync<string>(new CommandDefinition("""
            SELECT DISTINCT po_line_id FROM procurement_return_review WHERE organization_code=@organization
            """, new { organization }, cancellationToken: ct));
        return ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ReadState
    {
        public string ScopeKey { get; init; } = "";
        public Guid CycleId { get; init; }
        public Guid? BaselineId { get; init; }
        public bool Completed { get; init; }
        public bool FullRead { get; init; }
        public DateTime? LastFullAt { get; init; }
        public DateTime? CycleStartedAt { get; init; }
    }

    public async Task<ProcurementReadCycle> BeginReadAsync(Guid runId, string scopeKey, Guid? baseline,
        DateTimeOffset now, U9ProcurementSyncTuning tuning, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var current = await connection.QuerySingleAsync<Guid?>(new CommandDefinition(
            "SELECT current_snapshot_run_id FROM u9_procurement_sync_setting WHERE id=1 FOR UPDATE", transaction: tx, cancellationToken: ct));
        if (current != baseline) throw new PdmRuleException("采购快照已更新，请刷新同步状态。");
        var slot = tuning.ReadSlot;
        var previous = await connection.QuerySingleOrDefaultAsync<ReadState>(new CommandDefinition(
            """
            SELECT c.*,r.started_at AS CycleStartedAt FROM u9_procurement_read_cycle c
            LEFT JOIN u9_procurement_sync_run r ON r.id=c.cycle_id WHERE c.id=@slot FOR UPDATE
            """, new { slot }, tx, cancellationToken: ct));
        var same = previous?.ScopeKey == scopeKey;
        var lastFull = same ? previous!.LastFullAt : null;
        var hours = Math.Clamp(tuning.FullCheckHours, 1, 24 * 365);
        var full = !tuning.UseVersionIndex || !baseline.HasValue || !lastFull.HasValue ||
            now.UtcDateTime < lastFull || now.UtcDateTime - lastFull >= TimeSpan.FromHours(hours);
        var resume = tuning.Resume && same && !previous!.Completed && previous.FullRead == full && previous.BaselineId == baseline
            && previous.CycleStartedAt is { } start && now.UtcDateTime >= start && now.UtcDateTime - start < TimeSpan.FromHours(hours);
        var cycleId = resume ? previous!.CycleId : runId;
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO u9_procurement_read_cycle(id,scope_key,cycle_id,attempt_id,baseline_id,full_read,completed,last_full_at)
            VALUES(@slot,@scopeKey,@cycleId,@runId,@baseline,@full,0,@lastFull)
            ON DUPLICATE KEY UPDATE scope_key=@scopeKey,cycle_id=@cycleId,attempt_id=@runId,
                baseline_id=@baseline,full_read=@full,completed=0,last_full_at=@lastFull
            """, new { slot, scopeKey, cycleId, runId, baseline, full, lastFull }, tx, cancellationToken: ct));
        if (!same)
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM u9_procurement_read_page WHERE read_slot=@slot",
                new { slot }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return new(this, runId, cycleId, scopeKey, baseline, full, resume, hours)
        {
            Slot = slot, CheckpointsEnabled = tuning.Resume, DeferUnavailableBatches = true,
            StartedAt = resume ? new DateTimeOffset(DateTime.SpecifyKind(previous!.CycleStartedAt!.Value, DateTimeKind.Utc)) : now
        };
    }

    public async Task<ProcurementStoredPage?> FindPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct)
    {
        if (cycle.Full && !(cycle.Resuming && cycle.CheckpointsEnabled)) return null;
        await using var connection = await OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<ProcurementStoredPage>(new CommandDefinition("""
            SELECT cycle_id AS CycleId, payload AS Payload, checksum AS Checksum FROM u9_procurement_read_page
            WHERE read_slot=@Slot AND query_key=@queryKey AND page_number=@page
            """, new { queryKey, page, cycle.Slot }, cancellationToken: ct));
    }

    public async Task<ProcurementCachedPage?> FindCheckpointPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<ProcurementCachedPage>(new CommandDefinition("""
            SELECT payload AS Payload, checksum AS Checksum FROM u9_procurement_read_page
            WHERE read_slot=@Slot AND query_key=@queryKey AND page_number=@page AND cycle_id=@CycleId
            """, new { queryKey, page, cycle.CycleId, cycle.Slot }, cancellationToken: ct));
    }

    public async Task ResetCheckpointAsync(ProcurementReadCycle cycle, string queryKey, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE p FROM u9_procurement_read_page p JOIN u9_procurement_read_cycle c ON c.id=p.read_slot AND c.cycle_id=p.cycle_id
            WHERE p.query_key=@queryKey AND c.id=@Slot AND c.attempt_id=@RunId AND c.cycle_id=@CycleId AND c.completed=0
            """, new { queryKey, cycle.Slot, cycle.RunId, cycle.CycleId }, cancellationToken: ct));
    }

    public async Task ResetCheckpointsAsync(ProcurementReadCycle cycle, IReadOnlyCollection<string> queryKeys, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        foreach (var keys in queryKeys.Chunk(250))
            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE p FROM u9_procurement_read_page p JOIN u9_procurement_read_cycle c ON c.id=p.read_slot AND c.cycle_id=p.cycle_id
                WHERE p.query_key IN @keys AND c.id=@Slot AND c.attempt_id=@RunId AND c.cycle_id=@CycleId AND c.completed=0
                """, new { keys, cycle.Slot, cycle.RunId, cycle.CycleId }, cancellationToken: ct));
    }

    // 命名锁之外再核对本次执行所有权。失去执行权的旧进程不能更新新一轮的页。
    public async Task TouchPageAsync(ProcurementReadCycle cycle, string queryKey, int page, ProcurementStoredPage verified, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE u9_procurement_read_page p JOIN u9_procurement_read_cycle c ON c.id=p.read_slot
            SET p.cycle_id=c.cycle_id
            WHERE p.query_key=@queryKey AND p.page_number=@page AND p.checksum=@Checksum AND p.cycle_id=@owner
                AND c.scope_key=@ScopeKey AND c.baseline_id <=> @Baseline
                AND c.id=@Slot AND c.attempt_id=@RunId AND c.cycle_id=@CycleId AND c.completed=0
            """, new { queryKey, page, verified.Checksum, owner = verified.CycleId, cycle.ScopeKey, cycle.Baseline,
                cycle.CycleId, cycle.RunId, cycle.Slot }, cancellationToken: ct));
        if (updated != 1) throw new PdmRuleException("备料断点在核对期间发生变化，已保留原快照，请刷新同步状态。");
    }

    public async Task SavePageAsync(ProcurementReadCycle cycle, string queryKey, int page, ProcurementCachedPage data, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO u9_procurement_read_page(query_key,page_number,cycle_id,payload,checksum,read_slot)
            SELECT @queryKey,@page,@CycleId,@Payload,@Checksum,@Slot FROM u9_procurement_read_cycle
            WHERE id=@Slot AND attempt_id=@RunId AND cycle_id=@CycleId AND completed=0
            ON DUPLICATE KEY UPDATE cycle_id=@CycleId,payload=@Payload,checksum=@Checksum
            """, new { queryKey, page, cycle.CycleId, cycle.RunId, data.Payload, data.Checksum, cycle.Slot }, cancellationToken: ct));
    }

    private static async Task CompleteReadAsync(MySqlConnection connection, MySqlTransaction tx, ProcurementReadCycle cycle,
        DateTimeOffset refreshedAt, CancellationToken ct)
    {
        var current = await connection.QuerySingleAsync<Guid?>(new CommandDefinition(
            "SELECT current_snapshot_run_id FROM u9_procurement_sync_setting WHERE id=1 FOR UPDATE", transaction: tx, cancellationToken: ct));
        if (current != cycle.Baseline || await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE u9_procurement_read_cycle SET completed=1,baseline_id=@RunId,
                last_full_at=IF(full_read,@refreshedAt,last_full_at)
            WHERE id=@Slot AND attempt_id=@RunId AND cycle_id=@CycleId AND completed=0 AND scope_key=@ScopeKey
            """, new { cycle.RunId, cycle.CycleId, cycle.ScopeKey, refreshedAt, cycle.Slot }, tx, cancellationToken: ct)) != 1)
            throw new PdmRuleException("采购同步批次或快照已变化，请刷新同步状态。");
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM u9_procurement_read_page WHERE read_slot=@Slot AND cycle_id<>@CycleId",
            new { cycle.CycleId, cycle.Slot }, tx, cancellationToken: ct));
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
