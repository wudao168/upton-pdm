#nullable enable
using System;
using System.Linq;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // BL06～BL40。所有长度为纸面米，档位为企业试排参数，不能按留白单独判错。
    internal const double LayoutGapFloor=.008, LayoutGapGoal=.012, LayoutFrameGap=.008, LayoutTitleGap=.010;
    internal static readonly (int Count,double Low,double High,double Readable,double Upper)[] LayoutBands =
    {
        (5,.35,.55,.030,.050), (12,.45,.65,.045,.070), (25,.55,.75,.065,.095),
        (50,.65,.85,.085,.125), (int.MaxValue,.75,.90,.105,.160)
    };

    internal sealed partial class MainOrientation
    {
        internal (int Left,int Right,int Bottom,int Top) SideDemand(int face,int right,int up)
        {
            if(face==0 || right==0 || up==0) return default;
            int left=0,east=0,bottom=0,top=0;
            foreach(var h in holes.Where(h=>h.Face==face))
            {
                var x=Value(h.Center,right);
                var y=Value(h.Center,up);
                var weight=h.Recess || h.Special?2:1;
                if(Length(right)/2-Math.Abs(x)<Length(up)/2-Math.Abs(y))
                {
                    if(x<0) left+=weight; else east+=weight;
                }
                else if(y<0) bottom+=weight; else top+=weight;
            }
            return (left,east,bottom,top);
        }

        internal (int Mouths,int Steps,int Faces,bool Cluster) LayoutFeatures()
        {
            var directions=new[]{Face,-Face,SideFace,VerticalFace}.Where(n=>n!=0).Distinct().ToArray();
            if(directions.Length==0) return (0,0,FaceCount,false);
            var profiles=directions.Select(Counts).ToArray();
            var active=directions.Where(n=>holes.Any(h=>h.Face==n)).ToArray();
            bool Cluster(int normal)
            {
                var row=holes.Where(h=>h.Face==normal).ToArray();
                if(row.Length<3) return false;
                double Spread(int axis)=>row.Max(h=>Value(h.Center,axis))-row.Min(h=>Value(h.Center,axis));
                return Enumerable.Range(1,3).Where(axis=>axis!=Math.Abs(normal))
                    .All(axis=>Spread(axis)<Length(axis)*.35);
            }
            return (profiles.Max(p=>p.Count),profiles.Max(p=>p.Features+p.Recesses),FaceCount,
                active.Length==1 && Cluster(active[0]));
        }
    }

    // 共用纸面单位。按相对两侧分别预留定位尺寸和合注层，不把孔数直接等同于层数。
    internal static (double X,double Y) PlateSpace(
        (int Left,int Right,int Bottom,int Top) f,(int Left,int Right,int Bottom,int Top) t,
        (int Left,int Right,int Bottom,int Top) s,bool sideRight,bool above)
    {
        double Space(int load)=>FirstDimensionOffset+VisualRowStep*Math.Min(LayoutBands.Length-1,(int)Math.Ceiling(Math.Sqrt(load)));
        double Axis(int near,int facing,int adjacent,int far,int adjacentNear,int adjacentFar)=>
            Space(Math.Max(near,adjacentNear))+Math.Max(Space(facing),Space(adjacentFar))+
            LayoutGapGoal+Space(adjacent)+Space(far);
        return (sideRight?Axis(f.Left,f.Right,s.Left,s.Right,t.Left,t.Right):Axis(f.Right,f.Left,s.Right,s.Left,t.Right,t.Left),
            above?Axis(f.Bottom,f.Top,t.Bottom,t.Top,s.Bottom,s.Top):Axis(f.Top,f.Bottom,t.Top,t.Bottom,s.Top,s.Bottom));
    }

    internal readonly struct LayoutDemand
    {
        internal readonly int Band;
        internal readonly int Dimensions;
        internal readonly bool Local;
        internal LayoutDemand(int dimensions,int mouths,int steps,int faces,int crowdedSide=0,bool local=false,int complexLabels=0)
        {
            Dimensions=Math.Max(0,dimensions);
            Local=local;
            // 面数只作复杂程度下限。同一个沉孔的各层圆口、两个端面不能逐个累加为加工尺寸。
            int complexity=faces>=70 ? 3 : faces>=42 ? 2 : faces>=10 ? 1 : 0;
            int features=mouths>=24 ? 4 : mouths>=10 || steps>=8 ? 3 :
                mouths>=4 || steps>=3 ? 2 : mouths>0 || steps>0 ? 1 : 0;
            if(local) features=Math.Min(features,2);
            int count=Dimensions+Math.Min(6,Math.Max(0,complexLabels));
            Band=Math.Max(Array.FindIndex(LayoutBands,d=>count<=d.Count),Math.Max(complexity,features));
            if(PreferChain(crowdedSide)) Band=Math.Max(Band,3);
        }

        internal (int Count,double Low,double High,double Readable,double Upper) Target => LayoutBands[Band];
        internal double ProjectionGap(bool alongLength) =>
            Math.Min(.044,.025+.005*Band+(alongLength ? .002 : 0));

        // 5:1 以下沿用原有档位，10:1、20:1 仅针对仍难辨识的微型件。
        internal (double Numerator,double Denominator) Choose(double limit,double length,
            double combinedWidth,double combinedHeight,double width,double height,double reserved,double shortEdge=0)
        {
            if(!Positive(limit) || !Positive(length) || !Positive(width) || !Positive(height)) return default;
            if(limit<1) return FitScale(limit);
            var result=(Numerator:1d,Denominator:1d);
            foreach(var scale in new[]{1d,2d,5d,10d,20d})
            {
                if(scale>limit+1e-9) break;
                if(scale>5 && (Local || length*result.Numerator>=.022)) break;
                var occupancy=Math.Max((combinedWidth*scale+reserved)/width,(combinedHeight*scale+reserved)/height);
                if(scale>1 && !Improves(length*result.Numerator,shortEdge*result.Numerator,
                    scale/result.Numerator,occupancy,false)) break;
                result=(scale,1d);
            }
            return result;
        }

        // 长边偏小与局部拥挤独立判定。细长件用短边校验，不为留白跨越过大的比例档。
        internal bool Small(double length,double shortEdge) => Positive(length) &&
            (length<Target.Readable-1e-8 || shortEdge>0 && shortEdge<Math.Min(.016,Target.Readable*.30)
                && length<Target.Upper);
        internal bool Improves(double length,double shortEdge,double factor,double occupancy,bool tight)
        {
            if(factor<=1 || !Positive(length) || !Positive(occupancy) || occupancy>1+1e-8) return false;
            var target=Target;
            if(!Small(length,shortEdge) && (!tight || Local)) return false;
            double next=length*factor;
            if(next>target.Upper && (Band==0 || length>=target.Readable*.8) && !tight) return false;
            if(next>target.Upper*1.18 && next-target.Upper>target.Readable-length) return false;
            return occupancy<=target.High || length<target.Readable*.80 || tight && !Local;
        }

        internal bool NeedsDetail(double length,double occupancy,bool interference) =>
            interference && Positive(length) && (Local || length<Target.Readable || occupancy>Target.High);
    }

    // L 形可用区：下排停在标题栏左侧，右上视图可伸到标题栏上方。
    // 坐标均相对同一投影原点，不改变投影关系。
    internal static (double X,double Y)? ProjectionOffset(
        (double L,double B,double R,double T) frame,(double L,double T)? title,
        (double L,double B,double R,double T)[] boxes,
        (double L,double B,double R,double T)[]? reserved=null)
    {
        if(boxes.Length==0) return null;
        double xmin=frame.L-boxes.Min(b=>b.L), xmax=frame.R-boxes.Max(b=>b.R);
        double ymin=frame.B-boxes.Min(b=>b.B), ymax=frame.T-boxes.Max(b=>b.T);
        if(xmin>xmax || ymin>ymax) return null;
        double cx=(xmin+xmax)/2,cy=(ymin+ymax)/2;
        // V45～V48 用各投影连同标注的占用面积估计重心，固定图签及说明不随投影移动。
        // 仅在原有余量内修正，保留两侧净空。落点不安全时仍按原有 L 形布局避让。
        double mass=0,mx=0,my=0;
        void Accumulate(double l,double b,double r,double t)
        {
            var area=Math.Max(0,r-l)*Math.Max(0,t-b);
            mass+=area;
            mx+=area*(l+r-frame.L-frame.R)*.5;
            my+=area*(b+t-frame.B-frame.T)*.5;
        }
        foreach(var box in boxes) Accumulate(box.L+cx,box.B+cy,box.R+cx,box.T+cy);
        if(title.HasValue) Accumulate(title.Value.L,frame.B,frame.R,title.Value.T);
        if(reserved!=null) foreach(var r in reserved) Accumulate(r.L,r.B,r.R,r.T);
        double Adjust(double moment,double slack) => mass>0 ? Math.Max(-slack/3,Math.Min(slack/3,moment/mass)) : 0;
        var balancedX=cx-Adjust(mx,xmax-xmin);
        var balancedY=cy-Adjust(my,ymax-ymin);
        if(reserved==null || reserved.Length==0)
        {
            if(!title.HasValue || boxes.All(b=>b.R+balancedX<=title.Value.L-LayoutTitleGap ||
                b.B+balancedY>=title.Value.T+LayoutTitleGap)) return (balancedX,balancedY);
        }
        if(reserved is {Length:>0})
        {
            var initial=ProjectionOffset(frame,title,boxes);
            if(!initial.HasValue) return null;
            var (x0,y0)=initial.Value;
            bool Clear(double x,double y)
            {
                foreach(var b in boxes)
                {
                    if(title.HasValue && b.R+x>title.Value.L-LayoutTitleGap &&
                        b.B+y<title.Value.T+LayoutTitleGap) return false;
                    foreach(var r in reserved)
                        if(b.L+x<r.R && b.R+x>r.L && b.B+y<r.T && b.T+y>r.B) return false;
                }
                return true;
            }
            if(Clear(balancedX,balancedY)) return (balancedX,balancedY);
            if(Clear(x0,y0)) return initial;
            var leftEdge=boxes.Min(b=>b.L);
            var rightEdge=boxes.Max(b=>b.R);
            var bottomEdge=boxes.Min(b=>b.B);
            var topEdge=boxes.Max(b=>b.T);
            var xs=new[]{x0,xmin,xmax}.Concat(reserved.SelectMany(r=>new[]{r.L-rightEdge-.0001,r.R-leftEdge+.0001}));
            var ys=new[]{y0,ymin,ymax}.Concat(reserved.SelectMany(r=>new[]{r.B-topEdge-.0001,r.T-bottomEdge+.0001}));
            var nearX=xs.Where(x=>x>=xmin && x<=xmax).Distinct().OrderBy(x=>Math.Abs(x-x0)).Take(12).ToArray();
            var nearY=ys.Where(y=>y>=ymin && y<=ymax).Distinct().OrderBy(y=>Math.Abs(y-y0)).Take(12).ToArray();
            foreach(var offset in (from x in nearX from y in nearY
                orderby (x-x0)*(x-x0)+(y-y0)*(y-y0) select (X:x,Y:y)))
                if(Clear(offset.X,offset.Y)) return offset;
            // BL43～46 固定说明可位于两块投影之间。外接框候选均失败时，
            // 仅对初始冲突求四个单轴整组位移，仍须逐框复核所有障碍及图签。
            double leftShift=x0,rightShift=x0,downShift=y0,upShift=y0;
            foreach(var b in boxes)
            foreach(var r in reserved)
            {
                if(b.L+x0>=r.R || b.R+x0<=r.L || b.B+y0>=r.T || b.T+y0<=r.B) continue;
                leftShift=Math.Min(leftShift,r.L-b.R-.0001);
                rightShift=Math.Max(rightShift,r.R-b.L+.0001);
                downShift=Math.Min(downShift,r.B-b.T-.0001);
                upShift=Math.Max(upShift,r.T-b.B+.0001);
            }
            var shifts=new (double X,double Y)[]{(leftShift,y0),(rightShift,y0),(x0,downShift),(x0,upShift)};
            foreach(var p in shifts.OrderBy(p=>Math.Abs(p.X-x0)+Math.Abs(p.Y-y0)))
                if(p.X>=xmin && p.X<=xmax && p.Y>=ymin && p.Y<=ymax && Clear(p.X,p.Y)) return p;
            return null;
        }
        if(!title.HasValue) return (cx,cy);
        double left=title.Value.L-LayoutTitleGap-.0001, top=title.Value.T+LayoutTitleGap+.0001;
        var best=double.PositiveInfinity;
        (double X,double Y)? result=null;
        foreach(var y in boxes.Select(b=>top-b.B).Concat(new[]{cy}))
        {
            if(y<cy || y>ymax) continue;
            var x=cx;
            foreach(var b in boxes)
                if(b.B+y<top-1e-9) x=Math.Min(x,left-b.R);
            if(x<xmin) continue;
            double cost=(cx-x)*(cx-x)+(cy-y)*(cy-y);
            if(cost<best){best=cost;result=(x,y);}
        }
        return result;
    }

    // 预计投影跨过标题栏时，在确定自动比例前为首层、外层及孔位层预留纸面高度。
    internal static bool NeedsRailReserve(double height,double width,double length,double available,
        double leftColumn,int mouths,int steps,bool local)
    {
        if(local || !Positive(height) || !Positive(width) || !Positive(available) ||
            width+2*FirstDimensionOffset<=leftColumn || length<2*LayoutBands[2].Readable ||
            Math.Max(mouths,steps)<MinimumChainHoleCount) return false;
        int rails=Math.Min(MaximumLocationRows,Math.Max(mouths,steps));
        return height+LayoutGapGoal+2*FirstDimensionOffset+rails*VisualRowStep>available;
    }

    internal static double[] InwardSteps(double available,double required)
    {
        if(!Positive(available) || !Positive(required)) return Array.Empty<double>();
        var bound=Math.Min(available,required);
        return new[]{bound,Math.Min(bound,VisualRowStep*.55),Math.Min(bound,VisualRowStep*.5)}
            .Distinct().Where(d=>d>AlignmentTolerance).ToArray();
    }



    internal static bool LinearOverviewAllowed(bool planned,bool ordinate) => !planned && !ordinate;

    // 只允许向投影轴方向调整间距，整组平移避让图框和标题栏。单位为纸面米。
    internal static (double X,double Y)[]? FitProjectionGroup(
        (double L,double B,double R,double T) frame,(double L,double T)? title,
        (int X,int Y)[] axes,(int View,double L,double B,double R,double T)[] boxes,
        (double L,double B,double R,double T)[]? reserved=null)
    {
        if(axes.Length<2 || axes.Length>5 || axes[0]!=(0,0) || axes.Distinct().Count()!=axes.Length ||
           axes.Skip(1).Any(v=>Math.Abs(v.X)+Math.Abs(v.Y)!=1) ||
           boxes.Any(b=>b.View<0 || b.View>=axes.Length || !(b.R>b.L && b.T>b.B)) ||
           !(frame.R>frame.L && frame.T>frame.B)) return null;
        var groups=boxes.ToLookup(b=>b.View);
        if(groups.Count!=axes.Length) return null;
        // 空间受限时只对原本已经拥挤的视图尝试局部改善，BL06 仍按原标准检查。
        var tight=LayoutGapFloor+.0001;
        var goals=new[]{(X:LayoutGapGoal,Y:LayoutGapGoal),(X:tight,Y:tight),
            (X:LayoutGapFloor*.75,Y:tight),(X:tight,Y:LayoutGapFloor*.75),
            (X:LayoutGapFloor*.5,Y:tight),(X:tight,Y:LayoutGapFloor*.5),
            (X:LayoutGapFloor*.75,Y:LayoutGapFloor*.75),(X:LayoutGapFloor*.5,Y:LayoutGapFloor*.75)};
        foreach(var target in goals)
        {
            var shifts=new (double X,double Y)[axes.Length];
            var placed=new (double L,double B,double R,double T)[boxes.Length];
            int count=0;
            for(int i=0;i<axes.Length;i++)
            {
                var axis=axes[i];
                bool horizontal=axis.X!=0;
                double goal=horizontal?target.X:target.Y;
                double need=double.NegativeInfinity;
                foreach(var b in groups[i])
                for(int j=0;j<count;j++)
                {
                    var p=placed[j];
                    double cross=horizontal ? Math.Max(b.B-p.T,p.B-b.T) : Math.Max(b.L-p.R,p.L-b.R);
                    if(cross>=goal) continue;
                    double gap=horizontal ? (axis.X>0?b.L-p.R:p.L-b.R) : (axis.Y>0?b.B-p.T:p.B-b.T);
                    need=Math.Max(need,goal-gap);
                }
                double dist=Math.Max(0,need);
                shifts[i]=(axis.X*dist,axis.Y*dist);
                foreach(var b in groups[i])
                    placed[count++]=(b.L+shifts[i].X,b.B+shifts[i].Y,b.R+shifts[i].X,b.T+shifts[i].Y);
            }
            var offset=ProjectionOffset(frame,title,placed,reserved);
            if(!offset.HasValue) continue;
            return shifts.Select(d=>(d.X+offset.Value.X,d.Y+offset.Value.Y)).ToArray();
        }
        return null;
    }

    // BL42 投影组可能横向受标题栏限制，纵向仍可错开相对的标注层（反之亦然）。
    // 每个方向整体平移，同一行或列保持投影对齐。只使用空余空间，已靠近边界的物体不再外移。
    internal static (double X,double Y)[]? FitFacingRails(
        (double L,double B,double R,double T) frame,(double L,double T)? title,
        (int X,int Y)[] axes,(int View,double L,double B,double R,double T)[] boxes)
    {
        if(axes.Length is <2 or >5 || axes[0]!=(0,0) || axes.Distinct().Count()!=axes.Length ||
            axes.Skip(1).Any(a=>Math.Abs(a.X)+Math.Abs(a.Y)!=1) ||
            boxes.Any(b=>b.View<0 || b.View>=axes.Length || !(b.R>b.L && b.T>b.B)) ||
            boxes.Select(b=>b.View).Distinct().Count()!=axes.Length) return null;
        var result=new (double X,double Y)[axes.Length];
        bool changed=false;
        foreach(bool x in new[]{false,true})
        {
            int Ray(int i)=>x?axes[i].X:axes[i].Y;
            var groups=boxes.Select(b=>(i:Ray(b.View),lo:x?b.L:b.B,hi:x?b.R:b.T,
                a:x?b.B+result[b.View].Y:b.L,z:x?b.T+result[b.View].Y:b.R)).ToArray();
            if(!groups.Any(g=>g.i!=0)) continue;
            var gap=new[]{double.PositiveInfinity,double.PositiveInfinity};
            foreach(var b in groups.Where(b=>b.i!=0))
            foreach(var a in groups.Where(a=>a.i==0))
            {
                if(!LayoutGapTooSmall(Math.Max(b.a-a.z,a.a-b.z))) continue;
                int j=b.i<0?0:1;
                gap[j]=Math.Min(gap[j],j==0?a.lo-b.hi:b.lo-a.hi);
            }
            if(!LayoutGapTooSmall(gap.Min())) continue;
            // 三条投影带各自可用的行程。将较窄的一侧留在边界，利用中间一排的余量，
            // 不因最大净距略小于某一档位而放弃全部改善，也不把已有冲突推向另一侧。
            double overLow=0,overHigh=0;
            var low=new[]{double.NegativeInfinity,double.NegativeInfinity,double.NegativeInfinity};
            var high=new[]{double.PositiveInfinity,double.PositiveInfinity,double.PositiveInfinity};
            foreach(var b in groups)
            {
                double min=x?frame.L:frame.B,max=x?frame.R:frame.T;
                if(title.HasValue)
                {
                    if(x && b.a<title.Value.T+LayoutTitleGap) max=Math.Min(max,title.Value.L-LayoutTitleGap);
                    if(!x && b.z>title.Value.L-LayoutTitleGap) min=Math.Max(min,title.Value.T+LayoutTitleGap);
                }
                if(b.i<0) overLow=Math.Max(overLow,min-b.lo);
                if(b.i>0) overHigh=Math.Max(overHigh,b.hi-max);
                int k=b.i+1;
                low[k]=Math.Max(low[k],Math.Min(0,min-b.lo));
                high[k]=Math.Min(high[k],Math.Max(0,max-b.hi));
            }
            var lower=Math.Max(low[0],low[1]);
            var upper=Math.Min(high[1],high[2]);
            var target=Math.Min(LayoutGapGoal,Math.Min(gap[0]+upper-low[0],gap[1]+high[2]-lower));
            target=Math.Min(target,(gap[0]+gap[1]+high[2]-low[0])/2);
            if(target<LeaderTextClearance || target<=gap.Min()+AlignmentTolerance) continue;
            // 已超框时不要把全部余量都花在放大层距上。以三带间的相对位移为约束，
            // 优先收回超框量，不能用减小另一侧本已不足的净距换取边界空间。
            if((overLow>0 || overHigh>0) && target>=LayoutGapFloor)
            {
                var near=Math.Max(0,LayoutGapFloor-gap[0]);
                var far=Math.Max(0,LayoutGapFloor-gap[1]);
                var start=Math.Max(low[1],low[0]+near);
                var end=Math.Min(high[1],high[2]-far);
                if(start<=end)
                {
                    var from=Math.Min(end,Math.Max(start,overLow+near));
                    var to=Math.Max(start,Math.Min(end,-overHigh-far));
                    var middle=overLow>0 && overHigh>0 ? (from+to)*.5 : overLow>0 ? from : to;
                    var first=Math.Min(overLow,middle-near);
                    var last=Math.Max(-overHigh,middle+far);
                    for(int i=0;i<axes.Length;i++)
                    {
                        var motion=Ray(i)<0?first:Ray(i)>0?last:middle;
                        if(x) result[i].X=motion;
                        else result[i].Y=motion;
                    }
                    changed=true;
                    continue;
                }
            }
            var left=Math.Max(0,target-gap[0]);
            var right=Math.Max(0,target-gap[1]);
            lower=Math.Max(lower,low[0]+left);
            upper=Math.Min(upper,high[2]-right);
            if(lower>upper+1e-10) continue;
            var center=Math.Max(lower,Math.Min(0,upper));
            for(int i=0;i<axes.Length;i++)
            {
                var ray=Ray(i);
                var motion=ray<0?Math.Min(0,center-left):ray>0?Math.Max(0,center+right):center;
                if(x) result[i].X=motion;
                else result[i].Y=motion;
            }
            changed=true;
        }
        return changed?result:null;
    }

    internal const double LayoutFeatureGap=.001;
    internal static double NextLayoutFactor(double scale,bool local,double length)
    {
        if(!Positive(scale)) return 1;
        var next=PreferredScales.LastOrDefault(x=>x.Numerator/x.Denominator>scale+1e-8);
        if(next.Denominator>0) return next.Numerator/next.Denominator/scale;
        if(local || length>=.022 || scale>=20) return 1;
        return (scale<10 ? 10 : 20)/scale;
    }

    internal static double RingGap(double centers,double r1,double r2)
    {
        if(!Positive(r1) || !Positive(r2)) return double.PositiveInfinity;
        double gap=Math.Max(centers-r1-r2,Math.Abs(r1-r2)-centers);
        return gap>.00001 ? gap : double.PositiveInfinity;
    }

    internal static bool ComplexLabel(string text) => !string.IsNullOrEmpty(text) &&
        (text.Contains("±") || text.Contains("+") || text.Contains("⌖") || text.Contains("⏥") ||
         text.Contains("⊥") || text.Contains("∥") || text.Contains("Ⓜ") ||
         System.Text.RegularExpressions.Regex.IsMatch(text,@"\b[A-HJ-LN-Zahfg]([5-9]|1[0-2])\b|[-−]0[.,]\d"));

    internal static bool LayoutGapTooSmall(double distance) => distance<LayoutGapFloor-.00001;

    // 已排定的坐标链保持不动。孔标注移开后，不能以新增文字干涉或引线交叉换取净空。
    internal static bool ClearChainText(bool sameCircle, bool clear, int oldCrossings, int newCrossings) =>
        sameCircle && clear && newCrossings<=oldCrossings;
}
