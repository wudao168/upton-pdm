using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;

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
            if (await connection.ExecuteAsync(new CommandDefinition(sql, args, cancellationToken: ct)) == 1) return;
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
        lock (bomLedgers)
        {
            var key = value.Key;
            if ((bomLedgers.GetValueOrDefault(key)?.Revision ?? 0) != expectedRevision ||
                bomLedgers.Keys.Any(other => other != key && other.Enterprise == key.Enterprise &&
                    other.Organization == key.Organization && other.ItemCode == key.ItemCode && other.Version == key.Version))
                throw new PdmConflictException("该 U9C 母件已有其他同步任务或回执已变化，请重新核对。");
            bomLedgers[key] = value;
        }
        return Task.CompletedTask;
    }
}
