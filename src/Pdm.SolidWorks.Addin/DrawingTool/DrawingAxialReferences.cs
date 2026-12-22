using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private void SeedAxialEndDatum(ViewGeometry g,double[] axis)
    {
        if(g.LinkedLocations || DesignOrigin(g) is Anchor || SeparateBodies(g.View) ||
            !AxialProjection(g.View,axis,out var h,out _) || CommonStation(g.View,h).HasValue ||
            g.View.ModelToViewTransform?.ArrayData is not double[] matrix ||
            !SolidExtent(g.View,matrix,h?0:1,out var low,out _) || !EndPlaneAnchors(g,matrix,h?0:1,low).Any()) return;
        RememberStation(g.View,h,low);
    }

    private void ReviewLocalChamferSpans(ViewGeometry[] projections,IView main,List<string> findings)
    {
        var views=projections.Where(g=>g.Scale>0 && !g.View.IsBroken() && !g.View.IsCropped() && !g.View.IsFlatPatternView()).ToArray();
        var spans=views.ToDictionary(g=>g,g=>ReadLinearSpans(g.View));
        foreach(var g in views)
        {
            if(g.View.ModelToViewTransform?.ArrayData is not double[] matrix || g.Lines.Count==0 || SeparateBodies(g.View)) continue;
            var box=g.Bounds.Inset(g.Border);
            var tol=Rules.StationTolerance*g.Scale;
            foreach(var group in spans[g].GroupBy(s=>s.Horizontal))
            {
                var h=group.Key;
                var i=h?0:1;
                if(!SolidExtent(g.View,matrix,i,out var low,out var high)) continue;
                bool At(double a,double b)=>Math.Abs(a-b)<=tol;
                foreach(var span in group)
                {
                    stop.ThrowIfCancellationRequested();
                    if(span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                        ReferenceOnly(span.Dimension,audit) ||
                        Rules.DiameterPrefix(audit?.Prefix(span.Dimension)??span.Dimension.GetText(TextPrefix))) continue;
                    var refs=audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
                    var shortEnds=new[]{span.Start,span.End};
                    if(refs is not {Length:2} || !PlainLinearCandidate(span.Dimension)) continue;
                    var repairs=new List<(int End,double Station)>();
                    var bevels=g.Lines.Where(l=>shortEnds.Any(at=>At(l.Start[i],at) || At(l.End[i],at)))
                        .SelectMany(l=>BevelLimits(g,l,i)).Distinct().ToArray();
                    var proposals=bevels.Where(b=>At(b.High,span.Start)).Select(b=>(End:0,Outer:b.Low))
                        .Concat(bevels.Where(b=>At(b.Low,span.End)).Select(b=>(End:1,Outer:b.High)));
                    foreach(var step in proposals)
                    {
                        var lo=step.End==0?step.Outer:span.Start;
                        var hi=step.End==1?step.Outer:span.End;
                        if(At(lo,low) && At(hi,high) || repairs.Any(r=>r.End==step.End && At(r.Station,step.Outer))) continue;
                        var extent=h?new DrawingBounds(lo,box.Bottom,hi,box.Top):new DrawingBounds(box.Left,lo,box.Right,hi);
                        if(ChamferNetWidth(g,extent,h,span.Start,span.End,refs)) repairs.Add((step.End,step.Outer));
                    }
                    // 倒角以外已经存在闭合的轴向定位和总尺寸时，收短的过渡直边无独立控制意义。
                    var datum=group.Where(s=>s!=span && PlainLinearCandidate(s.Dimension) &&
                        s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
                    var implied=repairs.Any(r=>
                    {
                        var a=r.End==0?r.Station:span.Start;
                        var b=r.End==1?r.Station:span.End;
                        return Rules.ProfilePath(a,b,g.Scale,datum.Where(d=>BoundShaftTotal(d,h,matrix,d.Start,d.End))
                            .Select(d=>(d.Start,d.End)).ToList());
                    });
                    if(implied)
                    {
                        if(audit==null) HideRedundantDimension(span.Dimension);
                        else findings.Add(g.View.GetName2()+" · 倒角切点形成的从属线性尺寸可省略。");
                        continue;
                    }
                    // A local length must retain its other physical endpoint. Do not reinterpret a chamfer's leg.
                    if(repairs.Count!=1) continue;
                    var (end,station)=repairs[0];
                    var other=shortEnds[1-end];
                    var trueLow=Math.Min(other,station);
                    var trueHigh=Math.Max(other,station);
                    var original=refs.FirstOrDefault(e=>ChamferReferenceStation(e,matrix,i,tol) is double t && Math.Abs(t-other)<=tol);
                    if(original==null) continue;
                    bool InView(ViewGeometry peer)
                    {
                        var target=peer.View.ModelToViewTransform?.ArrayData as double[];
                        return Equals(peer.View.ReferencedDocument,g.View.ReferencedDocument) &&
                            peer.View.ReferencedConfiguration==g.View.ReferencedConfiguration &&
                            Rules.ProjectLinearStations(matrix,target,i,trueLow,trueHigh,out var axis,out var a,out var b) &&
                            spans[peer].Any(s=>BoundShaftTotal(s,axis==0,target,a,b));
                    }
                    var covered=views.OrderByDescending(p=>Equals(p.View,main)).Any(InView);
                    if(!covered && audit==null && PlainLinearCandidate(span.Dimension))
                    {
                        covered=EndPlaneAnchors(g,matrix,i,station).Take(4).Any(outer=>AddLinear(g,outer.Entity,original,
                            (trueHigh-trueLow)/g.Scale,h,span.Side(box)?Offset:-Offset,fromDatum:true,midpoint:(trueLow+trueHigh)/2,
                            verify:d=>ReadLinearSpans(g.View,new[]{d}).Any(s=>BoundShaftTotal(s,h,matrix,trueLow,trueHigh))));
                        if(covered) spans[g]=ReadLinearSpans(g.View);
                    }
                    if(covered && audit==null && PlainLinearCandidate(span.Dimension))
                    {
                        HideRedundantDimension(span.Dimension);
                        if(span.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                        {
                            findings.Add(g.View.GetName2()+" · D261 原倒角过渡尺寸仍可见，请核对重复标注。");
                            continue;
                        }
                        PluginDiagnosticLog.Record("D261 倒角局部尺寸",g.View.GetName2()+" · "+Millimetres(span.CapturedSpan)+
                            " → "+Millimetres((trueHigh-trueLow)/g.Scale));
                    }
                    else findings.Add(g.View.GetName2()+" · D261 局部尺寸 "+Millimetres(span.CapturedSpan)+
                        " 引用倒角过渡棱，请核对原实体端面和独立要求。");
                }
            }
        }
    }

    private void ReviewAxialEndDatum(ViewGeometry g,double[] axis,List<string> findings)
    {
        if(g==null || g.LinkedLocations || SeparateBodies(g.View) ||
            g.View.IsBroken() || g.View.IsCropped() || !AxialProjection(g.View,axis,out var h,out _) ||
            g.View.ModelToViewTransform?.ArrayData is not double[] matrix ||
            !SolidExtent(g.View,matrix,h?0:1,out var low,out var high)) return;
        var i=h?0:1;
        var tol=Rules.StationTolerance*g.Scale;
        var design=DesignOrigin(g);
        if(design is Anchor explicitDatum && explicitDatum.Entity==null) return;
        var baseline=design is Anchor specified?Coordinate(specified,h):CommonStation(g.View,h)??low;
        if(Math.Abs(baseline-low)>tol && Math.Abs(baseline-high)>tol) return;
        var other=baseline>low+tol?low:high;
        var basis=EndPlaneAnchors(g,matrix,i,baseline).Take(4).ToArray();
        if(basis.Length==0) return;
        var spans=ReadLinearSpans(g.View);
        foreach(var span in spans.Where(s=>s.Horizontal==h && PlainLinearCandidate(s.Dimension) &&
            !localShoulderLengths.Contains(s.Dimension) && !wallDimensions.Contains(s.Dimension)))
        {
            var at=Math.Abs(span.Start-other)<=tol?span.End:Math.Abs(span.End-other)<=tol?span.Start:double.NaN;
            if(!(at>low+tol && at<high-tol) ||
                (audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[]) is not {Length:2} refs ||
                mainFlatLengths.TryGetValue(g.View,out var flats) && flats.Any(f=>
                    Rules.ProjectPoint(f.First,matrix) is double[] a && Rules.ProjectPoint(f.Last,matrix) is double[] b &&
                    Rules.SameLinearExtent(a[i],b[i],span.Start,span.End,tol))) continue;
            // Only axial shoulder locations move to the common terminal face. Preserve hole centres and local lengths.
            IEnumerable<IFace2> Faces(object entity)=>entity is IFace2 face?new[]{face}:entity is IVertex vertex &&
                vertex.GetEdges() is object[] edges?edges.SelectMany(AdjacentFaces):AdjacentFaces(entity);
            var target=refs.FirstOrDefault(e=>ChamferReferenceStation(e,matrix,i,tol) is double t &&
                Math.Abs(t-at)<=tol && Faces(e).Any(f=>IsPerpendicularPlane(f,axis)));
            if(target==null || !BoundShaftTotal(span,h,matrix,Math.Min(at,other),Math.Max(at,other))) continue;
            var flatLength=mainFlatLengths.TryGetValue(g.View,out var recorded) && recorded.Any(f=>
                Rules.ProjectPoint(f.First,matrix) is double[] a && Rules.ProjectPoint(f.Last,matrix) is double[] b &&
                (Math.Abs(a[i]-at)<=tol || Math.Abs(b[i]-at)<=tol) &&
                spans.Any(s=>s.Horizontal==h && localShoulderLengths.Contains(s.Dimension) &&
                    BoundShaftTotal(s,h,matrix,Math.Min(a[i],b[i]),Math.Max(a[i],b[i]))));
            if(flatLength && spans.Any(s=>BoundShaftTotal(s,h,matrix,low,high)))
            {
                if(audit==null) HideRedundantDimension(span.Dimension);
                else findings.Add(g.View.GetName2()+" · 两端总长与实际削边长度已明确，从属定位可省略。");
                continue;
            }
            var first=Math.Min(baseline,at);
            var last=Math.Max(baseline,at);
            bool Bound(LinearSpan s)=>BoundShaftTotal(s,h,matrix,first,last);
            if(audit!=null)
            {
                findings.Add(g.View.GetName2()+" · D262 轴肩定位未使用同一真实端面基准，请核对齐线与净空。");
                continue;
            }
            var reference=target is IFace2 ? EndPlaneAnchors(g,matrix,i,at).FirstOrDefault().Entity : target;
            if(!spans.Any(Bound) && (reference==null || !basis.Any(b=>AddLinear(g,b.Entity,reference,(last-first)/g.Scale,h,
                -Offset,fromDatum:true,midpoint:(first+last)/2,verify:d=>ReadLinearSpans(g.View,new[]{d}).Any(Bound))))) continue;
            HideRedundantDimension(span.Dimension);
            PluginDiagnosticLog.Record("D262 统一轴向基准",g.View.GetName2()+" · "+Millimetres((last-first)/g.Scale));
        }
    }
}
