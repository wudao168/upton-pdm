#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // HS03 只按真实孔心比较水平与竖直直剖。不同孔型优先，同一孔的两级直径不重复计数。
    internal readonly struct CutRange
    {
        internal readonly bool Vertical;
        internal readonly double Start, End;
        internal readonly int Types, Count;
        internal readonly double[][]? Path;
        internal readonly bool Rotated;
        internal CutRange(bool vertical, double start, double end, int types, int count,double[][]? path=null,bool rotated=false)
        { Vertical=vertical; Start=start; End=end; Types=types; Count=count; Path=path; Rotated=rotated; }
    }

    internal static CutRange CommonCut(double x, double y, double scale,
        IEnumerable<(double X, double Y, double Diameter, double Pilot, double Depth)> holes)
    {
        var source=holes.ToArray();
        if (!Positive(scale) || source.Length==0) return default;
        (CutRange Range,int OffAxis,int Extra) Candidate(bool vertical)
        {
            var tolerance=StationTolerance*scale;
            double Offset((double X,double Y,double Diameter,double Pilot,double Depth) h) =>
                Math.Abs(vertical ? h.X-x : h.Y-y);
            // F39～F42 普通孔只作避让对象，不能靠多穿几个普通孔提高候选排名。
            var aligned=source.Where(h=>Positive(h.Diameter) && Offset(h)<=tolerance).ToArray();
            var row=aligned.Where(h=>Positive(h.Pilot) || Positive(h.Depth)).ToArray();
            if(row.Length==0) row=aligned;
            if(row.Length==0) return default;
            var kinds=row.Select(h=>(Math.Round(h.Diameter/StationTolerance),
                Math.Round(h.Pilot/StationTolerance),Math.Round(h.Depth/StationTolerance))).Distinct().Count();
            var centers=row.Select(h=>Math.Round((vertical ? h.Y-y : h.X-x)/tolerance)).Distinct().Count();
            var range=new CutRange(vertical,row.Min(h=>(vertical ? h.Y : h.X)-h.Diameter*scale/2),
                row.Max(h=>(vertical ? h.Y : h.X)+h.Diameter*scale/2),kinds,centers);
            var offAxis=source.Count(h=>Offset(h)>tolerance && Offset(h)<h.Diameter*scale/2+TextClearance);
            return (range,offAxis,aligned.Length-row.Length);
        }
        return new[]{Candidate(false),Candidate(true)}.Where(c=>c.Range.Count>0)
            .OrderBy(c=>c.OffAxis).ThenByDescending(c=>c.Range.Types).ThenByDescending(c=>c.Range.Count)
            .ThenBy(c=>c.Extra).ThenBy(c=>c.Range.End-c.Range.Start).Select(c=>c.Range).FirstOrDefault();
    }

    // HS03/04 沉孔直径的两端必须落在同一轴向截面，曲线的参数方向不能当成拓扑顶点顺序。
    internal static bool SectionRimPoint(double[]? point,double[]? rim,double radius)
    {
        if (point==null || point.Length<3 || rim==null || rim.Length<6 || !(radius>0)) return false;
        var dx=point[0]-rim[0];
        var dy=point[1]-rim[1];
        var dz=point[2]-rim[2];
        return Math.Abs(dx*rim[3]+dy*rim[4]+dz*rim[5])<=StationTolerance &&
            Math.Abs(Math.Sqrt(dx*dx+dy*dy+dz*dz)-radius)<=StationTolerance;
    }

    // 临时剖面顶点含视图偏移，参数曲线仍在模型空间。只在两端具有同一平移量时接受。
    internal static int SectionVertexOrder(double[] first,double[] second,double[] start,double[] end)
    {
        if (first.Length<3 || second.Length<3 || start.Length<3 || end.Length<3) return 0;
        bool Matches(int direction) => Enumerable.Range(0,3).All(i=>
            Math.Abs(second[i]-first[i]-direction*(end[i]-start[i]))<=StationTolerance);
        var forward=Matches(1);
        var reverse=Matches(-1);
        return forward==reverse ? 0 : forward ? 1 : -1;
    }

    // 剖切线可能只画两端，两段均从外向内。不得把折线首尾连成虚拟直线证明过孔。
    internal static bool CutThrough(double[]? line, double[]? axis)
    {
        if (line==null || line.Length<6 || line.Length%6!=0 || axis==null || axis.Length<2) return false;
        if(line.Length>6)
        {
            // 连续折线只核对各实切段，垂直于两平行段的转折不是剖切证据。
            bool Connected(int i) => Math.Abs(line[i-3]-line[i])<=StationTolerance &&
                Math.Abs(line[i-2]-line[i+1])<=StationTolerance;
            if(Connected(6))
            {
                var hit=false;
                for(int i=0;i<line.Length;i+=6)
                {
                    if(i>0 && !Connected(i)) return false;
                    var vx=line[i+3]-line[i]; var vy=line[i+4]-line[i+1];
                    var norm=Math.Sqrt(vx*vx+vy*vy);
                    if(!(norm>StationTolerance)) return false;
                    if(i>0 && i+6<line.Length &&
                        Math.Abs(vx*(line[i-3]-line[i-6])+vy*(line[i-2]-line[i-5]))<=StationTolerance*norm &&
                        Math.Abs(vx*(line[i+9]-line[i+6])+vy*(line[i+10]-line[i+7]))<=StationTolerance*norm) continue;
                    var t=((axis[0]-line[i])*vx+(axis[1]-line[i+1])*vy)/norm;
                    hit|=t>=-StationTolerance && t<=norm+StationTolerance &&
                        Math.Abs((axis[0]-line[i])*vy-(axis[1]-line[i+1])*vx)<=StationTolerance*norm;
                }
                return hit;
            }
            if(line.Length!=12) return false;
        }
        var last=line.Length==12 ? 6 : 3;
        var dx=line[last]-line[0];
        var dy=line[last+1]-line[1];
        var length=Math.Sqrt(dx*dx+dy*dy);
        if (!(length>StationTolerance)) return false;
        bool OnLine(double x,double y) => Math.Abs((x-line[0])*dy-(y-line[1])*dx)<=StationTolerance*length;
        if (line.Length==12 && (!OnLine(line[3],line[4]) || !OnLine(line[9],line[10]))) return false;
        var along=((axis[0]-line[0])*dx+(axis[1]-line[1])*dy)/length;
        return along>=-StationTolerance && along<=length+StationTolerance && OnLine(axis[0],axis[1]);
    }

    // HS04 必须先证实两肩共用同一段圆柱孔壁，再沿两端面的实际间距核对中间贯通段。
    internal static bool SharedPilot(bool commonWall,bool opposing,double diameter,double otherDiameter,
        double length,double depth,double otherDepth,double betweenShoulders) =>
        commonWall && opposing && Positive(diameter) && Math.Abs(diameter-otherDiameter)<=StationTolerance &&
        Positive(depth) && Positive(otherDepth) && betweenShoulders>StationTolerance &&
        Math.Abs(length-depth-otherDepth-betweenShoulders)<=StationTolerance;

    // HS11 只取视图实际绕法向的旋转量，不能用剖切线在母视图上的倾角代替。
    internal static double SectionRotation(double radians) =>
        Math.Round(Math.IEEERemainder(radians,2*Math.PI)*180/Math.PI,3);

    internal static string RotationCaption(double radians)
    {
        var angle=SectionRotation(radians);
        return Math.Abs(angle)>0 ? (angle<0 ? "顺时针旋转 " : "逆时针旋转 ")+
            Math.Abs(angle).ToString("0.###",CultureInfo.InvariantCulture)+"°" : "";
    }

    internal static bool RotationMatches(string? title,double radians)
    {
        var angle=SectionRotation(radians);
        if (angle==0) return true;
        foreach (Match match in Regex.Matches(title ?? "",@"(?:(逆时针|顺时针)\s*)?(?:旋转\s*)?([+-]?\d+(?:[.,]\d+)?)\s*[°度]"))
        {
            if (!double.TryParse(match.Groups[2].Value.Replace(',','.'), NumberStyles.Float,
                CultureInfo.InvariantCulture,out var value)) continue;
            if (match.Groups[1].Value=="顺时针") value=-value;
            if (Math.Abs(Math.IEEERemainder(value-angle,360))<0.001) return true;
        }
        return false;
    }

    // HS12 根据图纸投影法，补端部正投影时优先与母图同一行或同一列并在投影法规定的一侧。
    internal static int EndProjectionRank(double dx,double dy,double nx,double ny,bool firstAngle)
    {
        if (Math.Abs(nx)+Math.Abs(ny)<StationTolerance) return 0;
        var length=Math.Sqrt(dx*dx+dy*dy);
        if (!(length>StationTolerance)) return 2;
        var forward=(nx*dx+ny*dy)*(firstAngle ? -1 : 1);
        var aligned=Math.Abs(dx*ny-dy*nx)<=AlignmentTolerance;
        return aligned ? forward>0 ? 0 : 1 : forward>0 ? 2 : 3;
    }
}
