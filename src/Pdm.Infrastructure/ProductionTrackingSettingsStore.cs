using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryProductionTrackingStore
{
    private readonly Dictionary<Guid, List<ProductionTrackingSettingChange>> policies = [];

    public Task<IReadOnlyList<ProductionTrackingSettingChange>> TrackingHistoryAsync(Guid companyId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate) return Task.FromResult<IReadOnlyList<ProductionTrackingSettingChange>>(
            policies.TryGetValue(companyId, out var history) ? history.ToArray() : []);
    }

    public Task<bool> AppendTrackingSettingAsync(Guid companyId, ProductionTrackingSettingChange change, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!policies.TryGetValue(companyId, out var history)) policies[companyId] = history = [];
            if (change.RowVersion != history.Count + 1 || history.Count > 0 && change.EffectiveAt < history[^1].EffectiveAt)
                return Task.FromResult(false);
            history.Add(change);
            return Task.FromResult(true);
        }
    }
}

public sealed partial class MySqlProductionTrackingStore
{
    private sealed class PolicyRow
    {
        public bool Enabled { get; init; }
        public long RowVersion { get; init; }
        public DateTime EffectiveAt { get; init; }
        public string Actor { get; init; } = "";
    }

    public async Task<IReadOnlyList<ProductionTrackingSettingChange>> TrackingHistoryAsync(Guid companyId, CancellationToken ct)
    {
        await using var db = Connection();
        var rows = await db.QueryAsync<PolicyRow>(new CommandDefinition("""
            SELECT enabled Enabled, row_version RowVersion, effective_at EffectiveAt, actor Actor
            FROM production_tracking_policy WHERE company_id=@companyId ORDER BY row_version
            """, new { companyId }, cancellationToken: ct));
        return rows.Select(row => new ProductionTrackingSettingChange(row.Enabled, row.RowVersion,
            DateTime.SpecifyKind(row.EffectiveAt, DateTimeKind.Utc), row.Actor)).ToArray();
    }

    public async Task<bool> AppendTrackingSettingAsync(Guid companyId, ProductionTrackingSettingChange change, CancellationToken ct)
    {
        await using var db = Connection();
        // 只追加历史。公司和下一版本组成唯一键，两个并发提交只允许一个成功。
        try
        {
            return await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO production_tracking_policy(company_id,row_version,effective_at,enabled,actor)
                VALUES(@companyId,@RowVersion,@effectiveAt,@Enabled,@Actor)
                """, new { companyId, change.RowVersion, effectiveAt = change.EffectiveAt.UtcDateTime, change.Enabled, change.Actor },
                cancellationToken: ct)) == 1;
        }
        catch (MySqlException ex) when (ex.Number == 1062) { return false; }
    }
}
