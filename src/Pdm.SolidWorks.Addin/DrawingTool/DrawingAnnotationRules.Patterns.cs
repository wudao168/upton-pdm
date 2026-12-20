#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // HS01 仅接收同一加工面、同一实体零点下的孔心（模型米）。0 表示没有足够分排证据。
    internal static int[] RowSides((double Along,double Across)[] holes)
    {
        var sides = new int[holes.Length];
        if (holes.Length < 4) return sides;
        var rows = holes.Select(p=>p.Across).OrderBy(x=>x).ToArray();
        var low=rows[0];
        var high=rows[rows.Length-1];
        if (!(high-low>2*StationTolerance) || rows[1]-low>StationTolerance ||
            high-rows[rows.Length-2]>StationTolerance) return sides;
        for (var i=0;i<holes.Length;i++)
            sides[i]=holes[i].Across<=(low+high)/2 ? -1 : 1;
        return sides;
    }

    // HS02 首先服从已有坐标和防碰撞约束，再比较引线穿越孔排与占用读数区的代价。
    internal readonly struct HoleRoute
    {
        internal readonly bool Dense;
        private readonly bool horizontal,lowBusy,highBusy;
        private readonly double low,high,min,max;
        internal HoleRoute((double X,double Y)[] holes, double tolerance,
            (double X,double Y)[] readings, double left,double bottom,double right,double top)
        {
            int Run(IEnumerable<double> axis)
            {
                double start=double.NegativeInfinity;
                int longest=0,run=0;
                foreach (var v in axis.OrderBy(n=>n))
                {
                    if (v-start>tolerance) { start=v; run=0; }
                    longest=Math.Max(longest,++run);
                }
                return longest;
            }
            var row=Run(holes.Select(p=>p.Y));
            var column=Run(holes.Select(p=>p.X));
            Dense=Math.Max(row,column)>=MinimumChainHoleCount;
            bool h=horizontal=row>=column;
            low=h?bottom:left;
            high=h?top:right;
            min=h?left:bottom;
            max=h?right:top;
            var l=low;
            var r=high;
            lowBusy=readings.Any(p=>(h?p.Y:p.X)<l);
            highBusy=readings.Any(p=>(h?p.Y:p.X)>r);
        }

        internal int Penalty(double x,double y,double endX,double endY)
        {
            if (!Dense) return 0;
            var from=horizontal?y:x;
            var to=horizontal?endY:endX;
            var end=horizontal?endX:endY;
            var occupied=to<low ? lowBusy : to>high && highBusy;
            if (end<min || end>max) return occupied ? 1 : 0;
            var across=from<(low+high)/2 ? to>high : to<low;
            return (occupied ? 2 : 0)+(across && lowBusy && highBusy ? 3 : 0);
        }
    }

    internal static bool BendSection(double inner,double outer,double thickness,double sweep,double outerSweep)=>
        Positive(inner) && Positive(thickness) && Positive(sweep) && sweep<=Math.PI+1e-8 &&
        Math.Abs(outer-inner-thickness)<=StationTolerance && Math.Abs(sweep-outerSweep)<=1e-8;

    // HS06 只比较已经核对过实体引用的轴向尺寸，不因相同数字删除其他特征或原有公差。
    internal static bool NeedsSlotPitch(double width,double pitch,IEnumerable<double> axial,bool commonStations)
    {
        if (commonStations || !Positive(width) || !Positive(pitch)) return false;
        return !axial.Any(value=>Math.Abs(value-pitch)<=StationTolerance ||
            Math.Abs(value-(pitch+width))<=StationTolerance);
    }

    // HS17 循环验证每一组的极角差。用最大组间空档分割，分界有歧义时不推定组合均布。
    internal sealed class RingGroups
    {
        internal readonly int Count;
        internal readonly double Diameter,Start;
        internal readonly double[] Offsets;
        internal RingGroups(int count,double diameter,double start,double[] offsets)
        {
            Count=count;
            Diameter=diameter;
            Start=start;
            Offsets=offsets;
        }
        internal string Description => "（"+Count+"组圆周均布，每组"+Offsets.Length+"处，组间"+
            PatternNumber(360d/Count)+"°，组内相对首位逆时针"+
            string.Join("、",Offsets.Skip(1).Select(a=>PatternNumber(a)+"°"))+
            "，首组自右向逆时针"+PatternNumber(Start)+"°）";
    }

    internal static RingGroups? GroupedRing((double X,double Y)[] offsets)
    {
        var count=offsets.Length;
        if (count<4) return null;
        var radius=Math.Sqrt(offsets[0].X*offsets[0].X+offsets[0].Y*offsets[0].Y);
        if (!Positive(radius) || !(radius>StationTolerance) ||
            offsets.Any(p=>!(Math.Abs(Math.Sqrt(p.X*p.X+p.Y*p.Y)-radius)<=StationTolerance))) return null;
        const double turn=2*Math.PI;
        var tolerance=StationTolerance/radius;
        var angles=offsets.Select(p=>(Math.Atan2(p.Y,p.X)+turn)%turn).OrderBy(a=>a).ToArray();
        var gaps=angles.Select((a,i)=>i==0?a+turn-angles[count-1]:a-angles[i-1]).ToArray();
        if (gaps.Min()<=tolerance) return null;
        var widest=gaps.Max();
        var starts=Enumerable.Range(0,count).Where(i=>widest-gaps[i]<=tolerance).ToArray();
        if (starts.Length<2 || starts.Length==count || count%starts.Length!=0) return null;
        var size=count/starts.Length;
        var first=starts[0];
        double Angle(int i)=>angles[i%count]+(i>=count ? turn : 0);
        var step=turn/starts.Length;
        for (var g=1;g<starts.Length;g++)
        for (var j=0;j<size;j++)
            if (Math.Abs(Angle(first+g*size+j)-Angle(first+j)-step*g)>tolerance) return null;
        var relative=Enumerable.Range(0,size).Select(j=>(Angle(first+j)-angles[first])*180/Math.PI).ToArray();
        var initial=step-angles[first]<=tolerance ? 0 : angles[first]*180/Math.PI;
        return new RingGroups(starts.Length,2*radius,initial,relative);
    }

    private static readonly Regex GroupCount=new(@"(?<![\d.])(\d+)\s*(?:[xX×*]|孔|槽|处)[^（）()\r\n]*[（(]\s*(\d+)\s*组圆周均布(?:\s*[，,]\s*每组\s*(\d+)\s*处)?");
    // 旧图可用“6×尺寸（3 组圆周均布）”的简写。数字来自实体分组，显式写出的角度须逐个相符。
    internal static bool MatchesGroupedRing(string text,RingGroups ring)
    {
        if (InvalidGroupCount(text)) return false;
        var counts=GroupCount.Match(text);
        if (!counts.Success || !int.TryParse(counts.Groups[1].Value,out var total) ||
            !int.TryParse(counts.Groups[2].Value,out var groups) ||
            groups!=ring.Count || total!=ring.Count*ring.Offsets.Length) return false;
        var compact=Regex.Replace(text,@"\s+","");
        bool Matches(string key,string value)=>!compact.Contains(key) || compact.Contains(key+value);
        return Matches("组间",PatternNumber(360d/groups)+"°") &&
            Matches("组内相对首位逆时针",string.Join("、",ring.Offsets.Skip(1).Select(a=>PatternNumber(a)+"°"))) &&
            Matches("首组自右向逆时针",PatternNumber(ring.Start)+"°");
    }

    internal static bool InvalidGroupCount(string text)
    {
        if (!text.Contains("组圆周均布")) return false;
        foreach (Match match in GroupCount.Matches(text))
            if (!int.TryParse(match.Groups[1].Value,out var total) || !int.TryParse(match.Groups[2].Value,out var groups) ||
                groups<2 || total<groups || total%groups!=0 || match.Groups[3].Success &&
                (!int.TryParse(match.Groups[3].Value,out var per) || total/groups!=per)) return true;
        return false;
    }
}
