using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private readonly HashSet<(IView,IEdge)> profileCorners=new();
    private bool addedProfileRadius;
    private readonly Dictionary<IView,IDisplayDimension[]> profileRadii=new();

    // 半开圆弧台阶是带有两个不同站位的真实圆柱壁，两个平面同向。
    // 完整孔口、相反方向的通孔端面和圆角过渡不构成这一加工特征。
    private static (IEdge Edge,int Direction) CurvedStep(IFace2 wall)
    {
        if(wall.GetSurface() is not ISurface surface || !surface.IsCylinder() || !wall.FaceInSurfaceSense() ||
            surface.CylinderParams is not double[] axis || axis.Length<7) return default;
        var axial=Array.FindIndex(axis,3,3,Rules.TrueShape);
        if(axial<3) return default;
        var rounds=CircleEdges(wall,false).Where(r=>SameAxis(r.Circle,axis) && EquivalentValue(r.Circle[6],axis[6]))
            .Take(3).OrderBy(r=>r.Circle[axial-3]).ToArray();
        if(rounds.Length!=2 || Math.Abs(rounds[0].Circle[axial-3]-rounds[1].Circle[axial-3])<=Rules.StationTolerance ||
            rounds.Any(r=>r.Edge.GetCurveParams3() is not ICurveParamData range ||
                Math.Abs(range.UMaxValue-range.UMinValue)<1e-6 || Rules.WholeConeRim(range.UMaxValue-range.UMinValue))) return default;
        var sides=rounds.Select(r=>AdjacentFaces(r.Edge).Where(f=>IsPerpendicularPlane(f,axis))
            .Select(f=>Math.Sign(((double[])f.Normal)[axial-3])).Distinct().ToArray()).ToArray();
        if(sides.Any(s=>s.Length!=1) || sides[0][0]!=sides[1][0]) return default;
        var direction=sides[0][0];
        return (rounds[direction>0?1:0].Edge,(axial-2)*direction);
    }

    private void ReviewCurvedSteps(IEnumerable<ViewGeometry> views,List<string> findings)
    {
        var known=new Dictionary<IFace2,IEdge>();
        var checkedEdges=new HashSet<IEdge>();
        foreach(var g in views.OrderByDescending(v=>v==layoutFront))
        foreach(var arc in g.Arcs.Where(a=>a.TrueShape && a.FaceOn && a.Sweep>0 && a.Sweep<2*Math.PI-1e-6))
        {
            stop.ThrowIfCancellationRequested();
            foreach(var wall in AdjacentFaces(arc.Edge))
            {
                if(!known.TryGetValue(wall,out var edge)) known[wall]=edge=CurvedStep(wall).Edge;
                if(Equals(arc.Edge,edge) && checkedEdges.Add(edge))
                    CheckProfileRound(g,arc,"圆弧台阶",findings,requiredRoot:true);
            }
        }
    }

    private void CheckProfileRound(ViewGeometry g,ProjectedArc arc,string label,List<string> findings,bool requiredRoot=false)
    {
        if(!profileCorners.Add((g.View,arc.Edge))) return;
        var tag=g.View.GetName2()+" · "+label+" R"+Millimetres(arc.Radius)+"（"+
            Millimetres((arc.Center[0]-g.Bounds.Left)/g.Scale)+"，"+Millimetres((arc.Center[1]-g.Bounds.Bottom)/g.Scale)+"）";
        var walls=AdjacentFaces(arc.Edge).Where(f=>f.GetSurface() is ISurface s && s.IsCylinder() &&
            s.CylinderParams is double[] c && SameAxis(c,arc.Rim.Axis) && EquivalentValue(c[6],arc.Radius)).ToArray();
        var found=walls.Any(groupedFilletWalls.ContainsKey);
        var ambiguous=false;
        if(!profileRadii.TryGetValue(g.View,out var radial))
            profileRadii[g.View]=radial=(audit==null?Dimensions(g.View).ToArray():g.OriginalDimensions)
                .Where(d=>(audit?.Kind(d)??g.SheetKind(d))==swDimensionType_e.swRadialDimension).ToArray();
        foreach(var d in radial)
        {
            if(found) break;
            if((audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation a ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            var refs=audit?.Attached(a)??a.GetAttachedEntities3() as object[]??Array.Empty<object>();
            if(!refs.Contains(arc.Edge) && !refs.OfType<IFace2>().Any(walls.Contains) &&
                !refs.OfType<IEdge>().Any(e=>AdjacentFaces(e).Any(walls.Contains))) continue;
            ambiguous=true;
            if((audit!=null?Qualified(g.View,d):!a.IsDangling() && d.ShowDimensionValue && !d.GetOverride() &&
                EquivalentValue(ReadValue(d),arc.Radius)) && (audit==null || EquivalentValue(audit.Value(d),arc.Radius)) &&
                RadiusTipFits(d,new[]{arc})==true) { found=true; break; }
        }
        if(!found && !ambiguous && audit==null && walls.Length==1 &&
            OutsideRadiusPosition(g,arc,null,out var x,out var y))
        {
            found=TryCreate(g,arc.Edge,null,arc.Radius,swDimensionType_e.swRadialDimension,
                ()=>document.AddDimension2(x,y,0) as IDisplayDimension,
                verify:d=>d.ShowDimensionValue && !d.GetOverride() && d.GetAnnotation() is IAnnotation a &&
                    a.GetAttachedEntities3() is object[] refs && refs.Contains(arc.Edge) && RadiusTipFits(d,new[]{arc})==true);
            addedProfileRadius|=found;
        }
        var absent=audit!=null && !found && !ambiguous && !g.HasUnverifiedCurves && walls.Length==1 &&
            requiredRoot && !OtherEvidence(g.View,null,arc.Edge,walls[0]);
        audit?.Coverage.Set(tag,found?true:absent?false:null);
        if(!found) findings.Add(tag+" 请核对圆角尺寸、合注数量及引线落点。");
    }

    // D229～231 从可见边反查正对视图的真实加工面。按面环区分开口与外围，避免投影交叉拼成假轮廓。
    private void ReviewPlaneContours(ViewGeometry g,ProjectedEdge[] edges,ProjectedArc[] arcs,List<string> findings,
        Func<bool,double,double,bool> connected,Func<ProjectedEdge,ProjectedEdge,bool,double,double,double,bool,bool> place)
    {
        if(edges.Length>EntityLimit || g.View.ReferencedDocument is not IPartDoc ||
            g.View.ModelToViewTransform?.ArrayData is not double[] matrix || matrix.Length<13) return;
        var body=g.Bounds.Inset(g.Border);
        var name=g.View.GetName2()+" · ";
        var tol=Rules.StationTolerance*g.Scale;
        var seen=new HashSet<IFace2>();
        var lines=edges.ToLookup(e=>e.Entity);
        var rounds=arcs.ToLookup(a=>(object)a.Edge);
        var bevels=new Dictionary<object,bool>();
        bool Bevel(ProjectedEdge l)
        {
            if(!bevels.TryGetValue(l.Entity,out var value))
                bevels[l.Entity]=value=AdjacentFaces(l.Entity).Any(f=>f.GetFeature() is IFeature t && t.GetTypeName2()=="Chamfer");
            return value;
        }
        var origins=new Dictionary<bool,Anchor?>();
        Anchor? Origin(bool h)
        {
            if(!origins.TryGetValue(h,out var a)) origins[h]=a=LocationOrigin(g,h,null);
            return a;
        }
        bool At(bool h,double station)=>Origin(h) is Anchor a && connected(h,Coordinate(a,h),station);
        bool Locate(bool h,ProjectedEdge target,double station,double offset)
        {
            if(Origin(h) is not Anchor basis || basis.Entity==null) return false;
            var zero=Coordinate(basis,h);
            if(connected(h,zero,station)) return true;
            if(basis.Axis!=null || !(basis.Entity is IVertex or IEdge)) return false;
            RequireProfileSpan(g,h,zero,station);
            return place(new ProjectedEdge(basis.Entity,null,null),target,h,zero,station,offset,false);
        }
        void Check(string key,string item,bool ok,bool certain=false,bool? horizontal=null,params object[] refs)
        {
            audit?.Coverage.Set(key+item,ok?true:certain && !g.HasUnverifiedCurves &&
                !OtherEvidence(g.View,horizontal,refs)?false:null);
            if(!ok) findings.Add(key+"请核对"+item+"及其实体引用。");
        }
        string Point(double x,double y)=> "（"+Millimetres((x-body.Left)/g.Scale)+"，"+Millimetres((y-body.Bottom)/g.Scale)+"）";
        bool Same(double[] a,double[] b)=>Math.Abs(a[0]-b[0])<=tol && Math.Abs(a[1]-b[1])<=tol;
        bool Touch(ProjectedEdge l,double[] p)=>Same(l.Start,p) || Same(l.End,p);
        bool Horizontal(ProjectedEdge e)=>e.Dy<=tol;
        bool Vertical(ProjectedEdge e)=>e.Dx<=tol;
        double Side(bool h,double cross)=>((h?cross>=body.Y:cross<=body.X)?1:-1)*pitch.First;
        void Opening(ProjectedEdge[] boundary,ProjectedArc[] corner)
        {
            if(boundary.Length!=4 || boundary.Count(Horizontal)!=2 || boundary.Count(Vertical)!=2) return;
            var xs=boundary.Where(Vertical).OrderBy(e=>e.Start[0]).ToArray();
            var ys=boundary.Where(Horizontal).OrderBy(e=>e.Start[1]).ToArray();
            var cx=(xs[0].Start[0]+xs[1].Start[0])/2;
            var cy=(ys[0].Start[1]+ys[1].Start[1])/2;
            var key=name+"D230 矩形内开口"+Point(cx,cy)+" · ";
            foreach(var x in xs)
            foreach(var y in ys)
                if(!Touch(x,y.Start) && !Touch(x,y.End) && !corner.Any(r=>Touch(x,r.Start) && Touch(y,r.End) ||
                    Touch(x,r.End) && Touch(y,r.Start))) { Check(key,"四角轮廓",false); return; }
            foreach(var h in new[]{true,false})
            {
                var pair=h?xs:ys;
                var a=pair[0].Start[h?0:1];
                var b=pair[1].Start[h?0:1];
                var mid=h?body.X:body.Y;
                var near=Side(h,h?cy:cx);
                var centered=DesignOrigin(g)==null && Rules.DatumStation((a+b)/2,mid,g.Scale) &&
                    MirrorProfile(g,body,!h);
                if(centered) centered=HasFullAxis(g.View,!h,mid) ||
                    audit==null && InsertFullViewCenterline(g,!h,mid) && HasFullAxis(g.View,!h,mid);
                var direct=RequireProfileSpan(g,h,a,b,true);
                var size=place(pair[0],pair[1],h,a,b,near,direct);
                Check(key,h?"横向全宽":"纵向全高",size,!connected(h,a,b),h,pair[0].Entity,pair[1].Entity);
                var located=centered || At(h,a) || At(h,b);
                if(!located && Origin(h) is Anchor origin)
                {
                    int i=Math.Abs(Coordinate(origin,h)-a)<=Math.Abs(Coordinate(origin,h)-b)?0:1;
                    located=Locate(h,pair[i],i==0?a:b,near+Math.Sign(near)*pitch.Step);
                }
                Check(key,h?"横向位置":"纵向位置",located,Origin(h).HasValue && !centered,h,pair[0].Entity,pair[1].Entity);
            }
            foreach(var r in corner) CheckProfileRound(g,r,"D230 内开口",findings);
        }
        void Steps(ProjectedEdge[] boundary,ProjectedArc[] corner)
        {
            // 连续同向的错台。两壁反向的凹口由 D228 处理，按较长的主体方向确定走向。
            bool Join(ProjectedEdge a,ProjectedEdge b)=>Touch(a,b.Start) || Touch(a,b.End) ||
                corner.Any(r=>Touch(a,r.Start) && Touch(b,r.End) || Touch(a,r.End) && Touch(b,r.Start));
            foreach(var h in new[]{body.Width>=body.Height,body.Width<body.Height})
            {
                int i=h?0:1,j=1-i;
                var flats=boundary.Where(e=>h?Horizontal(e):Vertical(e)).ToArray();
                if(flats.Length<3) continue;
                var transitions=new List<(ProjectedEdge Edge,ProjectedEdge From,ProjectedEdge To)>();
                foreach(var edge in boundary.Where(e=>h?Vertical(e):Horizontal(e)))
                {
                    var at=edge.Start[i];
                    var two=flats.Where(f=>Join(edge,f)).OrderBy(f=>Math.Min(f.Start[i],f.End[i])).ToArray();
                    if(two.Length!=2 || Math.Max(two[0].Start[i],two[0].End[i])>at+tol ||
                        Math.Min(two[1].Start[i],two[1].End[i])<at-tol) continue;
                    transitions.Add((edge,two[0],two[1]));
                }
                var active=transitions.Where(t=>!Bevel(t.Edge) && !Bevel(t.From) && !Bevel(t.To) && transitions.Any(u=>
                    (Equals(u.To.Entity,t.From.Entity) || Equals(t.To.Entity,u.From.Entity)) &&
                    (u.To.Start[j]-u.From.Start[j])*(t.To.Start[j]-t.From.Start[j])>0)).ToArray();
                if(active.Length==0 && transitions.Count==1 && boundary.All(e=>Horizontal(e)||Vertical(e)))
                {
                    var step=transitions[0];
                    if(Bevel(step.Edge) || Bevel(step.From) || Bevel(step.To)) continue;
                    var candidates=new[]{step.From,step.To}.SelectMany(edge=>flats.Where(opposite=>
                        !Equals(opposite.Entity,step.From.Entity) && !Equals(opposite.Entity,step.To.Entity) &&
                        !Bevel(opposite) &&
                        Math.Min(Math.Max(edge.Start[i],edge.End[i]),Math.Max(opposite.Start[i],opposite.End[i]))-
                            Math.Max(Math.Min(edge.Start[i],edge.End[i]),Math.Min(opposite.Start[i],opposite.End[i]))>tol)
                        .Select(opposite=>(Edge:edge,Opposite:opposite,Width:Math.Abs(edge.Start[j]-opposite.Start[j]))))
                        .Where(p=>p.Width>tol).OrderBy(p=>p.Width).ToArray();
                    if(candidates.Length==2 && candidates[1].Width-candidates[0].Width>tol)
                    {
                        var pair=candidates[0];
                        var a=pair.Edge.Start[j];
                        var b=pair.Opposite.Start[j];
                        var at=(pair.Edge.Start[i]+pair.Edge.End[i])/2;
                        RequireProfileSpan(g,!h,a,b);
                        var shown=place(pair.Edge,pair.Opposite,!h,a,b,Side(!h,at),false);
                        Check(name+"台阶上段"+Point(pair.Edge.Start[0],pair.Edge.Start[1])+" · ","实体全宽",
                            shown,!connected(!h,a,b),!h,pair.Edge.Entity,pair.Opposite.Entity);
                    }
                    continue;
                }
                var repeated=RepeatSizes(g,!h,active.Where(t=>Touch(t.Edge,t.From.Start) || Touch(t.Edge,t.From.End))
                    .Where(t=>Touch(t.Edge,t.To.Start) || Touch(t.Edge,t.To.End))
                    .Select(t=>(t.From,t.To,t.Edge,t.To.Length)),findings);
                var used=false;
                foreach(var t in active)
                {
                    double a=t.From.Start[j],b=t.To.Start[j],at=t.Edge.Start[i];
                    used=true;
                    var key=name+"D229 台阶"+Point(t.Edge.Start[0],t.Edge.Start[1])+" · ";
                    Check(key,"共基准位置",Locate(h,t.Edge,at,Side(h,(a+b)/2)),Origin(h).HasValue,h,t.Edge.Entity);
                    RequireProfileSpan(g,!h,a,b);
                    var direct=repeated.Contains((t.From.Entity,t.To.Entity)) || place(t.From,t.To,!h,a,b,Side(!h,at),false);
                    Check(key,"级差",direct || At(!h,a) && At(!h,b),!connected(!h,a,b),!h,t.From.Entity,t.To.Entity);
                }
                if(used) break;
            }
        }
        void Slope(ProjectedEdge line,ProjectedEdge[] boundary)
        {
            if(importedBevelEdges.Contains(line.Entity) || Bevel(line) || line.Entity is not IEdge edge) return;
            var key=name+"D231 斜边"+Point(line.Start[0],line.Start[1])+" · ";
            var neighbors=boundary.Where(l=>!Equals(l.Entity,line.Entity) &&
                (Touch(l,line.Start) || Touch(l,line.End))).ToArray();
            var axis=neighbors.Where(l=>Horizontal(l) || Vertical(l)).OrderByDescending(l=>l.Length).FirstOrDefault();
            var a=line.Start;
            var b=line.End;
            if(edge.GetStartVertex() is not IVertex start || edge.GetEndVertex() is not IVertex end ||
                start.GetPoint() is not double[] p || end.GetPoint() is not double[] q ||
                Rules.ProjectPoint(p,matrix) is not double[] first || Rules.ProjectPoint(q,matrix) is not double[] last)
            { Check(key,"起止顶点",false); return; }
            if(Same(first,b) && Same(last,a)) (start,end)=(end,start);
            else if(!Same(first,a) || !Same(last,b)) { Check(key,"顶点方向",false); return; }
            var one=new ProjectedEdge(start,a,a);
            var two=new ProjectedEdge(end,b,b);
            var run=connected(true,a[0],b[0]);
            var rise=connected(false,a[1],b[1]);
            bool Defined(bool angle)=>Rules.ProfileSlopeDefined(At(true,a[0]),At(false,a[1]),
                At(true,b[0]),At(false,b[1]),angle,run,rise);
            if(Defined(false)) { Check(key,"起止位置",true); return; }
            bool Linked(IDisplayDimension d)
            {
                if((audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation note ||
                    note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    (audit!=null?!Qualified(g.View,d):note.IsDangling() || d.GetOverride() || !d.ShowDimensionValue)) return false;
                var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[];
                return refs!=null && refs.Contains(edge) && neighbors.Any(l=>
                    (Horizontal(l)||Vertical(l)) && refs.Contains(l.Entity));
            }
            var angle=g.OriginalDimensions.Any(d=>(audit?.Kind(d)??g.SheetKind(d))==swDimensionType_e.swAngularDimension && Linked(d));
            var chain=neighbors.Any(l=>!Horizontal(l) && !Vertical(l));
            if(!angle && !(run && rise) && !chain && axis.Entity!=null && audit==null)
            {
                var theta=Horizontal(axis)?Math.Atan2(line.Dy,line.Dx):Math.Atan2(line.Dx,line.Dy);
                var x=(a[0]+b[0])/2;
                var y=(a[1]+b[1])/2;
                if(Horizontal(axis)) y=y>body.Y?body.Top+pitch.First:body.Bottom-pitch.First;
                else x=x>body.X?body.Right+pitch.First:body.Left-pitch.First;
                if(CanPlace(x,y))
                    angle=TryCreate(g,edge,axis.Entity,theta,swDimensionType_e.swAngularDimension,
                        ()=>document.AddDimension2(x,y,0) as IDisplayDimension,verify:Linked);
            }
            if(angle && !run && !rise)
            {
                var h=line.Dx>=line.Dy;
                var i=h?0:1;
                if(place(one,two,h,a[i],b[i],Side(h,(a[1-i]+b[1-i])/2),false))
                { if(h) run=true; else rise=true; }
            }
            foreach(var h in new[]{true,false})
            {
                var i=h?0:1;
                var offset=Side(h,(a[1-i]+b[1-i])/2);
                if((angle || (h?run:rise)) && !At(h,a[i]) && !At(h,b[i])) Locate(h,one,a[i],offset);
                if(!angle && !(h?run:rise))
                {
                    if(!At(h,a[i])) Locate(h,one,a[i],offset);
                    if(!At(h,b[i])) Locate(h,two,b[i],offset);
                }
            }
            Check(key,"角度与有效跨度或两端坐标",Defined(angle));
        }

        try
        {
            var processed=new HashSet<object>();
            foreach(var face in edges.SelectMany(e=>AdjacentFaces(e.Entity)))
            {
                if(!seen.Add(face) || face.Normal is not double[] n || n.Length<3 ||
                    Math.Abs(n[0]*matrix[2]+n[1]*matrix[5]+n[2]*matrix[8])<.9999999 ||
                    face.GetSurface() is not ISurface surface || !surface.IsPlane() ||
                    face.GetLoops() is not object[] loops) continue;
                foreach(var loop in loops.OfType<ILoop2>())
                {
                    if(loop.GetEdges() is not object[] group || group.Length<3 || group.Length>EntityLimit) continue;
                    if(!group.Any(e=>lines.Contains(e))) continue;
                    var boundary=group.SelectMany(e=>lines[e]).ToArray();
                    if(boundary.Length<3) continue;
                    var corner=group.SelectMany(e=>rounds[e]).ToArray();
                    if(group.Any(e=>lines[e].Count()+rounds[e].Count()!=1))
                    { Check(name+"DC05 轮廓"+Point(boundary[0].Start[0],boundary[0].Start[1]),"可见边及过渡曲线",false); continue; }
                    if(HistoryFree(face))
                    {
                        foreach(var line in boundary.Where(l=>!Horizontal(l) && !Vertical(l)))
                            ImportedBevel(g,face,line,boundary,findings);
                        ImportedRounds(g,boundary,corner,findings);
                    }
                    if(loop.IsOuter()) Steps(boundary,corner);
                    else Opening(boundary,corner);
                    foreach(var line in boundary.Where(l=>!Horizontal(l) && !Vertical(l) && processed.Add(l.Entity)))
                        Slope(line,boundary);
                }
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            RecordNativeAnnotation("加工面轮廓",g.View,ex);
            Check(name+"DC05 ","加工面轮廓及定位",false);
        }
    }
}
