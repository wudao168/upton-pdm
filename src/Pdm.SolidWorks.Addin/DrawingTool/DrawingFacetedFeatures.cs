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
    private sealed class Facet
    {
        internal ProjectedEdge Edge;
        internal IFace2 Wall;
        internal double[] Normal;
        internal double[] First;
        internal double[] Last;
    }

    private sealed class FacetedProfile
    {
        internal ViewGeometry End;
        internal IFace2 Entry;
        internal Facet[] Sides;
        internal double[] Axis;
        internal bool Internal;
        internal bool Regular;
    }

    private static double FacetDot(double[] a,double[] b) => a[0]*b[0]+a[1]*b[1]+a[2]*b[2];
    private static double FacetComponent(double[] vector,double[] frame,int axis) =>
        vector[0]*frame[axis]+vector[1]*frame[axis+3]+vector[2]*frame[axis+6];

    // 必须是轴向平壁包围的实轮廓。普通板厚、异面重叠和孤立的平行线不进入对边距规则。
    private IEnumerable<FacetedProfile> FacetedProfiles(ViewGeometry end,
        (IEdge Edge,double[] Axis)[] skins,
        Func<IFace2,IEdge[]> edges,Func<IEdge,IFace2[]> adjacent)
    {
        if(end.Scale<=0 || end.View.IsBroken() || end.View.IsCropped() || end.View.IsFlatPatternView() ||
            end.View.GetBreakOutSectionCount()>0 || end.Lines.Count<4 || end.Lines.Count>EntityLimit ||
            end.View.ModelToViewTransform?.ArrayData is not double[] matrix || matrix.Length<13) yield break;
        var normal=new[]{matrix[2],matrix[5],matrix[8]};
        var lines=end.Lines.Where(l=>l.Entity is IEdge).ToLookup(l=>l.Entity);
        var tol=Rules.StationTolerance*end.Scale;
        var faces=lines.SelectMany(l=>adjacent((IEdge)l.Key)).Distinct();
        foreach(var face in faces)
        {
            stop.ThrowIfCancellationRequested();
            if(face.Normal is not double[] n || n.Length<3 || FacetDot(n,normal)<1-1e-8 ||
                face.GetLoops() is not object[] loops) continue;
            foreach(var loop in loops.OfType<ILoop2>())
            {
                if(loop.GetEdges() is not object[] boundary || boundary.Length<3 || boundary.Length>EntityLimit ||
                    boundary.Any(edge=>lines[edge].Count()!=1)) continue;
                bool inside=!loop.IsOuter();
                var profile=new List<Facet>();
                foreach(var line in boundary.Select(edge=>lines[edge].Single()))
                {
                    var edge=(IEdge)line.Entity;
                    var candidates=adjacent(edge).Where(w=>!Equals(w,face) &&
                        w.Normal is double[] v && v.Length>=3 && Math.Abs(FacetDot(v,normal))<1e-8).Take(2).ToArray();
                    if(candidates.Length!=1 || line.Length<=tol ||
                        edge.GetStartVertex() is not IVertex start || edge.GetEndVertex() is not IVertex finish ||
                        start.GetPoint() is not double[] first || finish.GetPoint() is not double[] last) break;
                    var wall=candidates[0];
                    profile.Add(new Facet{Edge=line,Wall=wall,Normal=(double[])wall.Normal,First=first,Last=last});
                }
                if(profile.Count!=boundary.Length || profile.Select(s=>s.Wall).Distinct().Count()!=profile.Count) continue;
                var center=new[]{profile.Average(s=>(s.Edge.Start[0]+s.Edge.End[0])/2),
                    profile.Average(s=>(s.Edge.Start[1]+s.Edge.End[1])/2)};
                double Signed(Facet f,double[] point)=>(point[0]-f.Edge.Start[0])*FacetComponent(f.Normal,matrix,0)+
                    (point[1]-f.Edge.Start[1])*FacetComponent(f.Normal,matrix,1);
                double Margin(Facet f)=>(inside?1:-1)*Signed(f,center);
                if(profile.Any(s=>Margin(s)<=tol ||
                    profile.Any(t=>(inside?-1:1)*Signed(s,t.Edge.Start)>tol ||
                        (inside?-1:1)*Signed(s,t.Edge.End)>tol))) continue;
                var regular=profile.All(s=>Math.Abs(Margin(s)-Margin(profile[0]))<=tol &&
                    Math.Abs(s.Edge.Length-profile[0].Edge.Length)<=tol &&
                    profile.Where(t=>t!=s && s.Edge.Touches(t.Edge)).Count(t=>
                        Math.Abs(FacetDot(s.Normal,t.Normal)-Math.Cos(2*Math.PI/profile.Count))<=1e-6)==2);
                // 内矩形沉台由 PK/D230 处理。仅正四方或更多边的凸形开口进入内多边形核对。
                if(inside && (profile.Count<4 || profile.Count==4 && !regular)) continue;
                if(!inside)
                {
                    var skin=skins.Where(s=>Rules.TrueShape(FacetComponent(new[]{s.Axis[3],s.Axis[4],s.Axis[5]},matrix,2)) &&
                        Rules.ProjectPoint(s.Axis,matrix) is double[] p && Math.Abs(p[0]-center[0])<=tol &&
                        Math.Abs(p[1]-center[1])<=tol).Select(s=>s.Edge).ToArray();
                    if(skin.Length==0) continue;
                    var skinEdges=new HashSet<IEdge>(skin);
                    var joiningFaces=profile.SelectMany(s=>edges(s.Wall)).SelectMany(e=>adjacent(e)).Distinct();
                    if(!joiningFaces.Any(w=>edges(w).Any(skinEdges.Contains))) continue;
                }
                var origin=Enumerable.Range(0,3).Select(i=>profile.Average(s=>(s.First[i]+s.Last[i])/2)).ToArray();
                yield return new FacetedProfile{End=end,Entry=face,Sides=profile.ToArray(),
                    Axis=origin.Concat(normal).Append(0d).ToArray(),Internal=inside,Regular=regular};
            }
        }
    }

    private static bool FacetWidthType(IDisplayDimension dimension) =>
        (swDimensionType_e)dimension.Type2 is swDimensionType_e.swLinearDimension or
            swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension;

    private bool FacetHasAngle(IEnumerable<(ViewGeometry Geometry,IDisplayDimension Dimension)> dimensions,
        IFace2 first,IFace2 second,double angle)
    {
        return dimensions.Any(t=>{
            var d=t.Dimension;
            if(d.Type2!=(int)swDimensionType_e.swAngularDimension ||
                audit!=null && !Qualified(t.Geometry.View,d) || ReferenceOnly(d,audit)) return false;
            var value=audit?.Value(d)??ReadValue(d);
            if(!EquivalentValue(value,angle) && !EquivalentValue(value,Math.PI-angle)) return false;
            var refs=SheetRefs(d);
            bool Attached(object e,IFace2 face)=>Equals(e,face) || AdjacentFaces(e).Contains(face);
            return refs.Length==2 && (Attached(refs[0],first) && Attached(refs[1],second) ||
                Attached(refs[1],first) && Attached(refs[0],second));
        });
    }

    private void ReviewFacetedProfiles(ViewGeometry[] views,List<string> findings)
    {
        foreach(var group in views.Where(g=>g.View.ReferencedDocument is IPartDoc && g.Scale>0 &&
            !DrawingSheetLayout.Isometric(g.View)).GroupBy(g=>(g.View.ReferencedDocument,g.View.ReferencedConfiguration)))
        try
        {
            var scope=group.ToArray();
            if(scope.Length<2 || string.IsNullOrWhiteSpace(group.Key.ReferencedConfiguration)) continue;
            var first=scope[0].View;
            if(!scope.Any(g=>g.Lines.Count>=4 && g.Lines.Count<=EntityLimit)) continue;
            var model=(IModelDoc2)group.Key.ReferencedDocument;
            // 实体拓扑查询仅用于当前引用配置，复用本轮的正投影和轴段圆边。
            if(!string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,group.Key.ReferencedConfiguration,
                StringComparison.OrdinalIgnoreCase)) continue;
            var arcs=scope.SelectMany(g=>g.Rims.Concat(g.Circles).Concat(g.EndArcs)).Where(r=>r.Entity is IEdge &&
                r.Axis?.Length>=7).GroupBy(r=>r.Entity).Select(s=>s.First()).Where(ShaftRim)
                .Select(r=>(Edge:(IEdge)r.Entity,r.Axis)).ToArray();
            var cachedEdges=new Dictionary<IFace2,IEdge[]>();
            IEdge[] Edges(IFace2 face)
            {
                if(!cachedEdges.TryGetValue(face,out var edges))
                    cachedEdges[face]=edges=(face.GetEdges() as object[]??Array.Empty<object>()).OfType<IEdge>().ToArray();
                return edges;
            }
            var cachedFaces=new Dictionary<IEdge,IFace2[]>();
            IFace2[] Adjacent(IEdge edge)
            {
                if(!cachedFaces.TryGetValue(edge,out var faces)) cachedFaces[edge]=faces=AdjacentFaces(edge).ToArray();
                return faces;
            }
            var profiles=new List<FacetedProfile>();
            foreach(var g in scope)
            foreach(var shape in FacetedProfiles(g,arcs,Edges,Adjacent))
                if(!profiles.Any(previous=>previous.Internal==shape.Internal && previous.Sides.Length==shape.Sides.Length &&
                    previous.Sides.All(a=>shape.Sides.Any(b=>Equals(a.Wall,b.Wall))))) profiles.Add(shape);
            if(profiles.Count==0) continue;
            if(profiles.Any(p=>p.Internal))
            {
                var extra=SheetModelViews((IDrawingDoc)document).Where(v=>!scope.Any(g=>g.View==v) &&
                    Equals(v.ReferencedDocument,model) && v.ReferencedConfiguration==group.Key.ReferencedConfiguration &&
                    (v.GetSection()!=null || v.GetBreakOutSectionCount()>0) &&
                    profiles.Any(p=>p.Internal && AxialProjection(v,p.Axis,out _,out _)));
                scope=scope.Concat(extra.Select(v=>ReadGeometry(v,true,partCoordinates:true))).ToArray();
            }
            var dimensions=new Dictionary<ViewGeometry,IDisplayDimension[]>();
            IDisplayDimension[] Dims(ViewGeometry g)
            {
                if(!dimensions.TryGetValue(g,out var items))
                    dimensions[g]=items=audit?.Dimensions(g.View)??Dimensions(g.View).ToArray();
                return items;
            }
            var angles=scope.SelectMany(g=>Dims(g)
                .Where(d=>d.Type2==(int)swDimensionType_e.swAngularDimension).Select(d=>(g,d))).ToArray();
            bool Valid(ViewGeometry g,IDisplayDimension d,double value) => FacetWidthType(d) && !ReferenceOnly(d,audit) &&
                (audit==null || Qualified(g.View,d)) && EquivalentValue(audit?.Value(d)??ReadValue(d),value);

            var circularOpenings=scope.SelectMany(v=>v.Circles.Select(h=>(View:v,Hole:h)))
                .Where(t=>t.Hole.Axis?.Length>=6).GroupBy(t=>t.Hole.Entity).Select(t=>t.First()).ToArray();
            foreach(var p in profiles)
            {
                stop.ThrowIfCancellationRequested();
                var g=p.End;
                var key=g.View.GetName2()+" · "+(p.Internal?"内":"外")+p.Sides.Length+"边形（"+
                    Millimetres(p.Sides[0].Edge.Start[0])+"，"+Millimetres(p.Sides[0].Edge.Start[1])+"） · ";
                void Check(string item,bool shown)
                {
                    var noControl=audit!=null && !g.HasUnverifiedCurves && g.Scale>0 && !g.View.IsBroken() && !g.View.IsCropped() &&
                    p.Sides.Length>=3 && Dims(g).Length==0 &&
                    !OtherEvidence(g.View,null,p.Sides.SelectMany(s=>new object[]{s.Wall,s.Edge.Entity}).ToArray());
                audit?.Coverage.Set(key+item,shown?true:noControl?false:null);
                    if(!shown) findings.Add(key+item+"，请核对原生标注及实体引用。");
                }
                if(g.View.ModelToViewTransform?.ArrayData is not double[] frame || frame.Length<13) continue;
                var pairs=(from i in Enumerable.Range(0,p.Sides.Length)
                    let a=p.Sides[i]
                    from b in p.Sides.Skip(i+1)
                    where FacetDot(a.Normal,b.Normal)<-1+1e-8
                    let distance=Math.Abs(FacetDot(a.First.Zip(b.First,(x,y)=>x-y).ToArray(),a.Normal))
                    where distance>Rules.StationTolerance
                    let aligned=a.Edge.Aligned(true) || a.Edge.Aligned(false)
                    orderby aligned descending,a.Edge.Length descending
                    select (A:a,B:b,Width:distance,Aligned:aligned)).ToArray();
                bool References(IDisplayDimension d,Facet a,Facet b)
                {
                    var refs=SheetRefs(d);
                    bool Links(object r,Facet side)=>Equals(r,side.Wall) || Equals(r,side.Edge.Entity) ||
                        r is IEdge edge && Adjacent(edge).Contains(side.Wall);
                    return refs.Length==2 &&
                        (Links(refs[0],a) && Links(refs[1],b) || Links(refs[1],a) && Links(refs[0],b));
                }
                bool Has(Facet a,Facet b,double width,ViewGeometry v) =>
                    Dims(v).Any(d=>Valid(v,d,width) && References(d,a,b));
                bool Add(Facet a,Facet b,double width,bool aligned)
                {
                    if(audit!=null || scope.Any(v=>Dims(v).Any(d=>References(d,a,b)))) return false;
                    bool Match(IDisplayDimension d)=>Valid(g,d,width) && References(d,a,b);
                    var n0=FacetComponent(a.Normal,frame,0);
                    var n1=FacetComponent(a.Normal,frame,1);
                    var midX=(a.Edge.Start[0]+a.Edge.End[0]+b.Edge.Start[0]+b.Edge.End[0])/4;
                    var midY=(a.Edge.Start[1]+a.Edge.End[1]+b.Edge.Start[1]+b.Edge.End[1])/4;
                    bool made;
                    if(aligned)
                    {
                        var horizontal=Math.Abs(n0)>Math.Abs(n1);
                        made=AddLinear(g,a.Edge.Entity,b.Edge.Entity,width,horizontal,pitch.First,
                            midpoint:horizontal?midX:midY,verify:Match);
                    }
                    else
                    {
                        var tangent=Math.Max(g.Bounds.Width,g.Bounds.Height)/2+pitch.First;
                        var x=midX-n1*tangent;
                        var y=midY+n0*tangent;
                        if(!CanPlace(x,y)) { x=midX+n1*tangent; y=midY-n0*tangent; }
                        made=CanPlace(x,y) && TryCreate(g,a.Edge.Entity,b.Edge.Entity,width,swDimensionType_e.swLinearDimension,
                            ()=>document.AddDimension2(x,y,0) as IDisplayDimension,verify:Match);
                    }
                    if(made) dimensions.Remove(g);
                    return made;
                }
                if(p.Regular && pairs.Length>0)
                {
                    var inEnd=pairs.Any(pair=>Has(pair.A,pair.B,pair.Width,g));
                    var elsewhere=!inEnd && pairs.Any(pair=>scope.Any(v=>v!=g && Has(pair.A,pair.B,pair.Width,v)));
                    if(!inEnd && !elsewhere) inEnd=pairs.Any(pair=>Add(pair.A,pair.B,pair.Width,pair.Aligned));
                    Check("代表性对边距",inEnd || elsewhere);
                    if(!inEnd && elsewhere) findings.Add(key+"建议在完整端视图集中表达对边距，保留原有公差。");
                }
                else
                {
                    foreach(var pair in pairs)
                        Check("独立对边距 "+Millimetres(pair.Width)+"（"+Millimetres(pair.A.Edge.Start[0])+
                            "，"+Millimetres(pair.A.Edge.Start[1])+"）",
                            scope.Any(v=>Has(pair.A,pair.B,pair.Width,v)) || Add(pair.A,pair.B,pair.Width,pair.Aligned));
                    Check("各独立棱面的位置",FacetLocations(p,frame,Dims(g)));
                }
                ReviewFacetDepth(p,scope,Edges,Adjacent,Dims,dimensions,Check);
                var wallSet=new HashSet<IFace2>(p.Sides.Select(s=>s.Wall));
                foreach(var opening in circularOpenings)

                {
                    var (face,holeWall)=opening.View.OpeningFor(opening.Hole);
                    if(face==null || holeWall==null || !wallSet.Contains(face)) continue;
                    var (x,y)= (opening.Hole.X,opening.Hole.Y);
                    var vector=opening.Hole.Axis.Skip(3).Take(3).ToArray();
                    if(Math.Abs(vector.Zip(p.Axis.Skip(3),(x1,y1)=>x1*y1).Sum())>=1e-6) continue;
                    var cos=Math.Abs(FacetDot(vector,(double[])face.Normal));
                    var resolved=Rules.TrueShape(cos) || FacetHasAngle(angles,face,holeWall,
                        Math.Acos(Math.Max(0,Math.Min(1,cos))));
                    Check("径向孔相对棱面方向（"+Millimetres(x)+"，"+Millimetres(y)+"）",resolved);
                }
            }
            // FT17 复核已存在的数量声明。在同一制造特征内，从真实实例分布确认适用范围。
            // 没有设计证据时仍由各实例独立检查，避免把相同投影宽度当成加工要求一致。
            foreach(var profile in profiles)
            {
                var g=profile.End;
                var owner=profile.Sides.Select(s=>s.Wall.GetFeature()).Distinct().ToArray();
                if(owner.Length!=1 || owner[0] is not IFeature feature) continue;
                var walls=new HashSet<IFace2>(profile.Sides.Select(s=>s.Wall));
                foreach(var d in Dims(g).Where(FacetWidthType))
                {
                    var prefix=audit?.Prefix(d)??d.GetText(TextPrefix);
                    var quantity=Rules.SectionQuantity(0,prefix??"");
                    if(quantity<=1 || !SheetRefs(d).OfType<IEdge>().Any(e=>Adjacent(e).Any(walls.Contains))) continue;
                    var value=audit?.Value(d)??ReadValue(d);
                    var cohort=profiles.Where(p=>p.Internal==profile.Internal && p.Regular && profile.Regular &&
                        p.End==g && Equals(p.Entry,profile.Entry) && p.Sides.Length==profile.Sides.Length &&
                        p.Sides.All(s=>Equals(s.Wall.GetFeature(),feature) &&
                            Math.Abs(s.Edge.Length-profile.Sides[0].Edge.Length)<=Rules.StationTolerance*g.Scale &&
                            profile.Sides.Any(t=>Rules.TrueShape(FacetDot(t.Normal,s.Normal))))).ToArray();
                    var key=g.View.GetName2()+" · 防转轮廓数量及各处定位 · "+d.GetNameForSelection();
                    bool SameWidth(FacetedProfile p)
                    {
                        foreach(var a in p.Sides)
                        foreach(var b in p.Sides)
                        {
                            if(FacetDot(a.Normal,b.Normal)>=-1+1e-8) continue;
                            var vector=a.First.Zip(b.First,(x,y)=>x-y).ToArray();
                            if(EquivalentValue(value,Math.Abs(FacetDot(vector,a.Normal)))) return true;
                        }
                        return false;
                    }
                    bool located=cohort.Length==quantity && g.View.ModelToViewTransform?.ArrayData is double[] frame &&
                        cohort.All(p=>SameWidth(p) && FacetLocations(p,frame,Dims(g)));
                    // 数量和位置证据与工艺、公差证据分开记录。
                    audit?.Coverage.Set(key,located?true:null);
                    if(!located) findings.Add(key+"，请核对实际数量、各处位置和首件方向。");
                }
            }
            for(int i=0;i<profiles.Count;i++)
            foreach(var b in profiles.Skip(i+1))
            {
                var a=profiles[i];
                if(a.Internal || b.Internal || !a.Regular || !b.Regular ||
                    AxisDistance(a.Axis,b.Axis)<=Rules.StationTolerance || !SameAxis(a.Axis,b.Axis)) continue;
                var nearest=b.Sides.OrderByDescending(s=>Math.Abs(FacetDot(s.Normal,a.Sides[0].Normal))).First();
                var cos=Math.Abs(FacetDot(nearest.Normal,a.Sides[0].Normal));
                if(Rules.TrueShape(cos)) continue;
                var phase=Math.Acos(Math.Max(0,Math.Min(1,cos)));
                var shown=a.Sides.Any(s=>b.Sides.Any(t=>!Rules.TrueShape(FacetDot(s.Normal,t.Normal)) &&
                    FacetHasAngle(angles,s.Wall,t.Wall,
                    Math.Acos(Math.Max(0,Math.Min(1,Math.Abs(FacetDot(s.Normal,t.Normal))))))));
                var key=first.GetName2()+" · 扳手位 "+a.End.View.GetName2()+" 与 "+b.End.View.GetName2()+" 的相对方向";
                audit?.Coverage.Set(key,shown?true:null);
                if(!shown) findings.Add(key+"，请核对实际棱面及安装基准（最近平面夹角 "+(phase*180/Math.PI).ToString("0.###")+"°）。");
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            RecordNativeAnnotation("多边形及扳手位",group.First().View,ex);
            findings.Add(group.First().View.GetName2()+" · 多边形轮廓或端面引用未能完整读取。");
        }
    }

    private bool FacetLocations(FacetedProfile p,double[] frame,IDisplayDimension[] dimensions)
    {
        // 非等边轮廓的斜边通常需要设计坐标或角度。这里只承认可直接核实的实边与设计基准。
        var g=p.End;
        var spans=ReadLinearSpans(g.View,dimensions);
        foreach(var side in p.Sides)
        {
            var x=FacetComponent(side.Normal,frame,0);
            var y=FacetComponent(side.Normal,frame,1);
            if(!Rules.TrueShape(x) && !Rules.TrueShape(y)) return false;
            var horizontal=Rules.TrueShape(x);
            var i=horizontal?0:1;
            if(LocationOrigin(g,horizontal,null) is not Anchor basis || basis.Entity==null) return false;
            double origin=Coordinate(basis,horizontal),station=side.Edge.Start[i];
            if(Rules.DatumStation(origin,station,g.Scale)) continue;
            if(!spans.Any(s=>s.Horizontal==horizontal && Rules.MeasuredExtremes(s.Start,s.End,
                Math.Min(origin,station),Math.Max(origin,station),g.Scale) &&
                !ReferenceOnly(s.Dimension,audit) && (audit==null || Qualified(g.View,s.Dimension)) &&
                SheetRefs(s.Dimension).Contains(basis.Entity) && SheetRefs(s.Dimension).Contains(side.Edge.Entity)))
                return false;
        }
        return true;
    }

    private void ReviewFacetDepth(FacetedProfile p,ViewGeometry[] scope,
        Func<IFace2,IEdge[]> edges,Func<IEdge,IFace2[]> adjacent,
        Func<ViewGeometry,IDisplayDimension[]> dims,
        Dictionary<ViewGeometry,IDisplayDimension[]> dimensionCache,Action<string,bool> check)
    {
        var dir=p.Axis.Skip(3).Take(3).ToArray();
        var entry=FacetDot(p.Axis,dir);
        var stations=new List<double>();
        var stops=new List<IEdge>();
        var wallEdges=new HashSet<IEdge>();
        double Station(double[] point)=>FacetDot(point,dir);
        foreach(var facet in p.Sides)
        {
            var measured=new List<(IEdge Edge,double A,double B)>();
            foreach(var edge in edges(facet.Wall))
            {
                wallEdges.Add(edge);
                if(edge.GetStartVertex() is IVertex first && edge.GetEndVertex() is IVertex last &&
                    first.GetPoint() is double[] a && last.GetPoint() is double[] b)
                    measured.Add((edge,Station(a),Station(b)));
            }
            if(measured.Count==0) continue;
            var end=measured.Min(s=>Math.Min(s.A,s.B));
            stations.Add(end);
            stops.AddRange(measured.Where(s=>Math.Abs(s.A-end)<=Rules.StationTolerance &&
                Math.Abs(s.B-end)<=Rules.StationTolerance).Select(s=>s.Edge));
        }
        var name=p.Internal?"入口至有效直壁底的深度":"两端实棱之间的轴向长度";
        if(stations.Count!=p.Sides.Length || stations.Max()-stations.Min()>Rules.StationTolerance ||
            entry-stations.Min()<=Rules.StationTolerance || stops.Count==0)
        {
            check(name,false);
            return;
        }
        var endFaces=stops.SelectMany(adjacent).Distinct().Where(f=>f.Normal is double[] normal &&
            normal.Length>=3 && Rules.TrueShape(FacetDot(normal,dir))).ToArray();
        if(p.Internal)
        {
            // 有效直壁可能接锥底、圆角或入口倒角。只有同一平面接通所有壁时才自动补深度。
            bool Shared(IFace2 face)=>p.Sides.All(side=>edges(side.Wall).Any(e=>stops.Contains(e) && adjacent(e).Contains(face)));
            var shared=endFaces.Where(Shared).ToArray();
            if(shared.Length!=1) { check(name,false); return; }
            if(FacetDot((double[])shared[0].Normal,dir)<0) return;
        }
        double endStation=stations.Min();
        double expected=entry-endStation;
        var candidates=new List<(ViewGeometry View,bool Horizontal,ProjectedEdge Top,ProjectedEdge Bottom,double A,double B)>();
        var valid=false;
        foreach(var g in scope)
        {
            if(g==p.End || g.View.IsCropped() || g.View.IsBroken() ||
                !AxialProjection(g.View,p.Axis,out var horizontal,out _) ||
                g.View.ModelToViewTransform?.ArrayData is not double[] frame) continue;
            var a=Rules.ProjectPoint(p.Axis,frame);
            var point=Enumerable.Range(0,3).Select(k=>p.Axis[k]-expected*dir[k]).ToArray();
            var b=Rules.ProjectPoint(point,frame);
            if(a==null || b==null) continue;
            var i=horizontal?0:1;
            bool At(ProjectedEdge l,double value)=>Rules.DatumStation(l.Start[i],value,g.Scale) &&
                Rules.DatumStation(l.End[i],value,g.Scale);
            // 入口端面在剖视中可能延伸到多边形之外，但必须属于本特征的真实入口面。
            var top=g.Lines.FirstOrDefault(l=>l.Entity is IEdge e && At(l,a[i]) &&
                (wallEdges.Contains(e) || adjacent(e).Contains(p.Entry)));
            var bottom=g.Lines.FirstOrDefault(l=>l.Entity is IEdge e && At(l,b[i]) &&
                (stops.Contains(e) || adjacent(e).Any(endFaces.Contains) && adjacent(e).Any(f=>p.Sides.Any(s=>Equals(s.Wall,f)))));
            bool EndRef(object e,double position,bool fromTop)
            {
                var endpoint=fromTop?top:bottom;
                if(endpoint.Entity!=null && Equals(endpoint.Entity,e)) return true;
                if(e is IVertex vertex && vertex.GetPoint() is double[] vertexPoint &&
                    Rules.ProjectPoint(vertexPoint,frame) is double[] projected &&
                    Rules.DatumStation(projected[i],position,g.Scale))
                    return g.Lines.Any(l=>l.Entity is IEdge line && wallEdges.Contains(line) &&
                        (Equals(line.GetStartVertex(),vertex)||Equals(line.GetEndVertex(),vertex)));
                return false;
            }
            var proof=ReadLinearSpans(g.View,dims(g)).Any(s=>s.Horizontal==horizontal &&
                Rules.MeasuredExtremes(s.Start,s.End,Math.Min(a[i],b[i]),Math.Max(a[i],b[i]),g.Scale) &&
                !ReferenceOnly(s.Dimension,audit) && (audit==null || Qualified(g.View,s.Dimension)) &&
                SheetRefs(s.Dimension) is {Length:2} refs &&
                refs.Any(e=>EndRef(e,a[i],true)) && refs.Any(e=>EndRef(e,b[i],false)));
            if(proof) { valid=true; break; }
            if(top.Entity==null || bottom.Entity==null ||
                p.Internal && g.View.GetSection()==null && g.View.GetBreakOutSectionCount()==0) continue;
            candidates.Add((g,horizontal,top,bottom,a[i],b[i]));
        }
        if(!valid && audit==null)
            foreach(var c in candidates)
            {
                if(dims(c.View).Any(d=>SheetRefs(d) is {Length:2} refs &&
                    refs.Contains(c.Top.Entity) && refs.Contains(c.Bottom.Entity))) continue;
                if(!AddLinear(c.View,c.Top.Entity,c.Bottom.Entity,expected,c.Horizontal,pitch.First,
                    midpoint:(c.A+c.B)/2,verify:d=>SheetRefs(d) is {Length:2} refs &&
                        refs.Contains(c.Top.Entity) && refs.Contains(c.Bottom.Entity))) continue;
                dimensionCache.Remove(c.View);
                valid=true;
                break;
            }
        check(name+" "+Millimetres(expected),valid);
    }
}
