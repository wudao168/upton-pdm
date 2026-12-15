namespace Upton.Pdm.Domain;

public static class WorkshopPermissions
{
    public const string View = "workshop.view";
    public const string Assign = "workshop.assign";
    public const string Manage = "workshop.manage";
    public static readonly string[] Codes = [View, Assign, Manage];

    public static IReadOnlyList<PermissionDefinition> Definitions() =>
    [
        new(View, "查看装配场地", "装配场地", "查看当前公司的车间布局和场地占用情况，仅显示获准查看的项目信息。", Sensitive: true)
        {
            Scope = "company", Action = "view", Routes = [new("GET", "/api/workshop-layout")]
        },
        new(Assign, "分配及释放装配场地", "装配场地", "为授权项目分配或释放场地，撤销时仍需具备相关项目权限。", Sensitive: true)
        {
            Scope = "project", Action = "edit", Dependencies = [View, PermissionCodes.ProjectView],
            Routes = [
                new("POST", "/api/workshop-layout/allocations") { ProjectAuthorizedByHandler = true },
                new("POST", "/api/workshop-layout/release") { ProjectAuthorizedByHandler = true }
            ]
        },
        new(Manage, "管理装配场地布局", "装配场地", "维护当前公司的车间、尺寸、位置、墙体和障碍物。项目场地分配须另行授权。", Sensitive: true)
        {
            Scope = "company", Action = "edit", Dependencies = [View],
            Routes = [new("PUT", "/api/workshop-layout/plan")]
        }
    ];
}
