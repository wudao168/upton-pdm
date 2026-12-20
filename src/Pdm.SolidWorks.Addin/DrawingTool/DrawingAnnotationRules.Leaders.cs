#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal enum LeaderBandSide { Left, Right, Bottom, Top }

    // V11～V15：法向为对齐坐标，切向为排序坐标。直引线用近侧文字边与相邻折点对齐。
    internal readonly struct LeaderSite
    {
        internal readonly LeaderBandSide Side;
        internal readonly bool Bent;
        internal readonly double Rail, Along, Tip, Span, Run, Rise, SlopeRise;
        internal bool Column => Side is LeaderBandSide.Left or LeaderBandSide.Right;
        internal int Sign => Side is LeaderBandSide.Right or LeaderBandSide.Top ? 1 : -1;
        internal LeaderSite(LeaderBandSide side,bool bent,double rail,double along,double tip,double span,double run,double rise,double? slopeRise=null)
        {
            Side=side; Bent=bent; Rail=rail; Along=along; Tip=tip; Span=span; Run=run; Rise=rise;
            SlopeRise=slopeRise??rise;
        }
        internal (double X,double Y) Shift(double rail,double along) =>
            Column ? (rail-Rail,along-Along) : (along-Along,rail-Rail);
        internal double Distance(double rail,double along) =>
            Math.Sqrt(Math.Pow(Run+rail-Rail,2)+Math.Pow(Rise+along-Along,2));
    }

    // 斜段与水平段共有的端点才是折点。原生接口可能颠倒线段及端点顺序。
    internal static LeaderSite? LeaderLocation(
        (double Left,double Bottom,double Right,double Top) body,
        (double Left,double Bottom,double Right,double Top) text,
        (double X,double Y,double U,double V)[] lines)
    {
        if(lines.Length==0 || body.Right<=body.Left || body.Top<=body.Bottom ||
            text.Right<=text.Left || text.Top<=text.Bottom) return null;
        var left=body.Left-text.Right;
        var right=text.Left-body.Right;
        var bottom=body.Bottom-text.Top;
        var top=text.Bottom-body.Top;
        var horizontal=Math.Max(left,right);
        var vertical=Math.Max(bottom,top);
        if(Math.Max(horizontal,vertical)<-ContactTolerance) return null;
        var column=horizontal>=vertical;
        var side=column ? (left>right?LeaderBandSide.Left:LeaderBandSide.Right) :
            (bottom>top?LeaderBandSide.Bottom:LeaderBandSide.Top);
        double tx=(text.Left+text.Right)/2,ty=(text.Bottom+text.Top)/2;
        LeaderSite At(bool bent,double x,double y,double u,double v)
        {
            var edge=column ? (left>right?text.Right:text.Left) : (bottom>top?text.Top:text.Bottom);
            var rail=bent ? (column?x:y) : edge;
            var along=column?ty:tx;
            var tip=column?v:u;
            return new LeaderSite(side,bent,rail,along,tip,column?text.Top-text.Bottom:text.Right-text.Left,
                rail-(column?u:v),along-tip,(column?y:x)-tip);
        }
        bool Near(double x,double y,double u,double v) =>
            Math.Abs(x-u)<=AlignmentTolerance && Math.Abs(y-v)<=AlignmentTolerance;
        LeaderSite? result=null;
        foreach(var a in lines)
        {
            if(Math.Abs(a.Y-a.V)>StationTolerance || Math.Abs(a.X-a.U)<=AlignmentTolerance) continue;
            foreach(var b in lines)
            {
                if(Math.Abs(b.Y-b.V)<=StationTolerance) continue;
                bool Joint(double x,double y)=>Near(x,y,a.X,a.Y) || Near(x,y,a.U,a.V);
                var first=Joint(b.X,b.Y);
                if(!first && !Joint(b.U,b.V)) continue;
                var match=first ? At(true,b.X,b.Y,b.U,b.V) : At(true,b.U,b.V,b.X,b.Y);
                if(result.HasValue && Math.Abs(result.Value.Rail-match.Rail)>AlignmentTolerance) return null;
                result=match;
            }
        }
        if(result.HasValue || lines.Length!=1) return result;
        var l=lines[0];
        double Squared(double x,double y)=>(x-tx)*(x-tx)+(y-ty)*(y-ty);
        if(Near(l.X,l.Y,l.U,l.V)) return null;
        return Squared(l.X,l.Y)<Squared(l.U,l.V) ? At(false,l.X,l.Y,l.U,l.V) : At(false,l.U,l.V,l.X,l.Y);
    }

    // V18 落点在对侧四分之一区域时，先尝试从落点附近出图，禁止为对齐进一步拉长。
    internal static bool AcrossView(LeaderSite site,double low,double high) =>
        high>low && site.Sign*((low+high)/2-(site.Rail-site.Run))>(high-low)/4+AlignmentTolerance;

    // 仅允许斜段中部穿出本视图边界，不含尺寸线、界线端点或轮廓外的延伸段。
    internal static bool BoundaryWitness(double edge,double low,double high,double start,double end,
        double x,double y,double u,double v)
    {
        var gap=LeaderTextClearance;
        if(Math.Min(x,u)>=edge-gap || Math.Max(x,u)<=edge+gap || Math.Abs(v-y)<=StationTolerance) return false;
        var at=y+(v-y)*(edge-x)/(u-x);
        return at>Math.Max(low,Math.Min(start,end))+gap && at<Math.Min(high,Math.Max(start,end))-gap;
    }

    internal static bool LeaderNeighbours(LeaderSite a,LeaderSite b,double step) =>
        a.Side==b.Side && Positive(step) &&
        Math.Abs(a.Rail-b.Rail)<=Math.Min(MaxColumnShift,4*step) &&
        Math.Abs(a.Along-b.Along)<=Math.Max(3*step,(a.Span+b.Span)/2+step);

    internal static double LeaderPitch(LeaderSite a,LeaderSite b,double step) =>
        Math.Max(step,(a.Span+b.Span)/2+TextGap(true));

    internal static bool LeaderTooClose(LeaderSite a,LeaderSite b,double step) =>
        Positive(step) && Math.Abs(a.Along-b.Along)+StationTolerance<LeaderPitch(a,b,step);

    internal static double LeaderPairTarget(LeaderSite item,LeaderSite peer,double step,int direction) =>
        LeaderTooClose(item,peer,step) || LeaderReversed(item,peer)
            ? peer.Along+direction*LeaderPitch(item,peer,step) : item.Along;

    // 先扣除各对文字所需的最小间距，再把首末标注间的剩余空间均分。
    internal static double LeaderExtra(LeaderSite[] sorted,double step)
    {
        if(sorted.Length<3) return 0;
        var free=sorted[sorted.Length-1].Along-sorted[0].Along;
        for(var i=1;i<sorted.Length;i++) free-=LeaderPitch(sorted[i-1],sorted[i],step);
        return Math.Max(0,free/(sorted.Length-1));
    }

    // R 尺寸沿实际斜段向外延长，不能绕圆心旋转到另一段弧。
    internal static IEnumerable<(double X,double Y)> RadialExtensions(LeaderSite? site,double step)
    {
        if(site is not { Bent:true } s || !Positive(step)) yield break;
        double dx=s.Column?s.Run:s.SlopeRise,dy=s.Column?s.SlopeRise:s.Run;
        var scale=Math.Max(Math.Abs(dx),Math.Abs(dy));
        if(scale<=StationTolerance) yield break;
        for(int i=1;i<=3;i++) yield return (i*step*dx/scale,i*step*dy/scale);
    }

    internal static bool LeaderReversed(LeaderSite a,LeaderSite b) =>
        Math.Abs(a.Tip-b.Tip)>AlignmentTolerance && (a.Tip-b.Tip)*(a.Along-b.Along)<0;

    // V26 以原箭尖为起点，沿原斜段与目标列或行的交点移动。反向及近乎平行时不移。
    internal static (double X,double Y)? RadialAlignment(LeaderSite item,LeaderSite peer,double step)
    {
        if(!LeaderNeighbours(item,peer,step) || Math.Abs(item.Run)<=AlignmentTolerance) return null;
        var normal=peer.Rail-item.Rail;
        var scale=1+normal/item.Run;
        var along=item.SlopeRise*(scale-1);
        if(scale<=0 || Math.Abs(normal)<=AlignmentTolerance || Math.Abs(along)>3*step) return null;
        return item.Shift(peer.Rail,item.Along+along);
    }

    internal static bool KeepsRadialDirection(LeaderSite before,LeaderSite after) =>
        before.Side==after.Side && before.Run*after.Run>0 &&
        Math.Abs(before.Run*after.SlopeRise-after.Run*before.SlopeRise)<=StationTolerance*Math.Abs(before.Run);

    internal static bool KeepsChamferDirection(LeaderSite before,LeaderSite after) =>
        before.Side==after.Side && before.Run*after.Run>=0 && before.SlopeRise*after.SlopeRise>=0 &&
        SlopedLeader(after.Run,after.SlopeRise);

    // V16～V18：包围框与冲突先筛选。再考虑短引出、方向一致及长度，避免为凑齐而绕行。
    internal static IEnumerable<(double X,double Y)> LeaderTrials(LeaderSite item,LeaderSite peer,
        double targetAlong,double step)
    {
        if(!LeaderNeighbours(item,peer,step)) yield break;
        var pitch=LeaderPitch(item,peer,step);
        var order=Math.Abs(item.Tip-peer.Tip)>AlignmentTolerance ? Math.Sign(item.Tip-peer.Tip) :
            (item.Along<peer.Along?-1:1);
        var near=peer.Along+order*pitch;
        var length=peer.Distance(peer.Rail,peer.Along);
        var candidates=new[]{targetAlong,item.Along,near,near+order*step,near+order*step*2}
            .Distinct().Where(y=>order*(y-peer.Along)>=pitch-StationTolerance &&
                Math.Abs(y-item.Along)<=3*step).ToArray();
        if(candidates.Length==0) yield break;
        // V16 距离相近时才比较均匀性，避免为凑齐而大幅拉长引线。
        var shortest=candidates.Min(y=>item.Distance(peer.Rail,y));
        double Cost(double along)
        {
            var run=item.Run+peer.Rail-item.Rail;
            var rise=along-item.Tip;
            var distance=item.Distance(peer.Rail,along);
            var skew=length>StationTolerance ? Math.Abs(run*peer.Rise-rise*peer.Run)/length : 0;
            return distance+Math.Abs(distance-length)+skew+Math.Abs(along-targetAlong);
        }
        foreach(var along in candidates.OrderBy(y=>Math.Max(0,item.Distance(peer.Rail,y)-shortest-VisualGapTolerance))
            .ThenBy(y=>Math.Abs(y-targetAlong)<=AlignmentTolerance?0:1).ThenBy(Cost))
        {
            var delta=item.Shift(peer.Rail,along);
            if(Math.Max(Math.Abs(delta.X),Math.Abs(delta.Y))>
                (LeaderTooClose(item,peer,step)?StationTolerance:AlignmentTolerance)) yield return delta;
        }
    }
}
