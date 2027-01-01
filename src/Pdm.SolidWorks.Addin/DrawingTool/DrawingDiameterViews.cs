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
    private readonly HashSet<IFace2> transferredCylinders=new();
    private readonly List<Anchor> transferredEnds=new();
    private bool TransferredCylinder(Anchor rim) => transferredCylinders.Count>0 &&
        (AdjacentFaces(rim.Entity).Any(f=>transferredCylinders.Contains(f)) ||
         transferredEnds.Any(e=>Rules.SameOpening(e.Axis,rim.Axis) && EquivalentValue(e.Diameter,rim.Diameter)));

    private void RemoveTransferredCopies(ViewGeometry[] views)
    {
        if(transferredEnds.Count==0) return;
        foreach(var view in views)
        {
            var ends=view.Circles.Concat(view.Arcs.Where(a=>a.TrueShape).Select(a=>a.Rim))
                .Where(r=>transferredEnds.Any(t=>EquivalentValue(r.Diameter,t.Diameter) && SameAxis(r.Axis,t.Axis)))
                .Where(TransferredCylinder).ToArray();
            if(ends.Length==0) continue;
            foreach(var d in Dimensions(view.View).ToArray())
            {
                if(d.Type2!=(int)swDimensionType_e.swDiameterDimension || !PlainDiameter(d) ||
                    d.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
                    a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                if(!ends.Any(r=>EquivalentValue(ReadValue(d),r.Diameter) && RefersToHole(d,new[]{r}))) continue;
                HideDimension(d);
                PluginDiagnosticLog.Record("D153 去重",view.View.GetName2()+" · "+Millimetres(ReadValue(d)));
            }
        }
    }

    private bool HasCylinderProfile(ViewGeometry geometry,Anchor[] rims,IFace2 face,bool horizontal,
        double mid,double diameter,out double low,out double high)
    {
        var matrix=Frame(geometry.View).Matrix;
        if(ProfileEnds(rims,face,horizontal,mid,diameter,geometry.Scale,matrix,out low,out high)) return true;
        var edges=new HashSet<object>((face.GetEdges() as object[]??Array.Empty<object>()).OfType<IEdge>());
        if(ProfilePair(geometry.Lines.Where(l=>edges.Contains(l.Entity)),horizontal,mid,diameter,geometry.Scale)) return true;
        return CanReadOutline &&
            ProfilePair(FaceSilhouettes(geometry.View,face,matrix),horizontal,mid,diameter,geometry.Scale);
    }

    private static bool ProfileEnds(Anchor[] rims,IFace2 face,bool horizontal,double mid,double diameter,
        double scale,double[] matrix,out double low,out double high)
    {
        low=high=0;
        var ends=rims.Where(r=>AdjacentFaces(r.Entity).Contains(face) &&
            Math.Abs(Coordinate(r,!horizontal)-mid)<=Rules.StationTolerance &&
            EquivalentValue(r.Diameter,diameter)).ToArray();
        if(ends.Length==1)
        {
            // 短凸台与台肩共面的连接圆可能被 SW 折叠。仅接受没有被切断的整段外壁，
            // 以可见完整端圆、同面另一整圆和轴向真投影求站位，不从包围框猜测。
            var edge=ends[0];
            var circles=CircleEdges(face).Where(c=>SameAxis(c.Circle,edge.Axis) &&
                EquivalentValue(2*c.Circle[6],diameter)).ToArray();
            if(circles.Length!=2 || face.GetEdgeCount()!=2 || !circles.Any(c=>Rules.SameOpening(c.Circle,edge.Axis))) return false;
            var points=circles.Select(c=>Rules.ProjectPoint(c.Circle,matrix)).ToArray();
            var i=horizontal?0:1;
            if(points.Any(p=>p==null || Math.Abs(p[1-i]-mid)>Rules.StationTolerance)) return false;
            low=Math.Min(points[0][i],points[1][i]);
            high=Math.Max(points[0][i],points[1][i]);
            return Rules.CylinderSpan(mid-edge.Diameter*scale/2,mid+edge.Diameter*scale/2,mid,diameter,scale,high-low) &&
                EquivalentValue((high-low)/scale,AxisDistance(circles[0].Circle,circles[1].Circle));
        }
        if(ends.Length<2) return false;
        low=ends.Min(r=>Coordinate(r,horizontal));
        high=ends.Max(r=>Coordinate(r,horizontal));
        return Rules.CylinderSpan(mid-ends[0].Diameter*scale/2,mid+ends[1].Diameter*scale/2,mid,diameter,scale,high-low);
    }

    private static bool ProfilePair(IEnumerable<ProjectedEdge> lines,bool horizontal,double mid,double diameter,double scale)
    {
        var i=horizontal?0:1;
        var j=1-i;
        var sides=lines.Where(s=>s.Aligned(horizontal)).ToArray();
        foreach(var low in sides.Where(s=>s.Start[j]<mid))
        foreach(var high in sides.Where(s=>s.Start[j]>mid))
        {
            var overlap=Math.Min(Math.Max(low.Start[i],low.End[i]),Math.Max(high.Start[i],high.End[i]))-
                Math.Max(Math.Min(low.Start[i],low.End[i]),Math.Min(high.Start[i],high.End[i]));
            if(Rules.CylinderSpan(low.Start[j],high.Start[j],mid,diameter,scale,overlap)) return true;
        }
        return false;
    }

    // D147～154 纵向导入直径不会通过端面真形筛选，单独按原模型圆柱段复核。
    private void ReviewMainDiameters(ViewGeometry[] views,IView front,List<string> findings)
    {
        var main=views.FirstOrDefault(g=>ReferenceEquals(g.View,front));
        if(main==null || main.Scale<=0 || main.Rims.Count==0) return;
        var visible=main.Rims.Where(ExteriorCylinderRim).Where(CylinderRim).ToArray();
        if(visible.Length==0) return;
        var ends=new Dictionary<ViewGeometry,Anchor?>();
        foreach(var g in views.Where(v=>v!=main && !Auxiliary(v.View) && v.Scale>0 &&
            v.View.ReferencedConfiguration==front.ReferencedConfiguration &&
            Equals(v.View.ReferencedDocument,front.ReferencedDocument)))
        foreach(var d in g.OriginalDimensions)
        {
            try
            {
                if((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swDiameterDimension ||
                    d.IsHoleCallout() || d.GetOverride() || !d.ShowDimensionValue ||
                    (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation original ||
                    original.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    (audit?.Dangling(original)??original.IsDangling())) continue;
                if(IsThreadOrPitch(d)) continue;
                var size=audit==null ? ReadValue(d) : audit.ProjectionSpan(d);
                if(!(size>0) && audit!=null) size=audit.Value(d);
                if(!(size>0)) continue;
                if(!ends.TryGetValue(g,out var hub)) ends[g]=hub=FindMainCircle(g);
                var endFace=hub is Anchor bodyRim && ShaftRim(bodyRim);
                var sourceRims=endFace ? g.Rims.Concat(g.EndArcs).Concat(g.Circles) : g.Rims.Concat(g.EndArcs);
                var rims=visible.Where(r=>EquivalentValue(size,r.Diameter) &&
                    sourceRims.Any(t=>ReferenceEquals(t.Entity,r.Entity) ||
                        Rules.SameOpening(t.Axis,r.Axis) && EquivalentValue(t.Diameter,size))).ToArray();
                if(rims.Length==0) continue;
                var faces=rims.SelectMany(r=>AdjacentFaces(r.Entity)).Where(f=>!f.FaceInSurfaceSense() &&
                    f.GetSurface() is ISurface surface && surface.IsCylinder() &&
                    surface.CylinderParams is double[] c && EquivalentValue(c[6]*2,size) &&
                    SameAxis(c,rims[0].Axis)).Distinct().ToArray();
                PluginDiagnosticLog.Record("D148 轮廓",g.View.GetName2()+" · "+Millimetres(size)+" · 实体面 "+faces.Length);
                if(faces.Length!=1 || !AxialProjection(front,rims[0].Axis,out var h,out var mid)) continue;
                var profile=AxialProjection(g.View,rims[0].Axis,out var sourceH,out var center);
                // 端视图必须证明是同一轴件上的同一外壁，板上的独立圆仍在真形视图标注。
                var fromEnd=!profile && endFace && SameAxis(hub.Value.Axis,rims[0].Axis) &&
                    g.Circles.Any(c=>EquivalentValue(c.Diameter,size) && SameAxis(c.Axis,rims[0].Axis) &&
                        AdjacentFaces(c.Entity).Contains(faces[0]) && RefersToHole(d,new[]{c}));
                if(!profile && !fromEnd) continue;
                var body=main.Bounds.Inset(main.Border);
                var radius=size*main.Scale/2;
                var high=!Rules.MainProfileSpan(h?body.Height:body.Width,main.Scale,size) &&
                    rims.Average(r=>Coordinate(r,h))>(h?body.X:body.Y);
                if(PinAxis(rims[0].Axis))
                    high=!Rules.PinLowSide(rims.Select(r=>Coordinate(r,h)),h?body.X:body.Y,!high);
                var axis=(high?rims.OrderByDescending(r=>Coordinate(r,h)):rims.OrderBy(r=>Coordinate(r,h))).First();
                var outside=high?(h?main.Bounds.Right:main.Bounds.Top)+pitch.First:
                    (h?main.Bounds.Left:main.Bounds.Bottom)-pitch.First;
                var clear=CanPlace(h?outside:mid,h?mid:outside);
                // 完整端圆投影在同一外圆柱面两端，先按可见实边验证。短台阶的剪影枚举可能只返回一侧。
                var supported=HasCylinderProfile(main,visible,faces[0],h,mid,size,out var lo,out var hi);
                PluginDiagnosticLog.Record("D149 母线",Millimetres(size)+" · 端圆 "+rims.Length+" · 跨度 "+(hi-lo)+" · 成对 "+supported);
                var pair=supported && mid-radius>=(h?body.Bottom:body.Left)-Rules.ContactTolerance &&
                    mid+radius<=(h?body.Top:body.Right)+Rules.ContactTolerance;
                var i=sourceH?1:0;
                var r=size*g.Scale/2;
                var span=profile && d.GetDisplayData() is IDisplayData data && data.GetArrowHeadCount()==2 &&
                    data.GetArrowHeadAtIndex2(0) is double[] a && data.GetArrowHeadAtIndex2(1) is double[] b &&
                    Rules.SameLinearExtent(center-r,center+r,Math.Min(a[i],b[i]),Math.Max(a[i],b[i]),Rules.ContactTolerance);
                if(!Rules.PreferMainProfile(faces.Length==1,pair,axis.Entity!=null,fromEnd || span ||
                    d.DisplayAsLinear && RefersToHole(d,rims),clear,false)) continue;
                var moved=audit==null && CopyProfileDiameter(main,d,original,axis.Axis,size,high);
                if(!moved && audit==null && PlainDiameter(d) && span &&
                    !MatchingLinearDimensions(main,!h,mid-radius,mid+radius).Any())
                {
                    foreach(var rim in rims)
                    {
                        if(!TryCreate(main,rim.Entity,null,size,swDimensionType_e.swDiameterDimension,
                            ()=>document.AddDiameterDimension2(h?outside:mid,h?mid:outside,0) as IDisplayDimension,
                            prepare:copy=>copy.DisplayAsLinear=true,
                            verify:copy=>copy.DisplayAsLinear && !copy.GetOverride() && copy.ShowDimensionValue &&
                                RefersToHole(copy,new[]{rim}))) continue;
                        HideDimension(d);
                        moved=true;
                        break;
                    }
                }
                if(moved) { transferredCylinders.Add(faces[0]); transferredEnds.AddRange(rims); }
                PluginDiagnosticLog.Record("D149 主视图外径",g.View.GetName2()+" · Ø"+Millimetres(size)+" · 转移 "+moved);
                if(!moved) findings.Add(g.View.GetName2()+" · D154 Ø"+Millimetres(size)+
                    " 请复核能否与同段轴向尺寸集中到主视图，原标保留。");
            }
            catch(COMException error) { RecordNativeAnnotation("主视外径",g.View,error); }
        }
    }

    private bool IsThreadOrPitch(IDisplayDimension d)=>PcdDimension(d) ||
            (audit?.Prefix(d)??d.GetText(TextPrefix)??"").TrimStart().StartsWith("M",StringComparison.OrdinalIgnoreCase);

    // D91～D102 只处理已附着的原生模型直径。同轴、同径是初筛，不能替代实体引用。
    // 不按 2R 的数值推断。削平轴的两条平面与端部圆弧相交而不相切。
    private static bool RoundedEnd(ViewGeometry g,ProjectedArc arc)
    {
        if(!arc.TrueShape || arc.Sweep<=0 || arc.Sweep>Math.PI+1e-5) return false;
        bool Joined(double[] p)=>g.Lines.Any(l=>l.Length>EntityTolerance &&
            (ProjectedEdge.SamePoint(l.Start,p) || ProjectedEdge.SamePoint(l.End,p)) &&
            Rules.TangentEnd(arc.Sweep,p[0]-arc.Center[0],p[1]-arc.Center[1],
                l.End[0]-l.Start[0],l.End[1]-l.Start[1]));
        return Joined(arc.Start) && Joined(arc.End) && ShaftRim(arc.Rim);
    }

    private readonly Dictionary<ViewGeometry,ProjectedArc[]> roundedEnds=new();
    private readonly HashSet<IDisplayDimension> handledArcDiameters=new();
    private readonly Dictionary<IFace2,IDisplayDimension> addedEndRadii=new();
    private bool ReviewArcDiameter(ViewGeometry[] views,ViewGeometry source,IDisplayDimension d,object[] items,List<string> findings)
    {
        if(items.Length==0) return false;
        if(handledArcDiameters.Contains(d)) return true;
        foreach(var g in views.Where(v=>v.Scale>0 && v.Arcs.Count>0))
        {
            if(!roundedEnds.TryGetValue(g,out var candidates))
                roundedEnds[g]=candidates=g.Arcs.Where(r=>RoundedEnd(g,r)).ToArray();
            if(candidates.Length==0 || g.View.ReferencedConfiguration!=source.View.ReferencedConfiguration ||
                !Equals(g.View.ReferencedDocument,source.View.ReferencedDocument)) continue;
            foreach(var arc in candidates)
            {
                if(audit==null && !EquivalentValue(ReadValue(d),2*arc.Radius)) continue;
                var wall=AdjacentFaces(arc.Edge).FirstOrDefault(f=>f.GetSurface() is ISurface surf &&
                    surf.IsCylinder() && surf.CylinderParams is double[] axis && SameAxis(axis,arc.Rim.Axis));
                if(wall==null || CircleEdges(wall).Any()) continue;
                bool SameWall(object e)=>Equals(e,arc.Edge) || Equals(e,wall) ||
                    e is IEdge && AdjacentFaces(e).Contains(wall);
                if(!items.All(SameWall) && !RefersToHole(d,new[]{arc.Rim})) continue;
                handledArcDiameters.Add(d);
                var covered=g.OriginalDimensions.Any(r=>
                    (audit?.Kind(r)??g.SheetKind(r))==swDimensionType_e.swRadialDimension && !r.GetOverride() &&
                    (audit?.Annotation(r)??r.GetAnnotation() as IAnnotation) is IAnnotation a &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !(audit?.Dangling(a)??a.IsDangling()) &&
                    ((audit?.Attached(a)??a.GetAttachedEntities3() as object[])?.Any(SameWall)==true || RefersToHole(r,new[]{arc.Rim})) &&
                    EquivalentValue(audit?.Value(r)??ReadValue(r),arc.Radius) && RadiusTipFits(r,new[]{arc})==true);
                if(!covered && audit==null && PlainDiameter(d) && items.All(SameWall))
                {
                    if(addedEndRadii.TryGetValue(wall,out var existing))
                        covered=existing.GetAnnotation() is IAnnotation active && !active.IsDangling() &&
                            active.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                            EquivalentValue(ReadValue(existing),arc.Radius);
                    else if(!g.OriginalDimensions.Any(r=>g.SheetKind(r)==swDimensionType_e.swRadialDimension &&
                        r.GetAnnotation() is IAnnotation attached && attached.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                        attached.GetAttachedEntities3() is object[] refs && refs.Any(SameWall)) &&
                        OutsideRadiusPosition(g,arc,d,out var x,out var y))
                        covered=TryCreate(g,arc.Edge,null,arc.Radius,swDimensionType_e.swRadialDimension,
                            ()=>document.AddDimension2(x,y,0) as IDisplayDimension,
                            accepted:r=>addedEndRadii[wall]=r,
                            verify:r=>!r.GetOverride() && r.ShowDimensionValue && r.GetAnnotation() is IAnnotation a &&
                                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                                a.GetAttachedEntities3() is object[] refs && refs.Contains(arc.Edge) &&
                                RadiusTipFits(r,new[]{arc})==true);
                }
                if(audit==null && covered && PlainDiameter(d)) HideDimension(d);
                else findings.Add(source.View.GetName2()+" · D183/D184 外轮廓圆弧应在真形视图标注 R"+
                    Millimetres(arc.Radius)+(covered?"，请核对重复直径和独立公差。":"，请核对圆弧关联及现有直径。"));
                return true;
            }
        }
        return false;
    }

    // D183、D189 原生智能尺寸也可能以线性对象显示直径，必须在补标结束后再次检查。
    private void ReviewCreatedRims(ViewGeometry[] views,List<string> findings)
    {
        var known=new List<(Anchor Rim,IDisplayDimension D,IView View)>();
        // 同一视图、同一真实孔口、同一完整原生说明才可去掉多余副本。
        // 同轴的另一端、不同公差及孔组的多引线均不参与。
        var callouts=new Dictionary<(IView View,IEdge Edge,string Text),IDisplayDimension>();
        foreach(var g in views)
        foreach(var d in (AuditDimensions(g.View)??Dimensions(g.View).ToArray()))
        {
            if(audit?.Callout(d)??d.IsHoleCallout())
            {
                if(g.Circles.Count==0 || d.IsLinked || !d.ShowDimensionValue || (audit?.Overridden(d)??d.GetOverride()) ||
                    ReferenceOnly(d,audit) || (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation a ||
                    a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (audit?.Dangling(a)??a.IsDangling()) ||
                    (audit?.Attached(a)??a.GetAttachedEntities3() as object[]) is not {Length:1} calloutRefs ||
                    calloutRefs[0] is not IEdge edge) continue;
                var hole=g.Circles.FirstOrDefault(c=>Equals(c.Entity,edge));
                if(hole.Entity==null || !g.InternalCircle(hole)) continue;
                var text=audit==null?DisplayText(d):CheckedText(d);
                if(string.IsNullOrWhiteSpace(text) || !Rules.HoleCountMatches(text,1) ||
                    !Rules.MentionsDiameter(text,hole.Diameter)) continue;
                var key=(g.View,edge,text);
                if(!callouts.TryGetValue(key,out var original)) { callouts[key]=d; continue; }
                if(Equals(original,d)) continue;
                if(audit==null && !DrawingInspection.Protected(d) && !DrawingInspection.Protected(original) &&
                    Rules.ReadbackKey(d.GetNameForSelection(),g.View.GetName2(),out var model)!=null && !model &&
                    original.GetAnnotation() is IAnnotation retained && !retained.IsDangling() &&
                    retained.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && DisplayText(original)==text)
                {
                    HideDimension(d);
                    if(a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                }
                findings.Add(g.View.GetName2()+" · H72 同一孔口存在重复标注，请核对完整孔规格和加工要求。");
                continue;
            }
            if(d.GetOverride() || !d.ShowDimensionValue ||
                ((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swDiameterDimension &&
                    !Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix))) || IsThreadOrPitch(d) ||
                (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation note ||
                note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (audit?.Dangling(note)??note.IsDangling())) continue;
            var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[];
            if(refs==null || refs.Length==0) continue;
            if(ReviewArcDiameter(views,g,d,refs,findings)) continue;
            if(refs.Length!=1 || refs[0] is not IEdge e || e.GetCurve() is not ICurve c || !c.IsCircle() ||
                c.CircleParams is not double[] axis || axis.Length<7) continue;
            var rim=new Anchor(e,0,0,axis[6]*2,axis);
            // 后补的直径也要参加同心引线分区。
            if(audit==null && !faceDiameters.ContainsKey(note) && !d.DisplayAsLinear &&
                g.SheetKind(d)==swDimensionType_e.swDiameterDimension &&
                g.Circles.Any(t=>Equals(t.Entity,e)) &&
                g.Circles.Any(t=>SameAxis(axis,t.Axis) && !EquivalentValue(t.Diameter,rim.Diameter)) &&
                EquivalentValue(ReadValue(d),rim.Diameter))
                faceDiameters[note]=(g,d,axis,rim.Diameter,ExteriorCylinderRim(rim));
            if(!ShaftRim(rim)) continue;
            var prior=known.FirstOrDefault(r=>(Equals(r.Rim.Entity,e) || Rules.SameOpening(r.Rim.Axis,axis)) &&
                r.View.ReferencedConfiguration==g.View.ReferencedConfiguration &&
                r.View.ReferencedDocument is IPartDoc && Equals(r.View.ReferencedDocument,g.View.ReferencedDocument));
            if(prior.D==null) { known.Add((rim,d,g.View)); continue; }
            if(prior.D==d) continue;
            if(audit==null && PlainDiameter(d) && PlainDiameter(prior.D) &&
                EquivalentValue(ReadValue(d),rim.Diameter) && EquivalentValue(ReadValue(prior.D),rim.Diameter))
            {
                HideDimension(d);
                if(note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            }
            findings.Add(g.View.GetName2()+" · D189 同一外圆边存在多项直径，请核对独立公差或重复标注。");
        }
    }

    private void ReviewDiameterViews(ViewGeometry[] views,List<string> findings)
    {
        if(audit!=null) ReviewCreatedRims(views,findings);
        foreach(var end in views)
        {
            if(Auxiliary(end.View)) continue;
            var diameters=audit==null
                ? end.Imported.Where(item=>item.Type==swDimensionType_e.swDiameterDimension).Select(item=>item.Dimension)
                : end.OriginalDimensions.Where(d=>audit.Kind(d)==swDimensionType_e.swDiameterDimension);
            var directions=new List<Rules.DiameterRay>();
            double[] matrix=null;
            foreach(var d in diameters)
            {
                try
                {
                    var linear=d.DisplayAsLinear;
                    if(d.IsHoleCallout() || d.GetOverride() || !d.ShowDimensionValue) continue;
                    var a=audit?.Annotation(d) ?? d.GetAnnotation() as IAnnotation;
                    if(a==null || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                        (audit?.Dangling(a) ?? a.IsDangling())) continue;
                    if(IsThreadOrPitch(d)) continue;
                    var items=audit?.Attached(a) ?? a.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
                    if(items.Length==0 || ReviewArcDiameter(views,end,d,items,findings)) continue;
                    matrix??=end.View.ModelToViewTransform?.ArrayData as double[];
                    var actual=audit==null ? ReadValue(d) : double.NaN;
                    var axis=items.Select(item=>item is IEdge edge && edge.GetCurve() is ICurve c && c.IsCircle() ?
                        c.CircleParams as double[] : SketchCircleReference(item)).FirstOrDefault(r=>r?.Length>=7 &&
                        (audit==null ? EquivalentValue(actual,2*r[6]) : items.Length==1 && r[6]>0) && matrix!=null && Rules.TrueShape(r[3]*matrix[2]+r[4]*matrix[5]+r[5]*matrix[8]));
                    if(axis==null) continue;
                    var size=audit==null ? actual : 2*axis[6];
                    var center=Rules.ProjectPoint(axis,matrix);
                    if(center==null) continue;
                    var body=end.Bounds.Inset(end.Border);
                    var outer=Rules.MainProfileSpan(body.Width,end.Scale,size) || Rules.MainProfileSpan(body.Height,end.Scale,size);
                    var round=end.Circles.Concat(end.Arcs.Where(r=>r.TrueShape).Select(r=>r.Rim))
                        .Where(r=>SameAxis(axis,r.Axis)).ToArray();
                    var rim=round.FirstOrDefault(r=>EquivalentValue(r.Diameter,size) && ExteriorCylinderRim(r));
                    var nested=round.Any(r=>r.Diameter>size+Rules.StationTolerance);
                    var trueForm=rim.Entity!=null || outer && round.Any(r=>EquivalentValue(r.Diameter,size)) ||
                        !linear && end.Circles.Any(r=>Rules.SameOpening(axis,r.Axis));
                    if(!trueForm) continue;
                    var primary=views[0];
                    if(end!=primary && rim.Entity!=null && end.View.ReferencedConfiguration==primary.View.ReferencedConfiguration &&
                        Equals(end.View.ReferencedDocument,primary.View.ReferencedDocument) &&
                        AxialProjection(primary.View,axis,out var along,out var ordinate) &&
                        primary.Rims.Concat(primary.EndArcs).Any(r=>SameAxis(axis,r.Axis) && EquivalentValue(r.Diameter,size)) &&
                        new[]{-1,1}.All(sign=>primary.Lines.Any(e=>e.Aligned(along) &&
                            Math.Abs(e.Start[along?1:0]-ordinate-sign*size*primary.Scale/2)<=Rules.StationTolerance*primary.Scale)))
                    {
                        if(audit==null && CopyProfileDiameter(primary,d,a,axis,size)) continue;
                        findings.Add(end.View.GetName2()+" · D111 外圆 "+Millimetres(size)+" 在主视图可见，两侧实线及原生直径关联请复核。");
                    }
                    if(!linear)
                    {
                        if(audit==null)
                        {
                            if(round.Any(r=>!EquivalentValue(r.Diameter,size))) faceDiameters[a]=(end,d,axis,size,outer);
                            continue;
                        }
                        var drawn=d.GetDisplayData() as IDisplayData;
                        var dense=DenseContours(end,center[0],center[1]);
                        if((outer || dense || round.Any(r=>!EquivalentValue(r.Diameter,size))) && (drawn==null ||
                            !ValidLeader(end,axis,size,center[0],center[1],drawn,end.Scale)))
                            findings.Add(end.View.GetName2()+" · D102 Ø"+Millimetres(size)+" 箭尖未能在真实圆弧上核实，请复核。");
                        else if(drawn!=null && TryDiameterRay(drawn,center[0],center[1],out var ray) &&
                            Rules.OuterLeaderTip(new[]{ray.X+ray.U,ray.Y+ray.V},ray.X,ray.Y,size,end.Scale))
                        {
                            if(directions.Any(r=>ray.Crowds(r)))
                                findings.Add(end.View.GetName2()+" · D101 Ø"+Millimetres(size)+
                                    (dense?" 密集同心轮廓":" 同心轮廓")+"的直径引线过近，请分向引出。");
                            directions.Add(ray);
                        }
                        if((outer || dense) && pitchRays.Count>0 && drawn!=null &&
                            TryDiameterRay(drawn,center[0],center[1],out var pitchRay) &&
                            !PitchClearance(end.View,center[0],center[1])(
                                new[]{pitchRay.X+pitchRay.U,pitchRay.Y+pitchRay.V},
                                pitchRay.Single?center:new[]{pitchRay.X-pitchRay.U,pitchRay.Y-pitchRay.V}))
                            findings.Add(end.View.GetName2()+" · D119 节圆与外径尺寸线过近，请调整引线方向。");
                        continue;
                    }
                    var shaft=FindMainCircle(end) is Anchor hub && SameAxis(axis,hub.Axis) && ShaftRim(hub);
                    var candidates=outer || !nested || !shaft ? Array.Empty<ViewGeometry>() : views.Where(v=>v!=end && !Auxiliary(v.View) &&
                        end.View.ReferencedConfiguration==v.View.ReferencedConfiguration &&
                        Equals(end.View.ReferencedDocument,v.View.ReferencedDocument) &&
                        AxialProjection(v.View,axis,out _,out _))
                        .OrderByDescending(v=>ReferenceEquals(v,views[0])).ThenBy(v=>v.OriginalDimensions.Length).ToArray();
                    var target=candidates.FirstOrDefault(v=>v.Rims.Concat(v.EndArcs).Any(r=>SameAxis(axis,r.Axis) &&
                        EquivalentValue(r.Diameter,size) && ExteriorCylinderRim(r)));
                    // 圆柱端部被倒圆或截断时，侧视可能没有整圆边。仅试用同一模型尺寸的复制投影。
                    if(target==null && rim.Entity!=null)
                        target=candidates.FirstOrDefault(v=>v.View.ModelToViewTransform?.ArrayData is double[] m &&
                            Rules.ProjectPoint(rim.Axis,m) is double[] point && v.Bounds.Contains(point[0],point[1]));
                    var role=Rules.PreferDiameterView(trueForm,outer,nested,target!=null);
                    PluginDiagnosticLog.Record("直径选图",end.View.GetName2()+" · "+Millimetres(size)+" · "+role+
                        " · 同轴 "+round.Length+" · 外形 "+outer+" · 侧视 "+target?.View.GetName2());
                    if(role==Rules.DiameterView.Keep) continue;
                    var ok=audit==null && (role==Rules.DiameterView.Round
                        ? ShowFaceDiameter(end,d,a,center,size)
                        : CopyProfileDiameter(target,d,a,rim.Axis??axis,size));
                    if(ok && role==Rules.DiameterView.Round) faceDiameters[a]=(end,d,axis,size,outer);
                    if(!ok) findings.Add(end.View.GetName2()+" · D102 Ø"+Millimetres(size)+
                        (role==Rules.DiameterView.Round?" 请核对圆形真形的直径引线。":" 请核对同轴台阶在轮廓视图中的表达。"));
                }
                catch(COMException ex) { RecordNativeAnnotation("直径选图",end.View,ex); findings.Add("D102 原生直径引用未能核实，请复核。"); }
            }
        }
    }

    private readonly Dictionary<IAnnotation,(ViewGeometry Geometry,IDisplayDimension Dimension,double[] Axis,double Size,bool Outer)> faceDiameters=new();

    // 截平的外圆必须检查双箭尖所在的弧段，不能只检查读数和两箭间距。
    private static bool SupportedCircle(ViewGeometry g,double[] axis,double size,double[] a,double[] b,double[] center=null)
    {
        if(a==null || a.Length<2 || (center==null && (b==null || b.Length<2))) return false;
        if(g.Circles.Any(c=>EquivalentValue(c.Diameter,size) && SameAxis(c.Axis,axis))) return true;
        bool OnArc(double[] tip)=>g.Arcs.Any(arc=>{
            if(!arc.TrueShape || !EquivalentValue(arc.Radius*2,size) || !SameAxis(arc.Rim.Axis,axis)) return false;
            var dx=(tip[0]-(center?[0]??(a[0]+b[0])/2))/g.Scale;
            var dy=(tip[1]-(center?[1]??(a[1]+b[1])/2))/g.Scale;
            var distance=Math.Sqrt(dx*dx+dy*dy);
            var cosine=(dx*(arc.Midpoint[0]-arc.Center[0])+dy*(arc.Midpoint[1]-arc.Center[1]))/
                (distance*arc.Radius*g.Scale);
            return Rules.TipOnArc(arc.Radius,distance,cosine,arc.Sweep,Rules.StationTolerance);
        });
        return OnArc(a) && (center!=null || OnArc(b));
    }

    private static bool ValidLeader(ViewGeometry g,double[] axis,double size,double cx,double cy,IDisplayData data,double scale)
    {
        var count=data.GetArrowHeadCount();
        if(count==1 && data.GetArrowHeadAtIndex2(0) is double[] tip)
            return Rules.OuterLeaderTip(tip,cx,cy,size,scale) && SupportedCircle(g,axis,size,tip,null,new[]{cx,cy});
        if(count!=2 || data.GetArrowHeadAtIndex2(0) is not double[] a ||
            !Rules.OuterLeaderTip(a,cx,cy,size,scale)) return false;
        return data.GetArrowHeadAtIndex2(1) is double[] b && Rules.RecessArrows(a,b,cx,cy,size,scale) &&
            SupportedCircle(g,axis,size,a,b);
    }

    // 整理可改变节圆的箭尖方向。每个外径试排前只读取一次同轴节圆，不逐候选调用 COM。
    private Func<double[],double[],bool> PitchClearance(IView view,double cx,double cy)
    {
        var rays=new List<(double U,double V,double Radius,bool Single)>();
        foreach(var ray in pitchRays)
        {
            if(ray.View!=view) continue;
            if(ray.Dimension.GetDisplayData() is not IDisplayData data || data.GetArrowHeadCount()<1 ||
                data.GetArrowHeadAtIndex2(0) is not double[] a) continue;
            if(data.GetArrowHeadCount()==1)
            {
                if(Close(cx,ray.X) && Close(cy,ray.Y)) rays.Add((a[0]-cx,a[1]-cy,ray.Radius,true));
                continue;
            }
            if(data.GetArrowHeadAtIndex2(1) is not double[] b ||
                !Close(cx,(a[0]+b[0])/2) || !Close(cy,(a[1]+b[1])/2)) continue;
            rays.Add((a[0]-b[0],a[1]-b[1],ray.Radius,false));
        }
        return (p,q)=>rays.All(ray=>Rules.SeparatedDiameterLeaders(ray.U,ray.V,p[0]-q[0],p[1]-q[1],ray.Radius,
                ray.Single && Close(q[0],cx) && Close(q[1],cy)));
    }

    private static bool DenseContours(ViewGeometry g,double cx,double cy) =>
        Rules.DenseCircularContours(g.Circles.Concat(g.Arcs.Where(a=>a.TrueShape).Select(a=>a.Rim))
            .Where(r=>Close(r.X,cx) && Close(r.Y,cy)).Select(r=>r.Diameter));

    private static bool TryDiameterRay(IDisplayData data,double cx,double cy,out Rules.DiameterRay ray)
    {
        ray=default;
        var count=data.GetArrowHeadCount();
        if(count is <1 or >2 || data.GetArrowHeadAtIndex2(0) is not double[] p || p.Length<2) return false;
        if(count==2)
        {
            if(data.GetArrowHeadAtIndex2(1) is not double[] q || q.Length<2) return false;
            cx=(p[0]+q[0])/2;
            cy=(p[1]+q[1])/2;
        }
        ray=new Rules.DiameterRay(cx,cy,p[0]-cx,p[1]-cy,count==1);
        return ray.Radius>Rules.StationTolerance;
    }

    private void VerifyFaceLeaders(IReadOnlyList<DrawingDimensionLabel> labels)
    {
        if(faceDiameters.Count==0) return;
        // 当次排版只读一次各标注方向，试排时复用同视图的标量快照。
        var rays=new Dictionary<IAnnotation,Rules.DiameterRay>();
        var transforms=new Dictionary<IView,double[]>();
        foreach(var label in labels)
        {
            if(!faceDiameters.TryGetValue(label.Annotation,out var item)) continue;
            var view=item.Geometry.View;
            if(!transforms.TryGetValue(view,out var matrix))
                transforms[view]=matrix=view.ModelToViewTransform?.ArrayData as double[];
            if(!label.Annotation.IsDangling() && label.Annotation.GetAttachedEntityCount3()>0 &&
                Rules.ProjectPoint(item.Axis,matrix) is double[] point &&
                item.Dimension.GetDisplayData() is IDisplayData data &&
                TryDiameterRay(data,point[0],point[1],out var ray)) rays[label.Annotation]=ray;
        }
        foreach(var label in labels)
        {
            var a=label.Annotation;
            if(!rays.TryGetValue(a,out var initial)) continue;
            var item=faceDiameters[a];
            var g=item.Geometry;
            var d=item.Dimension;
            var saved=label.Position;
            var cx=initial.X;
            var cy=initial.Y;
            var scale=g.View.ScaleDecimal;
            var clearPitch=PitchClearance(g.View,cx,cy);
            var peers=rays.Where(p=>p.Key!=a && faceDiameters[p.Key].Geometry.View==g.View).Select(p=>p.Value).ToArray();
            int Cost(Rules.DiameterRay ray)
            {
                var start=new[]{cx+ray.U,cy+ray.V};
                var end=ray.Single?new[]{cx,cy}:new[]{cx-ray.U,cy-ray.V};
                return (clearPitch(start,end)?0:100)+peers.Count(other=>ray.Crowds(other))*100;
            }
            var best=d.GetDisplayData() is IDisplayData data && ValidLeader(g,item.Axis,item.Size,cx,cy,data,scale) &&
                Rules.SlopedLeader(initial.U,initial.V) ? label.DiameterScore(labels,label)+Cost(initial) : int.MaxValue;
            if(best==0) continue;
            var reach=item.Size*scale/2+pitch.First;
            var ox=saved[0];var oy=saved[1];
            var dirty=false;
            var directions=new (double X,double Y)[]{(1,.42),(-1,-.55),(-1,.55),(1,-.55),(1,.55),(-1,-.32),(1,.32),(1,-.32),(-1,.32),(1,.72),(-1,-.72),(-1,.85),(1,.85),(-1,-.85),(1,-.85),(-1,.25),(1,-.25),(-.65,1),(.65,1),(-.35,1),(.35,1)};
            // 在纸面上预排，再回读原生箭尖，避免反复尝试同一方向。
            var dense=DenseContours(g,cx,cy);
            int Rank((double X,double Y) dir)
            {
                var x=dir.X*(reach+pitch.First);
                var y=dir.Y*reach;
                var factor=initial.Radius/Math.Sqrt(x*x+y*y);
                var candidate=new Rules.DiameterRay(cx,cy,x*factor,y*factor,initial.Single);
                return Cost(candidate)+(dense?peers.Count(other=>candidate.SameSector(other)):0);
            }
            var refs=a.GetAttachedEntities3() as object[];
            if(refs==null || refs.Length==0 || refs.Any(r=>r==null)) continue;
            try
            {
                foreach(var (sx,sy) in directions.OrderBy(Rank))
                {
                    var x=cx+sx*(reach+pitch.First);
                    var y=cy+sy*reach;
                    if(!CanPlace(x,y) || !a.SetPosition2(x,y,0)) continue;
                    dirty=true;
                    if(d.GetDisplayData() is not IDisplayData next || !TryDiameterRay(next,cx,cy,out var candidate) ||
                        candidate.Single!=initial.Single || !Rules.SlopedLeader(candidate.U,candidate.V)) continue;
                    if(!ValidLeader(g,item.Axis,item.Size,cx,cy,next,scale)) continue;
                    var test=DrawingDimensionLabel.Read(g.View,d,a);
                    if(test==null || test.Text!=label.Text || !page.Contains(test.Bounds,0) ||
                        title.Intersects(test.Bounds,0) || projectionBodies.Values.Any(body=>body.Intersects(test.Bounds,0))) continue;
                    var score=test.DiameterScore(labels,label);
                    if(score>=100) continue;
                    score+=Cost(candidate);
                    if(score>=best) continue;
                    if(a.IsDangling() || a.GetAttachedEntities3() is not object[] currentRefs ||
                        currentRefs.Length!=refs.Length || !refs.All(currentRefs.Contains) || d.DisplayAsLinear ||
                        d.GetOverride() || !EquivalentValue(ReadValue(d),item.Size)) continue;
                    best=score;ox=x;oy=y;
                    rays[a]=candidate;
                    if(score==0)
                    {
                        label.AdoptPlacement(test);
                        dirty=false;
                        break;
                    }
                }
                PluginDiagnosticLog.Record("直径引线",g.View.GetName2()+(initial.Single?" · 单箭头":" · 双箭头")+" · 余项 "+best);
            }
            catch(COMException ex) { RecordNativeAnnotation("直径引线",g.View,ex); }
            finally
            {
                if(dirty)
                {
                    if(!a.SetPosition2(ox,oy,saved[2]) || a.IsDangling() ||
                        a.GetAttachedEntities3() is not object[] back || back.Length!=refs.Length || !refs.All(back.Contains) ||
                        DrawingDimensionLabel.Read(g.View,d,a) is not DrawingDimensionLabel current)
                        throw new DrawingToolException("D122 直径引线试排后未核实原生关联，已停止保存该草稿。");
                    label.AdoptPlacement(current);
                }
            }
        }
    }

    private bool ShowFaceDiameter(ViewGeometry g,IDisplayDimension d,IAnnotation a,double[] center,double size)
    {
        if(a.GetPosition() is not double[] p || p.Length<3) return false;
        var accepted=false;
        try
        {
            d.DisplayAsLinear=false;
            var r=size*g.Scale/2+pitch.First;
            foreach(var dir in new[]{(-1,-.55),(1,-.55),(1,.55),(-1,.55)})
            {
                var x=center[0]+dir.Item1*r;
                var y=center[1]+dir.Item2*r;
                if(!CanPlace(x,y) || !a.SetPosition2(x,y,0) || d.DisplayAsLinear || a.IsDangling() ||
                    d.GetDisplayData() is not IDisplayData data || data.GetArrowHeadCount()!=2) continue;
                if(!Rules.RecessArrows(data.GetArrowHeadAtIndex2(0) as double[],data.GetArrowHeadAtIndex2(1) as double[],
                    center[0],center[1],size,g.Scale)) continue;
                accepted=true;
                return true;
            }
            return false;
        }
        finally
        {
            if(!accepted)
            {
                d.DisplayAsLinear=true;
                a.SetPosition2(p[0],p[1],p[2]);
            }
        }
    }

    // 先复制到目标投影，确认仍是同一个模型尺寸且双箭尖覆盖该段圆柱，才隐藏原显示。
    private bool CopyProfileDiameter(ViewGeometry g,IDisplayDimension source,IAnnotation original,double[] axis,double size,bool? preferHigh=null)
    {
        if(g==null || !AxialProjection(g.View,axis,out var horizontal,out var center) ||
            DrawingInspection.Protected(source) || DimensionParameter(source) is not IDimension model || string.IsNullOrEmpty(model.FullName)) return false;
        var name=model.FullName;
        var point=Rules.ProjectPoint(axis,g.View.ModelToViewTransform?.ArrayData as double[]);
        if(point==null) return false;
        var high=preferHigh ?? (point[horizontal?0:1]>(horizontal?g.Bounds.X:g.Bounds.Y));
        var x=horizontal?(high?g.Bounds.Right+pitch.First:g.Bounds.Left-pitch.First):center;
        var y=horizontal?center:(high?g.Bounds.Top+pitch.First:g.Bounds.Bottom-pitch.First);
        if(!CanPlace(x,y)) return false;
        bool Same(IDisplayDimension other)=>other.Type2==(int)swDimensionType_e.swDiameterDimension &&
            DimensionParameter(other)?.FullName==name;
        if(Dimensions(g.View).Any(Same)) return false;
        document.ClearSelection2(true);
        try
        {
            if(!original.Select3(false,null)) return false;
            DrawingSheetLayout.PlaceNativeAnnotation(document,
                ()=>((IDrawingDoc)document).DragModelDimension(g.View.GetName2(),1,x,y,0));
            var copy=Dimensions(g.View).FirstOrDefault(Same);
            if(copy==null) { PluginDiagnosticLog.Record("直径转移","未复制 "+name); return false; }
            var accepted=false;
            try
            {
                if(!copy.DisplayAsLinear) copy.DisplayAsLinear=true;
                if(!copy.DisplayAsLinear || copy.GetOverride() || !copy.ShowDimensionValue ||
                    !EquivalentValue(ReadValue(copy),size) || copy.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
                    a.GetAttachedEntityCount3()==0 || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    copy.GetDisplayData() is not IDisplayData data || data.GetArrowHeadCount()!=2 ||
                    data.GetArrowHeadAtIndex2(0) is not double[] u || data.GetArrowHeadAtIndex2(1) is not double[] v) return false;
                var i=horizontal?1:0;
                var radius=size*g.Scale/2;
                if(!Rules.SameLinearExtent(center-radius,center+radius,Math.Min(u[i],v[i]),Math.Max(u[i],v[i]),Rules.StationTolerance) ||
                    Math.Abs(u[1-i]-v[1-i])>Rules.StationTolerance) return false;
                original.Visible=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                accepted=original.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                return accepted;
            }
            finally { if(!accepted) HideDimension(copy); }
        }
        finally { document.ClearSelection2(true); }
    }
}
