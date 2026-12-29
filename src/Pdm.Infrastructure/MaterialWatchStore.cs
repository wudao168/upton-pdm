using System.Collections.Concurrent;
using Dapper;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IMaterialWatchStore
{
    public async Task<MaterialWatchSource[]> SourcesAsync(CancellationToken ct, Guid[]? ids = null)
    {
        if (ids is { Length: 0 }) return [];
        // 通知和报表只核对可见项目的版本。配置单独保存时不修改 BOM 行版本。
        var filter = ids is null ? "" : "WHERE project_id IN @ids";
        var match = ids is null ? "" : "AND project_id IN @ids";
        await using var db = await OpenAsync(ct);
        var result = await db.QueryAsync<MaterialWatchSource>(new CommandDefinition($"""
            SELECT b.project_id ProjectId,
              CONCAT('demand-v2/',b.stamp, '/',IFNULL(v.stamp,''),'/',IFNULL(r.stamp,''),'/',IFNULL(c.stamp,''),'/',p.quantity,IFNULL(CONCAT('/',sets.stamp),'')) Stamp
            FROM (SELECT project_id, CONCAT(COUNT(*),':',SUM(row_version),':',MAX(updated_at)) stamp
                  FROM bom_item WHERE bom_kind IN ('Standard','NonStandard','Electrical') {match} GROUP BY project_id) b
            JOIN project p ON p.id=b.project_id
            LEFT JOIN (SELECT project_id,CONCAT(COUNT(*),':',SUM(row_version),':',MAX(updated_at)) stamp
                       FROM bom_version {filter} GROUP BY project_id) v ON v.project_id=b.project_id
            LEFT JOIN (SELECT project_id,CONCAT(COUNT(*),':',SUM(row_version),':',MAX(created_at)) stamp
                       FROM release_package {filter} GROUP BY project_id) r ON r.project_id=b.project_id
            LEFT JOIN (SELECT project_id,BIT_XOR(CRC32(CAST(confirmation_json AS CHAR))) stamp
                       FROM bom_release_confirmation {filter} GROUP BY project_id) c ON c.project_id=b.project_id
            LEFT JOIN (SELECT project_id, CONCAT(COUNT(*),':',SUM(revision),':',MAX(created_at)) stamp
                       FROM bom_set_configuration_version {filter} GROUP BY project_id) sets ON sets.project_id=b.project_id
            """, new { ids }, cancellationToken: ct));
        return result.ToArray();
    }

    public async Task<HashSet<Guid>> HistoricalItemsAsync(Guid projectId, DateTimeOffset activated, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM bom_item WHERE project_id=@projectId AND updated_at<=@cutoff",
            new { projectId, cutoff = activated.UtcDateTime }, cancellationToken: ct))).ToHashSet();
    }

    public async Task<MaterialWatchDocument[]> LoadWatchAsync(string section, Guid[]? ids, CancellationToken ct)
    {
        if (ids is { Length: 0 }) return [];
        await using var db = await OpenAsync(ct);
        var sql = "SELECT resource_id Id,row_version Version,payload Body FROM bom_release_watch WHERE section=@section";
        if (ids != null) sql += " AND resource_id IN @ids";
        return (await db.QueryAsync<MaterialWatchDocument>(new CommandDefinition(sql, new { section, ids }, cancellationToken: ct))).ToArray();
    }

    public async Task<bool> WriteWatchAsync(string section, Guid id, long expected, string body, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var sql = expected == 0 ? "INSERT IGNORE INTO bom_release_watch(section,resource_id,row_version,payload) VALUES (@section,@id,1,@body)"
            : "UPDATE bom_release_watch SET row_version=row_version+1,payload=@body WHERE section=@section AND resource_id=@id AND row_version=@expected";
        return await db.ExecuteAsync(new CommandDefinition(sql, new { section, id, body, expected }, cancellationToken: ct)) == 1;
    }
}

public sealed partial class InMemoryPdmRepository : IMaterialWatchStore
{
    private readonly ConcurrentDictionary<(string, Guid), MaterialWatchDocument> watches = new();
    public async Task<MaterialWatchSource[]> SourcesAsync(CancellationToken ct, Guid[]? ids = null) =>
        ids is null
            ? (await ListProjectsAsync(ct)).Select(p => new MaterialWatchSource(p.Id, Guid.NewGuid().ToString())).ToArray()
            : ids.Select(id => new MaterialWatchSource(id, "")).ToArray();

    public Task<HashSet<Guid>> HistoricalItemsAsync(Guid projectId, DateTimeOffset activated, CancellationToken ct) =>
        Task.FromResult(new HashSet<Guid>());

    public Task<MaterialWatchDocument[]> LoadWatchAsync(string section, Guid[]? ids, CancellationToken ct) =>
        Task.FromResult(watches.Where(pair => pair.Key.Item1 == section && (ids == null || ids.Contains(pair.Key.Item2)))
            .Select(pair => pair.Value).ToArray());

    public Task<bool> WriteWatchAsync(string section, Guid id, long expected, string body, CancellationToken ct)
    {
        var key = (section, id);
        var next = new MaterialWatchDocument(id, expected + 1, body);
        return Task.FromResult(expected == 0 ? watches.TryAdd(key, next) :
            watches.TryGetValue(key, out var old) && old.Version == expected && watches.TryUpdate(key, next, old));
    }
}
