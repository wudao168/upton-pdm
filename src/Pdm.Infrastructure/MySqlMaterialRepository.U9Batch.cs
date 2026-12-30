using System.Text;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlMaterialRepository
{
    // Retry acquiring a connection before any transaction starts. A lost COMMIT response must never replay a batch.
    private async Task<MySqlConnection> OpenSyncAsync(CancellationToken ct)
    {
        for (var retry = 0; ; retry++)
        {
            try { return await OpenAsync(ct); }
            catch (MySqlException ex) when (retry < 2 && (ex.IsTransient || ex.InnerException is TimeoutException))
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << retry), ct);
            }
        }
    }

    public async Task<IReadOnlyList<U9SyncMarker>> ListU9SyncMarkersAsync(
        string category, string scope, Guid? cycle, CancellationToken ct)
    {
        await using var connection = await OpenSyncAsync(ct);
        var rows = await connection.QueryAsync<(string Code, string Version, bool Conflict)>(new CommandDefinition("""
            SELECT s.material_code, s.source_version, m.u9_reconciliation_message IS NOT NULL
            FROM u9_material_sync_marker s JOIN material_master m ON m.id=s.material_id
            WHERE s.category_code=@category AND s.scope_key=@scope AND s.source_version IS NOT NULL
              AND (@cycle IS NULL OR s.cycle_id=@cycle) AND s.issue IS NULL
              AND m.row_version=s.row_version AND m.is_archived=s.is_archived AND m.material_code=s.material_code
              AND m.u9_reconciled_at=s.checked_at AND m.last_u9_synced_at=s.checked_at
            """, new { category, scope, cycle }, cancellationToken: ct, commandTimeout: 120));
        return rows.Select(r => new U9SyncMarker(r.Code, r.Version, r.Conflict)).ToArray();
    }

    // Only fixed SQL fragments are passed here. Each value, including the material code, is a separate parameter.
    private static async Task WriteRowsAsync<T>(MySqlTransaction transaction, string insert, IEnumerable<T> rows,
        Func<T,object?[]> values, string suffix, CancellationToken ct)
    {
        using var command = new MySqlCommand { Connection = transaction.Connection, Transaction = transaction };
        var sql = new StringBuilder(insert);
        foreach (var row in rows)
        {
            sql.Append(command.Parameters.Count == 0 ? " VALUES (" : ",(");
            var start = command.Parameters.Count;
            foreach (var value in values(row))
            {
                if (command.Parameters.Count != start) sql.Append(',');
                var key = "@p" + command.Parameters.Count;
                command.Parameters.AddWithValue(key, value ?? DBNull.Value);
                sql.Append(key);
            }
            sql.Append(')');
        }
        if (command.Parameters.Count == 0) return;
        command.CommandText = sql.Append(' ').Append(suffix).ToString();
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<U9BatchResult> ApplyU9BatchAsync(U9SyncBatch batch, CancellationToken ct)
    {
        await using var connection = await OpenSyncAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var codes = batch.Entries.Where(e => e.Material != null).Select(e => e.Code).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var prior = codes.Length == 0 ? [] : (await connection.QueryAsync<MaterialRow>(new CommandDefinition(
            "SELECT * FROM material_master WHERE material_code IN @codes ORDER BY material_code FOR UPDATE",
            new { codes }, tx, cancellationToken: ct))).Select(MapMaterial).ToDictionary(m => m.MaterialCode, StringComparer.OrdinalIgnoreCase);
        var merged = batch.Entries.Where(e => e.Material != null).ToDictionary(e => e.Code,
            e => MaterialMasterReconciliation.Merge(prior.GetValueOrDefault(e.Code), e.Material!), StringComparer.OrdinalIgnoreCase);
        var created = merged.Values.Where(m => !prior.ContainsKey(m.MaterialCode)).ToArray();
        await WriteRowsAsync(tx, """
            INSERT INTO material_master(id,material_code,name,material_kind,supply_mode,unit_code,specification,material,
              remark,brand,surface_treatment,purchase_link,weight,weight_unit,approval_status,approved_by,approved_at,
              u9_category_code,u9_item_id,u9_item_code,u9_sync_confirmed,source_system,master_owner,last_u9_synced_at,
              sync_status,created_by,created_at,updated_by,updated_at,row_version,category_code,is_archived,
              u9_reconciliation_message,u9_reconciled_at,u9_is_effective)
            """, created, m => [m.Id,m.MaterialCode,m.Name,m.Kind.ToString(),m.SupplyMode.ToString(),m.UnitCode,
            m.Specification,m.Material,m.Remark,m.Brand,m.SurfaceTreatment,m.PurchaseLink,m.Weight,m.WeightUnit,
            m.ApprovalStatus.ToString(),m.ApprovedBy,m.ApprovedAt?.UtcDateTime,m.U9CategoryCode,m.U9ItemId,m.U9ItemCode,
            m.U9SyncConfirmed,m.SourceSystem.ToString(),m.MasterOwner.ToString(),m.LastU9SyncedAt?.UtcDateTime,
            m.SyncStatus.ToString(),m.CreatedBy,m.CreatedAt.UtcDateTime,m.UpdatedBy,m.UpdatedAt.UtcDateTime,m.RowVersion,
            m.CategoryCode,m.IsArchived,m.U9ReconciliationMessage,m.U9ReconciledAt?.UtcDateTime,m.U9IsEffective], "", ct);

        if (merged.Count > created.Length)
        {
            var data = JsonSerializer.Serialize(merged.Values.Where(m => prior.ContainsKey(m.MaterialCode)).Select(m => new {
                code=m.MaterialCode, item=m.U9ItemId, mapped=m.U9ItemCode, confirmed=m.U9SyncConfirmed ? 1 : 0,
                version=m.RowVersion, message=m.U9ReconciliationMessage, effective=m.U9IsEffective is bool active ? active ? 1 : 0 : (int?)null,
                at=m.U9ReconciledAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", System.Globalization.CultureInfo.InvariantCulture)
            }));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE material_master m JOIN JSON_TABLE(@data,'$[*]' COLUMNS (
                    code VARCHAR(160) COLLATE utf8mb4_0900_ai_ci PATH '$.code',item VARCHAR(160) PATH '$.item',
                    mapped VARCHAR(160) PATH '$.mapped',confirmed INT PATH '$.confirmed',rev BIGINT PATH '$.version',
                    msg TEXT PATH '$.message',effective INT PATH '$.effective',stamp DATETIME(6) PATH '$.at'
                )) j ON j.code=m.material_code
                SET m.u9_item_id=j.item,m.u9_item_code=j.mapped,m.u9_sync_confirmed=j.confirmed,
                    m.row_version=j.rev,m.master_owner='Pdm',m.last_u9_synced_at=j.stamp,
                    m.u9_reconciliation_message=j.msg,m.u9_reconciled_at=j.stamp,m.u9_is_effective=j.effective
                """, new {data}, tx, cancellationToken:ct));
        }
        await WriteStockPlansAsync(tx, batch.Plans, ct);
        // The checkpoint commits with the master and stock plan. UI progress can lag without losing a batch.
        await WriteRowsAsync(tx, """
            INSERT INTO u9_material_sync_marker(category_code,material_code,scope_key,cycle_id,run_id,
                source_version,material_id,row_version,is_archived,checked_at,issue)
            """, batch.Entries, e =>
            {
                var m = merged.GetValueOrDefault(e.Code);
                return [batch.Category,e.Code,batch.Scope,batch.Cycle,batch.RunId,e.Version,m?.Id,
                    m?.RowVersion,m?.IsArchived,m?.U9ReconciledAt?.UtcDateTime,e.Issue];
            }, """
            ON DUPLICATE KEY UPDATE scope_key=VALUES(scope_key),cycle_id=VALUES(cycle_id),run_id=VALUES(run_id),
                source_version=VALUES(source_version),material_id=VALUES(material_id),row_version=VALUES(row_version),
                is_archived=VALUES(is_archived),checked_at=VALUES(checked_at),issue=VALUES(issue)
            """, ct);
        await tx.CommitAsync(ct);
        return new(created.Length,merged.Count-created.Length,merged.Values.Count(m=>m.U9ReconciliationMessage != null));
    }

    public async Task<IReadOnlyList<U9MaterialDifference>> ListU9DifferencesAsync(IReadOnlyList<string> categories, Guid runId, CancellationToken ct)
    {
        await using var connection = await OpenSyncAsync(ct);
        var rows = await connection.QueryAsync<(string Category, string Code, string? Message, bool Archived, bool? Effective, DateTime? At)>(
            new CommandDefinition("""
            SELECT category_code,material_code,u9_reconciliation_message,is_archived,u9_is_effective,u9_reconciled_at
            FROM material_master WHERE category_code IN @categories
              AND (u9_reconciliation_message IS NOT NULL OR is_archived=u9_is_effective OR u9_sync_confirmed=0)
            """, new {categories}, cancellationToken:ct, commandTimeout:120));
        var issues = await connection.QueryAsync<(string Category,string Code,string Issue)>(new CommandDefinition("""
            SELECT category_code,material_code,issue FROM u9_material_sync_marker
            WHERE run_id=@runId AND issue IS NOT NULL AND category_code IN @categories
            """, new {runId,categories},cancellationToken:ct));
        return rows.Select(x=>MaterialMasterReconciliation.Difference(x.Category,x.Code,x.Message,x.Archived,x.Effective,Utc(x.At)))
            .Concat(issues.Select(x=>new U9MaterialDifference(x.Category,x.Code,x.Issue,null,null))).ToArray();
    }
}
