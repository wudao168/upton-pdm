using System.Globalization;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class GrrInput
{
    public const int MaximumParts = 25;
    public const int MaximumOperators = 10;
    public const int MaximumTrials = 10;

    private static string Text(JsonElement data, string key, int max = 120)
    {
        if (!data.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { } text || text.Length > max)
            throw new PdmRuleException("GRR 报告字段缺失或超长，请检查录入内容。");
        return text.Trim();
    }

    private static double Number(string? text)
    {
        if (text is null || text.Length > 40 || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            || !double.IsFinite(number))
            throw new PdmRuleException("请检查测量数据和计算参数，数值须为有效数字。");
        return number;
    }

    private static JsonElement Property(JsonElement data, string key, JsonValueKind kind)
    {
        if (!data.TryGetProperty(key, out var result) || result.ValueKind != kind)
            throw new PdmRuleException("GRR 报告格式无效，请检查研究设置和原始读数。");
        return result;
    }

    private static int Integer(JsonElement data, string key)
    {
        if (!Property(data, key, JsonValueKind.Number).TryGetInt32(out var value))
            throw new PdmRuleException("研究版本和重复次数须为整数。");
        return value;
    }

    public static string[] Validate(JsonElement data, Guid id)
    {
        if (Integer(data, "revision") != 1 || !Guid.TryParse(Text(data, "id"), out var bodyId) || bodyId != id
            || !DateOnly.TryParseExact(Text(data, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new PdmRuleException("请填写有效的测试日期并核对报告编号。");
        foreach (var key in new[] { "projectId", "project", "projectName", "customer", "product", "code", "item", "unit", "device", "serial", "alpha", "lower", "upper", "width" })
            Text(data, key);
        if (Text(data, "decision") is not ("" or "同意" or "不同意"))
            throw new PdmRuleException("请选择有效的结果确认选项。");
        Text(data, "note", 500);

        var method = Text(data, "method");
        var spec = Text(data, "spec");
        var template = Text(data, "template");
        if (method is not ("anova" or "range") || spec is not ("none" or "width" or "limits" or "upper")
            || template is not ("general" or "leak") || Text(data, "preset") is not ("standard" or "custom"))
            throw new PdmRuleException("请选择有效的分析方法、公差方式和判定标准。");
        if (Number(Text(data, "sigma")) <= 0 || method == "anova" && Number(Text(data, "alpha")) is <= 0 or >= 1)
            throw new PdmRuleException("研究变差倍数须大于 0，交互显著性水平须大于 0 且小于 1。");
        if (spec == "limits" && Number(Text(data, "upper")) <= Number(Text(data, "lower"))
            || spec == "width" && Number(Text(data, "width")) <= 0)
            throw new PdmRuleException("请填写有效公差，规格上限须大于下限。");
        if (spec == "upper") Number(Text(data, "upper"));

        var rule = Property(data, "rule", JsonValueKind.Object);
        var basis = Text(rule, "basis");
        var pass = Number(Text(rule, "pass"));
        var warn = Number(Text(rule, "warn"));
        var ndc = Number(Text(rule, "ndc"));
        if (basis is not ("study" or "tolerance") || basis == "tolerance" && spec == "none"
            || pass < 0 || warn <= pass || ndc < 1 || ndc > 9007199254740991 || Math.Truncate(ndc) != ndc
            || new[] { "passInclusive", "warnInclusive", "requireNdc" }.Any(key => !rule.TryGetProperty(key, out var value)
                || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            throw new PdmRuleException("请检查主判据、公差、判定阈值和 ndc 最低值。");

        var leak = Property(data, "leak", JsonValueKind.Object);
        foreach (var key in new[] { "pressure", "pressureUnit", "fill", "stabilize", "test", "exhaust" })
            Text(leak, key);
        if (template == "leak")
        {
            Number(Text(leak, "pressure"));
            var exhaust = Text(leak, "exhaust");
            if (string.IsNullOrWhiteSpace(Text(leak, "pressureUnit")) || Number(Text(leak, "fill")) < 0
                || Number(Text(leak, "stabilize")) < 0 || Number(Text(leak, "test")) <= 0
                || exhaust.Length > 0 && Number(exhaust) < 0)
                throw new PdmRuleException("请填写有效的气密测试压力、单位和各阶段时间。");
        }
        var trials = Integer(data, "trials");
        var operators = Property(data, "operators", JsonValueKind.Array);
        var parts = Property(data, "parts", JsonValueKind.Array);
        if (trials is < 2 or > MaximumTrials || operators.GetArrayLength() is < 2 or > MaximumOperators
            || parts.GetArrayLength() is < 2 or > MaximumParts)
            throw new PdmRuleException("样件数、测量人数或重复次数超出支持范围。");
        var ids = operators.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= 120 } account
                ? account.Trim()
                : throw new PdmRuleException("测量员字段格式无效，请重新选择或留空。")).ToArray();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || Text(part, "label", 80) is not { Length: > 0 } label || !labels.Add(label))
                throw new PdmRuleException("请填写互不重复的样件编号。");
            var values = Property(part, "values", JsonValueKind.Array);
            if (values.GetArrayLength() != ids.Length) throw new PdmRuleException("测量读数组数与测量人数不一致。");
            foreach (var group in values.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Array || group.GetArrayLength() != trials) throw new PdmRuleException("读数数量与重复次数不一致。");
                foreach (var reading in group.EnumerateArray())
                    Number(reading.ValueKind == JsonValueKind.String ? reading.GetString() : null);
            }
        }
        return ids;
    }
}
