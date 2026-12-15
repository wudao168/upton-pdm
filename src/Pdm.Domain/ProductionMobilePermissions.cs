namespace Upton.Pdm.Domain;

public static class ProductionMobilePermissions
{
    public const string Use = "production.mobile.use";
    public const string ManageLabels = "production.labels.manage";
    public const string Obsolete = "document.obsolete";

    public static IReadOnlyList<string> LegacyLabelCodes { get; } =
        ["production.labels.print", "production.labels.reprint", "production.printers.manage", "production.printers.dispatch"];

    public static bool RequiresExplicitGrant(string code) => code == Use || code == Obsolete
        || code.StartsWith("production.labels.", StringComparison.Ordinal)
        || code.StartsWith("production.printers.", StringComparison.Ordinal);

    internal static IEnumerable<PermissionDefinition> Definitions()
    {
        yield return new(Use, "使用生产执行 App", "生产执行", "仅访问当前公司内获准访问的项目；业务操作仍须具备对应工序权限。")
        { Scope = "project", Action = "view", Dependencies = [PermissionCodes.ProjectContentView] };
        yield return new(ManageLabels, "管理包装标签", "生产执行", "可打印、补打有权查看的项目的包装标签。有公司范围授权时，可配置本公司的包装打印机及工作站账号，并通过绑定本人的工作站处理打印任务。", true)
        { Scope = "project", Action = "print" };
        foreach (var legacy in LegacyLabelCodes)
            yield return new(legacy, "已合并的包装权限", "生产执行") { Hidden = true };
        yield return new(Obsolete, "作废图档", "项目图档", "作废所选图档，关联发布记录的生产使用同时停止；需要发布管理及文件夹发布权限。", true)
        { Scope = "project", Action = "delete", Dependencies = ["document.view", PermissionCodes.ReleaseManage],
            Routes = [new("POST", "/api/documents/{documentId}/obsolete")] };
    }
}
