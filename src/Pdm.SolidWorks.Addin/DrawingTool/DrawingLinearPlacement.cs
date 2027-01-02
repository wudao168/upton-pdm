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
    private ViewGeometry[] machiningViews=Array.Empty<ViewGeometry>();

    // D58～D62 在视图内部同样核对两界线。普通圆柱剪影可由同一段圆柱两端的圆边证明。
    private bool SupportedDiameter(IView view,LinearSpan span)
    {
        if(!witnessGeometry.TryGetValue(view,out var g)) return false;
        int i=span.Horizontal?0:1,j=1-i;
        var gap=WitnessGap();
        bool Reaches(double at,double start,double end)=>span.WitnessLines.Any(line=>{
            int k=line.Length-6;
            return Math.Abs(line[k+i+3]-at)<=EntityTolerance &&
                DrawingAnnotationRules.WitnessReachesEdge(at,line[k+i],line[k+j],line[k+j+3],start,end,gap);
        });
        var pair=audit?.Attached(span.Annotation) ?? span.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
        // D185～D189 SW 的轴向圆边直径也可能返回线性类型。必须同时验证圆边本体和实测两端。
        if(pair.Length==1 && pair[0] is IEdge edge && !span.Dimension.IsHoleCallout() &&
            !span.Dimension.GetOverride() && span.Dimension.ShowDimensionValue &&
            g.Rims.Concat(g.EndArcs).Any(r=>Equals(r.Entity,edge) && EquivalentValue(r.Diameter,span.CapturedSpan) &&
                AxialProjection(view,r.Axis,out var h,out var center) && h!=span.Horizontal &&
                DrawingAnnotationRules.MeasuredExtremes(span.Start,span.End,center-r.Diameter*g.Scale/2,
                    center+r.Diameter*g.Scale/2,g.Scale) && (ShaftRim(r) ||
                AdjacentFaces(edge).Any(f=>!f.FaceInSurfaceSense() && f.GetSurface() is ISurface s && s.IsCone())))) return true;
        var edges=g.Lines.Where(e=>e.Aligned(!span.Horizontal) && e.Length>EntityTolerance && pair.Contains(e.Entity)).ToArray();
        foreach(var a in edges.Where(e=>Math.Abs(e.Start[i]-span.Start)<=EntityTolerance))
        foreach(var b in edges.Where(e=>Math.Abs(e.Start[i]-span.End)<=EntityTolerance))
        {
            var lo=Math.Max(Math.Min(a.Start[j],a.End[j]),Math.Min(b.Start[j],b.End[j]));
            var hi=Math.Min(Math.Max(a.Start[j],a.End[j]),Math.Max(b.Start[j],b.End[j]));
            if(DrawingAnnotationRules.SupportsBoreWalls(Reaches(span.Start,lo,hi),Reaches(span.End,lo,hi),hi-lo,EntityTolerance) &&
                AdjacentFaces(a.Entity).Intersect(AdjacentFaces(b.Entity)).Any(f=>(f.GetSurface() as ISurface)?.IsCylinder()==true)) return true;
        }
        var rims=g.Rims.Where(r=>Math.Abs((i==0?r.X:r.Y)-(span.Start+span.End)/2)<=EntityTolerance &&
            EquivalentValue(r.Diameter,span.CapturedSpan)).ToArray();
        // D147～154 导入的外径引用常是源草图圆。必须是实际外圆柱的设计来源，且两条界线都起于该段。
        if(rims.Length>0 && pair.Length>0 && !span.Dimension.IsHoleCallout() && span.Dimension.ShowDimensionValue &&
            !(audit?.Overridden(span.Dimension)??span.Dimension.GetOverride()))
        {
            var sketch=DisplayFeature(view,span.Dimension);
            bool Starts(double at,double lo,double hi)=>span.WitnessLines.Any(line=>{
                int k=line.Length-6;
                return k>=0 && WitnessNear(line[k+i],at) && WitnessNear(line[k+3+i],at) &&
                    DrawingAnnotationRules.WitnessStartsAt(span.Position[j],line[k+j],line[k+j+3],lo,hi,gap);
            });
            foreach(var rim in rims.Where(ExteriorCylinderRim))
            foreach(var face in AdjacentFaces(rim.Entity))
            {
                if(face.FaceInSurfaceSense() || face.GetSurface() is not ISurface surface || !surface.IsCylinder() ||
                    surface.CylinderParams is not double[] c || !SameAxis(c,rim.Axis) ||
                    !EquivalentValue(2*c[6],rim.Diameter)) continue;
                var direct=pair.Contains(rim.Entity) || pair.Contains(face) ||
                    pair.Any(item=>SketchCircleReference(item) is double[] circle &&
                        SameAxis(circle,c) && EquivalentValue(2*circle[6],span.CapturedSpan) &&
                        CircleEdges(face).Any(e=>DrawingAnnotationRules.SameOpening(e.Circle,circle)));
                if(!direct && (sketch==null || face.GetFeature() is not IFeature owner ||
                    !(owner.GetParents() as object[] ?? Array.Empty<object>()).OfType<IFeature>().Any(f=>f.Name==sketch.Name))) continue;
                var matrix=Frame(view).Matrix;
                if(!ProfileEnds(rims,face,j==0,(span.Start+span.End)/2,span.CapturedSpan,g.Scale,matrix,out var first,out var last)) continue;
                bool Supported()=>Starts(span.Start,first,last) && Starts(span.End,first,last);
                if(Supported()) return true;
                // 原生外径沿未倒角前的母线引出时，须核实紧邻同轴的缩径倒角与真实端面。
                // 仍取原圆柱直径和两侧箭尖，不以倒角端圆量外径。
                foreach(var end in CircleEdges(face))
                foreach(var cone in AdjacentFaces(end.Edge).Where(f=>f.GetSurface() is ISurface sf && sf.IsCone()))
                foreach(var tip in CircleEdges(cone))
                {
                    if(!SameAxis(tip.Circle,c) || tip.Circle[6]>=c[6] ||
                        !EquivalentValue(AxisDistance(end.Circle,tip.Circle),c[6]-tip.Circle[6]) ||
                        !AdjacentFaces(tip.Edge).Any(f=>IsPerpendicularPlane(f,c))) continue;
                    var point=DrawingAnnotationRules.ProjectPoint(tip.Circle,matrix);
                    if(point==null) continue;
                    first=Math.Min(first,point[j]);
                    last=Math.Max(last,point[j]);
                }
                if(Supported()) return true;
                PluginDiagnosticLog.Record("D154 外径界线",view.GetName2()+" · "+Millimetres(span.CapturedSpan)+
                    " · "+first+" / "+last+" · 间隙 "+gap);
            }
        }
        foreach(var a in rims.Where(r=>pair.Contains(r.Entity)))
        foreach(var b in rims.Where(r=>!Equals(r.Entity,a.Entity) && SameAxis(r.Axis,a.Axis)))
        {
            double lo=j==0?a.X:a.Y,hi=j==0?b.X:b.Y;
            if(DrawingAnnotationRules.SupportsBoreWalls(Reaches(span.Start,lo,hi),Reaches(span.End,lo,hi),
                Math.Abs(hi-lo),EntityTolerance) && AdjacentFaces(a.Entity).Intersect(AdjacentFaces(b.Entity))
                .Any(f=>(f.GetSurface() as ISurface)?.IsCylinder()==true)) return true;
        }
        return false;
    }

    private bool HasRoundReplacement(IView view,LinearSpan span)
    {
        var source=span.Dimension;
        if(!PlainDiameter(source)) return false;
        var entities=span.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
        var axes=entities.Select(e=>e is IEdge edge && edge.GetCurve() is ICurve curve && curve.IsCircle()
            ? curve.CircleParams as double[] : SketchCircleReference(e)).Where(a=>a?.Length>=7).ToArray();
        var sketch=DisplayFeature(view,source);
        bool DrivenBySketch(IFace2 wall)
        {
            if(sketch==null || wall.GetFeature() is not IFeature cut) return false;
            if(sketch.GetOwnerFeature() is IFeature owner && owner.Name==cut.Name) return true;
            return (cut.GetParents() as object[]??Array.Empty<object>()).OfType<IFeature>().Any(f=>f.Name==sketch.Name);
        }
        // 先查当前几何快照的同径圆，避免为无关视图重复查询模型、配置和孔壁。
        foreach(var g in machiningViews)
        {
            if(g.View==view || !g.Circles.Any(c=>EquivalentValue(c.Diameter,span.CapturedSpan)) ||
                g.View.ReferencedConfiguration!=view.ReferencedConfiguration ||
                !Equals(g.View.ReferencedDocument,view.ReferencedDocument)) continue;
            var rims=g.Circles.Where(c=>EquivalentValue(c.Diameter,span.CapturedSpan) &&
                (RefersToHole(source,new[]{c}) || axes.Any(axis=>SameAxis(axis,c.Axis) &&
                EquivalentValue(axis[6]*2,c.Diameter) && g.OpeningFor(c).Wall is IFace2 wall &&
                (DrivenBySketch(wall) || CircleEdges(wall).Any(e=>DrawingAnnotationRules.SameOpening(e.Circle,axis)))))).ToArray();
            if(rims.Length==0) continue;
            if(Dimensions(g.View).Any(d=>d.Type2==(int)swDimensionType_e.swDiameterDimension && !d.DisplayAsLinear &&
                !d.GetOverride() && d.ShowDimensionValue && d.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && RefersToHole(d,rims))) return true;
            if(rims.Length!=1) continue;
            var rim=rims[0];
            double x=rim.X<g.Bounds.X?g.Bounds.Left-Offset:g.Bounds.Right+Offset;
            double y=rim.Y<g.Bounds.Y?g.Bounds.Bottom-Offset:g.Bounds.Top+Offset;
            if(CanPlace(x,y) && TryCreate(g,rim.Entity,null,rim.Diameter,swDimensionType_e.swDiameterDimension,
                ()=>document.AddDiameterDimension2(x,y,0) as IDisplayDimension,
                verify:d=>!d.DisplayAsLinear && RefersToHole(d,rims))) return true;
        }
        return false;
    }
    private readonly HashSet<string> missingWitnessViews = new();
    internal void ReportHiddenSketchDimensions(List<string> findings)
    {
        findings.AddRange(unprojectedChainReferences);
        foreach (var name in incompleteBores)
            findings.Add(name + " · " + DrawingAnnotationRules.IncompleteBoreFinding);
        foreach (var name in missingWitnessViews)
            findings.Add(name + " · 部分尺寸的界线或轮廓依据待核对，请检查实体及定位。");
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
    private readonly Dictionary<IView,LinearSpan[]> displayLinear=new();
    private LinearSpan[] ReadProfileSpans(IView view,DrawingBounds body,out int readings,List<string> findings=null,string sheet=null)
    {
        var diameters=new List<LinearSpan>();
        var tipsOnly=new List<LinearSpan>();
        var spans=ReadLinearSpans(view,null,out readings,diameters,layoutOnly:tipsOnly);
        if(diameters.Count+tipsOnly.Count>0) displayLinear[view]=diameters.Concat(tipsOnly).ToArray();
        else displayLinear.Remove(view);
        if(spans.Length==0 && diameters.Count==0) return spans;
        if(audit!=null && findings==null) return spans;
        bool? skip=null;
        var removed=new HashSet<LinearSpan>();
        foreach(var s in spans.Concat(diameters))
        {
            var low=s.Horizontal?body.Left:body.Bottom;
            var high=s.Horizontal?body.Right:body.Top;
            var outside=DrawingAnnotationRules.OutsideProfile(low,high,s.Start,s.End,EntityTolerance);
            var diameter=diameters.Contains(s) || DrawingAnnotationRules.DiameterPrefix(audit?.Prefix(s.Dimension) ??
                s.Dimension.GetText(TextPrefix));
            var inside=!outside && !WitnessOutsideBody(s,body,both:true);
            if(inside && !diameter) continue;
            if(!diameter && outside && !DrawingAnnotationRules.BeyondBothEnds(low,high,s.Start,s.End,
                s.CapturedSpan,s.CapturedScale,EntityTolerance)) continue;
            skip ??= view.GetDetail()!=null || view.GetSection()!=null || Auxiliary(view) || view.IsBroken() || view.IsCropped();
            if(skip.Value) return spans;
            if(inside && SupportedDiameter(view,s)) continue;
            if(diameter && findings==null)
            {
                var covered=HasRoundReplacement(view,s);
                PluginDiagnosticLog.Record("直径实体关联",view.GetName2()+" · "+s.Dimension.GetNameForSelection()+
                    " · 已有同孔真形 "+covered+" · 允许归并 "+PlainDiameter(s.Dimension));
                if(covered && PlainDiameter(s.Dimension))
                {
                    HideDimension(s.Dimension);
                    removed.Add(s);
                    continue;
                }
                if(inside) { incompleteBores.Add(view.GetName2()); continue; }
            }
            if(findings!=null)
            {
                findings.Add(sheet+" · "+view.GetName2()+" · "+Millimetres(s.Length/s.CapturedScale)+" · "+
                    (diameter?DrawingAnnotationRules.IncompleteBoreFinding:DrawingAnnotationRules.DetachedWitness));
                continue;
            }
            if(diameter) incompleteBores.Add(view.GetName2());
            // 仅凭界线超出轮廓不能证明错引。没有已核实的替代直径时保留该读数。
            if(!diameter) missingWitnessViews.Add(view.GetName2());
            PluginDiagnosticLog.Record("尺寸界线待核",view.GetName2()+" · "+s.Dimension.GetNameForSelection()+" · 保留原标");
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
        IDisplayDimension verified=null;
        bool Replace(object one,object two)=>TryCreate(geometry,one,two,span.Length/geometry.Scale,type,
            () => (span.Horizontal ? document.AddHorizontalDimension2(x,y,0) : document.AddVerticalDimension2(x,y,0)) as IDisplayDimension,

            verify: d => !d.GetOverride() && ReadLinearSpans(view,new[]{d}).Any(s =>
                s.Horizontal==span.Horizontal && Math.Abs(s.Start-span.Start)<=EntityTolerance &&
                Math.Abs(s.End-span.End)<=EntityTolerance && s.Annotation.GetAttachedEntityCount3()==2 &&
                (overall ? OverallWalls(view,s,out _,out _,out var off) && !off : !DetachedWalls(view,s,out _,out _))) &&
                (verified=d)!=null);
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
        if(overall && verified!=null && retainedSpans.Count>0)
        {
            var previous=span.Dimension.GetNameForSelection();
            for(var n=0;n<retainedSpans.Count;n++)
            {
                var kept=retainedSpans[n];
                if(kept.View==view.GetName2() && kept.Dimension==previous &&
                    Math.Abs(kept.Length-span.CapturedSpan)<=DrawingAnnotationRules.StationTolerance)
                    retainedSpans[n]=(kept.View,verified.GetNameForSelection(),kept.Length);
            }
        }
        HideDimension(span.Dimension);
        return true;
    }

    // 正视图可能只看到平行的倒角边线。仅用本视图的模型边及相邻倒角面核实其投影，
    // 不把图纸上恰好相差一个倒角量的孔距、槽宽或台肩当成倒角退距。
    private readonly Dictionary<(ViewGeometry View,object Edge,int Axis),List<(double Low,double High)>> bevelLimits=new();

    private List<(double Low,double High)> BevelLimits(ViewGeometry geometry,ProjectedEdge edge,int axis)
    {
        if (!bevelLimits.TryGetValue((geometry,edge.Entity,axis),out var limits))
        {
            limits=new();
            foreach(var face in AdjacentFaces(edge.Entity))
            {
                if(face.GetFeature() is not IFeature owner || owner.GetTypeName2()!="Chamfer" ||
                    face.GetSurface() is not ISurface surface) continue;
                var matrix=geometry.View.ModelToViewTransform?.ArrayData as double[];
                if(surface.IsCone())
                {
                    var rings=ConeFaceRims(face);
                    if(rings.Small!=null && AxialProjection(geometry.View,rings.Small,out var h,out _) && h==(axis==0) &&
                        DrawingAnnotationRules.ProjectPoint(rings.Small,matrix) is double[] p &&
                        DrawingAnnotationRules.ProjectPoint(rings.Large,matrix) is double[] q)
                        limits.Add((Math.Min(p[axis],q[axis]),Math.Max(p[axis],q[axis])));
                    continue;
                }
                if(!surface.IsPlane() || face.GetEdges() is not object[] boundaries) continue;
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
        return limits;
    }

    private bool BevelToOutline(ViewGeometry geometry,ProjectedEdge edge,int axis,double inner,double outer,double tolerance) =>
        BevelLimits(geometry,edge,axis).Any(p=>DrawingAnnotationRules.SameLinearExtent(p.Low,p.High,inner,outer,tolerance));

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
        var frame=view.ModelToViewTransform?.ArrayData as double[];
        foreach(var group in dimensions.GroupBy(s=>s.Horizontal))
        {
            var low=group.Key ? body.Left : body.Bottom;
            var high=group.Key ? body.Right : body.Top;
            var tolerance=DrawingAnnotationRules.StationTolerance*geometry.Scale;
            var candidates=group.Where(span=>!wallDimensions.Contains(span.Dimension) &&
                DrawingAnnotationRules.ChamferNetSpan(low,high,span.Start,span.End,tolerance,true,true)).ToArray();
            if(candidates.Length==0) continue;
            var axis=group.Key?0:1;
            var measured=SolidExtent(view,frame,axis,out var start,out var end);
            if(measured) { low=start; high=end; }
            var extent=group.Key ? new DrawingBounds(low,body.Bottom,high,body.Top) :
                new DrawingBounds(body.Left,low,body.Right,high);
            bool? overall=group.Any(s=>DrawingAnnotationRules.SameLinearExtent(low,high,s.Start,s.End,tolerance) &&
                s.Dimension.ShowDimensionValue && !s.Dimension.GetOverride() &&
                EquivalentValue(audit?.Span(s.Dimension) ?? ReadValue(s.Dimension),(high-low)/geometry.Scale)) ? true : null;
            foreach(var span in candidates)
            {
                var count=span.Annotation.GetAttachedEntityCount3();
                var refs=count==0 ? Array.Empty<object>() :
                    audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
                if(refs==null || refs.Length!=count || count>0 && !StraightReferences(refs)) continue;
                var separate=group.Key && raisedProfiles.TryGetValue(view,out var p) &&
                    DrawingAnnotationRules.SameLinearExtent(span.Start,span.End,p.Left,p.Right,tolerance);
                if(separate || !ChamferNetWidth(geometry,extent,group.Key,span.Start,span.End,refs)) continue;
                if(audit==null && overall==null)
                    overall=measured && HasOverallInOtherProjection(view,frame,axis,start,end);
                if(audit!=null ? PlainLinearCandidate(span.Dimension) :
                    DrawingAnnotationRules.SuppressChamferSpan(true,overall==true,CanReplacePlainDimension(span.Dimension),separate))
                    yield return span;
            }
        }
    }

    // 总尺寸可以位于另一幅正投影。将实际实体极值换算到目标视图，再核对尺寸的两端关联。
    private bool HasOverallInOtherProjection(IView source,double[] frame,int axis,double start,double end)
    {
        var model=source.ReferencedDocument;
        var config=source.ReferencedConfiguration;
        foreach(var other in new[]{layoutFront,layoutSide,layoutTop})
        {
            if(other==null || other.View==source || other.View.IsBroken() || other.View.IsCropped() ||
                other.View.ReferencedConfiguration!=config || !Equals(other.View.ReferencedDocument,model) ||
                other.View.ModelToViewTransform?.ArrayData is not double[] target ||
                !DrawingAnnotationRules.ProjectLinearStations(frame,target,axis,start,end,
                    out var index,out var first,out var last)) continue;
            var tol=DrawingAnnotationRules.StationTolerance*other.View.ScaleDecimal;
            foreach(var span in ReadLinearSpans(other.View))
            {
                if(span.Horizontal!=(index==0) || !span.Dimension.ShowDimensionValue ||
                    span.Dimension.GetOverride() || span.Dimension.IsHoleCallout() ||
                    !DrawingAnnotationRules.SameLinearExtent(first,last,span.Start,span.End,tol) ||
                    Math.Abs(span.CapturedSpan*span.CapturedScale-(last-first))>tol) continue;
                if(span.Annotation.GetAttachedEntities3() is object[] {Length:2} refs)
                {
                    var a=ChamferReferenceStation(refs[0],target,index,tol);
                    var b=ChamferReferenceStation(refs[1],target,index,tol);
                    if(a.HasValue && b.HasValue &&
                        DrawingAnnotationRules.SameLinearExtent(first,last,a.Value,b.Value,tol)) return true;
                }
            }
        }
        return false;
    }

    // D165～166、D170 仅改变普通标注的所在侧，后续仍由模板间距和统一排版处理。
    private void ReviewFeatureSides(IView view,DrawingBounds body,IEnumerable<LinearSpan> ordinary,
        List<string> findings=null)
    {
        if(!witnessGeometry.TryGetValue(view,out var g) || view.GetSection()!=null || view.GetDetail()!=null ||
            view.IsBroken() || view.IsCropped()) return;
        var inspect=findings!=null;
        var label=view.GetName2()+" · ";
        var rails=ordinary.Where(r=>r.Outside(body)).ToList();
        var diameters=displayLinear.TryGetValue(view,out var linear)?linear.Where(s=>
            (audit?.Kind(s.Dimension) ?? (swDimensionType_e)s.Dimension.Type2)==swDimensionType_e.swDiameterDimension &&
            s.Outside(body) && s.CapturedSpan>0 && s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            .ToArray():Array.Empty<LinearSpan>();
        rails.AddRange(diameters);
        bool Change(LinearSpan s,bool high)
        {
            int j=s.Horizontal?1:0;
            var edge=high?(s.Horizontal?body.Top:body.Right):(s.Horizontal?body.Bottom:body.Left);
            var other=rails.Where(r=>r!=s && r.Horizontal==s.Horizontal && r.Side(body)==high &&
                r.Start<s.End+WitnessTolerance && r.End>s.Start-WitnessTolerance).ToArray();
            if(other.Any(r=>r.ChainAnchor!=null)) return false;
            var p=(double[])s.Position.Clone();
            p[j]=edge+(high?1:-1)*(pitch.First+other.Length*pitch.Step);
            if(!CanPlace(p[0],p[1])) return false;
            if(inspect) return true;
            var old=s.Position;
            var ok=false;
            try
            {
                if(!s.Annotation.SetPosition2(p[0],p[1],p[2]) || s.Annotation.IsDangling() ||
                    s.Annotation.GetPosition() is not double[] moved || moved.Length<3 ||
                    Math.Abs(moved[j]-p[j])>WitnessTolerance) return false;
                s.Position=moved;
                ok=true;
                return true;
            }
            finally { if(!ok) s.Annotation.SetPosition2(old[0],old[1],old[2]); }
        }
        foreach(var s in ordinary.Where(s=>s.ChainAnchor==null && s.Outside(body)))
        {
            var h=s.Horizontal;
            int i=h?0:1,j=1-i;
            if(ChainControl(s) || IsOrdinate(s.Dimension)) continue;
            if(!h && mainFlatLengths.TryGetValue(view,out var flatLengths) &&
                view.ModelToViewTransform?.ArrayData is double[] transform &&
                flatLengths.Any(flat=>DrawingAnnotationRules.ProjectPoint(flat.First,transform) is double[] first &&
                    DrawingAnnotationRules.ProjectPoint(flat.Last,transform) is double[] last &&
                    BoundShaftTotal(s,false,transform,Math.Min(first[1],last[1]),Math.Max(first[1],last[1]))))
            {
                if(!s.Side(body) && Change(s,true) && inspect)
                    findings.Add(label+"D234 主视图铣平长度可移至右侧，缩短界线并保留净空。");
                continue;
            }
            var overall=DrawingAnnotationRules.SameLinearExtent(s.Start,s.End,h?body.Left:body.Bottom,
                h?body.Right:body.Top,WitnessTolerance);
            // 在排版及图纸自检中按实绘位置复核，保持孔列整体，只尝试移动无独立控制的总长。
            if(overall && !g.LinkedLocations && g.Circles.Count>=2)
            {
                var rows=rails.Where(r=>r!=s && r.Horizontal==h && r.Length<s.Length &&
                    (audit?.Attached(r.Annotation)??r.Annotation.GetAttachedEntities3() as object[]) is {Length:2} refs &&
                    g.Circles.Count(c=>refs.Contains(c.Entity) && g.InternalCircle(c))==2)
                    .Select(r=>r.Side(body)).Distinct().ToArray();
                if(rows.Length==1)
                {
                    if(s.Side(body)==rows[0] && Change(s,!rows[0]) && inspect)
                        findings.Add(label+"LA08 请核对总长和孔列定位的分侧净空，保留原定位基准。");
                    continue;
                }
            }
            if(!overall && ((audit?.Attached(s.Annotation)??s.Annotation.GetAttachedEntities3() as object[]) is not {Length:2} pair ||
                pair.Any(e=>e is not (IVertex or IEdge) || e is IEdge straight && straight.GetCurve() is ICurve c && !c.IsLine()))) continue;
            // 仅用跨度两端实际可见的轮廓计算界线长度，不把图框或视图包围盒当作特征。
            var edges=g.Lines.Where(e=>e.Entity is IEdge && e.Aligned(!h)).ToArray();
            var original=g.Bounds.Inset(g.Border);
            var along=h?body.X-original.X:body.Y-original.Y;
            var cross=h?body.Y-original.Y:body.X-original.X;
            double Reach(double station,double edge) => edges.Where(e=>WitnessNear(e.Start[i]+along,station))
                .Select(e=>Math.Min(Math.Abs(e.Start[j]+cross-edge),Math.Abs(e.End[j]+cross-edge)))
                .DefaultIfEmpty(double.PositiveInfinity).Min();
            double Cost(double edge)=>Reach(s.Start,edge)+Reach(s.End,edge)+
                (!overall && ordinary.Any(other=>other!=s && other.Horizontal==h && other.Length>s.Length &&
                    other.Side(body)==(edge==(h?body.Top:body.Right)) &&
                    (WitnessNear(other.Start,s.Start) || WitnessNear(other.End,s.End)))?2*pitch.Step:0);
            var delta=Cost(h?body.Top:body.Right)-Cost(h?body.Bottom:body.Left);
            if(!(Math.Abs(delta)>pitch.Step) || double.IsInfinity(delta) || s.Side(body)==(delta<0)) continue;
            if(Change(s,delta<0) && inspect) findings.Add(label+"D170 尺寸可移至特征近侧，缩短重叠界线。");
        }
        if(diameters.Length<2) return;
        IFace2 Cylinder(LinearSpan span)
        {
            var refs=audit?.Attached(span.Annotation) ?? span.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
            var faces=refs.OfType<IFace2>().Concat(refs.OfType<IEdge>().SelectMany(e=>AdjacentFaces(e)))
                .Distinct().Where(f=>!f.FaceInSurfaceSense() && f.GetSurface() is ISurface surf && surf.IsCylinder() &&
                    surf.CylinderParams is double[] c && c.Length>=7 && EquivalentValue(c[6]*2,span.CapturedSpan)).Take(2).ToArray();
            return faces.Length==1?faces[0]:null;
        }
        var kept=new List<(LinearSpan Span,IFace2 Face)>();
        foreach(var s in diameters)
        {
            var equal=kept.Where(p=>p.Span.Horizontal==s.Horizontal &&
                DrawingAnnotationRules.SameLinearExtent(s.Start,s.End,p.Span.Start,p.Span.End,EntityTolerance) &&
                EquivalentValue(s.CapturedSpan,p.Span.CapturedSpan)).ToArray();
            var face=Cylinder(s);
            if(face!=null && equal.Any(p=>ReferenceEquals(face,p.Face) && !(audit?.Overridden(p.Span.Dimension) ??
                p.Span.Dimension.GetOverride()) && p.Span.Dimension.ShowDimensionValue))
            {
                if(inspect) findings.Add(label+"D165 同一圆柱段有多条同径尺寸，请核对是否有独立公差。");
                else if(PlainDiameter(s.Dimension)) { HideDimension(s.Dimension); continue; }
            }
            else if(equal.Any(p=>p.Span.Side(body)==s.Side(body)) && !equal.Any(p=>p.Span.Side(body)!=s.Side(body)))
            {
                if(inspect) findings.Add(label+"D166 同径尺寸集中于同侧，请核对圆柱段及分侧净空。");
                else if(PlainDiameter(s.Dimension)) Change(s,!s.Side(body));
            }
            kept.Add((s,face));
        }
    }

    private void ArrangeLinearDimensions(IView view, Dictionary<IDisplayDimension,LinearSpan> ranges)
    {
        try
        {
            var body = projectionBodies.TryGetValue(view,out var measured) ? measured : DrawingBounds.Read(view).Inset(viewBorder);
            if (!body.Valid || view.ScaleDecimal <= 0) return;
            var dimensions = ReadProfileSpans(view,body,out var readings);
            if(displayLinear.TryGetValue(view,out var linearDiameters))
                foreach(var s in linearDiameters) ranges[s.Dimension]=s;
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
            var separate=SeparateBodies(view);
            var reverse=separate?Array.Empty<LinearSpan>():RedundantHoleOffsets(view,dimensions);
            foreach(var span in reverse) HideDimension(span.Dimension);
            if(reverse.Length>0) dimensions=dimensions.Except(reverse).ToArray();
            var netWidths=separate?Array.Empty<LinearSpan>():ChamferNetDimensions(view,body,dimensions).ToArray();
            foreach(var span in netWidths)
            {
                HideDimension(span.Dimension);
                PluginDiagnosticLog.Record("倒角净宽去重",view.GetName2()+" · "+Millimetres(span.CapturedSpan)+
                    " · 已核实真实外轮廓总尺寸");
            }
            if(netWidths.Length>0) dimensions=dimensions.Except(netWidths).ToArray();
            // 首末孔跨度上的等距表达同时控制中间孔，普通同长尺寸不能承接该要求。
            var repeated = DuplicateLinearDimensions(view,body,dimensions.Where(s=>!PitchSpan(s.Dimension)).ToArray());
            foreach (var redundant in repeated) HideDimension(redundant.Dimension);
            var active=dimensions.Where(s=>s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
            var candidates=ViewChainSpans(view,body,active,readings);
            // 转换前保留全部站位，避免封闭链清理先行删除仍需入链的定位证据。
            var linked=candidates.Length>0 || DrawingAnnotationRules.LinkPerimeter(0,readings) ||
                witnessGeometry.TryGetValue(view,out var geometry) && geometry.LinkedLocations;
            if(linked && !separate) CompleteViewChains(view,body,candidates,active);
            else if(active.Length>=3 && active.Any(s=>generatedLinear.Contains(s.Dimension)) &&
                view.GetSection()==null && view.GetDetail()==null && !Auxiliary(view) && !view.IsBroken() &&
                !view.IsCropped() && view.ReferencedDocument is IPartDoc part &&
                witnessGeometry.TryGetValue(view,out var scope) &&
                string.Equals(view.ReferencedConfiguration,((IModelDoc2)part).ConfigurationManager.ActiveConfiguration?.Name,
                    StringComparison.OrdinalIgnoreCase) &&
                part.GetBodies2((int)swBodyType_e.swSolidBody,true) is object[] {Length:1} &&
                view.ModelToViewTransform?.ArrayData is double[] matrix &&
                !(DesignOrigin(scope) is Anchor invalid && invalid.Entity==null))
            {
                foreach(var axis in active.GroupBy(s=>s.Horizontal).Where(g=>g.Count()>=3))
                {
                    var h=axis.Key;
                    if(SolidExtent(view,matrix,h?0:1,out var low,out var high))
                        ReviewControlChain(view,h,axis,low,high,matrix,overallReview);
                }
            }
            var visible=active.Where(item=>item.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToList();
            PlanViewChains(visible,body,linked,checkOnly:false);
            ReviewFeatureSides(view,body,visible);
            if(linearDiameters!=null)
                foreach(var d in linearDiameters.Where(d=>d.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden))
                    ranges.Remove(d.Dimension);
            // D85 等到完整字框已读出再统一安排普通尺寸，避免相邻尺寸交换时临时占用对方的位置。
            foreach(var span in visible) ranges[span.Dimension]=span;
        }
        catch (COMException error) { RecordNativeAnnotation("尺寸层级", view, error); }
    }

    internal void CheckLinearPlacement(IView view, string sheet, List<string> findings, List<DrawingDimensionLabel> labels,DrawingBounds[] obstacles)
    {
        try { CheckLinearPlacementCore(view,sheet,findings,labels,obstacles); }
        catch (COMException error)
        {
            RecordNativeAnnotation("尺寸层级自检",view,error);
            findings.Add(sheet + " · 未能完整核对尺寸层级，请复核。");
        }
    }

    private void CheckLinearPlacementCore(IView view, string sheet, List<string> findings, List<DrawingDimensionLabel> labels,DrawingBounds[] obstacles)
    {
        var body = projectionBodies.TryGetValue(view,out var measured) ? measured : DrawingBounds.Read(view).Inset(viewBorder);
        if (!body.Valid) return;
        var nested = false;
        var located=ReadProfileSpans(view,body,out var readings,findings,sheet);
        var chainSpans=ViewChainSpans(view,body,located,readings);
        var linked=chainSpans.Length>0 || DrawingAnnotationRules.LinkPerimeter(0,readings);
        var scattered=PlanViewChains(located,body,linked,checkOnly:true);
        ReviewFeatureSides(view,body,located,findings);
        if (witnessGeometry.TryGetValue(view,out var shape) && view.GetBaseView()==null &&
            !Auxiliary(view) && view.GetSection()==null) SeedMainHeight(shape,located);
        var label = sheet + " · " + view.GetName2() + " · ";
        if (audit!=null && labels!=null)
        {
            DrawingDimensionLabel.CheckChainAxes(labels,view,body,audit,label,findings);
            ReviewSavedDiameterCenters(view,labels,obstacles,audit,findings);
        }
        if(audit!=null && witnessGeometry.TryGetValue(view,out var profile))
            ReviewProfileChain(profile,located,linked,label,findings);
        foreach(var group in chainSpans.GroupBy(s=>s.Horizontal))
        {
            var low=group.Key?body.Left:body.Bottom;
            var high=group.Key?body.Right:body.Top;
            if(group.Any(s=>DrawingAnnotationRules.SameLinearExtent(s.Start,s.End,low,high,
                DrawingAnnotationRules.StationTolerance*s.CapturedScale)) &&
                witnessGeometry.TryGetValue(view,out var chainGeometry) &&
                ProfileEvidence(chainGeometry,group.Key).Any(p=>DrawingAnnotationRules.OverallChainEnd(
                    low,high,p.Origin,DrawingAnnotationRules.StationTolerance*chainGeometry.Scale) is double end &&
                    DrawingAnnotationRules.DatumStation(end,p.Target,chainGeometry.Scale)))
                findings.Add(label+(group.Key?"X":"Y")+" · D207 外缘总尺寸仍有独立线性标注，请核对同基准末站。");
            findings.Add(label+(group.Key?"X":"Y")+" · "+DrawingAnnotationRules.ViewChainFinding+
                " 涉及读数 "+string.Join("、",group.Select(s=>Millimetres(s.Length/s.CapturedScale)))+"。");
        }
        var duplicates = DuplicateLinearDimensions(view,body,located).Count > 0;
        // D259 已在必标清单中按实际端点核对，避免再将投影坐标相近的不同特征视作闭环。
        if (view.GetSection()==null && view.GetDetail()==null)
            foreach (var span in located) ReadLocationOrigin(view,body,span,findings);
        var allRails=displayLinear.TryGetValue(view,out var linearDiameters)?located.Concat(linearDiameters):located;
        DrawingDimensionLabel.ReviewRailSides(view,body,allRails,labels,obstacles,page,title,pitch,findings);
        foreach (var group in allRails.GroupBy(dimension => (dimension.Horizontal, dimension.Side(body))))
        {
            var spans = group.OrderBy(item => DistanceFromOutline(item, body)).ToArray();
            var outside=spans.Where(s=>s.ChainAnchor==null && s.Outside(body)).ToArray();
            var inks=outside.Select(s=>labels.FirstOrDefault(x=>ReferenceEquals(x.Annotation,s.Annotation))).ToArray();
            var levels=DrawingAnnotationRules.VisualLayers(outside.Select(s=>(s.Start,s.End)).ToArray(),
                inks.Select(x=>x==null?0:group.Key.Horizontal?x.Bounds.Width:x.Bounds.Height).ToArray(),pitch.Arrow);
            if(outside.Any(s=>outside.Any(t=>s!=t && DrawingAnnotationRules.LinearRailOverlap(
                DistanceFromOutline(s,body),s.Start,s.End,DistanceFromOutline(t,body),t.Start,t.End))))
                findings.Add(label+"Q06 同侧尺寸线重叠，请核对读数和尺寸界线。");
            var offsets=new Dictionary<int,DrawingAnnotationRules.RailBand>();
            for(int i=0;i<outside.Length;i++)
            {
                var s=outside[i];
                var dist=DistanceFromOutline(s,body);
                var bias=inks[i]?.RailBias(s,pitch.Step)??0;
                dist+=s.Side(body)?bias:-bias;
                var level=levels[i];
                offsets[level]=offsets.TryGetValue(level,out var band)?band.Include(dist):new DrawingAnnotationRules.RailBand(dist);
                var ink=inks[i];
                if(ink!=null && DrawingAnnotationRules.OutsideReading(s.Horizontal?ink.Bounds.X:ink.Bounds.Y,s.Start,s.End))
                {
                    var other=labels.FirstOrDefault(o=>o!=ink && o.CrossesText(ink.Bounds));
                    if(other!=null) findings.Add(label+"D84 外置文字「"+ink.Text+"」与「"+other.Text+"」线条净空不足，请核对换端或换层。");
                }
                if(audit?.Historical!=true && ink!=null && DrawingDimensionLabel.CanCenterOnRail(s,s.Horizontal?ink.Bounds.Width:ink.Bounds.Height,pitch)
                    && !DrawingAnnotationRules.CenteredOnSpan(s.Start,s.End,s.Horizontal?ink.Bounds.X:ink.Bounds.Y) &&
                    !(DrawingAnnotationRules.OutsideReading(s.Horizontal?ink.Bounds.X:ink.Bounds.Y,s.Start,s.End) &&
                        ink.CenterBlocked(s,labels)))
                    findings.Add(label+"D87 "+ink.Text+" 文字偏离尺寸中点，请核对居中净空。");
            }
            if(audit?.Historical!=true && offsets.Values.Any(band=>!band.Aligned))
                findings.Add(label+"D87 同层尺寸线未对齐。");
            if(audit?.Historical!=true && offsets.TryGetValue(0,out var firstBand) && !firstBand.OnFirst(pitch))
                findings.Add(label+"D87 首层距轮廓偏差超过模板允许值。");
            if(audit?.Historical!=true && offsets.Any(pair=>pair.Key>0 && offsets.TryGetValue(pair.Key-1,out var inner) &&
                !pair.Value.Follows(inner,pitch.Step)))
                findings.Add(label+"D87 相邻层距偏离文档设置。");
            for (var first = 0; first < spans.Length; first++)
                for (var last = first + 1; last < spans.Length; last++)
                {
                    nested |= DrawingAnnotationRules.StrictlyContainsDimension(spans[first].Start, spans[first].End,
                        spans[last].Start, spans[last].End, WitnessTolerance) &&
                        DistanceFromOutline(spans[last], body) > DistanceFromOutline(spans[first], body) + EntityTolerance;
                }
        }
        CheckRaisedWidth(view,located,label,findings);
        if(!SeparateBodies(view) && ChamferNetDimensions(view,body,located).Any())
            findings.Add(label + DrawingAnnotationRules.ChamferNetFinding);
        foreach(var span in located.Where(s=>OverallWalls(view,s,out _,out _,out var detached) && detached))
            findings.Add(label+Millimetres(span.Length/view.ScaleDecimal)+" · "+DrawingAnnotationRules.OverallWitnessFinding);
        if (located.Any(s => DetachedWalls(view,s,out _,out _) || WitnessOutsideBody(s,body)))
            findings.Add(label + DrawingAnnotationRules.DetachedWitness);
        if(witnessGeometry.TryGetValue(view,out var evidence))
            foreach(var d in located.Where(d=>UnresolvedSpan(evidence,d)))
                findings.Add(label+" · D146 "+Millimetres(d.CapturedSpan)+" 的尺寸界线未能逐端核实可见轮廓，请检查基准与视图。");
        if (located.Any(d => UnsupportedSketchSpan(view,body,d)))
            findings.Add(label + DrawingAnnotationRules.MissingWitness);
        if (audit?.Historical!=true && scattered) findings.Add(label+"请收拢同侧相邻尺寸，减少外侧占用。");
        if (SerialHoleSpans(view,body,located))
            findings.Add(label+"连续孔请用等距总跨度或同基准坐标，避免逐孔串标。");
        if (duplicates) findings.Add(label + "同一测量范围存在重复尺寸。");
        if (audit?.Historical!=true && nested) findings.Add(label + "同侧嵌套尺寸建议短尺寸靠内、长尺寸靠外。");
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

    // D17 同方向同排按非零有效读数计数，生成和复开使用同一判据。
    private int EffectiveRailSize(ViewGeometry geometry,IEnumerable<IDisplayDimension> dimensions)
    {
        var rails=new Dictionary<(int,double),List<double>>();
        var box=geometry.Bounds.Inset(geometry.Border);
        int max=0;
        foreach(var d in dimensions)
        {
            var kind=audit?.Kind(d) ?? geometry.SheetKind(d);
            if(kind is not (swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension)) continue;
            CountRail(d,kind,box,geometry.Scale,rails,ref max);
        }
        return max;
    }

    private void CountRail(IDisplayDimension dimension,swDimensionType_e type,DrawingBounds box,double scale,
        Dictionary<(int Type,double Rail),List<double>> rails,ref int readings)
    {
        var a=audit==null ? dimension.GetAnnotation() as IAnnotation : audit.Annotation(dimension);
        if(a==null || audit==null && a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            (audit?.Dangling(a) ?? a.IsDangling()) || (audit?.Overridden(dimension) ?? dimension.GetOverride()) ||
            !dimension.ShowDimensionValue) return;
        var horizontal=type==swDimensionType_e.swHorOrdinateDimension;
        var value=audit?.Value(dimension) ?? ReadValue(dimension);
        if(!DrawingAnnotationRules.LocationReading(value,horizontal?box.Width:box.Height,scale) ||
            (audit?.Position(dimension) ?? a.GetPosition() as double[]) is not double[] p || p.Length<2) return;
        var key=((int)type,Math.Round(p[horizontal?1:0]/EntityTolerance));
        if(!rails.TryGetValue(key,out var values)) rails[key]=values=new();
        if(values.Any(v=>Math.Abs(v-value)<=DrawingAnnotationRules.StationTolerance)) return;
        values.Add(value);
        readings=Math.Max(readings,values.Count);
    }

    private bool PlanViewChains(IEnumerable<LinearSpan> dimensions, DrawingBounds body, bool linked, bool checkOnly)
    {
        if(!linked) return false;
        var plans=new List<(LinearSpan[] Outside,LinearSpan[] Chain,int Cross)>();
        foreach(var group in dimensions.Where(s=>s.Horizontal ?
            s.Position[1]<body.Bottom || s.Position[1]>body.Top :
            s.Position[0]<body.Left || s.Position[0]>body.Right)
            .GroupBy(s=>(s.Horizontal,s.Side(body))))
        {
            var cross=group.Key.Horizontal ? 1 : 0;
            var outside=group.ToArray();
            // 外形、独立功能尺寸及公差不参与触发。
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

    private LinearSpan[] ReadLinearSpans(IView view,IDisplayDimension[] known=null) =>
        ReadLinearSpans(view,known,out _,trackRails:false);

    private LinearSpan[] ReadLinearSpans(IView view,IDisplayDimension[] known,out int readings,
        List<LinearSpan> displayedDiameters=null,bool trackRails=true,List<LinearSpan> layoutOnly=null)
    {
        readings=0;
        var rails=new Dictionary<(int Type,double Rail),List<double>>();
        var box=trackRails ? (projectionBodies.TryGetValue(view,out var measured)?measured:
            DrawingBounds.Read(view).Inset(viewBorder)) : default;
        var scale = audit?.Scale(view) ?? view.ScaleDecimal;
        if (scale <= 0) return Array.Empty<LinearSpan>();
        var spans = new List<LinearSpan>();
        foreach (var dimension in (known ?? AuditDimensions(view) ?? Dimensions(view)).Take(240))
        {
            if(!trackRails && StockDimension(view,dimension)) continue;
            var type = audit?.Kind(dimension) ?? SheetKind(view,dimension);
            if (type is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension)
            {
                if(!trackRails) continue;
                CountRail(dimension,type,box,scale,rails,ref readings);
                continue;
            }
            var nativeDiameter=displayedDiameters!=null && type==swDimensionType_e.swDiameterDimension && dimension.DisplayAsLinear;
            if (!nativeDiameter && type != swDimensionType_e.swLinearDimension && type != swDimensionType_e.swHorLinearDimension &&
                type != swDimensionType_e.swVertLinearDimension) continue;
            var annotation = audit != null ? audit.Annotation(dimension) : dimension.GetAnnotation() as IAnnotation;
            if (annotation == null || (audit?.Dangling(annotation) ?? annotation.IsDangling()) ||
                audit == null && annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            var captured = audit == null ? ReadValue(dimension) : audit.Span(dimension);
            var length = captured*scale;
            if (length <= WitnessTolerance || double.IsNaN(length)) continue;
            double[] position;
            double[][] lines;
            IDisplayData graphic=null;
            if (audit != null && audit.Witnesses.TryGetValue(dimension,out var display))
                (position,lines) = display;
            else
            {
                position = annotation.GetPosition() as double[];
                if (position == null || position.Length < 3 || dimension.GetDisplayData() is not IDisplayData data) continue;
                graphic=data;
                lines = DisplaySegments(data);
            }
            var matched=false;
            foreach (var horizontal in new[] { true, false })
            {
                if (!nativeDiameter && type != swDimensionType_e.swLinearDimension && type != (horizontal
                    ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension)) continue;
                if (TryReadWitnessRange(lines, horizontal, position, length, out var start, out var end))
                {
                    (nativeDiameter?displayedDiameters:spans).Add(new LinearSpan(dimension, annotation, horizontal, position, start, end)
                        { WitnessLines = lines, CapturedSpan = captured, CapturedScale = scale });
                    matched=true;
                    break;
                }
            }
            // 补充排版层，不能作为孔定位、引用修复、去重或隐藏的证据。
            if(matched || layoutOnly==null || nativeDiameter) continue;
            double[] a,b;
            if(audit!=null && audit.ArrowPairs.TryGetValue(dimension,out var pair)) (a,b)=pair;
            else if(graphic!=null && graphic.GetArrowHeadCount()==2)
            {
                a=graphic.GetArrowHeadAtIndex2(0) as double[];
                b=graphic.GetArrowHeadAtIndex2(1) as double[];
            }
            else continue;
            if(DrawingAnnotationRules.TryArrowRail(a,b,position,length,out var h,out var lo,out var hi) &&
                (type==swDimensionType_e.swLinearDimension || h==(type==swDimensionType_e.swHorLinearDimension)))
                layoutOnly.Add(new LinearSpan(dimension,annotation,h,position,lo,hi)
                    { CapturedSpan=captured, CapturedScale=scale });
        }
        return spans.ToArray();
    }

    private static double[][] DisplaySegments(IDisplayData data) =>
        Enumerable.Range(0,Math.Min(data.GetLineCount(),32))
            .Select(i=>data.GetLineAtIndex3(i) as double[]).Where(line=>line?.Length>=10).ToArray();

    internal void ReviewSavedDiameterCenters(IView view,IReadOnlyList<DrawingDimensionLabel> labels,
        DrawingBounds[] obstacles,DrawingReadback saved,List<string> findings) =>
        DrawingDimensionLabel.ReviewLinearDiameterCenters(view,labels,obstacles,page,title,pitch,saved,findings);

    internal static (double Start,double End)? VisibleDiameterWitnesses(IView view,IDisplayDimension d,int axis,out double rail,
        DrawingReadback saved=null)
    {
        rail=double.NaN;
        double[] position;
        double[][] lines;
        double length;
        if(saved==null)
        {
            if(ReopenedDimensionScope.Current!=null || d.GetAnnotation() is not IAnnotation a ||
                a.GetPosition() is not double[] {Length:>=3} nativePosition ||
                d.GetDisplayData() is not IDisplayData data) return null;
            position=nativePosition;
            lines=DisplaySegments(data);
            length=ReadValue(d)*view.ScaleDecimal;
        }
        else
        {
            if(!saved.Witnesses.TryGetValue(d,out var witness) || saved.Annotation(d) is not IAnnotation a ||
                saved.Attached(a) is not {Length:1} refs || refs[0] is not IEdge edge ||
                edge.GetCurve() is not ICurve curve || !curve.IsCircle() || curve.CircleParams is not double[] r ||
                r.Length<7 || !AxialProjection(view,r,out var h,out _) || h==(axis==0)) return null;
            (position,lines)=witness;
            length=2*r[6]*saved.Scale(view);
        }
        if(!(length>WitnessTolerance) || !TryReadWitnessRange(lines,axis==0,position,length,
            out var start,out var end)) return null;
        rail=position[1-axis];
        return (start,end);
    }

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
            if(halves.Length>0 && !SeparateBodies(view) && spans.Any(s=>DrawingAnnotationRules.SameLinearExtent(low,high,s.Start,s.End,EntityTolerance) &&
                !s.Dimension.GetOverride() && s.Dimension.ShowDimensionValue) &&
                HasFullAxis(view,!axis.Key,(low+high)/2))
                foreach(var half in halves)
                    if(!wallDimensions.Contains(half.Dimension) && !ModelControl(view,half.Dimension) && PlainLinearCandidate(half.Dimension) &&
                        ContourReferences(half.Annotation))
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
                    bool Removable(LinearSpan d) => !wallDimensions.Contains(d.Dimension) && !ModelControl(view,d.Dimension) &&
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
        if (ReferenceOnly(a.Dimension,audit) || ReferenceOnly(b.Dimension,audit) ||
            a.Dimension.GetOverride() || b.Dimension.GetOverride() || !a.Dimension.ShowDimensionValue ||
            !b.Dimension.ShowDimensionValue || a.Dimension.IsHoleCallout() || b.Dimension.IsHoleCallout()) return false;
        // HS13 即使界线与读数完全相同，限定销孔的尺寸也不能替代普通尺寸（反之亦然）。
        bool Scoped(LinearSpan span) => DrawingAnnotationRules.HasSpecialHoleScope(
            audit == null ? DisplayText(span.Dimension) : CheckedText(span.Dimension));
        if (Scoped(a) || Scoped(b) || audit==null &&
            CanReplacePlainDimension(a.Dimension)!=CanReplacePlainDimension(b.Dimension)) return false;
        var first = a.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
        var second = b.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
        if (first.Any(e => e == null) || second.Any(e => e == null)) return false;
        if (first.Length>=2 && first.Length == second.Length && first.All(e => second.Contains(e)) && second.All(e => first.Contains(e))) return true;
        if(SeparateBodies(view) || SupplementSpan(view,a) || SupplementSpan(view,b)) return false;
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
        internal double CapturedSpan { get; set; }
        internal double CapturedScale { get; set; }
        internal double[][] WitnessLines { get; set; } = Array.Empty<double[]>();
        internal IDisplayDimension ChainAnchor { get; set; }
        internal IAnnotation Annotation { get; }
        internal bool Horizontal { get; }
        internal double[] Position { get; set; }
        internal double Start { get; }
        internal double End { get; }
        internal double Length => End - Start;
        internal bool Outside(DrawingBounds body) => Horizontal ? Position[1]<body.Bottom || Position[1]>body.Top :
            Position[0]<body.Left || Position[0]>body.Right;
        internal bool Side(DrawingBounds body) => Horizontal ? Position[1] >= body.Y : Position[0] >= body.X;
    }
}
