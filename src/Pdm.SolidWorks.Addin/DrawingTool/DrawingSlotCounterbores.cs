using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private void AddThroughSlotCounterbores(IEnumerable<ViewGeometry> views)
    {
        var written=new HashSet<(IModelDoc2 Model,string Configuration,string Feature)>();
        var wizardPositions=new Dictionary<(IModelDoc2 Model,string Configuration,string Feature),double[][]>();
        foreach(var view in views)
        {
            if(view.Arcs.Count<2 || view.Scale<=0 || view.View.ReferencedDocument is not IModelDoc2 model) continue;
            var slots=TrueSlots(view);
            if(slots.Length==0) continue;
            var diagnosed=new HashSet<IFeature>();
            var spots=new List<(IFeature Owner,Anchor Rim,Anchor Far,double Pitch,IFace2 Entry)>();
            foreach(var slot in slots)
            {
                IFeature Owner(ProjectedArc arc) => AdjacentFaces(arc.Edge).Where(face=>face.FaceInSurfaceSense() &&
                    face.GetSurface() is ISurface surface && surface.IsCylinder())
                    .Select(view.Owner).OfType<IFeature>().FirstOrDefault(owner=>
                        view.WizardKind(owner)==nameof(swWzdHoleTypes_e.swCounterBoreSlotThru));
                var feature=Owner(slot.First);
                if(feature==null || !ReferenceEquals(feature,Owner(slot.Second)) ||
                    HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 wizard) continue;
                var rim=SlotAnchor(slot.First);
                if(diagnosed.Add(feature))
                    PluginDiagnosticLog.Record("工程图沉头槽模型",view.View.GetName2()+" · "+feature.Name+
                        " · 小槽宽 "+Millimetres(wizard.ThruHoleDiameter)+" · 大槽宽 "+Millimetres(wizard.CounterBoreDiameter)+
                        " · 槽长 "+Millimetres(wizard.Length)+" · 深 "+Millimetres(wizard.CounterBoreDepth)+
                        " · 向导位置 "+wizard.GetSketchPointCount());
                if(!EquivalentValue(rim.Diameter,wizard.CounterBoreDiameter) || rim.Axis==null) continue;
                var delta=SlotAnchor(slot.Second);
                var dx=rim.X-delta.X;
                var dy=rim.Y-delta.Y;
                var pitch=Math.Sqrt(dx*dx+dy*dy)/view.Scale;
                if(!DrawingAnnotationRules.WizardSlotPitch(wizard.Length,wizard.ThruHoleDiameter,pitch)) continue;
                var entry=AdjacentFaces(rim.Entity).FirstOrDefault(face=>
                    face.Normal is double[] normal && DrawingAnnotationRules.FacesOpening(normal,Frame(view.View).Matrix));
                if(entry!=null) spots.Add((feature,rim,delta,pitch,entry));
            }
            var row=0;
            foreach(var group in spots.GroupBy(spot=>spot.Owner))
            {
                var feature=group.Key;
                var key=(model,view.View.ReferencedConfiguration,feature.Name);
                if(written.Contains(key) || HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 wizard) continue;
                var actual=group.ToArray();
                var count=wizard.GetSketchPointCount();
                if(actual.Any(s=>!ReferenceEquals(s.Entry,actual[0].Entry) || !EquivalentValue(s.Pitch,actual[0].Pitch)) ||
                    !DrawingAnnotationRules.SlotGroupCanLabel(actual.Length,count,actual.Length<count && SameOpeningPlane())) continue;
                bool Matches(string text) => DrawingAnnotationRules.CompleteThroughSlotRecessForModel(text,count,
                    wizard.ThruHoleDiameter,wizard.Length,wizard.CounterBoreDiameter,wizard.CounterBoreDepth);

                bool SameOpeningPlane()
                {
                    if(!wizardPositions.TryGetValue(key,out var points))
                    {
                        points=(wizard.GetSketchPoints() as object[] ?? Array.Empty<object>()).OfType<ISketchPoint>()
                            .Select(point=> (point.GetSketch() as ISketch)?.ModelToSketchTransform?.Inverse() is MathTransform toModel
                                ? Project(new[]{point.X,point.Y,point.Z},null,toModel) : null).ToArray();
                        wizardPositions[key]=points;
                    }
                    return points.Length==count && actual[0].Entry.Normal is double[] normal &&
                        points.All(point=>DrawingAnnotationRules.SlotStationOnPlane(point,actual[0].Rim.Axis,normal));
                }

                bool AttachedToWizard(IDisplayDimension dim)
                {
                    if(dim.GetAnnotation() is not IAnnotation annotation || annotation.GetAttachedEntities3() is not object[] refs)
                        return false;
                    return refs.OfType<IFace2>().Concat(refs.SelectMany(AdjacentFaces)).Any(face=>
                        ReferenceEquals(view.Owner(face),feature));
                }
                var existing=Dimensions(view.View).Any(d=>d.IsHoleCallout() && d.GetAnnotation() is IAnnotation a &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !a.IsDangling() &&
                    RefersToHole(d,actual.Select(s=>s.Rim).ToArray()));
                if(existing)
                {
                    written.Add(key);
                    continue;
                }
                foreach(var candidate in actual.OrderByDescending(spot=>spot.Rim.X).ThenByDescending(spot=>spot.Rim.Y))
                {
                    if(!AddWizardCallout(view,candidate.Rim,row,out var rendered,out _,(dim,text)=>
                        (RefersToHole(dim,new[]{candidate.Rim,candidate.Far}) || AttachedToWizard(dim)) && Matches(text)))
                    {
                        if(!string.IsNullOrWhiteSpace(rendered))
                            PluginDiagnosticLog.Record("工程图沉头槽回读",feature.Name+" · 规格 "+Matches(rendered)+
                                " · 投影端距 "+Millimetres(candidate.Pitch)+" · 未采用 "+rendered);
                        continue;
                    }
                    written.Add(key);
                    row++;
                    PluginDiagnosticLog.Record("工程图沉头槽关联",feature.Name+" · 核实组数 "+count+
                        (actual.Length==count ? "" : " · 当前视图 "+actual.Length+" · 同平面向导定位"));
                    break;
                }
            }
        }
    }
}
