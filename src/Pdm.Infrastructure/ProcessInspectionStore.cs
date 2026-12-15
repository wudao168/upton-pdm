using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryProductionTrackingStore : IProcessInspectionStore
{
    private readonly Dictionary<Guid, InspectionCatalog> forms = [];
    private readonly Dictionary<(Guid, Guid), InspectionEntry> inspections = [];
    private readonly Dictionary<(Guid, Guid), byte[]> attachments = [];

    public Task<InspectionCatalog> CatalogAsync(Guid project, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(Copy(forms.GetValueOrDefault(project) ?? new InspectionCatalog(0, [])));
    }

    public Task<InspectionEntry?> EntryAsync(Guid project, Guid id, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(Copy(inspections.GetValueOrDefault((project, id))));
    }

    public Task<InspectionResult[]> HistoryAsync(Guid project, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(Copy(inspections.Values.Select(x => x.Result).Where(x => x.ProjectId == project)
            .OrderByDescending(x => x.CreatedAt).ToArray()));
    }

    public Task<bool> CommitInspectionAsync(Guid project, InspectionCatalog expected, InspectionTemplate[]? templates,
        InspectionEntry? entry, Dictionary<Guid, byte[]> files, ProductionTrackingRecord? production, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if ((forms.GetValueOrDefault(project)?.Version ?? 0) != expected.Version
                || entry != null && inspections.ContainsKey((project, entry.Result.Id))
                || production != null && (production.State.ProjectId != project ||
                    records.GetValueOrDefault(production.State.ReleasePackageId)?.RowVersion != production.RowVersion))
                return Task.FromResult(false);
            if (production != null) records[production.State.ReleasePackageId] = Copy(production with { RowVersion = production.RowVersion + 1 });
            forms[project] = new(expected.Version + 1, Copy(templates ?? expected.Templates));
            if (entry != null) inspections[(project, entry.Result.Id)] = Copy(entry);
            foreach (var (id, data) in files) attachments[(project, id)] = data.ToArray();
            return Task.FromResult(true);
        }
    }

    public Task LinkIssueAsync(Guid project, Guid id, Guid issueId, CancellationToken ct)
    {
        lock (gate)
        {
            var entry = inspections[(project, id)];
            inspections[(project, id)] = entry with { Result = entry.Result with { IssueId = issueId } };
            return Task.CompletedTask;
        }
    }

    public Task<byte[]?> FileAsync(Guid project, Guid id, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(attachments.GetValueOrDefault((project, id))?.ToArray());
    }
}

public sealed partial class MySqlProductionTrackingStore : IProcessInspectionStore
{
    public async Task<InspectionCatalog> CatalogAsync(Guid project, CancellationToken ct)
    {
        await using var db = Connection();
        var row = await db.QuerySingleOrDefaultAsync<TrackingRow>(new CommandDefinition(
            "SELECT templates PayloadJson, row_version RowVersion FROM process_inspection_catalog WHERE project_id=@project",
            new { project }, cancellationToken: ct));
        return row == null ? new(0, []) : new(row.RowVersion, JsonSerializer.Deserialize<InspectionTemplate[]>(row.PayloadJson, Json)!);
    }

    public async Task<InspectionEntry?> EntryAsync(Guid project, Guid id, CancellationToken ct)
    {
        await using var db = Connection();
        var json = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT payload_json FROM process_inspection_result WHERE project_id=@project AND id=@id",
            new { project, id }, cancellationToken: ct));
        return json == null ? null : JsonSerializer.Deserialize<InspectionEntry>(json, Json);
    }

    public async Task<InspectionResult[]> HistoryAsync(Guid project, CancellationToken ct)
    {
        await using var db = Connection();
        var rows = await db.QueryAsync<string>(new CommandDefinition(
            "SELECT payload_json FROM process_inspection_result WHERE project_id=@project ORDER BY created_at DESC",
            new { project }, cancellationToken: ct));
        return rows.Select(x => JsonSerializer.Deserialize<InspectionEntry>(x, Json)!.Result).ToArray();
    }

    public async Task<bool> CommitInspectionAsync(Guid project, InspectionCatalog expected, InspectionTemplate[]? templates,
        InspectionEntry? entry, Dictionary<Guid, byte[]> files, ProductionTrackingRecord? production, CancellationToken ct)
    {
        await using var db = Connection();
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        Task<int> Execute(string sql, object args) => db.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
        // The catalog is the project revision fence for template edits, competing submissions and rechecks.
        var write = expected.Version == 0
            ? "INSERT IGNORE INTO process_inspection_catalog(project_id,templates,row_version) VALUES(@project,@payload,1)"
            : "UPDATE process_inspection_catalog SET templates=COALESCE(@payload,templates),row_version=row_version+1 WHERE project_id=@project AND row_version=@version";
        if (await Execute(write, new { project, expected.Version,
            payload = templates == null && expected.Version > 0 ? null : JsonSerializer.Serialize(templates ?? expected.Templates, Json) }) != 1)
            return false;
        if (entry != null)
        {
            if (await Execute("""
                INSERT IGNORE INTO process_inspection_result(project_id,id,original_id,payload_json,created_at)
                VALUES(@project,@id,@originalId,@payload,@created)
                """, new { project, entry.Result.Id, entry.Result.OriginalId, payload = JsonSerializer.Serialize(entry, Json),
                    created = entry.Result.CreatedAt.UtcDateTime }) != 1) return false;
            foreach (var (id, data) in files)
                await Execute("INSERT INTO process_inspection_file(project_id,id,content) VALUES(@project,@id,@data)", new { project, id, data });
        }
        if (production != null && await Execute("""
            UPDATE production_tracking_state SET payload_json=@payload,row_version=row_version+1
            WHERE release_package_id=@releasePackageId AND project_id=@project AND row_version=@rowVersion
            """, new { project, production.State.ReleasePackageId, production.RowVersion,
                payload = JsonSerializer.Serialize(production.State, Json) }) != 1) return false;
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task LinkIssueAsync(Guid project, Guid id, Guid issueId, CancellationToken ct)
    {
        await using var db = Connection();
        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE process_inspection_result SET payload_json=JSON_SET(payload_json,'$.result.issueId',@link)
            WHERE project_id=@project AND id=@id
            """, new { project, id, link = issueId.ToString() }, cancellationToken: ct));
    }

    public async Task<byte[]?> FileAsync(Guid project, Guid id, CancellationToken ct)
    {
        await using var db = Connection();
        return await db.QuerySingleOrDefaultAsync<byte[]>(new CommandDefinition(
            "SELECT content FROM process_inspection_file WHERE project_id=@project AND id=@id",
            new { project, id }, cancellationToken: ct));
    }
}
