using System.Globalization;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class GageInput
{
    public static void Validate(JsonElement data, Guid id, GageReportKind kind = GageReportKind.Capability)
    {
        if (data.ValueKind != JsonValueKind.Object || !Guid.TryParse(Text(data, "id"),out var identity) || identity!=id ||
            !data.TryGetProperty("revision",out var version) || version.ValueKind!=JsonValueKind.Number || !version.TryGetInt32(out var v) || v!=1 ||
            !data.TryGetProperty("params",out var rows) || rows.ValueKind!=JsonValueKind.Array ||
            rows.EnumerateArray().Any(row=>row.ValueKind!=JsonValueKind.Object || new[]{"name","value","unit","note"}.Any(key=>!HasString(row, key))) ||
            Text(data,"decision") is not ("" or "同意" or "不同意") ||
            !data.TryGetProperty("values",out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is < 10 or > 1000)
            throw new PdmRuleException("请检查样本数据、测试参数和确认意见。");

        var samples = values.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.String ? Number(value.GetString()!) : double.NaN).ToArray();
        if (samples.Any(value => !double.IsFinite(value)))
            throw new PdmRuleException("样本读数须为有效数字。");
        var origin = samples[0];
        var offset = samples.Average(value => value - origin);
        var deviation = Math.Sqrt(samples.Sum(value => Math.Pow((value - origin) - offset, 2)) / (samples.Length - 1));
        if (kind == GageReportKind.Machine)
            ValidateMachine(data, origin, offset, deviation);
        else
            ValidateGage(data, origin, offset, deviation);
    }

    private static void ValidateGage(JsonElement data, double origin, double offset, double sd)
    {
        static void Fail() => throw new PdmRuleException("分析参数或读数无效，请核对参考值、总公差、判定下限、样本及测试时间。");
        string Value(string name) => Text(data, name);
        var x=Number(Value("reference"));
        var t=data.TryGetProperty("limits",out var mode)&&mode.ValueKind==JsonValueKind.True ? Number(Value("upper"))-Number(Value("lower")) : Number(Value("tolerance"));
        var k=Number(Value("percent")); var m=Number(Value("sigma"));
        if(!double.IsFinite(x)||!(t>0&&double.IsFinite(t)&&m>0&&k>0&&k<=100&&Number(Value("cgMin"))>0&&Number(Value("cgkMin"))>0)) Fail();
        var sv=m*sd; var span=t*k/100;
        if(!(sd>0&&sv>0&&double.IsFinite(sv)&&double.IsFinite(span/sv)&&double.IsFinite((span-2*Math.Abs(origin-x+offset))/sv))) Fail();
        if(Value("seconds")!=""&&!(Number(Value("seconds"))>0)) Fail();
        if(Value("start")!=""||Value("end")!="")
            if(!DateTime.TryParseExact(Value("start"),"yyyy-MM-ddTHH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out var start)||
               !DateTime.TryParseExact(Value("end"),"yyyy-MM-ddTHH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out var end)||end<=start) Fail();
    }

    private static void ValidateMachine(JsonElement data, double origin, double offset, double deviation)
    {
        if (!DateOnly.TryParseExact(Text(data, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new PdmRuleException("请填写有效的测试日期。");
        if (!data.TryGetProperty("machine", out var settings) || settings.ValueKind != JsonValueKind.Object
            || !HasString(settings, "cmMin") || !HasString(data, "lower") || !HasString(data, "upper"))
            throw new PdmRuleException("请核对机器能力分析的规格方式和计算参数。");
        var specification = Text(settings, "specification");
        var lower = Number(Text(data, "lower"));
        var upper = Number(Text(data, "upper"));
        if (specification is not ("both" or "upper" or "lower")
            || specification != "upper" && !double.IsFinite(lower)
            || specification != "lower" && !double.IsFinite(upper)
            || specification == "both" && !(upper > lower))
            throw new PdmRuleException("请按所选方式填写有效的规格限，规格上限须大于规格下限。");
        var multiplier = Number(Text(data, "sigma"));
        if (!(multiplier > 0 && Number(Text(settings, "cmkMin")) > 0)
            || specification == "both" && !(Number(Text(settings, "cmMin")) > 0))
            throw new PdmRuleException("研究变差倍数和判定下限须为正数。");
        var spread = multiplier * deviation;
        if (!(spread > 0 && double.IsFinite(spread) && double.IsFinite(origin + offset))
            || specification != "upper" && !double.IsFinite((offset - (lower - origin)) / (spread / 2))
            || specification != "lower" && !double.IsFinite(((upper - origin) - offset) / (spread / 2))
            || specification == "both" && !double.IsFinite((upper - lower) / spread))
            throw new PdmRuleException("读数无变差或数值超出计算范围，请核查样本和计量单位。");
    }

    private static bool HasString(JsonElement data, string name) =>
        data.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String;

    private static string Text(JsonElement data, string name) =>
        data.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()! : "";

    private static double Number(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : double.NaN;
}
