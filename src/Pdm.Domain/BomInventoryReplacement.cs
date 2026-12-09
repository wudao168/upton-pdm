namespace Upton.Pdm.Domain;

public static class BomInventoryReplacement
{
    public static bool Supports(BomKind kind) => kind is BomKind.Standard or BomKind.Electrical;

    public static bool MatchesCode(string? code, string? target) => !string.IsNullOrWhiteSpace(code)
        && string.Equals(code.Trim(), target?.Trim(), StringComparison.OrdinalIgnoreCase);

    public static bool IsActive(BomItem item) =>
        Supports(item.Kind) && MatchesCode(item.DrawingNumber, item.InventoryReplacementMaterialCode);

    public static IReadOnlyList<string> ReadOriginals(BomItem item)
    {
        if (!IsActive(item)) return [];
        if (item.InventoryReplacementOriginalMaterialCodes is { Count: > 0 } codes) return codes;
        return string.IsNullOrWhiteSpace(item.InventoryReplacementOriginalMaterialCode) ? [] : [item.InventoryReplacementOriginalMaterialCode];
    }

    public static BomItem WithOriginals(BomItem item, IEnumerable<string?> originals)
    {
        if (!IsActive(item)) return Normalize(item);
        var values = originals.OfType<string>().Select(code => code.Trim()).Where(code => code.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return item with
        {
            InventoryReplacementOriginalMaterialCode = values.FirstOrDefault(),
            InventoryReplacementOriginalMaterialCodes = values.Length > 1 ? values : null
        };
    }

    public static BomItem Normalize(BomItem item) =>
        IsActive(item) || item.InventoryReplacementMaterialCode is null && item.InventoryReplacementOriginalMaterialCode is null
            && item.InventoryReplacementOriginalMaterialCodes is null ? item : item with
        {
            InventoryReplacementMaterialCode = null,
            InventoryReplacementOriginalMaterialCode = null,
            InventoryReplacementOriginalMaterialCodes = null
        };
}
