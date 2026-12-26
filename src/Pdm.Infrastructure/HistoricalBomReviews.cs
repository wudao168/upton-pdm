using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IHistoricalBomReviews
{
    public async Task<AuditEntry[]> ReadHistoricalBomReviewsAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        await using var db = await OpenAsync(ct);
        // 按项目主键限定，不受常规审计页最新 500 条的限制。未导入的项目无需访问 U9C。
        var rows = await db.QueryAsync<AuditRow>(new CommandDefinition("""
            SELECT id,occurred_at,actor,action_name,entity_type,entity_id,detail_json FROM audit_entry
            WHERE entity_type='Project' AND entity_id IN @Ids AND action_name IN @Actions
            """, new { Ids = ids.Select(id => id.ToString()).ToArray(), Actions = HistoricalBomProtectionService.ReviewActions }, cancellationToken: ct));
        return rows.Select(MapAudit).ToArray();
    }
}

public sealed partial class InMemoryPdmRepository : IHistoricalBomReviews
{
    public Task<AuditEntry[]> ReadHistoricalBomReviewsAsync(Guid[] ids, CancellationToken ct)
    {
        var keys = ids.Select(id => id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (gate) return Task.FromResult(audits.Where(a => a.EntityType == nameof(Project) && keys.Contains(a.EntityId)
            && HistoricalBomProtectionService.ReviewActions.Contains(a.Action)).ToArray());
    }
}
