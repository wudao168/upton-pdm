namespace Upton.Pdm.Domain;

public static class AuthorizationRoleProjectScope
{
    public const string AssignedProjects = "role-project.assigned";
    public const string MainAndChildren = "role-project.main-and-children";
    public const string DirectProjects = "role-project.direct";
    public const string ProjectManager = "project-manager";
    public const string DesignLead = "design-lead";
    public const string Designer = "designer";
    public const string Sales = "sales";
    public const string Presales = "presales";
    public const string PhasePrefix = "phase:";
    public const string CustomPrefix = "custom:";

    public sealed record Position(string Key, string Name, bool IsActive = true);

    private static readonly Position[] StandardPositions =
    [
        new(ProjectManager, "项目经理（含协同）"),
        new(DesignLead, "主设计"),
        new(Designer, "设计人员"),
        new(PhasePrefix + "ElectricalEngineer", "电气工程师"),
        new(PhasePrefix + "ElectricalHardware", "硬件工程师"),
        new(PhasePrefix + "StandardProcurement", "标准件采购负责人"),
        new(PhasePrefix + "NonStandardProcurement", "非标件采购负责人"),
        new(PhasePrefix + "NonStandardProduction", "非标件生产负责人"),
        new(PhasePrefix + "MechanicalAssembly", "机械装配"),
        new(PhasePrefix + "ElectricalAssembly", "电气装配"),
        new(PhasePrefix + "ElectricalCommissioning", "调试工程师"),
        new(PhasePrefix + "Acceptance", "验收负责人"),
        new(Sales, "销售经理"),
        new(Presales, "售前工程师"),
    ];

    public static bool IsRoleScope(string scope) => scope is MainAndChildren or DirectProjects;

    public static IEnumerable<Position> Positions(IEnumerable<ProjectPositionDefinition> positions) =>
        StandardPositions.Concat(positions.Where(position => !position.IsSystem)
            .Select(position => new Position(CustomPrefix + position.Key, position.Name, position.IsActive)));

    // Suggestions initialize the editor. The permission evaluator only uses saved position keys.
    public static string[] SuggestedPositions(string? roleCode) => roleCode?.ToUpperInvariant() switch
    {
        "PROJECTMANAGER" => [ProjectManager],
        "ENGINEER" or "MECHANICALENGINEER" => [Designer],
        "ELECTRICALENGINEER" => [PhasePrefix + "ElectricalEngineer"],
        "HARDWAREENGINEER" => [PhasePrefix + "ElectricalHardware"],
        "COMMISSIONINGENGINEER" => [PhasePrefix + "ElectricalCommissioning"],
        "SALESMANAGER" => [Sales],
        "PRESALESENGINEER" => [Presales],
        _ => [],
    };
}
