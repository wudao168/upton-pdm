using System.Data.Common;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

// Only check transitions. A historical orphan must not block unrelated updates.
// Explicit accessory reconfiguration commits its own checked selections in the same transaction.
internal static class BomRelationOwnership
{
    private sealed record Link(Guid Id, string Kind, Guid? Kit, Guid? Main, bool Excluded);

    public static void Protect(IEnumerable<BomItem> current, IReadOnlyList<BomItem> incoming, Func<BomItem,bool> affected)
        => Check(current.Select(row => new Link(row.Id, affected(row) ? "changed" : "other",
            row.EngineeringKitReferenceId, row.RelationMainBomItemId, row.IsManuallyExcluded)), incoming, ["changed"]);

    public static async Task ProtectAsync(DbConnection connection, DbTransaction transaction, Guid projectId,
        string[] kinds, IReadOnlyList<BomItem> incoming, CancellationToken ct)
    {
        // Project row is already locked. Include both ends even if the other BOM type is not being written.
        var links = await connection.QueryAsync<(Guid Id,string Kind,Guid? Kit,Guid? Main,bool Excluded)>(new CommandDefinition(
            """
            SELECT b.id,b.bom_kind,b.engineering_kit_reference_id,s.main_bom_item_id,b.is_manually_excluded
            FROM bom_item b
            LEFT JOIN material_relation_selection s ON s.project_id=b.project_id AND s.accessory_bom_item_id=b.id
            WHERE b.project_id=@ProjectId AND (s.main_bom_item_id IS NOT NULL OR b.engineering_kit_reference_id IS NOT NULL
                OR EXISTS (SELECT 1 FROM material_relation_selection x WHERE x.project_id=b.project_id AND x.main_bom_item_id=b.id))
            """, new { ProjectId=projectId }, transaction, cancellationToken:ct));
        Check(links.Select(x => new Link(x.Id,x.Kind,x.Kit,x.Main,x.Excluded)), incoming, kinds);
    }

    private static void Check(IEnumerable<Link> links, IReadOnlyList<BomItem> incoming, string[] kinds)
    {
        var before = new HashSet<Guid>();
        var after = new HashSet<Guid>();
        var children = new List<Link>();
        foreach (var row in links)
        {
            if (row.Main.HasValue) children.Add(row);
            if (row.Excluded) continue;
            before.Add(row.Id);
            if (row.Kit.HasValue) before.Add(row.Kit.Value);
            if (kinds.Contains(row.Kind)) continue;
            after.Add(row.Id);
            if (row.Kit.HasValue) after.Add(row.Kit.Value);
        }
        if (children.Count == 0) return;
        foreach (var row in incoming.Where(row=>!row.IsManuallyExcluded))
        {
            after.Add(row.Id);
            if (row.EngineeringKitReferenceId.HasValue) after.Add(row.EngineeringKitReferenceId.Value);
        }
        foreach (var row in children)
        {
            var owner = row.Main!.Value;
            if (after.Contains(row.Id) && !after.Contains(owner) && (before.Contains(owner) || row.Excluded))
                throw new PdmRuleException(row.Excluded
                    ? "该配件的主料或套件已移除，请先恢复主料或套件，再恢复配件。"
                    : "主料或套件仍有关联配件，请先在“关联物料”中调整配套，或一并移除相关配件。");
        }
    }
}
