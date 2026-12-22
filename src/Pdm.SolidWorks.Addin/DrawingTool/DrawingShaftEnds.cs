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
    private static string ConeAngleText(double half)=>"锥面半角 "+Rules.PatternNumber(half*180/Math.PI)+"°";

    private bool ConeAngleNote(ViewGeometry view,Anchor tip,Anchor root,double half)
    {
        var notes=audit!=null ? audit.Notes(view.View) :
            (view.View.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>();
        return notes.Any(n=>Rules.NoteText(n.GetText())==ConeAngleText(half) &&
            n.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
            a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
            (audit?.Attached(a)??a.GetAttachedEntities3() as object[]) is object[] refs &&
            (refs.Contains(tip.Entity) || refs.Contains(root.Entity)));
    }

    private bool AddConeAngleNote(ViewGeometry g,Anchor tip,Anchor root,double half,bool horizontal)
    {
        if(Is45Degrees(half)) return false;
        var body=g.Bounds;
        var at=(Coordinate(tip,horizontal)+Coordinate(root,horizontal))/2;
        foreach(var high in new[]{true,false})
        {
            var x=horizontal?at:high?body.Right+Offset:body.Left-Offset;
            var y=horizontal?(high?body.Top+Offset:body.Bottom-Offset):at;
            if(CanPlace(x,y) && InsertVerifiedHoleNote(g,tip,ConeAngleText(half),x,y,exactAttachment:true)) return true;
        }
        return false;
    }

    // D237 只选同一完整外锥的两条真形母线。尺寸必须返回完整锥角及两个原生引用。
    private bool TryShaftConeAngle(ViewGeometry g,IFace2 cone,Anchor small,Anchor large,double half)
    {
        if(audit!=null ||
            g.View.ModelToViewTransform?.ArrayData is not double[] m ||
            Rules.ProjectPoint(small.Axis,m) is not double[] a || Rules.ProjectPoint(large.Axis,m) is not double[] b) return false;
        var length=AxisDistance(small.Axis,large.Axis)*g.Scale;
        if(length<=EntityTolerance) return false;
        var x=b[0]+(b[0]-a[0])*Offset/length;
        var y=b[1]+(b[1]-a[1])*Offset/length;
        if(!CanPlace(x,y)) return false;
        var edges=new HashSet<object>((cone.GetEdges() as object[]??Array.Empty<object>()).OfType<IEdge>());
        var lines=g.Lines.Where(l=>edges.Contains(l.Entity)).ToArray();
        object Pick(IEnumerable<ProjectedEdge> candidates,int sign)
        {
            if(!Rules.ConeSideProjection(a,b,small.Diameter/2,large.Diameter/2,g.Scale,sign,EntityTolerance,
               out var from,out var to)) return null;
            foreach(var l in candidates)
            {
                if(!Rules.SameSegment(from,to,l.Start,l.End,Rules.StationTolerance*g.Scale)) continue;
                if(l.Entity is IEdge) return l.Entity;
                if(l.Entity is ISilhouetteEdge edge)
                    return new OutlinePick{Edge=edge,X=(from[0]+to[0])/2,Y=(from[1]+to[1])/2};
            }
            return null;
        }
        var one=Pick(lines,1);
        var two=Pick(lines,-1);
        if((one==null || two==null) && CanReadOutline)
        {
            var silhouettes=FaceSilhouettes(g.View,cone,m).ToArray();
            one??=Pick(silhouettes,1);
            two??=Pick(silhouettes,-1);
        }
        var first=one is OutlinePick firstPick?firstPick.Edge:one;
        var second=two is OutlinePick secondPick?secondPick.Edge:two;
        if(first==null || second==null || Equals(first,second)) return false;
        stop.ThrowIfCancellationRequested();
        return TryCreate(g,one,two,2*half,swDimensionType_e.swAngularDimension,
            ()=>document.AddDimension2(x,y,0) as IDisplayDimension,
            verify:d=>!d.GetOverride() && d.ShowDimensionValue && d.GetAnnotation() is IAnnotation note &&
                note.GetAttachedEntities3() is object[] refs && refs.Length==2 &&
                refs.Contains(first) && refs.Contains(second));
    }

    private void ReviewOffsetAndCenters(ViewGeometry[] scope,
        List<(ViewGeometry G,bool H,double Center,Anchor[] Ends)> profiles,double[] axis,Anchor[] skins,
        Dictionary<ViewGeometry,IDisplayDimension[]> dimensions,List<string> findings)
    {
        var checkedFaces=new HashSet<IFace2>();
        var eccentrics=new HashSet<IFace2>();
        var centers=new List<ShaftCenter>();
        var axial=profiles.Select(p=>p.G).ToArray();
        var endViews=scope.Except(axial).Where(g=>g.Circles.Count>0).ToArray();
        ReviewShaftEndHoleOffsets(endViews,axis,findings);
        foreach(var rim in skins.OrderByDescending(r=>r.Diameter))
        foreach(var face in AdjacentFaces(rim.Entity))
        {
            if(!checkedFaces.Add(face) || !IsPerpendicularPlane(face,axis)) continue;
            stop.ThrowIfCancellationRequested();
            try
            {
                var circles=CircleEdges(face).ToArray();
                if(!circles.Any(c=>Equals(c.Edge,rim.Entity))) continue;
                // 只在该端面外圈上查找孔和偏心段，不能从内台肩跨过同心台阶。
                if(circles.Any(c=>c.Circle[6]>rim.Diameter/2+Rules.StationTolerance)) continue;
                var offset=new List<(Anchor Inner,IFace2 Wall,double Distance)>();
                foreach(var (edge,c) in circles)
                {
                    if(Equals(edge,rim.Entity)) continue;
                    if(SameAxis(axis,c))
                    {
                        var entry=ReadShaftCenter(face,edge,c,endViews);
                        if(entry!=null) centers.Add(entry);
                        continue;
                    }
                    if(!ShaftRim(rim)) continue;
                    var distance=Rules.EccentricOffset(rim.Axis,c);
                    if(distance<=0) continue;
                    var wall=AdjacentFaces(edge).FirstOrDefault(f=>!f.FaceInSurfaceSense() &&
                        f.GetSurface() is ISurface s && s.IsCylinder() && s.CylinderParams is double[] cyl &&
                        SameAxis(c,cyl) && EquivalentValue(c[6],cyl[6]));
                    if(wall!=null) offset.Add((new Anchor(edge,0,0,2*c[6],c),wall,distance));
                }
                // 同一端面有多处凸台时不可据此断定偏心轴。
                if(offset.Count!=1 || !eccentrics.Add(offset[0].Wall)) continue;
                var (inner,surface,value)=offset[0];
                var ends=CircleEdges(surface).Where(e=>SameAxis(e.Circle,inner.Axis))
                    .Select(e=>new Anchor(e.Edge,0,0,e.Circle[6]*2,e.Circle)).ToArray();
                if(!ends.Any(r=>AxisDistance(r.Axis,inner.Axis)>Rules.StationTolerance)) continue;
                var key=profiles[0].G.View.GetName2()+" · D238 Ø"+Millimetres(inner.Diameter)+" 偏心段 "+eccentrics.Count+" · ";
                void Check(string label,bool ok,bool diameter=false)
                {
                    bool absent=false;
                    if(audit!=null && !ok && diameter && ends.Length==2 &&
                        scope.All(g=>!g.HasUnverifiedCurves))
                    {
                        var targets=ends.Select(e=>e.Entity).Concat(new object[]{surface}).ToArray();
                        absent=!OtherEvidence(profiles[0].G.View,null,targets) &&
                            !scope.Any(g=>dimensions[g].Any(d=>RelatedAttachment(d,targets)));
                    }
                    audit?.Coverage.Set(key+label,ok?true:absent?false:null);
                    if(!ok) findings.Add(key+label+" 未核实，请检查实际轴线和关联尺寸。");
                }
                bool Valid(ViewGeometry g,IDisplayDimension d)=>audit!=null ? Qualified(g.View,d) :
                    d.ShowDimensionValue && !d.GetOverride() && d.GetAnnotation() is IAnnotation ann &&
                    ann.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !ann.IsDangling() &&
                    !ModelSketchSource(g.View,d,ann,audit);
                var size=scope.Any(g=>dimensions[g].Any(d=>(audit?.Kind(d)??g.SheetKind(d))==swDimensionType_e.swDiameterDimension &&
                    Valid(g,d) && !IsThreadOrPitch(d) && RefersToHole(d,ends) &&
                    EquivalentValue(audit?.Value(d)??ReadValue(d),inner.Diameter)));
                var distinctAxis=false;
                foreach(var p in profiles)
                {
                    var g=p.G;
                    var r=g.Rims.FirstOrDefault(e=>ends.Any(t=>Equals(t.Entity,e.Entity)));
                    if(r.Entity==null || !AxialProjection(g.View,inner.Axis,out var along,out var at) || p.H!=along) continue;
                    if(!size && audit==null)
                    {
                        var x=along?g.Bounds.Right+Offset:at;
                        var y=along?at:g.Bounds.Top+Offset;
                        if(CanPlace(x,y)) size=CreateRimDiameter(g,r,x,y);
                    }
                    if(Math.Abs(p.Center-at)<=EntityTolerance) continue;
                    var points=ends.Select(e=>Rules.ProjectPoint(e.Axis,Frame(g.View).Matrix))
                        .Where(pt=>pt!=null).Select(pt=>pt[along?0:1]).ToArray();
                    if(points.Length<2 || points.Max()-points.Min()<=Rules.StationTolerance*g.Scale) continue;
                    bool AxisPresent()=>AxisOverSpan(g.View,along,at,points.Min(),points.Max())!=null;
                    var present=AxisPresent();
                    if(audit==null && !present && InsertCenterline((IDrawingDoc)document,g.View,surface,null))
                        present=AxisPresent();
                    distinctAxis|=present && HasFullAxis(g.View,along,p.Center);
                }
                Check("两条中心线",distinctAxis);
                Check("实际外径",size,diameter:true);
                var measured=false;
                var direction=false;
                foreach(var g in endViews)
                {
                    var a=g.Circles.FirstOrDefault(r=>Equals(r.Entity,rim.Entity));
                    var b=g.Circles.FirstOrDefault(r=>ends.Any(e=>Equals(e.Entity,r.Entity)));
                    if(a.Entity==null || b.Entity==null) continue;
                    var dx=b.X-a.X;
                    var dy=b.Y-a.Y;
                    if(Math.Abs(Math.Sqrt(dx*dx+dy*dy)/g.Scale-value)>Rules.StationTolerance) continue;
                    var horizontal=Math.Abs(dy)<=Rules.StationTolerance*g.Scale;
                    var vertical=Math.Abs(dx)<=Rules.StationTolerance*g.Scale;
                    bool Pair(IDisplayDimension d)=>Valid(g,d) &&
                        (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation a1 &&
                        (audit?.Attached(a1)??a1.GetAttachedEntities3() as object[]) is object[] refs &&
                        refs.Contains(a.Entity) && refs.Contains(b.Entity);
                    measured|=dimensions[g].Any(d=>(audit?.Kind(d)??g.SheetKind(d)) is
                        swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension &&
                        Pair(d) && Math.Abs((audit?.Value(d)??ReadValue(d))-value)<=Rules.StationTolerance);
                    var angle=Math.Atan2(Math.Abs(dy),Math.Abs(dx));
                    direction|=horizontal || vertical || dimensions[g].Any(d=>
                        (audit?.Kind(d)??g.SheetKind(d))==swDimensionType_e.swAngularDimension &&
                        Pair(d) && Math.Abs((audit?.Value(d)??ReadValue(d))-angle)<1e-6);
                    if(!measured && audit==null)
                    {
                        if(horizontal || vertical)
                            measured=AddLinear(g,a.Entity,b.Entity,value,horizontal,Offset,true,verify:Pair);
                        else
                        {
                            var reach=Math.Max(g.Bounds.Width,g.Bounds.Height)/2+Offset;
                            var x=(a.X+b.X)/2-reach*dy/(value*g.Scale);
                            var y=(a.Y+b.Y)/2+reach*dx/(value*g.Scale);
                            if(CanPlace(x,y)) measured=TryCreate(g,a.Entity,b.Entity,value,swDimensionType_e.swLinearDimension,
                                ()=>document.AddDimension2(x,y,0) as IDisplayDimension,prepare:UseArcCenters,verify:Pair);
                        }
                    }
                }
                Check("偏心距 "+Millimetres(value),measured);
                Check("方向角或轴向对齐关系",direction);
            }
            catch(COMException ex)
            {
                RecordNativeAnnotation("轴端结构",scope[0].View,ex);
                findings.Add("D238/D239 请核对偏心轴、中心孔与轴端实体的关联。");
            }
        }
        try { ReviewShaftCenters(centers,scope,dimensions,findings); }
        catch(COMException ex)
        {
            RecordNativeAnnotation("中心孔剖视核对",scope[0].View,ex);
            findings.Add("D239 未能读全中心孔规格或过轴剖视，请核对原生标注。");
        }
    }

    private void ReviewShaftEndHoleOffsets(ViewGeometry[] endViews,double[] axis,List<string> findings)
    {
        var located=new HashSet<IEdge>();
        foreach(var g in endViews.OrderByDescending(g=>g==layoutSide))
        {
            var outer=g.Circles.Where(r=>SameAxis(r.Axis,axis) && ExteriorCylinderRim(r) && CircleFillsBody(g,r))
                .OrderByDescending(r=>r.Diameter).FirstOrDefault();
            if(outer.Entity==null) continue;
            foreach(var hole in g.Circles.Where(r=>r.Entity is IEdge && !SameAxis(r.Axis,axis) &&
                Rules.EccentricOffset(axis,r.Axis)>Rules.StationTolerance &&
                AdjacentFaces(r.Entity).Any(f=>IsInternalCylinder(f,r.Axis,r.Diameter))))
            {
                stop.ThrowIfCancellationRequested();
                if(!located.Add((IEdge)hole.Entity)) continue;
                foreach(var horizontal in new[]{true,false})
                {
                    var from=Coordinate(outer,horizontal);
                    var to=Coordinate(hole,horizontal);
                    var low=Math.Min(from,to);
                    var high=Math.Max(from,to);
                    if(Rules.DatumStation(low,high,g.Scale)) continue;
                    bool Match(LinearSpan span)=>span.Horizontal==horizontal &&
                        Rules.MeasuredExtremes(span.Start,span.End,low,high,g.Scale) &&
                        SheetRefs(span.Dimension) is {Length:2} refs && refs.Contains(outer.Entity) && refs.Contains(hole.Entity);
                    var shown=ReadLinearSpans(g.View).Any(Match);
                    if(!shown && audit==null)
                        shown=AddLinear(g,outer.Entity,hole.Entity,(high-low)/g.Scale,horizontal,Offset,true,
                            midpoint:(low+high)/2,prepare:UseArcCenters,
                            verify:d=>ReadLinearSpans(g.View,new[]{d}).Any(Match));
                    if(!shown) findings.Add(g.View.GetName2()+" · 请核对轴端偏置孔相对中心轴线的定位。");
                }
            }
        }
    }

    private sealed class ShaftCenter
    {
        internal ViewGeometry Parent;
        internal Anchor Mouth;
        internal IFace2 EndFace;
        internal IFeature Feature;
        internal string Spec;
        internal List<double[]> Levels=new();
        internal bool Blind;
    }

    // D239 同轴和锥面仅用于筛选，中心孔还需有明确的模型定义。沿内壁逐级走到实际孔底。
    private ShaftCenter ReadShaftCenter(IFace2 plane,IEdge edge,double[] mouth,ViewGeometry[] ends)
    {
        var wall=AdjacentFaces(edge).FirstOrDefault(f=>!Equals(f,plane) && f.FaceInSurfaceSense());
        if(wall==null || wall.GetFeature() is not IFeature owner) return null;
        if(!Rules.CenterDrillDesignation(owner.Name) && owner.GetTypeName2()!="HoleWzd") return null;
        var wizard=owner.GetTypeName2()=="HoleWzd"?HoleDefinitions.Get(owner):null;
        var size=wizard?.FastenerSize;
        if(!Rules.CenterDrillDesignation(owner.Name) && !Rules.CenterDrillDesignation(size)) return null;
        var entry=new ShaftCenter{EndFace=plane,Feature=owner,Spec=size,Mouth=new Anchor(edge,0,0,2*mouth[6],mouth)};
        foreach(var g in ends)
        {
            var visible=g.Circles.FirstOrDefault(r=>Equals(r.Entity,edge));
            if(visible.Entity==null) continue;
            entry.Parent=g;
            entry.Mouth=visible;
            break;
        }
        entry.Levels.Add(mouth);
        var seen=new HashSet<IFace2>();
        while(wall!=null && seen.Add(wall))
        {
            if(wall.GetSurface() is not ISurface surface) break;
            var rings=CircleEdges(wall).Where(c=>!Equals(c.Edge,edge) && SameAxis(mouth,c.Circle)).ToArray();
            if(rings.Length==0)
            {
                entry.Blind=entry.Levels.Count>1 && (surface.IsCone() || IsPerpendicularPlane(wall,mouth)) &&
                    wall.GetLoopCount()==1;
                break;
            }
            if(rings.Length!=1 || !(surface.IsCylinder() || surface.IsCone() || IsPerpendicularPlane(wall,mouth))) break;
            var next=rings[0];
            if(AxisDistance(next.Circle,mouth)<AxisDistance(entry.Levels.Last(),mouth)-Rules.StationTolerance) break;
            entry.Levels.Add(next.Circle);
            edge=next.Edge;
            wall=AdjacentFaces(edge).FirstOrDefault(f=>!Equals(f,wall));
        }
        return entry;
    }

    private void ReviewShaftCenters(List<ShaftCenter> centers,ViewGeometry[] scope,
        Dictionary<ViewGeometry,IDisplayDimension[]> dimensions,List<string> findings)
    {
        if(centers.Count==0) return;
        var sections=SheetModelViews((IDrawingDoc)document).Where(v=>v.GetSection()!=null &&
            v.ReferencedConfiguration==scope[0].View.ReferencedConfiguration &&
            Equals(v.ReferencedDocument,scope[0].View.ReferencedDocument)).ToList();
        var tol=Rules.StationTolerance;
        bool SameEnds(ShaftCenter a,ShaftCenter b)
        {
            if(!a.Blind || !b.Blind || !Equals(a.Feature,b.Feature) || string.IsNullOrWhiteSpace(a.Spec) ||
                a.Spec!=b.Spec || Rules.IndependentHoleRequirement(a.Spec) ||
                a.Levels.Count!=b.Levels.Count || a.EndFace.Normal is not double[] n || b.EndFace.Normal is not double[] m ||
                n[0]*m[0]+n[1]*m[1]+n[2]*m[2]>-0.999999 ||
                AxisDistance(a.Mouth.Axis,b.Mouth.Axis)<=tol) return false;
            return a.Levels.Zip(b.Levels,(x,y)=>Math.Abs(x[6]-y[6])<=tol &&
                Math.Abs(AxisDistance(x,a.Mouth.Axis)-AxisDistance(y,b.Mouth.Axis))<=tol).All(equal=>equal);
        }
        var calls=centers.ToDictionary(item=>item,item=>scope.SelectMany(g=>dimensions[g].Where(d=>
            (audit?.Callout(d)??d.IsHoleCallout()) && !(audit?.Overridden(d)??d.GetOverride()) &&
            (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation a &&
            a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !(audit?.Dangling(a)??a.IsDangling()) &&
            RefersToHole(d,new[]{item.Mouth}))).Distinct().ToArray());
        var pair=centers.Count==2 && SameEnds(centers[0],centers[1]) && calls.Values.Sum(ds=>ds.Length)<=1;
        var grouped=false;
        foreach(var item in centers.OrderByDescending(c=>calls[c].Length).ThenByDescending(c=>c.Parent!=null))
        {
            if(grouped) break;
            var key=scope[0].View.GetName2()+" · D239 "+item.Feature.Name+" · 轴端 "+(centers.IndexOf(item)+1);
            var count=pair?2:1;
            bool Matches(IDisplayDimension d,string text)=>item.Blind && Rules.ShaftCenterSpec(text,item.Spec,count) &&
                (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation note &&
                (audit?.Attached(note)??note.GetAttachedEntities3() as object[]) is object[] refs &&
                refs.Contains(item.Mouth.Entity) && RefersToHole(d,new[]{item.Mouth});
            var existing=calls[item];
            var ok=existing.Any(d=>Matches(d,audit==null?DisplayText(d):CheckedText(d)));
            if(!ok && audit==null && item.Parent!=null && existing.Length==0 &&
                (!pair || calls.Values.All(ds=>ds.Length==0)) && !string.IsNullOrWhiteSpace(item.Spec) && item.Blind)
                ok=AddWizardCallout(item.Parent,item.Mouth,0,out _,out _,Matches);
            grouped=ok && pair;
            if(!ok && item.Blind && item.Parent!=null && string.IsNullOrWhiteSpace(item.Spec))
            {
                bool Inspect(ViewGeometry g,bool create)=>g.View.GetSection() is IDrSection cut &&
                    CutPasses(item.Parent.View,cut,item.Mouth.Axis) && ShaftCenterSection(item,g,create);
                ok=sections.Any(v=>Inspect(ReadGeometry(v,true),false));
                if(!ok && audit==null && sections.Count==0)
                    ok=TryPartialSection(item.Parent,item.Mouth,g=>{
                        if(!Inspect(g,true)) return false;
                        sections.Add(g.View);
                        return true;
                    },longitudinal:true);
            }
            audit?.Coverage.Set(key+(pair?" 两端同规格数量":" 规格与各级尺寸"),ok?true:null);
            if(!ok) findings.Add(key+(pair?" 请核对两端中心孔的规格、公差和合注数量。":
                " 请核对中心孔原生规格，非标准结构须在过轴剖视逐级核对直径、深度和锥角。"));
        }
    }

    // 在已知通过孔轴的真实剖面上逐段核对。新建剖视未完整标注时由 TryPartialSection 回退。
    private bool ShaftCenterSection(ShaftCenter hole,ViewGeometry g,bool create)
    {
        if(!AxialProjection(g.View,hole.Mouth.Axis,out var h,out var center)) return false;
        var along=h?0:1;
        var across=1-along;
        var dims=AuditDimensions(g.View)??g.OriginalDimensions;
        var vertices=new List<(IVertex Low,IVertex High,double At,double Radius)>();
        var rays=new List<(object A,object B,double Angle)>();
        double[][] previous=null;
        foreach(var ring in hole.Levels)
        {
            var projected=ProjectSectionRim(hole.Parent,g,ring,ring[6],h);
            if(projected.Length!=2) return false;
            var tips=projected.OrderBy(p=>p[across]).Select(point=>g.Lines.Where(l=>l.Entity is IEdge)
                .Select(l=>SectionRimVertex(l,(IEdge)l.Entity,ring,ring[6],new[]{point}))
                .FirstOrDefault(v=>v!=null)).ToArray();
            if(tips.Any(v=>v==null) || Equals(tips[0],tips[1])) return false;
            if(previous!=null)
            {
                var a=vertices.Last();
                var delta=Math.Abs(a.At-projected[0][along])/g.Scale;
                var rise=Math.Abs(a.Radius-ring[6]);
                if(delta>Rules.StationTolerance && rise>Rules.StationTolerance)
                {
                    var sides=g.Lines.Where(l=>l.Entity is IEdge && SectionEdgeJoinsRims(l,previous,projected)).ToArray();
                    if(sides.Length!=2) return false;
                    rays.Add((sides[0].Entity,sides[1].Entity,2*Math.Atan2(rise,delta)));
                }
            }
            vertices.Add((tips[0],tips[1],projected[0][along],ring[6]));
            previous=projected;
        }
        var first=vertices[0];
        bool Linked(IDisplayDimension d,object one,object two)=>
            (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation ann &&
            !(audit?.Overridden(d)??d.GetOverride()) && !(audit?.Dangling(ann)??ann.IsDangling()) &&
            d.ShowDimensionValue && ann.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
            (audit?.Attached(ann)??ann.GetAttachedEntities3() as object[]) is object[] refs &&
            refs.Contains(one) && refs.Contains(two);
        var row=1;
        for(int i=0;i<vertices.Count;i++)
        {
            var v=vertices[i];
            if(i==0 || Math.Abs(vertices[i-1].Radius-v.Radius)>Rules.StationTolerance)
            {
                bool Diameter(IDisplayDimension d)=>Linked(d,v.Low,v.High) &&
                    Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix)) &&
                    SectionWitness(d,!h,center-v.Radius*g.Scale,center+v.Radius*g.Scale,v.At,center,2*v.Radius,g.Scale);
                if(!dims.Any(Diameter) && !(create && AddLinear(g,v.Low,v.High,2*v.Radius,!h,row++*Offset,
                    midpoint:center,verify:Diameter,prepare:d=>d.SetText(TextPrefix,Rules.SectionDiameterPrefix(1))))) return false;
            }
            // 锥段由两径和锥角确定。只给直孔级补实际终止深度，不标钻尖。
            if(i==0 || Math.Abs(vertices[i-1].Radius-v.Radius)>Rules.StationTolerance) continue;
            var depth=Math.Abs(first.At-v.At)/g.Scale;
            if(depth<=Rules.StationTolerance) return false;
            bool Depth(IDisplayDimension d)=>Linked(d,first.Low,v.Low) &&
                SectionWitness(d,h,first.At,v.At,center-first.Radius*g.Scale,lastContact:center-v.Radius*g.Scale);
            if(!dims.Any(Depth) && !(create && AddLinear(g,first.Low,v.Low,depth,h,-row++*Offset,
               midpoint:(first.At+v.At)/2,verify:Depth))) return false;
        }
        foreach(var ray in rays)
        {
            bool Angle(IDisplayDimension d)=>(audit?.Kind(d)??g.SheetKind(d))==swDimensionType_e.swAngularDimension &&
                Linked(d,ray.A,ray.B) && Math.Abs((audit?.Value(d)??ReadValue(d))-ray.Angle)<1e-6;
            if(dims.Any(Angle)) continue;
            var x=h?first.At+Math.Sign(first.At-vertices.Last().At)*Offset:center;
            var y=h?center:first.At+Math.Sign(first.At-vertices.Last().At)*Offset;
            if(!create || !CanPlace(x,y) || !TryCreate(g,ray.A,ray.B,ray.Angle,swDimensionType_e.swAngularDimension,
                ()=>document.AddDimension2(x,y,0) as IDisplayDimension,verify:Angle)) return false;
        }
        return true;
    }
}
