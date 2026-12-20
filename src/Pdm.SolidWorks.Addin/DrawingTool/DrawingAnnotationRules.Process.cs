#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // PT01～20 仅识别模型明确写出的工艺。匹配时保留正负号、单位、大小写和处理顺序。
    internal static string ProcessText(string? text) => Regex.Replace((text??"").Trim(),@"\s+"," ");
    internal static bool ProcessValue(string? text) => text!=null && !string.IsNullOrWhiteSpace(text) &&
        !Regex.IsMatch(text.Trim(),@"^(?:无|未指定|未设置|不适用|[-—/]+|N/A)$",RegexOptions.IgnoreCase) &&
        !text.Contains("$PRP") && !text.Contains("ERROR!");
    internal static bool RequirementTextMatches(string displayed,string expected,string? field)
    {
        if(Equals(displayed,expected)) return true;
        if(field!=null && (displayed==field+" "+expected || displayed==field+"："+expected ||
            displayed==field+": "+expected || displayed==field+":"+expected)) return true;
        // 条目边界只包含句号、分号和编号分项。避免把较短的值匹配到另一个要求或更长的尺寸。
        return Regex.IsMatch(displayed,@"(?:^|[。；;]\s*|\s\d+[.、]\s*)"+Regex.Escape(expected)+
            @"(?=$|[。；;]|\s+\d+[.、])",RegexOptions.CultureInvariant);
    }

    internal static readonly string[] ProcessFields={
        "局部热处理","局部淬火","硬度","硬度要求","硬化层深度","有效硬化层深度","局部表面处理",
        "镀层厚度","涂层厚度","保护区域","禁止处理区域","遮蔽范围","处理前尺寸","处理后尺寸",
        "滚花","滚花要求","局部磨削","局部抛光","刻字","激光打标","打标要求","加工分界"
    };
    internal static bool ProcessNote(string? text) => ProcessValue(text) && Regex.IsMatch(text!,
        @"热处理|淬火|调质|渗碳|氮化|渗氮|高频淬硬|硬度|硬化层|表面处理|电镀|化学镀|镀[镍铬锌铜锡银金黑硬层前后]|发黑|阳极氧化|喷涂|喷漆|涂层|遮蔽|保护面|禁镀|免镀|不镀|滚花|磨削|抛光|刻字|打标|镭雕|激光刻|加工分界|处理[前后]尺寸|(?:HRC|HRB|HV|HBW?)\s*\d|\d\s*(?:HRC|HRB|HV|HBW?)\b",RegexOptions.IgnoreCase);

    internal static bool LocalProcess(string text) => Regex.IsMatch(text,
        @"局部|指定面|此[面处段]|该[面处段]|图示|阴影|剖线|分界|交界|遮蔽|保护面|禁镀|免镀|不镀|禁止处理|滚花|打标|刻字|镭雕|激光刻");
    internal static bool ProcessBoundary(string text) => Regex.IsMatch(text,
        @"局部|区[域段]|起止|分界|交界|遮蔽|保护面|禁止处理|禁镀|免镀|不镀|滚花|有效长");
    internal static bool ProcessStage(string text) => Regex.IsMatch(text,
        @"(?:镀|磨|处理|涂覆|喷涂|淬火)[前后]");
    internal static bool ProcessMark(string text) => Regex.IsMatch(text,@"刻字|打标|镭雕|激光刻");
    internal static bool ProcessConflict(string first,string second)
    {
        // 不把普通的局部例外判成确定冲突，仅对明确的整件指令或相同范围提出复核。
        bool Opposed(string a,string b)=>Regex.IsMatch(a,@"禁止电镀|禁止镀|不镀|禁镀|免镀|不得电镀") &&
            Regex.IsMatch(b,@"电镀|化学镀|镀[锌铬镍硬铜锡金银]") && !Regex.IsMatch(b,@"禁止|不镀|不得|免镀|禁镀") ||
            Regex.IsMatch(a,@"不淬火|禁止淬火|不热处理|禁止热处理") &&
            Regex.IsMatch(b,@"淬火|调质|渗碳|氮化") && !Regex.IsMatch(b,@"禁止|不淬火|不得");
        if(Opposed(first,second) || Opposed(second,first)) return true;
        // 只比较明确同制式、范围确定的硬度。不同制式不换算，局部例外仍由设计人员判定。
        static (string Scale,decimal Low,decimal High)? Hardness(string text)
        {
            if(Regex.IsMatch(text,@"其余|除外|不含|以外|≥|≤|[<>±]|以上|以下|至少|不低于|不高于")) return null;
            const string scale=@"(?<s>HRC|HRB|HRA|HBW|HB|HV)";
            const string values=@"(?<a>\d+(?:\.\d+)?)(?:\s*[-~～至—–]\s*(?<b>\d+(?:\.\d+)?))?";
            var matches=Regex.Matches(text,scale+@"\s*[:：]?\s*"+values+"|"+values+@"\s*"+scale,RegexOptions.IgnoreCase);
            if(matches.Count!=1) return null;
            var g=matches[0].Groups;
            if(!decimal.TryParse(g["a"].Value,System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,out var low)) return null;
            var high=low;
            if(g["b"].Success && !decimal.TryParse(g["b"].Value,System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,out high)) return null;
            if(high<low) return null;
            return (g["s"].Value.ToUpperInvariant(),low,high);
        }
        return Hardness(first) is { } left && Hardness(second) is { } right &&
            left.Scale==right.Scale && (left.High<right.Low || right.High<left.Low);
    }

    internal static IEnumerable<string> ProcessParameters(string text)
    {
        bool Has(string pattern)=>Regex.IsMatch(text,pattern,RegexOptions.IgnoreCase);
        if(!Has("不淬火|禁止淬火|不得淬火|免淬火") && Has("硬度|淬火|调质|淬硬|HRC|HRB|HBW|硬化层") &&
            !Has(@"(?:HRC|HRB|HV|HBW?|HRA)\s*[:：]?\s*\d|\d\s*(?:HRC|HRB|HV|HBW?|HRA)\b"))
            yield return "PT05 硬度值、范围及单位";
        if(Has(@"硬化层|淬硬层|渗碳层|渗氮层") && !Has(@"(?:硬化层|淬硬层|渗碳层|渗氮层)[^\r\n，；]{0,24}\d\s*(?:mm|毫米|μm|µm|微米)"))
            yield return "PT06 有效层深及单位";
        if(Has(@"镀层厚|涂层厚|膜厚|镀厚|厚度要求") && !Has(@"(?:层厚|膜厚|镀厚|厚度要求)[^\r\n，；]{0,24}\d\s*(?:mm|毫米|μm|µm|微米)"))
            yield return "PT09 镀层或涂层厚度及单位";
        if(Has("滚花") && !(Has("直纹|网纹|菱形|斜纹|交叉纹|[LR]AA|RGE") && Has(@"\d")))
            yield return "PT12 滚花类型及规格";
        if(ProcessMark(text)) yield return "PT14 打标内容、方向、位置及范围";
        if(ProcessStage(text)) yield return "PT11 处理阶段、控制尺寸和公差的对应关系";
    }

    internal static readonly string[] MatchedMachiningFields={
        "配作要求","配钻要求","配铰要求","合件加工要求","装配后加工要求","配磨要求","修配要求","成对交付要求",
        "选配要求","互换性要求","特殊技术要求"
    };

    private static readonly Regex MatchOperation=new(
        @"装配后(?:再)?(?:加工|钻|铰|镗|磨)|合件(?:加工|钻|铰|镗|磨)|装配后加工|合件加工|配作|配钻|配铰|配镗|配磨|修配|成对(?:加工|交付|标识|使用|安装)|选配|不得互换|不可互换|允许互换|互换性要求");

    internal static bool MatchedMachining(string? text)=>ProcessValue(text) && MatchOperation.IsMatch(text!);
    internal static bool AssemblyMachining(string text)=>Regex.IsMatch(text,@"装配后(?:再)?(?:加工|钻|铰|镗|磨)|合件(?:加工|钻|铰|镗|磨)");
    internal static bool MatchedMachiningReference(string text)=>Regex.IsMatch(text,
        @"(?:参见|详见|以).{0,32}(?:配作图|装配图|加工图|(?:图号|图样))|(?:最终|装配后)加工(?:详见|见|按).{1,36}");
    internal static bool MatchedMachiningNeedsDimensions(string text)=>Regex.IsMatch(text,
        @"加工|配钻|配铰|配镗|配作|配磨|修配|粗加工|终加工");

    // 图号、版本和公差只有在原文有明确字段时才可用于自动比对。裸数字可能是尺寸或序号。
    internal static string[] MatchDrawingTokens(string text,string keys) =>
        Regex.Matches(text,@"(?<![\p{L}\p{N}_])(?:"+keys+@")\s*[:：=]\s*[「“""']?(?<id>[\p{L}\p{N}._/-]+)")
            .Cast<Match>().Select(m=>m.Groups["id"].Value.TrimEnd('.','/','-'))
            .Where(s=>s.Length>0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    internal static string[] MatchedControlDrawing(string text)=>MatchDrawingTokens(text,
        "最终加工图号|加工控制图号|装配后加工图号|控制图号");
    internal static string[] MatchedOtherDrawing(string text)=>MatchDrawingTokens(text,"配作图号|配对图号|对应图号|引用图号");
    internal static string[] MatchedVersion(string text)=>MatchDrawingTokens(text,"引用版本|配作版本|图纸版本|版本|版次");
    internal static string[] MatchedObject(string text)=>MatchDrawingTokens(text,"配作对象|对象图号|对象料号|对应件|组件编号");
    internal static string[] MatchedBasis(string text)=>MatchDrawingTokens(text,"装夹基准|共同基准|加工基准|基准");
    internal static string[] MatchedStage(string text)
    {
        var stages=new List<string>();
        if(Regex.IsMatch(text,"预加工|粗加工|预钻|预留|加工前")) stages.Add("预加工");
        if(AssemblyMachining(text)) stages.Add("装配后");
        if(Regex.IsMatch(text,"最终加工|终加工|精加工|最终孔径|精铰|精磨|加工后")) stages.Add("最终");
        return stages.ToArray();
    }

    internal static string? MatchedInterchangeability(string text)
    {
        var forbidden=Regex.IsMatch(text,"不得互换|不可互换|不允许互换");
        var allowed=Regex.IsMatch(text,@"(?<!不)允许互换|(?<!不)可互换");
        return forbidden==allowed?null:forbidden?"不得互换":"允许互换";
    }

    internal static (string Kind,decimal Millimetres)? MatchedControlValue(string text)
    {
        var controls=MatchedControlValues(text).Take(2).ToArray();
        return controls.Length==1?controls[0]:null;
    }

    internal static IEnumerable<(string Kind,decimal Millimetres)> MatchedControlValues(string text)
    {
        var values=Regex.Matches(text,@"(?<k>最终孔径|预钻孔径|最终厚度|预留余量)\s*[:：=]\s*[⌀ØΦ]?\s*(?<v>\d+(?:\.\d+)?)\s*(?:mm\b|毫米)",
            RegexOptions.IgnoreCase).Cast<Match>().ToArray();
        foreach(var token in values)
            if(decimal.TryParse(token.Groups["v"].Value,System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,out var value) && value>0)
                yield return (token.Groups["k"].Value,value);
    }
}
