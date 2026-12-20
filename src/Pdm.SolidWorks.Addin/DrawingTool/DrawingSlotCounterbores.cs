using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private sealed partial class ViewGeometry
    {
        internal readonly Dictionary<IEdge,(IFeature Owner,IFeature Instance)> ConeSlotEnds=new();
        internal readonly HashSet<object> VerifiedSlotEnds=new();
    }

    private static bool ThroughConeSlot(swWzdHoleTypes_e type) =>
        type is swWzdHoleTypes_e.swCounterSinkSlotThru or swWzdHoleTypes_e.swCounterSinkSlotThruWithoutHeadClearance;

    private static bool ThroughRoundCone(swWzdHoleTypes_e type) =>
        type is swWzdHoleTypes_e.swCounterSinkThru or swWzdHoleTypes_e.swCounterSinkThruWithoutHeadClearance;
    private static bool BlindRoundCone(swWzdHoleTypes_e type) =>
        type is swWzdHoleTypes_e.swCounterSinkBlind or swWzdHoleTypes_e.swCounterSinkBlindWithoutHeadClearance;

    // 核对锥壁与同一实例小径圆柱的交线。区分整圆和槽端半圆，不拿阵列中的相邻孔作证据。
    private static (IFace2 Cylinder,double[] Arc,bool Slot) ConeThroat(IFace2 cone,IFeature instance)
    {
        if(cone.GetEdges() is not object[] edges) return default;
        (IFace2 Cylinder,double[] Arc,bool Slot) found=default;
        foreach(var edge in edges.OfType<IEdge>())
        {
            if(edge.GetCurve() is not ICurve curve || !curve.IsCircle() ||
                curve.CircleParams is not double[] arc || arc.Length<7 ||
                edge.GetCurveParams3() is not ICurveParamData range) continue;
            var sweep=Math.Abs(range.UMaxValue-range.UMinValue);
            var slot=DrawingAnnotationRules.IsSemicircle(sweep);
            if(!slot && !DrawingAnnotationRules.WholeConeRim(sweep)) continue;
            var wall=AdjacentFaces(edge).FirstOrDefault(f=>!ReferenceEquals(f,cone) &&
                IsInternalCylinder(f,arc,2*arc[6]) && ReferenceEquals(f.GetFeature(),instance));
            if(wall==null) continue;
            if(found.Cylinder!=null) return default;
            found=(wall,arc,slot);
        }
        return found;
    }

    private static (IFeature Owner,IFeature Instance) VerifiedConeEnd(IEdge edge,double[] rim,IFace2 entry)
    {
        if(rim==null || entry?.Normal is not double[] normal) return default;
        var faces=AdjacentFaces(edge).ToArray();
        if(!faces.Contains(entry)) return default;
        var cone=faces.FirstOrDefault(f=>!ReferenceEquals(f,entry) && f.FaceInSurfaceSense() &&
            f.GetSurface() is ISurface s && s.IsCone());
        return VerifiedConeMouth(cone,rim,normal,true);
    }

    private static (IFeature Owner,IFeature Instance) VerifiedConeMouth(IFace2 cone,double[] rim,double[] normal,bool slot)
    {
        if(cone?.GetFeature() is not IFeature raw) return default;
        var throat=ConeThroat(cone,raw);
        if(throat.Cylinder==null || throat.Slot!=slot || HoleSource(throat.Cylinder) is not IFeature owner ||
            owner.GetTypeName2()!="HoleWzd" || HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 wizard) return default;
        var type=(swWzdHoleTypes_e)wizard.Type;
        if(slot ? !ThroughConeSlot(type) : !ThroughRoundCone(type) && !BlindRoundCone(type)) return default;
        var width=BlindRoundCone(type) ? wizard.HoleDiameter : wizard.ThruHoleDiameter;
        if(!DrawingAnnotationRules.ConeMouth(rim,throat.Arc,normal,width,wizard.CounterSinkDiameter,
            wizard.CounterSinkAngle)) return default;
        return (owner,raw);
    }

    private static bool ConeSlotPair(IEdge first,double[] a,IEdge second,double[] b,IFace2 entry,
        ViewGeometry view=null)
    {
        var start=VerifiedConeEnd(first,a,entry);
        if(start.Owner==null) return false;
        var end=VerifiedConeEnd(second,b,entry);
        if(!ReferenceEquals(start.Owner,end.Owner) || !ReferenceEquals(start.Instance,end.Instance)) return false;
        if(view!=null)
        {
            view.ConeSlotEnds[first]=start;
            view.ConeSlotEnds[second]=end;
        }
        return true;
    }

    private double[][] WizardModelStations(IWizardHoleFeatureData2 wizard) =>
        (wizard.GetSketchPoints() as object[] ?? Array.Empty<object>()).OfType<ISketchPoint>()
            .Select(point=>(point.GetSketch() as ISketch)?.ModelToSketchTransform?.Inverse() is MathTransform toModel
                ? Project(new[]{point.X,point.Y,point.Z},null,toModel) : null).ToArray();

    private static int ExpandedSlotQuantity(ViewGeometry view,IFeature owner,IWizardHoleFeatureData2 wizard,int stations,
        (IFeature Owner,Anchor Rim,Anchor Far,double Pitch,IFace2 Entry)[] mouths)
    {
        // 只为入口数量超出向导站位的特征核对阵列。不以宽度相同推断同一特征。
        if(ThroughConeSlot((swWzdHoleTypes_e)wizard.Type))
        {
            // 两端已分别核实锥面、喉口及同一实体实例，不要求在投影中另有一条完整的圆柱槽。
            return DrawingAnnotationRules.VerifiedPatternSlotCount(stations,mouths.Select(m=>
            {
                var a=view.ConeSlotEnds[(IEdge)m.Rim.Entity];
                var b=view.ConeSlotEnds[(IEdge)m.Far.Entity];
                return ((m.Rim.X+m.Far.X)/(2*view.Scale),(m.Rim.Y+m.Far.Y)/(2*view.Scale),
                    ReferenceEquals(a.Instance,owner),ReferenceEquals(a.Owner,owner) &&
                    ReferenceEquals(b.Owner,owner) && ReferenceEquals(a.Instance,b.Instance));
            }).ToArray());
        }
        var width=wizard.ThruHoleDiameter;
        var depth=wizard.CounterBoreDepth;
        var pilots=TrueSlots(view).Where(s=>EquivalentValue(s.First.Radius*2,width))
            .Select(s=>(A:SlotAnchor(s.First),B:SlotAnchor(s.Second))).ToArray();
        if(pilots.Length<mouths.Length) return 0;
        IFeature RawOwner(Anchor end)
        {
            var wall=view.OpeningFor(end).Wall;
            return wall!=null && ReferenceEquals(view.Owner(wall),owner) ? wall.GetFeature() as IFeature : null;
        }
        bool Pair(Anchor mouth,Anchor pilot) => SameAxis(mouth.Axis,pilot.Axis) &&
            Math.Abs(AxisDistance(mouth.Axis,pilot.Axis)-depth)<=DrawingAnnotationRules.StationTolerance;
        var evidence=new List<(double X,double Y,bool Seed,bool Verified)>();
        foreach(var mouth in mouths)
        {
            var feature=RawOwner(mouth.Rim);
            if(feature==null || !ReferenceEquals(feature,RawOwner(mouth.Far))) return 0;
            var seed=ReferenceEquals(feature,owner);
            var type=feature.GetTypeName2();
            if(!seed && !type.EndsWith("Pattern",StringComparison.Ordinal) &&
                !type.StartsWith("Mirror",StringComparison.Ordinal)) return 0;
            var match=pilots.Where(p=>Pair(mouth.Rim,p.A) && Pair(mouth.Far,p.B) ||
                Pair(mouth.Rim,p.B) && Pair(mouth.Far,p.A)).Take(2).ToArray();
            var verified=match.Length==1 && ReferenceEquals(RawOwner(match[0].A),feature) &&
                ReferenceEquals(RawOwner(match[0].B),feature);
            evidence.Add(((mouth.Rim.X+mouth.Far.X)/(2*view.Scale),
                (mouth.Rim.Y+mouth.Far.Y)/(2*view.Scale),seed,verified));
        }
        return DrawingAnnotationRules.VerifiedPatternSlotCount(stations,evidence);
    }

    private void AddThroughSlotCounterbores(IEnumerable<ViewGeometry> views)
    {
        var written=new HashSet<(IModelDoc2 Model,string Configuration,string Feature)>();
        var wizardPositions=new Dictionary<(IModelDoc2 Model,string Configuration,string Feature),double[][]>();
        foreach(var view in views)
            ProcessThroughSlotCounterbores(view,written,wizardPositions);
    }

    private void ProcessThroughSlotCounterbores(ViewGeometry view,
        HashSet<(IModelDoc2 Model,string Configuration,string Feature)> written,
        Dictionary<(IModelDoc2 Model,string Configuration,string Feature),double[][]> wizardPositions)
    {
        if(view.Arcs.Count<2 || view.Scale<=0 || view.View.ReferencedDocument is not IModelDoc2 model) return;
        var slots=TrueSlots(view);
        if(slots.Length==0) return;
        var diagnosed=new HashSet<IFeature>();
        var spots=new List<(IFeature Owner,Anchor Rim,Anchor Far,double Pitch,IFace2 Entry)>();
        foreach(var slot in slots)
        {
            IFeature Owner(ProjectedArc arc) => view.ConeSlotEnds.TryGetValue(arc.Edge,out var verified) ?
                verified.Owner : AdjacentFaces(arc.Edge).Where(face=>face.FaceInSurfaceSense() &&
                face.GetSurface() is ISurface surface && surface.IsCylinder())
                .Select(view.Owner).OfType<IFeature>().FirstOrDefault(owner=>
                    view.WizardKind(owner)==nameof(swWzdHoleTypes_e.swCounterBoreSlotThru));
            var feature=Owner(slot.First);
            if(feature==null || !ReferenceEquals(feature,Owner(slot.Second)) ||
                HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 wizard) continue;
            var rim=SlotAnchor(slot.First);
            var cone=ThroughConeSlot((swWzdHoleTypes_e)wizard.Type);
            var largeWidth=cone ? wizard.CounterSinkDiameter : wizard.CounterBoreDiameter;
            if(diagnosed.Add(feature))
                PluginDiagnosticLog.Record("工程图沉头槽模型",view.View.GetName2()+" · "+feature.Name+
                    " · 小槽宽 "+Millimetres(wizard.ThruHoleDiameter)+" · 大槽宽 "+Millimetres(largeWidth)+
                    " · 槽长 "+Millimetres(wizard.Length)+(cone ? " · 夹角 "+wizard.CounterSinkAngle*180/Math.PI+"°" :
                        " · 深 "+Millimetres(wizard.CounterBoreDepth))+
                    " · 向导位置 "+wizard.GetSketchPointCount());
            if(!EquivalentValue(rim.Diameter,largeWidth) || rim.Axis==null) continue;
            var delta=SlotAnchor(slot.Second);
            var dx=rim.X-delta.X;
            var dy=rim.Y-delta.Y;
            var pitch=Math.Sqrt(dx*dx+dy*dy)/view.Scale;
            if(!DrawingAnnotationRules.WizardSlotPitch(wizard.Length,wizard.ThruHoleDiameter,pitch)) continue;
            var entry=AdjacentFaces(rim.Entity).FirstOrDefault(face=>
                face.Normal is double[] normal && DrawingAnnotationRules.FacesOpening(normal,Frame(view.View).Matrix));
            if(entry!=null) spots.Add((feature,rim,delta,pitch,entry));
        }
        if(diagnosed.Count==0) return;
        foreach(var feature in diagnosed.Where(f=>!spots.Any(s=>ReferenceEquals(s.Owner,f))))
            PluginDiagnosticLog.Record("工程图沉头槽核对",view.View.GetName2()+" · "+feature.Name+" · 当前投影未核实大槽入口及端圆心距");
        var row=0;
        foreach(var group in spots.GroupBy(spot=>spot.Owner))
        {
            var feature=group.Key;
            var key=(model,view.View.ReferencedConfiguration,feature.Name);
            if(written?.Contains(key)==true || HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 wizard) continue;
            var actual=group.ToArray();
            var stations=wizard.GetSketchPointCount();
            var sameFace=actual.All(s=>ReferenceEquals(s.Entry,actual[0].Entry) && EquivalentValue(s.Pitch,actual[0].Pitch));
            var count=!sameFace ? 0 : actual.Length>stations ? ExpandedSlotQuantity(view,feature,wizard,stations,actual) :
                DrawingAnnotationRules.SlotGroupCanLabel(actual.Length,stations,actual.Length<stations && SameOpeningPlane()) ? stations : 0;
            PluginDiagnosticLog.Record("工程图沉头槽核对",view.View.GetName2()+" · "+feature.Name+
                " · 入口 "+actual.Length+" · 向导 "+stations+" · 同面同距 "+sameFace+" · 已核实数量 "+count);
            if(count==0) continue;
            var cone=ThroughConeSlot((swWzdHoleTypes_e)wizard.Type);
            bool Matches(string text) => cone ? DrawingAnnotationRules.CompleteThroughConeSlot(text,count,
                wizard.ThruHoleDiameter,actual[0].Pitch,wizard.CounterSinkDiameter,wizard.CounterSinkAngle) :
                DrawingAnnotationRules.CompleteThroughSlotRecessForModel(text,count,
                wizard.ThruHoleDiameter,wizard.Length,wizard.CounterBoreDiameter,wizard.CounterBoreDepth);

            bool SameOpeningPlane()
            {
                if(!wizardPositions.TryGetValue(key,out var points))
                {
                    points=WizardModelStations(wizard);
                    wizardPositions[key]=points;
                }
                return points.Length==stations && actual[0].Entry.Normal is double[] normal &&
                    points.All(point=>DrawingAnnotationRules.SlotStationOnPlane(point,actual[0].Rim.Axis,normal));
            }

            bool AttachedToWizard(IDisplayDimension dim)
            {
                if(dim.GetAnnotation() is not IAnnotation annotation || annotation.GetAttachedEntities3() is not object[] refs)
                    return false;
                return refs.OfType<IFace2>().Concat(refs.SelectMany(AdjacentFaces)).Any(face=>
                    ReferenceEquals(view.Owner(face),feature));
            }
            var ends=actual.SelectMany(s=>new[]{s.Rim,s.Far}).ToArray();
            void MarkVerified()
            {
                written?.Add(key);
                foreach(var end in ends) view.VerifiedSlotEnds.Add(end.Entity);
            }
            bool Attached(IDisplayDimension dim) => RefersToHole(dim,ends) || AttachedToWizard(dim);
            if(audit!=null)
            {
                if(audit.SlotCallouts.TryGetValue(view.View,out var pending) &&
                    pending.RemoveAll(c=>c.Feature==key.Name && Matches(c.Text) && Attached(c.Dimension))>0)
                    MarkVerified();
                continue;
            }
            var existing=Dimensions(view.View).Where(d=>d.IsHoleCallout() &&
                d.GetAnnotation() is IAnnotation a && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                !a.IsDangling() && Attached(d)).ToArray();
            if(existing.Length>0)
            {
                if(existing.Any(d=>Matches(DisplayText(d)))) MarkVerified();
                else PluginDiagnosticLog.Record("工程图沉头槽核对",feature.Name+" · 原生标注未完整表达，保留原注并继续核对其他视图");
                continue;
            }
            foreach(var candidate in actual.OrderByDescending(spot=>spot.Rim.X).ThenByDescending(spot=>spot.Rim.Y))
            {
                if(!AddWizardCallout(view,candidate.Rim,row,out var rendered,out _,(dim,text)=>
                    Attached(dim) && Matches(text)))
                {
                    if(!string.IsNullOrWhiteSpace(rendered))
                        PluginDiagnosticLog.Record("工程图沉头槽回读",feature.Name+" · 规格 "+Matches(rendered)+
                            " · 投影端距 "+Millimetres(candidate.Pitch)+" · 未采用 "+rendered);
                    else PluginDiagnosticLog.Record("工程图沉头槽回读",view.View.GetName2()+" · "+feature.Name+
                        " · 未取得有效原生标注 · 入口坐标 "+Millimetres(candidate.Rim.X)+"/"+Millimetres(candidate.Rim.Y));
                    continue;
                }
                MarkVerified();
                row++;
                PluginDiagnosticLog.Record("工程图沉头槽关联",feature.Name+" · 核实组数 "+count+
                    (actual.Length==count ? "" : " · 当前视图 "+actual.Length+" · 同平面向导定位"));
                break;
            }
        }
    }
}
