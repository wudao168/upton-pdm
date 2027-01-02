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
    internal void FinishFeatureDuplicates(IView[] views,List<string> findings)
    {
        using var reads=new HoleDefinitions();
        ReviewFlatWidths(views,null,findings);
        var ordinary=views.Where(v=>v.ReferencedDocument is IPartDoc && v.GetSection()==null && v.GetDetail()==null &&
            !DrawingSheetLayout.Isometric(v) && !v.IsBroken() && !v.IsCropped()).ToArray();
        var profiles=new List<ViewGeometry>();
        var hasAngle=ordinary.Any(v=>Dimensions(v).Any(d=>d.Type2==(int)swDimensionType_e.swAngularDimension));
        foreach(var view in ordinary)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                if(nativeMembers.Keys.Any(k=>k.View==view.GetName2())) ReviewThreadLeaders(view,null,findings);
                if(!hasAngle && !raisedWidths.ContainsKey(view)) continue;
                var g=ReadGeometry(view,hasAngle);
                if(raisedWidths.ContainsKey(view)) ReviewFinalShoulders(g,findings);
                if(hasAngle) profiles.Add(g);
            }
            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode)) { RecordNativeAnnotation("最终尺寸去重",view,ex); }
        }
        ReviewFilletStations(profiles,findings);
    }

    private void ReviewFinalShoulders(ViewGeometry g,List<string> findings)
    {
        CaptureRaisedProfile(g);
        if(!raisedWidths.TryGetValue(g.View,out var widths) || !widths.Any(w=>w.Shoulder)) return;
        var body=StraightProfileBounds(g);
        if(!body.Valid) return;
        var spans=ReadLinearSpans(g.View,g.OriginalDimensions);
        var tol=Rules.StationTolerance*g.Scale;
        foreach(var p in widths.Where(w=>w.Shoulder))
        {
            var h=p.Horizontal;
            var lo=h?body.Left:body.Bottom;
            var hi=h?body.Right:body.Top;
            if(Math.Abs((p.Low-lo)-(hi-p.End))>tol || !HasFullAxis(g.View,!h,(lo+hi)/2)) continue;
            bool Full(double a,double b)=>spans.Any(s=>s.Horizontal==h && RaisedWidthEvidence(s.Annotation) &&
                !s.Dimension.GetOverride() && Rules.SameLinearExtent(s.Start,s.End,a,b,tol));
            if(!Full(lo,hi) || !Full(p.Low,p.End)) continue;
            foreach(var s in spans.Where(s=>s.Horizontal==h && PlainLinearCandidate(s.Dimension) &&
                (Rules.SameLinearExtent(s.Start,s.End,lo,p.Low,tol) || Rules.SameLinearExtent(s.Start,s.End,p.End,hi,tol))))
                if(ShoulderReferences(g,s.Annotation,h,p.Level,s.Start,s.End,tol))
                    RecordDependent(g,s,"对称凸台单侧肩宽",findings);
        }
    }

    private void RecordDependent(ViewGeometry g,LinearSpan s,string label,List<string> findings)
    {
        if(s.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return;
        if(audit==null) HideRedundantDimension(s.Dimension);
        if(s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            findings.Add(g.View.GetName2()+" · "+label+" 与已核实的控制尺寸重复。");
        else PluginDiagnosticLog.Record("从属尺寸去重",g.View.GetName2()+" · "+label+" · "+Millimetres(s.Length/g.Scale));
    }

    // 真形圆弧的两条相切直边给出理论交点。只沿同一模型轴的已标实体尺寸链证明切点位置。
    private void ReviewFilletStations(IReadOnlyList<ViewGeometry> views,List<string> findings)
    {
        if(!views.Any(g=>g.Arcs.Any(a=>a.TrueShape) && g.OriginalDimensions.Any(d=>d.Type2==(int)swDimensionType_e.swAngularDimension))) return;
        try
        {
            var spans=views.ToDictionary(g=>g,g=>ReadLinearSpans(g.View,g.OriginalDimensions));
            foreach(var g in views.Where(v=>v.Arcs.Any(a=>a.TrueShape)))
            {
                var matrix=g.View.ModelToViewTransform?.ArrayData as double[];
                if(matrix==null) continue;
                var controls=g.OriginalDimensions.Where(d=>d.ShowDimensionValue && !d.GetOverride() &&
                    d.GetAnnotation() is IAnnotation a && !a.IsDangling() && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
                var angles=controls.Where(d=>d.Type2==(int)swDimensionType_e.swAngularDimension).ToArray();
                var radii=controls.Where(d=>d.Type2==(int)swDimensionType_e.swRadialDimension).ToArray();
                if(angles.Length==0 || radii.Length==0) continue;
                foreach(var arc in g.Arcs.Where(a=>a.TrueShape && a.Sweep>1e-5 && a.Sweep<Math.PI))
                {
                    var blend=AdjacentFaces(arc.Edge).Where(f=>f.GetSurface() is ISurface surf && surf.IsCylinder() &&
                        surf.CylinderParams is double[] c && SameAxis(c,arc.Rim.Axis) && EquivalentValue(c[6],arc.Radius)).ToArray();
                    if(blend.Length!=1 || !radii.Any(d=>EquivalentValue(ReadValue(d),arc.Radius) &&
                        d.GetAnnotation() is IAnnotation a && a.GetAttachedEntities3() is object[] refs &&
                        refs.Any(e=>SameViewEntity(g.View,e,arc.Edge) || SameViewEntity(g.View,e,blend[0])))) continue;
                    ProjectedEdge[] Tangents(double[] end)=>g.Lines.Where(l=>l.Length>EntityTolerance &&
                        (ProjectedEdge.SamePoint(l.Start,end) || ProjectedEdge.SamePoint(l.End,end)) &&
                        Math.Abs((end[0]-arc.Center[0])*(l.End[0]-l.Start[0])+
                            (end[1]-arc.Center[1])*(l.End[1]-l.Start[1]))<=1e-5*arc.Radius*g.Scale*l.Length).ToArray();
                    foreach(var l in Tangents(arc.Start))
                    foreach(var r in Tangents(arc.End))
                    {
                        var dx=l.End[0]-l.Start[0]; var dy=l.End[1]-l.Start[1];
                        var ex=r.End[0]-r.Start[0]; var ey=r.End[1]-r.Start[1];
                        var det=dx*ey-dy*ex;
                        if(Math.Abs(det)<1e-6*l.Length*r.Length) continue;
                        var angle=Math.Atan2(Math.Abs(det),Math.Abs(dx*ex+dy*ey));
                        bool DefinesAngle(IDisplayDimension d)
                        {
                            var value=ReadValue(d);
                            if(Math.Min(Math.Abs(value-angle),Math.Abs(Math.PI-value-angle))>1e-5 ||
                                d.GetAnnotation() is not IAnnotation a || a.GetAttachedEntities3() is not object[] {Length:2} refs) return false;
                            bool Matches(object e,ProjectedEdge edge)=>SameViewEntity(g.View,e,edge.Entity) ||
                                g.Lines.Any(p=>Equals(p.Entity,e) && p.Length>EntityTolerance &&
                                    Math.Abs((p.End[0]-p.Start[0])*(edge.End[1]-edge.Start[1])-
                                        (p.End[1]-p.Start[1])*(edge.End[0]-edge.Start[0]))<1e-7*p.Length*edge.Length);
                            return refs.Any(e=>SameViewEntity(g.View,e,l.Entity) || SameViewEntity(g.View,e,r.Entity)) &&
                                (Matches(refs[0],l) && Matches(refs[1],r) || Matches(refs[0],r) && Matches(refs[1],l));
                        }
                        if(!angles.Any(DefinesAngle)) continue;
                        var t=((arc.End[0]-arc.Start[0])*ey-(arc.End[1]-arc.Start[1])*ex)/det;
                        var corner=new[]{arc.Start[0]+t*dx,arc.Start[1]+t*dy};
                        ReviewFilletChain(views,spans,g,arc,blend[0],corner,matrix,
                            l.Aligned(true) || l.Aligned(false) || r.Aligned(true) || r.Aligned(false),findings);
                    }
                }
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode)) { findings.Add("圆角切点与控制尺寸的关联待核对。"); }
    }

    private void ReviewFilletChain(IReadOnlyList<ViewGeometry> views,Dictionary<ViewGeometry,LinearSpan[]> spans,
        ViewGeometry shape,ProjectedArc arc,IFace2 blend,double[] corner,double[] matrix,bool axialTangent,List<string> findings)
    {
        var scope=views.Where(g=>Equals(g.View.ReferencedDocument,shape.View.ReferencedDocument) &&
            g.View.ReferencedConfiguration==shape.View.ReferencedConfiguration).ToArray();
        for(var i=0;i<2;i++)
        {
            var links=new List<(LinearSpan Span,ViewGeometry G,double A,double B)>();
            foreach(var g in scope)
            {
                var m=g.View.ModelToViewTransform?.ArrayData as double[];
                if(m==null) continue;
                foreach(var s in spans[g])
                {
                    if(!BoundShaftTotal(s,s.Horizontal,m,s.Start,s.End) ||
                        !Rules.ProjectLinearStations(m,matrix,s.Horizontal?0:1,s.Start,s.End,out var axis,out var a,out var b) || axis!=i) continue;
                    links.Add((s,g,a,b));
                }
            }
            foreach(var p in links)
            {
                if(!p.Span.Dimension.IsReferenceDim() || !PlainLinearCandidate(p.Span.Dimension) ||
                    p.Span.Annotation.GetAttachedEntities3() is not object[] {Length:2} ends) continue;
                foreach(var tangent in new[]{arc.Start[i],arc.End[i]})
                {
                    if(Rules.DatumStation(tangent,corner[i],shape.Scale)) continue;
                    bool first=Rules.DatumStation(p.A,tangent,shape.Scale);
                    if(!first && !Rules.DatumStation(p.B,tangent,shape.Scale)) continue;
                    bool TangentEntity(object e)
                    {
                        e=ModelEntity(p.G.View,e);
                        var at=ChamferReferenceStation(e,matrix,i,Rules.StationTolerance*shape.Scale);
                        if(!at.HasValue || !Rules.DatumStation(at.Value,tangent,shape.Scale)) return false;
                        var faces=e is IVertex v && v.GetEdges() is object[] es?es.OfType<IEdge>().SelectMany(AdjacentFaces):AdjacentFaces(e);
                        return faces.Any(f=>SameViewEntity(p.G.View,f,blend));
                    }
                    if(!ends.Any(TangentEntity)) continue;
                    var others=links.Where(q=>q.Span.Dimension!=p.Span.Dimension &&
                        q.Span.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                        .Select(q=>(q.A,q.B)).ToArray();
                    var origin=first?p.B:p.A;
                    var opposite=tangent==arc.Start[i]?arc.End[i]:arc.Start[i];
                    // 有正交切边时，实测夹角及同弧半径也能从另一已定位切点确定本切点。
                    if(Rules.ProfilePath(origin,corner[i],shape.Scale,others) ||
                        axialTangent && !Rules.DatumStation(opposite,tangent,shape.Scale) &&
                        Rules.ProfilePath(origin,opposite,shape.Scale,others))
                    { RecordDependent(p.G,p.Span,"圆角切点位置",findings); break; }
                }
            }
        }
    }
}
