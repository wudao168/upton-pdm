using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IHistoricalDetailStore
{
    public async Task<HistoryDetailJournal?> LatestDetailAsync(Guid company, Guid project, BomKind kind, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var json = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT snapshot_json FROM bom_history_detail_batch WHERE company_id=@company AND project_id=@project AND bom_kind=@kind ORDER BY sequence_no DESC LIMIT 1",
            new { company, project, kind = kind.ToString() }, cancellationToken: ct));
        return json is null ? null : JsonSerializer.Deserialize<HistoryDetailJournal>(json, jsonOptions);
    }

    public async Task SaveDetailsAsync(HistoryDetailWrite[] writes, CancellationToken ct)
    {
        var first = writes.First().Journal;
        var projectId = first.ProjectId;
        using var gate = await BomMaterialCodeApplicationRules.EnterProjectAsync(projectId, ct);
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var state = (await ReadHistoryAsync(db, tx, first.Company, [projectId], ct)).SingleOrDefault();
        var project = await FindProjectAsync(db, tx, projectId, ct) ?? throw new PdmConflictException("项目已变化。");
        var locks = await ReadBomLocksAsync(db, [projectId], ct, tx);
        foreach (var write in writes)
        {
            write.Verify(state);
            if (locks.Any(entry => entry.Covers(write.Journal.Kind))) throw BomReleaseLock.Conflict();
        }
        foreach (var batch in writes.SelectMany(w => w.Materials).DistinctBy(m => m.Material.Id).OrderBy(m => m.Material.MaterialCode).Chunk(500))
            await SaveHistoricalMaterialsAsync(db, tx, batch, ct);
        foreach (var write in writes.OrderBy(w => w.Journal.Kind))
        {
            var kind = write.Journal.Kind;
            await ReplaceBomCoreAsync(db, tx, projectId, kind, write.Items, ct, write.Expected);
            await SaveBomDraftCoreAsync(db, tx, project, kind, write.Active, write.Audit.Actor, ct);
            if (write.Active.Length > 0) await WriteEmptyDeclarationAsync(db, tx, projectId, kind, false, write.Audit.Actor, ct);
            // 用数据库实际精度及时间戳生成撤销依据。
            var persisted = (await ReadBomRowsAsync(db, projectId, [kind.ToString()], ct, tx)).Select(MapBomItem);
            var journal = write.Journal with { After = BomSummaryProjection.Fingerprint(persisted) };
            await db.ExecuteAsync(new CommandDefinition(
                "INSERT INTO bom_history_detail_batch(id,company_id,project_id,bom_kind,snapshot_json) VALUES(@Id,@Company,@ProjectId,@Kind,@Json)",
                new { journal.Id, journal.Company, projectId, Kind = kind.ToString(), Json = JsonSerializer.Serialize(journal, jsonOptions) },
                tx, cancellationToken: ct));
            await InsertAuditAsync(db, tx, AuditParameters(write.Audit), ct);
        }
        await tx.CommitAsync(ct);
    }
}

public sealed partial class InMemoryPdmRepository : IHistoricalDetailStore
{
    private readonly List<HistoryDetailJournal> detailJournals = [];
    public Task<HistoryDetailJournal?> LatestDetailAsync(Guid company, Guid project, BomKind kind, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(detailJournals.LastOrDefault(j => j.Company == company && j.ProjectId == project && j.Kind == kind));
    }

    public async Task SaveDetailsAsync(HistoryDetailWrite[] writes, CancellationToken ct)
    {
        var first = writes.First().Journal;
        var id = first.ProjectId;
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(id, ct);
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var state = HistoryStates(first.Company, [id], ct).SingleOrDefault();
            foreach (var write in writes)
            {
                write.Verify(state);
                var kind = write.Journal.Kind;
                var existing = bomItems.Where(i => i.ProjectId == id && i.Kind == kind).ToArray();
                BomImportPlan.VerifyCurrent(write.Expected, existing);
                if (ActiveBomLocks(id).Any(entry => entry.Covers(kind))) throw BomReleaseLock.Conflict();
                BomMaterialCopyWrite.Protect(existing, write.Items);
                BomRelationOwnership.Protect(bomItems.Where(i => i.ProjectId == id), write.Items, item => item.Kind == kind);
            }
            var store = (InMemoryMaterialRepository)writes[0].Catalog;
            store.CommitHistory(writes.SelectMany(w => w.Materials).DistinctBy(l => l.Material.Id).ToArray());
            foreach (var write in writes)
            {
                var kind = write.Journal.Kind;
                bomItems.RemoveAll(item => item.ProjectId == id && item.Kind == kind);
                bomItems.AddRange(write.Items);
                SaveBomDraftAsync(id, kind, write.Active, write.Audit.Actor, CancellationToken.None).GetAwaiter().GetResult();
                if (write.Active.Length > 0) SetBomEmptyDeclarationAsync(id, kind, false, write.Audit.Actor, CancellationToken.None).GetAwaiter().GetResult();
                detailJournals.Add(write.Journal with { After = BomSummaryProjection.Fingerprint(write.Items) });
                audits.Enqueue(write.Audit);
            }
            ValidationWork[id] = 0;
        }
    }
}
