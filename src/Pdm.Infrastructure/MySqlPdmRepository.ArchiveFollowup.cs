using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    // 复用队列时间索引区分普通租约与等待输入变更的任务。后者只有证据变化才可重新领取。
    private static readonly DateTime UnitWaitUntil = new(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private Task QueueDeferredBomAsync(System.Data.IDbConnection connection, System.Data.IDbTransaction transaction,
        ArchiveBatchFollowup work, CancellationToken ct) => connection.ExecuteAsync(new CommandDefinition("""
        INSERT INTO archive_batch_followup(batch_id,project_id,followup_json,next_attempt_at)
        VALUES(@BatchId,@ProjectId,@Json,@Now)
        """, new { work.Receipt.BatchId, work.Receipt.ProjectId, Json = JsonSerializer.Serialize(work, jsonOptions),
            Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: ct));

    public async Task<string?> FindArchiveBomWarningAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await connection.QueryFirstOrDefaultAsync<string>(new CommandDefinition("""
            SELECT JSON_UNQUOTE(JSON_EXTRACT(followup_json,'$.receipt.bomUpdateError')) FROM archive_batch_followup
            WHERE project_id=@projectId AND JSON_TYPE(JSON_EXTRACT(followup_json,'$.receipt.bomUpdateError'))='STRING'
            ORDER BY next_attempt_at DESC, batch_id LIMIT 1
            """, new { projectId }, cancellationToken: ct));
    }

    public async Task<ArchiveBomUnitWait?> FindArchiveBomUnitWaitAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var json = await connection.QueryFirstOrDefaultAsync<string>(new CommandDefinition("""
            SELECT JSON_EXTRACT(followup_json,'$.unitWait') FROM archive_batch_followup
            WHERE project_id=@projectId AND JSON_TYPE(JSON_EXTRACT(followup_json,'$.unitWait'))='OBJECT'
            ORDER BY next_attempt_at, batch_id LIMIT 1
            """, new { projectId }, cancellationToken: ct));
        return json is null ? null : JsonSerializer.Deserialize<ArchiveBomUnitWait>(json, jsonOptions);
    }

    private async Task<Guid[]> ChangedUnitInputsAsync(System.Data.IDbConnection connection, CancellationToken ct)
    {
        var settings = (await connection.QueryAsync<SystemSettingRow>(new CommandDefinition("""
            SELECT setting_key SettingKey,setting_value SettingValue FROM pdm_system_setting
            WHERE setting_key IN ('bom_unit_property','bom_property_mappings')
            """, cancellationToken: ct))).ToDictionary(row => row.SettingKey, row => row.SettingValue, StringComparer.OrdinalIgnoreCase);
        var property = BomPropertyMappingCatalog.Apply(new PdmSystemSettings("", "")
        {
            BomUnitProperty = ReadString(settings, "bom_unit_property", "单位"),
            BomPropertyMappings = ReadBomPropertyMappings(settings)
        }).BomUnitProperty;
        // 只取小段诊断和当前版本标识，不读取引用树、历史属性、图档或完整回执。
        var rows = await connection.QueryAsync<UnitWaitRow>(new CommandDefinition("""
            SELECT f.batch_id BatchId,JSON_EXTRACT(f.followup_json,'$.unitWait') Evidence,
                   s.id SnapshotId,s.sha256 SnapshotSha256,d.revision_label CurrentRevision,
                   v.id VersionId,v.revision_label SourceRevision,v.sha256 SourceSha256
            FROM archive_batch_followup f FORCE INDEX(ix_archive_followup_due)
            LEFT JOIN project_reference_root r ON r.project_id=f.project_id
            LEFT JOIN reference_snapshot s ON s.id=r.reference_snapshot_id AND s.project_id=f.project_id
            LEFT JOIN document d ON d.project_id=f.project_id
                AND d.id=UUID_TO_BIN(JSON_UNQUOTE(JSON_EXTRACT(f.followup_json,'$.unitWait.sourceDocumentId')))
            LEFT JOIN document_version v ON v.document_id=d.id
                AND v.id=UUID_TO_BIN(JSON_UNQUOTE(JSON_EXTRACT(f.followup_json,'$.unitWait.sourceVersionId')))
            WHERE f.next_attempt_at=@Parked
            """, new { Parked = UnitWaitUntil }, cancellationToken: ct));
        return rows.Where(row => row.Evidence is null || JsonSerializer.Deserialize<ArchiveBomUnitWait>(row.Evidence, jsonOptions)
            ?.Matches(row.SnapshotId, row.SnapshotSha256, property, row.VersionId, row.SourceRevision,
                row.SourceSha256, row.CurrentRevision) != true).Select(row => row.BatchId).ToArray();
    }

    private sealed class UnitWaitRow
    {
        public Guid BatchId { get; set; }
        public string? Evidence { get; set; }
        public Guid SnapshotId { get; set; }
        public string SnapshotSha256 { get; set; } = "";
        public Guid VersionId { get; set; }
        public string SourceRevision { get; set; } = "";
        public string CurrentRevision { get; set; } = "";
        public string SourceSha256 { get; set; } = "";
    }

    public async Task<IReadOnlyList<BomReleaseLock>> ListActiveBomLocksAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadBomLocksAsync(connection, [projectId], ct);
    }

    public async Task<IReadOnlyList<ReleasePackage>> ListActiveBomReviewsAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await ActiveReviewRowsAsync(connection, [projectId], ct, null);
        if (rows.Length == 0) return [];
        var tasks = (await connection.QueryAsync<ApprovalTaskRow>(new CommandDefinition(
            "SELECT * FROM approval_task WHERE release_package_id IN @Ids AND decision_value IS NULL ORDER BY step_order",
            new { Ids = rows.Select(r => r.Id).ToArray() }, cancellationToken: ct))).ToLookup(task => task.ReleasePackageId);
        return rows.Select(row => MapReleasePackage(row, tasks[row.Id])).ToArray();
    }

    private static async Task<IReadOnlyList<BomReleaseLock>> ReadBomLocksAsync(System.Data.IDbConnection connection,
        Guid[] projects, CancellationToken ct, System.Data.IDbTransaction? transaction = null) =>
        (await ActiveReviewRowsAsync(connection, projects, ct, transaction))
            .Select(row => BomReleaseLock.From(MapReleasePackage(row, []))).ToArray();

    private static async Task<ReleasePackageRow[]> ActiveReviewRowsAsync(System.Data.IDbConnection connection,
        Guid[] projects, CancellationToken ct, System.Data.IDbTransaction? transaction)
    {
        // Writers and submission lock the project first. Do not load historical package snapshots here.
        var lockRows = transaction is null ? "" : "FOR UPDATE";
        var rows = await connection.QueryAsync<ReleasePackageRow>(new CommandDefinition($"""
            SELECT id, project_id, state, release_scope, package_number, change_number, created_at,
                   standard_bom_version_id, non_standard_bom_version_id, electrical_bom_version_id,
                   selected_bom_item_ids_json, confirmed_removed_bom_item_ids_json,
                   standard_bom_snapshot_json, non_standard_bom_snapshot_json, mechanical_bom_snapshot_json, electrical_bom_snapshot_json
            FROM release_package WHERE project_id IN @Projects AND state IN @States
              AND release_scope NOT IN ('Nameplate','ElectricalDrawing') {lockRows}
            """, new { Projects = projects, States = BomReleaseLock.ActiveStates.Select(s => s.ToString()).ToArray() },
            transaction, cancellationToken: ct));
        return rows.OrderByDescending(row => row.CreatedAt).ToArray();
    }

    public async Task<IReadOnlyList<ArchiveBatchFollowup>> ListArchiveBatchFollowupsAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var eligible = (await connection.QueryAsync<(Guid ProjectId, int Parked)>(new CommandDefinition("""
            SELECT DISTINCT project_id, next_attempt_at=@Parked FROM archive_batch_followup FORCE INDEX(ix_archive_followup_due)
            WHERE next_attempt_at<=@Now OR next_attempt_at=@Parked
            """, new { Now = now, Parked = UnitWaitUntil }, cancellationToken: cancellationToken))).ToArray();
        if (eligible.Length == 0) return [];
        Guid[] wake = eligible.Any(x => x.Parked != 0) ? await ChangedUnitInputsAsync(connection, cancellationToken) : [];
        if (wake.Length == 0 && eligible.All(x => x.Parked != 0)) return [];
        var due = eligible.Select(x => x.ProjectId).Distinct().ToArray();
        var wakeFilter = wake.Length == 0 ? "" : " OR (f.next_attempt_at=@Parked AND f.batch_id IN @Wake)";
        // 新批次始终有机会合并未锁定行。只跳过已明确等待且所有冲突包均在途的批次。
        // 任一包结束就按当前快照复算，重新确定仍需等待的发布包，不轮询大体积审批快照。
        var activeIds = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT id FROM release_package WHERE project_id IN @Projects AND state IN @States
            """, new { Projects = due, States = BomReleaseLock.ActiveStates.Select(value => value.ToString()).ToArray() },
            cancellationToken: cancellationToken))).ToArray();
        var waitFilter = activeIds.Length == 0 ? "" : """
             AND NOT COALESCE(JSON_CONTAINS(CAST(@ActiveIds AS JSON),
                 JSON_EXTRACT(f.followup_json, '$.releaseWait.packageIds')), 0)
            """;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var rows = await connection.QueryAsync<string>(new CommandDefinition(
            $"""
            SELECT f.followup_json FROM archive_batch_followup f FORCE INDEX(ix_archive_followup_due)
            WHERE (f.next_attempt_at<=@Now {wakeFilter}) {waitFilter}
            ORDER BY f.next_attempt_at LIMIT @Limit FOR UPDATE SKIP LOCKED
            """, new { Now = now, ActiveIds = JsonSerializer.Serialize(activeIds), Parked = UnitWaitUntil, Wake = wake, Limit = Math.Clamp(limit, 1, 20) }, transaction, cancellationToken: cancellationToken));
        var next = timeProvider.GetUtcNow().AddMinutes(5);
        var claimedUntil = next.AddTicks(-(next.Ticks % 10)); // DATETIME(6)
        var work = rows.Select(json => JsonSerializer.Deserialize<ArchiveBatchFollowup>(json, jsonOptions)! with { ClaimedUntil = claimedUntil }).ToArray();
        if (work.Length > 0)
            await connection.ExecuteAsync(new CommandDefinition("UPDATE archive_batch_followup SET next_attempt_at=@Next WHERE batch_id IN @Ids",
                new { Ids = work.Select(item => item.Receipt.BatchId).ToArray(), Next = claimedUntil.UtcDateTime },
                transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return work;
    }

    public async Task FinishArchiveBomFollowupsAsync(IReadOnlyList<ArchiveBatchFollowup> work, ArchiveBomUnitWait? wait, CancellationToken ct,
        ArchiveBomReleaseWait? releaseWait = null)
    {
        ct.ThrowIfCancellationRequested();
        if (work.Count == 0) return;
        var leases = work.ToDictionary(item => item.Receipt.BatchId, item => item.ClaimedUntil?.UtcDateTime);
        await using var connection = await OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // 租约到期后被其他工作器再次领取的批次，旧结果不能覆盖新诊断或删除新任务。
        var rows = await connection.QueryAsync<(Guid Id, DateTime NextAttempt, Guid? Receipt)>(new CommandDefinition("""
            SELECT f.batch_id, f.next_attempt_at, r.batch_id FROM archive_batch_followup f
            LEFT JOIN archive_batch_receipt r ON r.batch_id=f.batch_id
            WHERE f.batch_id IN @Ids ORDER BY f.batch_id FOR UPDATE
            """, new { Ids = leases.Keys.ToArray() }, tx, cancellationToken: ct));
        var active = rows.Where(row => leases[row.Id] is not DateTime lease || lease == row.NextAttempt).ToArray();
        var standalone = work.Where(item => item.ReconciliationOnly).Select(item => item.Receipt.BatchId).ToHashSet();
        if (active.Any(row => row.Receipt is null && !standalone.Contains(row.Id))) throw new PdmConflictException("存档回执待核对，已保留后续任务。");
        var ids = active.Select(row => row.Id).ToArray();
        if (ids.Length == 0) return;
        if (wait is null && releaseWait is null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE archive_batch_receipt SET result_json=JSON_REMOVE(JSON_SET(result_json,'$.followupPending',CAST('false' AS JSON)),'$.bomUpdateError')
                WHERE batch_id IN @Ids
                """, new { Ids = ids }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM archive_batch_followup WHERE batch_id IN @Ids",
                new { Ids = ids }, tx, cancellationToken: ct));
        }
        else
        {
            var message = wait?.Message ?? releaseWait!.Message;
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE archive_batch_receipt SET result_json=JSON_SET(result_json,'$.followupPending',CAST('true' AS JSON),'$.bomUpdateError',@Message)
                WHERE batch_id IN @Ids
                """, new { Ids = ids, Message = message }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE archive_batch_followup SET next_attempt_at=@Next,
                    followup_json=JSON_SET(followup_json,'$.unitWait',CAST(@Unit AS JSON),
                        '$.releaseWait',CAST(@Release AS JSON),'$.receipt.bomUpdateError',@Message)
                WHERE batch_id IN @Ids
                """, new { Ids = ids, Next = wait is null ? timeProvider.GetUtcNow().UtcDateTime : UnitWaitUntil,
                    Unit = JsonSerializer.Serialize(wait,jsonOptions), Release = JsonSerializer.Serialize(releaseWait,jsonOptions),
                    Message = message }, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
    }

    public async Task MarkArchiveHandoffsCompleteAsync(Guid batchId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE archive_batch_followup SET followup_json=JSON_SET(followup_json,'$.handoffsComplete',CAST('true' AS JSON))
            WHERE batch_id=@Id
            """, new { Id = batchId }, cancellationToken: ct));
    }

    public async Task CompleteArchiveBatchFollowupAsync(Guid batchId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE archive_batch_receipt SET result_json=JSON_REMOVE(JSON_SET(result_json,'$.followupPending',CAST('false' AS JSON)),'$.bomUpdateError') WHERE batch_id=@Id",
            new { Id = batchId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM archive_batch_followup WHERE batch_id=@Id", new { Id = batchId }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }
}
