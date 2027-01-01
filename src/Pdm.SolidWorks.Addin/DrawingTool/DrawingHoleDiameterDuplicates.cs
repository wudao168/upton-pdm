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
            IModelDoc2 Model,string Configuration,string Text,bool Native,int Order,bool Verified)>();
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
                    if(refs==null || refs.Length==0 ||
                        !ReadDuplicateHoleOpening(g,refs,out var rim,out var wall) ||
                        !Rules.MentionsDiameter(text,rim.Diameter)) continue;
                    var profile=Profile(g,rim);
                    var through=new DrawingAnnotationRules.NativeHole(1,rim.Diameter,"通孔");
                    if(profile!=null && !string.IsNullOrEmpty(profile.Termination))
                    {
                        var specification=new DrawingAnnotationRules.NativeHole(1,rim.Diameter,profile.Termination);
                        if(specification.CreationConflict(text).Length!=0) continue;
                    }
                    else if(through.CreationConflict(text).Length!=0) continue;
                    text=string.Join(" ",text.Split((char[])null,StringSplitOptions.RemoveEmptyEntries));
                    var verified=native && audit==null && nativeMembers.ContainsKey((viewName,note.GetName()));
                    candidates.Add((g.View,d,note,rim,wall,model,config,text,native,order,verified));
                }
                catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
                { RecordNativeAnnotation("同孔直径引用复核",g.View,error); }
            }
        }

        foreach(var specification in candidates.GroupBy(c=>(c.Model,c.Configuration,c.Text)).Where(g=>g.Count()>1))
        {
            var ordered=specification.OrderBy(c=>c.Order).ThenByDescending(c=>c.Native)
                .ThenByDescending(c=>c.Verified).ToArray();
            for(var index=1;index<ordered.Length;index++)
            {
                var extra=ordered[index];
                try
                {
                    var keeper=ordered.Take(index).FirstOrDefault(prior=>!Equals(prior.D,extra.D) &&
                        prior.Note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                        Rules.SameOpening(prior.Rim.Axis,extra.Rim.Axis) &&
                        (Equals(prior.Wall,extra.Wall) || prior.View!=extra.View &&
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
                            var name=extra.Note.GetName();
                            if(!string.IsNullOrEmpty(name))
                            {
                                nativeProof.RemoveAll(p=>p.View==view && p.Annotation==name);
                                nativeMembers.Remove((view,name));
                            }
                            PluginDiagnosticLog.Record("同孔直径去重",view+" · "+extra.Text+" · 保留 "+keeper.View.GetName2());
                            continue;
                        }
                    }
                    findings.Add(extra.View.GetName2()+" · H72 同一孔口出现重复规格「"+extra.Text+"」，请核对公差和加工要求。");
                }
                catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
                { RecordNativeAnnotation("同孔直径去重复核",extra.View,error); }
            }
        }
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
