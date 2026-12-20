using System.Globalization;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>Validate the immutable input snapshot. Calculated values are never supplied by the client.</summary>
public static class PressFitInput
{
    private static readonly Lazy<Dictionary<string, int>[]> Limits = new(() =>
    {
        using var file = typeof(PressFitInput).Assembly.GetManifestResourceStream("PressFitLimits.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, int>[]>(file)!;
    });

    public static void Validate(JsonElement data, Guid id)
    {
        static PdmRuleException Invalid() => new("请检查压装方案的尺寸、公差、材料和摩擦系数。");
        string Field(string key) => data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString()!.Length <= 120 ? value.GetString()!.Trim() : throw Invalid();
        double Number(string key) => double.TryParse(Field(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.IsFinite(n) && Math.Abs(n) <= 1e9 ? n : throw Invalid();

        if (!Guid.TryParse(Field("id"), out var actual) || actual != id ||
            !data.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
            !revision.TryGetInt32(out var version) || version != 1 ||
            !DateOnly.TryParseExact(Field("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new PdmRuleException("压装报告编号、版本或日期无效。");
        foreach (var key in new[] { "projectId", "project", "projectName", "customer", "product", "item", "lube", "shaftMaterial", "hubMaterial" })
            _ = Field(key);
        if (Field("item").Length == 0) throw new PdmRuleException("请填写方案名称。");
        var mode = Field("mode");
        var d = Number(mode == "diameters" ? "bore" : "diameter");
        var hub = Number("hub");
        var inner = Number("inner");
        double lower, upper, holeLow = 0, holeHigh = 0;
        switch (mode)
        {
            case "diameters":
            case "direct":
                var delta = mode == "direct" ? Number("delta") : (Number("outer") - d) * 1000;
                var spread = Number("spread");
                lower = delta - spread;
                upper = delta + spread;
                break;
            case "limits":
                lower = Number("shaftLow");
                upper = Number("shaftHigh");
                holeLow = Number("holeLow");
                holeHigh = Number("holeHigh");
                break;
            case "iso":
                var fit = Field("fit");
                if (d <= 3 || fit is not ("n6" or "p6" or "r6" or "s6")) throw Invalid();
                var row = Limits.Value.FirstOrDefault(r => d <= r["max"]) ?? throw Invalid();
                lower = row[fit];
                upper = lower + row["IT6"];
                holeHigh = row["H7"];
                break;
            default: throw Invalid();
        }
        if (!(inner >= 0 && inner < d && d < hub && Number("length") > 0 &&
              lower <= upper && holeLow <= holeHigh && d + Math.Min(lower,holeLow) / 1000 > inner &&
              d + Math.Max(upper,holeHigh) / 1000 < hub &&
              Number("shaftE") > 0 && Number("hubE") > 0 && Number("shaftNu") is >= 0 and < 0.5 &&
              Number("hubNu") is >= 0 and < 0.5 && Number("frictionSpread") >= 0 && Number("friction") > Number("frictionSpread")))
            throw Invalid();
        foreach (var key in new[] { "shaftYield", "hubYield", "limit" })
            if (Field(key) != "" && !(Number(key) > 0)) throw Invalid();
    }
}
