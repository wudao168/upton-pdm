using System.Security.Cryptography;
using System.Text;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    // 仅返回当前类别的物料数量，不暴露其他类别的发布快照、审批人或催办记录。
    public async Task<IReadOnlyList<BomSetReleaseLine>> ReadBomSetQuantitiesAsync(
        Guid projectId, BomKind kind, CurrentTenant user, CancellationToken ct)
    {
        var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, user.Username, ct);
        if (grant is null || grant.Resource.Project.OrganizationId != user.CompanyId || !grant.Resource.Project.IsActive
            || !UnreleasedMaterials.Kinds.Contains(kind) || !MaterialWatchService.CanRead(grant, kind))
            throw new UnauthorizedAccessException("当前账号无权查看该项目的此类 BOM 数量。");

        var source = await ReadCurrentBomAsync(projectId, kind, ct);
        if (source.Count == 0) return [];
        var history = await repository.ListReleasePackagesAsync(projectId, ct);
        var settings = await repository.FindBomSetConfigurationsAsync(projectId, kind, ct);
        // 需求只需当前倍率和没有发布包时的最近正式版本，避免为每次打开 BOM 读取所有历史明细。
        var latest = await repository.FindLatestBomVersionAsync(projectId, kind, null, ct);
        IReadOnlyList<BomVersion> versions = latest is null ? [] : [latest];
        if (latest?.State == BomVersionState.Obsolete)
            versions = await repository.ListBomVersionsAsync(projectId, kind, ct);
        else if (latest is not null && latest.State != BomVersionState.Released
            && LatestPublishedBaseline(history, kind, null) is null
            && await repository.FindLatestBomVersionAsync(projectId, kind, BomVersionState.Released, ct) is { } prior)
            versions = [latest, prior];
        return UnreleasedMaterials.Demand(grant.Resource.Project, kind, source, versions, history, settings);
    }

    public async Task<BomSetConfigurations> ReadBomSetConfigurationsAsync(Guid projectId, BomKind kind,
        string actor, UserRole role, CancellationToken ct)
    {
        await RequireConfigurationAccessAsync(projectId, kind, actor, false, ct);
        return await LoadBomSetConfigurationsAsync(projectId, kind, ct);
    }

    public async Task<BomSetConfigurations> SaveBomSetConfigurationsAsync(Guid projectId, BomKind kind,
        BomSetConfigurations request, string actor, UserRole role, CancellationToken ct)
    {
        await RequireConfigurationAccessAsync(projectId, kind, actor, true, ct);
        await RequireProjectWorkAsync(projectId, ct);
        var source = await repository.GetBomAsync(projectId, kind, ct);
        var current = await LoadBomSetConfigurationsAsync(projectId, kind, ct,
            items: await ReadCurrentBomAsync(projectId, kind, ct, source));
        if (request.Revision != current.Revision || request.DemandSets != current.DemandSets
            || request.BomFingerprint != current.BomFingerprint)
            throw new PdmConflictException("BOM、需求套数或单套配置已变化，请刷新后重新核对。");
        var configurations = NormalizeSetConfigurations(request, current);
        var settings = current with { Configurations = configurations, BomChanged = false };
        // 持久化的是配置关联的 BOM 内容。客户端版本、提交复核及写入时的并发检查仍用完整指纹。
        var persisted = settings with { BomFingerprint = ConfigurationSourceFingerprint(settings.AvailableItems) };
        await repository.SaveBomSetConfigurationsAsync(projectId, kind, persisted, BomSummaryProjection.Fingerprint(source), actor, ct);
        return settings with { Revision = settings.Revision + 1 };
    }

    private async Task RequireConfigurationAccessAsync(Guid projectId, BomKind kind, string actor, bool edit, CancellationToken ct)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        var category = kind == BomKind.Electrical ? "electrical" : "mechanical";
        if (access is null || !access.Allows(PermissionCodes.ProjectContentView) || !access.Allows($"bom.{category}.row.view"))
            throw new UnauthorizedAccessException("当前账号无权查看该项目的此类 BOM。");
        if (edit && (!access.Allows(BomEditPermission(kind)) || !access.Allows($"bom.{category}.row.update")))
            throw new UnauthorizedAccessException("当前账号无权编辑该项目的此类 BOM 单套配置。");
        if (kind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
            throw new PdmRuleException("仅标准件、非标件和电气件 BOM 支持单套配置。");
    }

    private async Task<BomSetConfigurations> LoadBomSetConfigurationsAsync(Guid projectId, BomKind kind,
        CancellationToken ct, IReadOnlyList<ReleasePackage>? history = null, IReadOnlyList<BomItem>? items = null)
    {
        var stored = await repository.FindBomSetConfigurationsAsync(projectId, kind, ct);
        var demand = await CurrentBomMultiplierAsync(projectId, kind, ct);
        var source = items ?? await ReadCurrentBomAsync(projectId, kind, ct);
        var published = history is null
            ? await repository.ReadPublishedBomSetCountsAsync(projectId, kind, ct)
            : PublishedBomSetCounts(history, projectId, kind);
        return PrepareBomSetConfigurations(projectId, kind, source, demand, stored, published);
    }

    // CAD 料号提前发布后会刷新对账及属性回写记录。它们不改变单套用量和物料，
    // 实例、源版本、工艺、冲突标记、排除状态等仍由原 BOM 指纹逐项核对。
    private static string ConfigurationSourceFingerprint(IEnumerable<BomItem> items) =>
        BomSummaryProjection.Fingerprint(items.Select(item => item with
        {
            PropertyWritebackStatus = null,
            ReconciliationStatus = item.ReconciliationStatus is ReconcileAutoAdded or "SourceMatched"
                ? null : item.ReconciliationStatus,
            ReconciliationNote = null,
            ReconciliationUpdatedBy = null,
            ReconciliationUpdatedAt = null
        }));

    internal static BomSetConfigurations PrepareBomSetConfigurations(Guid projectId, BomKind kind, IReadOnlyList<BomItem> source,
        int demand, BomSetConfigurations? stored, IReadOnlyDictionary<Guid, int>? published = null)
    {
        var available = source.Where(item => item.ProjectId == projectId && item.Kind == kind && IsPublishableBomItem(item)).ToArray();
        var fingerprint = BomSummaryProjection.Fingerprint(available);
        IReadOnlyList<BomSetConfiguration> configurations;
        if (stored is null)
        {
            // 未保存的标准配置也可发布。多次读取及后续首次保存必须使用同一标识。
            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"bom-set:{projectId:N}:{kind}"));
            var id = new Guid(key.AsSpan(0, 16));
            configurations = [new BomSetConfiguration(id, "标准配置", demand,
                available.Select(item => ConfigurationItem(item, item.Quantity)).ToArray())];
        }
        else configurations = stored.Configurations;
        return new BomSetConfigurations(stored?.Revision ?? 0, demand,
            published is null ? configurations : configurations.Select(config => config with { PublishedSets = published.GetValueOrDefault(config.Id) }).ToArray(),
            fingerprint)
        {
            AvailableItems = available,
            // 旧配置保存了完整指纹，内容一致时继续兼容。
            BomChanged = stored is not null && (stored.DemandSets != demand ||
                (stored.BomFingerprint != fingerprint && stored.BomFingerprint != ConfigurationSourceFingerprint(available)))
        };
    }

    public static IReadOnlyDictionary<Guid, int> PublishedBomSetCounts(IEnumerable<ReleasePackage> history, Guid projectId, BomKind kind) =>
        history.Where(p => p.ProjectId == projectId && p.State == ReleasePackageState.Published
                && p.SetSelection?.Configuration is not null && IsBaselineScope(p.Scope, kind))
            .GroupBy(p => p.SetSelection!.Configuration!.ConfigurationId)
            .ToDictionary(group => group.Key, group => group.Sum(p => p.SetSelection!.ReleaseSets));

    private static BomSetConfigurationItem ConfigurationItem(BomItem item, decimal quantity) => new(item.Id, quantity)
    {
        BomQuantity = item.Quantity, DrawingNumber = item.DrawingNumber, Name = item.Name,
        Specification = item.Specification, Brand = item.Brand, Unit = item.Unit
    };

    private static BomSetConfiguration[] NormalizeSetConfigurations(BomSetConfigurations request, BomSetConfigurations current)
    {
        if (request.Configurations is not { Count: > 0 } || request.DemandSets is < 1 or > 1000)
            throw new PdmRuleException("请设置 1 至 1000 套需求，并至少保留一个单套配置。");
        var available = current.AvailableItems.ToDictionary(item => item.Id);
        var prior = current.Configurations.ToDictionary(config => config.Id);
        var configurations = new List<BomSetConfiguration>();
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var config in request.Configurations)
        {
            if (config is null || config.Id == Guid.Empty || !ids.Add(config.Id))
                throw new PdmRuleException("单套配置标识无效或重复，请刷新后再保存。");
            var name = config.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 100 || !names.Add(name))
                throw new PdmRuleException("单套配置名称必填，最多 100 个字符，且不能重名。");
            var published = prior.GetValueOrDefault(config.Id)?.PublishedSets ?? 0;
            if (config.Sets < 1 || config.Sets > current.DemandSets || config.Sets < published)
                throw new PdmRuleException($"「{name}」的需求套数应在 {Math.Max(1, published)} 至 {current.DemandSets} 之间，已按此配置发布 {published} 套。");
            if (config.Items is not { Count: > 0 }) throw new PdmRuleException($"「{name}」请至少选择一项物料。");
            var selected = new HashSet<Guid>();
            var items = new List<BomSetConfigurationItem>();
            foreach (var line in config.Items)
            {
                if (line is null || !available.TryGetValue(line.BomItemId, out var item) || !selected.Add(line.BomItemId))
                    throw new PdmRuleException($"「{name}」含重复或失效的物料，请从当前 BOM 更新并核对。");
                if (line.Quantity is <= 0 or >= 100_000_000m || decimal.Round(line.Quantity, 4) != line.Quantity)
                    throw new PdmRuleException($"「{name}」中“{item.Name}”的单套数量须大于 0、小于 1 亿，且最多保留 4 位小数。");
                U9UnitCatalog.RequireWholeQuantity(line.Quantity, item.Unit, $"「{name}」中“{item.Name}”的单套数量");
                items.Add(ConfigurationItem(item, line.Quantity));
            }
            configurations.Add(new BomSetConfiguration(config.Id, name, config.Sets, items) { PublishedSets = published });
        }
        if (prior.Values.Any(config => config.PublishedSets > 0 && !ids.Contains(config.Id)))
            throw new PdmRuleException("已按套发布的配置须保留，不能删除。");
        if (configurations.Sum(config => (long)config.Sets) != current.DemandSets)
            throw new PdmRuleException($"各配置套数合计须等于 BOM 需求数量 {current.DemandSets} 套。");
        return configurations.ToArray();
    }

    private static BomSetConfiguration RequireReleaseConfiguration(BomSetConfigurations settings,
        Guid configurationId, long revision, string bomFingerprint, int releaseSets)
    {
        if (settings.Revision != revision || settings.BomFingerprint != bomFingerprint)
            throw new PdmConflictException("BOM 或单套配置已变化，请刷新后重新预览。");
        if (settings.BomChanged)
            throw new PdmConflictException("BOM 或需求套数已变化，请先在 BOM 页核对并保存单套配置。");
        var selected = settings.Configurations.SingleOrDefault(config => config.Id == configurationId)
            ?? throw new PdmConflictException("所选单套配置已失效，请重新选择。");
        if (selected.Items.Count == 0) throw new PdmRuleException("所选配置没有可发布的物料。");
        if (releaseSets < 1 || releaseSets > selected.Sets - selected.PublishedSets)
            throw new PdmRuleException($"「{selected.Name}」已发布 {selected.PublishedSets} 套，剩余 {Math.Max(0, selected.Sets - selected.PublishedSets)} 套，请重新填写本次套数。");
        return selected;
    }
}
