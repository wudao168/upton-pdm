#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // 所有坐标均为母视图的图页坐标（米）。投影真形、标注关联及同配置由调用端核实。
    internal enum CutKind { None, Local, Half, Full, Straight, Stepped, Rotated, Oblique, Removed }
    internal static CutKind SelectCut(bool complete,bool profileOnly=false,bool inclined=false,
        bool longitudinal=false,bool symmetricExterior=false,bool local=false,CutRange path=default)
    {
        if(complete) return CutKind.None;
        if(profileOnly) return CutKind.Removed;
        if(inclined) return CutKind.Oblique;
        if(longitudinal) return symmetricExterior ? CutKind.Half : CutKind.Full;
        if(path.Path!=null) return path.Rotated ? CutKind.Rotated : CutKind.Stepped;
        return local ? CutKind.Local : CutKind.Straight;
    }

    // 转折位于两个孔口之间的净空中。剖切只可穿过完整孔轴或完全避开该孔，
    // 同时避开已经识别的槽边、棱边；不能靠合并同规格孔数制造第二条剖切路径。
    internal static CutRange CompoundCut((double X,double Y,double R) a,(double X,double Y,double R) b,
        (double L,double B,double R,double T) box,(double X,double Y)? hub,
        IReadOnlyList<(double X,double Y,double R)> circles,
        IReadOnlyList<(double X,double Y,double U,double V)> edges,double margin)
    {
        if(!Positive(a.R)||!Positive(b.R)||!Positive(margin)||!(box.L<box.R && box.B<box.T) ||
           Math.Abs(a.X-b.X)<=StationTolerance || Math.Abs(a.Y-b.Y)<=StationTolerance) return default;
        bool Clear(double[] p,double[] q,bool turn)
        {
            var dx=q[0]-p[0]; var dy=q[1]-p[1]; var n=dx*dx+dy*dy;
            if(!(n>StationTolerance*StationTolerance)) return false;
            foreach(var c in circles)
            {
                var u=c.X-p[0]; var v=c.Y-p[1];
                var t=(u*dx+v*dy)/n;
                var fraction=Math.Min(1,Math.Max(0,t));
                var off=Math.Sqrt(Math.Pow(u-dx*fraction,2)+Math.Pow(v-dy*fraction,2));
                if(off>=c.R+margin) continue;
                if(turn || off>StationTolerance || t<0 || t>1) return false;
            }
            if(!turn) return true;
            foreach(var e in edges)
            {
                if(Math.Max(p[0],q[0])+margin<Math.Min(e.X,e.U) || Math.Min(p[0],q[0])-margin>Math.Max(e.X,e.U) ||
                   Math.Max(p[1],q[1])+margin<Math.Min(e.Y,e.V) || Math.Min(p[1],q[1])-margin>Math.Max(e.Y,e.V)) continue;
                return false;
            }
            return true;
        }
        if(hub.HasValue)
        {
            var h=hub.Value;
            var u=a.X-h.X; var v=a.Y-h.Y; var w=b.X-h.X; var z=b.Y-h.Y;
            var ra=Math.Sqrt(u*u+v*v); var rb=Math.Sqrt(w*w+z*z);
            // 直线和过小夹角均不走旋转剖。两条射线须有同一已知回转中心。
            if(ra<=a.R+margin || rb<=b.R+margin || Math.Abs(u*z-v*w)<=StationTolerance*(ra+rb) ||
               u*w+v*z>0) return default;
            double[] End(double x,double y)
            {
                var t=Math.Min(x==0?double.MaxValue:((x>0?box.R:box.L)-h.X)/x,
                    y==0?double.MaxValue:((y>0?box.T:box.B)-h.Y)/y);
                return new[]{h.X+x*t,h.Y+y*t};
            }
            var points=new[]{End(u,v),new[]{h.X,h.Y},End(w,z)};
            if(Clear(points[0],points[1],false) && Clear(points[1],points[2],false))
                return new CutRange(false,box.L,box.R,2,2,points,true);
            return default;
        }
        foreach(var vertical in new[]{Math.Abs(a.Y-b.Y)>Math.Abs(a.X-b.X), Math.Abs(a.Y-b.Y)<=Math.Abs(a.X-b.X)})
        {
            double Along((double X,double Y,double R) p)=>vertical?p.Y:p.X;
            double Across((double X,double Y,double R) p)=>vertical?p.X:p.Y;
            var first=Along(a)<Along(b)?a:b;
            var last=Along(a)<Along(b)?b:a;
            var start=vertical?box.B:box.L;
            var end=vertical?box.T:box.R;
            var min=Along(first)+first.R+margin;
            var max=Along(last)-last.R-margin;
            if(min>=max) continue;
            double[] Point(double x,double y)=>vertical?new[]{y,x}:new[]{x,y};
            foreach(var fraction in new[]{.5,.25,.75})
            {
                var mid=min+fraction*(max-min);
                var p=new[]{Point(start,Across(first)),Point(mid,Across(first)),
                    Point(mid,Across(last)),Point(end,Across(last))};
                if(Clear(p[1],p[2],true) && Clear(p[0],p[1],false) && Clear(p[2],p[3],false))
                    return new CutRange(vertical,start,end,2,2,p);
            }
        }
        return default;
    }

    // P06 横截形状。只接受有公共轴向区间、互相面对且以实际回转轴对称的内槽底面。
    internal static bool ProfileStation(double first,double last,double otherFirst,double otherLast,
        double offset,double otherOffset,double width,double otherWidth,out double station)
    {
        var low=Math.Max(Math.Min(first,last),Math.Min(otherFirst,otherLast));
        var high=Math.Min(Math.Max(first,last),Math.Max(otherFirst,otherLast));
        station=(low+high)/2;
        return Positive(high-low) && high-low>2*StationTolerance && Positive(width) && Positive(otherWidth) &&
            Math.Abs(width-otherWidth)<=StationTolerance && offset*otherOffset<0 &&
            Math.Abs(offset+otherOffset)<=StationTolerance && Math.Abs(offset)>width/2;
    }

    internal static bool BlindShoulder(double[] floor,double[] normal,double[] end,double shoulderDepth,double totalDepth)
    {
        if(floor.Length<3 || normal.Length<3 || end.Length<3 || !Positive(shoulderDepth) ||
            !Positive(totalDepth) || !(totalDepth>shoulderDepth+StationTolerance) ||
            !(Math.Abs(normal[0]*normal[0]+normal[1]*normal[1]+normal[2]*normal[2]-1)<=StationTolerance)) return false;
        var distance=totalDepth-shoulderDepth;
        return Enumerable.Range(0,3).All(i=>Math.Abs(floor[i]-end[i]-normal[i]*distance)<=StationTolerance);
    }

    internal static bool SameHatching(double angle,double scale,double expectedAngle,double expectedScale) =>
        Positive(scale) && Positive(expectedScale) && Math.Abs(Math.IEEERemainder(angle-expectedAngle,Math.PI))<1e-5 &&
        Math.Abs(scale-expectedScale)<=StationTolerance;

    internal static bool BreakoutDepth(double[]? axis,double[]? matrix,double[]? front,double[]? rear,out double depth)
    {
        depth=0;
        if(axis==null || axis.Length<6 || matrix==null || matrix.Length<13 ||
            front==null || front.Length<3 || rear==null || rear.Length<3 ||
            !Positive(matrix[12]) || !(Math.Abs(axis[3]*matrix[2]+axis[4]*matrix[5]+axis[5]*matrix[8])<=StationTolerance) ||
            !(Math.Abs(axis[3]*axis[3]+axis[4]*axis[4]+axis[5]*axis[5]-1)<=StationTolerance) ||
            !(Math.Abs(matrix[2]*matrix[2]+matrix[5]*matrix[5]+matrix[8]*matrix[8]-1)<=StationTolerance)) return false;
        double Z(double[] p)=>p[0]*matrix[2]+p[1]*matrix[5]+p[2]*matrix[8];
        depth=Z(front)-Z(axis);
        var behind=Z(axis)-Z(rear);
        return Positive(depth) && Positive(behind) && depth>StationTolerance && behind>StationTolerance;
    }
}
