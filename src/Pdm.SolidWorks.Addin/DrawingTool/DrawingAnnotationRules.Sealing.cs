using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    [Flags]
    internal enum SealTopic { None=0, Groove=1, Ring=2, Shaft=4, Gasket=8, Surface=16, Coating=32, Leak=64, General=128 }

    internal static readonly string[] SealFields={
        "密封要求","密封槽","密封槽类型","端面密封槽","径向密封槽","O形圈规格","O型圈规格","密封件规格",
        "轴封工作面","密封面要求","密封面粗糙度","密封面纹理方向","垫片压紧面",
        "密封面涂层","密封面禁涂区","密封面处理前尺寸","密封面处理后尺寸",
        "检漏要求","检漏对象","检漏介质","检漏压力","检漏条件","检漏时长","检漏判定依据","密封检验规范"
    };

    private static readonly Regex SealGroovePattern=new(
        @"(?:密封|[OＯ0]\s*[-－]?\s*[形型]圈|油封)\s*(?:环形)?槽",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex SealRingPattern=new(
        @"[OＯ0]\s*[-－]?\s*[形型]圈|密封圈|密封件规格",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex SealLeakPattern=new(
        @"检漏|气密(?:试验|测试|检验)|密封(?:试验|测试|检验)|泄漏率|漏率",
        RegexOptions.CultureInvariant);

    internal static bool SealGrooveName(string text)=>!string.IsNullOrWhiteSpace(text) && SealGroovePattern.IsMatch(text);

    internal static SealTopic SealTopics(string text)
    {
        if(string.IsNullOrWhiteSpace(text) ||
            text.IndexOf("封",StringComparison.Ordinal)<0 && text.IndexOf("漏",StringComparison.Ordinal)<0 &&
            text.IndexOf("圈",StringComparison.Ordinal)<0 && text.IndexOf("垫片",StringComparison.Ordinal)<0 &&
            text.IndexOf("气密",StringComparison.Ordinal)<0) return SealTopic.None;
        var result=SealTopic.None;
        if(Regex.IsMatch(text,@"密封(?:性)?要求|密封安装")) result|=SealTopic.General;
        if(SealGrooveName(text)) result|=SealTopic.Groove;
        if(SealRingPattern.IsMatch(text)) result|=SealTopic.Ring;
        if(Regex.IsMatch(text,@"(?:轴封|油封|唇形密封)(?:工作|接触|配合)面|轴封工作直径")) result|=SealTopic.Shaft;
        if(Regex.IsMatch(text,@"垫片.{0,12}(?:压紧|接合|密封|接触)面|密封垫片|密封压紧面")) result|=SealTopic.Gasket;
        if(Regex.IsMatch(text,@"密封(?:工作|配合|接触)?面")) result|=SealTopic.Surface;
        if((result&SealTopic.Surface)!=0 && Regex.IsMatch(text,@"禁涂|涂覆|涂层|喷涂|遮蔽|禁止涂|处理[前后]尺寸")) result|=SealTopic.Coating;
        if(SealLeakPattern.IsMatch(text)) result|=SealTopic.Leak;
        return result;
    }

    internal static IEnumerable<string> MissingLeakFields(string text)
    {
        // 仅识别明确写出的字段。规范引用的条款内容由人工对照，不能凭编号推定检验条件。
        if(!Regex.IsMatch(text,@"(?:对象|部位|受检件|受检面|检漏范围|检漏对象)[\s：:=]+[^，。；;：:\n]") &&
           !Regex.IsMatch(text,@"(?:对|检查)(?:整件|整机|总成|装配体|密封腔|该腔|各密封面)")) yield return "检验对象";
        if(!Regex.IsMatch(text,@"(?:介质|检漏介质)[\s：:=]+[^，。；;：:\n]|(?:用|采用|充入|浸入)(?:空气|氮气|氦气|水|油)")) yield return "介质";
        if(!Regex.IsMatch(text,@"(?:压力|真空度|温度|条件)[\s：:=]+[^，。；;：:\n]|(?i:\d+(?:[.,]\d+)?\s*(?:MPa|kPa|Pa|bar|psi))")) yield return "检验条件";
        if(!Regex.IsMatch(text,@"(?:时长|时间|持续时间)[\s：:=]+[^，。；;：:\n]|(?i:\d+(?:[.,]\d+)?\s*(?:秒|分钟|小时|min\b|s\b|h\b))")) yield return "时长";
        if(!Regex.IsMatch(text,@"(?:判定依据|判定标准|合格标准|允许漏率)[\s：:=]+[^，。；;：:\n]|无(?:泄漏|渗漏|气泡)|不得(?:泄漏|渗漏)|(?:泄漏率|漏率)\s*(?:≤|<|不大于)")) yield return "判定依据";
    }
}
