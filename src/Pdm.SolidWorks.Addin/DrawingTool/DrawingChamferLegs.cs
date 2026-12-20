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
    // DC10 以同一加工面的边界作证，不凭尺寸值或相邻投影推断。
    private void ReviewChamferLegs(ViewGeometry[] shapes,List<string> findings)
    {
        try
        {
            var valid=shapes.Where(x=>x.Scale>0).Distinct().ToArray();
            var dimensions=valid.ToDictionary(g=>g,g=>audit?.Dimensions(g.View)??Dimensions(g.View).ToArray());
            var covered=new Dictionary<IFace2,(double Leg,double Angle,ViewGeometry Source,HashSet<object> Boundaries)>();
            bool Usable(IDisplayDimension d,IAnnotation note)=>note!=null && d.ShowDimensionValue &&
                !(audit?.Overridden(d)??d.GetOverride()) && !(audit?.Dangling(note)??note.IsDangling()) &&
                note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
            foreach(var g in valid)
            foreach(var d in dimensions[g])
            {
                if(d.Type2!=(int)swDimensionType_e.swChamferDimension ||
                    (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation note || !Usable(d,note) ||
                    !ReadChamfer(d,out var leg,out var angle,audit) || NeedsChamferStyle(d)) continue;
                var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[]??Array.Empty<object>();
                var equal=Is45Degrees(angle);
                bool Diagonal(ProjectedEdge l)=>equal
                    ? Rules.SameChamfer(l.Dx/g.Scale,l.Dy/g.Scale,(l.Start[2]-l.End[2])/g.Scale,leg)
                    : g.Lines.Any(r=>refs.Contains(r.Entity) && !Equals(r.Entity,l.Entity) &&
                        (r.Aligned(true) || r.Aligned(false)) && SharedChamferEnd(l,r,g.Scale) &&
                        Rules.ChamferIncline(l.Dx/g.Scale,l.Dy/g.Scale,(l.Start[2]-l.End[2])/g.Scale,
                            leg,angle,r.Aligned(true)));
                foreach(var pick in g.Lines.Where(l=>refs.Contains(l.Entity) && Diagonal(l)))
                {
                    var scope=ChamferScope(pick.Entity);
                    if(scope.Feature==null || scope.Plane==null) continue;
                    var count=equal?ChamferPositions(g,g.Lines,g.Scale,leg,scope):1;
                    var prefix=(audit?.Prefix(d)??d.GetText(TextPrefix)??"").Trim();
                    if(count<1 || prefix!=Rules.ChamferPrefix(count)) continue;
                    foreach(var l in g.Lines.Where(l=>Equals(pick.Entity,l.Entity) ||
                        count>1 && Diagonal(l) && SameChamferFamily(g,scope,l.Entity)))
                    {
                        var f=ChamferWall(l.Entity,ChamferScope(l.Entity).Feature);
                        if(f==null || f.GetEdges() is not object[] edges) continue;
                        var entities=new HashSet<object>(edges);
                        foreach(var e in edges.OfType<IEdge>())
                        {
                            if(e.GetStartVertex() is IVertex a) entities.Add(a);
                            if(e.GetEndVertex() is IVertex b) entities.Add(b);
                        }
                        covered[f]=(leg,angle,g,entities);
                    }
                }
            }
            foreach(var g in valid)
            {
                var tolerance=g.Scale*Rules.StationTolerance;
                LinearSpan[] linear=null;
                bool SamePart(ViewGeometry source)=>ReferenceEquals(g.View.ReferencedDocument,source.View.ReferencedDocument) &&
                    g.View.ReferencedConfiguration==source.View.ReferencedConfiguration;
                foreach(var d in dimensions[g])
                {
                    if((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swAngularDimension ||
                        (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation note || !Usable(d,note)) continue;
                    var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[];
                    if(refs?.Length!=2 || refs.Any(e=>e is not IEdge)) continue;
                    var lines=g.Lines.Where(l=>refs.Contains(l.Entity)).ToArray();
                    if(lines.Length!=2 || !SharedChamferEnd(lines[0],lines[1],g.Scale)) continue;
                    var line=lines.FirstOrDefault(l=>l.Dx>tolerance && l.Dy>tolerance);
                    var basis=lines.FirstOrDefault(l=>l.Dx<=tolerance || l.Dy<=tolerance);
                    if(line.Entity==null || basis.Entity==null) continue;
                    var scope=ChamferScope(line.Entity);
                    if(scope.Feature==null || ChamferWall(line.Entity,scope.Feature) is not IFace2 wall) continue;
                    var value=audit?.Value(d)??ReadValue(d);
                    if(!covered.TryGetValue(wall,out var p) || !SamePart(p.Source))
                    {
                        if(!Is45Degrees(value))
                        {
                            var h=basis.Aligned(true);
                            var i=h?0:1;
                            var height=(h?line.Dx:line.Dy)/g.Scale;
                            linear??=ReadLinearSpans(g.View,dimensions[g]);
                            var ok=Rules.ChamferIncline(line.Dx/g.Scale,line.Dy/g.Scale,
                                (line.Start[2]-line.End[2])/g.Scale,height,value,h) &&
                                linear.Any(s=>s.Horizontal==h && Usable(s.Dimension,s.Annotation) &&
                                    Rules.SameLinearExtent(s.Start,s.End,Math.Min(line.Start[i],line.End[i]),
                                        Math.Max(line.Start[i],line.End[i]),tolerance) &&
                                    BevelToOutline(g,line,i,s.Start,s.End,tolerance));
                            if(!ok) findings.Add(g.View.GetName2()+" · C41 请核对倒角「"+scope.Feature+
                                "」角度及同一真形视图的轴向高度。");
                        }
                        continue;
                    }
                    var plain=audit==null?CanReplacePlainDimension(d):
                        !d.IsLinked && !d.ShowParenthesis && !Rules.PreserveChainControl(audit.SelectionName(d)) &&
                        string.IsNullOrEmpty(audit.Prefix(d)) && string.IsNullOrEmpty(audit.Suffix(d));
                    if(!Rules.ChamferRepeat(p.Boundaries.Contains(line.Entity),true,plain,value,p.Angle,true)) continue;
                    if(audit==null)
                    {
                        HideDimension(d);
                        if(note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    }
                    findings.Add(g.View.GetName2()+" · C42 请核对倒角「"+scope.Feature+"」是否重复标注普通角度。");
                }
                if(covered.Count==0) continue;
                foreach(var span in linear??ReadLinearSpans(g.View,dimensions[g]))
                {
                    var h=span.Horizontal;
                    var d=span.Dimension;
                    if(!covered.Values.Any(p=>Math.Abs(p.Leg-span.CapturedSpan)<=Rules.StationTolerance) ||
                        !PlainLinearCandidate(d) || d.ShowParenthesis || d.IsLinked ||
                        span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    var refs=audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
                    if(refs?.Length!=2 || Equals(refs[0],refs[1]) || refs.Any(x=>x is not (IEdge or IVertex))) continue;
                    foreach(var pair in covered)
                    {
                        var p=pair.Value;
                        if(!Rules.ChamferRepeat(refs.All(p.Boundaries.Contains),SamePart(p.Source),true,
                            span.CapturedSpan,p.Leg,false) ||
                            !g.Lines.Any(line=>p.Boundaries.Contains(line.Entity) &&
                                BevelToOutline(g,line,h?0:1,span.Start,span.End,tolerance))) continue;
                        if(audit==null)
                        {
                            HideDimension(d);
                            if(span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) break;
                        }
                        findings.Add(g.View.GetName2()+" · DC10 请核对与已标倒角重复的线性尺寸 "+Millimetres(p.Leg)+"。");
                        break;
                    }
                }
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("倒角投影去重",ex.ToString());
            findings.Add("DC10 未能核实部分倒角的跨视图关联，已保留未确认的尺寸。");
        }
    }
}
