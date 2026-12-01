namespace Upton.Pdm.Domain;

public sealed record BomEntryOptions(long Revision, IReadOnlyList<string>? Material,
    IReadOnlyList<string>? SurfaceTreatment, IReadOnlyList<string>? HeatTreatment,
    IReadOnlyList<BomMaterialRule>? MaterialRules = null)
{
    public static BomEntryOptions Empty { get; } = new(0, [], [], []);
}

public sealed record BomMaterialRule(string Material, IReadOnlyList<string>? SurfaceTreatment,
    IReadOnlyList<string>? HeatTreatment, string? Note);
