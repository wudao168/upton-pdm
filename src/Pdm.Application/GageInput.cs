using System.Globalization;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class GageInput
{
    public static void Validate(JsonElement data, Guid id)
    {
        static void Fail() => throw new PdmRuleException("分析参数或读数无效，请核对参考值、总公差、判定下限、样本及测试时间。");
        string Value(string name) => data.TryGetProperty(name,out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()! : "";
        double Number(string text) => double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out var value) && double.IsFinite(value) ? value : double.NaN;
        if (data.ValueKind != JsonValueKind.Object || !Guid.TryParse(Value("id"),out var identity) || identity!=id ||
            !data.TryGetProperty("revision",out var version) || version.ValueKind!=JsonValueKind.Number || !version.TryGetInt32(out var v) || v!=1 ||
            !data.TryGetProperty("params",out var rows) || rows.ValueKind!=JsonValueKind.Array ||
            rows.EnumerateArray().Any(row=>row.ValueKind!=JsonValueKind.Object || new[]{"name","value","unit","note"}.Any(key=>!row.TryGetProperty(key,out var val)||val.ValueKind!=JsonValueKind.String))) Fail();
        var x=Number(Value("reference"));
        var t=data.TryGetProperty("limits",out var mode)&&mode.ValueKind==JsonValueKind.True ? Number(Value("upper"))-Number(Value("lower")) : Number(Value("tolerance"));
        var k=Number(Value("percent")); var m=Number(Value("sigma"));
        if(!double.IsFinite(x)||!(t>0&&double.IsFinite(t)&&m>0&&k>0&&k<=100&&Number(Value("cgMin"))>0&&Number(Value("cgkMin"))>0)) Fail();
        var samples=data.GetProperty("values").EnumerateArray().Select(e=>Number(e.GetString()!)).ToArray();
        var center=samples.Average(a=>a-samples[0]);var sd=Math.Sqrt(samples.Sum(a=>Math.Pow((a-samples[0])-center,2))/(samples.Length-1));
        var sv=m*sd; var span=t*k/100;
        if(!(sd>0&&sv>0&&double.IsFinite(sv)&&double.IsFinite(span/sv)&&double.IsFinite((span-2*Math.Abs(samples[0]-x+center))/sv))) Fail();
        if(Value("seconds")!=""&&!(Number(Value("seconds"))>0)) Fail();
        if(Value("start")!=""||Value("end")!="")
            if(!DateTime.TryParseExact(Value("start"),"yyyy-MM-ddTHH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out var start)||
               !DateTime.TryParseExact(Value("end"),"yyyy-MM-ddTHH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out var end)||end<=start) Fail();
    }
}
