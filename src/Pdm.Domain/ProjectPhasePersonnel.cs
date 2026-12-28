namespace Upton.Pdm.Domain;

public static class ProjectPhasePersonnel
{
    public sealed record Position(string Key, string Name, bool UsesCompanyAccount = false);

    public static IReadOnlyList<Position> Positions { get; } =
    [
        new("ElectricalEngineer", "电气工程师", UsesCompanyAccount: true),
        new("ElectricalHardware", "硬件工程师", UsesCompanyAccount: true),
        new("SoftwareEngineer", "软件工程师", UsesCompanyAccount: true),
        new("StandardProcurement", "标准件采购负责人"),
        new("NonStandardProcurement", "非标件采购负责人"),
        new("NonStandardProduction", "非标件生产负责人"),
        new("MechanicalAssembly", "机械装配"),
        new("ElectricalAssembly", "电气装配"),
        new("ElectricalCommissioning", "调试工程师", UsesCompanyAccount: true),
        new("Acceptance", "验收负责人"),
    ];

    public static IReadOnlyDictionary<string, Position> ByKey { get; } =
        Positions.ToDictionary(position => position.Key, StringComparer.OrdinalIgnoreCase);
}
