#nullable enable
namespace Upton.Pdm.Domain;

// Shared with the .NET Framework add-in. Unknown values remain unclassified.
public static class MechanicalBomClassification
{
    public static System.Collections.Generic.IReadOnlyList<string> Values { get; } =
        System.Array.AsReadOnly(new[] { "标准件", "非标件", "虚拟件", "部件图" });

    public static string? Normalize(string? value, bool isVirtual = false)
    {
        if (isVirtual) return "虚拟件";
        var label = value?.Trim();
        foreach (var choice in Values)
            if (label == choice) return choice;
        return null;
    }

    public static bool StopAt(string? classification) =>
        classification != "部件图";
}
