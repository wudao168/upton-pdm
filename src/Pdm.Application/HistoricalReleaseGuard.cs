using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// 限制跟随历史来源。手工修改数量、名称或料号不会解除限制。
public static class HistoricalReleaseGuard
{
    public const string SupplementOnly = "本类 BOM 已有历史基线，仅可通过增补/变更发布实际变化。";

    // 判断整个专业，不能只检查勾选的物料。新加的手工行也应走同一次增补。
    public static void RequireScope(ReleaseScope scope, IEnumerable<BomItem> rows)
    {
        var kind = scope switch
        {
            ReleaseScope.StandardFormal or ReleaseScope.StandardLongLead => BomKind.Standard,
            ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardLongLead => BomKind.NonStandard,
            ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalLongLead => BomKind.Electrical,
            _ => (BomKind?)null
        };
        if ((kind.HasValue || scope == ReleaseScope.LegacyCombined)
            && rows.Any(row => row.HistoricalOrigin is not null && (!kind.HasValue || row.Kind == kind)))
            throw new PdmRuleException(SupplementOnly);
    }

    // 首次增补逐行比对同步快照，后续已纳入的行改用最近冻结值。顺延的历史行仍按原基线比较。
    internal static HashSet<Guid> UnchangedIds(IReadOnlyList<BomItem> items, IReadOnlyList<BomItem> previous)
    {
        var prior = previous.Where(row => row.HistoricalOrigin is not null).ToDictionary(row => row.Id);
        var unchanged = new HashSet<Guid>();
        foreach (var row in items)
        {
            if (row.HistoricalOrigin is null) continue;
            if (!prior.TryGetValue(row.Id, out var old))
            {
                if (HistoricalDetailService.Unchanged(row)) unchanged.Add(row.Id);
                continue;
            }
            if (BomSupplementSnapshot.SameValues(row, old)) unchanged.Add(row.Id);
        }
        return unchanged;
    }

    public static string Issue(BomItem row) =>
        $"历史基线物料「{row.HistoricalOrigin?.Code ?? row.DrawingNumber}」标记为{row.HistoricalRestrictionLabel}，仅供维护，不能采购、发布或下发 U9。请先核对物料状态和历史来源。";

    public static void RequireAllowed(IEnumerable<BomItem> items)
    {
        if (items.FirstOrDefault(row => row.IsHistoricalRestricted) is { } restricted)
            throw new PdmRuleException(Issue(restricted));
    }

    // 正式包亦可携带其他专业的只读基线，只检查本次实际交付的专业。
    public static void RequireAllowed(ReleasePackage package)
    {
        if (package.Scope is ReleaseScope.ElectricalDrawing or ReleaseScope.Nameplate) return;
        if (package.Scope is ReleaseScope.LegacyCombined or ReleaseScope.PlannedOutsidePurchase)
        {
            RequireAllowed(package.StandardBomSnapshot);
            RequireAllowed(package.NonStandardBomSnapshot);
            RequireAllowed(package.MechanicalBomSnapshot);
            RequireAllowed(package.ElectricalBomSnapshot);
            return;
        }
        var kind = BomHeaderService.HeaderKind(package.Scope);
        var rows = ProjectBomU9SyncService.CategorySnapshot(package, kind);
        RequireAllowed(rows);
        if (kind == ProjectBomHeaderKind.Standard && package.StandardBomVersionId is null)
            RequireAllowed(package.MechanicalBomSnapshot.Where(item => item.Kind == BomKind.Standard));
        if (kind == ProjectBomHeaderKind.NonStandard && package.NonStandardBomVersionId is null)
            RequireAllowed(package.MechanicalBomSnapshot.Where(item => item.Kind is BomKind.NonStandard or BomKind.Mechanical));
    }
}

// 明细同步不要求绑定表头。直接写入接口也须按实际 U9 账套和母件复核，不依赖客户端传项目号。
public interface IHistoricalBomWriteRestrictions
{
    Task<bool> ContainsRestrictedComponentsAsync(string enterprise, string organization, string mother, string version,
        IReadOnlySet<string> codes, CancellationToken ct);
}
