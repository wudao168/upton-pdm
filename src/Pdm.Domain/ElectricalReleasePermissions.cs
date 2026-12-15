namespace Upton.Pdm.Domain;

/// <summary>电气 BOM 的专用发布授权。共用发布路由，不授予通用发布管理和签批。</summary>
public static class ElectricalReleasePermissions
{
    public const string View = "release.electrical.view";
    public const string Create = "release.electrical.create";
    public const string Edit = "release.electrical.edit";
    public const string Submit = "release.electrical.submit";
    public const string Withdraw = "release.electrical.withdraw";
    public const string Delete = "release.electrical.delete";
    public static readonly string[] Codes = [View, Create, Edit, Submit, Withdraw, Delete];

    public static bool IsElectrical(ReleaseScope scope) => scope is ReleaseScope.ElectricalLongLead
        or ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement;

    public static string? ForOperation(string? operation) => operation switch
    {
        "release.view" => View,
        "release.create" => Create,
        "release.edit" => Edit,
        "release.submit" => Submit,
        "release.withdraw" => Withdraw,
        "release.delete" => Delete,
        _ => null
    };

    public static IReadOnlyList<PermissionDefinition> Definitions()
    {
        PermissionDefinition Write(string code, string name, string description, string action = "edit") =>
            new(code, name, "审批发布", description, Sensitive: true)
            {
                Scope = "project", Action = action, ProjectAuthorization = "role",
                Dependencies = [View, ProjectCenterPermissions.Write, "bom.electrical.row.update"]
            };
        return [
            new(View, "查看电气 BOM 发布记录", "审批发布", "查看本项目的电气长交期、正式版及增补发布记录，仅含电气明细。", Sensitive: true)
            {
                Scope = "project", Action = "view", ProjectAuthorization = "role",
                Dependencies = [PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("release"), "bom.electrical.row.view"]
            },
            Write(Create, "新建电气 BOM 发布包", "选择电气明细并创建发布草稿。", "create"),
            Write(Edit, "编辑电气 BOM 发布草稿", "修改仍可编辑的电气发布草稿。"),
            Write(Submit, "提交电气 BOM 发布包", "检查本包物料关联并提交电气发布审批，不含节点签批。"),
            Write(Withdraw, "撤回电气 BOM 发布包", "在流程允许撤回时撤回电气发布申请。"),
            Write(Delete, "删除电气 BOM 发布草稿", "仅删除可删除的电气发布草稿。", "delete")
        ];
    }
}
