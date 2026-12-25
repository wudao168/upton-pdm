namespace Upton.Pdm.Domain;

public static class PurchaseCostPermissions
{
    public const string StandardView = "standard-library.purchase-cost.view";
    public const string Manage = "settings.purchase-cost.manage";

    internal static IEnumerable<PermissionDefinition> Definitions()
    {
        yield return new(StandardView, "查看标准物料未税成本", "标准物料", "查看当前公司标准物料的未税成本及 U9C 采购来源。", Sensitive: true)
        { Scope = "company", Action = "view", Dependencies = [PermissionCodes.StandardLibraryView] };
        yield return new(Manage, "管理未税成本同步设置", "系统接口", "维护当前公司的采购组织、显示倍率和同步计划，并发起采购成本同步。", Sensitive: true)
        {
            Scope = "company", Action = "edit",
            Routes = [new("GET", "/api/purchase-cost/settings"), new("PUT", "/api/purchase-cost/settings"), new("POST", "/api/purchase-cost/synchronize")]
        };
    }
}

public sealed record PurchaseCostDetail(decimal? Amount, string Currency, string Status, decimal? OriginalUnitPrice = null,
    string? OriginalUnit = null, string? PurchaseDocument = null, DateTimeOffset? PurchasedAt = null, DateTimeOffset? SynchronizedAt = null);
