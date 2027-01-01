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
            for(int bodyIndex=0;bodyIndex<solids.Length;bodyIndex++)
            {
                var solid=solids[bodyIndex];
                var native=solid.IsSheetMetal();
                var title=source.GetName2()+" · 实体 "+(bodyIndex+1)+" · ";
                var specs=WallFeatures(solid,source.ReferencedConfiguration,model,solids.Length==1)
                    .Where(s=>s.Thickness>0).ToList();
                var bends=SheetSections(views,solid,solids.Length==1,native,specs,findings,title);
                if(bends.Count>0)
                {
                    ReviewSheetBends(views,bends,findings,inspect,title);
                }
                if(native && inspect && audit!=null)
                {
                    var ownerViews=views.Where(g=>g.Lines.Any(e=>e.Entity is IEdge edge && Equals(edge.GetBody(),solid)) ||
                        g.Circles.Any(c=>c.Entity is IEdge e && Equals(e.GetBody(),solid))).ToArray();
                    var axes=new HashSet<int>();
                    foreach(var shape in ownerViews)
                    {
                        if(shape.View.IsBroken() || shape.View.IsCropped() || shape.View.ModelToViewTransform?.ArrayData is not double[] matrix) continue;
                        for(int i=0;i<2;i++)
                        {
                            int axis=Math.Abs(DrawingAnnotationRules.ViewAxis(matrix,i));
                            if(axis!=0) axes.Add(axis);
                        }
                    }
                    if(axes.Count<3) SheetUncertain(title+"SM03/10 成型件三个外形方向尚未全部核实，请检查本实体的可见投影。",findings);
                    foreach(var face in ownerViews.SelectMany(g=>g.Circles.Where(g.InternalCircle).Select(c=>(g,c)))
                        .Where(t=>t.c.Entity is IEdge e && Equals(e.GetBody(),solid))
                        .GroupBy(t=>t.g.OpeningFor(t.c).Face).Where(group=>group.Key!=null))
                    {
                        var loc=face.Select(t=>t.g.View).Distinct().Any(v=>audit.Dimensions(v).Any(d=>
                            LinearOrOrdinate(d) && Qualified(v,d) && face.Any(t=>t.g.View==v && HasHoleReference(d,t.c,t.g))));
                        if(!loc && !face.Any(t=>t.g.InCheckedTable(t.c)))
                            SheetUncertain(title+"SM19 "+audit.ViewName(face.First().g.View)+" 的成型加工面未核实独立孔位基准。",findings);
                    }
                }
                if(native && specs.Count==0) SheetUncertain(title+"SM09 板厚参数及截面",findings);
                if(native && bends.Count==0 && (solid.GetFeatures() as object[] ?? Array.Empty<object>())
                    .OfType<IFeature>().Any(f=>BendFeature(f.GetTypeName2()) && f.GetTypeName2()!="SMBaseFlange"))
                    SheetUncertain(title+"SM06 未见清晰折弯截面，请核对成型视图或剖视。",findings);
                foreach(var group in specs.GroupBy(s=>Math.Round(s.Thickness/DrawingAnnotationRules.StationTolerance)))
                {
                    var spec=group.First();
                    // 视图返回的边可能属于显示副本，COM 引用不等时用当前配置实体的真实三维端点复核。
                    (double[] Start,double[] End)[] bodyEdges=null;
                    bool Owns(IEdge edge)
                    {
                        if (solids.Length==1 || Equals(edge.GetBody(),solid)) return true;
                        if(native || bends.Count>0) return false;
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
                    PluginDiagnosticLog.Record("工程图壁厚候选",(spec.Feature?.Name??"等厚折弯")+" · 实体 "+solids.Length+
                        " · 厚度 "+Millimetres(spec.Thickness)+" · 真实短边 "+direct+" · 相连双壁 "+parallel+" · 可见截厚 "+candidates.Count);
                    if (candidates.Count==0)
                    {
                        if(native || bends.Count>0) SheetUncertain(title+"SM09 未取得真实截厚边，请核对板厚。",findings);
                        continue;
                    }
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
                    var present=new List<IDisplayDimension>();
                    var spans=new Dictionary<ViewGeometry,LinearSpan[]>();
                    foreach (var c in ordered.Where(c=>native || bends.Count>0 || c.View==best.View))
                    {
                        if (!spans.TryGetValue(c.View,out var dimensions))
                            spans[c.View]=dimensions=ReadLinearSpans(c.View.View);
                        var i=c.Horizontal ? 0 : 1;
                        var a=c.Edge.Start[i];
                        var b=c.Edge.End[i];
                        var existing=dimensions.FirstOrDefault(s=>s.Horizontal==c.Horizontal &&
                            Close(s.Start,Math.Min(a,b)) && Close(s.End,Math.Max(a,b)) &&
                            EquivalentValue(audit?.Value(s.Dimension)??ReadValue(s.Dimension),spec.Thickness));
                        if (existing==null) continue;
                        if((native || bends.Count>0) && inspect && !Qualified(c.View.View,existing.Dimension)) continue;
                        if((native || bends.Count>0) && !ThicknessAttached(existing.Dimension,c.Edge)) continue;
                        wallDimensions.Add(existing.Dimension);
                        if(!present.Contains(existing.Dimension)) present.Add(existing.Dimension);
                    }
                    if (present.Count>0)
                    {
                        if(native || bends.Count>0)
                        {
                            if(inspect) audit.Coverage.Set(title+"SM09 板厚 "+Millimetres(spec.Thickness),true);
                            foreach(var other in present.Skip(1))
                            {
                                if(!inspect && CanReplacePlainDimension(other) && SameModelDimension(present[0],other))
                                    HideDimension(other);
                                else findings.Add(title+"SM09 请核对重复板厚及独立公差。");
                            }
                        }
                        continue;
                    }
                    var original=(from g in views
                        from d in g.OriginalDimensions
                        let dim=audit==null?DimensionParameter(d):null
                        where EquivalentValue(audit?.Value(d)??dim?.SystemValue??double.NaN,spec.Thickness)
                        let originalOwner=audit==null?dim?.GetFeatureOwner() as IFeature:audit.DisplayOwner(g.View,d)
                        where originalOwner!=null && @group.Any(owner=>ReferenceEquals(originalOwner,owner.Feature) ||
                            originalOwner.Name==owner.Feature?.Name) && d.GetAnnotation() is IAnnotation annotation &&
                            annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden
                        select d).ToArray();
                    if (original.Length>0 && (native || bends.Count>0))
                    {
                        SheetUncertain(title+"SM09 已有板厚值，未证实真实截面及原始引用。",findings);
                        continue;
                    }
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
                            accepted:d=>wallDimensions.Add(d),verify:d=>!native && bends.Count==0 || ThicknessAttached(d,best.Edge)))
                        {
                            foreach (var old in original) HideDimension(old);
                            continue;
                        }
                    }
                    if(native || bends.Count>0) SheetUncertain(title+"SM09 请在真实截面核对板厚 "+Millimetres(spec.Thickness),findings);
                    else findings.Add(best.View.View.GetName2()+" · 请在能直观看到内外壁的视图中核对壁厚标注。");
                }
            }
        }
        catch (COMException error) when(!DrawingAnnotationRules.IsDraftDisconnect(error.ErrorCode))
        {
            RecordNativeAnnotation("壁厚视图",views[0].View,error);
            findings.Add("薄壁特征或厚度引用未能完整核实，请核对壁厚尺寸。");
        }
    }
}
