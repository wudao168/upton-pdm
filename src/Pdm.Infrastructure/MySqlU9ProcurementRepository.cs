using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlU9ProcurementRepository : IU9ProcurementRepository, IProcurementReadStore
{
    private readonly string connectionString;

    private readonly int snapshotBatchSize;

    public MySqlU9ProcurementRepository(IOptions<PdmDatabaseOptions> options, U9ProcurementSyncTuning? tuning = null)
    {
        snapshotBatchSize = Math.Clamp((tuning ?? new()).SnapshotBatchSize, 1, 200);
        connectionString = options.Value.ConnectionString;
        if (string.IsNullOrWhiteSpace(connectionString)) throw new InvalidOperationException("PLM MySQL连接字符串未配置。 ");
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public async Task<IReadOnlyList<ProcurementReturnReview>> ListReturnReviewsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var reviews = await connection.QueryAsync<ReturnReviewRow>(new CommandDefinition("""
            SELECT r.* FROM procurement_return_review r
            INNER JOIN (
                SELECT MAX(sequence_no) AS latest FROM procurement_return_review
                WHERE project_id=@ProjectId GROUP BY organization_code, material_code, po_line_id
            ) selected ON selected.latest=r.sequence_no
            """, new { ProjectId = projectId }, cancellationToken: cancellationToken));
        return reviews.Select(row => new ProcurementReturnReview(row.Id, row.ProjectId, row.OrganizationCode,
            row.MaterialCode, row.PoLineId, row.EvidenceKey, row.Status, row.ReturnedQuantity, row.ConfirmedReplacementQuantity,
            row.Note, row.ReviewedBy, Utc(row.ReviewedAt))).ToArray();
    }

    public async Task<bool> SaveReturnReviewAsync(ProcurementReturnReview review, Guid? expectedReviewId, Guid snapshotRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // 与采购快照切换锁定同一行，首次登记时也不能让两个请求同时通过版本校验。
        var current = await connection.QuerySingleAsync<Guid?>(new CommandDefinition(
            "SELECT current_snapshot_run_id FROM u9_procurement_sync_setting WHERE id=1 FOR UPDATE",
            transaction: transaction, cancellationToken: cancellationToken));
        if (current != snapshotRunId) return false;
        var latest = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM procurement_return_review
            WHERE project_id=@ProjectId AND organization_code=@OrganizationCode
              AND material_code=@MaterialCode AND po_line_id=@PoLineId
            ORDER BY sequence_no DESC LIMIT 1 FOR UPDATE
            """, review, transaction, cancellationToken: cancellationToken));
        if (latest != expectedReviewId) return false;
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO procurement_return_review(
                    id,project_id,organization_code,material_code,po_line_id,snapshot_run_id,evidence_key,
                    status,returned_quantity,confirmed_replacement_quantity,note,reviewed_by,reviewed_at)
                VALUES(@Id,@ProjectId,@OrganizationCode,@MaterialCode,@PoLineId,@SnapshotRunId,@EvidenceKey,
                    @Status,@ReturnedQuantity,@ConfirmedReplacementQuantity,@Note,@ReviewedBy,@ReviewedAt)
                """, new
                {
                    review.Id, review.ProjectId, review.OrganizationCode, review.MaterialCode, review.PoLineId,
                    SnapshotRunId = snapshotRunId, review.EvidenceKey, review.Status, review.ReturnedQuantity,
                    review.ConfirmedReplacementQuantity, review.Note, review.ReviewedBy, ReviewedAt = review.ReviewedAt.UtcDateTime
                }, transaction, cancellationToken: cancellationToken));
        }
        catch (MySqlException ex) when (ex.Number == 1062) { return false; }
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    public async Task<U9ProcurementSyncSettings> GetSettingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleAsync<SettingsRow>(new CommandDefinition(
            "SELECT * FROM u9_procurement_sync_setting WHERE id=1", cancellationToken: cancellationToken));
        return MapSettings(row);
    }

    public async Task<U9ProcurementSyncSettings> SaveSettingsAsync(U9ProcurementSyncSettings settings, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE u9_procurement_sync_setting
            SET auto_sync_enabled=@AutoSyncEnabled,
                sync_interval_minutes=@SyncIntervalMinutes,
                query_path=@QueryPath,
                updated_by=@UpdatedBy,
                updated_at=@UpdatedAt
            WHERE id=1
            """, settings, cancellationToken: cancellationToken));
        return await GetSettingsAsync(cancellationToken);
    }

    public async Task<U9ProcurementSyncRun?> GetLatestRunAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QueryFirstOrDefaultAsync<RunRow>(new CommandDefinition(
            """
            SELECT latest.*, active.completed_at AS snapshot_at
            FROM u9_procurement_sync_run latest
            LEFT JOIN u9_procurement_sync_setting setting ON setting.id=1
            LEFT JOIN u9_procurement_sync_run active ON active.id=setting.current_snapshot_run_id AND active.status='Succeeded'
            ORDER BY latest.started_at DESC LIMIT 1
            """, cancellationToken: cancellationToken));
        return row is null ? null : MapRun(row);
    }

    public async Task<IReadOnlyList<U9ProcurementSyncRun>> ListRunsAsync(string? trigger, int limit, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var result = await connection.QueryAsync<RunRow>(new CommandDefinition("""
            SELECT run.*, NULL AS snapshot_at FROM u9_procurement_sync_run run
            WHERE (@trigger IS NULL OR trigger_kind=@trigger)
            ORDER BY started_at DESC LIMIT @limit
            """, new { trigger, limit = Math.Clamp(limit, 1, 100) }, cancellationToken: ct));
        return result.Select(MapRun).ToArray();
    }

    public async Task<DateTimeOffset?> LastDocumentCheckAsync(string trigger, int band, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var result = await connection.QueryFirstOrDefaultAsync<DateTime?>(new CommandDefinition("""
            SELECT started_at FROM u9_procurement_sync_run
            WHERE trigger_kind=@trigger AND status='Succeeded' AND document_band>=@band
            ORDER BY started_at DESC LIMIT 1
            """, new { trigger, band }, cancellationToken: ct));
        return Utc(result);
    }

    public async Task<U9ProcurementSyncRun> SaveRunAsync(U9ProcurementSyncRun run, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        if (run.Status is U9InventorySyncStatus.Failed or U9InventorySyncStatus.Interrupted)
        {
            // 提交回执丢失时，不能将已经成功切换的批次覆盖为失败。
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE u9_procurement_sync_run SET status=@Status,last_error=@LastError,completed_at=@CompletedAt,progress_json=@Progress
                WHERE id=@Id AND status='Running'
                """, new { run.Id, Status = run.Status.ToString(), run.LastError, run.CompletedAt, Progress = ProgressJson(run) }, cancellationToken: cancellationToken));
            return run;
        }
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO u9_procurement_sync_run(
                id,trigger_kind,status,source_row_count,stored_row_count,project_count,last_error,started_at,completed_at,document_band)
            VALUES(@Id,@TriggerKind,@Status,@SourceRowCount,@StoredRowCount,@ProjectCount,@LastError,@StartedAt,@CompletedAt,@DocumentBand)
            ON DUPLICATE KEY UPDATE
                status=VALUES(status),source_row_count=VALUES(source_row_count),stored_row_count=VALUES(stored_row_count),
                project_count=VALUES(project_count),last_error=VALUES(last_error),completed_at=VALUES(completed_at)
            """, new
        {
            run.Id,
            run.TriggerKind,
            Status = run.Status.ToString(),
            run.SourceRowCount,
            run.StoredRowCount,
            run.ProjectCount,
            run.LastError,
            run.StartedAt,
            run.CompletedAt,
            run.DocumentBand
        }, cancellationToken: cancellationToken));
        return run;
    }

    // 列名与取值成对维护。只有固定列名和参数占位符进入 SQL，所有业务数据按原类型绑定。
    private static readonly (string Column, Func<U9ProcurementSourceRow, object?> Value)[] SnapshotFields =
    [
        ("organization_code", row => row.OrganizationCode.Trim()),
        ("record_kind", row => row.RecordKind.Trim()),
        ("line_id", row => row.LineId.Trim()),
        ("source_pr_line_id", row => Clean(row.SourcePrLineId)),
        ("source_po_line_id", row => Clean(row.SourcePoLineId)),
        ("document_number", row => row.DocumentNumber.Trim()),
        ("line_number", row => row.LineNumber),
        ("line_status", row => row.LineStatus),
        ("is_canceled", row => row.IsCanceled),
        ("business_date", row => row.BusinessDate),
        ("source_created_at", row => row.SourceCreatedAt),
        ("buyer_name", row => Clean(row.BuyerName)),
        ("movement_date", row => row.MovementDate),
        ("movement_quantity", row => row.MovementQuantity),
        ("movement_unit", row => Clean(row.MovementUnit)),
        ("material_code", row => row.MaterialCode.Trim()),
        ("item_name", row => row.ItemName.Trim()),
        ("specification", row => Clean(row.Specification)),
        ("brand", row => Clean(row.Brand)),
        ("project_code", row => Clean(row.ProjectCode)),
        ("project_name", row => Clean(row.ProjectName)),
        ("subproject", row => Clean(row.Subproject)),
        ("requested_quantity", row => row.RequestedQuantity),
        ("approved_quantity", row => row.ApprovedQuantity),
        ("purchase_quantity", row => row.PurchaseQuantity),
        ("arrived_quantity", row => row.ArrivedQuantity),
        ("purchase_remark", row => Clean(row.PurchaseRemark)),
        ("delivery_date", row => row.DeliveryDate),
        ("latest_delivery_date", row => row.LatestDeliveryDate),
        ("order_net_amount", row => row.OrderNetAmount)
    ];

    private static async Task InsertSnapshotBatchAsync(MySqlConnection connection, MySqlTransaction transaction, Guid runId,
        DateTimeOffset refreshedAt, U9ProcurementSourceRow[] rows, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@refreshed", refreshedAt);
        var groups = new string[rows.Length];
        var parameters = new string[SnapshotFields.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            for (var j = 0; j < SnapshotFields.Length; j++)
            {
                var name = $"@v{i}_{j}";
                command.Parameters.AddWithValue(name, SnapshotFields[j].Value(rows[i]) ?? DBNull.Value);
                parameters[j] = name;
            }
            groups[i] = $"(@run,@refreshed,{string.Join(',', parameters)})";
        }
        command.CommandText = $"INSERT INTO u9_procurement_snapshot(snapshot_run_id,refreshed_at,{string.Join(',', SnapshotFields.Select(f => f.Column))}) VALUES {string.Join(',', groups)}";
        if (await command.ExecuteNonQueryAsync(ct) != rows.Length)
            throw new PdmRuleException("采购同步明细写入不完整，已保留上次采购快照。");
    }

    public async Task<IReadOnlyList<U9ProcurementSnapshotRow>> ReadIssuedBaselineAsync(Guid baseline, string organization,
        string kind, string[] lineIds, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<SnapshotRow>(new CommandDefinition("""
            SELECT * FROM u9_procurement_snapshot
            WHERE snapshot_run_id=@baseline AND organization_code=@organization AND record_kind=@kind AND line_id IN @lineIds
            """, new { baseline, organization, kind, lineIds }, cancellationToken: ct));
        return rows.Select(MapSnapshot).ToArray();
    }

    private static async Task RetainIssuedAsync(MySqlConnection connection, MySqlTransaction transaction, Guid runId,
        U9ProcurementSyncRun? completion, U9ProcurementSourceRow[] rows, CancellationToken ct)
    {
        if (completion?.ReadCycle is not { Full: false, Baseline: Guid baseline, Slot: 2 or 3 } ||
            completion.TriggerKind is not ("ScheduledActive" or "ScheduledOrdinary") ||
            rows.Any(row => row.RetainFromSnapshot != baseline))
            throw new PdmRuleException("已出库明细的快照基线不一致，已保留原快照。");
        // CompleteReadAsync 已锁定当前基线。直接变更快照归属，保留行和原刷新时间。
        // 请购例外：后续保留范围外项目时仍要用旧请购识别没有项目号的旧采购行。
        var columns = string.Join(',', SnapshotFields.Select(field => field.Column));
        var copyPr = $"""
            INSERT INTO u9_procurement_snapshot(snapshot_run_id,refreshed_at,{columns})
            SELECT @runId,refreshed_at,{columns} FROM u9_procurement_snapshot
            """;
        const string move = "UPDATE u9_procurement_snapshot SET snapshot_run_id=@runId";
        const string filter = " WHERE snapshot_run_id=@baseline AND organization_code=@OrganizationCode AND record_kind=@RecordKind AND line_id IN @ids";
        foreach (var group in rows.GroupBy(row => (row.OrganizationCode, row.RecordKind)))
        foreach (var ids in group.Select(row => row.LineId).Chunk(1000))
        {
            var operation = group.Key.RecordKind == U9ProcurementRecordKinds.PurchaseRequisition ? copyPr : move;
            var count = await connection.ExecuteAsync(new CommandDefinition(operation + filter,
                new { runId, baseline, group.Key.OrganizationCode, group.Key.RecordKind, ids }, transaction, cancellationToken: ct));
            if (count != ids.Length) throw new PdmRuleException("已出库明细复用数量不一致，已保留原快照。");
        }
    }

    public async Task ReplaceSnapshotAsync(
        Guid snapshotRunId,
        IReadOnlyList<U9ProcurementSourceRow> rows,
        DateTimeOffset refreshedAt,
        CancellationToken cancellationToken,
        U9ProcurementSyncRun? completion = null)
    {
        if (completion is not null && (completion.Id != snapshotRunId || completion.Status != U9InventorySyncStatus.Succeeded))
            throw new PdmRuleException("采购同步批次与快照不一致，请刷新后核对同步状态。");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var values = rows
                .Where(row => !string.IsNullOrWhiteSpace(row.LineId)
                    && !string.IsNullOrWhiteSpace(row.MaterialCode)
                    && !string.IsNullOrWhiteSpace(row.DocumentNumber))
                .GroupBy(row => (row.OrganizationCode.Trim().ToUpperInvariant(), row.RecordKind, row.LineId.Trim().ToUpperInvariant()))
                .Select(group => group.Last()).ToArray();
            if (completion?.ReadCycle is { } cycle)
            {
                if (cycle.RunId != snapshotRunId || values.Length != rows.Count || completion.StoredRowCount != values.Length)
                    throw new PdmRuleException("采购同步明细核对不一致，已保留上次采购快照。");
                await CompleteReadAsync(connection, transaction, cycle, refreshedAt, cancellationToken);
            }
            var retained = values.Where(row => row.RetainFromSnapshot.HasValue).ToArray();
            if (retained.Length > 0)
                await RetainIssuedAsync(connection, transaction, snapshotRunId, completion, retained, cancellationToken);
            foreach (var batch in values.Where(row => !row.RetainFromSnapshot.HasValue).Chunk(snapshotBatchSize))
                await InsertSnapshotBatchAsync(connection, transaction, snapshotRunId, refreshedAt, batch, cancellationToken);
            if (completion?.RefreshScope is { } scope)
                await RetainPreviousProjectsAsync(connection, transaction, snapshotRunId, scope, cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE u9_procurement_sync_setting SET current_snapshot_run_id=@SnapshotRunId WHERE id=1",
                new { SnapshotRunId = snapshotRunId }, transaction, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM u9_procurement_snapshot WHERE snapshot_run_id<>@SnapshotRunId",
                new { SnapshotRunId = snapshotRunId }, transaction, cancellationToken: cancellationToken));
            if (completion is not null)
            {
                var completed = await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE u9_procurement_sync_run
                    SET status='Succeeded',source_row_count=@SourceRowCount,stored_row_count=@StoredRowCount,
                        project_count=@ProjectCount,last_error=NULL,completed_at=@CompletedAt,progress_json=@Progress,
                        document_band=@DocumentBand
                    WHERE id=@Id AND status='Running'
                    """, new { completion.Id, completion.SourceRowCount, StoredRowCount = values.Length, completion.ProjectCount,
                        completion.CompletedAt, completion.DocumentBand, Progress = ProgressJson(completion) }, transaction, cancellationToken: cancellationToken));
                if (completed != 1) throw new PdmRuleException("采购同步批次已变更，请刷新后核对同步状态。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task RetainPreviousProjectsAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid runId, ProcurementSyncScope scope, CancellationToken ct)
    {
        var args = new
        {
            runId, scope.Organization, scope.Codes, scope.TrackOpen,
            From = scope.From?.ToDateTime(TimeOnly.MinValue).AddHours(-8)
        };
        const string sameLine = """
            incoming.organization_code=old.organization_code AND incoming.line_id=old.line_id
            AND (incoming.record_kind=old.record_kind OR
                (incoming.record_kind IN ('ISSUE','DIRECT') AND old.record_kind IN ('ISSUE','DIRECT')))
            """;
        const string oldFrozen = """
            @From IS NOT NULL AND COALESCE(old.business_date,old.movement_date,old.source_created_at)<@From
            AND NOT (@TrackOpen AND NOT old.is_canceled AND
                ((old.record_kind='PR' AND old.line_status BETWEEN 0 AND 2) OR
                 (old.record_kind='PO' AND (old.line_status IN (0,1) OR
                     (old.line_status=2 AND old.purchase_quantity>old.arrived_quantity)))))
            """;
        if (scope.From.HasValue)
            await connection.ExecuteAsync(new CommandDefinition($"""
                DELETE incoming FROM u9_procurement_snapshot incoming
                JOIN u9_procurement_sync_setting setting ON setting.id=1
                JOIN u9_procurement_snapshot old ON old.snapshot_run_id=setting.current_snapshot_run_id AND ({sameLine})
                WHERE incoming.snapshot_run_id=@runId AND ({oldFrozen})
                    AND COALESCE(incoming.business_date,incoming.movement_date,incoming.source_created_at)<@From
                """, args, transaction, cancellationToken: ct));

        var columns = string.Join(',', SnapshotFields.Select(field => field.Column));
        var previous = string.Join(',', SnapshotFields.Select(field => "old." + field.Column));
        await connection.ExecuteAsync(new CommandDefinition($"""
            INSERT INTO u9_procurement_snapshot(snapshot_run_id,refreshed_at,{columns})
            SELECT @runId,old.refreshed_at,{previous}
            FROM u9_procurement_sync_setting setting
            JOIN u9_procurement_snapshot old ON old.snapshot_run_id=setting.current_snapshot_run_id
            LEFT JOIN u9_procurement_snapshot incoming ON incoming.snapshot_run_id=@runId AND ({sameLine})
            WHERE setting.id=1 AND incoming.line_id IS NULL AND
                (old.organization_code<>@Organization OR ({oldFrozen}) OR
                  (COALESCE(old.project_code,'') NOT IN @Codes AND COALESCE(old.subproject,'') NOT IN @Codes
                   AND NOT (old.record_kind='PO' AND EXISTS (
                    SELECT 1 FROM u9_procurement_snapshot pr WHERE pr.snapshot_run_id=old.snapshot_run_id
                      AND pr.record_kind='PR' AND pr.organization_code=old.organization_code AND pr.line_id=old.source_pr_line_id
                      AND (pr.project_code IN @Codes OR pr.subproject IN @Codes)))))
            """, args, transaction, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<U9ProcurementSnapshotRow>> ListForProjectAsync(
        string rootProjectCode,
        string? subprojectCode,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var parameters = new
        {
            RootProjectCode = rootProjectCode.Trim(),
            SubprojectCode = Clean(subprojectCode)
        };
        const string projectMatch = """
            ((@SubprojectCode IS NULL
                AND snapshot.project_code=@RootProjectCode
                AND COALESCE(snapshot.subproject,'')='')
             OR (@SubprojectCode IS NOT NULL
                AND ((snapshot.project_code=@RootProjectCode AND snapshot.subproject=@SubprojectCode)
                     OR snapshot.project_code=@SubprojectCode)))
            """;
        var rows = await connection.QueryAsync<SnapshotRow>(new CommandDefinition("""
            SELECT snapshot.*
            FROM u9_procurement_snapshot snapshot
            INNER JOIN u9_procurement_sync_setting setting
                ON setting.id=1 AND setting.current_snapshot_run_id=snapshot.snapshot_run_id
            WHERE
            """ + projectMatch + """
              OR (snapshot.record_kind IN ('RCV','ISSUE','MISC','TRANSFER','DIRECT') AND @SubprojectCode IS NOT NULL
                  AND COALESCE(snapshot.project_code,'')='' AND snapshot.subproject=@SubprojectCode)
              OR (snapshot.record_kind='PO' AND snapshot.source_pr_line_id IN (
                    SELECT requisition.line_id
                    FROM u9_procurement_snapshot requisition
                    WHERE requisition.snapshot_run_id=snapshot.snapshot_run_id
                      AND requisition.organization_code=snapshot.organization_code
                      AND requisition.record_kind='PR'
                      AND
            """ + projectMatch.Replace("snapshot.", "requisition.", StringComparison.Ordinal) + """
              ))
            ORDER BY snapshot.record_kind,snapshot.document_number,snapshot.line_number
            """, parameters, cancellationToken: cancellationToken));
        return rows.Select(MapSnapshot).ToArray();
    }

    private async Task<MySqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static DateTimeOffset? Utc(DateTime? value) => value is null ? null : Utc(value.Value);
    private static U9ProcurementSyncSettings MapSettings(SettingsRow row) => new(
        row.AutoSyncEnabled, row.SyncIntervalMinutes, row.QueryPath, row.CurrentSnapshotRunId, row.UpdatedBy, Utc(row.UpdatedAt));
    private static U9ProcurementSyncRun MapRun(RunRow row) => new(
        row.Id, row.TriggerKind, Enum.Parse<U9InventorySyncStatus>(row.Status), row.SourceRowCount,
        row.StoredRowCount, row.ProjectCount, row.LastError, Utc(row.StartedAt), Utc(row.CompletedAt))
        { SnapshotAt = Utc(row.SnapshotAt), SavedProgress = ReadProgress(row.ProgressJson), DocumentBand = row.DocumentBand };
    private static U9ProcurementSnapshotRow MapSnapshot(SnapshotRow row) => new(
        row.SnapshotRunId, row.OrganizationCode, row.RecordKind, row.LineId, row.SourcePrLineId,
        row.DocumentNumber, row.LineNumber, row.LineStatus, row.IsCanceled, Utc(row.BusinessDate),
        row.MaterialCode, row.ItemName, row.Specification, row.Brand, row.ProjectCode, row.ProjectName,
        row.Subproject, row.RequestedQuantity, row.ApprovedQuantity, row.PurchaseQuantity, row.ArrivedQuantity,
        row.PurchaseRemark, Utc(row.DeliveryDate), Utc(row.LatestDeliveryDate), Utc(row.RefreshedAt))
    {
        SourceCreatedAt = Utc(row.SourceCreatedAt),
        BuyerName = row.BuyerName,
        MovementDate = Utc(row.MovementDate),
        MovementQuantity = row.MovementQuantity,
        MovementUnit = row.MovementUnit,
        OrderNetAmount = row.OrderNetAmount,
        SourcePoLineId = row.SourcePoLineId
    };

    private sealed class ReturnReviewRow
    {
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public string OrganizationCode { get; init; } = string.Empty;
        public string MaterialCode { get; init; } = string.Empty;
        public string PoLineId { get; init; } = string.Empty;
        public string EvidenceKey { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public decimal ReturnedQuantity { get; init; }
        public decimal ConfirmedReplacementQuantity { get; init; }
        public string Note { get; init; } = string.Empty;
        public string ReviewedBy { get; init; } = string.Empty;
        public DateTime ReviewedAt { get; init; }
    }

    private sealed class SettingsRow
    {
        public bool AutoSyncEnabled { get; init; }
        public int SyncIntervalMinutes { get; init; }
        public string QueryPath { get; init; } = string.Empty;
        public Guid? CurrentSnapshotRunId { get; init; }
        public string? UpdatedBy { get; init; }
        public DateTime? UpdatedAt { get; init; }
    }

    private sealed class RunRow
    {
        public Guid Id { get; init; }
        public string TriggerKind { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public int SourceRowCount { get; init; }
        public int StoredRowCount { get; init; }
        public int ProjectCount { get; init; }
        public string? LastError { get; init; }
        public DateTime StartedAt { get; init; }
        public DateTime? CompletedAt { get; init; }
        public DateTime? SnapshotAt { get; init; }
        public string? ProgressJson { get; init; }
        public int DocumentBand { get; init; }
    }

    private sealed class SnapshotRow
    {
        public Guid SnapshotRunId { get; init; }
        public string OrganizationCode { get; init; } = string.Empty;
        public string RecordKind { get; init; } = string.Empty;
        public string LineId { get; init; } = string.Empty;
        public string? SourcePrLineId { get; init; }
        public decimal? OrderNetAmount { get; init; }
        public string? SourcePoLineId { get; init; }
        public string DocumentNumber { get; init; } = string.Empty;
        public int LineNumber { get; init; }
        public int LineStatus { get; init; }
        public bool IsCanceled { get; init; }
        public DateTime? BusinessDate { get; init; }
        public DateTime? SourceCreatedAt { get; init; }
        public string? BuyerName { get; init; }
        public DateTime? MovementDate { get; init; }
        public decimal? MovementQuantity { get; init; }
        public string? MovementUnit { get; init; }
        public string MaterialCode { get; init; } = string.Empty;
        public string ItemName { get; init; } = string.Empty;
        public string? Specification { get; init; }
        public string? Brand { get; init; }
        public string? ProjectCode { get; init; }
        public string? ProjectName { get; init; }
        public string? Subproject { get; init; }
        public decimal RequestedQuantity { get; init; }
        public decimal ApprovedQuantity { get; init; }
        public decimal PurchaseQuantity { get; init; }
        public decimal ArrivedQuantity { get; init; }
        public string? PurchaseRemark { get; init; }
        public DateTime? DeliveryDate { get; init; }
        public DateTime? LatestDeliveryDate { get; init; }
        public DateTime RefreshedAt { get; init; }
    }
}
