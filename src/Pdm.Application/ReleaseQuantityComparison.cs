using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ReleaseQuantityLine(string MaterialKey, string MaterialCode, string Name, string UnitCode,
    IReadOnlyList<Guid> SourceBomItemIds, decimal FrozenBaseQuantity, int Multiplier,
    decimal PreviousBaselineQuantity, decimal EarlyReleasedCredit, decimal TargetQuantity)
{
    public BomKind Kind { get; init; }
    public decimal BaselineChange => TargetQuantity - PreviousBaselineQuantity;
    public decimal DemandChange => BaselineChange - EarlyReleasedCredit;
    public decimal NewDemand => Math.Max(0,DemandChange);
    public decimal ReducedDemand => Math.Max(0,-DemandChange);
}

/// <summary>发布需求的数量对照，不是库存实发或退料台账。提前量仅在物料首次纳入正式基线时抵扣。</summary>
public static class ReleaseQuantityComparison
{
    public static IReadOnlyList<BomItem> FrozenItems(ReleasePackage package, BomKind kind) =>
        FrozenItems(package, kind, false);

    // 审核详情仍可查看冻结历史，数量对照与需求只读取可下发项。
    internal static IReadOnlyList<BomItem> FrozenDemandItems(ReleasePackage package, BomKind kind) =>
        FrozenItems(package, kind, true);

    private static IReadOnlyList<BomItem> FrozenItems(ReleasePackage package, BomKind kind, bool demandOnly)
    {
        var items = kind switch
        {
            BomKind.Standard => package.StandardBomSnapshot,
            BomKind.NonStandard => package.NonStandardBomSnapshot,
            _ => package.ElectricalBomSnapshot
        };
        var versionId = kind switch
        {
            BomKind.Standard => package.StandardBomVersionId,
            BomKind.NonStandard => package.NonStandardBomVersionId,
            _ => package.ElectricalBomVersionId
        };
        if(items.Count==0 && !versionId.HasValue && kind!=BomKind.Electrical)
            items=package.MechanicalBomSnapshot.Where(item=>kind==BomKind.Standard?item.Kind==BomKind.Standard:item.Kind is BomKind.NonStandard or BomKind.Mechanical).ToArray();
        return items.Where(item => demandOnly ? BomReleaseAggregation.IsDemandItem(item)
                : !item.IsManuallyExcluded && !item.IsReleaseExcluded && !item.IsPendingRemoval)
            .DistinctBy(item=>item.Id).ToArray();
    }

    internal sealed record Comparison(IReadOnlyList<BomItem> Current, IReadOnlyList<BomItem> Previous,
        ReleasePackage? PreviousPackage, IReadOnlyList<ReleaseQuantityLine> Lines);

    public static IReadOnlyList<ReleaseQuantityLine> Build(ReleasePackage package, BomKind kind, IEnumerable<ReleasePackage> history) =>
        Compare(package, kind, history).Lines;

    internal sealed record History(
        IReadOnlyList<ReleasePackage> Baselines, IReadOnlyList<BomItem> Previous,
        IReadOnlyDictionary<string, decimal> BaselineTotals, IReadOnlyDictionary<string, decimal> EarlyTotals)
    {
        public decimal PublishedQuantity(string key) => BaselineTotals.GetValueOrDefault(key) + EarlyTotals.GetValueOrDefault(key);
    }

    // 首批按套可能只覆盖部分物料。历史长交期中从未纳入任一正式基线的行仍须保留在备料和 U9 结构中。
    internal static IReadOnlyList<(ReleasePackage Package, BomItem Item)> DeferredLongLead(
        ReleasePackage? baseline, IReadOnlyList<ReleasePackage> history)
    {
        if (baseline?.SetSelection?.DemandQuantities is null || baseline.PublishedAt is null) return [];
        var (kind, scope) = baseline.Scope switch
        {
            ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement => (BomKind.Standard, ReleaseScope.StandardLongLead),
            ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement => (BomKind.NonStandard, ReleaseScope.NonStandardLongLead),
            _ => (BomKind.Electrical, ReleaseScope.ElectricalLongLead)
        };
        var published = history.Where(package => package.ProjectId == baseline.ProjectId
            && package.State == ReleasePackageState.Published && package.PublishedAt <= baseline.PublishedAt).DistinctBy(p => p.Id).ToArray();
        var early = published.Where(package => package.Scope == scope).SelectMany(package =>
            FrozenDemandItems(package, kind).Select(item => (Package: package, Item: item))).ToArray();
        if (early.Length == 0) return [];
        var pending = ReadHistory(kind, early.Select(pair => pair.Item).ToArray(), published).EarlyTotals;
        return early.Where(pair => pending.ContainsKey(BomReleaseAggregation.MaterialKey(pair.Item))).ToArray();
    }

    internal static History ReadHistory(BomKind kind, IReadOnlyList<BomItem> current, IEnumerable<ReleasePackage> published)
    {
        var (formal, supplement, early) = kind switch
        {
            BomKind.Standard => (ReleaseScope.StandardFormal, ReleaseScope.StandardSupplement, ReleaseScope.StandardLongLead),
            BomKind.NonStandard => (ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardSupplement, ReleaseScope.NonStandardLongLead),
            _ => (ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement, ReleaseScope.ElectricalLongLead)
        };
        var packages = published.DistinctBy(package => package.Id).ToArray();
        var baselines = packages.Where(package => package.Scope == ReleaseScope.LegacyCombined
                || package.Scope == formal || package.Scope == supplement)
            .OrderByDescending(previous=>previous.PublishedAt).ThenByDescending(previous=>previous.CreatedAt)
            .ThenByDescending(previous=>previous.Number,StringComparer.Ordinal).ToArray();
        var previous = baselines.Length > 0 ? FrozenDemandItems(baselines[0], kind) : [];
        var previousTotals = BomReleaseAggregation.PriorQuantities(
            previous.Select(item => item with { Quantity = baselines[0].DemandQuantity(item) }), current).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var earlyItems = packages.Where(package => package.Scope == early)
            .SelectMany(package => FrozenDemandItems(package, kind).Select(item => item with { Quantity = package.DemandQuantity(item) }));
        var earlyTotals = BomReleaseAggregation.PriorQuantities(earlyItems, current);
        if (baselines.Length > 0 && earlyTotals.Count > 0)
        {
            // 长交期只在首次进入正式基线时抵扣。后续减量、删除再恢复都不可复用这笔提前量。
            var covered = BomReleaseAggregation.PriorQuantities(baselines.SelectMany(package => FrozenDemandItems(package, kind)), current);
            earlyTotals = earlyTotals.Where(pair => !covered.ContainsKey(pair.Key)).ToDictionary();
        }
        foreach (var group in current.Where(row => row.HistoricalOrigin is { IsRestricted: false }).GroupBy(BomReleaseAggregation.MaterialKey))
        {
            var total = BomReleaseAggregation.HistoricalTotal(group);
            if (total > 0) previousTotals.TryAdd(group.Key, total);
        }
        return new History(baselines, previous, previousTotals, earlyTotals);
    }

    internal static Comparison Compare(ReleasePackage package, BomKind kind, IEnumerable<ReleasePackage> history)
    {
        var current=FrozenDemandItems(package,kind);
        var multiplier=Math.Max(1,package.WholeSetMultiplier);
        var isSupplement = package.Scope is ReleaseScope.StandardSupplement or ReleaseScope.NonStandardSupplement or ReleaseScope.ElectricalSupplement;
        var isFormal = package.Scope is ReleaseScope.StandardFormal or ReleaseScope.NonStandardWithDrawing or ReleaseScope.ElectricalFormal;
        var prior = ReadHistory(kind, current, isSupplement || isFormal ? PreviousPublishedPackages(package, history) : []);
        var previousPackage = isSupplement ? prior.Baselines.FirstOrDefault() : null;
        var previous = isSupplement ? prior.Previous : [];
        var previousTotals = isSupplement ? prior.BaselineTotals : new Dictionary<string, decimal>();
        var configuredDemand = package.SetSelection?.Configuration is null ? null
            : BomSetReleaseCalculator.FrozenRows(package, current).GroupBy(entry => BomReleaseAggregation.MaterialKey(entry.Item))
                .ToDictionary(group => group.Key, group => (Net: group.Sum(entry => entry.Row.Quantity),
                    Batch: group.Sum(entry => entry.Row.BatchQuantity)));
        var groups=current.GroupBy(BomReleaseAggregation.MaterialKey).ToDictionary(group=>group.Key,group=>group.ToArray());
        var oldGroups=previous.GroupBy(BomReleaseAggregation.MaterialKey).ToDictionary(group=>group.Key,group=>group.ToArray());
        var lines=groups.Keys.Union(previousTotals.Keys,StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)
            .Select(key=>
            {
                var members=groups.GetValueOrDefault(key)??[];
                var first=members.FirstOrDefault()??oldGroups.GetValueOrDefault(key)?.FirstOrDefault()
                    ??previous.First(item=>BomReleaseAggregation.MaterialKey(item)==key);
                var quantity=members.Sum(item=>item.Quantity);
                var lineMultiplier = members.Any(row => row.HistoricalOrigin is not null) ? 1 : multiplier;
                var target = members.Sum(package.DemandQuantity);
                var baseline = previousTotals.GetValueOrDefault(key, isFormal ? BomReleaseAggregation.HistoricalTotal(members) : 0m);
                var credit = members.Length > 0 ? prior.EarlyTotals.GetValueOrDefault(key) : 0;
                if (configuredDemand is not null && members.Length > 0)
                {
                    // 按套包只下发冻结的本批差额。超出累计套需的已发量结转，未选物料沿用旧需求。
                    var batch = configuredDemand.GetValueOrDefault(key);
                    var issued = target - batch.Net;
                    if (issued < 0) throw new PdmConflictException("按套发布的新增需求超过冻结总量，请核对发布记录。");
                    credit = Math.Min(issued, credit);
                    baseline = issued - credit;
                    lineMultiplier = batch.Batch > 0 ? package.SetSelection!.ReleaseSets : 0;
                    quantity = lineMultiplier > 0 ? batch.Batch / lineMultiplier : 0;
                }
                return new ReleaseQuantityLine(key,first.DrawingNumber,first.Name,U9UnitCatalog.NormalizeBomUnit(first.Unit),
                    (members.Length>0?members:oldGroups.GetValueOrDefault(key)??[]).Select(item=>item.Id).ToArray(),quantity,lineMultiplier,baseline,credit,target){Kind=kind};
            }).ToArray();
        return new(current, previous, previousPackage, lines);
    }

    internal static IEnumerable<ReleasePackage> PreviousPublishedPackages(ReleasePackage package, IEnumerable<ReleasePackage> history) =>
        history.Where(previous=>previous.ProjectId==package.ProjectId && previous.Id!=package.Id
            && previous.State==ReleasePackageState.Published && previous.PublishedAt.HasValue
            && (!package.RootDocumentId.HasValue || !previous.RootDocumentId.HasValue || previous.RootDocumentId==package.RootDocumentId)
            && Precedes(previous,package));

    private static bool Precedes(ReleasePackage previous,ReleasePackage package)
    {
        if(!package.PublishedAt.HasValue)return true;
        var time=previous.PublishedAt!.Value.CompareTo(package.PublishedAt.Value);
        return time<0 || time==0 && (previous.CreatedAt<package.CreatedAt
            || previous.CreatedAt==package.CreatedAt && StringComparer.Ordinal.Compare(previous.Number,package.Number)<0);
    }
}
