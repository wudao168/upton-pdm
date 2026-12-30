using System.Data;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlValidationPlanRepository : IMaterialValidationRepository
{
    internal const string QueueProjectSql = """
        INSERT INTO material_validation_work(project_id)
        VALUES(@ProjectId)
        ON DUPLICATE KEY UPDATE project_id=VALUES(project_id)
        """;

    internal static Task QueueProjectAsync(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, Guid projectId, CancellationToken ct) =>
        db.ExecuteAsync(new CommandDefinition(QueueProjectSql, new { ProjectId = projectId }, tx, cancellationToken: ct));

    public async Task<IReadOnlyList<Guid>> ReadLinksAsync(Guid company, Guid material, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<Guid>(new CommandDefinition(
            "SELECT catalog_item_id FROM material_validation_link WHERE company_id=@company AND material_id=@material",
            new { company, material }, cancellationToken: ct))).AsList();
    }

    public async Task SetLinksAsync(Guid company, Guid material, IReadOnlyList<Guid> expected,
        IReadOnlyList<Guid> selected, string actor, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var archived = await db.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT is_archived FROM material_master WHERE id=@material FOR UPDATE", new { material }, tx, cancellationToken: ct));
        if (archived is null) throw new PdmNotFoundException("料品不存在。");
        if (archived != 0) throw new PdmRuleException("已停用料品不能修改验证关联。");
        var args = new { company, material, selected, actor };
        var current = (await db.QueryAsync<Guid>(new CommandDefinition(
            "SELECT catalog_item_id FROM material_validation_link WHERE company_id=@company AND material_id=@material", args, tx, cancellationToken: ct))).ToHashSet();
        var enabled = await db.QueryAsync<Guid>(new CommandDefinition("""
            SELECT i.id FROM validation_check_item i JOIN validation_check_category c ON c.id=i.category_id
            WHERE i.id IN @selected AND i.is_active=1 AND c.is_active=1 FOR SHARE
            """, args, tx, cancellationToken: ct));
        MaterialValidationRules.CheckSelection(current, expected, selected, enabled);
        if (!current.SetEquals(selected))
        {
            await db.ExecuteAsync(new CommandDefinition("""
                DELETE FROM material_validation_link WHERE company_id=@company AND material_id=@material AND catalog_item_id NOT IN @selected;
                INSERT IGNORE INTO material_validation_link(company_id,material_id,catalog_item_id)
                SELECT @company,@material,id FROM validation_check_item WHERE id IN @selected;
                INSERT INTO material_validation_changed(company_id,material_id) VALUES(@company,@material)
                ON DUPLICATE KEY UPDATE material_id=VALUES(material_id);
                INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json)
                VALUES(UUID_TO_BIN(UUID()),UTC_TIMESTAMP(6),@actor,'material.validation-links.save','Material',BIN_TO_UUID(@material),JSON_OBJECT('detail',@detail,'company',BIN_TO_UUID(@company),'added',CAST(@added AS JSON),'removed',CAST(@removed AS JSON)))
                """, new { company, material, selected, actor, added = JsonSerializer.Serialize(selected.Except(current)),
                    removed = JsonSerializer.Serialize(current.Except(selected)), detail = $"维护料品验证关联，增加 {selected.Except(current).Count()} 项，解除 {current.Except(selected).Count()} 项。" }, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> ListPendingProjectsAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        // Resolve affected projects after the link transaction commits. A concurrent BOM save queues its project independently.
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var changes = (await db.QueryAsync<ChangedMaterial>(new CommandDefinition(
            "SELECT company_id Company, material_id Material FROM material_validation_changed ORDER BY company_id,material_id LIMIT 32 FOR UPDATE SKIP LOCKED",
            transaction: tx, cancellationToken: ct))).AsList();
        foreach (var group in changes.GroupBy(c => c.Company))
        {
            var args = new { company = group.Key, ids = group.Select(c => c.Material).ToArray() };
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO material_validation_work(project_id)
                SELECT DISTINCT p.id FROM project p JOIN bom_item b ON b.project_id=p.id
                JOIN material_master m ON m.id IN @ids LEFT JOIN bom_material_link l ON l.bom_item_id=b.id
                WHERE p.is_active=1 AND p.organization_id=@company AND
                    (l.material_id=m.id OR m.source_bom_item_id=b.id OR b.drawing_number IN (m.material_code,m.u9_item_code))
                ON DUPLICATE KEY UPDATE project_id=VALUES(project_id);
                DELETE FROM material_validation_changed WHERE company_id=@company AND material_id IN @ids
                """, args, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
        return (await db.QueryAsync<Guid>(new CommandDefinition(
            "SELECT project_id FROM material_validation_work ORDER BY queued_at LIMIT 64", cancellationToken: ct))).AsList();
    }

    private sealed record ChangedMaterial(Guid Company, Guid Material);
    private sealed record Match(Guid CatalogItemId, Guid CategoryId, string CategoryName, string Content,
        string InformationSource, Guid? MaterialId, string? MaterialCode, string? Name);
    private sealed record PlanHeader(Guid Id, string State);
    private sealed record PlanEntry(Guid? CatalogItemId, int SortOrder);

    public async Task<IReadOnlyList<BomValidationRequirement>> SynchronizeAsync(Guid projectId, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        // Most projects have no configured checks. Bypass the write transaction for that case.
        var hasRules = await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(SELECT 1 FROM project p JOIN material_validation_link l ON l.company_id=p.organization_id WHERE p.id=@projectId)
                OR EXISTS(SELECT 1 FROM material_validation_history WHERE project_id=@projectId)
                OR EXISTS(SELECT 1 FROM material_validation_work WHERE project_id=@projectId)
            """, new { projectId }, cancellationToken: ct));
        if (!hasRules) return [];
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var args = new { projectId, company = TenantContext.CompanyId, actor = MaterialValidationRules.Actor };
        var active = await db.ExecuteScalarAsync<int?>(new CommandDefinition("""
            SELECT is_active FROM project WHERE id=@projectId AND (@company IS NULL OR organization_id=@company) FOR UPDATE
            """, args, tx, cancellationToken: ct));
        if (active is null) throw new PdmNotFoundException("项目不存在或不属于当前公司。");
        await db.ExecuteAsync(new CommandDefinition("DELETE FROM material_validation_work WHERE project_id=@projectId", args, tx, cancellationToken: ct));
        // Match explicit links first, then the original BOM row, then an unambiguous PLM/U9 material code.
        var matches = (await db.QueryAsync<Match>(new CommandDefinition("""
            WITH eligible_bom AS (
                SELECT b.drawing_number, l.material_id linked_id, CASE WHEN l.material_id IS NULL THEN
                    (SELECT o.id FROM material_master o WHERE o.source_bom_item_id=b.id ORDER BY o.created_at,o.id LIMIT 1)
                END origin_id, p.organization_id
                FROM project p JOIN bom_item b ON b.project_id=p.id
                LEFT JOIN bom_material_link l ON l.bom_item_id=b.id
                WHERE p.id=@projectId AND p.is_active=1 AND b.deleted_at IS NULL AND b.quantity>0
                    AND NOT EXISTS(SELECT 1 FROM project_plan pp WHERE pp.project_id=p.id
                        AND pp.current_stage IN ('Completed','Cancelled','Terminated')
                        AND COALESCE(JSON_EXTRACT(pp.payload_json,'$.isDeleted'),FALSE)=FALSE)
                    AND b.is_manually_excluded=0 AND b.is_pending_removal=0 AND b.bom_kind NOT IN ('Virtual','ComponentDrawing')
            ), raw_codes AS (
                SELECT DISTINCT drawing_number FROM eligible_bom
                WHERE linked_id IS NULL AND origin_id IS NULL AND drawing_number IS NOT NULL
            ), code_matches AS (
                SELECT c.drawing_number,m.id material_id FROM raw_codes c JOIN material_master m ON m.material_code=c.drawing_number
                UNION DISTINCT
                SELECT c.drawing_number,m.id material_id FROM raw_codes c JOIN material_master m ON m.u9_item_code=c.drawing_number
            ), unique_codes AS (
                SELECT drawing_number,MIN(material_id) material_id FROM code_matches
                GROUP BY drawing_number HAVING COUNT(*)=1
            ), candidates AS (
                SELECT DISTINCT m.id, m.material_code, m.name, v.catalog_item_id
                FROM eligible_bom b
                LEFT JOIN unique_codes c ON c.drawing_number=b.drawing_number AND b.linked_id IS NULL AND b.origin_id IS NULL
                JOIN material_master m ON m.id=COALESCE(b.linked_id,b.origin_id,c.material_id)
                JOIN material_validation_link v ON v.company_id=b.organization_id AND v.material_id=m.id
            ), ids AS (
                SELECT catalog_item_id FROM candidates UNION SELECT catalog_item_id FROM material_validation_history WHERE project_id=@projectId
            )
            SELECT i.id CatalogItemId,c.id CategoryId,c.name CategoryName,i.content Content,i.default_information_source InformationSource,
                m.id MaterialId,m.material_code MaterialCode,m.name Name
            FROM ids JOIN validation_check_item i ON i.id=ids.catalog_item_id JOIN validation_check_category c ON c.id=i.category_id
            LEFT JOIN candidates m ON m.catalog_item_id=i.id AND i.is_active=1 AND c.is_active=1
            ORDER BY c.sort_order,i.sort_order,i.id,m.material_code
            """, args, tx, cancellationToken: ct))).AsList();
        var groups = matches.GroupBy(m => m.CatalogItemId).ToArray();
        var requirements = groups.Select(g => new BomValidationRequirement(g.Key, g.First().CategoryName, g.First().Content,
            g.First().InformationSource, g.Where(m => m.MaterialId.HasValue).Select(m => new ValidationMaterialSource(m.MaterialId!.Value, m.MaterialCode!, m.Name!)).ToArray())).ToArray();
        var hits = requirements.Where(r => r.Materials.Count > 0).Select(r => r.CatalogItemId).ToArray();
        if (hits.Length > 0)
        {
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT IGNORE INTO material_validation_history(project_id,catalog_item_id)
                SELECT @projectId,id FROM validation_check_item WHERE id IN @hits
                """, new { projectId, hits }, tx, cancellationToken: ct));
            var plan = await db.QueryFirstOrDefaultAsync<PlanHeader>(new CommandDefinition("""
                SELECT id,state FROM project_validation_plan WHERE project_id=@projectId ORDER BY revision_number DESC LIMIT 1 FOR UPDATE
                """, args, tx, cancellationToken: ct));
            if (plan?.State != nameof(ProjectValidationPlanState.Superseded))
            {
                var existing = plan is null ? [] : (await db.QueryAsync<PlanEntry>(new CommandDefinition(
                    "SELECT catalog_item_id CatalogItemId,sort_order SortOrder FROM project_validation_plan_item WHERE plan_id=@Id",
                    new { plan.Id }, tx, cancellationToken: ct))).AsList();
                var additions = MaterialValidationRules.MissingItems(requirements, existing.Select(e => e.CatalogItemId).ToArray(),
                    existing.Select(e => e.SortOrder).DefaultIfEmpty().Max(), groups.ToDictionary(g => g.Key, g => g.First().CategoryId));
                if (additions.Length > 0)
                {
                    var now = DateTimeOffset.UtcNow;
                    var id = plan?.Id ?? Guid.NewGuid();
                    if (plan is null)
                        await InsertPlanAsync(db, tx, new(id, projectId, 1, ProjectValidationPlanState.Draft, null, null, [], [], [],
                            args.actor, now, args.actor, now, 1), ct);
                    else
                        await db.ExecuteAsync(new CommandDefinition("UPDATE project_validation_plan SET row_version=row_version+1,updated_at=UTC_TIMESTAMP(6),updated_by=@actor WHERE id=@id",
                            new { id, args.actor }, tx, cancellationToken: ct));
                    await InsertItemsAsync(db, tx, id, additions, ct);
                    var addedIds = additions.Select(i => i.CatalogItemId).ToHashSet();
                    var sources = JsonSerializer.Serialize(requirements.Where(r => addedIds.Contains(r.CatalogItemId)));
                    await db.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json)
                        VALUES(UUID_TO_BIN(UUID()),UTC_TIMESTAMP(6),@actor,'project.validation-plan.bom','ProjectValidationPlan',BIN_TO_UUID(@id),JSON_OBJECT('detail',@detail,'requirements',CAST(@sources AS JSON)))
                        """, new { args.actor, id, sources, detail = $"根据当前项目 BOM 和料品验证关联补入 {additions.Length} 项。" }, tx, cancellationToken: ct));
                }
            }
        }
        await tx.CommitAsync(ct);
        return requirements;
    }
}
