using System.Data.Common;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IU9BomLedgerStore
{
    public async Task<IReadOnlyList<U9BomLedger>> ReadBomLedgersAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT ledger_json FROM u9_bom_verified_baseline WHERE project_id=@ProjectId", new { ProjectId = projectId }, cancellationToken: ct));
        return rows.Select(row => JsonSerializer.Deserialize<U9BomLedger>(row)
            ?? throw new U9BomReviewRequiredException("U9C 同步回执无法读取，请人工复核。")).ToArray();
    }

    public async Task SaveBomLedgerAsync(U9BomLedger value, long expectedRevision, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await SaveBomLedgerAsync(connection, null, value, expectedRevision, ct);
    }

    public async Task BeginHistoricalElectricalCreationAsync(U9BomLedger value, Guid packageId, long packageRevision,
        AuditEntry audit, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await LockReleaseProjectAsync(connection, transaction, packageId, ct);
        var releases = await connection.QueryAsync<ReleasePackageRow>(new CommandDefinition(
            ReleasePackageSelect + " WHERE project_id=@ProjectId AND state='Published'",
            new { value.Key.ProjectId }, transaction, cancellationToken: ct));
        HistoricalElectricalBomCreationScope.RequireFirstPublishedPackage(
            releases.Select(row => MapReleasePackage(row, [])).ToArray(), packageId);
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE release_package SET enables_historical_bom_sync=1,row_version=row_version+1
            WHERE id=@PackageId AND project_id=@ProjectId AND state='Published' AND enables_historical_bom_sync=0
              AND row_version=@PackageRevision
            """, new { PackageId = packageId, value.Key.ProjectId, PackageRevision = packageRevision }, transaction, cancellationToken: ct));
        if (updated != 1) throw new PdmConflictException("发布包已变化或已登记补建，请查看同步回执。");
        await SaveBomLedgerAsync(connection, transaction, value, 0, ct);
        await InsertAuditAsync(connection, transaction, AuditParameters(audit), ct);
        await transaction.CommitAsync(ct);
    }

    private static async Task SaveBomLedgerAsync(DbConnection connection, DbTransaction? transaction,
        U9BomLedger value, long expectedRevision, CancellationToken ct)
    {
        var key = value.Key;
        var args = new { key.ProjectId, Kind = key.Kind.ToString(), key.Enterprise, key.Organization, key.ItemCode,
            key.Version, Expected = expectedRevision, value.Revision, Json = JsonSerializer.Serialize(value) };
        var sql = expectedRevision == 0 ? """
            INSERT INTO u9_bom_verified_baseline(project_id,bom_kind,enterprise_code,organization_code,item_code,bom_version,revision,ledger_json)
            VALUES (@ProjectId,@Kind,@Enterprise,@Organization,@ItemCode,@Version,@Revision,@Json)
            """ : """
            UPDATE u9_bom_verified_baseline SET revision=@Revision,ledger_json=@Json
            WHERE project_id=@ProjectId AND bom_kind=@Kind AND enterprise_code=@Enterprise AND organization_code=@Organization
              AND item_code=@ItemCode AND bom_version=@Version AND revision=@Expected
            """;
        try
        {
            if (await connection.ExecuteAsync(new CommandDefinition(sql, args, transaction, cancellationToken: ct)) == 1) return;
        }
        catch (MySqlException error) when (error.Number == 1062) { }
        throw new PdmConflictException("该 U9C 母件已有其他同步任务或回执已变化，请重新核对。");
    }
}

public sealed partial class InMemoryPdmRepository : IU9BomLedgerStore
{
    private readonly Dictionary<U9BomLedgerKey, U9BomLedger> bomLedgers = [];

    public Task<IReadOnlyList<U9BomLedger>> ReadBomLedgersAsync(Guid projectId, CancellationToken ct)
    {
        lock (bomLedgers)
            return Task.FromResult<IReadOnlyList<U9BomLedger>>(bomLedgers.Values.Where(row => row.Key.ProjectId == projectId).ToArray());
    }

    public Task SaveBomLedgerAsync(U9BomLedger value, long expectedRevision, CancellationToken ct)
    {
        lock (bomLedgers) SaveLedger(value, expectedRevision);
        return Task.CompletedTask;
    }

    public Task BeginHistoricalElectricalCreationAsync(U9BomLedger value, Guid packageId, long packageRevision,
        AuditEntry audit, CancellationToken ct)
    {
        lock (gate)
        lock (bomLedgers)
        {
            HistoricalElectricalBomCreationScope.RequireFirstPublishedPackage(
                packages.Values.Where(package => package.ProjectId == value.Key.ProjectId).ToArray(), packageId);
            var target = packages[packageId];
            if (target.EnablesHistoricalBomSync || target.RowVersion != packageRevision)
                throw new PdmConflictException("发布包已变化或已登记补建，请查看同步回执。");
            SaveLedger(value, 0);
            packages[packageId] = target with { EnablesHistoricalBomSync = true, RowVersion = target.RowVersion + 1 };
            audits.Enqueue(audit);
        }
        return Task.CompletedTask;
    }

    private void SaveLedger(U9BomLedger value, long expectedRevision)
    {
        var key = value.Key;
        if ((bomLedgers.GetValueOrDefault(key)?.Revision ?? 0) != expectedRevision ||
            bomLedgers.Keys.Any(other => other != key && other.Enterprise == key.Enterprise &&
                other.Organization == key.Organization && other.ItemCode == key.ItemCode && other.Version == key.Version))
            throw new PdmConflictException("该 U9C 母件已有其他同步任务或回执已变化，请重新核对。");
        bomLedgers[key] = value;
    }
}
