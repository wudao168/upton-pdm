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
    // 复开核对只保留数值证据，不跨文档复用 COM 边、面或视图对象。
    // 仅保留生成、保存、立即复开这一次的数值证据。后续独立检查重新从零件读取。
    private readonly Dictionary<string,double[]> openingDirections = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<IView> verifiedOpeningViews;
    internal HashSet<IView> VerifyOpeningViews(DrawingReadback saved, List<string> findings)
    {
        var verified = new HashSet<IView>();
        if (openingDirections.Count == 0) return verified;
        var views = saved.Views;
        foreach (var pair in openingDirections)
        {
            var view = views.FirstOrDefault(v => v.GetName2() == pair.Key);
            if (view == null || !Rules.FacesOpening(pair.Value,view.ModelToViewTransform?.ArrayData as double[]))
                findings.Add("CL12 · "+pair.Key+" 重开后未核实孔口投影方向，请核对辅助视图。");
            else
            {
                verified.Add(view);
            }
        }
        return verified;
    }

    internal void RegisterOpeningViews(HashSet<IView> verified) => verifiedOpeningViews = verified;

    private sealed class Opening
    {
        internal double[] Circle;
        internal double[] Normal;
        internal IFace2 Face;
        internal IEdge[] InclinedLoop;
        internal bool Slot;
        internal bool Tap;
        internal DirectedHole Port;
    }

    // 一个圆柱壁只要求一处真实孔口。盲孔底、沉孔肩和被其他视图覆盖的通孔均不另出视图。
    // 环形台阶是沉孔底面，不是另一个独立加工孔口。补视图与独立复查共用。
    private static bool ShoulderFace(IFace2 face,double[] rim) =>
        face.GetLoopCount()==2 && CircleEdges(face).Any(other =>
            other.Circle[6] > rim[6]+Rules.StationTolerance && SameAxis(other.Circle,rim) &&
            AdjacentFaces(other.Edge).Any(f=>IsInternalCylinder(f,other.Circle,other.Circle[6]*2)));

    private static IEnumerable<(IFace2 Wall,double[] Axis)> OpeningWalls(IView view)
    {
        foreach (var wall in SolidFaces(view))
            if (wall.FaceInSurfaceSense() && wall.GetSurface() is ISurface surface && surface.IsCylinder() &&
                surface.CylinderParams is double[] axis && axis.Length>=7) yield return (wall,axis);
    }

    private IEnumerable<Opening> MissingOpenings(ViewGeometry[] current,
        IEnumerable<(IFace2 Wall,double[] Axis)> openings=null,List<DirectedHole> directed=null,List<string> issues=null)
    {
        var seen = current.SelectMany(v => v.Circles).Select(c => c.Axis).ToArray();
        // 复用同一轮实体面扫描。槽两端的半圆和两条直边均可见时才视为已表达。
        var slots=current.SelectMany(SlotEdges).Select(ArcCircle).Where(c=>c!=null).ToArray();
        var knownWalls=new HashSet<IFace2>(current.SelectMany(v=>v.Profiles.Values)
            .Where(p=>p!=null && p.Wall!=null && seen.Any(s=>Rules.SameOpening(s,p.Rim.Axis))).Select(p=>p.Wall));
        var checkedFaces=new HashSet<IFace2>();
        var segments=new Dictionary<IFace2,int>();
        var slotEdges=new HashSet<IEdge>();
        foreach (var (wall,axis) in openings ?? OpeningWalls(current[0].View))
        {
            var known=knownWalls.Contains(wall);
            var inclined=StandardDirection(new[]{axis[3],axis[4],axis[5]})==0;
            if(known && (!inclined || directed==null)) continue;
            var curved=directed==null?null:new List<IEdge>();
            var rings=CircleEdges(wall,true,curved).Where(r=>SameAxis(axis,r.Circle)).ToArray();
            if(directed!=null && (inclined || curved.Count>0))
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    if(ReadDirectedHole(wall,axis,segments,curved,rings) is DirectedHole port)
                    {
                        directed.Add(port);
                        if(port.Curved) continue; // 同一孔壁另一端的圆边不再另建孔口
                    }
                }
                catch(COMException ex)
                {
                    RecordNativeAnnotation("读取孔轴和入口",current[0].View,ex);
                    issues?.Add(current[0].View.GetName2()+" · H84～H87 孔壁或入口读取不全，请核对孔位及加工要求。");
                }
            }
            if (known) continue;
            if (rings.Length==0)
            {
                if (wall.GetEdgeCount()==4)
                {
                    var slot=MissingEndSlot(wall,slots,checkedFaces,slotEdges);
                    if (slot!=null) yield return slot;
                }
                continue;
            }
            if (rings.Any(r => seen.Any(s => Rules.SameOpening(s,r.Circle)))) continue;
            // 同轴双耳可能属于两段独立圆柱。仅当另一外端已见、两耳中间通路完整时省掉重复投影。
            if (rings.Length==2 && current.Any(shape=>shape.Circles.Any(c=>
                SameAxis(axis,c.Axis) && Rules.SameBoreStation(c.Axis,rings[0].Circle,
                    Array.FindIndex(axis,3,3,Rules.TrueShape)-3) && CoversOppositeWall(shape,c,rings.Select(r=>r.Circle)))))
                continue;
            var owner=HoleSource(wall);
            var tap=owner!=null && HoleDefinitions.Get(owner) is IWizardHoleFeatureData2 spec &&
                (swWzdHoleTypes_e)spec.Type is swWzdHoleTypes_e.swTapBlindCosmeticThread or
                    swWzdHoleTypes_e.swTapThruCosmeticThread or swWzdHoleTypes_e.swTapThruThreadThru;
            var candidates = new List<Opening>();
            foreach (var ring in rings)
            {
                var face = AdjacentFaces(ring.Edge).FirstOrDefault(f => !ReferenceEquals(f,wall));
                if (face == null || face.Normal is not double[] normal || normal.Length != 3 ||
                    !Rules.TrueShape(normal[0]*axis[3] + normal[1]*axis[4] + normal[2]*axis[5]) ||
                    (!tap && face.GetLoopCount() < 2)) continue;
                if (rings.Any(other => !ReferenceEquals(other.Edge,ring.Edge) &&
                    (ring.Circle[0]-other.Circle[0])*normal[0]+(ring.Circle[1]-other.Circle[1])*normal[1]+
                    (ring.Circle[2]-other.Circle[2])*normal[2] <= Rules.StationTolerance)) continue;
                if (ShoulderFace(face,ring.Circle)) continue;
                candidates.Add(new Opening { Circle=ring.Circle, Normal=normal, Face=face, Tap=tap });
            }
            var preferred = candidates.OrderByDescending(c => c.Normal[0]*axis[3]+c.Normal[1]*axis[4]+c.Normal[2]*axis[5]).FirstOrDefault();
            if (preferred != null) yield return preferred;
        }
    }

    private static bool CoversOppositeWall(ViewGeometry shape,Anchor rim,IEnumerable<double[]> ends)
    {
        var profile=Profile(shape,rim);
        if (profile==null || profile.End!=Rules.HoleEnd.Through || profile.Reverse.HasValue ||
            !string.IsNullOrEmpty(profile.Scope)) return false;
        if (profile.Extent==Rules.WallExtent.Unverified) InspectWall(shape,profile,new Dictionary<IFace2,WallProbe>());
        return profile.Extent==Rules.WallExtent.Through && profile.OppositeRim!=null &&
            ends.Any(e=>Rules.SameOpening(e,profile.OppositeRim));
    }

    private static IEnumerable<IEdge> SlotEdges(ViewGeometry view) =>
        Slots(view).SelectMany(slot=>new[] { slot.First.Edge,slot.Second.Edge });

    private static double[] ArcCircle(IEdge edge) =>
        edge.GetCurve() is ICurve curve && curve.IsCircle() && curve.CircleParams is double[] data &&
        data.Length>=7 && edge.GetCurveParams3() is ICurveParamData range &&
        Rules.IsSemicircle(Math.Abs(range.UMaxValue-range.UMinValue)) ? data : null;

    private static Opening MissingEndSlot(IFace2 wall,double[][] seen,HashSet<IFace2> inspected,HashSet<IEdge> slotEdges)
    {
        var ends=(wall.GetEdges() as object[] ?? Array.Empty<object>()).OfType<IEdge>()
            .Select(edge=>(Edge:edge,Circle:ArcCircle(edge))).Where(item=>item.Circle!=null).ToArray();
        if (ends.Length!=2 || ends.Any(e=>seen.Any(s=>Rules.SameOpening(e.Circle,s)))) return null;
        foreach (var end in ends)
        foreach (var face in AdjacentFaces(end.Edge).Where(f=>!ReferenceEquals(f,wall) && IsPerpendicularPlane(f,end.Circle)))
        {
            if (face.Normal is not double[] normal || normal.Length<3 || face.GetLoopCount()<2) continue;
            var far=ends.First(e=>!ReferenceEquals(e.Edge,end.Edge)).Circle;
            if (Enumerable.Range(0,3).Sum(i=>(end.Circle[i]-far[i])*normal[i])<=Rules.StationTolerance) continue;
            if (inspected.Add(face))
            {
                foreach (var loop in (face.GetLoops() as object[] ?? Array.Empty<object>()).OfType<ILoop2>())
                {
                    if (loop.IsOuter() || loop.GetEdges() is not object[] edges || edges.Length!=4) continue;
                    var arcs=edges.OfType<IEdge>().Where(e=>ArcCircle(e)!=null).ToArray();
                    if (arcs.Length!=2 || edges.OfType<IEdge>().Count(e=>e.GetCurve() is ICurve c && c.IsLine())!=2) continue;
                    // 每个槽只保留一个圆端作为匹配键，投影后仍须通过 Slots 核实两端及直边。
                    slotEdges.Add(arcs[0]);
                }
            }
            if (slotEdges.Contains(end.Edge))
                return new Opening { Face=face,Normal=normal,Circle=end.Circle,Slot=true };
        }
        return null;
    }

    // F51 仅从现有斜边追溯有封闭加工内轮廓的真实平面。普通斜边、倒角和锥面不触发补图。
    private static IEnumerable<Opening> InclinedProfiles(ViewGeometry[] views)
    {
        var seen=new HashSet<IFace2>();
        var matrices=views.Select(g=>g.View.ModelToViewTransform?.ArrayData as double[]).ToArray();
        foreach(var edge in views.SelectMany(g=>g.Lines).Where(l=>l.Entity is IEdge &&
            !l.Aligned(true) && !l.Aligned(false)).Select(l=>l.Entity).Distinct())
        foreach(var face in AdjacentFaces(edge))
        {
            if(!seen.Add(face) || face.Normal is not double[] {Length:>=3} normal ||
                StandardDirection(normal)!=0 || face.GetSurface() is not ISurface surface || !surface.IsPlane() ||
                face.GetLoopCount()<2 || matrices.Any(m=>m!=null && Rules.FacesOpening(normal,m)) ||
                face.GetLoops() is not object[] loops) continue;
            foreach(var loop in loops.OfType<ILoop2>())
            {
                if(loop.IsOuter() || loop.GetEdges() is not object[] raw || raw.Length<3) continue;
                var edges=raw.OfType<IEdge>().Where(e=>e.GetCurve() is ICurve c && c.IsLine()).ToArray();
                if(edges.Length==raw.Length)
                    yield return new Opening { Face=face,Normal=normal,InclinedLoop=edges };
            }
        }
    }

    private void CheckEndOpenings(ViewGeometry[] current,List<(IFace2 Wall,double[] Axis)> openings,
        string sheet,List<string> findings)
    {
        try
        {
            CheckAxialRoles(current,sheet,findings);
            var matrices=current.Select(v=>v.View.ModelToViewTransform?.ArrayData as double[]).ToArray();
            bool ShownInSection(Opening opening)
            {
                for (var i=0;i<current.Length;i++)
                {
                    var parent=current[i];
                    if(!opening.Tap && CoveredBack(parent,opening)) return true;
                    if (ReverseFromFront(parent,opening,matrices[i]) is not Counterbore hole) continue;
                    var profiles=ReverseProfiles(parent).ToArray();
                    if (GroupSection(parent,profiles,hole,audit.SectionParents()[parent.View].ToArray())) return true;
                    var group=profiles.Where(h=>SameSectionSpec(h,hole,parent)).ToArray();
                    if (group.Length>0 && RecessDimensions(parent).Any(n=>
                        group.Any(h=>n.Refs.Contains(h.Bore.Entity)) &&
                        n.Text==Rules.NoteText(RecessText(hole,group.Length,true,group.Length>=3 &&
                            BoltPattern(parent,group.Select(h=>h.Bore).ToArray(),out _,out _))))) return true;
                }
                return false;
            }
            var ports=new List<DirectedHole>();
            if(InclinedProfiles(current).Any())
                findings.Add(sheet+" · F51 倾斜加工面内轮廓缺少可核实的法向真形，请核对辅助视图和槽位尺寸。");
            var pending=MissingOpenings(current,openings,ports,findings).Where(o=>o.Tap ||
                (StandardDirection(o.Normal)==0 || matrices.Any(m=>Rules.ProjectionCosine(o.Normal,m)<-0.9999)) &&
                !matrices.Any(m=>Rules.FacesOpening(o.Normal,m))).ToArray();
            ReviewDirectedHoles(current,ports,findings);
            if(ports.Any(p=>p.Curved && p.Intersection))
                ReviewCrossCuts(current,findings,SheetModelViews((IDrawingDoc)document).ToArray(),ports);
            if (pending.Length>0) audit.PendingSections.Add(list=>
            {
                var missing=pending.Count(o=>!ShownInSection(o));
                if (missing>0) list.Add(sheet+" · "+current[0].View.GetName2()+" · F26/HS12 有 "+missing+
                    " 处孔口或槽形未在正投影核实，请核对端视图或剖视表达。");
            });
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("端视图复核",current[0].View,error);
            findings.Add(sheet+" · HS12 端面特征未完整读取，请复核。");
        }
    }

    private static Counterbore? ReverseFromFront(ViewGeometry front,Opening opening,double[] matrix)
    {
        if (opening.Slot || Rules.ProjectionCosine(opening.Normal,matrix)>-.9999) return null;
        foreach (var pilot in front.Circles)
            if (pilot.Axis!=null && SameAxis(pilot.Axis,opening.Circle) && Profile(front,pilot)?.Reverse is Counterbore hole &&
                Rules.SectionFromPilot(hole.Mouth.Axis,opening.Circle,opening.Normal,matrix)) return hole;
        return null;
    }

    private ViewGeometry[] AddOpeningViews(ViewGeometry[] primary, ViewGeometry[] existing, List<string> findings,IView iso)
    {
        var result = new List<ViewGeometry>();
        var drawing = (IDrawingDoc)document;
        var first = primary[0].View;
        if (first.ReferencedDocument is not IModelDoc2 model || model is not IPartDoc) return result.ToArray();
        try
        {
            // 反面沉孔可从任一已有关联的正投影圆形孔口过轴剖切，主视优先，其次侧视和俯视。
            var parents=primary.Where(g=>g.Circles.Count>0).Select(g=>(Shape:g,
                Matrix:g.View.ModelToViewTransform?.ArrayData as double[])).ToArray();
            var mainMatrix=first.ModelToViewTransform?.ArrayData as double[];
            var available=primary.Concat(existing).ToArray();
            var regular=MissingOpenings(available,directed:directedHoles,issues:findings).ToArray();
            var targets = regular.Concat(DirectedViews(available,directedHoles)).Where(o =>
            {
                if(o.Tap || o.Port!=null) return true;
                if(CoveredBack(primary[0],o)) return false;
                foreach(var parent in parents)
                {
                    if (ReverseFromFront(parent.Shape,o,parent.Matrix) is not Counterbore hole) continue;
                    if(!parent.Shape.ReverseCuts.Any(other=>SameCounterbore(other,hole)))
                        parent.Shape.ReverseCuts.Add(hole);
                    return false;
                }
                return true;
            }).Concat(InclinedProfiles(available)).GroupBy(o =>
                (Math.Round(o.Normal[0],7),Math.Round(o.Normal[1],7),Math.Round(o.Normal[2],7)))
                .OrderByDescending(g=>g.Any(o=>o.Tap)).ThenBy(g=>Rules.DirectionPriority(mainMatrix,g.First().Normal))
                .ThenByDescending(g=>g.Count()).ToArray();
            if (targets.Length == 0) return result.ToArray();
            var configuration = first.ReferencedConfiguration;
            var fixedLayout=SheetModelViews(drawing).Select(v=>(View:v,Box:DrawingBounds.Read(v))).Where(p=>p.Box.Valid).ToList();
            var occupied=fixedLayout.Select(p=>p.Box).ToList();
            var isoIndex=iso!=null && !Dimensions(iso).Any() ? fixedLayout.FindIndex(p=>ReferenceEquals(p.View,iso)) : -1;
            var firstAngle=drawing.GetCurrentSheet() is ISheet sheet && sheet.GetProperties2() is double[] props &&
                props.Length>4 && props[4]!=0;
            var index = 0;
            foreach (var group in targets)
            {
                var openings = group.ToArray();
                var normal = openings[0].Normal;
                var standard = StandardDirection(normal);
                var label = Rules.OpeningViewPrefix + (++index);
                var kind=Rules.SelectCut(false,inclined:standard==0);
                var guide = kind==Rules.CutKind.Oblique ? OpeningGuide(primary,openings) : default;
                if(kind==Rules.CutKind.Oblique && guide.Parent==null)
                {
                    findings.Add("P06 斜孔未找到可用的投影基准，请核对过孔轴的斜剖或真形向视图。");
                    continue;
                }
                var origin=standard==0 ? primary.FirstOrDefault(v=>ReferenceEquals(v.View,guide.Parent)) :
                    primary.FirstOrDefault(v=>Rules.ProjectionRay(v.View.ModelToViewTransform?.ArrayData as double[],normal,firstAngle)!=0);
                if(origin==null) { findings.Add(label+" · "+Rules.IncompleteOpening); continue; }
                var matrix=origin.View.ModelToViewTransform?.ArrayData as double[];
                var ray=Rules.ProjectionRay(matrix,normal,firstAngle);
                var letter=standard==0 ? DrawingDerivedViews.NextLabel(drawing,SheetModelViews(drawing).ToArray()) : null;
            if(standard==0 && letter==null)
            {
                findings.Add(label+" · F43 无法确定可用的辅助视图编号，请核对本图各页索引。");
                continue;
            }
            ViewGeometry selected = null;
                for (var attempt=0; attempt < (standard == 0 ? 2 : 1); attempt++)
                {
                    var priorBox=isoIndex>=0 ? occupied[isoIndex] : default;
                    var priorLinked=isoIndex>=0 && DrawingSheetLayout.HasLinkedScale(iso);
                    var priorScale=isoIndex>=0 ? iso.ScaleDecimal : 0;
                    IView created = null;
                    try
                    {
                        document.ClearSelection2(true);
                        if (standard!=0)
                        {
                            if(ray==0 || origin.View.Position is not double[] p || p.Length<2) break;
                            var reach=(Math.Abs(ray)==1 ? origin.Bounds.Width:origin.Bounds.Height)/2+DrawingSheetLayout.MinimumViewGap;
                            var x=p[0]+(Math.Abs(ray)==1 ? Math.Sign(ray)*reach:0);
                            var y=p[1]+(Math.Abs(ray)==2 ? Math.Sign(ray)*reach:0);
                            created=DrawingSheetLayout.Project(document,drawing,origin.View,x,y);
                        }
                        else if (guide.Parent != null && guide.Parent.SelectEntity(guide.Edge,false))
                            created = DrawingSheetLayout.PlaceNativeView(document,()=>drawing.CreateAuxiliaryViewAt2(
                                page.X,page.Y,0,true,letter,true,attempt>0)) as IView;
                        if (created == null) break;
                        if (!string.Equals(created.ReferencedConfiguration,configuration,StringComparison.OrdinalIgnoreCase))
                            created.ReferencedConfiguration = configuration;
                        DrawingEngine.ShowTangentEdges(created);
                        if (standard==0 && created.GetProjectionArrow() is IProjectionArrow arrow &&
                            !string.Equals(arrow.GetLabel(),letter,StringComparison.OrdinalIgnoreCase)) continue;
                        if (!DrawingDerivedViews.SameSource(created,origin.View) ||
                            !Rules.FacesOpening(normal,created.ModelToViewTransform?.ArrayData as double[])) continue;
                        if (standard != 0 && !created.SetName2(label)) break;
                        // 始终保留原生斜向展开和箭头。摆正孔排不能以丢失投影关系为代价。
                        if(!ReferenceEquals(created.GetBaseView(),origin.View) || !DrawingSheetLayout.ParentAligned(created)) continue;
                        if (!PlaceOpening(created,occupied,origin.Bounds,primary[0].Scale,ray,iso,isoIndex,out var omitIso)) break;
                        if (standard!=0 && !Rules.ProjectionMatches(matrix,created.ModelToViewTransform?.ArrayData as double[],firstAngle)) break;
                        document.ClearSelection2(true);
                        try
                        {
                            var mask=Rules.OpeningDimensionMask((int)swInsertAnnotation_e.swInsertDimensionsMarkedForDrawing,
                                (int)swInsertAnnotation_e.swInsertTolerancedDims,
                                document.Extension.SelectByID2(created.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0));
                            if(mask!=0) DrawingSheetLayout.PlaceNativeAnnotation(document,
                                ()=>drawing.InsertModelAnnotations3(0,mask,false,true,false,false));
                            else findings.Add(label+" · 未能选定孔口视图，请核对原生公差。");
                        }
                        catch(COMException error)
                        {
                            RecordNativeAnnotation("孔口视图公差",created,error);
                            findings.Add(label+" · 未能读取孔口视图的原生公差，请复核。");
                        }
                        finally { document.ClearSelection2(true); }
                        FilterImportedSketches(new[]{created},findings);
                        var geometry = ReadGeometry(created,true);
                        // 模型域和视图域的边对象不能互换。只带入孔口数值，成图后从当前可见边取两邻面。
                        var actual = geometry.Circles.Where(c => openings.Any(o => o.InclinedLoop==null && Rules.SameOpening(o.Circle,c.Axis))).ToArray();
                        var slotRims=openings.Any(o=>o.Slot) ? SlotEdges(geometry).Select(ArcCircle).ToArray() : Array.Empty<double[]>();
                        var visibleEdges=openings.Any(o=>o.InclinedLoop!=null)
                            ? new HashSet<object>(geometry.Lines.Select(line=>line.Entity)) : null;
                        var shown=openings.Count(o=>o.InclinedLoop!=null ?
                            o.InclinedLoop.All(edge=>visibleEdges.Contains(edge)) :
                            o.Port!=null ? DirectedRim(geometry,o.Port)!=null : o.Slot ? slotRims.Any(c=>Rules.SameOpening(c,o.Circle)) :
                            actual.Any(a=>Rules.SameOpening(a.Axis,o.Circle)));
                        if (shown==0) break;
                        // 关联实际孔口，不能把同一补视图中顺带可见的背面孔再标一遍。
                        var axis = FindMainCircle(geometry);
                        if (axis.HasValue && ExteriorCylinderRim(axis.Value) && CircleFillsBody(geometry,axis.Value))
                            geometry.OpeningAxis = axis;
                        var selectedEntities = new HashSet<object>(actual.Select(a=>a.Entity));
                        // 锁定同一孔口相连的底孔，否则辅助端视图过滤后会丢失真实台肩。
                        foreach (var hole in VerifiedCounterbores(geometry).Where(h=>selectedEntities.Contains(h.Mouth.Entity)))
                            selectedEntities.Add(hole.Bore.Entity);
                        RetainShoulderOpenings(geometry,selectedEntities,primary,existing);
                        // H07～H13 目标孔只决定朝向。保留该面其余真实孔口，包括小孔和螺纹底孔。
                        var projection=created.ModelToViewTransform?.ArrayData as double[];
                        var previousRims=primary.Concat(existing).SelectMany(g=>g.Circles).Select(c=>c.Axis).ToArray();
                        foreach(var rim in geometry.Circles.Where(c=>!selectedEntities.Contains(c.Entity)))
                        {
                            var opening=geometry.OpeningFor(rim);
                            if(opening.Wall!=null && opening.Face?.Normal is double[] n && Rules.FacesOpening(n,projection) &&
                                !previousRims.Any(axis=>Rules.SameOpening(axis,rim.Axis)) &&
                                // 同心孔的必要底孔已由上面的台肩、沉孔关联保留。补收仅针对独立孔位，
                                // 避免在沉孔正面再次标出背面已表达的同轴小圆。
                                !actual.Any(c=>SameCenter(c,rim) && SameAxis(c.Axis,rim.Axis)) &&
                                !CoversOppositeWall(geometry,rim,previousRims))
                                selectedEntities.Add(rim.Entity);
                        }
                        geometry.Circles.RemoveAll(c => !selectedEntities.Contains(c.Entity));
                        geometry.Counterbores=geometry.Counterbores.Where(h=>selectedEntities.Contains(h.Mouth.Entity)).ToArray();
                        if(omitIso)
                        {
                            // 当前新草稿中，这一视图由本次生成且已核实无标注；不删除依赖对象。
                            if(isoIndex<0 || !DrawingSheetLayout.RemoveReference(document,iso)) break;
                            occupied.RemoveAt(isoIndex);
                            isoIndex=-1;
                            PluginDiagnosticLog.Record("工程图布局","同倍率孔口视图优先，已省略本次新增的轴测图。");
                        }
                        occupied.Add(geometry.Bounds);
                        openingDirections[created.GetName2()] = normal;
                        selected = geometry;
                        result.Add(geometry);
                        PluginDiagnosticLog.Record("工程图孔口补投影",created.GetName2()+" · 目标 "+openings.Length+" · 核实 "+shown);
                        if (shown < openings.Length) findings.Add(label+" · 部分孔口或加工轮廓仍受遮挡，请核对定位及加工标注。");
                        break;
                    }
                    finally
                    {
                        document.ClearSelection2(true);
                        if (selected==null && isoIndex>=0)
                        {
                            var old=priorBox;
                            if (priorLinked) DrawingSheetLayout.LinkScale(iso);
                            else { iso.UseSheetScale=0; iso.ScaleDecimal=priorScale; }
                            DrawingSheetLayout.MoveCenter(iso,DrawingBounds.Read(iso),old.X,old.Y);
                            occupied[isoIndex]=DrawingBounds.Read(iso);
                        }
                        if (created != null && selected == null)
                        {
                            if (!document.Extension.SelectByID2(created.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0) ||
                                !document.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed))
                                throw new DrawingToolException("无法安全撤除未核实的补投影视图，草稿未保存。");
                        }
                    }
                }
                if (selected == null)
                    findings.Add(openings.Any(o=>o.InclinedLoop!=null)
                        ? "F51 未能核实倾斜加工面的完整真形，已保留原投影，请核对斜槽和加工尺寸。"
                        : "CL12 · "+openings.Length+" 个孔口 · "+Rules.IncompleteOpening);
            }
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("孔口补投影",first,error);
            findings.Add("CL12 · 孔口补投影未完成，请核对未标注的加工面。");
        }
        finally { document.ClearSelection2(true); }
        return result.ToArray();
    }

    // 标准视图顺序与界面语言无关。用户可重定义方向，创建后仍要核对实际变换和孔口。
    internal static int StandardDirection(double[] n) =>
        Rules.TrueShape(n[2]) ? (n[2]>0 ? 1 : 2) :
        Rules.TrueShape(n[0]) ? (n[0]>0 ? 4 : 3) :
        Rules.TrueShape(n[1]) ? (n[1]>0 ? 5 : 6) : 0;

    private static (IView Parent,object Edge) OpeningGuide(ViewGeometry[] primary,Opening[] openings)
    {
        var normal = openings[0].Normal;
        var faces = new HashSet<IFace2>(openings.Select(o => o.Face));
        foreach (var view in primary)
        {
            var matrix = view.View.ModelToViewTransform?.ArrayData as double[];
            if (matrix == null || Math.Abs(Rules.ProjectionCosine(normal,matrix)) > 1e-7) continue;
            var nx = normal[0]*matrix[0]+normal[1]*matrix[3]+normal[2]*matrix[6];
            var ny = normal[0]*matrix[1]+normal[1]*matrix[4]+normal[2]*matrix[7];
            var candidates = view.Lines.Where(l => l.Length > EntityTolerance &&
                Math.Abs((l.End[0]-l.Start[0])*nx+(l.End[1]-l.Start[1])*ny) < l.Length*1e-7)
                .OrderByDescending(l => l.Length).ToArray();
            foreach (var edge in candidates)
                if (AdjacentFaces(edge.Entity).Any(faces.Contains)) return (view.View,edge.Entity);
            if (!openings.Any(o=>o.InclinedLoop!=null) && candidates.Length>0)
                return (view.View,candidates[0].Entity);
        }
        return default;
    }

    private static IEnumerable<Anchor[]> BoltRows(ViewGeometry geometry,Anchor origin,Anchor[] rims) =>
        rims.GroupBy(h=>Math.Round(Math.Sqrt(Math.Pow(h.X-origin.X,2)+Math.Pow(h.Y-origin.Y,2))/
            (geometry.Scale*Rules.StationTolerance))).OrderBy(g=>g.Key).Select(g=>g.ToArray());

    // 以相对孔心为尺寸界线，两端均关联原模型。禁止把节圆值写成替代读数。
    private sealed class PitchPick
    {
        internal ISketchSegment Segment;
    }

    // 仅接受孔特征自身草图中的真实构造圆，不画固定节圆或覆盖尺寸值。
    private bool TryPitchCircle(ViewGeometry g,Anchor[] row,double size,double x,double y,List<IDisplayDimension> placed)
    {
        try
        {
            var owner=g.Owner(g.OpeningFor(row[0]).Wall);
            if(owner==null || row.Any(h=>!ReferenceEquals(owner,g.Owner(g.OpeningFor(h).Wall)))) return false;
            for(var f=owner.GetFirstSubFeature() as IFeature; f!=null; f=f.GetNextSubFeature() as IFeature)
            {
                if(f.GetSpecificFeature2() is not ISketch sketch || sketch.GetSketchSegments() is not object[] all) continue;
                foreach(var item in all)
                {
                    if(item is not ISketchSegment segment || !PitchReference(item,row,size)) continue;
                    if(TryCreate(g,new PitchPick{Segment=segment},null,size,swDimensionType_e.swDiameterDimension,
                        ()=>document.AddDiameterDimension2(x,y,0) as IDisplayDimension,accepted:placed.Add,
                        verify:d=>!d.DisplayAsLinear && !d.GetOverride() && d.ShowDimensionValue &&
                            d.GetAnnotation() is IAnnotation a && a.GetAttachedEntities3() is object[] refs &&
                            refs.Length==1 && PitchReference(refs[0],row,size) &&
                            string.IsNullOrWhiteSpace(d.GetText(TextSuffix)))) return true;
                }
            }
        }
        catch(COMException error) { RecordNativeAnnotation("节圆关联",g.View,error); }
        return false;
    }

    private bool PitchReference(object item,Anchor[] row,double size)
    {
        if(item is not ISketchSegment s || !s.ConstructionGeometry || item is not ISketchArc arc ||
            !Convert.ToBoolean(arc.IsCircle()) || SketchCircleReference(item) is not double[] center ||
            !Rules.ReliablePitch(true,2*center[6],size,false)) return false;
        return row.All(h=>{
            var p=h.Axis;
            if(p==null || p.Length<7 || Math.Abs(p[3]*center[3]+p[4]*center[4]+p[5]*center[5])<.999999) return false;
            var x=p[0]-center[0];var y=p[1]-center[1];var z=p[2]-center[2];
            var axial=x*center[3]+y*center[4]+z*center[5];
            return Rules.ReliablePitch(true,2*Math.Sqrt(Math.Max(0,x*x+y*y+z*z-axial*axial)),size,false);
        });
    }

    private bool PlaceRingDiameters(ViewGeometry view,Anchor origin,Anchor[] rims,bool uniform=false)
    {
        var rows=BoltRows(view,origin,rims).ToArray();
        var placed=new List<IDisplayDimension>();
        for (var i=0;i<rows.Length;i++)
        {
            var row=rows[i];
            if (!BoltPattern(view,row,out var diameter,out _)) break;
            var first=row.OrderByDescending(r=>r.Y).ThenByDescending(r=>r.X).First();
            var scale=view.Scale;
            var ax=(first.X-origin.X)/scale;
            var ay=(first.Y-origin.Y)/scale;
            var reach=Math.Max(view.Bounds.Width,view.Bounds.Height)/2+(i+1)*Offset;
            var nx=ay*2/diameter;
            var ny=-ax*2/diameter;
            var textHeight=ReadPitchTextHeight();
            var safe=Rules.PitchCornerReach(reach,nx,ny,
                nx>0?view.Bounds.Right-origin.X:origin.X-view.Bounds.Left,
                ny>0?view.Bounds.Top-origin.Y:origin.Y-view.Bounds.Bottom,diameter,uniform,pitch,textHeight);
            var x=origin.X+reach*nx;
            var y=origin.Y+reach*ny;
            if(safe>reach)
            {
                var tx=origin.X+safe*nx;
                var ty=origin.Y+safe*ny;
                var half=Rules.PitchReadingHalfWidth(diameter,uniform,textHeight);
                var margin=textHeight+Rules.LeaderTextClearance+Rules.TextClearance;
                var dx=Math.Abs(ny)*half+margin;
                var dy=Math.Abs(nx)*half+margin;
                var box=new DrawingBounds(tx-dx,ty-dy,tx+dx,ty+dy);
                if(page.Contains(box,0) && (!title.Valid || !title.Intersects(box,0)))
                {
                    x=tx;
                    y=ty;
                    PluginDiagnosticLog.Record("斜向节圆预留",view.View.GetName2()+" · 法向增加 "+(safe-reach)*1000);
                }
            }
            if (!CanPlace(x,y)) {x=2*origin.X-x;y=2*origin.Y-y;}
            if(!CanPlace(x,y)) break;
            if(NativeRing(view,row,diameter,0,false,placed.Add) || TryPitchCircle(view,row,diameter,x,y,placed)) continue;
            break; // 仅关联直径可抵扣定位，失败后由常规定位流程逐孔补齐。
        }
        if (rows.Length>0 && placed.Count==rows.Length) return true;
        foreach (var d in placed) HideDimension(d);
        PluginDiagnosticLog.Record("工程图节圆定位",view.View.GetName2()+" · 已关联直径 "+placed.Count+" / "+rows.Length);
        return false;
    }

    private bool PlaceOpening(IView view,List<DrawingBounds> occupied,DrawingBounds parent,double baseScale,
        int ray,IView iso,int isoIndex,out bool omitIso)
    {
        omitIso=false;
        var padding = Rules.OpeningClearance;
        var area = new DrawingBounds((page.Right+.009)*.095,page.Bottom+padding,page.Right-padding,(page.Top+.012)*.87);
        var obstacles = occupied.Concat(title.Valid ? new[] { title } : Array.Empty<DrawingBounds>()).ToArray();
        DrawingSheetLayout.LinkScale(view);
        var box = DrawingBounds.Read(view);
        if(!box.Valid || !Rules.ScaleLinked(DrawingSheetLayout.HasLinkedScale(view),view.ScaleDecimal,baseScale)) return false;
        DrawingBounds Fit(double w,double h,DrawingBounds[] obstacles, IReadOnlyList<DrawingBounds> anchors,int direction)
        {
            var xs = obstacles.SelectMany(o => new[] {o.Right+padding,o.Left-padding-w}).Concat(new[] {area.Left+padding,area.Right-padding-w});
            xs = xs.Concat(xs.Select(x => x+padding)).Concat(xs.Select(x => x-padding)).Distinct().ToArray();
            var ys = obstacles.SelectMany(o => new[] {o.Top+padding,o.Bottom-padding-h}).Concat(new[] {area.Bottom+padding,area.Top-padding-h});
            ys = ys.Concat(ys.Select(y => y+padding)).Concat(ys.Select(y => y-padding)).Distinct().ToArray();
            xs = xs.Concat(anchors.Select(o=>o.X-w/2)).Distinct().ToArray();
            ys = ys.Concat(anchors.Select(o=>o.Y-h/2)).Distinct().ToArray();
            return (from x in xs from y in ys
                let bounds = new DrawingBounds(x,y,x+w,y+h)
                where area.Contains(bounds,0) && !obstacles.Any(o => o.Intersects(bounds.Inset(-padding),Rules.StationTolerance))
                let gap = obstacles.Min(o => Math.Max(o.HorizontalClearance(bounds),o.VerticalClearance(bounds)))
                let dx = anchors.Min(o=>Math.Abs(bounds.X-o.X))
                let dy = anchors.Min(o=>Math.Abs(bounds.Y-o.Y))
                where direction==0 || Rules.OnProjectionRay(direction,bounds.X-parent.X,bounds.Y-parent.Y)
                orderby Rules.ProjectionAlignments(dx,dy) descending,
                    Rules.AlignmentDistance(bounds.X-parent.X,bounds.Y-parent.Y,false)>Rules.AlignmentTolerance,
                    gap+Rules.StationTolerance < padding*2,
                    Rules.AlignmentDistance(bounds.X-parent.X,bounds.Y-parent.Y,false),
                    anchors.Min(o=>Rules.AlignmentDistance(bounds.X-o.X,bounds.Y-o.Y,false)),
                    gap descending,
                    Math.Min(x-area.Left,area.Right-x-w)+Math.Min(y-area.Bottom,area.Top-y-h) descending
                select bounds).FirstOrDefault();
        }
        var place=Fit(box.Width,box.Height,obstacles,occupied,ray);
        if (!place.Valid && isoIndex>=0)
        {
            // 仅在原布局放不下当前档时试排。先在内存中换位、降档，再一次写入并回读实际轮廓。
            var fixedViews=occupied.Where((_,i)=>i!=isoIndex).ToList();
            var reserved=obstacles.Where((_,i)=>i!=isoIndex).ToArray();
            var proposed=Fit(box.Width,box.Height,reserved,fixedViews,ray);
            if(!proposed.Valid) return false;
            fixedViews.Add(proposed);
            var busy=reserved.Concat(new[]{proposed}).ToArray();
            var isoBox=occupied[isoIndex];
            var isoScale=iso.ScaleDecimal;
            if(!(isoScale>0)) return false;
            foreach(var ratio in Rules.LayoutScales(isoScale,baseScale,true))
            {
                var iw=(isoBox.Width-2*viewBorder)*ratio/isoScale+2*viewBorder;
                var ih=(isoBox.Height-2*viewBorder)*ratio/isoScale+2*viewBorder;
                var slot=Fit(iw,ih,busy,fixedViews,0);
                if(!slot.Valid) continue;
                if(Math.Abs(ratio-isoScale)>1e-9) { iso.UseSheetScale=0; iso.ScaleDecimal=ratio; }
                DrawingSheetLayout.MoveCenter(iso,DrawingBounds.Read(iso),slot.X,slot.Y);
                var moved=DrawingBounds.Read(iso);
                if(!moved.Valid || !area.Contains(moved,EntityTolerance) || busy.Any(o=>o.Intersects(moved,0))) return false;
                occupied[isoIndex]=obstacles[isoIndex]=moved;
                place=proposed;
                break;
            }
            if(Rules.OmitIsometric(isoIndex>=0,false,place.Valid,baseScale,baseScale))
            {
                omitIso=true;
                obstacles=reserved;
                place=proposed;
            }
        }
        if (!place.Valid) return false;
        DrawingSheetLayout.MoveCenter(view,box,place.X,place.Y);
        var actual = DrawingBounds.Read(view);
        return actual.Valid && area.Contains(actual,EntityTolerance) && !obstacles.Any(o => o.Intersects(actual,0)) &&
            (ray==0 || Rules.OnProjectionRay(ray,actual.X-parent.X,actual.Y-parent.Y));
    }
}
