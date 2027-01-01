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
    // 回转件两张纵向投影可同形。用同一外壁端圆和归一化实线核对，不按图框相等推断。
    private bool MergeAxialPeers(ViewGeometry front,ViewGeometry side,ViewGeometry top,IView[] views,List<string> findings)
    {
        if(side==null || top==null || !views.Contains(side.View) || !views.Contains(top.View) ||
            FindMainCircle(front) is not Anchor hub || !CircleFillsBody(front,hub) || !ExteriorCylinderRim(hub)) return false;
        Anchor[] Rims(ViewGeometry g)=>g.Rims.Concat(g.EndArcs).Where(r=>SameAxis(hub.Axis,r.Axis) &&
            ExteriorCylinderRim(r)).Distinct().ToArray();
        bool SameRim(Anchor a,Anchor b)=>Rules.SameOpening(a.Axis,b.Axis) && EquivalentValue(a.Diameter,b.Diameter);
        var topRims=Rims(top);
        var sideRims=Rims(side);
        if(topRims.Length<2 || !topRims.All(a=>sideRims.Any(b=>SameRim(a,b))) ||
            !sideRims.All(a=>topRims.Any(b=>SameRim(a,b)))) return false;
        if(new[]{top,side}.Any(g=>g.HasUnverifiedCurves || g.CurvedEdges.Count!=0 || g.Circles.Count!=0 ||
            g.Arcs.Any(a=>!SameAxis(a.Rim.Axis,hub.Axis)) || !StandardSectionMother(g.View))) return false;
        bool TurnedSurface(IFace2 face)
        {
            if(IsPerpendicularPlane(face,hub.Axis)) return true;
            if(face.GetSurface() is not ISurface surface) return false;
            var direction=surface.IsCylinder()?surface.CylinderParams as double[]:
                surface.IsCone()?surface.ConeParams2 as double[]:surface.IsTorus()?surface.TorusParams as double[]:null;
            return direction?.Length>=7 && SameAxis(direction,hub.Axis);
        }
        if(top.Lines.Concat(side.Lines).Where(l=>l.Entity is IEdge)
            .SelectMany(l=>AdjacentFaces(l.Entity)).Distinct().Any(f=>!TurnedSurface(f))) return false;
        if(!AxialProjection(top.View,hub.Axis,out var along,out var center) ||
            !AxialProjection(side.View,hub.Axis,out var sideAlong,out var sideCenter) || along==sideAlong ||
            top.View.ModelToViewTransform?.ArrayData is not double[] matrix ||
            side.View.ModelToViewTransform?.ArrayData is not double[] sideMatrix) return false;
        var i=along?0:1;
        double[][] Normalize(ViewGeometry g,ProjectedEdge line,bool horizontal,double cross,double[] frame)
        {
            var j=horizontal?0:1;
            var origin=Rules.ProjectPoint(hub.Axis,frame);
            var sign=Math.Sign(frame[j]*hub.Axis[3]+frame[3+j]*hub.Axis[4]+frame[6+j]*hub.Axis[5]);
            double[] Map(double[] p)=>new[]{sign*(p[j]-origin[j])/g.Scale,Math.Abs(p[1-j]-cross)/g.Scale};
            return new[]{Map(line.Start),Map(line.End)};
        }
        var one=top.Lines.Select(l=>Normalize(top,l,along,center,matrix)).ToArray();
        var two=side.Lines.Select(l=>Normalize(side,l,sideAlong,sideCenter,sideMatrix)).ToArray();
        bool In(double[][] line,double[][][] set)=>set.Any(other=>Rules.SameSegment(line[0],line[1],
            other[0],other[1],Rules.StationTolerance));
        if(!one.All(l=>In(l,two)) || !two.All(l=>In(l,one))) return false;
        var source=top.View;
        var name=source.GetName2();
        if(source.GetSectionLineCount2(out _)!=0 || views.Any(v=>v.GetBaseView() is IView parent && parent==source))
            return false;
        var dims=new List<IDisplayDimension>();
        for(var a=source.GetFirstAnnotation3();a!=null;a=a.GetNext3())
        {
            if(a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                a.GetType()==(int)swAnnotationType_e.swCenterLine || a.GetSpecificAnnotation() is ICenterMark) continue;
            if(a.GetSpecificAnnotation() is not IDisplayDimension d || !PlainLinearCandidate(d)) return false;
            dims.Add(d);
        }
        var spans=ReadLinearSpans(source,dims.ToArray()).Where(s=>s.Horizontal==along).ToArray();
        if(spans.Length!=dims.Count) return false;
        var firstAngle=((IDrawingDoc)document).GetCurrentSheet() is ISheet sheet &&
            sheet.GetProperties2() is double[] {Length:>=5} properties && properties[4]!=0;
        var cuts=views.Where(v=>v.GetSection() is IDrSection line && !line.GetPartialSection() &&
            line.GetView() is IView mother && StandardSectionMother(mother) &&
            v.ReferencedConfiguration==source.ReferencedConfiguration && Equals(v.ReferencedDocument,source.ReferencedDocument) &&
            CutPasses(mother,line,hub.Axis) && OnSectionRay(mother,v,SectionRay(mother,v,firstAngle)))
            .Select(v=>layoutGeometry.TryGetValue(v,out var known)?known:ReadGeometry(v,true,partCoordinates:true));
        var targets=cuts.Append(side).ToArray();
        var copies=new List<IDisplayDimension>();
        var moved=new Dictionary<string,(string View,string Dimension,double Length)>();
        var removed=false;
        try
        {
            foreach(var span in spans)
            {
                stop.ThrowIfCancellationRequested();
                var refs=audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
                if(refs?.Length!=2) return false;
                Anchor From(double at)=>topRims.FirstOrDefault(r=>Rules.DatumStation(Coordinate(r,along),at,top.Scale) &&
                    refs.Any(e=>Equals(e,r.Entity) || e is IVertex point &&
                        MatchesRimPoint(point.GetPoint() as double[],r.Axis,r.Diameter/2)));
                var low=From(span.Start);
                var high=From(span.End);
                if(low.Entity==null || high.Entity==null || Equals(low.Entity,high.Entity)) return false;
                foreach(var target in targets)
                {
                    if(!AxialProjection(target.View,hub.Axis,out var h,out var mid)) continue;
                    (object Entity,double At) Find(Anchor r)
                    {
                        if(target==side)
                        {
                            var end=sideRims.FirstOrDefault(other=>SameRim(r,other));
                            return end.Entity==null?default:(end.Entity,Coordinate(end,h));
                        }
                        return SleeveStation(target,r,h,mid,false) is BoreStation point?(point.Low,point.At):default;
                    }
                    var a=Find(low);
                    var b=Find(high);
                    if(a.Entity==null || b.Entity==null) continue;
                    var length=Math.Abs(b.At-a.At)/target.Scale;
                    if(!EquivalentValue(length,span.Length/top.Scale)) continue;
                    bool Match(LinearSpan s)=>s.Horizontal==h && Rules.MeasuredExtremes(s.Start,s.End,
                        Math.Min(a.At,b.At),Math.Max(a.At,b.At),target.Scale) &&
                        (audit?.Attached(s.Annotation)??s.Annotation.GetAttachedEntities3() as object[]) is {Length:2} rr &&
                        rr.Contains(a.Entity) && rr.Contains(b.Entity);
                    var accepted=ReadLinearSpans(target.View).FirstOrDefault(Match)?.Dimension;
                    if(accepted==null && audit==null)
                        AddLinear(target,a.Entity,b.Entity,length,h,Offset*(copies.Count+1),true,
                            midpoint:(a.At+b.At)/2,verify:d=>ReadLinearSpans(target.View,new[]{d}).Any(Match),
                            accepted:d=>{accepted=d;copies.Add(d);});
                    if(accepted==null) continue;
                    var selection=audit?.SelectionName(span.Dimension)??span.Dimension.GetNameForSelection();
                    moved[selection]=(target.View.GetName2(),audit?.SelectionName(accepted)??accepted.GetNameForSelection(),length);
                    break;
                }
            }
            if(moved.Count!=spans.Length || retainedSpans.Any(s=>s.View==name && !moved.ContainsKey(s.Dimension))) return false;
            if(audit!=null)
            {
                findings.Add(name+" · 与左视图轴向轮廓等效，有效尺寸已在其他投影核实。");
                return true;
            }
            document.ClearSelection2(true);
            removed=document.Extension.SelectByID2(name,"DRAWINGVIEW",0,0,0,false,0,null,0) &&
                document.Extension.DeleteSelection2(0);
            if(!removed) return false;
            for(var n=0;n<retainedSpans.Count;n++)
                if(retainedSpans[n].View==name) retainedSpans[n]=moved[retainedSpans[n].Dimension];
            layoutGeometry.Remove(source);
            if(layoutTop==top) layoutTop=null;
            PluginDiagnosticLog.Record("工程图视图精简",name+" · 同轴轮廓等效 · 已核对 "+moved.Count+" 项尺寸");
            return true;
        }
        finally
        {
            if(audit==null)
            {
                if(!removed) foreach(var copy in copies) HideDimension(copy);
                document.ClearSelection2(true);
            }
        }
    }

    private static bool EquivalentProfiles(ViewGeometry front,ViewGeometry side,ViewGeometry end)
    {
        if(front==null || side==null || end==null || !(front.Scale>0) || Math.Abs(front.Scale-side.Scale)>1e-9) return false;
        var axis=end.Circles.OrderByDescending(c=>c.Diameter).FirstOrDefault(c=>CircleFillsBody(end,c) && ExteriorCylinderRim(c));
        if(axis.Entity==null ||
            !AxialProjection(front.View,axis.Axis,out var first,out _) ||
            !AxialProjection(side.View,axis.Axis,out var second,out _) || first!=second ||
            front.View.ReferencedConfiguration!=side.View.ReferencedConfiguration ||
            front.View.ReferencedConfiguration!=end.View.ReferencedConfiguration ||
            front.View.ReferencedDocument is not IModelDoc2 model || !Equals(model,side.View.ReferencedDocument) ||
            !Equals(model,end.View.ReferencedDocument) || !Equals(side.View.GetBaseView(),front.View) ||
            new[]{front,side,end}.Any(g=>g.View.IsBroken() || g.View.IsCropped() ||
              g.View.GetBreakOutSectionCount()!=0 || g.View.GetSection()!=null || g.View.GetDetail()!=null)) return false;
        var a=front.Bounds.Inset(front.Border);
        var b=side.Bounds.Inset(side.Border);
        if(!a.Valid || !b.Valid || Math.Abs(a.Width-b.Width)>Rules.StationTolerance*front.Scale ||
            Math.Abs(a.Height-b.Height)>Rules.StationTolerance*front.Scale ||
            !RevolvedOnly(front.View,axis.Axis,allowFillets:true)) return false;
        var m=front.View.ModelToViewTransform?.ArrayData as double[];
        var n=side.View.ModelToViewTransform?.ArrayData as double[];
        int i=first?0:1;
        return m?.Length>=9 && n?.Length>=9 && m[i]*n[i]+m[i+3]*n[i+3]+m[i+6]*n[i+6]>.999999;
    }

    // 先核对实心回转体的真实外径及轴向全长。无尺寸本身不足以省略端视。
    private bool PlainAxialEnd(ViewGeometry front,ViewGeometry end,IView[] views)
    {
        if(end==null || end.HasUnverifiedCurves || end.Lines.Count!=0 || end.Arcs.Count!=0 ||
            end.View.GetBaseView() is not IView parent || parent!=front.View ||
            FindMainCircle(end) is not Anchor rim || !ExteriorCylinderRim(rim) ||
            !AxialProjection(front.View,rim.Axis,out var along,out _) ||
            end.Circles.Any(c=>!SameAxis(c.Axis,rim.Axis)) ||
            retainedSpans.Any(e=>e.View==end.View.GetName2()) ||
            views.Any(v=>v.GetBaseView() is IView p && p==end.View) ||
            end.View.ReferencedDocument is not IPartDoc part || part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] {Length:1} bodies ||
            ((IBody2)bodies[0]).GetFaces() is not object[] faces ||
            faces.OfType<IFace2>().Any(f=>f.FaceInSurfaceSense() && f.GetSurface() is ISurface s && (s.IsCylinder() || s.IsCone()))) return false;
        for(var n=end.View.GetFirstAnnotation3();n!=null;n=n.GetNext3())
            if(n.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                n.GetType()!=(int)swAnnotationType_e.swCenterLine && n.GetSpecificAnnotation() is not ICenterMark) return false;
        var ds=audit?.Dimensions(front.View)??Dimensions(front.View).ToArray();
        var cylinders=faces.OfType<IFace2>().Where(f=>!f.FaceInSurfaceSense() && f.GetSurface() is ISurface s &&
            s.IsCylinder() && s.CylinderParams is double[] c && SameAxis(c,rim.Axis)).ToArray();
        return front.View.ModelToViewTransform?.ArrayData is double[] matrix &&
            SolidExtent(front.View,matrix,along?0:1,out var low,out var high) &&
            ReadLinearSpans(front.View,ds).Any(s=>BoundShaftTotal(s,along,matrix,low,high)) &&
            HasCoveredCylinderDiameter(front,ds,cylinders);
    }

    private bool HasCoveredCylinderDiameter(ViewGeometry g,IDisplayDimension[] dimensions,IFace2[] cylinders)
    {
        if(cylinders.Length==0) return false;
        var required=cylinders.Select(f=>(Face:f,Axis:(f.GetSurface() as ISurface)?.CylinderParams as double[])).ToArray();
        if(required.Any(r=>r.Axis?.Length<7 || r.Axis==null)) return false;
        var covered=new HashSet<IFace2>();
        foreach(var d in dimensions)
        {
            if(((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swDiameterDimension &&
                 !Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix))) || !d.ShowDimensionValue ||
                (audit?.Overridden(d)??d.GetOverride()) || (audit?.Callout(d)??d.IsHoleCallout()) || IsThreadOrPitch(d) ||
                (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation a ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (audit?.Dangling(a)??a.IsDangling()) ||
                (audit?.Attached(a)??a.GetAttachedEntities3() as object[]) is not object[] refs) continue;
            var value=audit?.Value(d)??ReadValue(d);
            var referenced=new HashSet<IFace2>(refs.OfType<IFace2>().Concat(refs.SelectMany(AdjacentFaces))
                .Concat(refs.OfType<ISilhouetteEdge>().Select(e=>e.GetFace()).OfType<IFace2>()));
            foreach(var cylinder in required.Where(c=>EquivalentValue(value,2*c.Axis[6]) && referenced.Contains(c.Face)))
                covered.Add(cylinder.Face);
        }
        return required.GroupBy(c=>Millimetres(2*c.Axis[6])).All(group=>group.Any(c=>covered.Contains(c.Face)));
    }

    private readonly List<(string View,string Parameter,int Kind,string Text,string Selection)> mergedProfiles=new();

    private bool RedundantFlattedEnd(ViewGeometry front,ViewGeometry side,ViewGeometry end,IView[] views)
    {
        if(front==null || side==null || end==null ||
            !Equals(end.View.GetBaseView(),front.View) || views.Any(v=>Equals(v.GetBaseView(),end.View)) ||
            end.View.IsBroken() || end.View.IsCropped() || end.View.GetBreakOutSectionCount()!=0 ||
            end.View.GetSectionLineCount2(out _)!=0 || end.View.GetSection()!=null || end.View.GetDetail()!=null ||
            end.View.ModelToViewTransform?.ArrayData is not double[] m) return false;
        var widths=sizedFlatProfiles.Where(p=>Equals(p.View,side.View) &&
            Rules.TrueShape(FacetComponent(new[]{p.Axis[3],p.Axis[4],p.Axis[5]},m,2))).ToArray();
        if(widths.Length==0) return false;
        for(var note=end.View.GetFirstAnnotation3();note!=null;note=note.GetNext3())
            if(note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                note.GetType()!=(int)swAnnotationType_e.swCenterLine && note.GetSpecificAnnotation() is not ICenterMark) return false;
        var axis=widths[0].Axis;
        var body=widths[0].First.GetBody();
        var flats=new HashSet<IFace2>(widths.Where(p=>SameAxis(p.Axis,axis) && Equals(p.First.GetBody(),body))
            .SelectMany(p=>new[]{p.First,p.Last}));
        bool Known(IFace2 face)
        {
            if(!Equals(face.GetBody(),body)) return false;
            if(flats.Contains(face) || IsPerpendicularPlane(face,axis)) return true;
            if(face.FaceInSurfaceSense() || face.GetSurface() is not ISurface surface) return false;
            var direction=surface.IsCylinder()?surface.CylinderParams as double[]:surface.IsCone()?surface.ConeParams2 as double[]:null;
            return direction?.Length>=6 && SameAxis(direction,axis);
        }
        var edges=end.Lines.Select(e=>e.Entity).Concat(end.CurvedEdges)
            .Concat(end.Circles.Concat(end.Rims).Concat(end.EndArcs).Select(r=>r.Entity))
            .Concat(end.Arcs.Select(a=>a.Edge)).OfType<IEdge>().Distinct().ToArray();
        var walls=edges.Select(e=>AdjacentFaces(e).Distinct().ToArray()).ToArray();
        var visible=new HashSet<IFace2>(walls.SelectMany(f=>f));
        if(edges.Length==0 || !widths.Any(p=>visible.Contains(p.First) && visible.Contains(p.Last)) ||
            walls.Any(f=>f.Length==0) || visible.Any(face=>!Known(face))) return false;

        if(front.View.ModelToViewTransform?.ArrayData is not double[] main ||
            !AxialProjection(front.View,axis,out var along,out _) ||
            !SolidExtent(front.View,main,along?0:1,out var low,out var high)) return false;
        var dimensions=audit?.Dimensions(front.View)??Dimensions(front.View).ToArray();
        var cylinders=visible.Where(f=>!f.FaceInSurfaceSense() && f.GetSurface() is ISurface s && s.IsCylinder()).ToArray();
        return ReadLinearSpans(front.View,dimensions).Any(s=>BoundShaftTotal(s,along,main,low,high)) &&
            HasCoveredCylinderDiameter(front,dimensions,cylinders);
    }

    // 仅在同一倒角已合注或实体控制路径已闭合时调用。其余迁移项仍须保存前、复开后逐项核实。
    private void HideRedundantDimension(IDisplayDimension dimension)
    {
        if(mergedProfiles.Count==0) { HideDimension(dimension); return; }
        var selection=dimension.GetNameForSelection();
        HideDimension(dimension);
        if(!string.IsNullOrEmpty(selection) && dimension.GetAnnotation() is IAnnotation a &&
            a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            mergedProfiles.RemoveAll(item=>item.Selection==selection);
    }

    private bool MergeEquivalentSide(ViewGeometry front,ViewGeometry side,ViewGeometry end,IView[] views,List<string> findings,bool prepare=false)
    {
        if(!EquivalentProfiles(front,side,end)) return false;
        var source=side.View;
        var target=front.View;
        var name=source.GetName2();
        var main=target.GetName2();
        if(views.Any(v=>v.GetBaseView() is IView parent && parent.GetName2()==name)) return !prepare;
        for(var note=source.GetFirstAnnotation3();note!=null;note=note.GetNext3())
            if(note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                note.GetType()!=(int)swAnnotationType_e.swDisplayDimension && note.GetType()!=(int)swAnnotationType_e.swCenterLine) return !prepare;
        if(audit!=null)
        {
            findings.Add(name+" · DC09 与主视图轴向表达等效，可核对尺寸关联后精简。");
            if(PlainAxialEnd(front,end,views)) findings.Add(end.View.GetName2()+" · DC09 无独立端部信息，主视图已有全长和外径，可核对后省略端视。");
            return !prepare;
        }
        var originals=new List<IDisplayDimension>();
        var copies=new List<IDisplayDimension>();
        var transferred=new Dictionary<string,string>();
        var proof=new List<(string,string,int,string,string)>();
        var removed=false;
        try
        {
            foreach(var d in Dimensions(source).ToArray())
            {
                stop.ThrowIfCancellationRequested();
                if(d.GetAnnotation() is not IAnnotation note) return !prepare;
                if(note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                if(DrawingInspection.Protected(d) || note.IsDangling() || d.IsHoleCallout() || d.IsLinked || d.GetOverride() || IsOrdinate(d) ||
                    !d.ShowDimensionValue || note.GetPosition() is not double[] pos || pos.Length<2 ||
                    Rules.ReadbackKey(d.GetNameForSelection(),name,out var model)==null || !model ||
                    DimensionParameter(d) is not IDimension original || string.IsNullOrWhiteSpace(original.FullName)) return !prepare;
                var key=original.FullName;
                var value=ReadValue(d);
                var text=DisplayText(d);
                if(string.IsNullOrEmpty(text)) return !prepare;
                bool Match(IDisplayDimension item)=>item.GetAnnotation() is IAnnotation a &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    DimensionParameter(item)?.FullName==key;
                var copy=Dimensions(target).FirstOrDefault(Match);
                if(copy==null)
                {
                    var x=pos[0]+front.Bounds.X-side.Bounds.X;
                    var y=pos[1]+front.Bounds.Y-side.Bounds.Y;
                    if(!CanPlace(x,y)) return !prepare;
                    document.ClearSelection2(true);
                    if(!note.Select3(false,null)) return !prepare;
                    DrawingSheetLayout.PlaceNativeAnnotation(document,
                        ()=>((IDrawingDoc)document).DragModelDimension(main,1,x,y,0));
                    copy=Dimensions(target).FirstOrDefault(Match);
                    if(copy==null) return !prepare;
                    copies.Add(copy);
                }
                if(copy.Type2!=d.Type2 || copy.GetOverride() || !copy.ShowDimensionValue ||
                    !EquivalentValue(ReadValue(copy),value) || DisplayText(copy)!=text ||
                    copy.GetAnnotation() is not IAnnotation attached || attached.IsDangling() ||
                    attached.GetAttachedEntities3() is not object[] refs ||
                    !refs.Any(e=>e is IEdge or IVertex or ISilhouetteEdge or IFace2)) return !prepare;
                if(DrawingDimensionLabel.Read(target,copy,attached) is not DrawingDimensionLabel label ||
                    !label.Bounds.Valid || !page.Contains(label.Bounds,0) ||
                    title.Valid && title.Intersects(label.Bounds,0)) return !prepare;
                originals.Add(d);
                var selection=copy.GetNameForSelection();
                proof.Add((main,key,copy.Type2,text,selection));
                transferred[d.GetNameForSelection()]=selection;
            }
            if(retainedSpans.Any(e=>e.View==name && !transferred.ContainsKey(e.Dimension))) return !prepare;
            // 补尺寸前集中模型参数，避免两个等效投影互换台肩并各自产生从动尺寸。
            // 本阶段不删图，最终仍由同一流程检查依赖和真实覆盖。
            if(prepare)
            {
                if(originals.Count==0) return true;
                var states=originals.Select(d=>(IAnnotation)d.GetAnnotation())
                    .Select(a=>(Note:a,Visibility:a.Visible)).ToArray();
                try
                {
                    foreach(var original in originals) HideDimension(original);
                    if(states.Any(s=>s.Note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)) return false;
                    front.RefreshImported();
                    side.RefreshImported();
                    if(side.OriginalDimensions.Length!=0) return false;
                    mergedProfiles.AddRange(proof);
                    removed=true;
                    return true;
                }
                finally
                {
                    if(!removed)
                        foreach(var state in states) state.Note.Visible=state.Visibility;
                }
            }
            var omitEnd=PlainAxialEnd(front,end,views);
            var endName=end.View.GetName2();
            document.ClearSelection2(true);
            if(!document.Extension.SelectByID2(name,"DRAWINGVIEW",0,0,0,false,0,null,0) ||
                !document.Extension.DeleteSelection2(0)) return true;
            removed=true;
            for(int k=0;k<retainedSpans.Count;k++)
                if(retainedSpans[k].View==name)
                    retainedSpans[k]=(main,transferred[retainedSpans[k].Dimension],retainedSpans[k].Length);
            mergedProfiles.AddRange(proof);
            layoutGeometry.Remove(source);
            if(layoutSide==side) layoutSide=null;
            if(layoutTop==side) layoutTop=null;
            PluginDiagnosticLog.Record("工程图视图精简",name+" · DC09 已核对主视图同源尺寸 "+proof.Count+" 项。");
            if(omitEnd)
            {
                document.ClearSelection2(true);
                if(document.Extension.SelectByID2(endName,"DRAWINGVIEW",0,0,0,false,0,null,0) &&
                    document.Extension.DeleteSelection2(0))
                {
                    layoutGeometry.Remove(end.View);
                    if(layoutSide==end) layoutSide=null;
                    if(layoutTop==end) layoutTop=null;
                }
                else findings.Add(endName+" · DC09 端视图未能安全省略，保留原投影。");
            }
            return true;
        }
        finally
        {
            document.ClearSelection2(true);
            if(!removed)
            {
                foreach(var copy in copies) HideDimension(copy);
                if(prepare && originals.Count>0)
                {
                    front.RefreshImported();
                    side.RefreshImported();
                }
                if(!prepare) findings.Add(name+" · DC09 未能验证所有尺寸的迁移，保留原视图。");
            }
        }
    }

    internal void VerifyMergedProfiles(DrawingReadback snapshot)
    {
        foreach(var item in mergedProfiles)
        {
            var main=snapshot.Views.FirstOrDefault(v=>v.GetName2()==item.View);
            if(main==null || !snapshot.Dimensions(main).Any(d=>d.Type2==item.Kind && !snapshot.Overridden(d) &&
                snapshot.Annotation(d) is IAnnotation a && !snapshot.Dangling(a) &&
                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                snapshot.ModelParameterName(d)==item.Parameter && DisplayText(d)==item.Text &&
                snapshot.Attached(a).Any(e=>e is IEdge or IVertex or IFace2 or ISilhouetteEdge)))
                throw new DrawingToolException("DC09 主视图未能保留原模型尺寸或公差，未提交本件。");
        }
    }
}
