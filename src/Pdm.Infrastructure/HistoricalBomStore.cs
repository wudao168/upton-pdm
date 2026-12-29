using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

internal static class HistoricalBomCheck
{
    // 预览和提交时使用相同的保护范围。无法辨认的历史类型按可能影响的全部表头保护。
    internal sealed class HistoryUsage
    {
        private static readonly ProjectBomHeaderKind[] Kinds = Enum.GetValues<ProjectBomHeaderKind>();
        private readonly HashSet<ProjectBomHeaderKind> reserved = [];
        public SortedDictionary<ProjectBomHeaderKind, string> Conflicts { get; } = [];
        public ProjectBomHeaderKind[] Reserved => reserved.Order().ToArray();

        public void Release(string? value, bool standard, bool nonStandard, bool electrical)
        {
            var known = Enum.TryParse<ReleaseScope>(value, out var scope) && Enum.IsDefined(scope);
            foreach (var kind in Kinds)
            {
                // 计划外购买按冻结的各类明细判定。旧单缺少分项快照时保留原有保护。
                if (known && scope == ReleaseScope.PlannedOutsidePurchase && (standard || nonStandard || electrical)
                    && (kind == ProjectBomHeaderKind.Standard && !standard || kind == ProjectBomHeaderKind.NonStandard && !nonStandard
                        || kind == ProjectBomHeaderKind.Electrical && !electrical)) continue;
                if (!known || BomHeaderRemovalChecks.UsesHeader(scope, kind)) Conflicts.TryAdd(kind, "已有发布包");
            }
        }

        public void Use(string? value, string reason, bool reserve)
        {
            if (Enum.TryParse<ProjectBomHeaderKind>(value, out var kind) && Enum.IsDefined(kind))
            {
                Conflicts.TryAdd(kind, reason);
                if (reserve) reserved.Add(kind);
                return;
            }
            foreach (var k in Kinds)
            {
                if (value == nameof(BomKind.Mechanical) && k is ProjectBomHeaderKind.Electrical or ProjectBomHeaderKind.Master) continue;
                Conflicts.TryAdd(k, reason);
                if (reserve) reserved.Add(k);
            }
        }
    }

    public static void Unchanged(HistoricalBomChange[] batch, HistoricalBomState[] current)
    {
        var index = current.ToDictionary(r => r.ProjectId);
        foreach (var change in batch)
        {
            var old = change.Before;
            var scope = change.ApprovedScope;
            if (!index.TryGetValue(old.ProjectId, out var row) || row.Code != old.Code || row.Category != old.Category
                || row.Parent != old.Parent || (scope is null
                    ? change.Links.Any(l => row.Current.ContainsKey(l.Kind) || row.LinkConflict(l.Kind) is not null)
                        || row.Current.Count != old.Current.Count
                        || row.Current.Any(pair => old.Current.GetValueOrDefault(pair.Key) != pair.Value)
                    : scope.Any(k => row.Current.GetValueOrDefault(k) != old.Current.GetValueOrDefault(k)
                            || !row.Current.ContainsKey(k) && row.ReservedKinds.Contains(k))
                        || change.Links.Any(l => !scope.Contains(l.Kind) || row.Current.ContainsKey(l.Kind))))
                throw new PdmConflictException("历史项目状态已变化，本批未写入，请重新核对。");
        }
        var codes = batch.SelectMany(x => x.Links).Select(l => l.Material.MaterialCode).ToArray();
        if (codes.Distinct().Count() != codes.Length) throw new PdmConflictException("多个项目不能关联同一表头料号。");
    }
}

public sealed partial class MySqlPdmRepository : IHistoricalBomStore
{
    // 历史日期和备注均可为空，以历史导入时写入的审计为准。
    private const string ImportedProject = """
        FROM project p WHERE p.organization_id=@Company AND p.is_active=1
        AND EXISTS(SELECT 1 FROM audit_entry a WHERE a.entity_type='Project'
            AND a.entity_id=BIN_TO_UUID(p.id) AND a.action_name='project.history.import')
        """;

    public async Task<Guid[]> HistoricalProjectIdsAsync(Guid company, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<Guid>(new CommandDefinition("SELECT p.id " + ImportedProject,
            new { Company = company }, cancellationToken: ct))).ToArray();
    }

    public async Task<HistoricalBomState[]> HistoricalBomStatesAsync(Guid company, Guid[] ids, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await ReadHistoryAsync(db, null, company, ids, ct);
    }

    private static async Task<HistoricalBomState[]> ReadHistoryAsync(MySqlConnection db, MySqlTransaction? tx,
        Guid company, Guid[] ids, CancellationToken ct)
    {
        var suffix = tx is null ? "" : " FOR UPDATE";
        var sql = "SELECT p.id,p.code,p.bom_item_category_code " + ImportedProject + " AND p.id IN @Ids ORDER BY p.id" + suffix + ";"
            + "SELECT parent_project_id FROM project WHERE parent_project_id IN @Ids" + suffix + ";"
            + "SELECT h.project_id,h.bom_kind,m.material_code FROM project_bom_header h JOIN material_master m ON m.id=h.material_id WHERE h.project_id IN @Ids ORDER BY h.bom_kind" + suffix + ";"
            + "SELECT project_id,release_scope,"
            + "IF(release_scope='PlannedOutsidePurchase',COALESCE(JSON_LENGTH(standard_bom_snapshot_json),0),0)>0,"
            + "IF(release_scope='PlannedOutsidePurchase',COALESCE(JSON_LENGTH(non_standard_bom_snapshot_json),0),0)>0,"
            + "IF(release_scope='PlannedOutsidePurchase',COALESCE(JSON_LENGTH(electrical_bom_snapshot_json),0),0)>0"
            + " FROM release_package WHERE project_id IN @Ids" + suffix + ";"
            + "SELECT project_id,bom_header_kind FROM material_code_application WHERE project_id IN @Ids AND bom_header_kind IS NOT NULL" + suffix + ";"
            + "SELECT project_id,bom_kind,mother_material_id IS NOT NULL FROM bom_version WHERE project_id IN @Ids AND (state<>'Draft' OR mother_material_id IS NOT NULL)" + suffix + ";"
            + "SELECT project_id,bom_kind FROM u9_bom_verified_baseline WHERE project_id IN @Ids" + suffix + ";"
            + "SELECT project_id,bom_kind FROM u9_bom_automation_retry WHERE project_id IN @Ids" + suffix;
        using var result = await db.QueryMultipleAsync(new CommandDefinition(sql, new { Company = company, Ids = ids }, tx, cancellationToken: ct));
        var projects = (await result.ReadAsync<(Guid Id,string Code,string? Category)>()).ToArray();
        var parents = (await result.ReadAsync<Guid>()).ToHashSet();
        var links = (await result.ReadAsync<(Guid Id,string Kind,string Code)>()).ToLookup(x => x.Id);
        var usage = ids.Distinct().ToDictionary(id => id, _ => new HistoricalBomCheck.HistoryUsage());
        foreach (var (id, scope, standard, nonStandard, electrical) in await result.ReadAsync<(Guid, string?, bool, bool, bool)>())
            usage[id].Release(scope, standard, nonStandard, electrical);
        foreach (var (id, kind) in await result.ReadAsync<(Guid, string?)>()) usage[id].Use(kind, "已有表头料号申请", true);
        foreach (var (id, kind, hasMother) in await result.ReadAsync<(Guid, string?, bool)>())
            usage[id].Use(kind, "已有受控版本或母件", hasMother);
        foreach (var (id, kind) in await result.ReadAsync<(Guid, string?)>()) usage[id].Use(kind, "已有 U9C 同步基准", true);
        foreach (var (id, kind) in await result.ReadAsync<(Guid, string?)>()) usage[id].Use(kind, "存在 U9C 同步重试记录", false);
        return projects.Select(p => new HistoricalBomState(p.Id, p.Code, p.Category, parents.Contains(p.Id), usage[p.Id].Conflicts.Count > 0,
            links[p.Id].ToDictionary(x => Enum.Parse<ProjectBomHeaderKind>(x.Kind), x => x.Code))
            { ReservedKinds = usage[p.Id].Reserved, LinkConflicts = usage[p.Id].Conflicts }).ToArray();
    }

    public async Task SaveHistoricalBomAsync(Guid company, HistoricalBomChange[] batch, IMaterialRepository materials, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var ids = batch.Select(c => c.Before.ProjectId).ToArray();
        HistoricalBomCheck.Unchanged(batch, await ReadHistoryAsync(db, tx, company, ids, ct));
        var links = batch.SelectMany(c => c.Links).OrderBy(l => l.Material.MaterialCode).ToArray();
        if (links.Length > 0) await SaveHistoricalMaterialsAsync(db, tx, links, ct);
        foreach (var change in batch)
        {
            foreach (var link in change.Links)
                await db.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO project_bom_header(project_id,bom_kind,parent_bom_kind,material_id,updated_by,updated_at,row_version)
                    VALUES(@ProjectId,@Kind,@Parent,@Id,@Actor,@Now,1)
                    """, new { change.Before.ProjectId, Kind = link.Kind.ToString(),
                        Parent = link.Kind == ProjectBomHeaderKind.Master ? null : "Master", link.Material.Id,
                        change.Audit.Actor, Now = change.Audit.OccurredAt.UtcDateTime }, tx, cancellationToken: ct));
            await InsertAuditAsync(db, tx, AuditParameters(change.Audit), ct);
            foreach (var audit in change.AdditionalAudits)
                await InsertAuditAsync(db, tx, AuditParameters(audit), ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task SaveHistoricalMaterialsAsync(MySqlConnection db, MySqlTransaction tx,
        HistoricalBomLink[] links, CancellationToken ct)
    {
        var present = (await db.QueryAsync<(Guid Id,string Code,long Version)>(new CommandDefinition(
            "SELECT id,material_code,row_version FROM material_master WHERE material_code IN @Codes ORDER BY material_code FOR UPDATE",
            new { Codes = links.Select(l => l.Material.MaterialCode).ToArray() }, tx, cancellationToken: ct))).ToDictionary(x => x.Code);
        var occupied = await db.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
            "SELECT bom_kind FROM project_bom_header WHERE material_id IN @Materials LIMIT 1 FOR UPDATE",
            new { Materials = links.Select(l => l.Material.Id).ToArray() }, tx, cancellationToken: ct));
        if (occupied is null && links.Any(l => !l.Insert))
        {
            var stored = links.Where(l => !l.Insert).Select(l => l.Material.Id).ToArray();
            occupied = await db.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
                "SELECT bom_kind FROM bom_version WHERE mother_material_id IN @Ids LIMIT 1 FOR UPDATE",
                new { Ids = stored }, tx, cancellationToken: ct));
            occupied ??= await db.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
                "SELECT bom_header_kind FROM material_code_application WHERE material_id IN @Ids AND bom_header_kind IS NOT NULL LIMIT 1 FOR UPDATE",
                new { Ids = stored }, tx, cancellationToken: ct));
        }
        if (occupied is not null) throw new PdmConflictException("表头料号已被占用，请重新核对。");
        foreach (var link in links)
        {
            var m = link.Material;
            if (present.TryGetValue(m.MaterialCode, out var existing) != !link.Insert ||
                !link.Insert && (existing.Id != m.Id || existing.Version != m.RowVersion))
                throw new PdmConflictException("本地料品已变化，请重新核对。");
            if (link.Insert) await MySqlMaterialRepository.InsertMaterialAsync(db, tx, m, ct);
        }
    }
}

public sealed partial class InMemoryPdmRepository : IHistoricalBomStore
{
    public Task<Guid[]> HistoricalProjectIdsAsync(Guid company, CancellationToken ct)
    {
        var imported = audits.Where(a => a.Action == "project.history.import" && a.EntityType == nameof(Project))
            .Select(a => a.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Task.FromResult(projects.Values.Where(p => p.OrganizationId == company && p.IsActive &&
            imported.Contains(p.Id.ToString())).Select(p => p.Id).ToArray());
    }

    public Task<HistoricalBomState[]> HistoricalBomStatesAsync(Guid company, Guid[] ids, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(HistoryStates(company, ids, ct));
    }

    private HistoricalBomState[] HistoryStates(Guid company, Guid[] ids, CancellationToken ct)
    {
        var imported = HistoricalProjectIdsAsync(company, ct).Result.ToHashSet();
        var parents = projects.Values.Select(p => p.ParentProjectId).ToHashSet();
        var releases = packages.Values.ToLookup(p => p.ProjectId);
        var versions = bomVersions.Values.ToLookup(v => v.ProjectId);
        var ledgers = bomLedgers.Keys.ToLookup(k => k.ProjectId);
        var headers = projectBomHeaders.Values.ToLookup(h => h.ProjectId);
        return ids.Where(imported.Contains).Select(id =>
        {
            var usage = new HistoricalBomCheck.HistoryUsage();
            foreach (var release in releases[id]) usage.Release(release.Scope.ToString(), release.StandardBomSnapshot.Count != 0,
                release.NonStandardBomSnapshot.Count != 0, release.ElectricalBomSnapshot.Count != 0);
            foreach (var kind in Enum.GetValues<ProjectBomHeaderKind>())
                if (MaterialApplications?.HasHistoryRequest(id, kind) == true) usage.Use(kind.ToString(), "已有表头料号申请", true);
            foreach (var version in versions[id].Where(v => v.State != BomVersionState.Draft || v.MotherMaterialId.HasValue))
                usage.Use(version.Kind.ToString(), "已有受控版本或母件", version.MotherMaterialId.HasValue);
            foreach (var key in ledgers[id]) usage.Use(key.Kind.ToString(), "已有 U9C 同步基准", true);
            return new HistoricalBomState(id, projects[id].Code, projects[id].BomItemCategoryCode, parents.Contains(id),
                usage.Conflicts.Count > 0, headers[id].OrderBy(h => h.Kind.ToString())
                    .ToDictionary(h => h.Kind, h => MaterialApplications?.HistoryCode(h.MaterialId) ?? ""))
                { ReservedKinds = usage.Reserved, LinkConflicts = usage.Conflicts };
        }).ToArray();
    }

    public Task SaveHistoricalBomAsync(Guid company, HistoricalBomChange[] batch, IMaterialRepository materials, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var store = (InMemoryMaterialRepository)materials;
            MaterialApplications = store;
            HistoricalBomCheck.Unchanged(batch, HistoryStates(company, batch.Select(c => c.Before.ProjectId).ToArray(), ct));
            var all = batch.SelectMany(c => c.Links).ToArray();
            if (all.Any(l => projectBomHeaders.Values.Any(x => x.MaterialId == l.Material.Id)))
                throw new PdmConflictException("表头料号已被占用，请重新核对。");
            store.CommitHistory(all);
            foreach (var change in batch)
            {
                foreach (var l in change.Links)
                    projectBomHeaders.Add((change.Before.ProjectId,l.Kind), new(change.Before.ProjectId, l.Kind,
                        l.Kind == ProjectBomHeaderKind.Master ? null : ProjectBomHeaderKind.Master, l.Material.Id,
                        change.Audit.Actor, change.Audit.OccurredAt, 1));
                audits.Enqueue(change.Audit);
                foreach (var audit in change.AdditionalAudits) audits.Enqueue(audit);
            }
        }
        return Task.CompletedTask;
    }
}

public sealed partial class MySqlMaterialRepository
{
    public async Task<IReadOnlyList<BomHeaderMaterialLink>> FindBomHeaderMaterialLinksAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<BomHeaderMaterialLink>(new CommandDefinition(
            "SELECT * FROM (" + BomHeaderMaterialLinksSql + ") h WHERE h.MaterialId IN @Ids", new { Ids = ids }, cancellationToken: ct))).ToArray();
    }
}

public sealed partial class InMemoryMaterialRepository
{
    internal bool HasHistoryRequest(Guid id, ProjectBomHeaderKind? kind = null) =>
        applications.Values.Any(a => a.ProjectId == id && a.BomHeaderKind.HasValue && (kind is null || a.BomHeaderKind == kind));
    internal string? HistoryCode(Guid id) => materials.GetValueOrDefault(id)?.MaterialCode;
    internal void CommitHistory(HistoricalBomLink[] links)
    {
        lock (gate)
        {
            foreach (var link in links)
                if (link.Insert ? materials.Values.Any(m => m.MaterialCode == link.Material.MaterialCode)
                    : materials.GetValueOrDefault(link.Material.Id)?.RowVersion != link.Material.RowVersion)
                    throw new PdmConflictException("本地料品已变化，请重新核对。");
            foreach (var l in links.Where(l => l.Insert)) materials[l.Material.Id] = l.Material;
        }
    }
}
