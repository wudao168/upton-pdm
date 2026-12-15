using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private readonly HashSet<IDisplayDimension> wallDimensions = new();

    private static IEnumerable<(IFeature Feature,double Thickness)> WallFeatures(IBody2 body,string config,IModelDoc2 model,bool single)
    {
        var features=(body.GetFeatures() as object[] ?? Array.Empty<object>()).OfType<IFeature>();
        // 图纸中钣金参数可能仅列在特征树，不属于实体的 GetFeatures 集合。
        if (single && body.IsSheetMetal())
            features=features.Concat((model.FeatureManager.GetFeatures(true) as object[] ?? Array.Empty<object>())
                .OfType<IFeature>().Where(f=>f.GetTypeName2()=="SheetMetal")).Distinct();
        foreach (var feature in features)
        {
            var type=feature.GetTypeName2();
            if (type is not ("SheetMetal" or "SMBaseFlange" or "Shell" or "BossThin" or "ExtrusionThin" or "ThinBoss" or "BaseBody" or "Boss" or "Extrusion"))
                continue;
            if (feature.IsSuppressed2((int)swInConfigurationOpts_e.swSpecifyConfiguration,new[] {config})
                is not bool[] state || state.Length!=1 || state[0]) continue;
            var data=feature.GetDefinition();
            if (data is ISheetMetalFeatureData sheet && body.IsSheetMetal())
                yield return (feature,sheet.Thickness);
            else if (data is IBaseFlangeFeatureData flange)
                yield return (feature,flange.Thickness);
            else if (data is IShellFeatureData shell && shell.GetMultipleThicknessFacesCount()==0)
                yield return (feature,shell.Thickness);
            else if (data is IExtrudeFeatureData2 extrude && extrude.IsThinFeature())
            {
                var first=extrude.GetWallThickness(true);
                var second=extrude.GetWallThickness(false);
                yield return (feature,first);
                if (second>0 && first>0) yield return (feature,first+second);
            }
        }
    }

    // 只从可见端部的截厚边和两条相接、同向延伸的壁边取尺寸，不能用槽口宽度或投影包络替代。
    private static double WallVisibility(ViewGeometry view,ProjectedEdge section,bool horizontal)
    {
        var along=horizontal ? 0 : 1;
        var cross=1-along;
        double Length(double[] endpoint,int sign)
        {
            var best=0d;
            foreach (var edge in view.Lines)
            {
                if (!edge.Aligned(!horizontal) || edge.Length<=section.Length*2 ||
                    Math.Abs(edge.Start[2]-edge.End[2])>DrawingAnnotationRules.StationTolerance*view.Scale) continue;
                bool Joins(double[] point) => Math.Abs(point[along]-endpoint[along])<=DrawingAnnotationRules.StationTolerance*view.Scale &&
                    Math.Abs(point[cross]-endpoint[cross])<=DrawingAnnotationRules.StationTolerance*view.Scale &&
                    Math.Abs(point[2]-endpoint[2])<=DrawingAnnotationRules.StationTolerance*view.Scale;
                if (Joins(edge.Start)) best=Math.Max(best,sign*(edge.End[cross]-edge.Start[cross]));
                else if (Joins(edge.End)) best=Math.Max(best,sign*(edge.Start[cross]-edge.End[cross]));
            }
            return best;
        }
        return Math.Max(Math.Min(Length(section.Start,1),Length(section.End,1)),
            Math.Min(Length(section.Start,-1),Length(section.End,-1)));
    }

    // HS05 只处理能追溯到同一边线法兰的设计尺寸。以成形视图的同心内外弧和两条切边
    // 证明折弯截面。不能用切边长度推测包含虚交点或折弯补偿的设计长度。
    private void PreferFlangeSection(ViewGeometry[] views,double thickness,List<string> findings,bool inspect)
    {
        var targets=new List<(ViewGeometry View,ProjectedArc Arc,ProjectedEdge First,ProjectedEdge Second,
            string FirstName,string SecondName)>();
        foreach (var view in views.Where(g=>g.Arcs.Count>=2 && g.Scale>0))
        {
            var tolerance=view.Scale*DrawingAnnotationRules.StationTolerance;
            bool Same(double[] a,double[] b)=>Enumerable.Range(0,3).All(i=>Math.Abs(a[i]-b[i])<=tolerance);
            foreach (var arc in view.Arcs.Where(a=>a.FaceOn && a.Sweep<Math.PI))
            {
                if (!view.Arcs.Any(other=>other.FaceOn && Same(arc.Center,other.Center) &&
                    DrawingAnnotationRules.BendSection(arc.Radius,other.Radius,thickness,arc.Sweep,other.Sweep))) continue;
                ProjectedEdge Tangent(double[] point)=>view.Lines.FirstOrDefault(e=>
                    (Same(e.Start,point) || Same(e.End,point)) && e.Length>tolerance &&
                    Math.Abs(e.End[2]-e.Start[2])<=tolerance &&
                    Math.Abs((point[0]-arc.Center[0])*(e.End[0]-e.Start[0])+
                        (point[1]-arc.Center[1])*(e.End[1]-e.Start[1]))<=tolerance*e.Length);
                var first=Tangent(arc.Start);
                var second=Tangent(arc.End);
                if (first.Entity==null || second.Entity==null || ReferenceEquals(first.Entity,second.Entity)) continue;
                string Flange(ProjectedEdge e)=>AdjacentFaces(e.Entity).Select(f=>f.GetFeature()).OfType<IFeature>()
                    .FirstOrDefault(f=>f.GetTypeName2()=="EdgeFlange")?.Name;
                var a=Flange(first);
                var b=Flange(second);
                if (!string.IsNullOrEmpty(a) || !string.IsNullOrEmpty(b)) targets.Add((view,arc,first,second,a,b));
            }
        }
        if (targets.Count==0) return;
        foreach (var source in views)
        foreach (var d in source.OriginalDimensions)
        {
            bool angle=d.Type2==(int)swDimensionType_e.swAngularDimension;
            if (!angle && (IsOrdinate(d) || !LinearOrOrdinate(d))) continue;
            var annotation=inspect ? audit.Annotation(d) : d.GetAnnotation() as IAnnotation;
            if (annotation==null || annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (inspect ? audit.Dangling(annotation) : annotation.IsDangling())) continue;
            var parts=d.GetNameForSelection()?.Split('@');
            if (parts==null || parts.Length<2 || string.IsNullOrEmpty(parts[1])) continue;
            var name=parts[1];
            var candidates=targets.Where(t=>t.FirstName==name || t.SecondName==name).ToArray();
            if (candidates.Length==0 || candidates.Any(t=>t.View==source)) continue;
            var value=inspect?audit.Value(d):ReadValue(d);
            bool SameLength(ProjectedEdge edge,ViewGeometry view)=>
                Math.Abs(edge.Length/view.Scale-value)<=DrawingAnnotationRules.StationTolerance;
            var matches=candidates.Where(t=>angle ? Math.Abs(t.Arc.Sweep-value)<1e-8 ||
                Math.Abs(Math.PI-t.Arc.Sweep-value)<1e-8 :
                (t.FirstName==name && SameLength(t.First,t.View)) != (t.SecondName==name && SameLength(t.Second,t.View))).ToArray();
            if (matches.Length==0) continue;
            var target=matches.OrderByDescending(t=>t.View.Scale).First();
            var view=target.View;
            var line=target.FirstName==name && SameLength(target.First,view)?target.First:target.Second;
            if (!inspect && CanReplacePlainDimension(d))
            {
                var box=view.Bounds;
                var x=target.Arc.Center[0]<box.X ? box.Left-Offset*2 : box.Right+Offset*2;
                var y=target.Arc.Center[1]<box.Y ? box.Bottom-Offset*2 : box.Top+Offset*2;
                if (CanPlace(x,y) && TryCreate(view,angle?target.First.Entity:line.Entity,angle?target.Second.Entity:null,
                    value,angle?swDimensionType_e.swAngularDimension:swDimensionType_e.swLinearDimension,
                    ()=>document.AddDimension2(x,y,0) as IDisplayDimension,
                    verify:added=>Math.Abs(ReadValue(added)-value)<=DrawingAnnotationRules.StationTolerance))
                {
                    HideDimension(d);
                    continue;
                }
            }
            findings.Add(source.View.GetName2()+" · HS05 请在 "+view.View.GetName2()+" 的折弯截面核对"+
                (angle?"折弯角。":"折边长。"));
        }
    }

    private void PreferWallThickness(ViewGeometry[] views,List<string> findings,bool inspect)
    {
        // HS05 成形截面的厚度证据不能由展开视图代替。
        views=views.Where(g=>!g.View.IsFlatPatternView()).ToArray();
        if (views.Length==0 || views.All(g=>g.Lines.Count<3)) return;
        try
        {
            var source=views[0].View;
            if (source.ReferencedDocument is not IPartDoc part || source.ReferencedDocument is not IModelDoc2 model ||
                !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,source.ReferencedConfiguration,
                    StringComparison.OrdinalIgnoreCase)) return;
            var solids=(part.GetBodies2((int)swBodyType_e.swSolidBody,true) as object[] ?? Array.Empty<object>()).OfType<IBody2>().ToArray();
            PluginDiagnosticLog.Record("工程图壁厚扫描",source.GetName2()+" · 实体 "+solids.Length+" · 视图 "+views.Length);
            foreach (var solid in solids)
            foreach (var group in WallFeatures(solid,source.ReferencedConfiguration,model,solids.Length==1).Where(s=>s.Thickness>0)
                .GroupBy(s=>Math.Round(s.Thickness/DrawingAnnotationRules.StationTolerance)))
            {
                var spec=group.First();
                if (solids.Length==1 && solid.IsSheetMetal())
                    PreferFlangeSection(views,spec.Thickness,findings,inspect);
                // 视图返回的边可能属于显示副本，COM 引用不等时用当前配置实体的真实三维端点复核。
                (double[] Start,double[] End)[] bodyEdges=null;
                bool Owns(IEdge edge)
                {
                    if (solids.Length==1 || ReferenceEquals(edge.GetBody(),solid)) return true;
                    var points=edge.GetCurveParams3();
                    if (points?.StartPoint is not double[] a || points.EndPoint is not double[] b) return false;
                    bodyEdges ??=(solid.GetEdges() as object[] ?? Array.Empty<object>()).OfType<IEdge>()
                        .Select(o=>o.GetCurveParams3()).Where(p=>p!=null)
                        .Select(p=>(p.StartPoint as double[],p.EndPoint as double[])).ToArray();
                    bool Same(double[] p,double[] q) => p.Length>=3 && q.Length>=3 &&
                        Math.Abs(p[0]-q[0])<DrawingAnnotationRules.StationTolerance &&
                        Math.Abs(p[1]-q[1])<DrawingAnnotationRules.StationTolerance &&
                        Math.Abs(p[2]-q[2])<DrawingAnnotationRules.StationTolerance;
                    return bodyEdges.Any(other=>{
                        return other.Start is double[] u && other.End is double[] v &&
                            (Same(a,u) && Same(b,v) || Same(a,v) && Same(b,u));
                    });
                }
                var candidates=new List<(ViewGeometry View,ProjectedEdge Edge,bool Horizontal,double Length)>();
                var direct=0;
                var parallel=0;
                foreach (var view in views)
                foreach (var edge in view.Lines)
                {
                    if (!DrawingAnnotationRules.WallSection(spec.Thickness,edge.Length,edge.End[2]-edge.Start[2],view.Scale)) continue;
                    var horizontal=edge.Dx>=edge.Dy;
                    if (Math.Min(edge.Dx,edge.Dy)>DrawingAnnotationRules.StationTolerance*view.Scale) continue;
                    direct++;
                    var visible=WallVisibility(view,edge,horizontal);
                    if (visible>0) parallel++;
                    if (visible>0 && edge.Entity is IEdge entity && Owns(entity))
                        candidates.Add((view,edge,horizontal,visible));
                }
                PluginDiagnosticLog.Record("工程图壁厚候选",spec.Feature.Name+" · 实体 "+solids.Length+
                    " · 厚度 "+Millimetres(spec.Thickness)+" · 真实短边 "+direct+" · 相连双壁 "+parallel+" · 可见截厚 "+candidates.Count);
                if (candidates.Count==0) continue;
                // 从端面看，两壁之间清晰可见且短边单独伸出。侧向看整条长折边时降级。
                var ordered=candidates.Select(c=>
                {
                    var across=c.Horizontal ? 1 : 0;
                    var first=c.View.Lines.Min(e=>Math.Min(e.Start[across],e.End[across]));
                    var last=c.View.Lines.Max(e=>Math.Max(e.Start[across],e.End[across]));
                    var station=c.Edge.Start[across];
                    var gap=Math.Min(station-first,last-station);
                    return (Candidate:c,Free:DrawingAnnotationRules.FreeWallEnd(gap,0,c.View.Scale) ||
                        gap<c.Edge.Length*2, Aspect:c.Length/c.Edge.Length, Gap:gap);
                }).OrderByDescending(c=>c.Free).ThenByDescending(c=>c.Candidate.View.Scale)
                    .ThenBy(c=>c.Aspect).ThenBy(c=>c.Gap).Select(c=>c.Candidate).ToArray();
                var best=ordered[0];
                PluginDiagnosticLog.Record("工程图壁厚位置",string.Join(" / ",ordered.Select(c=>c.View.View.GetName2()+
                    " "+SectionPointLog(c.Edge.Start)+" 长 "+Millimetres(c.Length))));
                var present=false;
                var spans=new Dictionary<ViewGeometry,LinearSpan[]>();
                foreach (var c in ordered.Where(item=>item.View==best.View))
                {
                    if (!spans.TryGetValue(c.View,out var dimensions))
                        spans[c.View]=dimensions=ReadLinearSpans(c.View.View);
                    var i=c.Horizontal ? 0 : 1;
                    var a=c.Edge.Start[i];
                    var b=c.Edge.End[i];
                    var existing=dimensions.FirstOrDefault(s=>s.Horizontal==c.Horizontal &&
                        Close(s.Start,Math.Min(a,b)) && Close(s.End,Math.Max(a,b)) && EquivalentValue(ReadValue(s.Dimension),spec.Thickness));
                    if (existing==null) continue;
                    wallDimensions.Add(existing.Dimension);
                    present=true;
                    break;
                }
                if (present) continue;
                var original=views.SelectMany(g=>g.OriginalDimensions).Where(d=>d.GetDimension2(0) is Dimension dim &&
                    EquivalentValue(dim.SystemValue,spec.Thickness) && dim.GetFeatureOwner() is IFeature originalOwner &&
                    group.Any(owner=>ReferenceEquals(originalOwner,owner.Feature) || originalOwner.Name==owner.Feature.Name) &&
                    d.GetAnnotation() is IAnnotation annotation && annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
                if (original.Any(d=>best.View.OriginalDimensions.Contains(d))) continue;
                PluginDiagnosticLog.Record("工程图壁厚",best.View.View.GetName2()+" · "+Millimetres(spec.Thickness)+
                    " · 候选 "+ordered.Length+" · 原标 "+original.Length+" · "+SectionPointLog(best.Edge.Start)+" 至 "+SectionPointLog(best.Edge.End));
                if (!inspect && original.All(CanReplacePlainDimension) && best.Edge.Entity is IEdge selected &&
                    selected.GetStartVertex() is IVertex first && selected.GetEndVertex() is IVertex last)
                {
                    var horizontal=best.Horizontal;
                    var type=horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
                    var box=best.View.Bounds;
                    var midX=(best.Edge.Start[0]+best.Edge.End[0])/2;
                    var midY=(best.Edge.Start[1]+best.Edge.End[1])/2;
                    var x=horizontal ? midX : midX<box.X ? box.Left-Offset : box.Right+Offset;
                    var y=!horizontal ? midY : midY<box.Y ? box.Bottom-Offset : box.Top+Offset;
                    if (CanPlace(x,y) && TryCreate(best.View,first,last,spec.Thickness,type,
                        ()=>(horizontal ? document.AddHorizontalDimension2(x,y,0) : document.AddVerticalDimension2(x,y,0)) as IDisplayDimension,
                        accepted:d=>wallDimensions.Add(d)))
                    {
                        foreach (var old in original) HideDimension(old);
                        continue;
                    }
                }
                findings.Add(best.View.View.GetName2()+" · 请在能直观看到内外壁的视图中核对壁厚标注。");
            }
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("壁厚视图",views[0].View,error);
            findings.Add("薄壁特征或厚度引用未能完整核实，请核对壁厚尺寸。");
        }
    }
}
