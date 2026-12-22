#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal const double MinimumPinLandFraction=.12;
    internal const double LongWorkpieceRatio=4;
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
            if(OrdinaryShaft && WorkUp==0 && MountNormal==0)
            {
                if(Axis==Shaft) return "X18 请核对轴向结构能否在面积合格的纵向主视图中表达。";
                if(Aspect<=0) return "X11 未确认主体工作直径，请核对轴的长径比和主视方向。";
                if(Math.Abs(ViewAxis(matrix,PreferUpright?1:0))!=Shaft)
                    return PreferUpright ? "X14 短轴优先竖直布置，请核对主视图的轴向与工作姿态。" :
                        "X14 长轴优先水平布置，请核对主视图的轴向与工作姿态。";
            }
            if(!IsPin) return null;
            if(WorkUp!=0 && MountNormal!=0 && WorkUp!=-MountNormal)
                return "X10 工作朝向与安装面法向不一致，请核实实际装配姿态。";
            if(!PinProfile) return "X18 请在面积合格的纵向视图核对销的轴向结构。";
            if(WorkingDiameter<=0) return "X11 未确认销的工作段，不以薄挡边直径推断长径比。";
            if(WorkUp!=0 || MountNormal!=0) return null;
            if(PinHead==0) return "X15/X16 未区分定位端与安装端，请核对销的方向。";
            if(Math.Abs(ViewAxis(matrix,1))!=Shaft) return "X16 销类优先竖直布置，在俯视图表达端部结构。";
            return ViewAxis(matrix,1)==PinHead ? null : "X15 请将定位端朝上、安装柄朝下。";
        }
        internal double WorkingDiameter;
        internal bool ExcludePin;
        internal bool NamedShaft;
        internal void IdentifyPin(string name)
        {
            ExcludePin=new[]{"衬套","轴套","套筒","垫圈","法兰","滚轮","联轴器","销套","销座","销孔","销钉座","销衬","销夹具","定位套","导向套","导套"}.Any(s=>name.Contains(s));
            NamedLocator=new[]{"定位销","菱形销","导向销","导正销","导柱","圆柱销","圆锥销"}.Any(s=>name.Contains(s));
            NamedShaft=!ExcludePin && !NamedLocator && new[]{"长轴","短轴","阶梯轴","台阶轴","传动轴","转轴","滚轴","主轴"}.Any(s=>name.Contains(s));
            ExcludePin|=NamedShaft;
            Pin=!ExcludePin && (NamedLocator || name.EndsWith("销",StringComparison.Ordinal) ||
                new[]{"销轴","插销","支撑销","支承销","阶梯销","球头销","销钉","导入销","限位销","圆头销"}.Any(s=>name.Contains(s)));
        }
        // 长轴也可能有导入锥和台肩。仅靠这两处轮廓不能把长轴改判为销。
        internal bool LongShaft=>SingleBody && Shaft!=0 && !Pin && Aspect>LongWorkpieceRatio;
        internal const double ShortGuideAspect=2.5;
        internal bool IsPin=>SingleBody && !ExcludePin && Shaft!=0 && (Pin || !LongShaft && LeadEnd!=0 &&
            (ShoulderHead!=0 || Aspect>0 && Aspect<=ShortGuideAspect));
        internal double AxialLength=>Shaft==0?0:Length(Shaft);
        internal double Aspect=>Shaft==0 || !(WorkingDiameter>0) ? 0 : Length(Shaft)/WorkingDiameter;
        // 短轴只共用排向，不能继承销的安装端基准及销专用尺寸。
        internal bool OrdinaryShaft=>SingleBody && Shaft!=0 && !IsPin && (!ExcludePin || NamedShaft) &&
            SpringAxis==0 && TransmissionAxis==0;
        internal bool ShortShaft=>OrdinaryShaft && Aspect>0 && !LongShaft;
        internal bool PreferUpright => PinProfile || ShortShaft && Shaft!=Axis;
    }
}
