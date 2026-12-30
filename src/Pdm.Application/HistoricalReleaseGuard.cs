using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// 限制跟随历史来源。手工修改数量、名称或料号不会解除限制。
public static class HistoricalReleaseGuard
{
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
