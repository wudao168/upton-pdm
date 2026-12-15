namespace Upton.Pdm.Domain;

public static class DesignToolsPermissions
{
    public const string Use = "design-tools.use";
    public const string CycleTimeRoute = "/api/design-tools/cycle-time";
    public const string GageRoute = "/api/design-tools/gage";
    public const string MachineRoute = "/api/design-tools/machine";
    public const string GrrRoute = "/api/design-tools/grr";

    public static readonly PermissionDefinition Definition = new(Use, "使用设计工具", "设计工具",
        "在授权公司使用节拍计算、Cg/Cgk、Cm/Cmk 和 GRR 分析，管理本人节拍方案，保存、查询和导出本人分析报告，选择本公司测量员，并按项目权限查阅关联的 GRR 验收报告。", Sensitive: true)
    {
        Scope = "company",
        Action = "use",
        Routes = [
            new("GET", CycleTimeRoute),
            new("GET", CycleTimeSchemeRoutes.Collection),
            new("GET", CycleTimeSchemeRoutes.Detail),
            new("POST", CycleTimeSchemeRoutes.Collection),
            new("PATCH", CycleTimeSchemeRoutes.Batch),
            new("DELETE", CycleTimeSchemeRoutes.Detail),
            new("GET", GageRoute),
            new("GET", GageRoute + "/records"),
            new("GET", GageRoute + "/records/{id:guid}"),
            new("POST", GageRoute + "/records"),
            new("GET", GageRoute + "/print"),
            new("GET", MachineRoute),
            new("GET", MachineRoute + "/records"),
            new("GET", MachineRoute + "/records/{id:guid}"),
            new("POST", MachineRoute + "/records"),
            new("POST", MachineRoute + "/print"),
            new("GET", GrrRoute),
            new("GET", GrrRoute + "/operators"),
            new("GET", GrrRoute + "/records"),
            new("GET", GrrRoute + "/records/{id:guid}"),
            new("POST", GrrRoute + "/records"),
            new("POST", GrrRoute + "/print"),
            new("GET", "/api/projects/{projectId:guid}/quality-acceptance/grr-records"),
            new("GET", "/api/projects/{projectId:guid}/quality-acceptance/grr-records/{ownerId:guid}/{id:guid}")
        ]
    };
}
