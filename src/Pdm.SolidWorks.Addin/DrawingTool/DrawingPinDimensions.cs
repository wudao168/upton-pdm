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
    // 端面留有外圆弧和两个对尖。普通圆柱、两侧削平的直边、偏心孔都不按菱形销处理。
    private static Anchor? PinTip(ViewGeometry end,double x,double y)
    {
        bool At(double[] p) => Math.Abs(p[0]-x)<=Rules.StationTolerance && Math.Abs(p[1]-y)<=Rules.StationTolerance;
        var visible=end.Vertices.Concat(end.OutlineVertices).FirstOrDefault(v=>
            Math.Abs(v.X-x)<=Rules.StationTolerance && Math.Abs(v.Y-y)<=Rules.StationTolerance);
        if(visible.Entity is IVertex) return visible;
        var rays=end.Lines.Where(e=>e.Dx>EntityTolerance && e.Dy>EntityTolerance &&
            (At(e.Start)||At(e.End))).ToArray();
        if(!rays.Any(e=>Math.Min(e.Start[0],e.End[0])<x-EntityTolerance) ||
           !rays.Any(e=>Math.Max(e.Start[0],e.End[0])>x+EntityTolerance)) return null;
        foreach(var ray in rays)
            if(ray.Entity is IEdge edge && (At(ray.Start)?edge.GetStartVertex():edge.GetEndVertex()) is IVertex v)
                return new Anchor(v,x,y);
        return null;
    }

    private void PinDimensions(ViewGeometry front,ViewGeometry end,ViewGeometry side,List<string> findings)
    {
        if(end.Scale<=0 || front.Scale<=0) return;
        var b=end.Bounds.Inset(end.Border);
        var f=front.Bounds.Inset(front.Border);
        var size=b.Width/end.Scale;
        if(!Rules.OpposedTips(b.Bottom,b.Top,b.Y,b.X,b.X,b.X,size,end.Scale) ||
            Math.Abs(f.Width/front.Scale-size)>Rules.StationTolerance) return;
        var arcs=end.Arcs.Where(a=>a.FaceOn && Rules.OverallCylinder(a.Center[0],2*a.Radius,end.Scale,b.Left,b.Right)
            && Math.Abs(a.Center[1]-b.Y)<=Rules.StationTolerance).ToArray();
        if(arcs.Length<2) return;
        var low=PinTip(end,b.X,b.Bottom);
        var high=PinTip(end,b.X,b.Top);
        // 轴向棱边在端视图中投影为点，原生可见集合可能只返回相邻曲边。
        if((!low.HasValue || !high.HasValue) && end.View.ModelToViewTransform?.ArrayData is double[] matrix &&
            VerifiedPartExtremes(end,matrix,1,b.Bottom,b.Top) && end.View.ReferencedDocument is IPartDoc part &&
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is object[] solids && solids.Length==1 &&
            solids[0] is IBody2 body && body.GetVertexCount()<=EntityLimit && body.GetVertices() is object[] vertices)
        {
            foreach(var vertex in vertices.OfType<IVertex>())
            {
                if(vertex.GetPoint() is not double[] raw || Rules.ProjectPoint(raw,matrix) is not double[] q ||
                    Math.Abs(q[0]-b.X)>Rules.StationTolerance) continue;
                if(Math.Abs(q[1]-b.Bottom)<=Rules.StationTolerance) low??=new Anchor(vertex,q[0],q[1]);
                if(Math.Abs(q[1]-b.Top)<=Rules.StationTolerance) high??=new Anchor(vertex,q[0],q[1]);
            }
        }
        if(audit==null) PluginDiagnosticLog.Record("工程图对尖核对","实体极点 "+low.HasValue+"/"+high.HasValue);
        if(low is not Anchor first || high is not Anchor last ||
            !Rules.OpposedTips(first.Y,last.Y,arcs[0].Center[1],first.X,last.X,arcs[0].Center[0],size,end.Scale)) return;
        var axis=(arcs[0].Edge.GetCurve() as ICurve)?.CircleParams as double[];
        if(axis==null || !AxialProjection(front.View,axis,out var along,out var center) || along ||
            !Rules.OverallCylinder(center,size,front.Scale,f.Left,f.Right)) return;

        var spans=ReadLinearSpans(end.View);
        var tips=spans.Any(s=>!s.Horizontal && Rules.MeasuredExtremes(s.Start,s.End,b.Bottom,b.Top,end.Scale)
            && !s.Dimension.GetOverride() && s.Annotation.GetAttachedEntityCount3()==2);
        var offsets=spans.Where(s=>!s.Horizontal && Rules.VirtualTipOffset(s.Start,s.End,b.Bottom,b.Top,b.Y,
            size,end.Scale,Rules.StationTolerance*end.Scale)).ToArray();
        bool MatchesRim(IDisplayDimension d)
        {
            if(d.GetOverride() || d.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || a.GetAttachedEntityCount3()==0) return false;
            if(audit==null) return EquivalentValue(ReadValue(d),size);
            return d.GetDisplayData() is IDisplayData data && data.GetArrowHeadCount()==2 &&
                Rules.FrontRimArrows(data.GetArrowHeadAtIndex2(0) as double[],data.GetArrowHeadAtIndex2(1) as double[],
                    f.Left,f.Right,front.Scale,size);
        }
        var onFront=ReadLinearSpans(front.View).Any(s=>s.Horizontal && !s.Dimension.GetOverride() &&
            Rules.MeasuredExtremes(s.Start,s.End,f.Left,f.Right,front.Scale) &&
            Rules.DiameterPrefix(s.Dimension.GetText(TextPrefix))) ||
            (AuditDimensions(front.View)??Dimensions(front.View)).Any(d=>d.Type2==(int)swDimensionType_e.swDiameterDimension &&
                MatchesRim(d));
        if(audit==null)
        {
            if(!tips) tips=AddLinear(end,first.Entity,last.Entity,b.Height/end.Scale,false,-Offset,fromDatum:true,
                verify:d=>!d.GetOverride() && d.GetAnnotation() is IAnnotation a && a.GetAttachedEntityCount3()==2 &&
                    Math.Abs(ReadValue(d)-b.Height/end.Scale)<=Rules.StationTolerance);
            PluginDiagnosticLog.Record("工程图对尖核对","端面宽度 "+tips);
            foreach(var offset in offsets.Where(s=>CanReplacePlainDimension(s.Dimension))) HideDimension(offset.Dimension);
            if(tips && side!=null)
            {
                var s=side.Bounds.Inset(side.Border);
                if(Math.Abs(s.Width/side.Scale-b.Height/end.Scale)<=Rules.StationTolerance)
                    foreach(var old in ReadLinearSpans(side.View).Where(w=>w.Horizontal && Rules.MeasuredExtremes(w.Start,w.End,s.Left,s.Right,side.Scale)).Select(w=>w.Dimension).ToArray()
                        .Where(CanReplacePlainDimension)) HideDimension(old);
            }
            var oldRim=end.Imported.Where(i=>i.Type==swDimensionType_e.swDiameterDimension &&
                Math.Abs(i.Value-size)<=Rules.StationTolerance).ToArray();
            if(oldRim.All(i=>PlainDiameter(i.Dimension)))
            {
                if(!onFront && oldRim.Length==1)
                    onFront=CopyPinDiameter(front,end,oldRim[0].Dimension,size,f);
                if(!onFront) onFront=AddPinDiameter(front,axis,size,f);
                if(onFront) foreach(var old in oldRim) HideDimension(old.Dimension);
            }
            PluginDiagnosticLog.Record("工程图菱形销",front.View.GetName2()+" · 主体外径 "+onFront+
                " · 对尖 "+tips+" · 虚极值偏移 "+offsets.Length);
        }
        else if(offsets.Length>0) findings.Add(end.View.GetName2()+" · "+Rules.DetachedWitness);
        if(!tips) findings.Add(end.View.GetName2()+" · 请直接选取两个实体尖角标注对尖宽度。");
        if(!onFront) findings.Add(front.View.GetName2()+" · 请核对主体外径，优先在主视图两侧圆柱轮廓间标注。");
    }

    private bool CopyPinDiameter(ViewGeometry front,ViewGeometry end,IDisplayDimension source,double size,DrawingBounds body)
    {
        var view=front.View;
        var y=front.Bounds.Top+Offset;
        if(!CanPlace(body.X,y) || source.GetOverride() || view.ReferencedConfiguration!=end.View.ReferencedConfiguration ||
            view.ReferencedDocument is not IPartDoc part || !ReferenceEquals(part,end.View.ReferencedDocument) ||
            source.GetAnnotation() is not IAnnotation annotation || annotation.IsDangling()) return false;
        var name=view.GetName2();
        var origin=source.GetNameForSelection();
        bool Same(IDisplayDimension d)=>Rules.SamePinDimension(origin,d.GetNameForSelection(),name);
        if(Dimensions(view).Any(Same)) return false;
        document.ClearSelection2(true);
        try
        {
            if(!annotation.Select3(false,null)) return false;
            const int copy=1;
            ((IDrawingDoc)document).DragModelDimension(name,copy,body.X,y,0);
            foreach(var d in Dimensions(view).Where(Same).ToArray())
            {
                var a=d.GetAnnotation() as IAnnotation;
                if(a!=null && !a.IsDangling() && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    !d.GetOverride() && Math.Abs(ReadValue(d)-size)<=Rules.StationTolerance &&
                    d.Type2==(int)swDimensionType_e.swDiameterDimension && a.GetAttachedEntityCount3()>0) return true;
                HideDimension(d);
            }
        }
        catch(COMException ex) { RecordNativeAnnotation("主视图外径",view,ex); }
        finally { document.ClearSelection2(true); }
        return false;
    }

    private bool AddPinDiameter(ViewGeometry front,double[] axis,double size,DrawingBounds body)
    {
        var v=front.View;
        var y=front.Bounds.Top+Offset;
        if(!CanPlace(body.X,y)) return false;
        var matrix=v.ModelToViewTransform?.ArrayData as double[];
        if(matrix==null) return false;
        var lines=new List<ProjectedEdge>();
        void AddOutline(ISilhouetteEdge edge)
        {
            if(!OutlineSegment(edge,out var p,out var q)) return;
            var a=Rules.ProjectPoint(p,matrix);
            var b=Rules.ProjectPoint(q,matrix);
            if(a==null || b==null || Math.Abs(a[0]-b[0])>Rules.StationTolerance ||
                Math.Min(Math.Abs(a[0]-body.Left),Math.Abs(a[0]-body.Right))>Rules.StationTolerance ||
                edge.GetFace()?.GetSurface() is not ISurface surface || !surface.IsCylinder() ||
                surface.CylinderParams is not double[] c || !SameAxis(axis,c) ||
                Math.Abs(2*c[6]-size)>Rules.StationTolerance) return;
            lines.Add(new ProjectedEdge(new OutlinePick{Edge=edge,X=a[0],Y=(a[1]+b[1])/2},a,b));
        }
        foreach(var part in (v.GetVisibleComponents() as object[] ?? Array.Empty<object>()).OfType<Component2>())
        {
            var edges=v.GetVisibleEntities2(part,(int)swViewEntityType_e.swViewEntityType_SilhouetteEdge) as object[];
            if(edges==null || edges.Length>EntityLimit) continue;
            foreach(var edge in edges.OfType<ISilhouetteEdge>()) AddOutline(edge);
        }
        // 正投影轮廓有时只枚举到一侧。在同一高度反查另一侧，并重新核实圆柱面和直径。
        if(lines.Count>0 && (lines.All(e=>e.Start[0]<body.X) || lines.All(e=>e.Start[0]>body.X)))
        {
            var pick=(OutlinePick)lines[0].Entity;
            document.ClearSelection2(true);
            try { AddOutline(PickSilhouette(v,2*body.X-pick.X,pick.Y)); }
            finally { document.ClearSelection2(true); }
        }
        PluginDiagnosticLog.Record("工程图对尖核对","主视轮廓 "+lines.Count+" 端圆弧 "+front.EndArcs.Count);
        foreach(var left in lines.Where(l=>l.Start[0]<body.X))
        foreach(var right in lines.Where(l=>l.Start[0]>body.X))
        {
            var overlap=Math.Min(Math.Max(left.Start[1],left.End[1]),Math.Max(right.Start[1],right.End[1]))-
                Math.Max(Math.Min(left.Start[1],left.End[1]),Math.Min(right.Start[1],right.End[1]));
            if(!Rules.CylinderSpan(left.Start[0],right.Start[0],body.X,size,front.Scale,overlap)) continue;
            if(TryCreate(front,left.Entity,right.Entity,size,swDimensionType_e.swHorLinearDimension,
                ()=>document.AddHorizontalDimension2(body.X,y,0) as IDisplayDimension,
                prepare:d=>d.SetText(TextPrefix,"<MOD-DIAM>"),
                verify:d=>!d.GetOverride() && Rules.DiameterPrefix(d.GetText(TextPrefix)) &&
                    Math.Abs(ReadValue(d)-size)<=Rules.StationTolerance &&
                    d.GetAnnotation() is IAnnotation a && a.GetAttachedEntityCount3()==2)) return true;
        }
        return false;
    }
}
