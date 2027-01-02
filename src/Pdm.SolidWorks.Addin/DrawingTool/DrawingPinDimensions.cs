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
    internal Rules.MainOrientation PinPlan { get; set; }

    private bool PinAxis(double[] axis) => PinPlan?.PinProfile==true && axis?.Length>=6 &&
        Rules.TrueShape(axis[PinPlan.Shaft+2]);

    // 端面留有外圆弧和两个对尖。普通圆柱、两侧削平的直边、偏心孔都不按菱形销处理。
    private static Anchor? PinTip(ViewGeometry end,double x,double y,bool horizontal=false)
    {
        bool At(double[] p) => Math.Abs(p[0]-x)<=Rules.StationTolerance && Math.Abs(p[1]-y)<=Rules.StationTolerance;
        var visible=end.Vertices.Concat(end.OutlineVertices).FirstOrDefault(v=>
            Math.Abs(v.X-x)<=Rules.StationTolerance && Math.Abs(v.Y-y)<=Rules.StationTolerance);
        if(visible.Entity is IVertex) return visible;
        var rays=end.Lines.Where(e=>e.Dx>EntityTolerance && e.Dy>EntityTolerance &&
            (At(e.Start)||At(e.End))).ToArray();
        int i=horizontal?1:0;
        double mid=horizontal?y:x;
        if(!rays.Any(e=>Math.Min(e.Start[i],e.End[i])<mid-EntityTolerance) ||
           !rays.Any(e=>Math.Max(e.Start[i],e.End[i])>mid+EntityTolerance)) return null;
        foreach(var ray in rays)
            if(ray.Entity is IEdge edge && (At(ray.Start)?edge.GetStartVertex():edge.GetEndVertex()) is IVertex v)
                return new Anchor(v,x,y);
        return null;
    }

    // 单独的内圆或外接框中心不足以说明同轴。核实削边销两段外圆、模型轴和投影孔心。
    private static bool PinCenterHole(ViewGeometry end,Anchor hole)
    {
        if(hole.Axis==null || end.Arcs.Count<2 || !(end.Scale>0)) return false;
        var b=end.Bounds.Inset(end.Border);
        if(!b.Valid) return false;
        var horizontal=b.Height>b.Width;
        var diameter=(horizontal?b.Height:b.Width)/end.Scale;
        if(!Rules.OpposedTips(horizontal?b.Left:b.Bottom,horizontal?b.Right:b.Top,Coordinate(hole,horizontal),
            horizontal?b.Y:b.X,horizontal?b.Y:b.X,Coordinate(hole,!horizontal),diameter,end.Scale)) return false;
        var pair=end.Arcs.Where(a=>a.FaceOn && Rules.OverallCylinder(a.Center[horizontal?1:0],2*a.Radius,
            end.Scale,horizontal?b.Bottom:b.Left,horizontal?b.Top:b.Right) && SameCenter(a.Rim,hole) &&
            SameAxis(a.Rim.Axis,hole.Axis) && ExteriorCylinderRim(a.Rim)).Take(2).ToArray();
        if(pair.Length!=2 || ReferenceEquals(pair[0].Edge,pair[1].Edge)) return false;
        var (low,high)=EndTips(end,b,horizontal);
        return low is Anchor first && high is Anchor last &&
            Rules.OpposedTips(Coordinate(first,horizontal),Coordinate(last,horizontal),Coordinate(hole,horizontal),
                Coordinate(first,!horizontal),Coordinate(last,!horizontal),Coordinate(hole,!horizontal),diameter,end.Scale);
    }

    private sealed partial class ViewGeometry
    {
        internal (Anchor? Low,Anchor? High)? VerifiedTips,VerifiedSideTips;
    }

    private static (Anchor? Low,Anchor? High) EndTips(ViewGeometry end,DrawingBounds b,bool horizontal=false)
    {
        var cached=horizontal?end.VerifiedSideTips:end.VerifiedTips;
        if(cached.HasValue) return cached.Value;
        var low=horizontal?PinTip(end,b.Left,b.Y,true):PinTip(end,b.X,b.Bottom);
        var high=horizontal?PinTip(end,b.Right,b.Y,true):PinTip(end,b.X,b.Top);
        var i=horizontal?0:1;
        var min=horizontal?b.Left:b.Bottom;
        var max=horizontal?b.Right:b.Top;
        // 轴向棱边在端视图中投影为点，原生可见集合可能只返回相邻曲边。
        if((!low.HasValue || !high.HasValue) && end.View.ModelToViewTransform?.ArrayData is double[] matrix &&
            VerifiedPartExtremes(end,matrix,i,min,max) && end.View.ReferencedDocument is IPartDoc part &&
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is object[] solids && solids.Length==1 &&
            solids[0] is IBody2 body && body.GetVertexCount()<=EntityLimit && body.GetVertices() is object[] vertices)
        {
            foreach(var vertex in vertices.OfType<IVertex>())
            {
                if(vertex.GetPoint() is not double[] raw || Rules.ProjectPoint(raw,matrix) is not double[] q ||
                    Math.Abs(q[1-i]-(horizontal?b.Y:b.X))>Rules.StationTolerance) continue;
                if(Math.Abs(q[i]-min)<=Rules.StationTolerance) low??=new Anchor(vertex,q[0],q[1]);
                if(Math.Abs(q[i]-max)<=Rules.StationTolerance) high??=new Anchor(vertex,q[0],q[1]);
            }
        }
        if(horizontal) end.VerifiedSideTips=(low,high);
        else end.VerifiedTips=(low,high);
        return (low,high);
    }

    private void PinDimensions(ViewGeometry front,ViewGeometry end,ViewGeometry side,List<string> findings)
    {
        if(end.Scale<=0 || front.Scale<=0) return;
        var b=end.Bounds.Inset(end.Border);
        var f=front.Bounds.Inset(front.Border);
        bool horizontal=b.Height>b.Width;
        var size=(horizontal?b.Height:b.Width)/end.Scale;
        var min=horizontal?b.Left:b.Bottom;
        var max=horizontal?b.Right:b.Top;
        var mid=horizontal?b.X:b.Y;
        var cross=horizontal?b.Y:b.X;
        if(!Rules.OpposedTips(min,max,mid,cross,cross,cross,size,end.Scale)) return;
        var arcs=end.Arcs.Where(a=>a.FaceOn &&
            Rules.OverallCylinder(a.Center[horizontal?1:0],2*a.Radius,end.Scale,
                horizontal?b.Bottom:b.Left,horizontal?b.Top:b.Right) &&
            Math.Abs(a.Center[horizontal?0:1]-mid)<=Rules.StationTolerance && ExteriorCylinderRim(a.Rim)).ToArray();
        if(arcs.Length<2 || !arcs.Skip(1).Any(a=>!Equals(a.Edge,arcs[0].Edge) &&
            SameAxis(a.Rim.Axis,arcs[0].Rim.Axis))) return;
        var (low,high)=EndTips(end,b,horizontal);
        if(low is not Anchor first || high is not Anchor last ||
           !Rules.OpposedTips(Coordinate(first,horizontal),Coordinate(last,horizontal),mid,
                Coordinate(first,!horizontal),Coordinate(last,!horizontal),cross,size,end.Scale)) return;
        var axis=arcs[0].Rim.Axis;
        if(axis==null || !AxialProjection(front.View,axis,out var along,out var center) ||
            !Rules.OverallCylinder(center,size,front.Scale,along?f.Bottom:f.Left,along?f.Top:f.Right)) return;
        var spans=ReadLinearSpans(end.View);
        bool BoundToTips(IAnnotation note) => !note.IsDangling() &&
            note.GetAttachedEntities3() is object[] refs && refs.Contains(first.Entity) && refs.Contains(last.Entity);
        var tips=spans.Any(s=>s.Horizontal==horizontal && Rules.MeasuredExtremes(s.Start,s.End,min,max,end.Scale)
            && !s.Dimension.GetOverride() && BoundToTips(s.Annotation));
        var offsets=spans.Where(s=>s.Horizontal==horizontal && Rules.VirtualTipOffset(s.Start,s.End,min,max,mid,
            size,end.Scale,Rules.StationTolerance*end.Scale)).ToArray();
        // 横放销的侧向端视和竖放销的俯视用同一对尖准则，纵向外径仍由轴段规则核对。
        if(along || horizontal)
        {
            if(!tips && audit==null) tips=AddLinear(end,first.Entity,last.Entity,(max-min)/end.Scale,horizontal,
                -Offset,fromDatum:true,verify:d=>!d.GetOverride() && d.GetAnnotation() is IAnnotation n &&
                    BoundToTips(n) && EquivalentValue(ReadValue(d),(max-min)/end.Scale));
            audit?.Coverage.Set(end.View.GetName2()+" · X31 对尖宽度",tips?true:null);
            if(!tips) findings.Add(end.View.GetName2()+" · X31 请核对端面削边的两个真实尖点及其间距。");
            if(offsets.Length>0) findings.Add(end.View.GetName2()+" · "+Rules.DetachedWitness);
            return;
        }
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
                verify:d=>!d.GetOverride() && d.GetAnnotation() is IAnnotation a && BoundToTips(a) &&
                    Math.Abs(ReadValue(d)-b.Height/end.Scale)<=Rules.StationTolerance);
            PluginDiagnosticLog.Record("工程图对尖核对","端面宽度 "+tips);
            if(tips) foreach(var offset in offsets.Where(s=>CanReplacePlainDimension(s.Dimension))) HideDimension(offset.Dimension);
            if(tips && side!=null)
            {
                var s=side.Bounds.Inset(side.Border);
                if(Math.Abs(s.Width/side.Scale-b.Height/end.Scale)<=Rules.StationTolerance)
                    foreach(var old in ReadLinearSpans(side.View).Where(w=>w.Horizontal && Rules.MeasuredExtremes(w.Start,w.End,s.Left,s.Right,side.Scale)).Select(w=>w.Dimension).ToArray()
                        .Where(CanReplacePlainDimension)) HideDimension(old);
            }
            var oldRim=end.Imported.Where(i=>i.Type==swDimensionType_e.swDiameterDimension &&
                Math.Abs(i.Value-size)<=Rules.StationTolerance && RefersToHole(i.Dimension,arcs.Select(a=>a.Rim).ToArray())).ToArray();
            if(PinPlan?.PinProfile!=true && oldRim.All(i=>PlainDiameter(i.Dimension)))
            {
                if(!onFront && oldRim.Length==1)
                    onFront=CopyPinDiameter(front,end,oldRim[0].Dimension,size,f);
                if(!onFront) onFront=AddPinDiameter(front,axis,size,f);
                if(onFront) foreach(var old in oldRim) HideDimension(old.Dimension);
            }
            PluginDiagnosticLog.Record("工程图菱形销",front.View.GetName2()+" · 主体外径 "+
                (PinPlan?.PinProfile==true?"由 X25 核对":onFront.ToString())+
                " · 对尖 "+tips+" · 虚极值偏移 "+offsets.Length);
        }
        else if(offsets.Length>0) findings.Add(end.View.GetName2()+" · "+Rules.DetachedWitness);
        if(!tips) findings.Add(end.View.GetName2()+" · 请直接选取两个实体尖角标注对尖宽度。");
        if(!onFront && PinPlan?.PinProfile!=true)
            findings.Add(front.View.GetName2()+" · 请核对主体外径，优先在主视图两侧圆柱轮廓间标注。");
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
            DrawingSheetLayout.PlaceNativeAnnotation(document,
                ()=>((IDrawingDoc)document).DragModelDimension(name,copy,body.X,y,0));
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
        var rims=front.Rims.Where(r=>SameAxis(axis,r.Axis) && EquivalentValue(r.Diameter,size) &&
            ExteriorCylinderRim(r) && CylinderRim(r)).ToArray();
        var faces=new Dictionary<IFace2,bool>();
        bool HasProfile(IFace2 face)
        {
            if(!faces.TryGetValue(face,out var ready))
                faces[face]=ready=face.GetSurface() is ISurface cylinder &&
                    cylinder.IsCylinder() && HasCylinderProfile(front,rims,face,false,body.X,size,out _,out _);
            return ready;
        }
        foreach(var rim in rims)
        {
            if(!AdjacentFaces(rim.Entity).Any(HasProfile)) continue;
            if(TryCreate(front,rim.Entity,null,size,swDimensionType_e.swDiameterDimension,
                ()=>document.AddDiameterDimension2(body.X,y,0) as IDisplayDimension,
                prepare:d=>d.DisplayAsLinear=true,
                verify:d=>d.DisplayAsLinear && !d.GetOverride() && d.ShowDimensionValue &&
                    EquivalentValue(ReadValue(d),size) && RefersToHole(d,new[]{rim}))) return true;
        }
        return false;
    }
}
