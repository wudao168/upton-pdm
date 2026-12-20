#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal const double ShortPinRatio=2.5, LongPinRatio=4;
    internal const double MinimumPinLandFraction=.12;
    internal static bool PinLowSide(IEnumerable<double> stations,double middle,bool fallback)
    {
        var pts=stations.ToArray();
        if(pts.Length==0) return fallback;
        var offset=(pts.Min()+pts.Max())/2-middle;
        return Math.Abs(offset)<=ContactTolerance ? fallback : offset<0;
    }
    internal sealed partial class MainOrientation
    {
        private readonly List<(int Face,double[] Circle,bool Recess)> endRings=new();
        internal void AddEndCircle(int face,double[] circle,bool recess)
        {
            if(face==0 || circle.Length<7 || !(circle[6]>0)) return;
            var index=endRings.FindIndex(e=>e.Face==face && SameStation(e.Circle,circle,face));
            if(index<0) endRings.Add((face,circle,recess));
            else if(recess) endRings[index]=(face,circle,true);
        }
        private static bool SameStation(double[] a,double[] b,int face) =>
            Enumerable.Range(0,3).All(i=>i==Math.Abs(face)-1 || Math.Abs(a[i]-b[i])<=StationTolerance);
        internal bool BetterRecess(int from)
        {
            var a=endRings.Where(r=>r.Face==from).ToArray();
            var b=endRings.Where(r=>r.Face==-from).ToArray();
            return a.Length>0 && b.Count(r=>r.Recess)>a.Count(r=>r.Recess) &&
                a.All(e=>b.Any(other=>SameStation(e.Circle,other.Circle,from) &&
                    (!e.Recess || other.Recess) && (other.Recess || Math.Abs(e.Circle[6]-other.Circle[6])<=StationTolerance)));
        }
        internal bool EndMismatch(int face)=>face!=0 && BetterRecess(face);
        internal bool RequiresReverse(int face)=>NeedsEnd(face) && !BetterRecess(face);

        internal int LeadEnd;
        internal int ShoulderHead = 0;
        internal int PinHead=>!IsPin?0:LeadEnd!=0?LeadEnd:ShoulderHead;
        internal int PinBase=>!IsPin ? 0 : Math.Abs(MountNormal)==Shaft ? MountNormal :
            Math.Abs(WorkUp)==Shaft ? -WorkUp : -PinHead;
        internal string SourcePath="",Configuration="";
        internal bool PinProfile=>IsPin && Math.Abs(Shaft)!=Axis;
        internal bool NamedLocator;
        internal string? PinReview(double[]? matrix)
        {
            if(!IsPin) return null;
            if(WorkUp!=0 && MountNormal!=0 && WorkUp!=-MountNormal)
                return "X10 工作朝向与安装面法向不一致，请核实实际装配姿态。";
            if(!PinProfile) return "X18 请在面积合格的纵向视图核对销的轴向结构。";
            if(WorkingDiameter<=0) return "X11 未确认销的工作段，不以薄挡边直径推断长径比。";
            if(WorkUp!=0 || MountNormal!=0) return null;
            if(PinHead==0) return "X15/X16 未区分定位端与安装端，请核对销的方向。";
            var vertical=Math.Abs(Up)==Shaft;
            if(ViewAxis(matrix,vertical?1:0)==PinHead) return null;
            return vertical?"X15 请将定位端朝上、安装柄朝下。":"X16 请将安装端朝左、定位端朝右。";
        }
        internal double WorkingDiameter;
        internal bool ExcludePin;
        internal void IdentifyPin(string name)
        {
            ExcludePin=new[]{"衬套","轴套","套筒","垫圈","法兰","传动轴","转轴","滚轮","联轴器","销套","销座","销孔","销钉座","销衬","销夹具","定位套","导向套","导套","滚轴","主轴"}.Any(s=>name.Contains(s));
            NamedLocator=new[]{"定位销","菱形销","导向销","导正销","导柱","圆柱销","圆锥销"}.Any(s=>name.Contains(s));
            Pin=!ExcludePin && (NamedLocator || name.EndsWith("销",StringComparison.Ordinal) ||
                new[]{"销轴","插销","支撑销","支承销","阶梯销","球头销","销钉","导入销","限位销","圆头销"}.Any(s=>name.Contains(s)));
        }
        internal bool IsPin=>SingleBody && !ExcludePin && Shaft!=0 && (Pin || LeadEnd!=0 && ShoulderHead!=0);
        internal double AxialLength=>Shaft==0?0:Length(Shaft);
        internal double Aspect=>Shaft==0 || !(WorkingDiameter>0) ? 0 : Length(Shaft)/WorkingDiameter;
        internal bool PreferUpright(double width,double height)
        {
            if(!PinProfile || !(WorkingDiameter>0)) return false;
            if(Aspect<=ShortPinRatio) return true;
            if(Aspect>LongPinRatio) return false;
            // X13 用实际轴段、端视外形、候选标准比例和两侧标注层数比较可用净距。
            var d=Length(Axis);
            var w=Length(6-Axis-Math.Abs(Shaft));
            var l=Length(Shaft);
            var levels=Math.Max(1,steps.Count(s=>Math.Abs(s.Normal)==Shaft));
            var radial=holes.Count(h=>Math.Abs(h.Face)!=Shaft);
            var ends=holes.Count(h=>Math.Abs(h.Face)==Shaft);
            var endSpace=2*FirstDimensionOffset+(ends>1?VisualRowStep:0);
            var longSpace=2*FirstDimensionOffset+Math.Min(levels+radial,6)*VisualRowStep;
            double Room(double x,double y)
            {
                var narrow=x<y;
                double mw=width-(narrow?longSpace:endSpace)-FirstDimensionOffset;
                double mh=height-(narrow?endSpace:longSpace)-FirstDimensionOffset;
                if(!(mw>0 && mh>0)) return double.NegativeInfinity;
                var a=x+(narrow?0:d);
                var b=y+(narrow?d:0);
                var limit=Math.Min(mw/a,mh/b);
                var chosen=PreferredScales.Select(s=>s.Numerator/s.Denominator).Where(s=>s<=limit && s>0)
                    .DefaultIfEmpty(0).Max();
                // 先保证可读比例，其次比较最窄一侧的归一化余量。
                return chosen>0?Math.Log(chosen)+Math.Min((mw-a*chosen)/mw,(mh-b*chosen)/mh)*.1:
                    Math.Log(Math.Max(limit,1e-10))-1;
            }
            return Room(w,l)>=Room(l,w);
        }
    }
}
