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
    private const double SheetAngleTolerance=1e-8;
    internal static bool BendFeature(string type)=>type is "EdgeFlange" or "SMBaseFlange" or "SheetMetalBend"
        or "OneBend" or "SketchBend" or "SketchedBend" or "Hem" or "Jog" or "SMBend" or "Bends" or "MiterFlange";

    private void SheetUncertain(string message,List<string> findings)
    {
        audit?.Coverage.Set(message,null);
        if(!findings.Contains(message)) findings.Add(message);
    }

    private sealed class SheetBend
    {
        internal ViewGeometry View;
        internal ProjectedArc Arc,Outer;
        internal ProjectedEdge First,Second;
        internal IFace2 Wall,Outside;
        internal IFeature Feature;
        internal double Thickness=>Outer.Radius-Arc.Radius;
        internal bool Square=>Math.Abs(Arc.Sweep-Math.PI/2)<=SheetAngleTolerance;
        internal bool Return=>Math.Abs(Arc.Sweep-Math.PI)<=SheetAngleTolerance;
    }

    private static bool SameModelDimension(IDisplayDimension a,IDisplayDimension b)=>
        DimensionParameter(a) is Dimension first && Equals(first,DimensionParameter(b));

    private object[] SheetRefs(IDisplayDimension d)
    {
        var a=audit?.Annotation(d)??d.GetAnnotation() as IAnnotation;
        if(a==null || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            (audit?.Dangling(a)??a.IsDangling()) || d.GetOverride() || !d.ShowDimensionValue)
            return Array.Empty<object>();
        return audit?.Attached(a)??a.GetAttachedEntities3() as object[]??Array.Empty<object>();
    }

    private bool ThicknessAttached(IDisplayDimension d,ProjectedEdge edge)
    {
        var refs=SheetRefs(d);
        return edge.Entity is IEdge e && (refs.Contains(e) ||
            e.GetStartVertex() is IVertex a && e.GetEndVertex() is IVertex b && refs.Contains(a) && refs.Contains(b));
    }

    private bool BendAngleAttached(IDisplayDimension d,SheetBend b)
    {
        var refs=SheetRefs(d);
        return refs.Contains(b.First.Entity) && refs.Contains(b.Second.Entity);
    }

    // 同深度的同心内外弧必须共用极角，两侧分别与真正的平行壁相切。
    // 无特征的导入件还要有独立自由端截厚边，不凭一对圆角推断。
    private List<SheetBend> SheetSections(ViewGeometry[] views,IBody2 solid,bool single,bool native,
        List<(IFeature Feature,double Thickness)> specs,List<string> findings,string title)
    {
        var found=new List<SheetBend>();
        foreach(var g in views.Where(v=>v.Scale>0 && v.Arcs.Count>=2))
        {
            stop.ThrowIfCancellationRequested();
            var tol=Rules.StationTolerance*g.Scale;
            bool Same(double[] p,double[] q)=>Math.Abs(p[0]-q[0])<=tol && Math.Abs(p[1]-q[1])<=tol && Math.Abs(p[2]-q[2])<=tol;
            bool Own(IEdge edge)=>single || Equals(edge.GetBody(),solid);
            var arcs=g.Arcs.Where(a=>a.FaceOn && a.TrueShape && a.Sweep>0 && a.Sweep<=Math.PI+SheetAngleTolerance)
                .OrderBy(a=>a.Center[0]).ToArray();
            // 仅比较横向圆心落在同一容差窗口内的弧，避免密集孔槽视图全量两两配对。
            int start=0;
            foreach(var a in arcs)
            {
                while(arcs[start].Center[0]<a.Center[0]-tol) ++start;
                for(int j=start;j<arcs.Length && arcs[j].Center[0]<=a.Center[0]+tol;j++)
                {
                    var b=arcs[j];
                    var thickness=b.Radius-a.Radius;
                    if(thickness<=Rules.StationTolerance || !Same(a.Center,b.Center) ||
                        !Rules.BendSection(a.Radius,b.Radius,thickness,a.Sweep,b.Sweep) ||
                        !Own(a.Edge) || !Own(b.Edge)) continue;
                    bool Ray(double[] x,double[] y)=>Math.Abs((x[0]-a.Center[0])/a.Radius-(y[0]-b.Center[0])/b.Radius)*a.Radius<=tol &&
                        Math.Abs((x[1]-a.Center[1])/a.Radius-(y[1]-b.Center[1])/b.Radius)*a.Radius<=tol;
                    if(!Ray(a.Midpoint,b.Midpoint) || !(Ray(a.Start,b.Start) && Ray(a.End,b.End) ||
                        Ray(a.Start,b.End) && Ray(a.End,b.Start))) continue;
                    ProjectedEdge Tangent(double[] p)=>g.Lines.FirstOrDefault(e=>e.Entity is IEdge edge &&
                        (Same(e.Start,p) || Same(e.End,p)) && e.Length>tol && Math.Abs(e.End[2]-e.Start[2])<=tol &&
                        Math.Abs((p[0]-a.Center[0])*(e.End[0]-e.Start[0])+(p[1]-a.Center[1])*(e.End[1]-e.Start[1]))<=tol*e.Length && Own(edge));
                    var first=Tangent(a.Start);
                    var second=Tangent(a.End);
                    if(first.Entity==null || second.Entity==null || Equals(first.Entity,second.Entity) ||
                        Tangent(b.Start).Entity==null || Tangent(b.End).Entity==null) continue;
                    IFace2 Cylinder(ProjectedArc arc,bool inside)=>AdjacentFaces(arc.Edge).FirstOrDefault(f=>
                        f.FaceInSurfaceSense()==inside && f.GetSurface() is ISurface s && s.IsCylinder() &&
                        s.CylinderParams is double[] axis && SameAxis(axis,arc.Rim.Axis) && EquivalentValue(axis[6],arc.Radius));
                    var wall=Cylinder(a,true);
                    var outside=Cylinder(b,false);
                    if(wall==null || outside==null) continue;
                    if(specs.Count>0 && !specs.Any(s=>EquivalentValue(s.Thickness,thickness)))
                    {
                        if(native) SheetUncertain(title+"SM01 折弯截面与板厚参数不一致。",findings);
                        continue;
                    }
                    found.Add(new SheetBend {View=g,Arc=a,Outer=b,First=first,Second=second,Wall=wall,Outside=outside,
                        Feature=wall.GetFeature() as IFeature});
                }
            }
        }
        if(found.Count==0) return found;
        var t=found[0].Thickness;
        if(!native || specs.Count==0)
        {
            if(found.Any(b=>!EquivalentValue(t,b.Thickness)) || !views.Any(g=>g.Lines.Any(e=>
                e.Entity is IEdge edge && Rules.WallSection(t,e.Length,e.End[2]-e.Start[2],g.Scale) &&
                WallVisibility(g,e,e.Dx>=e.Dy)>0 && (single || Equals(edge.GetBody(),solid)))))
            {
                SheetUncertain(title+"SM02 折弯与等厚壁证据不足，请核对实际工艺。",findings);
                found.Clear();
            }
            else if(specs.Count==0) specs.Add((null,t));
        }
        return found;
    }

    private readonly HashSet<IFace2> verifiedBendWalls=new();

    private void ReviewSheetBends(ViewGeometry[] views,List<SheetBend> bends,List<string> findings,bool inspect,string title)
    {
        // 同一实体单次读取，逐条按实际附着边检查。先区分折弯壁，再按相同工艺合并数量。
        var dims=views.SelectMany(v=>(inspect?v.OriginalDimensions:Dimensions(v.View))
            .Where(d=>!inspect || Qualified(v.View,d))
            .Select(d=>(View:v,D:d,Refs:SheetRefs(d),Kind:audit?.Kind(d)??v.SheetKind(d))))
            .Where(x=>x.Refs.Length>0).ToArray();
        var walls=bends.GroupBy(b=>b.Wall).ToArray();
        // SM16～21 使用真实相对边。保留已由原生控制或坐标链约束的距离。
        void Need(string key,bool ok,bool missing=false)
        {
            audit?.Coverage.Set(key,ok?true:missing?false:null);
            if(!ok) SheetUncertain(key+"，请核对成型尺寸和原生引用。",findings);
        }
        bool Distance(SheetBend b,ProjectedEdge first,ProjectedEdge last,string target)
        {
            var g=b.View;
            if(first.Entity==null || last.Entity==null || Equals(first.Entity,last.Entity)) return false;
            var tol=Rules.StationTolerance*g.Scale;
            var h=first.Dx<=tol && last.Dx<=tol;
            if(!h && !(first.Dy<=tol && last.Dy<=tol)) return false;
            var i=h?0:1;
            var a=first.Start[i];
            var z=last.Start[i];
            var expected=Math.Abs(a-z)/g.Scale;
            if(expected<=Rules.StationTolerance) return true;
            bool On(IDisplayDimension d)=>SheetRefs(d).Contains(first.Entity) && SheetRefs(d).Contains(last.Entity);
            var measured=dims.Any(d=>LinearOrOrdinate(d.D) && On(d.D) &&
                EquivalentValue(Math.Abs(audit?.Value(d.D)??ReadValue(d.D)),expected));
            var chain=ProfileEvidence(g,h).ToArray();
            if(!measured) measured=chain.Any(x=>Rules.DatumStation(x.Target,a,g.Scale) &&
                (Rules.DatumStation(x.Origin,z,g.Scale) || chain.Any(y=>Rules.DatumStation(y.Origin,x.Origin,g.Scale) &&
                Rules.DatumStation(y.Target,z,g.Scale))));
            if(!measured && !inspect && !dims.Any(d=>d.Refs.Contains(first.Entity) && d.Refs.Contains(last.Entity)) &&
                chain.Length==0 && !g.HasUnverifiedCurves)
                measured=AddLinear(g,first.Entity,last.Entity,expected,h,pitch.First,midpoint:(a+z)/2,verify:On);
            Need(target+" "+Millimetres(expected),measured);
            return measured;
        }
        var checkedPairs=new HashSet<(object,object)>();
        var number=0;
        foreach(var wall in walls)
        {
            stop.ThrowIfCancellationRequested();
            var b=wall.OrderByDescending(x=>x.View.Scale).First();
            var id=title+"折弯 "+(++number)+" · ";
            // SM20/21 检查弯曲壁本身的开孔与端部避空。对面孔数相同不能证明跨弯定位。
            var rim=wall.Select(s=>s.Arc.Edge).Distinct().ToArray();
            if(b.Wall.GetLoops() is object[] loops)
            foreach(var loop in loops.OfType<ILoop2>())
            {
                if(loop.GetEdges() is not object[] edges) continue;
                if(!loop.IsOuter())
                {
                    var transverse=edges.OfType<IEdge>().ToArray();
                    var linkedControls=dims.Where(d=>LinearOrOrdinate(d.D) &&
                        d.Refs.OfType<IEdge>().Any(transverse.Contains) && d.Refs.Length>=2).ToArray();
                    var located=linkedControls.Where(d=>d.Refs.Any(e=>e is IEdge t && !transverse.Contains(t)) &&
                        (audit?.Value(d.D)??ReadValue(d.D))>Rules.StationTolerance).ToArray();
                    Need(id+"SM20 跨弯孔槽成型位置与实际方向",located.Where(d=>!d.View.View.IsFlatPatternView())
                        .Select(d=>d.Kind).Distinct().Count()>=2);
                    if(audit!=null && audit.Views.Any(v=>Equals(v.ReferencedDocument,b.View.View.ReferencedDocument) &&
                        v.ReferencedConfiguration==b.View.View.ReferencedConfiguration && v.IsFlatPatternView()))
                        Need(id+"SM20 展开加工位置",audit.Views.Where(v=>v.IsFlatPatternView() &&
                            Equals(v.ReferencedDocument,b.View.View.ReferencedDocument) &&
                            v.ReferencedConfiguration==b.View.View.ReferencedConfiguration)
                            .Any(v=>audit.Dimensions(v).Count(d=>Qualified(v,d) && LinearOrOrdinate(d) &&
                                RelatedAttachment(d,transverse.Cast<object>().ToArray()))>=2));
                    continue;
                }
                var cuts=edges.OfType<IEdge>().Except(rim).SelectMany(e=>AdjacentFaces(e))
                    .Where(f=>!Equals(f,b.Wall) && f.GetFeature() is IFeature owner &&
                        owner.GetTypeName2() is "Cut" or "CutExtrude" or "HoleWzd" or "CornerTrim" or "CornerRelief")
                    .Distinct().ToArray();
                foreach(var cut in cuts)
                {
                    var linked=dims.Where(d=>LinearOrOrdinate(d.D) && d.Refs.Any(e=>Equals(e,cut) ||
                        e is IEdge edge && AdjacentFaces(edge).Contains(cut))).ToArray();
                    var owner=cut.GetFeature();
                    bool FromCut(object e)=>e is IFace2 face && Equals(face.GetFeature(),owner) ||
                        e is IEdge edge && AdjacentFaces(edge).Any(f=>Equals(f.GetFeature(),owner));
                    var direct=dims.Where(d=>LinearOrOrdinate(d.D) && d.Refs.Length>=2 &&
                        d.Refs.Count(FromCut)>=2 && (audit?.Value(d.D)??ReadValue(d.D))>0).ToArray();
                    Need(id+"SM21 避空槽宽和切入深度",direct.Select(d=>(d.View.View,d.Kind)).Distinct().Count()>=2);
                    Need(id+"SM21 避空槽位置",linked.Any(d=>d.Refs.Any(e=>!FromCut(e)) &&
                        d.Refs.Length>=2 && (audit?.Value(d.D)??ReadValue(d.D))>0));
                }
            }
            var legs=wall.SelectMany(x=>new[]{x.First.Entity,x.Second.Entity}).Distinct().ToArray();
            var vertices=legs.OfType<IEdge>().SelectMany(e=>new object[]{e.GetStartVertex(),e.GetEndVertex()})
                .OfType<IVertex>().ToArray();
            var lengths=dims.Where(d=>LinearOrOrdinate(d.D) && d.Refs.Any(e=>legs.Contains(e) ||
                e is IVertex p && vertices.Contains(p))).ToArray();
            // 轮廓上的一个端点不能单独证明高度。独立控制、虚拟交点由原设计负责。
            var height=lengths.Any(d=>d.Refs.Length>=2 && d.Refs.Any(e=>(e is IEdge or IVertex or IFace2) &&
                !legs.Contains(e) && !vertices.Contains(e as IVertex)) &&
                (audit?.Value(d.D)??ReadValue(d.D))>b.Thickness+Rules.StationTolerance);
            if(!height) SheetUncertain(id+"SM11 请核对成型高度、起止位置及设计基准。",findings);
            foreach(var item in lengths.Where(d=>d.Refs.Any(e=>e is ISketchPoint)))
            {
                var vertex=item.Refs.OfType<ISketchPoint>().First();
                var lines=(vertex.GetRelations() as object[]??Array.Empty<object>()).OfType<ISketchRelation>()
                    .Where(r=>!r.Suppressed).SelectMany(r=>r.GetEntities() as object[]??Array.Empty<object>())
                    .OfType<ISketchSegment>().Distinct().ToArray();
                Need(id+"SM18 原生理论交点与两侧延长线",lines.Distinct().Count()==2 &&
                    item.Refs.Contains(b.First.Entity) && item.Refs.Contains(b.Second.Entity));
            }
            foreach(var next in bends.Where(other=>other.View==b.View && !Equals(other.Wall,b.Wall)))
            {
                var join=new[]{b.First,b.Second}.FirstOrDefault(l=>Equals(l.Entity,next.First.Entity)||Equals(l.Entity,next.Second.Entity));
                if(join.Entity==null || checkedPairs.Contains((next.Wall,b.Wall)) || !checkedPairs.Add((b.Wall,next.Wall))) continue;
                var a=Equals(join.Entity,b.First.Entity)?b.Second:b.First;
                var z=Equals(join.Entity,next.First.Entity)?next.Second:next.First;
                if(!Distance(b,a,z,id+"SM16 相邻折边间距"))
                    Need(id+"SM16 折弯共同基准与各级高度",height && lengths.Any(d=>d.Refs.Contains(z.Entity)));
            }
            if(b.Return || b.Feature?.GetTypeName2()=="Hem")
            {
                var g=b.View;
                var gap=b.Arc.Radius*2;
                if(gap>Rules.StationTolerance) Distance(b,b.First,b.Second,id+"SM17 开口间隙");
                var leg=b.First.Length<=b.Second.Length?b.First:b.Second;
                Need(id+"SM17 翻边长度与折返方向",b.Return && lengths.Any(d=>d.Refs.Contains(leg.Entity) &&
                    d.Refs.Length>=2 && EquivalentValue(Math.Abs(audit?.Value(d.D)??ReadValue(d.D)),leg.Length/g.Scale)));
                continue;
            }
            var angles=dims.Where(d=>d.Kind==swDimensionType_e.swAngularDimension &&
                wall.Any(x=>d.View==x.View && d.Refs.Contains(x.First.Entity) && d.Refs.Contains(x.Second.Entity))).ToArray();
            if(b.Square)
            {
                foreach(var d in angles.Where(d=>EquivalentValue(audit?.Value(d.D)??ReadValue(d.D),Math.PI/2) &&
                    CanReplacePlainDimension(d.D)))
                    if(inspect) findings.Add(id+"SM14 正交关系已明确，请核对普通直角标注。");
                    else HideDimension(d.D);
                continue;
            }
            var included=Math.PI-b.Arc.Sweep;
            if(angles.Any(d=>Math.Abs((audit?.Value(d.D)??ReadValue(d.D))-included)<=SheetAngleTolerance)) continue;
            // 同一折弯已有其他视图或外侧角度时先保留，不能用另一侧的补角覆盖。
            if(!inspect && angles.Length==0 && !dims.Any(d=>d.Kind==swDimensionType_e.swAngularDimension &&
                (d.Refs.Any(legs.Contains) || b.Feature!=null && DimensionParameter(d.D) is Dimension owner &&
                Equals(owner.GetFeatureOwner(),b.Feature))) && included>SheetAngleTolerance)
            {
                var g=b.View;
                var box=g.Bounds;
                var x=b.Arc.Center[0]<box.X?box.Left-Offset*2:box.Right+Offset*2;
                var y=b.Arc.Center[1]<box.Y?box.Bottom-Offset*2:box.Top+Offset*2;
                if(CanPlace(x,y) && TryCreate(g,b.First.Entity,b.Second.Entity,included,swDimensionType_e.swAngularDimension,
                    ()=>document.AddDimension2(x,y,0) as IDisplayDimension,
                    verify:d=>Math.Abs(ReadValue(d)-included)<=SheetAngleTolerance && BendAngleAttached(d,b))) continue;
            }
            SheetUncertain(id+"SM15 请核对成型夹角、设计角度及两侧实体引用。",findings);
        }
        // 只在同一折弯工艺特征内自动合注，无法证明工艺相同的导入壁逐处保留。
        foreach(var group in bends.GroupBy(b=>(Process:b.Feature!=null && BendFeature(b.Feature.GetTypeName2())?
            (object)b.Feature:b.Wall,R:Math.Round(b.Arc.Radius/Rules.StationTolerance),T:Math.Round(b.Thickness/Rules.StationTolerance))))
        {
            var members=group.OrderByDescending(m=>m.View.Scale).ToArray();
            int count=members.Select(m=>m.Wall).Distinct().Count();
            var radius=members[0].Arc.Radius;
            var id=title+"SM12 折弯内 R"+Millimetres(radius)+" 共 "+count+" 处";
            var radial=dims.Where(d=>d.Kind==swDimensionType_e.swRadialDimension &&
                members.Any(m=>d.Refs.Contains(m.Arc.Edge) || d.Refs.Contains(m.Wall))).ToArray();
            bool UsesStandardRadius(SheetBend b)=>b.Feature?.GetDefinition() switch
            {
                IEdgeFlangeFeatureData flange => flange.UseDefaultBendRadius,
                IOneBendFeatureData bend => bend.UseDefaultBendRadius,
                ISketchedBendFeatureData bend => bend.UseDefaultBendRadius,
                IBaseFlangeFeatureData flange => !flange.OverrideRadius,
                _ => HistoryFree(b.Wall) && bends.Where(other=>Equals(other.Wall.GetBody(),b.Wall.GetBody()))
                    .All(other=>other.Square && EquivalentValue(other.Arc.Radius,radius))
            };
            if(members.All(b=>b.Square && UsesStandardRadius(b)) &&
                radial.All(d=>CanReplaceWithFilletCount(d.D,count)))
            {
                if(inspect && radial.Length>0)
                    findings.Add(id+" · 常规 90° 折弯半径在成型图可省略。");
                else if(!inspect)
                    foreach(var d in radial) HideDimension(d.D);
                foreach(var b in members)
                {
                    verifiedBendWalls.Add(b.Wall);
                    verifiedBendWalls.Add(b.Outside);
                }
                if(inspect) audit.Coverage.Set(id,true);
                continue;
            }
            var verified=radial.FirstOrDefault(d=>EquivalentValue(audit?.Value(d.D)??ReadValue(d.D),radius) &&
                (count==1 || Rules.FilletCountMatches(audit?.Prefix(d.D)??d.D.GetText(TextPrefix),count)) &&
                RadiusTipFits(d.D,members.Where(m=>m.View==d.View && d.Refs.Contains(m.Arc.Edge)).Select(m=>m.Arc).ToArray())==true);
            if(verified.D!=null)
            {
                if(radial.Length>1) findings.Add(id+"，请核对重复标注和独立公差。");
                foreach(var m in members)
                {
                    verifiedBendWalls.Add(m.Wall);
                    verifiedBendWalls.Add(m.Outside);
                }
                if(inspect) audit.Coverage.Set(id,true);
                continue;
            }
            if(!inspect && radial.Length==0 && members.All(m=>EquivalentValue(m.Arc.Radius,radius)))
            {
                var placed=false;
                foreach(var m in members)
                {
                    if(!OutsideRadiusPosition(m.View,m.Arc,null,out var x,out var y)) continue;
                    placed=TryCreate(m.View,m.Arc.Edge,null,radius,swDimensionType_e.swRadialDimension,
                        ()=>document.AddDimension2(x,y,0) as IDisplayDimension,
                        prepare:d=>{if(count>1) d.SetText(TextPrefix,Rules.RepeatedSizePrefix(count));},
                        verify:d=>SheetRefs(d).Contains(m.Arc.Edge) && RadiusTipFits(d,new[]{m.Arc})==true &&
                            (count==1 || Rules.FilletCountMatches(d.GetText(TextPrefix),count)));
                    if(placed) break;
                }
                if(placed) continue;
            }
            SheetUncertain(id+"，请核对数量、落点和独立公差。",findings);
        }
    }

    // SM22～24 仅在已有展开视图时进入。只读模型参数，不切换活动配置或计算替代展开。
    private void ReviewExistingFlat(IView flat,IView[] formed,List<string> findings)
    {
        var id=flat.GetName2()+" · ";
        try
        {
            if(flat.ReferencedDocument is not IModelDoc2 doc ||
                doc.GetConfigurationByName(flat.ReferencedConfiguration) is not IConfiguration cfg)
            {
                SheetUncertain(id+"SM23 展开配置引用不完整。",findings);
                return;
            }
            var parent=cfg.GetParent();
            if(parent==null) SheetUncertain(id+"SM23 无法追溯展开视图的成型配置。",findings);
            var modelViews=formed.Where(v=>Equals(v.ReferencedDocument,doc) &&
                string.Equals(v.ReferencedConfiguration,parent?.Name,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(modelViews.Length==0) SheetUncertain(id+"SM24 请跨页核对展开配置与成型配置。",findings);
            if(flat.GetOutline() is not double[] box || box.Length<4 || !(box[2]>box[0] && box[3]>box[1]) ||
                flat.IsBroken() || flat.IsCropped() || !(flat.ScaleDecimal>0))
                SheetUncertain(id+"SM24 展开外形或比例未核实。",findings);

            var features=(doc.FeatureManager.GetFeatures(true) as object[]??Array.Empty<object>()).OfType<IFeature>().ToArray();
            var settings=features.Where(f=>f.GetTypeName2()=="SheetMetal").Select(f=>f.GetDefinition())
                .OfType<ISheetMetalFeatureData>().ToArray();
            bool Reliable(ISheetMetalFeatureData s)
            {
                if(!(s.Thickness>0) || double.IsInfinity(s.Thickness)) return false;
                return (swBendAllowanceTypes_e)s.BendAllowanceType switch
                {
                    swBendAllowanceTypes_e.swBendAllowanceKFactor=>s.KFactor>=0 && s.KFactor<=1,
                    swBendAllowanceTypes_e.swBendAllowanceBendTable=>!string.IsNullOrWhiteSpace(s.BendTableFile) &&
                        System.IO.Path.IsPathRooted(s.BendTableFile) && System.IO.File.Exists(s.BendTableFile),
                    swBendAllowanceTypes_e.swBendAllowanceDirect=>s.BendAllowance>0,
                    _=>s.GetCustomBendAllowance()!=null
                };
            }
            if(settings.Length==0 || !string.Equals(doc.ConfigurationManager.ActiveConfiguration?.Name,parent?.Name,
                StringComparison.OrdinalIgnoreCase) || settings.Any(s=>!Reliable(s)))
                SheetUncertain(id+"SM23 请核对模型原有板厚、折弯扣除、系数或折弯表。",findings);
            var n=flat.GetBendLineCount();
            var lines=(flat.GetBendLines() as object[]??Array.Empty<object>()).OfType<ISketchSegment>().Where(s=>s.IsBendLine()).ToArray();
            if(n!=lines.Length || n==0 && features.Any(f=>BendFeature(f.GetTypeName2()) && f.GetTypeName2()!="SMBaseFlange"))
                SheetUncertain(id+"SM24 折弯线数量及显示待核对。",findings);
            if(n>0)
            {
                var notes=(flat.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>().Where(t=>t.IsBendLineNote).ToArray();
                var covered=new HashSet<ISketchSegment>();
                foreach(var note in notes)
                {
                    bool up=false;
                    double angle=0,radius=0;
                    object points=null;
                    if(!note.GetBendLineValues2(ref up,ref angle,ref radius,ref points) ||
                        !(Math.Abs(angle)>0 && radius>=0) || points==null || string.IsNullOrWhiteSpace(note.GetText()) ||
                        note.GetAnnotation() is not IAnnotation a || audit.Dangling(a) ||
                        a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    var linked=audit.Attached(a).OfType<ISketchSegment>().Where(lines.Contains).ToArray();
                    if(linked.Length!=1 || !covered.Add(linked[0])) continue;
                    PluginDiagnosticLog.Record("展开折弯",id+(up?"向上":"向下")+" · "+angle+" · 内半径 "+radius);
                }
                if(!flat.ShowSheetMetalBendNotes || covered.Count!=n)
                    SheetUncertain(id+"SM24 请按实际折弯线核对方向、角度和折弯表。",findings);
            }
            // 仅凭展开外接框或孔数相同，无法证明跨折弯切口逐一对应。
            var geometry=ReadGeometry(flat,true);
            if(geometry.Lines.Count==0 && geometry.Arcs.Count==0)
                SheetUncertain(id+"SM24 未读取到有效展开轮廓。",findings);
            if(geometry.Circles.Count>0 || geometry.Arcs.Count>0 || features.Any(f=>f.GetTypeName2() is "Cut" or "CutExtrude" or "HoleWzd"))
                SheetUncertain(id+"SM20/24 请核对展开孔槽、切口及成型加工面的一一对应。",findings);
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            RecordNativeAnnotation("展开视图",flat,ex);
            SheetUncertain(id+"SM24 展开视图的关联或折弯数据读取不完整。",findings);
        }
    }
}
