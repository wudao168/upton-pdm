using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // DC04 只接受两端与直线相切、外极点等于实体边界、两孔分别与端弧同心的轮廓。
    private sealed class LinkEnds
    {
        internal Anchor A,B;
        internal IEdge Left,Right;
        internal double Low,High;
        internal bool Horizontal;
    }

    private LinkEnds RoundLink(ViewGeometry g,bool horizontal)
    {
        if(g==null || !(g.Scale>0) || g.Arcs.Count<2 || g.Circles.Count<2 ||
            g.View.IsBroken() || g.View.IsCropped() || g.View.GetSection()!=null ||
            g.View.ReferencedDocument is not IPartDoc part ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] {Length:1}) return null;
        int i=horizontal?0:1;
        var arcs=g.Arcs.Where(a=>Rules.IsSemicircle(a.Sweep) && RoundedEnd(g,a)).ToArray();
        if(arcs.Length<2 || !SolidExtent(g.View,g.View.ModelToViewTransform?.ArrayData as double[],i,out var low,out var high)) return null;
        var tolerance=Rules.StationTolerance*g.Scale;
        bool Near(double x,double y)=>Math.Abs(x-y)<=tolerance;
        var holes=g.Circles.Where(g.InternalCircle).ToArray();
        Anchor Hole(double[] c)=>holes.Where(h=>Near(h.X,c[0]) && Near(h.Y,c[1])).OrderBy(h=>h.Diameter).FirstOrDefault();
        foreach(var a in arcs.Where(a=>Near(a.Midpoint[i],low)))
        foreach(var b in arcs.Where(b=>Near(b.Midpoint[i],high)))
        {
            if(!Near(a.Center[1-i],b.Center[1-i]) || !Near(a.Radius*g.Scale,b.Radius*g.Scale) ||
                !Near(a.Center[i]-a.Radius*g.Scale,low) || !Near(b.Center[i]+b.Radius*g.Scale,high) ||
                b.Center[i]-a.Center[i]<=tolerance) continue;
            var first=Hole(a.Center);
            var last=Hole(b.Center);
            if(first.Entity==null || last.Entity==null || holes.Any(h=>!SameAxis(h.Axis,first.Axis) && !SameAxis(h.Axis,last.Axis))) continue;
            return new LinkEnds{A=first,B=last,Left=a.Edge,Right=b.Edge,Horizontal=horizontal,Low=low,High=high};
        }
        return null;
    }

    private static void FurthestEnds(IDisplayDimension d)
    {
        var native=DimensionParameter(d);
        if(native==null) return;
        for(int i=1;i<=2;i++)
            if(native.GetArcEndCondition(i)>(int)swArcEndCondition_e.swArcEndConditionNone)
                native.SetArcEndCondition(i,(int)swArcEndCondition_e.swArcEndConditionMax);
    }

    private bool CompleteLink(ViewGeometry g,LinkEnds link)
    {
        var h=link.Horizontal;
        var spans=ReadLinearSpans(g.View);
        var u=Coordinate(link.A,h);
        var v=Coordinate(link.B,h);
        bool Both(IDisplayDimension d,object a,object b)=>!d.GetOverride() && d.ShowDimensionValue &&
            d.GetAnnotation() is IAnnotation n && !n.IsDangling() &&
            n.GetAttachedEntities3() is object[] refs && refs.Contains(a) && refs.Contains(b);
        var centers=spans.Any(s=>PairedSpan(g,s,h,link.A,link.B)) ||
            AddLinear(g,link.A.Entity,link.B.Entity,(v-u)/g.Scale,h,-pitch.First,true,midpoint:(u+v)/2,
                verify:d=>Both(d,link.A.Entity,link.B.Entity));
        if(centers)
        {
            g.Located.Add((h,StationKey(g,link.A,h)));
            g.Located.Add((h,StationKey(g,link.B,h)));
        }
        if(spans.Any(s=>s.Horizontal==h && !s.Dimension.GetOverride() && s.Dimension.ShowDimensionValue &&
            Rules.MeasuredExtremes(s.Start,s.End,link.Low,link.High,g.Scale))) return true;
        // DC04/D258 两端极限总宽是独立必标项，不因已有孔距和半径把它改为参考尺寸。
        return AddLinear(g,link.Left,link.Right,(link.High-link.Low)/g.Scale,h,pitch.First,
                midpoint:(link.Low+link.High)/2,prepare:FurthestEnds,
                    verify:d=>Both(d,link.Left,link.Right) && Enumerable.Range(1,2).All(i=>
                    DimensionParameter(d)?.GetArcEndCondition(i)==(int)swArcEndCondition_e.swArcEndConditionMax));
    }
}
