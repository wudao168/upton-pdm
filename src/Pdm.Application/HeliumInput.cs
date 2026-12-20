using System.Globalization;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>Keep the source inputs only. Unreachable targets are valid analysis scenarios.</summary>
public static class HeliumInput
{
    private static readonly string[] PumpFields =
        ["sv", "wau", "svName", "wauName", "svSpeed", "svUltimate", "wauSpeed", "maxDelta", "curve"];
    private static readonly string[] BranchFields =
        ["mainPipe", "mainDiameter", "mainLength", "mainBends", "mainExtra"];

    private static Dictionary<string, string> TextFields(JsonElement data, bool root, bool grouped)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in data.EnumerateObject())
        {
            if (!names.Add(field.Name) || field.Name.Length is 0 or > 80)
                throw new PdmRuleException("氦检方案字段无效或重复，请重新打开方案。");
            if (root && (field.Name == "revision" || grouped && field.Name == "pumpGroups")) continue;
            var max = field.Name switch { "curve" => 64000, "notes" => 4096, _ => 256 };
            if (field.Value.ValueKind != JsonValueKind.String || field.Value.GetString()!.Length > max)
                throw new PdmRuleException("氦检方案只接受输入参数，请检查数据格式及文本长度。");
            fields.Add(field.Name, field.Value.GetString()!.Trim());
        }
        return fields;
    }

    public static void Validate(JsonElement data, Guid id)
    {
        const string metadataError = "氦检方案编号、版本或日期无效。";
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("revision", out var rev) ||
            rev.ValueKind != JsonValueKind.Number || !rev.TryGetInt32(out var version) || version is not (1 or 2))
            throw new PdmRuleException(metadataError);

        var fields = TextFields(data, root: true, grouped: version == 2);
        string Field(string key) => fields.GetValueOrDefault(key, "");
        if (!Guid.TryParse(Field("id"), out var actual) || actual != id ||
            !DateOnly.TryParseExact(Field("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new PdmRuleException(metadataError);
        if (Field("item").Length == 0) throw new PdmRuleException("请填写方案名称。");
        if (!fields.ContainsKey("projectId")) throw new PdmRuleException("请核对氦检方案的项目编号。");

        static PdmRuleException Invalid() => new("请检查真空箱尺寸、泵组、检漏仪、气路和工艺参数。");
        double Number(string key, bool allowZero = false) =>
            double.TryParse(Field(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && n <= 1e9 && (n > 0 || allowZero && n == 0) ? n : throw Invalid();
        var volume = Field("shape") switch
        {
            "矩形" => Number("length") * Number("width") * Number("height") / 1e6,
            "圆柱" => Math.PI * Math.Pow(Number("diameter"), 2) * Number("height") / 4e6,
            "直接输入" => Number("chamberVolume"),
            _ => throw Invalid()
        };
        var start = Number("startPressure");
        var partTarget = Number("partTarget");
        var quantity = Number("quantity");
        if (!double.IsFinite(volume) || volume - Number("occupied", true) < 0.001 ||
            quantity % 1 != 0 || quantity > 10000 ||
            start > 2000 || Number("targetPressure") >= start ||
            partTarget >= start || partTarget >= Number("fillPressure") * 1000 ||
            Number("concentration") > 100 || Number("recovery", true) > 100 ||
            Field("connection") is not ("前级保压" or "箱侧并抽"))
            throw Invalid();
        foreach (var name in new[] { "detector", "mode", "backing", "holding" })
            if (Field(name).Length == 0) throw Invalid();
        foreach (var name in new[] { "partVolume", "backingSpeed", "maxInlet", "minLeak",
                     "testDiameter", "foreDiameter", "limit", "measureTime" })
            _ = Number(name);
        foreach (var name in new[] { "gasLoad", "leak", "background", "noise", "testLength", "foreLength" })
            _ = Number(name, true);
        if (!Field("mode").StartsWith("GROSS", StringComparison.Ordinal) && Field("mode") != "粗检") _ = Number("heSpeed");
        if (Field("holding") != "无")
        {
            _ = Number("holdingSpeed");
            _ = Number("holdDiameter");
        }
        if (version == 1)
        {
            // Legacy snapshots use identical trains and a single main line. Never rewrite them on read or retry.
            var groups = Number("groups");
            if (groups % 1 != 0 || groups > 100 || Field("sv") == "" || Field("wau") == "") throw Invalid();
            _ = Number("svSpeed");
            _ = Number("mainDiameter");
            _ = Number("mainLength", true);
            if (Field("wau") != "无") _ = Number("wauSpeed");
            if (Field("curve").Length > 0) ValidateCurve(Field("curve"));
            return;
        }

        if (fields.ContainsKey("groups") || PumpFields.Any(fields.ContainsKey) ||
            Field("mainConnection") is not ("分别接箱" or "共用主抽阀") ||
            !data.TryGetProperty("pumpGroups", out var pumps) || pumps.ValueKind != JsonValueKind.Array ||
            pumps.GetArrayLength() is < 1 or > 100)
            throw new PdmRuleException("请核对主抽连接方式，并配置 1 至 100 个独立泵组。");
        if (Field("mainConnection") == "共用主抽阀") ValidateBranch(fields, "共用主管");
        var index = 0;
        foreach (var pump in pumps.EnumerateArray())
        {
            ++index;
            try { ValidatePump(pump); }
            catch (PdmRuleException error) { throw new PdmRuleException($"第 {index} 组泵，{error.Message}"); }
        }
    }

    private static bool InRange(Dictionary<string, string> fields, string key, double min, double max, bool integer = false) =>
        fields.TryGetValue(key, out var value) &&
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
        n >= min && n <= max && (!integer || n % 1 == 0);

    private static void ValidateBranch(Dictionary<string, string> fields, string name)
    {
        if (string.IsNullOrEmpty(fields.GetValueOrDefault("mainPipe")) ||
            !InRange(fields, "mainDiameter", 0.1, 5000) || !InRange(fields, "mainLength", 0, 1000) ||
            !InRange(fields, "mainBends", 0, 100, integer: true) || !InRange(fields, "mainExtra", 0, 1000))
            throw new PdmRuleException($"请检查{name}的管径、长度、弯头数及附加长度。");
    }

    private static void ValidatePump(JsonElement pump)
    {
        if (pump.ValueKind != JsonValueKind.Object) throw new PdmRuleException("请填写独立的泵和支管参数。");
        var fields = TextFields(pump, root: false, grouped: true);
        if (fields.Count != PumpFields.Length + BranchFields.Length ||
            !PumpFields.All(fields.ContainsKey) || !BranchFields.All(fields.ContainsKey))
            throw new PdmRuleException("泵组字段不完整或含无效字段。");
        if (fields["sv"] == "" || !InRange(fields, "svSpeed", 1e-4, 1e6) || !InRange(fields, "svUltimate", 0, 1e3))
            throw new PdmRuleException("请检查旋片泵型号、抽速与极限总压。");
        if (fields["wau"] == "" || fields["wau"] != "无" &&
            (!InRange(fields, "wauSpeed", 1e-4, 1e6) || !InRange(fields, "maxDelta", 1e-4, 1e3)))
            throw new PdmRuleException("请检查罗茨泵型号、抽速与允许压差。");
        ValidateBranch(fields, "支管");
        if (fields["curve"] != "") ValidateCurve(fields["curve"]);
    }

    private static void ValidateCurve(string curve)
    {
        const StringSplitOptions options = StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries;
        var rows = curve.Split(['\n', ';', '；'], options);
        if (rows.Length is < 2 or > 300)
            throw new PdmRuleException("抽速曲线请填写 2～300 行。");
        var pressures = new HashSet<double>();
        foreach (var row in rows)
        {
            var pair = row.Contains(',') || row.Contains('，')
                ? row.Split([',', '，'], StringSplitOptions.TrimEntries)
                : row.Split((char[]?)null, options);
            if (pair.Length != 2 ||
                !double.TryParse(pair[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ||
                !double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) ||
                !(p is >= 1e-10 and <= 1e5 && speed is >= 0 and <= 1e6) || !pressures.Add(p))
                throw new PdmRuleException("请按“绝压,抽速”填写曲线，压力点不能重复。");
        }
    }
}
