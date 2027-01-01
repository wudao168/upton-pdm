using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal static bool InternalGroove(double before,double root,double after,double width) =>
        Positive(before) && Positive(after) && width>StationTolerance &&
        root>Math.Max(before,after)+StationTolerance;

    internal static bool DerivedSleeveWall(double outer,double bore,double thickness,bool controlled) =>
        !controlled && Positive(bore) && outer>bore && Positive(thickness) &&
        Math.Abs((outer-bore)/2-thickness)<=StationTolerance;
}

internal sealed partial class DrawingDimensioner
{
    // D240～D242 从真实外端面进入，沿相邻面走到另一端或盲孔底。只在本次配置扫描中保留边。
    private sealed class SleevePath
    {
        internal ViewGeometry Parent;
        internal Anchor Mouth,Exit;
        internal bool Through,Special,FlatBottom;
        internal readonly List<(Anchor Start,Anchor End)> Bores=new();
        internal readonly List<(Anchor Start,Anchor End,double R)> Blends=new();
        internal readonly List<(Anchor Start,Anchor End)> Shoulders=new();
    }

    private SleevePath TraceSleeve(ViewGeometry parent,Anchor mouth,IFace2 plane,double length)
    {
        var path=new SleevePath{Parent=parent,Mouth=mouth};
        var seen=new HashSet<IFace2>{plane};
        var rim=mouth;
        var tol=Rules.StationTolerance;
        if(plane.Normal is not double[] n || n.Length!=3) return null;
        double Depth(double[] p)=>(mouth.Axis[0]-p[0])*n[0]+(mouth.Axis[1]-p[1])*n[1]+(mouth.Axis[2]-p[2])*n[2];
        while(true)
        {
            stop.ThrowIfCancellationRequested();
            var face=AdjacentFaces(rim.Entity).FirstOrDefault(f=>!seen.Contains(f));
            if(face==null || !seen.Add(face) || face.GetSurface() is not ISurface s) return null;
            var shoulder=IsPerpendicularPlane(face,mouth.Axis);
            if(shoulder && Math.Abs(Depth(rim.Axis)-length)<=tol && face.GetLoopCount()>=2 &&
                face.Normal is double[] normal && n.Zip(normal,(a,b)=>a*b).Sum() < -0.999999)
            {
                path.Through=true;
                path.Exit=rim;
                break;
            }
            if(!shoulder && !s.IsCylinder() && !s.IsCone() && !s.IsTorus()) return null;
            if(s.IsCylinder() && !IsInternalCylinder(face,mouth.Axis,rim.Diameter)) return null;
            var rings=CircleEdges(face).Where(t=>!Equals(t.Edge,rim.Entity) && SameAxis(mouth.Axis,t.Circle)).ToArray();
            // 盲腔底面可以有独立的安装孔。仍须核实当前孔径所在的圆边属于该底面的外环。
            var bottom=shoulder && rings.Length==0 && Depth(rim.Axis)>tol &&
                face.GetLoops() is object[] loops && loops.OfType<ILoop2>().Any(loop=>
                    loop.IsOuter() && loop.GetEdges() is object[] edges && edges.Contains(rim.Entity));
            if(rings.Length==0 && (bottom || (shoulder || s.IsCone()) && face.GetLoopCount()==1))
            {
                path.Exit=rim; // 有效孔底，钻尖不加入深度
                path.FlatBottom=bottom;
                break;
            }
            if(rings.Length!=1) return null;
            var next=new Anchor(rings[0].Edge,0,0,2*rings[0].Circle[6],rings[0].Circle);
            var delta=Depth(next.Axis)-Depth(rim.Axis);
            if(delta < -tol || Depth(next.Axis)>length+tol || shoulder && Math.Abs(delta)>tol) return null;
            if(s.IsCylinder())
            {
                if(delta<=tol || !EquivalentValue(next.Diameter,rim.Diameter)) return null;
                var owner=HoleSource(face);
                if(owner!=null && (!IsPlainHoleSource(owner) || Rules.CenterDrillDesignation(owner.Name))) path.Special=true;
                path.Bores.Add((rim,next));
            }
            if(shoulder) path.Shoulders.Add((rim,next));
            if(s.IsTorus() && s.TorusParams is double[] torus && torus.Length>=8 &&
                SameAxis(torus,mouth.Axis) && torus[7]>tol) path.Blends.Add((rim,next,torus[7]));
            rim=next;
        }
        return path.Bores.Count>0?path:null;
    }

    // 先安排纵剖，随后才分配外径、倒角与总长。自检只读当前图页。
    private ViewGeometry sleeveMain;
    private bool attemptedSleeveSection;
    private void PrepareSleeve(ViewGeometry[] views,ViewGeometry end,Anchor hub,List<string> findings)
    {
        if((!CircleFillsBody(end,hub) && !(Transmission?.Certain==true && Transmission.Wheel && ExteriorCylinderRim(hub))) || !end.Circles.Any(c=>c.Diameter<hub.Diameter && SameAxis(c.Axis,hub.Axis))) return;
        var profiles=new List<(ViewGeometry G,bool H,double Center,Anchor[] Ends)>();
        foreach(var g in views)
            if(g!=end && AxialProjection(g.View,hub.Axis,out var h,out var center))
                profiles.Add((g,h,center,Array.Empty<Anchor>()));
        ReviewSleeve(views,hub.Axis,profiles,null,null,false,findings,prepare:true);
    }

    private void ReviewSleeve(ViewGeometry[] scope,double[] axis,
        List<(ViewGeometry G,bool H,double Center,Anchor[] Ends)> profiles,
        Dictionary<ViewGeometry,IDisplayDimension[]> dimensions,List<Anchor> outer,bool total,List<string> findings,bool prepare=false)
    {
        if(profiles.Count==0 || scope[0].View.ReferencedDocument is not IModelDoc2 model ||
            model.ConfigurationManager.ActiveConfiguration?.Name!=scope[0].View.ReferencedConfiguration) return;
        var axial=profiles[0];
        var box=axial.G.Bounds.Inset(axial.G.Border);
        if(!box.Valid || axial.G.View.ModelToViewTransform?.ArrayData is not double[] transform) return;
        var length=(axial.H?box.Width:box.Height)/axial.G.Scale;
        var seen=new List<double[]>();
        foreach(var parent in SectionMothers(scope.Where(g=>!profiles.Any(p=>p.G==g)),g=>g.View))
        foreach(var mouth in parent.Circles.Where(r=>r.Entity is IEdge && SameAxis(axis,r.Axis)).OrderByDescending(r=>r.Diameter))
        {
            if(seen.Any(r=>Rules.SameOpening(r,mouth.Axis)) ||
                Rules.ProjectPoint(mouth.Axis,transform) is not double[] p) continue;
            var at=p[axial.H?0:1];
            if(!Rules.DatumStation(at,axial.H?box.Left:box.Bottom,axial.G.Scale) &&
                !Rules.DatumStation(at,axial.H?box.Right:box.Top,axial.G.Scale)) continue;
            var plane=AdjacentFaces(mouth.Entity).FirstOrDefault(f=>IsPerpendicularPlane(f,axis) &&
                f.GetLoopCount()>=2 && f.Normal is double[] n &&
                Rules.FacesOpening(n,parent.View.ModelToViewTransform?.ArrayData as double[]));
            if(plane==null || !CircleEdges(plane).Any(e=>SameAxis(axis,e.Circle) &&
                e.Circle[6]>mouth.Axis[6]+Rules.StationTolerance)) continue;
            var path=TraceSleeve(parent,mouth,plane,length);
            if(path==null || path.Special) continue;
            var recess=path.FlatBottom && path.Bores.Count==1 && Equals(path.Bores[0].Start.Entity,mouth.Entity);
            if(!recess && !path.Through && path.Bores.Count<2) continue;
            seen.Add(mouth.Axis);
            seen.Add(path.Exit.Axis);
            // 不把有中心通孔的板件或法兰一概当作轴套。复杂回转件仍逐级核对内孔。
            var sleeve=path.Through && (sleeveMain!=null && audit==null ||
                Transmission?.Certain==true && Transmission.Wheel && path.Bores.Count>=2 ||
                RevolvedOnly(parent.View,axis,allowFillets:true));
            if(!sleeve && !recess && (prepare || path.Bores.Count<2)) continue;
            var key=parent.View.GetName2()+" · "+(recess?"同轴盲腔":sleeve?"D240 轴套":"D241 阶梯孔")+" "+seen.Count/2;
            var firstAngle=((IDrawingDoc)document).GetCurrentSheet() is ISheet sheet &&
                sheet.GetProperties2() is double[] {Length:>=5} properties && properties[4]!=0;
            var cuts=SheetModelViews((IDrawingDoc)document).Where(v=>Equals(v.ReferencedDocument,model) &&
                v.ReferencedConfiguration==parent.View.ReferencedConfiguration && v.GetSection() is IDrSection cut &&
                !cut.GetPartialSection() && CutPasses(parent.View,cut,axis) &&
                AxialProjection(v,axis,out _,out _))
                .OrderByDescending(v=>StandardSectionMother(parent.View) && OnSectionRay(parent.View,v,SectionRay(parent.View,v,firstAngle)))
                .ToArray();
            ViewGeometry chosen=null;
            bool Verified(ViewGeometry g)
            {
                if(g.View.GetSection() is not IDrSection line || !CutPasses(parent.View,line,axis) ||
                    !AxialProjection(g.View,axis,out var h,out var center) ||
                    path.Bores.Any(b=>!SleeveStation(g,b.Start,h,center).HasValue ||
                                      !SleeveStation(g,b.End,h,center).HasValue)) return false;
                chosen=g;
                return true;
            }
            bool shown=false;
            foreach(var v in cuts)
            {
                var view=dimensions?.Keys.FirstOrDefault(k=>Equals(k.View,v))??ReadGeometry(v,true,partCoordinates:true);
                if(!Verified(view)) continue;
                shown=true;
                break;
            }
            if(!shown && cuts.Length==0 && audit==null && (!sleeve || !attemptedSleeveSection) &&
                sectionEvidence.Count<Rules.NormalSectionCount)
            {
                if(sleeve) attemptedSleeveSection=true;
                var range=new Rules.CutRange(axial.H,0,0,1,1);
                shown=TrySection(parent,mouth,Verified,true,out _,range,true,fullOnly:true);
            }
            if(prepare && !recess)
            {
                if(shown) sleeveMain=chosen;
                return;
            }
            if(shown)
                CheckSleeveSection(path,chosen,dimensions??scope.ToDictionary(g=>g,g=>Dimensions(g.View).ToArray()),
                    outer,total,key,findings,sleeve);
            if(prepare) return;
            audit?.Coverage.Set(key+" 过轴纵剖",shown?true:null);
            if(!shown) findings.Add(key+" 未核实完整过轴纵剖，请核对内外径、总长、各级台肩、槽及倒角。");
        }
    }

    private readonly struct BoreStation
    {
        internal readonly IVertex Low,High;
        internal readonly double At,Radius;
        internal BoreStation(IVertex low,IVertex high,double at,double radius)
            =>(Low,High,At,Radius)=(low,high,at,radius);
    }

    private BoreStation? SleeveStation(ViewGeometry g,Anchor rim,bool horizontal,double center,bool both=true)
    {
        if(g.View.ModelToViewTransform?.ArrayData is not double[] m ||
            Rules.ProjectPoint(rim.Axis,m) is not double[] pos) return null;
        var i=horizontal?0:1;
        var radius=rim.Diameter*g.Scale/2;
        IVertex Vertex(double across)
        {
            var point=(double[])pos.Clone();
            point[1-i]=across;
            return g.Lines.Where(l=>l.Entity is IEdge && (ProjectedEdge.SamePoint(l.Start,point)||ProjectedEdge.SamePoint(l.End,point)))
                .Select(l=>SectionRimVertex(l,(IEdge)l.Entity,rim.Axis,rim.Diameter/2,new[]{point})).FirstOrDefault(v=>v!=null);
        }
        var low=Vertex(center-radius);
        if(low==null) return null;
        var high=both?Vertex(center+radius):null;
        if(both && (high==null || Equals(low,high))) return null;
        return new BoreStation(low,high,pos[i],radius);
    }

    private bool SleevePair(IDisplayDimension d,IVertex a,IVertex b) =>
        (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation note &&
        note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !(audit?.Dangling(note)??note.IsDangling()) &&
        !(audit?.Overridden(d)??d.GetOverride()) && d.ShowDimensionValue &&
        (audit?.Attached(note)??note.GetAttachedEntities3() as object[]) is { Length:2 } refs &&
        refs.Contains(a) && refs.Contains(b);

    private bool GrooveDetail(ViewGeometry cut,Anchor a,Anchor b,BoreStation first,BoreStation last,
        bool h,double center,List<string> findings)
    {
        var width=AxisDistance(a.Axis,b.Axis);
        bool Measure(ViewGeometry local,bool create)
        {
            if(local.Scale<=cut.Scale || local.View.GetBaseView() is not IView parent || !Equals(parent,cut.View) ||
                !AxialProjection(local.View,a.Axis,out var horizontal,out var mid) || horizontal!=h ||
                SleeveStation(local,a,h,mid,false) is not BoreStation x ||
                SleeveStation(local,b,h,mid,false) is not BoreStation y) return false;
            bool Match(IDisplayDimension d)=>SleevePair(d,x.Low,y.Low) &&
                SectionWitness(d,h,x.At,y.At,mid-x.Radius,lastContact:mid-y.Radius);
            if(!create) return (AuditDimensions(local.View)??Dimensions(local.View).ToArray()).Any(Match);
            return AddLinear(local,x.Low,y.Low,width,h,-Offset,true,midpoint:(x.At+y.At)/2,verify:Match);
        }
        var children=audit!=null?audit.DetailChildren(cut.View):SheetModelViews((IDrawingDoc)document)
            .Where(v=>v.GetDetail()!=null && Equals(v.GetBaseView(),cut.View));
        if(children.Any(v=>Measure(ReadGeometry(v,true,partCoordinates:true),false))) return true;
        if(audit!=null || width*cut.Scale>=Rules.DetailCrowdingGap ||
            !attemptedLocationDetails.Add(cut.View)) return false;
        var plan=Rules.LocationDetail(cut.Scale,width,width);
        if(!(plan.Den>0)) return false;
        var along=(first.At+last.At)/2;
        var across=center-first.Radius;
        var anchor=new Anchor(null,h?along:across,h?across:along);
        return CreateVerifiedDetail(cut,anchor,(plan.Num,plan.Den),plan.Radius,null,null,findings,
            local=>Measure(local,true));
    }

    private void CheckSleeveSection(SleevePath path,ViewGeometry g,Dictionary<ViewGeometry,IDisplayDimension[]> dimensions,
        List<Anchor> outer,bool total,string key,List<string> findings,bool sleeve)
    {
        var axis=path.Mouth.Axis;
        if(!AxialProjection(g.View,axis,out var h,out var center) || !(g.Scale>0)) return;
        var dims=AuditDimensions(g.View)??Dimensions(g.View).ToArray();
        var spans=ReadLinearSpans(g.View,dims);
        var links=spans.Where(s=>s.Horizontal==h && s.Dimension.ShowDimensionValue &&
            !(audit?.Overridden(s.Dimension)??s.Dimension.GetOverride()) && !(audit?.Dangling(s.Annotation)??s.Annotation.IsDangling()) &&
            s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
            (audit?.Attached(s.Annotation)??s.Annotation.GetAttachedEntities3() as object[]) is { Length:2 } refs &&
            refs.All(r=>r is IEdge or IVertex or IFace2)).Select(s=>(s.Start,s.End)).ToList();
        var points=new Dictionary<object,BoreStation?>();
        BoreStation? Point(Anchor rim)
        {
            if(!points.TryGetValue(rim.Entity,out var result))
                points[rim.Entity]=result=SleeveStation(g,rim,h,center);
            return result;
        }
        void Check(string label,bool ok,bool absent=false)
        {
            audit?.Coverage.Set(key+" · "+label,ok?true:absent?false:null);
            if(!ok) findings.Add(key+" · "+label+" 未核实，请检查同一孔段的剖面、端面与原生引用。");
        }
        var layer=1;
        bool Length(BoreStation a,BoreStation b,bool width=false,Anchor start=default,Anchor end=default)
        {
            if(Rules.DatumStation(a.At,b.At,g.Scale)) return false;
            bool Match(IDisplayDimension d)=>SleevePair(d,a.Low,b.Low) &&
                SectionWitness(d,h,a.At,b.At,center-a.Radius,lastContact:center-b.Radius);
            if(dims.Any(Match)) return true;
            // 已有分段或独立控制形成完整路径时不再补闭环。仍提示检查是否可按同一入口表达。
            if(Rules.ProfilePath(a.At,b.At,g.Scale,links)) return false;
            if(width && GrooveDetail(g,start,end,a,b,h,center,findings))
            {
                links.Add((a.At,b.At));
                return true;
            }
            if(audit!=null || !AddLinear(g,a.Low,b.Low,Math.Abs(a.At-b.At)/g.Scale,h,-layer++*Offset,true,
                midpoint:(a.At+b.At)/2,verify:Match)) return false;
            links.Add((a.At,b.At));
            return true;
        }
        var inlet=Point(path.Mouth);
        var outlet=Point(path.Exit);
        if(total && path.Through && inlet.HasValue && outlet.HasValue)
            links.Add((inlet.Value.At,outlet.Value.At));
        var bores=path.Bores;
        var sized=new HashSet<int>();
        var grooves=new HashSet<int>();
        for(int i=1;i+1<bores.Count;i++)
        {
            var (a,b)=bores[i];
            if(Rules.InternalGroove(bores[i-1].Start.Diameter,a.Diameter,bores[i+1].Start.Diameter,
                AxisDistance(a.Axis,b.Axis))) grooves.Add(i);
        }
        var diameterLayer=1;
        for(int i=0;i<bores.Count;i++)
        {
            stop.ThrowIfCancellationRequested();
            var (a,b)=bores[i];
            var slot=grooves.Contains(i);
            var label=(slot?(IsNamedSealGroove(a.Entity,b.Entity)?"SL02 内径密封槽 ":"D242 内槽 "):"D241 孔段 ")+(i+1);
            if(Point(a) is not BoreStation x || Point(b) is not BoreStation y)
            {
                Check(label+" 两端实体",false);
                continue;
            }
            bool Size(IDisplayDimension d,BoreStation v)=>SleevePair(d,v.Low,v.High) &&
                Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix)) &&
                SectionWitness(d,!h,center-v.Radius,center+v.Radius,v.At,center,a.Diameter,g.Scale);
            var has=dims.Any(d=>Size(d,x)||Size(d,y));
            var ends=new[]{a,b};
            var existing=dimensions.Where(pair=>!Equals(pair.Key.View,g.View)).SelectMany(pair=>pair.Value)
                .Where(d=>(audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation note &&
                note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !(audit?.Dangling(note)??note.IsDangling()) &&
                !(audit?.Overridden(d)??d.GetOverride()) && ((audit?.Callout(d)??d.IsHoleCallout()) ||
                d.ShowDimensionValue && (swDimensionType_e)d.Type2==swDimensionType_e.swDiameterDimension &&
                EquivalentValue(audit?.Value(d)??ReadValue(d),a.Diameter)) && RefersToHole(d,ends)).Distinct().ToArray();
            if(!has && audit==null && existing.All(d=>PlainDiameter(d) && DimensionParameter(d)?.IsReference()==true))
            {
                var v=x.At<y.At?x:y;
                has=AddLinear(g,v.Low,v.High,a.Diameter,!h,diameterLayer++*Offset,midpoint:center,
                    verify:d=>Size(d,v),prepare:d=>d.SetText(TextPrefix,Rules.SectionDiameterPrefix(1)));
                if(has) foreach(var old in existing) HideDimension(old);
            }
            if(has) sized.Add(i);
            Check(label+(slot?" 槽底直径":" 内径"),has || existing.Any(d=>
                !(audit?.Callout(d)??d.IsHoleCallout()) || Rules.MentionsDiameter(audit==null?DisplayText(d):CheckedText(d),a.Diameter)),
                audit!=null && slot && !has && existing.Length==0 && !g.HasUnverifiedCurves &&
                !OtherEvidence(g.View,null,a.Entity,b.Entity,x.Low,x.High,y.Low,y.High) &&
                !dims.Any(d=>RelatedAttachment(d,new object[]{a.Entity,b.Entity,x.Low,x.High,y.Low,y.High})));
            if(slot)
            {
                // 槽底若有过渡圆角，切点间距小于实际槽宽。取夹住该段槽底的两处真实侧壁。
                var sides=path.Shoulders.Where(pair=>
                    AxisDistance(path.Mouth.Axis,pair.Start.Axis)>=AxisDistance(path.Mouth.Axis,bores[i-1].End.Axis)-Rules.StationTolerance &&
                    AxisDistance(path.Mouth.Axis,pair.End.Axis)<=AxisDistance(path.Mouth.Axis,bores[i+1].Start.Axis)+Rules.StationTolerance)
                    .ToArray();
                if(sides.Length==2 && sides[0].Start.Diameter<sides[0].End.Diameter &&
                    sides[1].Start.Diameter>sides[1].End.Diameter &&
                    Point(sides[0].End) is BoreStation near && Point(sides[1].Start) is BoreStation far)
                {
                    Check(label+" 槽宽",Length(near,far,true,sides[0].End,sides[1].Start));
                    Check(label+" 轴向位置",inlet is BoreStation origin && Length(origin,near));
                }
                else Check(label+" 槽侧壁、宽度及位置",false);
            }
            else if(i+1<bores.Count && !grooves.Contains(i+1))
            {
                // 台肩面对大孔端。两端加工分别量深，禁止从同一端贯穿去标反向沉孔。
                var reverse=path.Through && bores[i+1].Start.Diameter>a.Diameter;
                var datum=reverse?outlet:inlet;
                var shoulders=path.Shoulders.Where(pair=>
                    AxisDistance(path.Mouth.Axis,pair.Start.Axis)>=AxisDistance(path.Mouth.Axis,b.Axis)-Rules.StationTolerance &&
                    AxisDistance(path.Mouth.Axis,pair.End.Axis)<=AxisDistance(path.Mouth.Axis,bores[i+1].Start.Axis)+Rules.StationTolerance)
                    .ToArray();
                var shoulder=shoulders.Length==1?Point(reverse?shoulders[0].End:shoulders[0].Start):null;
                Check(label+" 台肩深度",datum is BoreStation zero && shoulder is BoreStation at && Length(zero,at));
            }
            else if(!path.Through && i==bores.Count-1)
                Check(label+" 有效总深",inlet is BoreStation origin && Length(origin,y));
        }
        var blendIndex=0;
        foreach(var (a,b,r) in path.Blends)
        {
            var arc=g.Arcs.FirstOrDefault(t=>t.TrueShape && EquivalentValue(t.Rim.Diameter,2*r) &&
                t.Rim.Entity is IEdge edge && edge.GetCurveParams3() is ICurveParamData range &&
                range.StartPoint is double[] p && range.EndPoint is double[] q &&
                (MatchesRimPoint(p,a.Axis,a.Diameter/2) && MatchesRimPoint(q,b.Axis,b.Diameter/2) ||
                 MatchesRimPoint(q,a.Axis,a.Diameter/2) && MatchesRimPoint(p,b.Axis,b.Diameter/2)));
            bool Radius(IDisplayDimension d)=>(audit?.Kind(d)??g.SheetKind(d))==swDimensionType_e.swRadialDimension &&
                !(audit?.Overridden(d)??d.GetOverride()) && d.ShowDimensionValue &&
                (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation note &&
                !(audit?.Dangling(note)??note.IsDangling()) && note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                EquivalentValue(audit?.Value(d)??ReadValue(d),r) && RefersToHole(d,new[]{arc.Rim}) &&
                RadiusTipFits(d,new[]{arc})==true;
            var marked=arc.Edge!=null && dims.Any(Radius);
            if(!marked && audit==null && arc.Edge!=null && !dims.Any(d=>RefersToHole(d,new[]{arc.Rim})) &&
                OutsideRadiusPosition(g,arc,null,out var px,out var py))
                marked=TryCreate(g,arc.Edge,null,r,swDimensionType_e.swRadialDimension,
                    ()=>document.AddDimension2(px,py,0) as IDisplayDimension,verify:Radius);
            Check("D242 过渡圆角 "+(++blendIndex)+" R"+Millimetres(r),marked);
        }
        if(!sleeve) return;
        Check("D240 总长",total || inlet is BoreStation from && outlet is BoreStation to && Length(from,to));
        Check("D240 外径",outer.Count>0);
        // 仅在等截面直套上处理可推算壁厚。对其他截面保留全部控制，不能跨内槽、台阶借用直径。
        if(bores.Count!=1 || !sized.Contains(0) || path.Blends.Count!=0 || outer.Count<2 ||
            outer.Any(o=>!EquivalentValue(o.Diameter,outer[0].Diameter))) return;
        foreach(var (a,b) in new[]{(bores[0].Start,bores[0].End),(bores[0].End,bores[0].Start)})
        {
            var skin=outer.FirstOrDefault(o=>AxisDistance(a.Axis,o.Axis)<=Rules.StationTolerance);
            if(skin.Entity==null || Point(skin) is not BoreStation outside || Point(a) is not BoreStation inside) continue;
            foreach(var span in spans.Where(s=>s.Horizontal!=h &&
                (SleevePair(s.Dimension,outside.Low,inside.Low) || SleevePair(s.Dimension,outside.High,inside.High))))
            {
                var d=span.Dimension;
                var controlled=wallDimensions.Contains(d) || !PlainLinearCandidate(d) ||
                    Rules.PreserveChainControl(audit?.SelectionName(d)??d.GetNameForSelection());
                if(audit!=null && (audit.Parameter(d,requireModel:false) is not IDimension parameter ||
                    !parameter.IsReference() || parameter.Tolerance?.Type!=(int)swTolType_e.swTolNONE)) continue;
                if(!Rules.DerivedSleeveWall(skin.Diameter,a.Diameter,Math.Abs(span.End-span.Start)/g.Scale,controlled)) continue;
                if(audit==null && DimensionParameter(d)?.IsReference()==true) HideDimension(d);
                else if(audit!=null) findings.Add(key+" · D243 内外径已确定，请核对壁厚是否独立控制。");
            }
        }
    }
}
