namespace Upton.Pdm.Domain;

public static class DesignToolsPermissions
{
    public const string Use = "design-tools.use";
    public const string CycleTimeRoute = "/api/design-tools/cycle-time";
    public const string GageRoute = "/api/design-tools/gage";
    public const string MachineRoute = "/api/design-tools/machine";
    public const string GrrRoute = "/api/design-tools/grr";
    public const string PressFitRoute = "/api/design-tools/press-fit";
    public const string HeliumRoute = "/api/design-tools/helium";
    public const string MotionRoute = "/api/design-tools/motion";

    private static FunctionRoute[] PersonalReportRoutes(string route) =>
    [
        new("GET", route),
        new("GET", route + "/records"),
        new("GET", route + "/records/{id:guid}"),
        new("POST", route + "/records"),
        new("POST", route + "/print")
    ];

    public static readonly PermissionDefinition Definition = new(Use, "使用设计工具", "设计工具",
        "在授权公司使用节拍分析、Cg/Cgk、Cm/Cmk、GR&R、压装力分析、氦检分析和运动选型，管理本人节拍方案，保存、查询和导出本人分析报告，选择本公司测量员，并按项目权限查阅关联的 GRR 验收报告。", Sensitive: true)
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
            ..PersonalReportRoutes(MachineRoute),
            ..PersonalReportRoutes(GrrRoute),
            new("GET", GrrRoute + "/operators"),
            ..PersonalReportRoutes(PressFitRoute),
            ..PersonalReportRoutes(HeliumRoute),
            ..PersonalReportRoutes(MotionRoute),
            new("GET", "/api/projects/{projectId:guid}/quality-acceptance/grr-records"),
            new("GET", "/api/projects/{projectId:guid}/quality-acceptance/grr-records/{ownerId:guid}/{id:guid}")
        ]
    };
}
