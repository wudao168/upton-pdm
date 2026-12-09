namespace Upton.Pdm.Domain;

public static class DesignToolsPermissions
{
    public const string Use = "design-tools.use";
    public const string CycleTimeRoute = "/api/design-tools/cycle-time";
    public const string GageRoute = "/api/design-tools/gage";

    public static readonly PermissionDefinition Definition = new(Use, "使用设计工具", "设计工具",
        "在授权公司使用节拍计算和 Cg/Cgk 分析，查询、保存、编辑或删除本人节拍方案，并保存、查看及打印本人量具分析。", Sensitive: true)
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
            new("GET", GageRoute + "/print")
        ]
    };
}
