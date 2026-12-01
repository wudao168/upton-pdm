using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class BomEntryOptionsRules
{
    public static BomEntryOptions Normalize(BomEntryOptions options)
    {
        var materials = NormalizeList(options.Material, "材质");
        var surface = NormalizeList(options.SurfaceTreatment, "表面处理");
        var heat = NormalizeList(options.HeatTreatment, "热处理");
        return options with
        {
            Material = materials,
            SurfaceTreatment = surface,
            HeatTreatment = heat,
            MaterialRules = NormalizeRules(options.MaterialRules, materials, surface, heat)
        };
    }

    private static BomMaterialRule[] NormalizeRules(IReadOnlyList<BomMaterialRule>? source, string[] materials,
        string[] surface, string[] heat)
    {
        if (source is { Count: > 300 }) throw new PdmRuleException("材质配置最多300条。");

        var byName = new Dictionary<string, BomMaterialRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in source ?? [])
        {
            var name = rule?.Material?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            if (!byName.TryAdd(name, rule!)) throw new PdmRuleException($"材质「{name}」重复，请合并配置。");
        }

        var surfaceByName = surface.ToDictionary(value => value, StringComparer.OrdinalIgnoreCase);
        var heatByName = heat.ToDictionary(value => value, StringComparer.OrdinalIgnoreCase);
        var rules = new List<BomMaterialRule>();
        foreach (var material in materials)
        {
            if (!byName.TryGetValue(material, out var rule)) continue;
            var note = rule.Note?.Trim() ?? "";
            if (note.Length > 500 || note.Any(value => char.IsControl(value) && value is not ('\r' or '\n' or '\t')))
                throw new PdmRuleException("材质备注最多500字，且不能包含特殊控制字符。");
            var allowedSurface = KeepCatalogValues(rule.SurfaceTreatment, surfaceByName, "表面处理");
            var allowedHeat = KeepCatalogValues(rule.HeatTreatment, heatByName, "热处理");
            if (allowedSurface.Length != 0 || allowedHeat.Length != 0 || note.Length != 0)
                rules.Add(new(material, allowedSurface, allowedHeat, note));
        }
        return rules.ToArray();
    }

    private static string[] KeepCatalogValues(IReadOnlyList<string>? source, Dictionary<string, string> catalog, string label)
    {
        var values = NormalizeList(source, label);
        return values.Where(catalog.ContainsKey).Select(value => catalog[value]).ToArray();
    }

    private static string[] NormalizeList(IReadOnlyList<string>? source, string label)
    {
        if (source is { Count: > 300 }) throw new PdmRuleException($"{label}候选项最多300条。");
        var values = (source ?? []).Select(value => value?.Trim() ?? "").Where(value => value.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (values.Any(value => value.Length > 100 || value.Any(char.IsControl)))
            throw new PdmRuleException($"{label}候选项每条最多100字，且应单独占一行。");
        return values;
    }
}
