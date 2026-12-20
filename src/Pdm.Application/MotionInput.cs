using System.Globalization;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>Validate the saved input and component snapshots without recalculating or changing selections.</summary>
public static class MotionInput
{
    private const double Limit = 1e12;
    private const int BrandLength = 100;
    private static readonly string[] Names = ["X", "Y", "Z"];
    private static readonly string[] PlanKeys =
    [
        "revision", "id", "date", "projectId", "project", "projectName", "customer", "product", "item", "tester", "company",
        "mode", "drive", "method", "profile", "notes", "angle", "payload", "tool", "span", "offset", "safety",
        "maxInertia", "life", "target", "share", "syncRpm", "syncTorque", "axes", "steps"
    ];
    private static readonly string[] PlanWithBrandKeys = [.. PlanKeys, "autoBrands"];
    private static readonly string[] BrandKeys = ["motor", "gear", "actuator"];
    private static readonly string[] AxisKeys =
    [
        "kind", "stroke", "speed", "accel", "decel", "mass", "friction", "external", "armX", "armY", "armZ",
        "precision", "radial", "axial", "motor", "gear", "actuator", "lockMotor", "lockGear", "lockActuator"
    ];
    private static readonly string[] StepKeys = ["name", "loaded", "wait", "target"];
    private static readonly string[] ComponentKeys = ["brand", "series", "model", "source", "kind", "params"];
    // Keep the same public parameter vocabulary as motionFields.ts. Unknown fields cannot be reopened by the UI.
    private static readonly HashSet<string> ParameterKeys = new(StringComparer.Ordinal)
    {
        "cost", "mass", "length", "flange", "shaft", "inFlange", "inShaft", "carriage", "ratio", "rated", "peak",
        "ratedRpm", "rpm", "power", "inertia", "brake", "peakTime", "regen", "efficiency", "backlash", "radial",
        "axial", "lead", "stroke", "speed", "accel", "force", "momentX", "momentY", "momentZ", "load", "accuracy",
        "dynamic", "buckling", "tension", "pitch", "teeth",
        "supportSpan", "compressionSpan", "rootDiameter", "supportType"
    };

    public static void Validate(JsonElement data, Guid id)
    {
        // Earlier revision 1 snapshots did not include automatic selection preferences.
        var hasBrands = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("autoBrands", out _);
        var plan = Fields(data, hasBrands ? PlanWithBrandKeys : PlanKeys);
        if (hasBrands)
        {
            var brands = Fields(plan["autoBrands"], BrandKeys);
            foreach (var key in BrandKeys) _ = Text(brands[key], BrandLength);
        }
        if (plan["revision"].ValueKind != JsonValueKind.Number || !plan["revision"].TryGetInt32(out var revision) || revision != 1 ||
            !Guid.TryParse(Text(plan["id"]), out var actual) || actual != id ||
            !DateOnly.TryParseExact(Text(plan["date"]), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new PdmRuleException("运动选型方案编号、版本或日期无效。");
        foreach (var field in new[] { "projectId", "project", "projectName", "customer", "product", "company", "tester" })
            _ = Text(plan[field]);
        _ = Text(plan["item"], required: true);
        _ = Text(plan["notes"], 1000);
        var mode = Text(plan["mode"]);
        var drive = Text(plan["drive"]);
        var profile = Text(plan["profile"]);
        if (mode is not ("水平单轴" or "垂直单轴" or "倾斜单轴" or "双列同步轴" or "XY 两轴" or "XZ 两轴" or "XYZ 三轴" or "双列 XY" or "双列 XYZ") ||
            drive is not ("单列驱动" or "单侧驱动" or "机械联动" or "双伺服同步") ||
            mode.StartsWith("双列", StringComparison.Ordinal) == (drive == "单列驱动") ||
            Text(plan["method"]) is not ("自动选型" or "指定选型" or "已有方案校核") ||
            profile is not ("梯形" or "S 曲线"))
            throw new PdmRuleException("请核对运动模式、驱动方式、选型方式和运动曲线。");
        Number(plan["angle"], max: 90);
        Number(plan["safety"], 1, 100);
        Number(plan["offset"], -1e6, 1e6);
        Number(plan["span"], .01, 1e6);
        Number(plan["maxInertia"], min: .01);
        Number(plan["share"], min: 50, max: 100);
        foreach (var field in new[] { "payload", "tool", "life", "target", "syncRpm", "syncTorque" }) Number(plan[field]);

        var axes = Fields(plan["axes"], Names);
        var limits = new Dictionary<string, AxisLimits>(StringComparer.Ordinal);
        foreach (var axis in Names)
        {
            var active = mode == "垂直单轴" ? axis == "Z" : axis == "X" || mode.Contains(axis, StringComparison.Ordinal);
            limits[axis] = ValidateAxis(axes[axis], active);
        }
        var steps = plan["steps"];
        if (steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() is < 1 or > 60)
            throw new PdmRuleException("请设置 1 至 60 个运动步骤。");
        var previous = new Dictionary<string, double> { ["X"] = 0, ["Y"] = 0, ["Z"] = limits["Z"].Stroke };
        var cycle = 0d;
        var rampFactor = (profile == "S 曲线" ? Math.PI / 2 : 1) / 1000;
        foreach (var step in steps.EnumerateArray())
        {
            var row = Fields(step, StepKeys);
            _ = Text(row["name"], 80, required: true);
            Flag(row["loaded"]);
            var wait = Number(row["wait"], max: 86400);
            var target = Fields(row["target"], Names);
            var duration = 0d;
            foreach (var axis in Names)
            {
                var limit = limits[axis];
                // Compare absolute positions at input precision, never rounded display values or accumulated deltas.
                var position = Number(target[axis], max: limit.Active ? limit.Stroke : 1e6);
                if (!limit.Active) continue;
                duration = Math.Max(duration, limit.MoveTime(Math.Abs(position - previous[axis]), rampFactor));
                previous[axis] = position;
            }
            cycle += duration + wait;
        }
        if (cycle is <= 0 or > 86400)
            throw new PdmRuleException("请设置有效位移或停留时间，完整动作总时长应在一天内。");
    }

    // Match motion.ts schedule when checking whether a saved sequence can be reopened.
    private readonly record struct AxisLimits(bool Active, double Stroke, double Speed, double Accel, double Decel)
    {
        public double MoveTime(double distance, double factor)
        {
            var v = Math.Min(Speed, Math.Sqrt(2 * distance / (factor / Accel + factor / Decel)));
            var first = v * factor / Accel;
            var last = v * factor / Decel;
            var flat = v == 0 ? 0 : Math.Max(0, distance / v - (first + last) / 2);
            return first + flat + last;
        }
    }

    private static AxisLimits ValidateAxis(JsonElement data, bool active)
    {
        var axis = Fields(data, AxisKeys);
        var kind = Text(axis["kind"]);
        if (kind is not ("screw" or "belt"))
            throw new PdmRuleException("请核对运动轴传动类型。");
        foreach (var field in new[] { "armX", "armY", "armZ" }) Number(axis[field], -1e6, 1e6);
        foreach (var field in new[] { "mass", "friction", "radial", "axial", "external" }) Number(axis[field]);
        foreach (var field in new[] { "lockMotor", "lockGear", "lockActuator" }) Flag(axis[field]);
        Product(axis["motor"], "motor");
        if (axis["gear"].ValueKind != JsonValueKind.Null)
        {
            var gear = Product(axis["gear"], "gear");
            if (active && !gear.TryGetProperty("ratio", out _)) throw new PdmRuleException("请填写所用减速机的减速比。");
        }
        var actuator = Product(axis["actuator"], kind);
        if (active && !actuator.TryGetProperty("lead", out _) &&
            !(kind == "belt" && actuator.TryGetProperty("pitch", out _) && actuator.TryGetProperty("teeth", out _)))
            throw new PdmRuleException("请填写电缸每转行程，或补全同步带的节距和带轮齿数。");
        double Dimension(string key) => Number(axis[key], 1e-6, 1e6);
        _ = Dimension("precision");
        return new(active, Dimension("stroke"), Dimension("speed"), Dimension("accel"), Dimension("decel"));
    }

    private static JsonElement Product(JsonElement data, string kind)
    {
        var product = Fields(data, ComponentKeys);
        if (Text(product["kind"]) != kind)
            throw new PdmRuleException("选定的部件与传动类型不匹配，请重新选择。");
        _ = Text(product["brand"], BrandLength, required: true);
        _ = Text(product["model"], 100, required: true);
        _ = Text(product["series"], 100);
        _ = Text(product["source"], 1000);
        var parameters = product["params"];
        if (parameters.ValueKind != JsonValueKind.Object) throw InvalidFields();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in parameters.EnumerateObject())
        {
            var name = parameter.Name;
            if (!ParameterKeys.Contains(name) || !names.Add(name) || names.Count > 50)
                throw new PdmRuleException("部件参数名或数量不符合要求，请核对所选部件。");
            if (name is "supportSpan" or "compressionSpan" or "rootDiameter" or "supportType")
            {
                if (kind != "screw") throw new PdmRuleException("仅滚珠丝杠可填写支撑参数和螺纹底径。");
                if (name == "supportType")
                {
                    var support = Number(parameter.Value, 1, 4);
                    if (support != Math.Truncate(support)) throw new PdmRuleException("请选择有效的丝杠支撑方式。");
                }
                else Number(parameter.Value, .01, 1e6);
                continue;
            }
            var positive = name is "ratio" or "lead" or "efficiency" or "pitch" or "teeth" or "inertia" or "rated"
                or "peak" or "rpm" or "ratedRpm" or "speed" or "accel" or "power" or "force";
            Number(parameter.Value, max: name == "efficiency" ? 1 : Limit, positive: positive);
        }
        if (kind == "screw" && parameters.TryGetProperty("rootDiameter", out var root) &&
            parameters.TryGetProperty("shaft", out var shaft) && root.GetDouble() > shaft.GetDouble())
            throw new PdmRuleException("丝杠螺纹底径不能大于公称直径。");
        return parameters;
    }

    private static PdmRuleException InvalidFields() => new("运动选型方案字段缺失、重复或无效，请检查方案后重试。");

    private static Dictionary<string, JsonElement> Fields(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw InvalidFields();
        var fields = new Dictionary<string, JsonElement>(expected.Length, StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value) || fields.Count > expected.Length) throw InvalidFields();
        if (fields.Count != expected.Length || !expected.All(fields.ContainsKey)) throw InvalidFields();
        return fields;
    }

    private static string Text(JsonElement field, int max = 256, bool required = false)
    {
        if (field.ValueKind != JsonValueKind.String) throw InvalidFields();
        var text = field.GetString()!;
        if (text.Length > max || required && string.IsNullOrWhiteSpace(text))
            throw new PdmRuleException("请检查方案、步骤或部件的名称、型号和文字长度。");
        return text.Trim();
    }

    private static double Number(JsonElement field, double min = 0, double max = Limit, bool positive = false)
    {
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetDouble(out var n) ||
            !double.IsFinite(n) || n < min || n > max || positive && n == 0)
            throw new PdmRuleException("运动选型参数超出范围，请检查输入数值。");
        return n;
    }

    private static void Flag(JsonElement field)
    {
        if (field.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw InvalidFields();
    }
}
