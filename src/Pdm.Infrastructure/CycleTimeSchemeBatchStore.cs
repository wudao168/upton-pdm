using System.Data;
using System.Text;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

internal static class CycleTimeSchemeManagementRules
{
    internal static PdmNotFoundException NotFound() => new("没有找到本人提交的节拍方案，请刷新记录。");

    internal static void CheckPayloadSize(long bytes)
    {
        if (bytes > CycleTimeSchemeBatch.MaximumPayloadBytes)
            throw new PdmRuleException("所选方案的总数据量超过 16 MB，请分批编辑。");
    }

    internal static PdmConflictException DeleteConflict() => new("此节拍方案已有更新，请刷新记录并重新确认删除。");
}

public sealed partial class MySqlPdmRepository
{
    public async Task<int> EditCycleTimeSchemesAsync(Guid companyId, Guid actorId, CycleTimeSchemeBatch batch,
        DateTimeOffset savedAt, CancellationToken ct)
    {
        try { return await EditCycleTimeSchemesInTransactionAsync(companyId, actorId, batch, savedAt, ct); }
        catch (MySqlException error) when (error.Number is 1205 or 1213)
        {
            throw new PdmConflictException("所选节拍方案正在被其他操作使用，请刷新记录后重试。");
        }
    }

    private async Task<int> EditCycleTimeSchemesInTransactionAsync(Guid companyId, Guid actorId, CycleTimeSchemeBatch batch,
        DateTimeOffset savedAt, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var selection = new { CompanyId = companyId, OwnerId = actorId, Ids = batch.Revisions.Keys.ToArray() };
        // Lock selected rows by their primary key. Bound the payload before fetching longtext.
        var rows = (await db.QueryAsync<CycleTimeSchemeRow>(new CommandDefinition($"""
            SELECT {CycleTimeSchemeColumns}, saved_by SavedBy, OCTET_LENGTH(scheme_json) PayloadBytes
            FROM cycle_time_scheme FORCE INDEX (PRIMARY)
            WHERE company_id=@CompanyId AND id IN @Ids AND saved_by=@OwnerId ORDER BY id FOR UPDATE
            """, selection, tx, cancellationToken: ct))).AsList();
        if (rows.Count != batch.Revisions.Count) throw CycleTimeSchemeManagementRules.NotFound();
        CycleTimeSchemeManagementRules.CheckPayloadSize(rows.Sum(row => row.PayloadBytes));

        var payload = (await db.QueryAsync<CycleTimeSchemeRow>(new CommandDefinition("""
            SELECT id Id, scheme_json SchemeJson FROM cycle_time_scheme FORCE INDEX (PRIMARY)
            WHERE company_id=@CompanyId AND id IN @Ids AND saved_by=@OwnerId
            """, selection, tx, cancellationToken: ct))).ToDictionary(row => row.Id!.Value, row => row.SchemeJson);
        var changed = new List<CycleTimeSchemeRecord>(rows.Count);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            row.SchemeJson = payload[row.Id!.Value];
            var updated = CycleTimeSchemes.ApplyBatchChange(row.Record(), batch.Changes, batch.Revisions[row.Id.Value], savedAt);
            if (updated is not null) changed.Add(updated);
        }
        if (changed.Count > 0) await UpdateCycleTimeBatchAsync(db, tx, companyId, actorId, changed, ct);
        await tx.CommitAsync(ct);
        return changed.Count;
    }

    private static async Task UpdateCycleTimeBatchAsync(MySqlConnection db, MySqlTransaction tx, Guid companyId, Guid ownerId,
        IReadOnlyList<CycleTimeSchemeRecord> changes, CancellationToken ct)
    {
        var parameters = new DynamicParameters(new { CompanyId = companyId, OwnerId = ownerId });
        var columns = new string[changes.Count];
        for (var index = 0; index < changes.Count; index++)
        {
            var record = changes[index];
            parameters.Add($"Id{index}", record.Summary.Id);
            parameters.Add($"Product{index}", record.Summary.ProductName);
            parameters.Add($"CycleTime{index}", record.Summary.RequiredCycleTime.GetRawText());
            parameters.Add($"SavedAt{index}", record.Summary.SavedAt.UtcDateTime);
            parameters.Add($"Hash{index}", record.ContentHash);
            parameters.Add($"Scheme{index}", record.SchemeJson);
            columns[index] = $"SELECT @Id{index} Id, @Product{index} Product, @CycleTime{index} CycleTime, " +
                $"@SavedAt{index} SavedAt, @Hash{index} ContentHash, @Scheme{index} SchemeJson";
        }
        var affected = await db.ExecuteAsync(new CommandDefinition($"""
            UPDATE ({string.Join(" UNION ALL ", columns)}) batch
            STRAIGHT_JOIN cycle_time_scheme target FORCE INDEX (PRIMARY)
                ON target.company_id=@CompanyId AND target.id=batch.Id AND target.saved_by=@OwnerId
            SET target.product_name=batch.Product, target.required_cycle_time=batch.CycleTime,
                target.saved_at=batch.SavedAt, target.content_hash=batch.ContentHash, target.scheme_json=batch.SchemeJson
            """, parameters, tx, cancellationToken: ct));
        if (affected != changes.Count) throw new PdmConflictException("所选节拍方案已有变动，请刷新记录后重试。");
    }

    public async Task DeleteCycleTimeSchemeAsync(Guid companyId, Guid ownerId, Guid id, DateTimeOffset expectedSavedAt, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var key = new { CompanyId = companyId, OwnerId = ownerId, Id = id, Expected = expectedSavedAt.UtcDateTime };
        var affected = await db.ExecuteAsync(new CommandDefinition("""
            DELETE FROM cycle_time_scheme WHERE company_id=@CompanyId AND id=@Id AND saved_by=@OwnerId AND saved_at=@Expected
            """, key, cancellationToken: ct));
        if (affected == 1) return;
        var exists = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT EXISTS(SELECT 1 FROM cycle_time_scheme WHERE company_id=@CompanyId AND id=@Id AND saved_by=@OwnerId)
            """, key, cancellationToken: ct));
        if (exists == 0) throw CycleTimeSchemeManagementRules.NotFound();
        throw CycleTimeSchemeManagementRules.DeleteConflict();
    }
}

public sealed partial class InMemoryPdmRepository
{
    public Task<int> EditCycleTimeSchemesAsync(Guid companyId, Guid actorId, CycleTimeSchemeBatch batch,
        DateTimeOffset savedAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var selected = batch.Revisions.Keys.Select(id => FindOwnedCycleTimeScheme(companyId, actorId, id)
                ?? throw CycleTimeSchemeManagementRules.NotFound()).ToArray();
            CycleTimeSchemeManagementRules.CheckPayloadSize(selected.Sum(record => (long)Encoding.UTF8.GetByteCount(record.SchemeJson)));

            var changed = new List<CycleTimeSchemeRecord>(selected.Length);
            foreach (var record in selected)
            {
                ct.ThrowIfCancellationRequested();
                var updated = CycleTimeSchemes.ApplyBatchChange(record, batch.Changes, batch.Revisions[record.Summary.Id], savedAt);
                if (updated is not null) changed.Add(updated);
            }
            ct.ThrowIfCancellationRequested();
            foreach (var record in changed) cycleTimeSchemes[(companyId, record.Summary.Id)] = record;
            return Task.FromResult(changed.Count);
        }
    }

    public Task DeleteCycleTimeSchemeAsync(Guid companyId, Guid ownerId, Guid id, DateTimeOffset expectedSavedAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var existing = FindOwnedCycleTimeScheme(companyId, ownerId, id) ?? throw CycleTimeSchemeManagementRules.NotFound();
            if (existing.Summary.SavedAt != expectedSavedAt) throw CycleTimeSchemeManagementRules.DeleteConflict();
            cycleTimeSchemes.Remove((companyId, id));
        }
        return Task.CompletedTask;
    }
}
