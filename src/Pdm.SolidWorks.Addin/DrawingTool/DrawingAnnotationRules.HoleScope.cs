#nullable enable
using System;
using System.Text.RegularExpressions;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // HS13–16、HS20 只读已有语义，不能由这些关键词推断公差、材料、孔径或孔底深度。
    private const string PinScope = @"销\s*(?:钉\s*)?孔|定位销|定位孔|销钉";
    private const string OneWallScope = @"(?:单|一)\s*(?:侧|壁)\s*(?:穿透|贯穿|通孔|通透|通)|(?:贯穿|穿透?|通)\s*(?:一|单)\s*(?:侧|壁)";
    private const string InsertScope = @"螺套|牙套|钢丝套|套钢丝|螺纹护套";
    private const string NutScope = @"螺母|螺帽";
    private static readonly Regex SpecialHoleScope = new Regex(
        PinScope + "|" + OneWallScope + "|" + NutScope + "|" + InsertScope + "|对角");

    internal static bool HasSpecialHoleScope(string? text) =>
        !string.IsNullOrEmpty(text) && SpecialHoleScope.IsMatch(text!);
    internal static bool PinLocation(string? text) => Regex.IsMatch(text ?? "",PinScope);
    internal static bool IsSingleWallText(string? text) => Regex.IsMatch(text ?? "",OneWallScope);
    internal static bool InsertInstallation(string? text) => Regex.IsMatch(text ?? "",InsertScope);

    // HS15 仅剔除配套螺母的公称规格，前面的独立攻牙要求仍参与原生孔向导核对。
    // 例如“M5机械螺纹孔后焊接M5螺母”保留第一个 M5。原始显示内容不变。
    private const string MetricDesignation = @"M\s*\d+(?:[.,]\d+)?(?:\s*[x×]\s*\d+(?:[.,]\d+)?)?(?:\s*-\s*\d+[A-Z])?";
    private static readonly Regex NutDesignation = new Regex(
        MetricDesignation + @"(?:型|六角|焊接|压铆|防松|锁紧|薄|法兰|不锈钢|\s)*(?:" + NutScope + @")|" +
        @"(?:" + NutScope + @")\s*(?:规格|型号|为|[:：\(（])*\s*" + MetricDesignation + @"(?!\s*(?:机械)?螺纹孔)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string ThreadDesignationText(string? text)
    {
        var raw = text ?? "";
        return raw.Contains("螺母") || raw.Contains("螺帽") ? NutDesignation.Replace(raw,"；") : raw;
    }

    // HS14 未证实孔轴终点之前不发布整件贯穿说明。
    internal enum WallExtent { Unverified, Through, Single }
    internal static WallExtent WallTermination(double startGap, double exitGap, bool intactOppositeWall)
    {
        if (Math.Abs(startGap) > StationTolerance || double.IsNaN(startGap) || double.IsInfinity(exitGap))
            return WallExtent.Unverified;
        if (Math.Abs(exitGap) <= StationTolerance) return WallExtent.Through;
        return exitGap > StationTolerance && intactOppositeWall ? WallExtent.Single : WallExtent.Unverified;
    }

    internal static string ScopedEndText(HoleEnd end, double depth, WallExtent extent)
    {
        if (end != HoleEnd.Through || extent == WallExtent.Through) return EndText(end,depth);
        return extent == WallExtent.Single && Positive(depth) ? SingleWallLabel : "";
    }

    internal static bool MatchesScopedEnd(string text, HoleEnd end, double depth, WallExtent extent) =>
        end != HoleEnd.Through || extent == WallExtent.Through ? MatchesEnd(text,end,depth) :
        extent == WallExtent.Single && Positive(depth) && IsSingleWallText(text) &&
            !Regex.IsMatch(text,@"(?:双|两)(?:侧|壁)|整件贯穿|完全贯穿|深|↧|<HOLE-DEPTH>|(?i:DEPTH)");

    // HS20 先由实测同面孔径、终止面、孔深及原标注分组。仅检验两对不同规格的孔心
    // 是否构成同一矩形的两条对角线，支持旋转矩形。坐标、容差统一按模型米。
    internal static bool OppositeHolePairs((double X,double Y) a, (double X,double Y) b,
        (double X,double Y) c, (double X,double Y) d)
    {
        double Distance((double X,double Y) p, (double X,double Y) q) =>
            Math.Sqrt((p.X-q.X)*(p.X-q.X)+(p.Y-q.Y)*(p.Y-q.Y));
        return Math.Abs(a.X+b.X-c.X-d.X) <= 2*StationTolerance &&
            Math.Abs(a.Y+b.Y-c.Y-d.Y) <= 2*StationTolerance &&
            Distance(a,b)>StationTolerance && Distance(c,d)>StationTolerance &&
            Math.Abs(Distance(a,b)-Distance(c,d)) <= StationTolerance &&
            Math.Min(Math.Min(Distance(a,c),Distance(a,d)),Math.Min(Distance(b,c),Distance(b,d))) > StationTolerance;
    }

    internal static bool StatesDiagonalPair(string text) => text.Contains("对角") &&
        Regex.IsMatch(text,@"(?<![\d.])2\s*(?:[-×xX*]|孔|个)");
}
