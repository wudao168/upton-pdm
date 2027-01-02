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
    private void ReviewDuplicateHoleDiameters(ViewGeometry[] views,List<string> findings)
    {
        var candidates=new List<(IView View,IDisplayDimension D,IAnnotation Note,Anchor Rim,IFace2 Wall,
            IModelDoc2 Model,string Configuration,string Text,bool Native,int Order,bool Verified,bool Opposite)>();
        for(var order=0;order<views.Length;order++)
        {
            var g=views[order];
            if(g.Circles.Count==0 || g.View.ReferencedDocument is not IPartDoc ||
                g.View.ReferencedDocument is not IModelDoc2 model || string.IsNullOrEmpty(g.View.ReferencedConfiguration)) continue;
            var config=g.View.ReferencedConfiguration;
            var viewName=g.View.GetName2();
            foreach(var d in AuditDimensions(g.View)??Dimensions(g.View))
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    var native=audit?.Callout(d)??d.IsHoleCallout();
                    if(!native && (audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swDiameterDimension &&
                        !Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix))) continue;
                    var note=audit==null?d.GetAnnotation() as IAnnotation:audit.Annotation(d);
                    if(note==null || (audit?.Dangling(note)??note.IsDangling()) ||
                        note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || d.IsLinked ||
                        (audit?.Overridden(d)??d.GetOverride()) || !native && (!d.ShowDimensionValue || ReferenceOnly(d,audit))) continue;
                    var text=Rules.NoteText(audit==null?DisplayText(d):CheckedText(d));
                    if(!Rules.HoleCountMatches(text,1) || Rules.HasSpecialHoleScope(text)) continue;
                    var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[];
                    if(refs==null || refs.Length==0) continue;
                    var opposite=false;
                    if(!ReadDuplicateHoleOpening(g,refs,out var rim,out var wall))
                    {
                        if(!native || !TryReadOppositeThroughOpening(g,refs,out rim,out wall)) continue;
                        opposite=true;
                    }
                    if(!Rules.MentionsDiameter(text,rim.Diameter)) continue;
                    var end=opposite?Rules.ThroughLabel:Profile(g,rim)?.Termination;
                    var specification=new DrawingAnnotationRules.NativeHole(1,rim.Diameter,
                        string.IsNullOrEmpty(end)?Rules.ThroughLabel:end);
                    if(specification.CreationConflict(text).Length!=0) continue;
                    text=NormalizedHoleCallout(text);
                    var verified=native && audit==null && nativeMembers.ContainsKey((viewName,NativeHoleIdentity(d,note)));
                    candidates.Add((g.View,d,note,rim,wall,model,config,text,native,order,verified,opposite));
                }
                catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
                { RecordNativeAnnotation("同孔直径引用复核",g.View,error); }
            }
        }

        foreach(var specification in candidates.GroupBy(c=>(c.Model,c.Configuration,c.Text)).Where(g=>g.Count()>1))
        {
            var ordered=specification.OrderBy(c=>c.Order).ThenBy(c=>c.Opposite).ThenByDescending(c=>c.Native)
                .ThenByDescending(c=>c.Verified).ToArray();
            for(var index=1;index<ordered.Length;index++)
            {
                var extra=ordered[index];
                try
                {
                    var keeper=ordered.Take(index).FirstOrDefault(prior=>!prior.Opposite && !Equals(prior.D,extra.D) &&
                        prior.Note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                        Rules.SameOpening(prior.Rim.Axis,extra.Rim.Axis) &&
                        (extra.Opposite
                            ? prior.View==extra.View && prior.Native && SameNativeEntity(prior.Wall,extra.Wall) &&
                                SameNativeHoleDefinition(prior.D,extra.D)
                            : Equals(prior.Wall,extra.Wall) || prior.View!=extra.View &&
                                AttachedId(prior.Model,prior.Wall) is {Length:>0} wall && wall==AttachedId(extra.Model,extra.Wall)));
                    if(keeper.D==null) continue;
                    if(audit==null && !DrawingInspection.Protected(extra.D) &&
                        (keeper.Native && extra.Native || DimensionParameter(extra.D)?.Tolerance is IDimensionTolerance tolerance &&
                            SameTolerance(extra.D,tolerance,keeper.D)))
                    {
                        HideDimension(extra.D);
                        if(extra.Note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                        {
                            var view=extra.View.GetName2();
                            var name=NativeHoleIdentity(extra.D,extra.Note);
                            if(!string.IsNullOrEmpty(name))
                            {
                                nativeProof.RemoveAll(p=>p.View==view && p.Annotation==name);
                                nativeMembers.Remove((view,name));
                            }
                            PluginDiagnosticLog.Record("同孔直径去重",view+" · "+extra.Text+" · 保留 "+keeper.View.GetName2());
                            continue;
                        }
                    }
                    findings.Add(extra.View.GetName2()+" · H72 同一"+(extra.Opposite?"贯通孔":"孔口")+
                        "出现重复规格「"+extra.Text+"」，请核对公差和加工要求。");
                }
                catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
                { RecordNativeAnnotation("同孔直径去重复核",extra.View,error); }
            }
        }
    }

    private static string NormalizedHoleCallout(string text) => string.Join(" ",
        Rules.NoteText(text).Split((char[])null,StringSplitOptions.RemoveEmptyEntries));

    private static bool SameNativeHoleDefinition(IDisplayDimension a,IDisplayDimension b) =>
        NativeParts(a)==NativeParts(b) && a.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutAbove)==
            b.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutAbove) &&
        a.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutBelow)==
            b.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutBelow);

    private bool SameNativeEntity(object a,object b) => a!=null && b!=null &&
        (Equals(a,b) || nativeApplication?.IsSame(a,b)==(int)swObjectEquality.swObjectSame);

    private IDisplayDimension ExistingOppositeHoleCallout(ViewGeometry g,Anchor visible,IDisplayDimension[] dimensions)
    {
        var specification=new DrawingAnnotationRules.NativeHole(1,visible.Diameter,Rules.ThroughLabel);
        return dimensions.FirstOrDefault(d=>
        {
            if(!d.IsHoleCallout() || d.IsLinked || d.GetOverride() || d.GetAnnotation() is not IAnnotation note ||
                note.IsDangling() || note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return false;
            var text=DisplayText(d);
            return !Rules.HasSpecialHoleScope(text) && specification.CreationConflict(text).Length==0 &&
                TryReadOppositeThroughOpening(g,note.GetAttachedEntities3() as object[],out var mate,out _) &&
                Rules.SameOpening(visible.Axis,mate.Axis);
        });
    }

    // 背面端圆可以不在可见圆边列表中。只沿实际引用回溯同一成品孔壁，两端均须是独立的完整外端圆。
    private bool TryReadOppositeThroughOpening(ViewGeometry g,object[] refs,out Anchor visible,out IFace2 wall)
    {
        visible=default;
        wall=null;
        if(refs is not {Length:1} || refs[0] is not IEdge rear ||
            rear.GetCurve() is not ICurve curve || !curve.IsCircle() ||
            curve.CircleParams is not double[] {Length:>=7} rearAxis) return false;

        var sameAxis=g.Circles.Where(r=>SameAxis(r.Axis,rearAxis) && EquivalentValue(r.Diameter,2*rearAxis[6]) &&
            g.InternalCircle(r)).ToArray();
        if(sameAxis.Any(r=>Rules.SameOpening(r.Axis,rearAxis))) return false;
        var matches=sameAxis.Select(r=>(Rim:r,Opening:g.OpeningFor(r))).Where(item=>
        {
            var (entrance,cylinder)=item.Opening;
            var axis=item.Rim.Axis;
            if(entrance?.Normal is not double[] normal || cylinder==null || !PlainBoreSource(cylinder,g.Owner(cylinder)) ||
                Rules.IndependentHoleRequirement(g.Owner(cylinder)?.Name)) return false;
            var mouths=CircleEdges(cylinder).Take(3).ToArray();
            if(mouths.Length!=2 || !mouths.All(m=>SameAxis(m.Circle,axis) && EquivalentValue(2*m.Circle[6],item.Rim.Diameter)) ||
                !mouths.Any(m=>SameNativeEntity(m.Edge,item.Rim.Entity)) ||
                !mouths.Any(m=>SameNativeEntity(m.Edge,rear))) return false;
            var rearFace=AdjacentFaces(rear).FirstOrDefault(f=>IsPerpendicularPlane(f,axis));
            return rearFace!=null && ReadEnd(rearFace,axis,normal)==Rules.HoleEnd.Through &&
                !SameNativeEntity(entrance,rearFace) &&
                !new[] {entrance,rearFace}.Any(f=>CircleEdges(f).Any(m=>SameAxis(axis,m.Circle) &&
                    !EquivalentValue(2*m.Circle[6],item.Rim.Diameter)));
        }).Take(2).ToArray();
        if(matches.Length!=1) return false;
        visible=matches[0].Rim;
        wall=matches[0].Opening.Wall;
        return true;
    }

    private bool ReadDuplicateHoleOpening(ViewGeometry g,object[] refs,out Anchor rim,out IFace2 wall)
    {
        rim=default;
        wall=null;
        // 同一实体的圆边可能经由视图或草图包装。三维圆心、半径和方向必须对应唯一的可见实体孔口。
        var circles=refs.Select(entity=>
        {
            var curve=(entity as IEdge)?.GetCurve() as ICurve;
            return (Entity:entity,Axis:curve?.IsCircle()==true?curve.CircleParams as double[]:SketchCircleReference(entity));
        }).ToArray();
        if(!circles.Any(c=>c.Axis!=null)) return false;
        var matches=g.Circles.Where(h=>h.Axis!=null &&
            circles.Any(c=>Equals(c.Entity,h.Entity) || Rules.SameOpening(c.Axis,h.Axis)) && g.InternalCircle(h))
            .Select(h=>(Rim:h,Opening:g.OpeningFor(h)))
            .Where(h=>h.Opening.Face!=null && h.Opening.Wall!=null &&
                circles.All(c=>Equals(c.Entity,h.Rim.Entity) || Rules.SameOpening(c.Axis,h.Rim.Axis) ||
                    Equals(c.Entity,h.Opening.Wall) || Equals(c.Entity,h.Opening.Face))).Take(2).ToArray();
        if(matches.Length!=1) return false;
        rim=matches[0].Rim;
        wall=matches[0].Opening.Wall;
        return true;
    }
}
