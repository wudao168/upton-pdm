using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private readonly HashSet<string> incompleteBores = new();
    private readonly HashSet<string> missingWitnessViews = new();
    internal void ReportHiddenSketchDimensions(List<string> findings)
    {
        foreach (var name in incompleteBores)
            findings.Add(name + " · " + DrawingAnnotationRules.IncompleteBoreFinding);
        foreach (var name in missingWitnessViews)
            findings.Add(name + " · 已隐藏无可见轮廓依据的草图尺寸，请在能显示实体特征的视图中核对定位。");
    }

    private double? templateWitnessGap;
    private double WitnessGap()
    {
        if (templateWitnessGap.HasValue) return templateWitnessGap.Value;
        var gap = document.Extension.GetUserPreferenceDouble((int)swUserPreferenceDoubleValue_e.swDetailingWitnessLineGap,
            (int)swUserPreferenceOption_e.swDetailingLinearDimension);
        templateWitnessGap = gap > 0 && !double.IsInfinity(gap) ? gap : DrawingAnnotationRules.DefaultWitnessGap;
        return templateWitnessGap.Value;
    }

    // 总高或总宽的外端可能落在凸台外侧的空白投影。仅核对本尺寸自己的界线和该站实体。
    private bool OverallWalls(IView view,LinearSpan span,out ProjectedEdge low,out ProjectedEdge high,out bool detached)
    {
        low=high=default;
        detached=false;
        if(!witnessGeometry.TryGetValue(view,out var geometry) || !witnessEdges.TryGetValue(view,out var edges)) return false;
        var body=geometry.Bounds.Inset(geometry.Border);
        var h=span.Horizontal;
        var axis=h?0:1;
        var cross=1-axis;
        var marker=span.Position[cross];
        if(!body.Valid || !DrawingAnnotationRules.SameLinearExtent(span.Start,span.End,
            h?body.Left:body.Bottom,h?body.Right:body.Top,DrawingAnnotationRules.ContactTolerance)) return false;
        var gap=WitnessGap();
        bool Side(double at,out ProjectedEdge selected,out bool reached)
        {
            selected=default;
            reached=false;
            var distance=double.PositiveInfinity;
            foreach(var edge in edges)
            {
                if(edge.Entity is not IEdge || !edge.Aligned(!h) || edge.Length<=DrawingAnnotationRules.ContactTolerance ||
                    !Close(edge.Start[axis],at) || !Close(edge.End[axis],at)) continue;
                var first=edge.Start[cross];
                var last=edge.End[cross];
                if(marker>=Math.Min(first,last) && marker<=Math.Max(first,last)) continue;
                var delta=Math.Min(Math.Abs(first-marker),Math.Abs(last-marker));
                if(delta<distance) { selected=edge; distance=delta; }
                foreach(var line in span.WitnessLines)
                {
                    var p=line.Length-6;
                    if(!Close(line[p+axis],at) || !Close(line[p+axis+3],at)) continue;
                    var a=line[p+cross];
                    var b=line[p+cross+3];
                    if(marker<Math.Min(a,b)-Offset || marker>Math.Max(a,b)+Offset) continue;
                    if(!DrawingAnnotationRules.SolidWitness(marker,a,b,first,last,gap)) continue;
                    selected=edge;
                    reached=true;
                    return true;
                }
            }
            return selected.Entity!=null;
        }
        if(!Side(span.Start,out low,out var begin) || !Side(span.End,out high,out var end)) return false;
        detached=!begin || !end;
        return true;
    }

    // 草图槽的两条线有时延伸到实体以外。SW 即使返回两个引用，界线仍可能全部画在空白处。
    private bool DetachedWalls(IView view, LinearSpan span, out ProjectedEdge first, out ProjectedEdge last)
    {
        first = last = default;
        if (!witnessEdges.TryGetValue(view,out var edges)) return false;
        var axis = span.Horizontal ? 0 : 1;
        var cross = 1-axis;
        var marker = span.Position[cross];
        bool FindWall(double station, out ProjectedEdge wall, out bool detached)
        {
            wall = default;
            detached = false;
            var nearest = double.PositiveInfinity;
            foreach (var line in span.WitnessLines)
            {
                var i = line.Length-6;
                if (Math.Abs(line[i+axis]-station)>EntityTolerance ||
                    Math.Abs(line[i+axis+3]-station)>EntityTolerance) continue;
                var a = line[i+cross];
                var b = line[i+cross+3];
                if (marker < Math.Min(a,b)-Offset || marker > Math.Max(a,b)+Offset) continue;
                foreach (var edge in edges)
                {
                    if (!edge.Aligned(!span.Horizontal) || edge.Length<=EntityTolerance ||
                        Math.Abs(edge.Start[axis]-station)>EntityTolerance) continue;
                    var x = edge.Start[cross];
                    var y = edge.End[cross];
                    var distance = Math.Max(0,Math.Max(Math.Min(x,y)-marker,marker-Math.Max(x,y)));
                    if (distance>=nearest) continue;
                    wall = edge;
                    nearest = distance;
                    detached = !DrawingAnnotationRules.WitnessReachesEdge(station,edge.Start[axis],a,b,x,y,WitnessGap());
                }
            }
            return wall.Entity != null;
        }
        if (!FindWall(span.Start,out first,out var low) || !FindWall(span.End,out last,out var high) ||
            !(low || high)) return false;
        // 两壁应有共同的实体投影范围，不能借用其他区域恰好同高的边，更不能替换孔心定位。
        var overlap = Math.Min(Math.Max(first.Start[cross],first.End[cross]),Math.Max(last.Start[cross],last.End[cross])) -
            Math.Max(Math.Min(first.Start[cross],first.End[cross]),Math.Min(last.Start[cross],last.End[cross]));
        return overlap>EntityTolerance && ContourReferences(span.Annotation);
    }

    // 界线沿测量方向越出实体，或两根界线均在视图之外停止。仅处理普通正投影，
    // 不把局部裁剪、断裂或相邻视图的界线用作孔壁。原生直径仅参与检查，不送入尺寸链。
    private LinearSpan[] ReadProfileSpans(IView view,DrawingBounds body,out int readings,List<string> findings=null,string sheet=null)
    {
        var diameters=new List<LinearSpan>();
        var spans=ReadLinearSpans(view,null,out readings,diameters);
        if(spans.Length==0 && diameters.Count==0) return spans;
        bool? skip=null;
        var removed=new HashSet<LinearSpan>();
        foreach(var s in spans.Concat(diameters))
        {
            var low=s.Horizontal?body.Left:body.Bottom;
            var high=s.Horizontal?body.Right:body.Top;
            var outside=DrawingAnnotationRules.OutsideProfile(low,high,s.Start,s.End,EntityTolerance);
            if(!outside && !WitnessOutsideBody(s,body,both:true)) continue;
            var diameter=diameters.Contains(s) || DrawingAnnotationRules.DiameterPrefix(audit?.Prefix(s.Dimension) ??
                s.Dimension.GetText(TextPrefix));
            if(!diameter && outside) continue;
            skip ??= view.GetDetail()!=null || view.GetSection()!=null || Auxiliary(view) || view.IsBroken() || view.IsCropped();
            if(skip.Value) return spans;
            if(findings!=null)
            {
                findings.Add(sheet+" · "+view.GetName2()+" · "+Millimetres(s.Length/view.ScaleDecimal)+" · "+
                    (diameter?DrawingAnnotationRules.IncompleteBoreFinding:DrawingAnnotationRules.DetachedWitness));
                continue;
            }
            if(diameter) incompleteBores.Add(view.GetName2());
            if(!(diameter ? PlainDiameter(s.Dimension) : CanReplacePlainDimension(s.Dimension))) continue;
            if(!diameter) missingWitnessViews.Add(view.GetName2());
            HideDimension(s.Dimension);
            removed.Add(s);
        }
        return removed.Count==0?spans:spans.Except(removed).ToArray();
    }

    private bool WitnessOutsideBody(LinearSpan span,DrawingBounds body,bool both=false)
    {
        var axis = span.Horizontal ? 0 : 1;
        var cross = 1-axis;
        var min = span.Horizontal ? body.Bottom : body.Left;
        var max = span.Horizontal ? body.Top : body.Right;
        bool Outside(double station)
        {
            var found = false;
            foreach (var line in span.WitnessLines)
            {
                var p = line.Length-6;
                if (Math.Abs(line[p+axis]-station)>EntityTolerance ||
                    Math.Abs(line[p+3+axis]-station)>EntityTolerance) continue;
                if (DrawingAnnotationRules.WitnessReachesEdge(station,station,line[p+cross],
                        line[p+cross+3],min,max,WitnessGap())) return false;
                found = true;
            }
            return found;
        }
        return both ? Outside(span.Start) && Outside(span.End) :
            (Outside(span.Start) || Outside(span.End)) && ContourReferences(span.Annotation);
    }

    private bool RepairWallReferences(IView view, LinearSpan span)
    {
        var overall=OverallWalls(view,span,out var first,out var last,out var detached);
        if(overall ? !detached : !DetachedWalls(view,span,out first,out last)) return false;
        if(!CanReplacePlainDimension(span.Dimension)) return false;
        var geometry = witnessGeometry[view];
        var x=span.Position[0];
        var y=span.Position[1];
        var type=span.Horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
        bool Replace(object one,object two)=>TryCreate(geometry,one,two,span.Length/geometry.Scale,type,
            () => (span.Horizontal ? document.AddHorizontalDimension2(x,y,0) : document.AddVerticalDimension2(x,y,0)) as IDisplayDimension,
            accepted: d => ApplyDimensionColor((IAnnotation)d.GetAnnotation()),
            verify: d => !d.GetOverride() && ReadLinearSpans(view,new[]{d}).Any(s =>
                s.Horizontal==span.Horizontal && Math.Abs(s.Start-span.Start)<=EntityTolerance &&
                Math.Abs(s.End-span.End)<=EntityTolerance && s.Annotation.GetAttachedEntityCount3()==2 &&
                (overall ? OverallWalls(view,s,out _,out _,out var off) && !off : !DetachedWalls(view,s,out _,out _))));
        if(!Replace(first.Entity,last.Entity))
        {
            if(!overall) return false;
            var cross=span.Horizontal?1:0;
            object Nearest(ProjectedEdge edge)
            {
                var native=(IEdge)edge.Entity;
                var marker=span.Position[cross];
                return Math.Abs(edge.Start[cross]-marker)<Math.Abs(edge.End[cross]-marker)
                    ? native.GetStartVertex() : native.GetEndVertex();
            }
            if(Nearest(first) is not IVertex start || Nearest(last) is not IVertex end || !Replace(start,end)) return false;
        }
        HideDimension(span.Dimension);
        return true;
    }

    // 正视图可能只看到平行的倒角边线。仅用本视图的模型边及相邻倒角面核实其投影，
    // 不把图纸上恰好相差一个倒角量的孔距、槽宽或台肩当成倒角退距。
    private readonly Dictionary<(ViewGeometry View,object Edge,int Axis),List<(double Low,double High)>> bevelLimits=new();

    private bool BevelToOutline(ViewGeometry geometry,ProjectedEdge edge,int axis,double inner,double outer,double tolerance)
    {
        if (!bevelLimits.TryGetValue((geometry,edge.Entity,axis),out var limits))
        {
            limits=new();
            foreach(var face in AdjacentFaces(edge.Entity))
            {
                if(face.GetFeature() is not IFeature owner || owner.GetTypeName2()!="Chamfer" ||
                    face.GetSurface() is not ISurface surface || !surface.IsPlane() ||
                    face.GetEdges() is not object[] boundaries) continue;
                var matrix=geometry.View.ModelToViewTransform?.ArrayData as double[];
                var low=double.PositiveInfinity;
                var high=double.NegativeInfinity;
                foreach(var boundary in boundaries)
                {
                    if(boundary is not IEdge line || line.GetCurveParams3() is not { } data ||
                        data.StartPoint is not double[] start || data.EndPoint is not double[] end ||
                        DrawingAnnotationRules.ProjectPoint(start,matrix) is not double[] a ||
                        DrawingAnnotationRules.ProjectPoint(end,matrix) is not double[] b)
                    { low=double.NaN; break; }
                    low=Math.Min(low,Math.Min(a[axis],b[axis]));
                    high=Math.Max(high,Math.Max(a[axis],b[axis]));
                }
                if(high>low) limits.Add((low,high));
            }
            bevelLimits[(geometry,edge.Entity,axis)]=limits;
        }
        return limits.Any(p=>DrawingAnnotationRules.SameLinearExtent(p.Low,p.High,inner,outer,tolerance));
    }

    private bool ChamferNetWidth(ViewGeometry geometry,DrawingBounds body,bool horizontal,double start,double end,
        object[] attached=null)
    {
        var axis=horizontal ? 0 : 1;
        var low=horizontal ? body.Left : body.Bottom;
        var high=horizontal ? body.Right : body.Top;
        var tolerance=DrawingAnnotationRules.StationTolerance*geometry.Scale;
        if(!DrawingAnnotationRules.ChamferNetSpan(low,high,start,end,tolerance,true,true)) return false;
        var lines=geometry.Lines;
        bool Matches(double a,double b)=>Math.Abs(a-b)<=tolerance;
        // 无直接实体引用的导入尺寸，还必须存在完整的剩余直段。
        var inferred=attached==null || attached.All(a=>a is ISketchPoint or ISketchLine);
        if(inferred && !lines.Any(line=>line.Aligned(horizontal) &&
            DrawingAnnotationRules.SameLinearExtent(line.Start[axis],line.End[axis],start,end,tolerance))) return false;
        bool AtBevel(double inner,double outer)
        {
            if(Matches(inner,outer)) return true;
            foreach(var line in lines)
            {
                if(!(Matches(line.Start[axis],inner) || Matches(line.End[axis],inner)) || line.Length<=tolerance) continue;
                if(!BevelToOutline(geometry,line,axis,inner,outer,tolerance)) continue;
                if(inferred) return true;
                if(line.Entity is IEdge e && attached.Any(a=>ReferenceEquals(a,e) ||
                    a is IVertex && (ReferenceEquals(a,e.GetStartVertex()) || ReferenceEquals(a,e.GetEndVertex())))) return true;
            }
            return false;
        }
        return DrawingAnnotationRules.ChamferNetSpan(low,high,start,end,tolerance,AtBevel(start,low),AtBevel(end,high));
    }

    private IEnumerable<LinearSpan> ChamferNetDimensions(IView view,DrawingBounds body,LinearSpan[] dimensions)
    {
        if(!witnessGeometry.TryGetValue(view,out var geometry)) yield break;
        foreach(var group in dimensions.GroupBy(s=>s.Horizontal))
        {
            var low=group.Key ? body.Left : body.Bottom;
            var high=group.Key ? body.Right : body.Top;
            var tolerance=DrawingAnnotationRules.StationTolerance*geometry.Scale;
            var overall=group.Any(s=>DrawingAnnotationRules.SameLinearExtent(low,high,s.Start,s.End,tolerance) &&
                s.Dimension.ShowDimensionValue && !s.Dimension.GetOverride() &&
                EquivalentValue(audit?.Span(s.Dimension) ?? ReadValue(s.Dimension),(high-low)/geometry.Scale));
            foreach(var span in group)
            {
                if(!DrawingAnnotationRules.ChamferNetSpan(low,high,span.Start,span.End,tolerance,true,true) ||
                    wallDimensions.Contains(span.Dimension)) continue;
                var count=span.Annotation.GetAttachedEntityCount3();
                var refs=count==0 ? Array.Empty<object>() : span.Annotation.GetAttachedEntities3() as object[];
                if(refs==null || refs.Length!=count || count>0 && !StraightReferences(refs)) continue;
                var separate=group.Key && raisedProfiles.TryGetValue(view,out var p) &&
                    DrawingAnnotationRules.SameLinearExtent(span.Start,span.End,p.Left,p.Right,tolerance);
                if(separate || !ChamferNetWidth(geometry,body,group.Key,span.Start,span.End,refs)) continue;
                if(audit!=null ? PlainLinearCandidate(span.Dimension) :
                    DrawingAnnotationRules.SuppressChamferSpan(true,overall,CanReplacePlainDimension(span.Dimension),separate))
                    yield return span;
            }
        }
    }

    private void ArrangeLinearDimensions(IView view, Dictionary<IDisplayDimension,LinearSpan> ranges)
    {
        try
        {
            var body = projectionBodies.TryGetValue(view,out var measured) ? measured : DrawingBounds.Read(view).Inset(viewBorder);
            if (!body.Valid || view.ScaleDecimal <= 0) return;
            var dimensions = ReadProfileSpans(view,body,out var readings);
            var repaired = false;
            foreach (var span in dimensions) repaired |= RepairWallReferences(view,span);
            if (repaired) dimensions = ReadLinearSpans(view,null,out readings);
            // 先按同一轴全视图去重，再按尺寸所在边排布。不能因放到另一侧而保留同一范围两次。
            var unsupported = dimensions.Where(d => UnsupportedSketchSpan(view,body,d)).ToArray();
            if (unsupported.Length > 0)
            {
                foreach (var span in unsupported)
                {
                    PluginDiagnosticLog.Record("工程图草图定位",view.GetName2()+" · "+span.Dimension.GetNameForSelection()+
                        " · 水平 "+span.Horizontal+" · 范围 "+span.Start+".."+span.End+" · 附件 "+span.Annotation.GetAttachedEntityCount3());
                    HideDimension(span.Dimension);
                }
                dimensions = dimensions.Except(unsupported).ToArray();
                missingWitnessViews.Add(view.GetName2());
            }
            var reverse=RedundantHoleOffsets(view,dimensions);
            foreach(var span in reverse) HideDimension(span.Dimension);
            if(reverse.Length>0) dimensions=dimensions.Except(reverse).ToArray();
            var netWidths=ChamferNetDimensions(view,body,dimensions).ToArray();
            foreach(var span in netWidths) HideDimension(span.Dimension);
            if(netWidths.Length>0) dimensions=dimensions.Except(netWidths).ToArray();
            var repeated = DuplicateLinearDimensions(view,body,dimensions);
            foreach (var redundant in repeated) HideDimension(redundant.Dimension);
            foreach (var axis in dimensions.Except(repeated).GroupBy(dimension => dimension.Horizontal))
                HideRedundantOverallSegments(axis.ToList(), body);
            var visible=new List<LinearSpan>();
            foreach (var group in dimensions.GroupBy(dimension => (dimension.Horizontal, dimension.Side(body))))
            {
                var spans = group.Where(item => item.Annotation.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden)
                    .OrderBy(item => DistanceFromOutline(item, body)).ToList();
                for (var i = 0; i < spans.Count; i++)
                {
                    for (var j = i + 1; j < spans.Count; j++)
                    {
                        if (!DrawingAnnotationRules.StrictlyContainsDimension(spans[i].Start, spans[i].End,
                            spans[j].Start, spans[j].End, WitnessTolerance) ||
                            DistanceFromOutline(spans[i], body) >= DistanceFromOutline(spans[j], body) - EntityTolerance ||
                            !TrySwapOffset(spans[i], spans[j])) continue;
                        var former = spans[i];
                        spans[i] = spans[j];
                        spans[j] = former;
                    }
                }
                // 先把总尺寸置于外层。交换层级会移动首段，必须在此之后统一整链基线。
                visible.AddRange(spans);
                // 保存已核实的测量范围。避让结束后按最新显示位置对齐，无须再读一遍尺寸界线。
                foreach (var span in spans) ranges[span.Dimension]=span;
            }
            PlanViewChains(visible,body,readings,checkOnly:false);
            // V01 同基准多条尺寸叠在一条线上时，先分层，再统一进行引线避让。
            foreach(var group in visible.Where(s=>s.ChainAnchor==null)
                .GroupBy(s=>(s.Horizontal,High:s.Side(body))))
            {
                var axis=group.Key.Horizontal?1:0;
                var edge=group.Key.Horizontal ? (group.Key.High?body.Top:body.Bottom) : (group.Key.High?body.Right:body.Left);
                var sign=group.Key.High?1:-1;
                var row=group.Where(s=>sign*(s.Position[axis]-edge)>0).ToArray();
                if(row.Length<2 || !row.Any(s=>row.Any(t=>s!=t &&
                    DrawingAnnotationRules.LinearRailOverlap(s.Position[axis],s.Start,s.End,t.Position[axis],t.Start,t.End)))) continue;
                var layers=DrawingAnnotationRules.VisualLayers(row.Select(s=>(s.Start,s.End)).ToArray());
                var first=Math.Max(Offset,row.Min(s=>Math.Abs(s.Position[axis]-edge)));
                if(group.Key.Horizontal && group.Key.High &&
                    edge+first+layers.Max()*DrawingAnnotationRules.VisualRowStep>DrawingAnnotationRules.UpperRailLimit(sheetHeight))
                {
                    first=Offset;
                    var step=DrawingAnnotationRules.VisualRowStep;
                    var below=projectionBodies.Where(kv=>kv.Key!=view && kv.Value.Top<body.Bottom &&
                        kv.Value.Left<body.Right && kv.Value.Right>body.Left).Select(kv=>kv.Value.Top).DefaultIfEmpty(page.Bottom).Max();
                    foreach(var shortSpan in row.OrderBy(s=>s.Length))
                    {
                        if(row.Length<2 || edge+first+layers.Max()*step<=DrawingAnnotationRules.UpperRailLimit(sheetHeight)) break;
                        if(!PlainLinearCandidate(shortSpan.Dimension) || shortSpan.Length>=body.Width-WitnessTolerance) continue;
                        for(double y=body.Bottom-2*Offset;y>below+step;y-=step)
                        {
                            if(!CanPlace(shortSpan.Position[0],y) || visible.Any(o=>o!=shortSpan && o.Horizontal &&
                                Math.Abs(o.Position[1]-y)<step-DrawingAnnotationRules.AlignmentTolerance &&
                                !DrawingAnnotationRules.ShareLinearRail(shortSpan.Start,shortSpan.End,o.Start,o.End))) continue;
                            var target=(double[])shortSpan.Position.Clone();
                            target[1]=y;
                            if(!shortSpan.Annotation.SetPosition2(target[0],target[1],target[2])) break;
                            shortSpan.Position=target;
                            row=row.Where(s=>s!=shortSpan).ToArray();
                            layers=DrawingAnnotationRules.VisualLayers(row.Select(s=>(s.Start,s.End)).ToArray());
                            break;
                        }
                    }
                }
                for(int i=0;i<row.Length;i++)
                {
                    var s=row[i];
                    var to=edge+sign*(first+layers[i]*DrawingAnnotationRules.VisualRowStep);
                    if(Math.Abs(to-s.Position[axis])<=DrawingAnnotationRules.AlignmentTolerance) continue;
                    var p=(double[])s.Position.Clone();
                    p[axis]=to;
                    if(!CanPlace(p[0],p[1]) || !s.Annotation.SetPosition2(p[0],p[1],p[2])) continue;
                    s.Position=p;
                }
            }
        }
        catch (COMException error) { RecordNativeAnnotation("尺寸层级", view, error); }
    }

    internal void CheckLinearPlacement(IView view, string sheet, List<string> findings)
    {
        try { CheckLinearPlacementCore(view,sheet,findings); }
        catch (COMException error)
        {
            RecordNativeAnnotation("尺寸层级自检",view,error);
            findings.Add(sheet + " · 未能完整核对尺寸层级，请复核。");
        }
    }

    private void CheckLinearPlacementCore(IView view, string sheet, List<string> findings)
    {
        var body = projectionBodies.TryGetValue(view,out var measured) ? measured : DrawingBounds.Read(view).Inset(viewBorder);
        if (!body.Valid) return;
        var nested = false;
        var located=ReadProfileSpans(view,body,out var readings,findings,sheet);
        var scattered=PlanViewChains(located,body,readings,checkOnly:true);
        if (witnessGeometry.TryGetValue(view,out var shape) && view.GetBaseView()==null &&
            !Auxiliary(view) && view.GetSection()==null) SeedMainHeight(shape,located);
        var label = sheet + " · " + view.GetName2() + " · ";
        var duplicates = DuplicateLinearDimensions(view,body,located).Count > 0;
        if (view.GetSection()==null && view.GetDetail()==null)
            foreach (var span in located) ReadLocationOrigin(view,body,span,findings);
        foreach (var group in located.GroupBy(dimension => (dimension.Horizontal, dimension.Side(body))))
        {
            var spans = group.OrderBy(item => DistanceFromOutline(item, body)).ToArray();
            var outside=spans.Where(s=>DistanceFromOutline(s,body)>0).ToArray();
            var levels=DrawingAnnotationRules.VisualLayers(outside.Select(s=>(s.Start,s.End)).ToArray());
            if(outside.Length>=2 && Enumerable.Range(1,outside.Length-1).Any(i=>
            {
                var gap=DistanceFromOutline(outside[i],body)-DistanceFromOutline(outside[i-1],body);
                return levels[i]==levels[i-1] ? gap>DrawingAnnotationRules.AlignmentTolerance &&
                    gap<DrawingAnnotationRules.VisualRowStep : levels[i]==levels[i-1]+1 &&
                    DrawingAnnotationRules.IrregularGap(gap);
            })) findings.Add(label+"V01/V02 同侧尺寸未共线或层距不一致，请核对可用净空。");
            for (var first = 0; first < spans.Length; first++)
                for (var last = first + 1; last < spans.Length; last++)
                {
                    nested |= DrawingAnnotationRules.StrictlyContainsDimension(spans[first].Start, spans[first].End,
                        spans[last].Start, spans[last].End, WitnessTolerance) &&
                        DistanceFromOutline(spans[last], body) > DistanceFromOutline(spans[first], body) + EntityTolerance;
                }
        }
        CheckRaisedWidth(view,located,label,findings);
        if(ChamferNetDimensions(view,body,located).Any())
            findings.Add(label + DrawingAnnotationRules.ChamferNetFinding);
        foreach(var span in located.Where(s=>OverallWalls(view,s,out _,out _,out var detached) && detached))
            findings.Add(label+Millimetres(span.Length/view.ScaleDecimal)+" · "+DrawingAnnotationRules.OverallWitnessFinding);
        if (located.Any(s => DetachedWalls(view,s,out _,out _) || WitnessOutsideBody(s,body)))
            findings.Add(label + DrawingAnnotationRules.DetachedWitness);
        if (located.Any(d => UnsupportedSketchSpan(view,body,d)))
            findings.Add(label + DrawingAnnotationRules.MissingWitness);
        if (scattered) findings.Add(label+"请收拢同侧相邻尺寸，减少外侧占用。");
        if (SerialHoleSpans(view,body,located))
            findings.Add(label+"连续孔请用等距总跨度或同基准坐标，避免逐孔串标。");
        if (duplicates) findings.Add(label + "同一测量范围存在重复尺寸。");
        if (nested) findings.Add(label + "同侧嵌套尺寸建议短尺寸靠内、长尺寸靠外。");
    }

    // 原生孔距的尺寸界线可能只画在圆周以外，不能只从字框反推孔心。核对实际相接的孔中心，
    // 忽略分别从同一圆心基准向两边量取的对称定位和不同孔列中数值相同的孔距。
    private bool SerialHoleSpans(IView view,DrawingBounds body,LinearSpan[] located)
    {
        var dims=AuditDimensions(view);
        if (dims==null || dims.Length<2 || view.ReferencedDocument is not IPartDoc) return false;
        var matrix=view.ModelToViewTransform?.ArrayData as double[];
        if (matrix==null || matrix.Length<13 || matrix[12]<=0) return false;
        double[] Center(object reference)
        {
            if (reference is ICenterMark mark) return mark.GetPosition(0) as double[];
            if (reference is not IEdge edge || edge.GetCurve() is not ICurve c || !c.IsCircle() ||
                c.CircleParams is not double[] axis) return null;
            return DrawingAnnotationRules.ProjectPoint(axis,matrix);
        }
        var links=new List<(int Axis,double[] A,double[] B)>();
        foreach (var dim in dims)
        {
            var kind=audit.Kind(dim);
            if (kind is not (swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or
                swDimensionType_e.swVertLinearDimension) || audit.Prefix(dim).Length>0 ||
                audit.Annotation(dim)?.GetAttachedEntities3() is not object[] refs || refs.Length!=2) continue;
            var a=Center(refs[0]);
            if (a==null || a.Length<2) continue;
            var b=Center(refs[1]);
            if (b==null || b.Length<2) continue;
            var value=audit.Span(dim);
            for (var i=0;i<2;i++)
            {
                if (!(value>0) || !EquivalentValue(Math.Abs(a[i]-b[i])/matrix[12],value)) continue;
                var pair=a[i]<b[i] ? (A:a,B:b) : (A:b,B:a);
                bool Shared(double[] p,double[] q) => Close(p[0],q[0]) && Close(p[1],q[1]) &&
                    !(Close(p[0],body.X) && Close(p[1],body.Y));
                if (links.Any(l=>l.Axis==i && (Shared(l.B,pair.A) || Shared(l.A,pair.B)))) return true;
                links.Add((i,pair.A,pair.B));
            }
        }
        // 只在有足够相接的实测界线且直接引用未给出结论时，才复用当前配置的圆边证据。
        Anchor[] holes=null;
        foreach (var rail in located.Where(s=>string.IsNullOrWhiteSpace(audit.Prefix(s.Dimension)))
            .GroupBy(s=>(s.Horizontal,Side:s.Side(body))))
        {
            var sorted=rail.OrderBy(s=>s.Start).ThenBy(s=>s.End).ToArray();
            for (var i=0;i+2<sorted.Length;i++)
            {
                var first=sorted[i];
                var second=sorted[i+1];
                var third=sorted[i+2];
                if (!DrawingAnnotationRules.ChainNeighbors(first.Start,first.End,second.Start,second.End,EntityTolerance) ||
                    !DrawingAnnotationRules.ChainNeighbors(second.Start,second.End,third.Start,third.End,EntityTolerance)) continue;
                holes??=ProjectedEvidence(new ViewGeometry(view,viewBorder,dims)).Circles.Where(IsInternalCircle)
                    .GroupBy(h=>(Math.Round(h.X/EntityTolerance),Math.Round(h.Y/EntityTolerance))).Select(g=>g.First()).ToArray();
                var centers=holes.Where(h=>!(Close(h.X,body.X) && Close(h.Y,body.Y)))
                    .Select(h=>Coordinate(h,first.Horizontal)).ToArray();
                if (DrawingAnnotationRules.ConsecutiveHoleStations(new[]{first.Start,first.End,second.End,third.End},
                    centers,EntityTolerance)) return true;
            }
        }
        return false;
    }

    // 已有设计尺寸只收拢显示位置，不更换量取基准。总尺寸、跨段尺寸留在外层。
    private bool PlanViewChains(IEnumerable<LinearSpan> dimensions, DrawingBounds body, int readings, bool checkOnly)
    {
        // 各侧先取证，再统一决策，避免第一侧处理时还没发现末侧的链。
        var linked=DrawingAnnotationRules.LinkPerimeter(0,readings);
        var plans=new List<(LinearSpan[] Outside,LinearSpan[] Chain,int Cross)>();
        foreach(var group in dimensions.Where(s=>s.Horizontal ?
            s.Position[1]<body.Bottom || s.Position[1]>body.Top :
            s.Position[0]<body.Left || s.Position[0]>body.Right)
            .GroupBy(s=>(s.Horizontal,s.Side(body))))
        {
            var cross=group.Key.Horizontal ? 1 : 0;
            var outside=group.ToArray();
            linked |= DrawingAnnotationRules.PreferChain(outside.Length);
            if(outside.Length<DrawingAnnotationRules.ChainPair ||
                !outside.Any(a=>outside.Any(b=>DrawingAnnotationRules.ChainNeighbors(a.Start,a.End,b.Start,b.End,EntityTolerance)))) continue;
            var candidates = outside.Where(s=>!outside.Any(t=>DrawingAnnotationRules.StrictlyContainsDimension(
                s.Start,s.End,t.Start,t.End,WitnessTolerance)) && PlainLinearCandidate(s.Dimension))
                .OrderBy(s=>s.Start).ToArray();
            bool Adjacent(LinearSpan first,LinearSpan last) =>
                DrawingAnnotationRules.ChainNeighbors(first.Start,first.End,last.Start,last.End,EntityTolerance);
            for (var i=0; i<candidates.Length; i++)
            {
                var from=i;
                while (i+1<candidates.Length && Adjacent(candidates[i],candidates[i+1])) i++;
                if (from==i) continue;
                var chain=candidates.Skip(from).Take(i-from+1).ToArray();
                plans.Add((outside,chain,cross));
            }
        }
        foreach(var (outside,chain,cross) in plans)
        {
            if(!DrawingAnnotationRules.PreferSideChain(outside.Length,linked)) continue;
            var anchor=chain.OrderBy(s=>DistanceFromOutline(s,body)).First();
            var rail=anchor.Position[cross];
            if (chain.All(s=>Math.Abs(s.Position[cross]-rail)<=EntityTolerance) ||
                outside.Except(chain).Any(s=>Math.Abs(s.Position[cross]-rail)<Offset-EntityTolerance &&
                    s.End>chain[0].Start && s.Start<chain[chain.Length-1].End)) continue;
            if (checkOnly) return true;
            foreach (var span in chain) span.ChainAnchor=anchor.Dimension;
        }
        return false;
    }

    private void HideRedundantOverallSegments(List<LinearSpan> spans, DrawingBounds outline)
    {
        if (spans.Count < 3) return;
        var start = spans[0].Horizontal ? outline.Left : outline.Bottom;
        var end = spans[0].Horizontal ? outline.Right : outline.Top;
        if (!spans.Any(item => WitnessNear(item.Start, start) && WitnessNear(item.End, end))) return;
        var details = spans.Where(item => !(WitnessNear(item.Start, start) && WitnessNear(item.End, end))).ToArray();
        foreach (var inner in details.Where(item => WitnessNear(item.Start, start)))
        {
            foreach (var outer in details.Where(item => WitnessNear(item.End, end) && WitnessNear(item.Start, inner.End)))
            {
                var smaller = inner.Length < outer.Length ? inner : outer;
                var larger = inner.Length < outer.Length ? outer : inner;
                if (smaller.Length >= larger.Length - WitnessTolerance ||
                    DrawingAnnotationRules.HasSpecialHoleScope(DisplayText(larger.Dimension)) ||
                    wallDimensions.Contains(smaller.Dimension) || !CanReplacePlainDimension(smaller.Dimension) ||
                    details.Any(other => !ReferenceEquals(other, smaller) && !ReferenceEquals(other, larger)
                        && (WitnessNear(other.Start, smaller.Start) && WitnessNear(other.End, smaller.End) ||
                            other.Start > smaller.Start + WitnessTolerance && other.End < smaller.End - WitnessTolerance)))
                    continue;
                HideDimension(smaller.Dimension);
                return;
            }
        }
    }

    private bool TrySwapOffset(LinearSpan inner, LinearSpan outer)
    {
        var index = inner.Horizontal ? 1 : 0;
        var first = (double[])inner.Position.Clone();
        var second = (double[])outer.Position.Clone();
        first[index] = outer.Position[index];
        second[index] = inner.Position[index];
        if (!CanPlace(first[0], first[1]) || !CanPlace(second[0], second[1]) ||
            !inner.Annotation.SetPosition2(first[0], first[1], first[2])) return false;
        if (!outer.Annotation.SetPosition2(second[0], second[1], second[2]))
        {
            inner.Annotation.SetPosition2(inner.Position[0], inner.Position[1], inner.Position[2]);
            return false;
        }
        inner.Position = first;
        outer.Position = second;
        return true;
    }

    private LinearSpan[] ReadLinearSpans(IView view,IDisplayDimension[] known=null) =>
        ReadLinearSpans(view,known,out _,trackRails:false);

    private LinearSpan[] ReadLinearSpans(IView view,IDisplayDimension[] known,out int readings,
        List<LinearSpan> displayedDiameters=null,bool trackRails=true)
    {
        readings=0;
        var rails=new Dictionary<(int Type,double Rail),int>();
        var scale = audit?.Scale(view) ?? view.ScaleDecimal;
        if (scale <= 0) return Array.Empty<LinearSpan>();
        var spans = new List<LinearSpan>();
        foreach (var dimension in (known ?? AuditDimensions(view) ?? Dimensions(view)).Take(240))
        {
            var type = audit?.Kind(dimension) ?? (swDimensionType_e)dimension.Type2;
            if (type is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension)
            {
                if(!trackRails) continue;
                var a=audit==null ? dimension.GetAnnotation() as IAnnotation : audit.Annotation(dimension);
                if(a!=null && (audit!=null || a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden) &&
                    !(audit?.Dangling(a) ?? a.IsDangling()) && a.GetPosition() is double[] p && p.Length>=2)
                {
                    var key=((int)type,Math.Round(p[type==swDimensionType_e.swHorOrdinateDimension ? 1 : 0]/EntityTolerance));
                    rails.TryGetValue(key,out int count);
                    readings=Math.Max(readings,rails[key]=count+1);
                }
                continue;
            }
            var nativeDiameter=displayedDiameters!=null && type==swDimensionType_e.swDiameterDimension && dimension.DisplayAsLinear;
            if (!nativeDiameter && type != swDimensionType_e.swLinearDimension && type != swDimensionType_e.swHorLinearDimension &&
                type != swDimensionType_e.swVertLinearDimension) continue;
            var annotation = audit != null ? audit.Annotation(dimension) : dimension.GetAnnotation() as IAnnotation;
            if (annotation == null || (audit?.Dangling(annotation) ?? annotation.IsDangling()) ||
                audit == null && annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            var length = (audit == null ? ReadValue(dimension) : audit.Span(dimension))*scale;
            if (length <= WitnessTolerance || double.IsNaN(length)) continue;
            double[] position;
            double[][] lines;
            if (audit != null && audit.Witnesses.TryGetValue(dimension,out var display))
                (position,lines) = display;
            else
            {
                position = annotation.GetPosition() as double[];
                if (position == null || position.Length < 3 || dimension.GetDisplayData() is not IDisplayData data) continue;
                lines = DisplaySegments(data);
            }
            foreach (var horizontal in new[] { true, false })
            {
                if (!nativeDiameter && type != swDimensionType_e.swLinearDimension && type != (horizontal
                    ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension)) continue;
                if (TryReadWitnessRange(lines, horizontal, position, length, out var start, out var end))
                {
                    (nativeDiameter?displayedDiameters:spans).Add(new LinearSpan(dimension, annotation, horizontal, position, start, end)
                        { WitnessLines = lines });
                    break;
                }
            }
        }
        return spans.ToArray();
    }

    private static double[][] DisplaySegments(IDisplayData data) =>
        Enumerable.Range(0,Math.Min(data.GetLineCount(),32))
            .Select(i=>data.GetLineAtIndex3(i) as double[]).Where(line=>line?.Length>=10).ToArray();

    private static bool TryReadWitnessRange(double[][] lines, bool horizontal, double[] position,
        double expected, out double start, out double end)
    {
        start = end = 0;
        var axis = horizontal ? 0 : 1;
        var cross = 1 - axis;
        var near = new List<double>();
        foreach (var line in lines)
        {
            var index = line.Length - 6;
            var target = line[index + axis];
            if (Math.Abs(target - line[index + axis + 3]) > EntityTolerance) continue;
            var a = line[index + cross];
            var b = line[index + cross + 3];
            var marker = position[cross];
            if (marker < Math.Min(a, b) - Offset || marker > Math.Max(a, b) + Offset) continue;
            if (near.All(current => !WitnessNear(current, target))) near.Add(target);
        }
        if (near.Count < 2) return false;
        start = near.Min();
        end = near.Max();
        return Math.Abs(end - start - expected) <= WitnessTolerance;
    }

    private static double DistanceFromOutline(LinearSpan item, DrawingBounds body) => item.Horizontal
        ? Math.Min(Math.Abs(item.Position[1] - body.Bottom), Math.Abs(item.Position[1] - body.Top))
        : Math.Min(Math.Abs(item.Position[0] - body.Left), Math.Abs(item.Position[0] - body.Right));

    private static bool WitnessNear(double first, double second) => Math.Abs(first - second) <= WitnessTolerance;

    // 同数值、不同特征不能相互替代。仅合并同一对引用，或可复核的同一外形/台肩。
    private HashSet<LinearSpan> DuplicateLinearDimensions(IView view, DrawingBounds body, LinearSpan[] dimensions)
    {
        var repeated = new HashSet<LinearSpan>();
        var tolerance = Math.Min(EntityTolerance,DrawingAnnotationRules.StationTolerance * view.ScaleDecimal);
        foreach (var axis in dimensions.GroupBy(d => d.Horizontal))
        {
            var spans = axis.OrderBy(d => DistanceFromOutline(d,body)).ToArray();
            var low=axis.Key ? body.Left : body.Bottom;
            var high=axis.Key ? body.Right : body.Top;
            var halves=spans.Where(s=>DrawingAnnotationRules.RedundantHalfWidth(low,high,s.Start,s.End,EntityTolerance)).ToArray();
            if(halves.Length>0 && spans.Any(s=>DrawingAnnotationRules.SameLinearExtent(low,high,s.Start,s.End,EntityTolerance) &&
                !s.Dimension.GetOverride() && s.Dimension.ShowDimensionValue) &&
                HasFullAxis(view,!axis.Key,(low+high)/2))
                foreach(var half in halves)
                    if(!wallDimensions.Contains(half.Dimension) && PlainLinearCandidate(half.Dimension) &&
                        (ContourReferences(half.Annotation) || half.Annotation.GetAttachedEntityCount3()==0))
                        repeated.Add(half);
            for (var i = 0; i < spans.Length; i++)
            {
                var a = spans[i];
                if (repeated.Contains(a)) continue;
                for (var j = i+1; j < spans.Length; j++)
                {
                    var b = spans[j];
                    if (repeated.Contains(b) || ReferenceEquals(a.Dimension,b.Dimension) ||
                        !DrawingAnnotationRules.SameLinearExtent(a.Start,a.End,b.Start,b.End,tolerance) ||
                        !EquivalentValue(audit?.Span(a.Dimension) ?? ReadValue(a.Dimension),
                            audit?.Span(b.Dimension) ?? ReadValue(b.Dimension)) ||
                        !SameLinearFeature(view,body,a,b)) continue;
                    bool Removable(LinearSpan d) => !wallDimensions.Contains(d.Dimension) &&
                        PlainLinearCandidate(d.Dimension);
                    // 同一范围优先保留真实引用。两个均可替换时，舍去无图纸附着对象的那一个。
                    if (a.Annotation.GetAttachedEntityCount3()==0 && b.Annotation.GetAttachedEntityCount3()>=2 && Removable(a))
                    {
                        repeated.Add(a);
                        break;
                    }
                    if (Removable(b)) repeated.Add(b);
                    else if (Removable(a))
                    {
                        repeated.Add(a);
                        break;
                    }
                }
            }
        }
        return repeated;
    }

    private bool SameLinearFeature(IView view, DrawingBounds body, LinearSpan a, LinearSpan b)
    {
        if (a.Dimension.GetOverride() || b.Dimension.GetOverride() || !a.Dimension.ShowDimensionValue ||
            !b.Dimension.ShowDimensionValue || a.Dimension.IsHoleCallout() || b.Dimension.IsHoleCallout()) return false;
        // HS13 即使界线与读数完全相同，限定销孔的尺寸也不能替代普通尺寸（反之亦然）。
        bool Scoped(LinearSpan span) => DrawingAnnotationRules.HasSpecialHoleScope(
            audit == null ? DisplayText(span.Dimension) : CheckedText(span.Dimension));
        if (Scoped(a) || Scoped(b) || audit==null &&
            CanReplacePlainDimension(a.Dimension)!=CanReplacePlainDimension(b.Dimension)) return false;
        var first = a.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
        var second = b.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
        if (first.Any(e => e == null) || second.Any(e => e == null)) return false;
        if (first.Length>0 && first.Length == second.Length && first.All(e => second.Contains(e)) && second.All(e => first.Contains(e))) return true;
        bool Matches(double left,double right) =>
            DrawingAnnotationRules.SameLinearExtent(a.Start,a.End,left,right,EntityTolerance);
        var overall = a.Horizontal ? Matches(body.Left,body.Right) : Matches(body.Bottom,body.Top);
        // 导入的普通模型尺寸可能没有图纸级附着对象。此时要求另一个尺寸的两端均有
        // 实体见证，且两者的真实量值与投影界线同时一致，避免把不同位置的等值尺寸合并。
        if ((first.Length==0) != (second.Length==0))
        {
            var attached=first.Length==0 ? second : first;
            if (attached.Length!=2 || !PlainLinearCandidate(first.Length==0 ? a.Dimension : b.Dimension)) return false;
            if (overall && StraightReferences(attached)) return true;
            if (attached[0] is IEdge one && attached[1] is IEdge two &&
                one.GetCurve() is ICurve c1 && c1.IsCircle() && two.GetCurve() is ICurve c2 && c2.IsCircle() &&
                c1.CircleParams is double[] p && c2.CircleParams is double[] q && SameAxis(p,q) &&
                EquivalentValue(AxisDistance(p,q),(a.End-a.Start)/view.ScaleDecimal)) return true;
            return false;
        }
        if (!StraightReferences(first) || !StraightReferences(second)) return false;
        if (overall) return true;
        return raisedProfiles.TryGetValue(view,out var profile) &&
            (a.Horizontal ? Matches(profile.Left,profile.Right) : Matches(body.Bottom,profile.Shoulder));
    }

    internal sealed class LinearSpan
    {
        internal LinearSpan(IDisplayDimension dimension, IAnnotation annotation, bool horizontal,
            double[] position, double start, double end)
        {
            Dimension = dimension;
            Annotation = annotation;
            Horizontal = horizontal;
            Position = position;
            Start = start;
            End = end;
        }

        internal IDisplayDimension Dimension { get; }
        internal double[][] WitnessLines { get; set; } = Array.Empty<double[]>();
        internal IDisplayDimension ChainAnchor { get; set; }
        internal IAnnotation Annotation { get; }
        internal bool Horizontal { get; }
        internal double[] Position { get; set; }
        internal double Start { get; }
        internal double End { get; }
        internal double Length => End - Start;
        internal bool Side(DrawingBounds body) => Horizontal ? Position[1] >= body.Y : Position[0] >= body.X;
    }
}
