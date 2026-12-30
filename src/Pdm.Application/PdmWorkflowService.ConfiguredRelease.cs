using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    public async Task<(ReleaseScope Scope, ReleaseSetSelection Selection)> PreviewSetReleaseAsync(
        Guid projectId, BomKind kind, BomSetReleaseRequest request, string actor, CancellationToken ct)
    {
        var access = await RequireReleaseScopeAsync(projectId, FormalScopeForKind(kind), actor, "release.create", ct);
        if (!access.Allows(kind == BomKind.Electrical ? "bom.electrical.row.view" : "bom.mechanical.row.view"))
            throw new UnauthorizedAccessException("当前账号没有此类 BOM 的查看权限。");
        await RequireProjectWorkAsync(projectId, ct);
        return await CalculateSetReleaseAsync(projectId, kind, request, ct);
    }

    private async Task<(ReleaseScope Scope, ReleaseSetSelection Selection)> CalculateSetReleaseAsync(
        Guid projectId, BomKind kind, BomSetReleaseRequest request, CancellationToken ct, Guid? reviewingPackageId = null)
    {
        var history = await repository.ListReleasePackagesAsync(projectId, ct);
        // 送审后复核的是当前包冻结的预览，不能把本包再当作另一笔审批占用。
        if (reviewingPackageId.HasValue)
            history = history.Where(package => package.Id != reviewingPackageId.Value).ToArray();
        var sheet = await LoadBomSetConfigurationsAsync(projectId, kind, ct, history);
        if (sheet.AvailableItems.Any(item => item.HistoricalOrigin is not null))
            throw new PdmRuleException("本类含按项目总量维护的历史明细，请按物料发布变更，不可按套换算。");
        var configuration = RequireReleaseConfiguration(sheet, request.ConfigurationId,
            request.Revision, request.BomFingerprint, request.Sets);
        var previous = LatestPublishedBaseline(history, kind, null);
        var scope = previous is null ? FormalScopeForKind(kind) : kind switch
        {
            BomKind.Standard => ReleaseScope.StandardSupplement,
            BomKind.NonStandard => ReleaseScope.NonStandardSupplement,
            _ => ReleaseScope.ElectricalSupplement
        };
        var published = configuration.PublishedSets;
        var available = sheet.AvailableItems.Where(IsPublishableBomItem).ToDictionary(item => item.Id);
        if (configuration.Items.Count == 0)
            throw new PdmRuleException("所选配置没有物料，请先在 BOM 页维护单套配置。");
        var configured = configuration.Items.Select(row =>
        {
            if (!available.TryGetValue(row.BomItemId, out var item))
                throw new PdmConflictException("配置内有物料已删除或不再参与发布，请先从 BOM 更新配置。");
            U9UnitCatalog.RequireWholeQuantity(row.Quantity, item.Unit, item.Name);
            return item with { Quantity = row.Quantity };
        }).ToArray();
        var historicalVersion = previous is null
            ? await repository.FindLatestBomVersionAsync(projectId, kind, BomVersionState.Released, ct) : null;
        var rows = BomSetReleaseCalculator.Calculate(projectId, kind, configured, request.Sets, history, historicalVersion);
        var previewKey = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            projectId, kind, sheet.Revision, sheet.BomFingerprint, configuration.Id, configuration.Sets,
            count = request.Sets, published, previousId = previous?.Id, rows
        })));
        var snapshot = new BomSetReleaseSnapshot(configuration.Id, configuration.Name, sheet.Revision,
            sheet.BomFingerprint, previewKey, configuration.Items, rows);
        return (scope, new ReleaseSetSelection(configuration.Sets, published, request.Sets, previous?.Id)
            { Configuration = snapshot });
    }

    private async Task RequireSetPreviewAsync(ReleasePackage package, CancellationToken ct)
    {
        if (package.SetSelection?.AdjustedSetRevision is long revision)
        {
            var currentSheet = await repository.FindBomSetConfigurationsAsync(package.ProjectId, ReleaseScopeBomKind(package.Scope), ct);
            if ((currentSheet?.Revision ?? 0) != revision)
                throw new PdmConflictException("单套配置已变更，请重新核对所选物料的增减数量后再提交。");
        }
        if (package.SetSelection?.Configuration is not { } frozen) return;
        var request = new BomSetReleaseRequest(frozen.ConfigurationId, frozen.Revision,
            package.SetSelection.ReleaseSets, frozen.BomFingerprint);
        var current = await CalculateSetReleaseAsync(package.ProjectId, ReleaseScopeBomKind(package.Scope), request, ct, package.Id);
        if (current.Scope != package.Scope || current.Selection.Configuration!.PreviewKey != frozen.PreviewKey)
            throw new PdmConflictException("配置或物料已发布量发生变化，请回到 BOM 页重新预览并创建草稿。");
    }

    // 工程 BOM 保留原单套用量，另行冻结每个实例的累计需求。未选行延续上期数量。
    private async Task<ReleaseSetSelection?> FreezeDemandQuantitiesAsync(ReleaseSetSelection? selection, ReleasePackage? previous,
        BomKind kind, IReadOnlyList<BomItem> snapshot, IReadOnlyList<BomItem> selected, int multiplier, CancellationToken ct)
    {
        if (selection?.Configuration is null && previous?.SetSelection?.DemandQuantities is null) return selection;
        var old = BaselineItems(previous, kind).ToDictionary(item => item.Id);
        var selectedIds = selected.Select(item => item.Id).ToHashSet();
        var totals = new Dictionary<Guid, decimal>();
        var issued = new Dictionary<Guid, decimal>();
        var configuredGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (selection?.Configuration is null && previous is not null && selected.Count > 0)
        {
            var sheet = await LoadBomSetConfigurationsAsync(previous.ProjectId, kind, ct);
            foreach (var issuedConfig in sheet.Configurations.Where(c => c.PublishedSets > 0))
                foreach (var row in issuedConfig.Items)
                    issued[row.BomItemId] = issued.GetValueOrDefault(row.BomItemId) + issuedConfig.PublishedSets * row.Quantity;
            foreach (var row in sheet.AvailableItems.Where(row => issued.ContainsKey(row.Id)))
                configuredGroups.Add(BomReleaseAggregation.MaterialKey(row));
            if (selected.Any(item => configuredGroups.Contains(BomReleaseAggregation.MaterialKey(item))))
            {
                selection ??= new ReleaseSetSelection(sheet.DemandSets, multiplier, 0, previous.Id);
                selection = selection with { AdjustedSetRevision = sheet.Revision };
            }
        }
        foreach (var item in snapshot)
        {
            if (selectedIds.Contains(item.Id) && configuredGroups.Contains(BomReleaseAggregation.MaterialKey(item)))
                totals[item.Id] = issued.GetValueOrDefault(item.Id);
            else if (old.TryGetValue(item.Id, out var prior)
                && (!selectedIds.Contains(item.Id) || item.Quantity == prior.Quantity
                    && BomReleaseAggregation.MaterialKey(item) == BomReleaseAggregation.MaterialKey(prior)))
                totals[item.Id] = previous!.DemandQuantity(prior);
            else
                totals[item.Id] = item.TotalDemand(multiplier);
        }
        if (selection?.Configuration is { } config)
        {
            var perSet = config.Items.ToDictionary(item => item.BomItemId, item => item.Quantity);
            var retained = snapshot.Where(item => !selectedIds.Contains(item.Id))
                .GroupBy(BomReleaseAggregation.MaterialKey)
                .ToDictionary(group => group.Key, group => group.Sum(item => totals[item.Id]), StringComparer.OrdinalIgnoreCase);
            foreach (var line in config.Rows)
            {
                // 额度按料号及单位共享。扣除同组本次未选的冻结实例，避免把历史用量记在两个配置中。
                var ids = line.SourceBomItemIds;
                var remaining = Math.Max(line.TargetQuantity, line.PublishedQuantity) - retained.GetValueOrDefault(line.MaterialKey);
                if (ids.Count == 0 || remaining < 0)
                    throw new PdmConflictException("本次下发明细与已发布数量不一致，请重新预览。");
                foreach (var id in ids)
                {
                    if (!totals.ContainsKey(id) || !perSet.TryGetValue(id, out var quantity))
                        throw new PdmConflictException("发布范围与配置不一致，请重新预览。");
                    totals[id] = Math.Min(remaining, quantity * selection.ReleaseSets);
                    remaining -= totals[id];
                }
                foreach (var id in ids)
                {
                    if (remaining == 0) break;
                    if (!old.TryGetValue(id, out var prior) || BomReleaseAggregation.MaterialKey(prior) != line.MaterialKey) continue;
                    var carry = Math.Min(remaining, previous!.DemandQuantity(prior));
                    totals[id] += carry;
                    remaining -= carry;
                }
                totals[ids[0]] += remaining;
            }
        }
        selection ??= new ReleaseSetSelection(multiplier, multiplier, 0, previous?.Id);
        return selection with { DemandQuantities = totals };
    }
}
