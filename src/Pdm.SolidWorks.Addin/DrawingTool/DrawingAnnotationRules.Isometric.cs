#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal const double IsoGap=.010, IsoMinimum=.30;
    private const double IsoRegularLow=.40, IsoRegularHigh=.60, IsoCompactHigh=.45;
    internal const string IsoName="UPLM轴测";
    internal static bool IsIsometric(double[]? m) => m is {Length:>=9} &&
        new[]{2,5,8}.All(i=>Math.Abs(Math.Abs(m[i])-1/Math.Sqrt(3))<.001);

    // Z64 用相同的观察象限、正旋转和朝上轴核对新建视图与复开结果。
    internal static bool MatchesReference(double[]? m,(int X,int Y,int Z,int Vertical) aim,bool checkUp)
    {
        if(m==null || !IsIsometric(m) || aim.X*m[2]<=0 || aim.Y*m[5]<=0 || aim.Z*m[8]<=0) return false;
        var determinant=m[0]*(m[4]*m[8]-m[5]*m[7])-m[1]*(m[3]*m[8]-m[5]*m[6])+m[2]*(m[3]*m[7]-m[4]*m[6]);
        if(!(determinant>0)) return false;
        var axis=Math.Abs(aim.Vertical);
        return !checkUp || (axis>=1 && axis<=3 && Math.Sign(aim.Vertical)*m[3*(axis-1)+1]>=.8);
    }

    internal static double IsoScale(double length,double unitLength,double fraction)
    {
        if(!Positive(length) || !Positive(unitLength) || !Positive(fraction) || fraction<IsoMinimum) return 0;
        return Math.Floor(Math.Min(fraction,ReferenceFraction)*length/unitLength*1000000)/1000000;
    }
    // Z37～Z66。只在内存中比较连续矩形，投影单位为纸面米，宽高使用同一比例。
    internal const double IsoFillLow=.60, IsoFillHigh=.75, IsoEdgeMargin=.002;
    private const double IsoSlenderRatio=.22;
    internal static (double Low,double High) ReferenceRange(int band,bool plate,bool slender) =>
        (IsoRegularLow,plate ? IsoRegularHigh : slender ? .70 : ReferenceFraction);

    // 同等可读时先右上、右中、右下，再比较其他位置。用实体中心，避免按选择框排序。
    private static int ReferenceRegion(double u,double v) =>
        u<.5 ? 3 : v>=2d/3 ? 0 : v>=1d/3 ? 1 : 2;
    internal readonly struct IsoPlacement
    {
        internal readonly double Length,X,Y,RoomWidth,RoomHeight,Capacity,Limit;
        internal IsoPlacement(double length,double x,double y,double width,double height,double capacity,double limit)
        { Length=length; X=x; Y=y; RoomWidth=width; RoomHeight=height; Capacity=capacity; Limit=limit; }

        // 小于目标区间且确实可以改善才提醒。主次限制优先，不能因占不满留白而反复报警。
        internal string Review(double measured,double x,double y,double main)
        {
            if(measured+StationTolerance<main*IsoMinimum) return "Z25 轴测图过小，请调整比例或省略。";
            if(Length<=0 || OversizedIsometric(main,measured)) return "";
            if(measured>Limit+StationTolerance) return "Z65 轴测图占幅过大，请减小参考图比例。";
            if(measured+StationTolerance<Math.Min(Length,main*IsoRegularLow)*.95)
                return "Z52 轴测图偏小，存在可利用的连续留白，请移位或放大。";
            if(measured>Math.Max(Length,Capacity*IsoFillHigh)*1.05+StationTolerance)
                return "Z52 轴测图占用留白过多，请核对视图间距与比例。";
            if(Math.Abs(x-X)>RoomWidth*.20 || Math.Abs(y-Y)>RoomHeight*.20)
                return "Z66 轴测图偏离推荐留白中心，请核对观察位置及图面平衡。";
            return "";
        }
    }

    internal static IsoPlacement PlanIsometric(double left,double bottom,double right,double top,
        double mainWidth,double mainHeight,double w,double h,LayoutDemand demand,
        (double L,double B,double R,double T)[] obstacles,bool? plate=null)
    {
        var width=right-left;
        var height=top-bottom;
        if(!Positive(width) || !Positive(height) || !Positive(mainWidth) || !Positive(mainHeight) ||
           !Positive(w) || !Positive(h)) return default;
        double main=Math.Max(mainWidth,mainHeight), unit=Math.Max(w,h);
        double rx=w/unit,ry=h/unit;
        var fill=IsoFillLow+(IsoFillHigh-IsoFillLow)*demand.Band/(LayoutBands.Length-1);
        var range=ReferenceRange(demand.Band,(plate??true) && main>Math.Max(width,height)*.40,
            Math.Min(mainWidth,mainHeight)<main*IsoSlenderRatio);
        double limit=main*range.High;
        double min=main*IsoMinimum;
        if(limit<min) return default;

        var blocks=obstacles.Where(b=>b.R>b.L && b.T>b.B).Select(b=>(L:b.L-IsoGap,B:b.B-IsoGap,R:b.R+IsoGap,T:b.T+IsoGap))
            .Where(b=>b.R>left && b.L<right && b.T>bottom && b.B<top).Distinct()
            .OrderBy(b=>b.L).ThenBy(b=>b.B).ToArray();
        double best=double.NegativeInfinity;
        int bestRegion=int.MaxValue;
        IsoPlacement result=default;
        void Consider(double l,double b,double r,double t)
        {
            double rw=r-l,rh=t-b;
            double capacity=Math.Min(rw/rx,rh/ry);
            if(capacity<min) return;
            // 常规占主视长边的 40%～60%。只有可用长边超过主视长边时才放宽上限。
            var ceiling=capacity<main*IsoRegularHigh ? main*IsoCompactHigh :
                capacity<=main ? main*IsoRegularHigh : capacity*fill;
            var allowed=Math.Min(limit,Math.Max(main*range.Low,ceiling));
            double length=Math.Min(allowed,Math.Max(min,Math.Max(capacity*fill,Math.Min(capacity,main*range.Low))));
            double x=(l+r)*.5,y=(b+t)*.5;
            // 同等表达能力优先右侧。让长条留白和上下失衡的候选让位于更居中的宽阔区域。
            double u=(x-left)/width,v=(y-bottom)/height;
            int region=ReferenceRegion(u,v);
            double score=length/limit+.13*Math.Sqrt(rw*rh/(width*height))-.12*Math.Abs(u-.75)-.08*Math.Abs(v-.57);
            // F13 先比较能否按目标区间放下，再比较位置偏好。右侧留白不能迫使轴测图缩小。
            if(result.Length>0)
            {
                // 候选间净空足以显著放大轴测图时，先选可读性更高的区域。
                bool preferred=length+StationTolerance>=main*range.Low;
                bool prior=result.Length+StationTolerance>=main*range.Low;
                var sizeStep=main*(IsoRegularHigh-IsoRegularLow)/2;
                if(preferred!=prior ? !preferred : Math.Abs(length-result.Length)>sizeStep ?
                    length<result.Length : region!=bestRegion ? region>bestRegion : score<=best) return;
            }
            best=score;
            bestRegion=region;
            result=new IsoPlacement(length,x,y,rw,rh,capacity,allowed);
        }

        // 固定左边界，从左至右扫过每个障碍。遇到阻挡时结算当前矩形，再延伸剩余的上下区间。
        var gaps=new List<(double B,double T)>();
        foreach(double x in blocks.Select(o=>o.R).Where(x=>x>left && x<=right-rx*min).Append(left).Distinct())
        {
            gaps.Clear();
            gaps.Add((bottom,top));
            foreach(var o in blocks)
            {
                if(gaps.Count==0) break;
                if(o.R<=x) continue;
                for(int i=gaps.Count-1;i>=0;i--)
                {
                    var g=gaps[i];
                    if(o.T<=g.B || o.B>=g.T) continue;
                    if(o.L>x) Consider(x,g.B,o.L,g.T);
                    gaps.RemoveAt(i);
                    if(o.B-g.B>=ry*min) gaps.Add((g.B,o.B));
                    if(g.T-o.T>=ry*min) gaps.Add((o.T,g.T));
                }
            }
            foreach(var g in gaps) Consider(x,g.B,right,g.T);
        }
        return result;
    }

    internal sealed partial class MainOrientation
    {
        internal int FaceCount;
        internal readonly Dictionary<int,int> EndFeatures=new();
        internal int EndCount(int side)=>EndFeatures.TryGetValue(side,out var n)?n:0;
        internal bool SingleBody;
        private readonly HashSet<int> flatEnds=new();
        private readonly HashSet<int> flatSides=new();
        private int roundAxis,outerWalls,innerWalls;
        internal void RecordReferencePlane(int normal,bool fullRectangle)
        {
            flatEnds.Add(normal);
            if(fullRectangle) flatSides.Add(normal);
        }
        internal void RecordReferenceWall(int axis,bool inner)
        {
            if(roundAxis!=0 && roundAxis!=axis) { roundAxis=-1; return; }
            roundAxis=axis;
            if(inner) innerWalls++; else outerWalls++;
        }
        // 仅两平端和完整同轴圆柱壁，或六个满幅矩形面。面数本身不能证明形状简单。
        internal bool SimpleReference => SingleBody && steps.Count==0 && details.Count==0 &&
            (FaceCount==6 && flatSides.Count==6 ||
             roundAxis>0 && outerWalls==1 && innerWalls<=1 && FaceCount==3+innerWalls &&
             flatEnds.Contains(roundAxis) && flatEnds.Contains(-roundAxis) &&
             holes.All(h=>!h.Recess && !h.Special && Math.Abs(h.Face)==roundAxis));
        internal bool BasicViewsSufficient(IEnumerable<int> normals)
        {
            if(!SimpleReference) return false;
            var axes=normals.Select(a=>Math.Abs(a)).Where(a=>a>=1 && a<=3).Distinct().ToArray();
            return axes.Length>=2 && (roundAxis==0 || axes.Contains(roundAxis));
        }
        private readonly Dictionary<int,int> shoulderFaces=new();
        internal void RecordShoulder(int normal) =>
            shoulderFaces[normal]=shoulderFaces.TryGetValue(normal,out var n) ? n+1 : 1;
        internal bool PlateReference => Shaft==0 && Length(Axis)<=.33*span.Where((_,i)=>i!=Axis-1).Min();

        // 比较八个有向八分区。安装面及主加工面取向优先，正反孔口分别计数。
        internal (int X,int Y,int Z,int Vertical) IsoDirection(double[]? mainMatrix)
        {
            var vertical=WorkUp!=0 ? WorkUp : MountNormal!=0 ? -MountNormal : PlateReference ? Face : Up;
            // 轴测跟随实际主视图的朝上方向。主视图本身的偏差另由 X14、X16 和 M02 报告。
            if((OrdinaryShaft || IsPin) && ViewAxis(mainMatrix,2)==Face)
            {
                var drawnUp=ViewAxis(mainMatrix,1);
                if(drawnUp!=0 && Math.Abs(drawnUp)!=Axis) vertical=drawnUp;
            }
            var sides=Enumerable.Range(1,3).SelectMany(i=>new[]{-i,i}).ToDictionary(i=>i,i=>Counts(i));
            var ranked=Enumerable.Range(0,8).Select(i=>{
                var axes=new[]{(i&1)==0?1:-1,(i&2)==0?2:-2,(i&4)==0?3:-3};
                return new { axes, upright=axes.Contains(vertical), front=axes.Contains(Face), head=PinProfile && axes.Contains(PinHead),
                    holes=axes.Sum(a=>sides[a].Count+EndCount(a)), recess=axes.Sum(a=>sides[a].Recesses+endRings.Count(r=>r.Face==a && r.Recess)),
                    detail=axes.Sum(a=>sides[a].Features+(shoulderFaces.TryGetValue(a,out var n)?n:0)), top=axes.Contains(Up),right=axes.Contains(Right) };
            }).OrderByDescending(c=>c.upright).ThenByDescending(c=>c.front).ThenByDescending(c=>c.head)
              .ThenByDescending(c=>c.axes.Sum(BendOpenings)).ThenByDescending(c=>c.axes.Sum(PairDetail)).ThenByDescending(c=>c.holes).ThenByDescending(c=>c.recess).ThenByDescending(c=>c.detail)
              .ThenByDescending(c=>c.top).ThenByDescending(c=>c.right).First().axes;
            return (ranked[0],ranked[1],ranked[2],vertical);
        }
    }
}
