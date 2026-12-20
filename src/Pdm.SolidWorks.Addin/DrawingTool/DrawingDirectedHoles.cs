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
    // 只在一次出图内传递模型坐标和加工要求。补投影、重建后重新取得本视图的实际边。
    private readonly List<DirectedHole> directedHoles=new();

    private sealed class DirectedHole
    {
        internal double[] Entry,Shell,Bore,Plane;
        internal int Segment;
        internal double Station;
        internal string Source="",Thread="",Grade="",End="";
        internal bool Pattern,Curved,Intersection,Independent;
        internal double[] Direction=>new[]{Entry[3],Entry[4],Entry[5]};
    }

    private static DirectedHole ReadDirectedHole(IFace2 wall,double[] axis,Dictionary<IFace2,int> segments,
        List<IEdge> curved,(IEdge Edge,double[] Circle)[] rings)
    {
        var entries=new List<DirectedHole>();
        var outlets=new List<double[]>();
        var ends=new List<(IFace2 Face,double[] Ring)>();
        if(StandardDirection(new[]{axis[3],axis[4],axis[5]})==0)
        {
            foreach(var (edge,ring) in rings)
            {
                var other=AdjacentFaces(edge).FirstOrDefault(f=>!Equals(f,wall));
                if(other==null) continue;
                ends.Add((other,ring));
                if(other.Normal is not double[] n || !IsPerpendicularPlane(other,axis) ||
                    other.GetLoopCount()<2 || ShoulderFace(other,ring)) continue;
                var entry=(double[])ring.Clone();
                Array.Copy(n,0,entry,3,3);
                entries.Add(new DirectedHole{Entry=entry});
            }
        }
        foreach(var edge in curved)
        {
            var other=AdjacentFaces(edge).FirstOrDefault(f=>!Equals(f,wall));
            if(other?.GetSurface() is not ISurface surface) continue;
            if(surface.IsCylinder() && surface.CylinderParams is double[] shell)
            {
                if(other.FaceInSurfaceSense())
                {
                    if(!SameAxis(axis,shell) && !outlets.Any(b=>SameAxis(b,shell))) outlets.Add(shell);
                    continue;
                }
                if(edge.GetCurveParams2() is not double[] sample ||
                    !Rules.RadialOpening(shell,axis,sample,out var opening,out var station)) continue;
                if(!segments.TryGetValue(other,out var id)) segments[other]=id=segments.Count+1;
                entries.Add(new DirectedHole{Entry=opening,Shell=shell,Segment=id,Station=station,Curved=true});
            }
            else if(surface.IsPlane() && edge.GetCurve() is ICurve curve && curve.IsEllipse() && other.Normal is double[] normal &&
                other.GetLoopCount()>1 && surface.PlaneParams is double[] plane && plane.Length>=6)
            {
                if(!Rules.InclinedEntrance(axis,normal,plane,out var entry)) continue;
                entries.Add(new DirectedHole{Entry=entry,Curved=true,Plane=normal});
            }
        }
        if(entries.Count==0) return null;
        // 一根贯穿孔壁的两个出口仍只计一次。入口方向无法唯一确定时不据此合注。
        var item=entries.OrderByDescending(e=>e.Shell!=null).First();
        var ambiguous=entries.Any(e=>!Rules.SameOpening(e.Entry,item.Entry));
        item.Intersection=outlets.Count>0;
        if(outlets.Count==1) item.Bore=outlets[0];
        var source=HoleSource(wall);
        item.Source=source?.Name??"";
        item.Independent=ambiguous || item.Source.Length==0 || Rules.IndependentHoleRequirement(item.Source);
        item.Pattern=wall.GetFeature() is IFeature feature && feature.GetTypeName2()=="CirPattern";
        if(source?.GetTypeName2()=="HoleWzd" && HoleDefinitions.Get(source) is IWizardHoleFeatureData2 wizard)
        {
            var kind=(swWzdHoleTypes_e)wizard.Type;
            if(kind is swWzdHoleTypes_e.swTapBlindCosmeticThread or swWzdHoleTypes_e.swTapThruCosmeticThread or
                swWzdHoleTypes_e.swTapThruThreadThru)
            {
                item.Thread=wizard.FastenerSize??"";
                item.Grade=wizard.ThreadClass??"";
                if(item.Thread.Length==0) return item;
                if(wizard.ThreadEndCondition==(int)swWzdHoleThreadEndCondition_e.swEndThreadTypeBLIND &&
                    wizard.ThreadDepth>0 && wizard.ThreadDepth<=wizard.TapDrillDepth)
                    item.End="深"+Millimetres(wizard.ThreadDepth);
                else if(wizard.ThreadEndCondition==(int)swWzdHoleThreadEndCondition_e.swEndThreadTypeTHROUGH_NEXT &&
                    item.Bore!=null && Rules.CrossStation(item.Entry,item.Bore,out _)) item.End=Rules.TapToIntersection;
            }
            else if(IsPlainHoleSource(source))
            {
                var simple=kind is swWzdHoleTypes_e.swSimple or swWzdHoleTypes_e.swSimpleDrilled;
                var blind=kind==swWzdHoleTypes_e.swHoleBlind ||
                    simple && wizard.EndCondition==(int)swEndConditions_e.swEndCondBlind;
                var through=kind==swWzdHoleTypes_e.swHoleThru ||
                    simple && wizard.EndCondition==(int)swEndConditions_e.swEndCondThroughAll;
                var diameter=simple?wizard.Diameter:blind?wizard.HoleDiameter:wizard.ThruHoleDiameter;
                if(!EquivalentValue(diameter,2*axis[6])) return item;
                if(blind && wizard.HoleDepth>0) item.End="深"+Millimetres(wizard.HoleDepth);
                else if(ambiguous && !item.Intersection && through) item.End=Rules.ThroughLabel;
            }
        }
        else if(!item.Curved && !item.Intersection && ends.Count==2 && PlainBoreSource(wall,source))
        {
            var far=ends.FirstOrDefault(e=>!Rules.SameOpening(e.Ring,item.Entry));
            if(far.Face!=null)
            {
                var end=ReadEnd(far.Face,axis,item.Direction);
                if(end is Rules.HoleEnd.Flat or Rules.HoleEnd.DrillPoint)
                    item.End="深"+Millimetres(AxisDistance(far.Ring,item.Entry));
                else if(end==Rules.HoleEnd.Through && ambiguous) item.End=Rules.ThroughLabel;
            }
        }
        return item;
    }

    private static Anchor? DirectedRim(ViewGeometry g,DirectedHole item,bool entrancePlane=false)
    {
        if(g.View.ModelToViewTransform?.ArrayData is not double[] matrix ||
            !Rules.FacesOpening(entrancePlane?item.Plane:item.Direction,matrix)) return null;
        var entry=item.Entry;
        foreach(var rim in g.Circles)
            if(Rules.SameOpening(entry,rim.Axis)) return rim;
        if(!item.Curved || Rules.ProjectPoint(entry,matrix) is not double[] center) return null;
        foreach(var edge in g.CurvedEdges.OfType<IEdge>())
        {
            var faces=AdjacentFaces(edge).ToArray();
            if(!faces.Any(f=>IsInternalCylinder(f,entry,2*entry[6]))) continue;
            if(item.Shell!=null)
            {
                if(edge.GetCurveParams2() is not double[] point ||
                    !faces.Any(f=>!f.FaceInSurfaceSense() && f.GetSurface() is ISurface s &&
                    s.IsCylinder() && s.CylinderParams is double[] c && SameAxis(c,item.Shell) &&
                    Rules.RadialOpening(c,entry,point,out var actual,out _) && Rules.SameOpening(entry,actual))) continue;
            }
            else if(!faces.Any(f=>f.GetSurface() is ISurface s && s.IsPlane() &&
                s.PlaneParams is double[] p && Math.Abs((entry[0]-p[3])*p[0]+(entry[1]-p[4])*p[1]+
                (entry[2]-p[5])*p[2])<=Rules.StationTolerance)) continue;
            return new Anchor(edge,center[0],center[1],2*entry[6],entry);
        }
        return null;
    }

    private static IEnumerable<DirectedHole[]> DirectedGroups(List<DirectedHole> holes)
    {
        var used=new HashSet<DirectedHole>();
        foreach(var seed in holes)
        {
            if(!used.Add(seed)) continue;
            if(seed.Shell==null || seed.Independent)
            {
                yield return new[]{seed};
                continue;
            }
            var row=holes.Where(h=>!used.Contains(h) && !h.Independent && seed.Segment==h.Segment &&
                seed.Source==h.Source && seed.Thread==h.Thread && seed.Grade==h.Grade && seed.End==h.End &&
                seed.Intersection==h.Intersection && Math.Abs(seed.Station-h.Station)<=Rules.StationTolerance &&
                Math.Abs(seed.Entry[6]-h.Entry[6])<=Rules.StationTolerance).ToArray();
            used.UnionWith(row);
            yield return new[]{seed}.Concat(row).OrderBy(h=>h.Pattern).ToArray();
        }
    }

    private static bool UniformPorts(DirectedHole[] row)=>row.Length>=2 && row.Any(h=>h.Pattern) &&
        row.Count(h=>!h.Pattern)==1 && Rules.UniformRadialRow(row[0].Shell,row.Select(h=>h.Entry).ToArray());

    private static IEnumerable<Opening> DirectedViews(ViewGeometry[] views,List<DirectedHole> holes)
    {
        foreach(var row in DirectedGroups(holes))
        {
            var uniform=UniformPorts(row);
            foreach(var h in row.Take(uniform?1:row.Length))
                if(h.Curved && !views.Any(g=>DirectedRim(g,h)!=null))
                    yield return new Opening{Normal=h.Direction,Circle=h.Entry,Port=h};
        }
    }

    private bool DirectedPosition(ViewGeometry g,Anchor rim,bool horizontal,IDisplayDimension[] dims,LinearSpan[] spans)
    {
        if(!(g.Scale>0) || LocationOrigin(g,horizontal,CornerDatum(g)) is not Anchor datum) return false;
        var at=Coordinate(rim,horizontal);
        var zero=Coordinate(datum,horizontal);
        if(Rules.DatumStation(at,zero,g.Scale) || PendingStations(g,new[]{rim},horizontal,datum,dims,spans).Length==0)
            return true;
        if(audit!=null || g.LinkedLocations || datum.Entity==null || Equals(datum.Entity,rim.Entity)) return false;
        return AddLinear(g,datum.Entity,rim.Entity,Math.Abs(at-zero)/g.Scale,horizontal,Offset,true,midpoint:(at+zero)/2,
            verify:d=>!d.GetOverride() && d.ShowDimensionValue && d.GetAnnotation() is IAnnotation note &&
                !note.IsDangling() && note.GetAttachedEntities3() is object[] refs &&
                refs.Contains(datum.Entity) && refs.Contains(rim.Entity) &&
                ReadLinearSpans(g.View,new[]{d}).Any(s=>s.Horizontal==horizontal &&
                Rules.MeasuredExtremes(s.Start,s.End,Math.Min(at,zero),Math.Max(at,zero),g.Scale)));
    }

    // 周向角只在轴端真形、倾角只在孔轴平行图面时判读。用孔壁和实际基准边核对角度的两条射线。
    private bool DirectedAngle(DirectedHole h,ViewGeometry[] views,Dictionary<ViewGeometry,IDisplayDimension[]> dims,bool requireAngle)
    {
        if(!requireAngle && h.Shell!=null && StandardDirection(h.Direction)!=0 && StandardDirection(h.Shell.Skip(3).Take(3).ToArray())!=0)
            return true; // 孔轴沿标准方向，由已核对的正投影确定方位
        (ViewGeometry View,object Side,object Datum,double Angle,double X,double Y)? option=null;
        foreach(var g in views)
        {
            if(g.View.ModelToViewTransform?.ArrayData is not double[] m ||
                !(Math.Abs(Rules.ProjectionCosine(h.Direction,m))<1e-7) ||
                h.Shell!=null && !Rules.TrueShape(Rules.ProjectionCosine(h.Shell.Skip(3).Take(3).ToArray(),m)) ||
                h.Plane!=null && !(Math.Abs(Rules.ProjectionCosine(h.Plane,m))<1e-7)) continue;
            var dx=h.Entry[3]*m[0]+h.Entry[4]*m[3]+h.Entry[5]*m[6];
            var dy=h.Entry[3]*m[1]+h.Entry[4]*m[4]+h.Entry[5]*m[7];
            var lines=g.Lines.Where(l=>l.Length>EntityTolerance).ToArray();
            var side=lines.FirstOrDefault(l=>Math.Abs((l.End[0]-l.Start[0])*dy-(l.End[1]-l.Start[1])*dx)<1e-6*l.Length &&
                (l.Entity is ISilhouetteEdge e && e.GetFace() is IFace2 f && IsInternalCylinder(f,h.Entry,2*h.Entry[6]) ||
                 l.Entity is IEdge && AdjacentFaces(l.Entity).Any(a=>IsInternalCylinder(a,h.Entry,2*h.Entry[6]))));
            if(side.Entity==null) continue;
            foreach(var basis in lines.Where(l=>l.Entity is IEdge).OrderByDescending(l=>l.Length))
            {
                var x=(basis.End[0]-basis.Start[0])/basis.Length;
                var y=(basis.End[1]-basis.Start[1])/basis.Length;
                if(h.Plane==null ? !(basis.Aligned(true)||basis.Aligned(false)) :
                    !AdjacentFaces(basis.Entity).Any(f=>f.Normal is double[] n &&
                    Rules.TrueShape(n.Zip(h.Plane,(a,b)=>a*b).Sum()))) continue;
                var angle=Math.Acos(Math.Min(1,Math.Abs(x*dx+y*dy)));
                if(angle<1e-6 || Equals(basis.Entity,side.Entity)) continue;
                bool Linked(IDisplayDimension d)=>(audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation a &&
                    !(audit?.Dangling(a)??a.IsDangling()) && !(audit?.Overridden(d)??d.GetOverride()) &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    (audit?.Attached(a)??a.GetAttachedEntities3() as object[]) is object[] refs &&
                    refs.Contains(side.Entity) && refs.Contains(basis.Entity);
                if(dims[g].Any(d=>(audit?.Kind(d)??g.SheetKind(d))==swDimensionType_e.swAngularDimension &&
                    Linked(d) && (audit==null?d.ShowDimensionValue:Qualified(g.View,d)) &&
                    Math.Abs(Math.Abs(audit?.Value(d)??ReadValue(d))-angle)<1e-6)) return true;
                // 仅对相接的真形孔壁和入口基准边尝试原生角度，防止把远处平行边当成设计基准。
                if(audit!=null || option.HasValue || !side.Touches(basis) || angle>=Math.PI/2-1e-6 ||
                    Rules.ProjectPoint(h.Entry,m) is not double[] pos) continue;
                var px=pos[0]+dx*Offset;
                var py=pos[1]+dy*Offset;
                if(CanPlace(px,py)) option=(g,side.Entity,basis.Entity,angle,px,py);
            }
        }
        if(!option.HasValue) return false;
        var pick=option.Value;
        return TryCreate(pick.View,pick.Side,pick.Datum,pick.Angle,swDimensionType_e.swAngularDimension,
            ()=>document.AddDimension2(pick.X,pick.Y,0) as IDisplayDimension,
            verify:d=>!d.GetOverride() && d.ShowDimensionValue && d.GetAnnotation() is IAnnotation note &&
            !note.IsDangling() && note.GetAttachedEntities3() is object[] refs && refs.Length==2 &&
            refs.Contains(pick.Side) && refs.Contains(pick.Datum));
    }

    private void ReviewDirectedHoles(ViewGeometry[] views,List<DirectedHole> holes,List<string> findings)
    {
        if(holes.Count==0 || views.Length==0) return;
        var parent=views[0].View;
        var model=parent.ReferencedDocument;
        var configuration=parent.ReferencedConfiguration;
        views=views.Where(g=>Equals(g.View.ReferencedDocument,model) &&
            g.View.ReferencedConfiguration==configuration).ToArray();
        if(views.Length==0) return;
        var dims=new Dictionary<ViewGeometry,IDisplayDimension[]>();
        var spans=new Dictionary<ViewGeometry,LinearSpan[]>();
        var number=0;
        foreach(var row in DirectedGroups(holes))
        {
            stop.ThrowIfCancellationRequested();
            var seed=row[0];
            var key=views[0].View.GetName2()+" · "+(row.Length>1?"H87":seed.Shell==null?"H86":"H84")+
                " "+seed.Source+" · "+(++number)+" · ";
            void Check(string label,bool ok)
            {
                audit?.Coverage.Set(key+label,ok?true:null);
                if(!ok) findings.Add(key+label+" 未核实，请按实际孔轴、入口和加工基准复核。");
            }
            try
            {
                foreach(var g in views)
                    if(!dims.ContainsKey(g)) dims[g]=AuditDimensions(g.View)??Dimensions(g.View).ToArray();
                var uniform=UniformPorts(row);
                var picks=(from h in row from g in views
                    let rim=DirectedRim(g,h) where rim.HasValue select (Hole:h,G:g,Rim:rim.Value)).ToArray();
                if(uniform && picks.GroupBy(p=>p.G).Any(g=>!CompatibleOpeningControls(g.Key,g.Select(p=>p.Rim).ToArray())))
                {
                    uniform=false;
                    findings.Add(key+"D245 公差要求不同或未核实，按各孔分别复核。");
                }
                Check("孔口真形及实体引用",uniform?picks.Length>0:row.All(h=>picks.Any(p=>p.Hole==h)));
                var groups=uniform?new[]{row}:row.Select(h=>new[]{h}).ToArray();
                foreach(var members in groups)
                {
                    var target=members[0];
                    var candidates=picks.Where(p=>members.Contains(p.Hole)).ToArray();
                    var label=members.Length>1?"整组":("孔 "+(Array.IndexOf(row,target)+1));
                    var spec=new Rules.NativeHole(members.Length,2*target.Entry[6],target.End,target.Thread,
                        uniform:uniform,grade:target.Grade);
                    bool Attached(IDisplayDimension d,Anchor rim)=>
                        (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation a &&
                        a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                        !(audit?.Dangling(a)??a.IsDangling()) &&
                        (audit?.Attached(a)??a.GetAttachedEntities3() as object[]) is object[] refs && refs.Contains(rim.Entity);
                    var calls=candidates.SelectMany(p=>dims[p.G].Where(d=>(audit?.Callout(d)??d.IsHoleCallout()) &&
                        Attached(d,p.Rim))).Distinct().ToArray();
                    var labels=calls.Where(d=>!(audit?.Overridden(d)??d.GetOverride()))
                        .Select(d=>audit==null?DisplayText(d):CheckedText(d)).ToList();
                    if(audit==null && calls.Length==0 && target.End.Length>0 && candidates.Length>0 &&
                        !candidates.Any(p=>dims[p.G].Any(d=>p.G.SheetKind(d)==swDimensionType_e.swDiameterDimension && Attached(d,p.Rim))))
                    {
                        var pick=candidates[0];
                        if(AddWizardCallout(pick.G,pick.Rim,0,out var text,out _,
                            (d,t)=>!d.GetOverride() && Attached(d,pick.Rim) && spec.CreationConflict(t)=="",
                            extraScope:uniform?(d,t)=>WithPitchScope(d,spec,t,radial:true):null))
                        {
                            labels.Add(text);
                            dims[pick.G]=Dimensions(pick.G.View).ToArray();
                        }
                    }
                    Check(label+" 数量、规格及有效深度或终止",labels.Count==1 && spec.CreationConflict(labels[0])=="");
                    if(row.Length>1) Check(label+" 均布说明",Rules.DistributionCount(labels)==(uniform?1:0));
                    bool Located(ViewGeometry g,Anchor rim,bool horizontal)
                    {
                        if(!spans.TryGetValue(g,out var s)) spans[g]=s=ReadLinearSpans(g.View,dims[g]);
                        return DirectedPosition(g,rim,horizontal,dims[g],s);
                    }
                    if(target.Shell!=null)
                    {
                        // 同排共用一次轴向定位，非均布仍须按孔核对角度。
                        if(target==seed) Check("轴向位置",picks.Any(p=>Rules.AxialProjection(target.Shell,
                            p.G.View.ModelToViewTransform?.ArrayData as double[],out var horizontal,out _) &&
                            Located(p.G,p.Rim,horizontal)));
                    }
                    else
                    {
                        var positions=target.Plane==null ? candidates :
                            (from g in views let rim=DirectedRim(g,target,entrancePlane:true)
                                where rim.HasValue select (Hole:target,G:g,Rim:rim.Value)).ToArray();
                        foreach(var horizontal in new[]{true,false})
                            Check(label+(horizontal?" 入口横向位置":" 入口纵向位置"),
                                positions.Any(p=>Located(p.G,p.Rim,horizontal)));
                    }
                    Check(label+(target.Shell==null?" 倾角":uniform?" 首孔方向":" 周向方向"),
                        candidates.Any(p=>p.Hole==target) && DirectedAngle(target,views,dims,row.Length>1 && !uniform));
                }
            }
            catch(COMException ex)
            {
                RecordNativeAnnotation("核对孔轴和入口",views[0].View,ex);
                Check("孔口及加工要求",false);
            }
        }
    }
}
