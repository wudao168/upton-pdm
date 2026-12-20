#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // HS07 图面单位为米。按约一行文字判断拥挤，只选能看清孔口的最小放大档。
    internal const double DetailCrowdingGap = 0.0035;
    // F49 在正式标准比例中按实际倍率取最小可读档，不依赖数组存放顺序。
    internal static (double Numerator,double Denominator) ReadableDetailScale(double parent,double size,double required)
    {
        if(!Positive(parent) || !Positive(size) || !Positive(required)) return default;
        return PreferredScales.Where(s=>s.Denominator>0 && s.Numerator/s.Denominator>parent &&
                size*s.Numerator/s.Denominator>=required)
            .OrderBy(s=>s.Numerator/s.Denominator).FirstOrDefault();
    }

    internal static (double Numerator,double Denominator) DetailScale(double parent, double diameter,
        double pitch, int count, bool commonScope)
    {
        if (!commonScope || count < 2 || !(parent > 0 && diameter > 0 && pitch > diameter) ||
            diameter*parent >= DetailCrowdingGap && (pitch-diameter)*parent >= DetailCrowdingGap)
            return default;
        return ReadableDetailScale(parent,diameter,2*DetailCrowdingGap);
    }

    internal static bool DetailQuantity(string text,int count,double diameter)
    {
        if (count<1 || !MentionsDiameter(text,diameter)) return false;
        var n=Regex.Match(text,@"^\s*(\d+)\s*[-×xX－]\s*(?:[⌀ØΦφ∅]|<MOD-DIAM>)",RegexOptions.IgnoreCase);
        return n.Success ? int.TryParse(n.Groups[1].Value,out var number) && number==count : count==1;
    }

    // HS18 “四角”“四处”不等于沿周。显式范围和数量冲突时完全保留原文。
    internal static bool PerimeterText(string? text) =>
        !string.IsNullOrWhiteSpace(text) && !Regex.IsMatch(text, @"不沿周|非沿周|局部|除外|断开|不连续|倒圆|圆角|[Rr]\s*\d") &&
        Regex.IsMatch(text, @"沿(?:全|整)?周|四周倒角|全周|整周|周圈倒角|\bALL\s+AROUND\b", RegexOptions.IgnoreCase);
    internal static bool HasCornerCount(string? text) => text != null &&
        Regex.IsMatch(text, @"(?:^|[^\d.])\d+\s*(?:[-×xX－]|处|角)");
    internal static bool CanExpressPerimeter(string? source, bool closed, bool sameFeature,
        bool sameSize, bool visible) => closed && sameFeature && sameSize && visible &&
        PerimeterText(source) && !HasCornerCount(source);

    // HS19 只在同一打开会话比较。无模型、缺引用、配置为空或缺少完整显示文字时不推断。
    internal static string? DimensionScope(string? model, string? config, IEnumerable<string?> ids, int kind, string? text)
    {
        var attached = ids.ToArray();
        if (string.IsNullOrWhiteSpace(model) || !System.IO.Path.IsPathRooted(model) ||
            string.IsNullOrWhiteSpace(config) || string.IsNullOrWhiteSpace(text) ||
            attached.Length == 0 || attached.Any(string.IsNullOrWhiteSpace)) return null;
        return string.Join("\u001f", model!.ToUpperInvariant(), config, kind.ToString(System.Globalization.CultureInfo.InvariantCulture),
            string.Join(",",attached.OrderBy(id=>id,StringComparer.Ordinal)), text!.Trim());
    }
}