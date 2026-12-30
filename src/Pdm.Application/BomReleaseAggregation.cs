using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record U9ProductionBomSummaryLine(
    string? ParentMaterialCode,
    string MaterialCode,
    string UnitCode,
    decimal Quantity,
    IReadOnlyList<Guid> SourceBomItemIds);

public sealed record U9PurchaseDemandSummaryLine(
    string MaterialCode,
    string UnitCode,
    decimal Quantity,
    IReadOnlyList<Guid> SourceBomItemIds);

public sealed record U9ReleaseBomSummary(
    IReadOnlyList<U9ProductionBomSummaryLine> ProductionStructure,
    IReadOnlyList<U9PurchaseDemandSummaryLine> PurchaseDemand,
    string Sha256)
{
    public IReadOnlyList<ReleaseQuantityLine> DemandChanges { get; init; } = [];
}

public static class BomReleaseAggregation
{
    // 历史受限行只供查阅。需求、制造和提前抵扣都要在按料号分组前排除，不能误抵同号的正常行。
    internal static bool IsDemandItem(BomItem row) =>
        !row.IsHistoricalRestricted && !row.IsManuallyExcluded && !row.IsReleaseExcluded && !row.IsPendingRemoval;

    public static U9ReleaseBomSummary BuildForHistory(ReleasePackage package, IEnumerable<ReleasePackage> history)
    {
        var packages=history.ToArray();
        var configured = package.SetSelection?.Configuration is not null;
        var summary = BuildCore(package, configured ? [] : PriorLongLeadItems(package, packages));
        if (!configured && package.Scope is not (ReleaseScope.StandardSupplement or ReleaseScope.NonStandardSupplement or ReleaseScope.ElectricalSupplement))
            return summary;
        var kind = package.Scope switch
        {
            ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement => BomKind.Standard,
            ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement => BomKind.NonStandard,
            _ => BomKind.Electrical
        };
        var changes=ReleaseQuantityComparison.Build(package,kind,packages);
        if (kind == BomKind.NonStandard
            && package.NonStandardBomSnapshot.Any(item => item.CopiedFromBomItemId.HasValue
                && !item.IsManuallyExcluded && !item.IsReleaseExcluded && !item.IsPendingRemoval
                && item.Quantity > 0 && string.IsNullOrWhiteSpace(item.DrawingNumber)))
            throw new PdmConflictException("非标件副本尚未分配独立料号，无法生成 U9 需求，请核对终审及料号回填结果。");
        var demand=changes.Where(line=>line.NewDemand>0).Select(line=>new U9PurchaseDemandSummaryLine(
            line.MaterialCode.Trim().ToUpperInvariant(),line.UnitCode,line.NewDemand,line.SourceBomItemIds.Order().ToArray())).ToArray();
        var canonical=summary.Sha256+"\n"+string.Join('\n',changes.Select(line=>
            $"{line.MaterialKey}|{line.PreviousBaselineQuantity.ToString(CultureInfo.InvariantCulture)}|{line.EarlyReleasedCredit.ToString(CultureInfo.InvariantCulture)}|{line.TargetQuantity.ToString(CultureInfo.InvariantCulture)}"));
        return summary with{PurchaseDemand=demand,DemandChanges=changes,
            Sha256=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant()};
    }

    // 终审前未分号的非标件按实例区分。分号后沿用料号与单位，保持历史基线的扣减口径。
    public static string MaterialKey(BomItem item)
    {
        var unit = U9UnitCatalog.NormalizeBomUnit(item.Unit);
        if (string.IsNullOrWhiteSpace(item.DrawingNumber))
        {
            if (item.CopiedFromBomItemId.HasValue) return $"copy:{item.Id:N}|{unit}";
            if (item.Kind is BomKind.NonStandard or BomKind.Mechanical) return $"item:{item.Id:N}|{unit}";
        }
        return $"{item.DrawingNumber.Trim().ToUpperInvariant()}|{unit}";
    }

    // U9 的历史总量是首次下发前已存在的需求，不能再次采购。已有 PLM 冻结量优先。
    internal static decimal HistoricalTotal(IEnumerable<BomItem> rows) =>
        rows.Sum(row => row.HistoricalOrigin is { IsRestricted: false } origin && origin.Code.Equals(row.DrawingNumber.Trim(), StringComparison.OrdinalIgnoreCase)
            && origin.Unit == U9UnitCatalog.NormalizeBomUnit(row.Unit) ? origin.Total : 0m);

    public static IReadOnlyList<BomItem> PriorLongLeadItems(ReleasePackage package, IEnumerable<ReleasePackage> history)
    {
        var longLeadScope = package.Scope switch
        {
            ReleaseScope.StandardFormal => ReleaseScope.StandardLongLead,
            ReleaseScope.NonStandardWithDrawing => ReleaseScope.NonStandardLongLead,
            ReleaseScope.ElectricalFormal => ReleaseScope.ElectricalLongLead,
            _ => (ReleaseScope?)null
        };
        if (!longLeadScope.HasValue) return [];
        return history.Where(previous => previous.ProjectId == package.ProjectId && previous.Id != package.Id
                && previous.Scope == longLeadScope.Value
                && previous.State == ReleasePackageState.Published
                && previous.PublishedAt.HasValue
                && (!package.PublishedAt.HasValue || previous.PublishedAt <= package.PublishedAt))
            .SelectMany(previous => ReleasedItems(previous)
                .Where(IsDemandItem)
                .Select(item => item with { Quantity = previous.DemandQuantity(item) }))
            .ToArray();
    }

    public static IReadOnlyDictionary<string, decimal> PriorQuantities(IEnumerable<BomItem> items) =>
        items.Where(item => !item.IsHistoricalRestricted).GroupBy(MaterialKey)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Quantity));

    public static IReadOnlyDictionary<string, decimal> PriorQuantities(
        IEnumerable<BomItem> priorItems,
        IEnumerable<BomItem> currentItems)
    {
        var priorRows = DemandRows(priorItems);
        if (priorRows.All(item => !string.IsNullOrWhiteSpace(item.DrawingNumber)))
            return PriorQuantities(priorRows);
        var currentRows = DemandRows(currentItems);
        var uniquePriorTrackingIds = priorRows.Where(item => item.ReleaseTrackingId != Guid.Empty)
            .GroupBy(item => item.ReleaseTrackingId)
            .Where(group => group.Select(item => item.Id).Distinct().Take(2).Count() == 1)
            .Select(group => group.Key).ToHashSet();
        var currentById = currentRows.DistinctBy(item => item.Id).ToDictionary(item => item.Id);
        var currentByTrackingId = currentRows.Where(item => uniquePriorTrackingIds.Contains(item.ReleaseTrackingId))
            .GroupBy(item => item.ReleaseTrackingId)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        return priorRows
            .GroupBy(item =>
            {
                // 已取号的发布量属于冻结时的料号。只有未取号的历史行按来源承接首次取号。
                if (!string.IsNullOrWhiteSpace(item.DrawingNumber)) return MaterialKey(item);
                var current = currentById.GetValueOrDefault(item.Id) ?? currentByTrackingId.GetValueOrDefault(item.ReleaseTrackingId);
                return current is not null && U9UnitCatalog.NormalizeBomUnit(current.Unit) == U9UnitCatalog.NormalizeBomUnit(item.Unit)
                    ? MaterialKey(current) : MaterialKey(item);
            }, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Quantity), StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<BomItem> DemandRows(IEnumerable<BomItem> items) =>
        items is IReadOnlyList<BomItem> list && !list.Any(row => row.IsHistoricalRestricted)
            ? list : items.Where(row => !row.IsHistoricalRestricted).ToArray();

    public static U9ReleaseBomSummary Build(ReleasePackage package, IReadOnlyList<BomItem>? priorLongLeadItems = null) =>
        package.SetSelection?.Configuration is null ? BuildCore(package, priorLongLeadItems) : BuildForHistory(package, []);

    private static U9ReleaseBomSummary BuildCore(ReleasePackage package, IReadOnlyList<BomItem>? priorLongLeadItems)
    {
        var items = ReleasedItems(package)
            .Where(IsDemandItem)
            .Where(item => !string.IsNullOrWhiteSpace(item.DrawingNumber) && item.Quantity > 0)
            .GroupBy(item => item.Id)
            .Select(group => group.First())
            .Select(item => item with { Quantity = package.DemandQuantity(item) })
            .Where(item => item.Quantity > 0)
            .ToArray();

        var production = items
            .GroupBy(item => new
            {
                ParentKey = string.IsNullOrWhiteSpace(item.ParentDrawingNumber)
                    ? $"unassigned:{item.Id:N}"
                    : item.ParentDrawingNumber.Trim().ToUpperInvariant(),
                MaterialCode = item.DrawingNumber.Trim().ToUpperInvariant(),
                UnitCode = U9UnitCatalog.NormalizeBomUnit(item.Unit)
            })
            .Select(group => new U9ProductionBomSummaryLine(
                group.First().ParentDrawingNumber?.Trim(),
                group.Key.MaterialCode,
                group.Key.UnitCode,
                group.Sum(item => item.Quantity),
                group.Select(item => item.Id).Order().ToArray()))
            .OrderBy(line => line.ParentMaterialCode ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(line => line.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(line => line.UnitCode, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var priorQuantities = package.Scope is ReleaseScope.StandardFormal or ReleaseScope.NonStandardWithDrawing or ReleaseScope.ElectricalFormal
            ? PriorQuantities(priorLongLeadItems ?? [], items)
            : new Dictionary<string, decimal>();
        var creditHistory = package.Scope is ReleaseScope.StandardFormal or ReleaseScope.NonStandardWithDrawing or ReleaseScope.ElectricalFormal
            or ReleaseScope.StandardSupplement or ReleaseScope.NonStandardSupplement or ReleaseScope.ElectricalSupplement;
        var purchase = items
            .GroupBy(item => new
            {
                MaterialCode = item.DrawingNumber.Trim().ToUpperInvariant(),
                UnitCode = U9UnitCatalog.NormalizeBomUnit(item.Unit)
            })
            .Select(group => new U9PurchaseDemandSummaryLine(
                group.Key.MaterialCode,
                group.Key.UnitCode,
                Math.Max(0, group.Sum(item => item.Quantity) - (creditHistory ? HistoricalTotal(group) : 0) - priorQuantities.GetValueOrDefault($"{group.Key.MaterialCode}|{group.Key.UnitCode}")),
                group.Select(item => item.Id).Order().ToArray()))
            .Where(line => line.Quantity > 0)
            .OrderBy(line => line.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(line => line.UnitCode, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var canonical = string.Join('\n', production.Select(line =>
                $"P|{line.ParentMaterialCode?.Trim().ToUpperInvariant()}|{line.MaterialCode}|{line.UnitCode}|{line.Quantity.ToString(CultureInfo.InvariantCulture)}|{string.Join(",", line.SourceBomItemIds)}")
            .Concat(purchase.Select(line =>
                $"D|{line.MaterialCode}|{line.UnitCode}|{line.Quantity.ToString(CultureInfo.InvariantCulture)}|{string.Join(",", line.SourceBomItemIds)}")));
        var sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        return new U9ReleaseBomSummary(production, purchase, sha256);
    }

    private static IEnumerable<BomItem> ReleasedItems(ReleasePackage package)
    {
        if (package.Scope == ReleaseScope.StandardLongLead) return package.StandardBomSnapshot;
        if (package.Scope == ReleaseScope.NonStandardLongLead) return package.NonStandardBomSnapshot;
        if (package.Scope == ReleaseScope.ElectricalLongLead) return package.ElectricalBomSnapshot;
        if (package.StandardBomSnapshot.Count + package.NonStandardBomSnapshot.Count + package.ElectricalBomSnapshot.Count > 0)
            return package.StandardBomSnapshot.Concat(package.NonStandardBomSnapshot).Concat(package.ElectricalBomSnapshot);
        return package.MechanicalBomSnapshot.Concat(package.ElectricalBomSnapshot);
    }
}
