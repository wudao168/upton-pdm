using System.Data.Common;
using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

internal static class BomSetConfigurationWrite
{
    public static void Verify(BomSetConfigurations settings, long revision, int demand, bool locked,
        IReadOnlyDictionary<Guid, int> published)
    {
        if (locked)
            throw new PdmConflictException("本类 BOM 正在审批或发布，请在流程结束后再编辑单套配置。");
        if (settings.Revision != revision || demand != settings.DemandSets)
            throw new PdmConflictException("单套配置或需求套数已更新，请刷新后重新核对。");
        var progress = settings.Configurations.Where(config => config.PublishedSets > 0)
            .ToDictionary(config => config.Id, config => config.PublishedSets);
        if (progress.Count != published.Count || published.Any(p => progress.GetValueOrDefault(p.Key) != p.Value))
            throw new PdmConflictException("已发布套数发生变化，请刷新后重新核对。");
    }
}

public sealed partial class InMemoryPdmRepository
{
    private readonly Dictionary<(Guid, BomKind), List<BomSetConfigurations>> bomSetConfigurations = [];

    public Task<BomSetConfigurations?> FindBomSetConfigurationsAsync(Guid projectId, BomKind kind, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(bomSetConfigurations.GetValueOrDefault((projectId, kind))?.LastOrDefault());
    }

    public Task<IReadOnlyDictionary<Guid, int>> ReadPublishedBomSetCountsAsync(Guid projectId, BomKind kind, CancellationToken ct) =>
        Task.FromResult(PdmWorkflowService.PublishedBomSetCounts(packages.Values, projectId, kind));

    public Task SaveBomSetConfigurationsAsync(Guid projectId, BomKind kind, BomSetConfigurations settings,
        string sourceFingerprint, string actor, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!projects.TryGetValue(projectId, out var project) || !project.IsActive)
                throw new PdmNotFoundException("项目不存在或已停用。");
            var history = bomSetConfigurations.GetValueOrDefault((projectId, kind)) ?? [];
            var version = bomVersions.Values.Where(v => v.ProjectId == projectId && v.Kind == kind).MaxBy(v => v.VersionNumber);
            var demand = version is { IsMultiplierOverridden: true } or { State: BomVersionState.InReview }
                ? version.WholeSetMultiplier : project.Quantity;
            BomSetConfigurationWrite.Verify(settings, history.Count, demand,
                ActiveBomLocks(projectId).Any(entry => entry.Covers(kind)),
                PdmWorkflowService.PublishedBomSetCounts(packages.Values, projectId, kind));
            BomImportPlan.VerifyCurrent(sourceFingerprint, bomItems.Where(item => item.ProjectId == projectId && item.Kind == kind));
            history.Add(settings with { Revision = settings.Revision + 1, AvailableItems = [] });
            bomSetConfigurations[(projectId, kind)] = history;
        }
        return Task.CompletedTask;
    }
}

public sealed partial class MySqlPdmRepository
{
    public async Task<BomSetConfigurations?> FindBomSetConfigurationsAsync(Guid projectId, BomKind kind, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var row = await db.QuerySingleOrDefaultAsync<(long Revision, int Demand, string Fingerprint, string Configurations)>(
            new CommandDefinition("""
                SELECT revision,demand_sets,bom_fingerprint,configurations_json FROM bom_set_configuration_version
                WHERE project_id=@projectId AND bom_kind=@Kind ORDER BY revision DESC LIMIT 1
                """, new { projectId, Kind = kind.ToString() }, cancellationToken: ct));
        if (row.Revision == 0) return null;
        return new(row.Revision, row.Demand, JsonSerializer.Deserialize<BomSetConfiguration[]>(row.Configurations, jsonOptions)!,
            row.Fingerprint);
    }

    public async Task<IReadOnlyDictionary<Guid, int>> ReadPublishedBomSetCountsAsync(Guid projectId, BomKind kind, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await ReadPublishedBomSetCountsAsync(db, null, projectId, kind, ct);
    }

    // 只读取按套发布的配置标识和套数，不加载历史图纸、审批任务及 BOM 快照。
    private static async Task<IReadOnlyDictionary<Guid, int>> ReadPublishedBomSetCountsAsync(
        DbConnection db, DbTransaction? tx, Guid projectId, BomKind kind, CancellationToken ct)
    {
        string[] scopes = kind switch
        {
            BomKind.Standard => ["StandardFormal", "StandardSupplement"],
            BomKind.NonStandard => ["NonStandardWithDrawing", "NonStandardSupplement"],
            BomKind.Electrical => ["ElectricalFormal", "ElectricalSupplement"],
            _ => throw new PdmRuleException("当前 BOM 分类不支持按套发布。")
        };
        var rows = await db.QueryAsync<(string ConfigurationId, int ReleaseSets)>(new CommandDefinition("""
            SELECT JSON_UNQUOTE(JSON_EXTRACT(release_set_selection_json,'$.configuration.configurationId')),
                   CAST(JSON_EXTRACT(release_set_selection_json,'$.releaseSets') AS SIGNED)
            FROM release_package WHERE project_id=@projectId AND release_scope IN @scopes AND state='Published'
                AND JSON_EXTRACT(release_set_selection_json,'$.configuration.configurationId') IS NOT NULL
            """, new { projectId, scopes }, tx, cancellationToken: ct));
        return rows.GroupBy(row => Guid.Parse(row.ConfigurationId)).ToDictionary(group => group.Key, group => group.Sum(row => row.ReleaseSets));
    }

    public async Task SaveBomSetConfigurationsAsync(Guid projectId, BomKind kind, BomSetConfigurations settings,
        string sourceFingerprint, string actor, CancellationToken ct)
    {
        var parameters = new { projectId, Kind = kind.ToString(), Revision = settings.Revision + 1, settings.DemandSets,
            settings.BomFingerprint, Configurations = JsonSerializer.Serialize(settings.Configurations, jsonOptions),
            Actor = actor, Now = timeProvider.GetUtcNow().UtcDateTime };
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        // 与 BOM 编辑及送审共用项目行锁，在同一事务核对原始实例、发布进度与最新配置。
        var projectQuantity = await db.QuerySingleOrDefaultAsync<int?>(new CommandDefinition(
            "SELECT quantity FROM project WHERE id=@projectId AND is_active=1 FOR UPDATE", parameters, tx, cancellationToken: ct))
            ?? throw new PdmNotFoundException("项目不存在或已停用。");
        var rows = await ReadBomRowsAsync(db, projectId, [parameters.Kind], ct, tx);
        BomImportPlan.VerifyCurrent(sourceFingerprint, rows.Select(MapBomItem));
        var locks = await ReadBomLocksAsync(db, [projectId], ct, tx);
        var version = await db.QuerySingleOrDefaultAsync<BomVersionRow>(new CommandDefinition("""
            SELECT state,whole_set_multiplier,is_multiplier_overridden FROM bom_version
            WHERE project_id=@projectId AND bom_kind=@Kind ORDER BY version_number DESC LIMIT 1 FOR UPDATE
            """, parameters, tx, cancellationToken: ct));
        var demand = version is { IsMultiplierOverridden: true } or { State: "InReview" }
            ? version.WholeSetMultiplier : projectQuantity;
        var revision = await db.ExecuteScalarAsync<long>(new CommandDefinition("""
            SELECT revision FROM bom_set_configuration_version
            WHERE project_id=@projectId AND bom_kind=@Kind ORDER BY revision DESC LIMIT 1 FOR UPDATE
            """, parameters, tx, cancellationToken: ct));
        BomSetConfigurationWrite.Verify(settings, revision, demand, locks.Any(entry => entry.Covers(kind)),
            await ReadPublishedBomSetCountsAsync(db, tx, projectId, kind, ct));
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO bom_set_configuration_version
                (project_id,bom_kind,revision,demand_sets,bom_fingerprint,configurations_json,created_at,created_by)
            VALUES (@projectId,@Kind,@Revision,@DemandSets,@BomFingerprint,@Configurations,@Now,@Actor)
            """, parameters, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }
}
