using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository : IBomFinalizationStore
{
    private readonly List<BomFinalization> bomFinalizations = [];

    public Task<IReadOnlyList<ReleasePackage>> ReadCopyHistoryAsync(Guid projectId, CancellationToken ct) =>
        ListReleasePackagesAsync(projectId, ct);

    public Task<IReadOnlyList<BomFinalization>> ReadFinalizationsAsync(Guid projectId, CancellationToken ct)
    {
        lock (gate)
            return Task.FromResult<IReadOnlyList<BomFinalization>>(bomFinalizations.Where(row => row.ProjectId == projectId)
                .Reverse().DistinctBy(row => row.Kind).ToArray());
    }

    public Task<BomFinalization> SaveFinalizationAsync(BomFinalization next, Guid? expectedId, string actor, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!projects.TryGetValue(next.ProjectId, out var project) || !project.IsActive
                || !packages.TryGetValue(next.ReleasePackageId, out var package) || package.ProjectId != next.ProjectId
                || package.State != ReleasePackageState.Published)
                throw new PdmConflictException("项目已停用或发布记录已变化，请刷新后重试。");
            var current = bomFinalizations.LastOrDefault(row => row.ProjectId == next.ProjectId && row.Kind == next.Kind);
            if (current?.ReleasePackageId == next.ReleasePackageId) return Task.FromResult(current);
            BomFinalizationService.CheckExpected(current, expectedId);
            bomFinalizations.Add(next);
            audits.Enqueue(BomFinalizationService.Audit(next, current, actor));
            return Task.FromResult(next);
        }
    }
}

public sealed partial class MySqlPdmRepository : IBomFinalizationStore
{
    // 复制只读冻结的数量和图档引用。一次查询全部发布依据，无需逐个加载审批任务、转图或交付附件。
    public async Task<IReadOnlyList<ReleasePackage>> ReadCopyHistoryAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<ReleasePackageRow>(new CommandDefinition("""
            SELECT p.id, p.project_id, p.package_number, p.state, p.release_scope, p.created_at, p.published_at,
                p.standard_bom_version_id, p.non_standard_bom_version_id, p.electrical_bom_version_id,
                p.reference_snapshot_id, p.version_bindings_json, p.whole_set_multiplier, p.release_set_selection_json,
                p.selected_bom_item_ids_json, p.confirmed_removed_bom_item_ids_json,
                p.change_reason, p.change_reason_selections_json, p.standard_bom_snapshot_json,
                p.non_standard_bom_snapshot_json, p.electrical_bom_snapshot_json,
                IF(p.release_scope='LegacyCombined', p.mechanical_bom_snapshot_json, '[]') AS MechanicalBomSnapshotJson,
                IF(JSON_TYPE(JSON_EXTRACT(s.root_json,'$.documentId'))='STRING', s.root_document_id, NULL) AS ScopeRootDocumentId
            FROM release_package p LEFT JOIN reference_snapshot s ON s.id=p.reference_snapshot_id
            WHERE p.project_id=@projectId AND p.state='Published' AND p.published_at IS NOT NULL
                AND p.release_scope IN ('StandardFormal','StandardSupplement','NonStandardWithDrawing','NonStandardSupplement',
                  'ElectricalFormal','ElectricalSupplement','StandardLongLead','NonStandardLongLead','ElectricalLongLead','LegacyCombined')
            """, new { projectId }, cancellationToken: ct));
        return rows.Select(row => MapReleasePackage(row, [])).ToArray();
    }

    private const string ReadFinalizationSql = """
        SELECT id AS Id, project_id AS ProjectId, bom_kind AS Kind, release_package_id AS ReleasePackageId,
            package_number AS Number, finalized_at AS FinalizedAt FROM bom_finalization
        """;

    private sealed class FinalizationRow
    {
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public BomKind Kind { get; init; }
        public Guid ReleasePackageId { get; init; }
        public string Number { get; init; } = "";
        public DateTime FinalizedAt { get; init; }
        public BomFinalization Value => new(Id, ProjectId, Kind, ReleasePackageId, Number, AsUtc(FinalizedAt));
    }

    public async Task<IReadOnlyList<BomFinalization>> ReadFinalizationsAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<FinalizationRow>(new CommandDefinition(ReadFinalizationSql + """

            WHERE sequence_no IN (SELECT MAX(sequence_no) FROM bom_finalization WHERE project_id=@projectId GROUP BY bom_kind)
            """, new { projectId }, cancellationToken: ct));
        return rows.Select(row => row.Value).ToArray();
    }

    public async Task<BomFinalization> SaveFinalizationAsync(BomFinalization next, Guid? expectedId, string actor, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var args = new { next.Id, next.ProjectId, Kind = next.Kind.ToString(), next.ReleasePackageId, next.Number,
            FinalizedAt = next.FinalizedAt.UtcDateTime, actor };
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT 1 FROM project p JOIN release_package r ON r.project_id=p.id
            WHERE p.id=@ProjectId AND p.is_active=1 AND r.id=@ReleasePackageId AND r.state='Published' FOR UPDATE
            """, args, transaction, cancellationToken: ct)) != 1)
            throw new PdmConflictException("项目已停用或发布记录已变化，请刷新后重试。");
        var current = (await connection.QuerySingleOrDefaultAsync<FinalizationRow>(new CommandDefinition(ReadFinalizationSql +
            " WHERE project_id=@ProjectId AND bom_kind=@Kind ORDER BY sequence_no DESC LIMIT 1 FOR UPDATE",
            args, transaction, cancellationToken: ct)))?.Value;
        if (current?.ReleasePackageId == next.ReleasePackageId)
        {
            await transaction.CommitAsync(ct);
            return current;
        }
        BomFinalizationService.CheckExpected(current, expectedId);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO bom_finalization(id,project_id,bom_kind,release_package_id,package_number,finalized_at,finalized_by)
            VALUES(@Id,@ProjectId,@Kind,@ReleasePackageId,@Number,@FinalizedAt,@actor)
            """, args, transaction, cancellationToken: ct));
        await InsertAuditEntriesAsync(connection, transaction, [BomFinalizationService.Audit(next, current, actor)], ct);
        await transaction.CommitAsync(ct);
        return next;
    }
}
