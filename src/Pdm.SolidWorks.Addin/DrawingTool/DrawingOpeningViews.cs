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
    private readonly HashSet<string> allIndexed = new();
    private readonly Dictionary<string,List<(string Text,double[] Rim,double[] Direction,int Count)>> ringProof = new();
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
                if (ringProof.TryGetValue(pair.Key,out var groups) && view.ModelToViewTransform?.ArrayData is double[] direction)
                {
                    var notes = saved.Notes(view);
                    foreach (var group in groups)
                    {
                        if (!direction.Take(9).Zip(group.Direction,(x,y)=>Math.Abs(x-y)).All(d=>d<1e-7)) continue;
                        if (!notes.Any(note => Rules.NoteText(note.GetText())==Rules.NoteText(group.Text) &&
                            note.GetAnnotation() is IAnnotation a && !saved.Dangling(a) && a.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                            (a.GetAttachedEntities3() as object[] ?? Array.Empty<object>()).OfType<IEdge>().Any(edge=>
                                edge.GetCurve() is ICurve c && c.IsCircle() && Rules.SameOpening(c.CircleParams as double[],group.Rim)))) continue;
                        saved.VerifiedPatterns[view] = saved.VerifiedPatterns.TryGetValue(view,out var n) ? n+group.Count : group.Count;
                    }
                    if (!saved.VerifiedPatterns.TryGetValue(view,out var count) || count != groups.Sum(g=>g.Count))
                        findings.Add(pair.Key+" · CL02 节圆位置、分度或孔边关联需要核对。");
                    else if (allIndexed.Contains(pair.Key)) saved.AllIndexed.Add(view);
                }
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
        internal bool Slot;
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
        IEnumerable<(IFace2 Wall,double[] Axis)> openings=null)
    {
        var seen = current.SelectMany(v => v.Circles).Select(c => c.Axis).ToArray();
        // 复用同一轮实体面扫描。槽两端的半圆和两条直边均可见时才视为已表达。
        var slots=current.SelectMany(SlotEdges).Select(ArcCircle).Where(c=>c!=null).ToArray();
        var knownWalls=new HashSet<IFace2>(current.SelectMany(v=>v.Profiles.Values)
            .Where(p=>p!=null && p.Wall!=null && seen.Any(s=>Rules.SameOpening(s,p.Rim.Axis))).Select(p=>p.Wall));
        var checkedFaces=new HashSet<IFace2>();
        var slotEdges=new HashSet<IEdge>();
        foreach (var (wall,axis) in openings ?? OpeningWalls(current[0].View))
        {
            if (knownWalls.Contains(wall)) continue;
            var rings = CircleEdges(wall).Where(r => SameAxis(axis,r.Circle)).ToArray();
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
            var candidates = new List<Opening>();
            foreach (var ring in rings)
            {
                var face = AdjacentFaces(ring.Edge).FirstOrDefault(f => !ReferenceEquals(f,wall));
                if (face == null || face.Normal is not double[] normal || normal.Length != 3 ||
                    !Rules.TrueShape(normal[0]*axis[3] + normal[1]*axis[4] + normal[2]*axis[5]) ||
                    face.GetLoopCount() < 2) continue;
                if (rings.Any(other => !ReferenceEquals(other.Edge,ring.Edge) &&
                    (ring.Circle[0]-other.Circle[0])*normal[0]+(ring.Circle[1]-other.Circle[1])*normal[1]+
                    (ring.Circle[2]-other.Circle[2])*normal[2] <= Rules.StationTolerance)) continue;
                if (ShoulderFace(face,ring.Circle)) continue;
                candidates.Add(new Opening { Circle=ring.Circle, Normal=normal, Face=face });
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
                    if(CoveredBack(parent,opening)) return true;
                    if (ReverseFromFront(parent,opening,matrices[i]) is not Counterbore hole) continue;
                    var profiles=ReverseProfiles(parent).ToArray();
                    if (GroupSection(parent,profiles,hole,audit.SectionParents()[parent.View].ToArray())) return true;
                    var group=profiles.Where(h=>SameSectionSpec(h,hole,parent.Scale)).ToArray();
                    if (group.Length>0 && RecessDimensions(parent).Any(n=>
                        group.Any(h=>n.Refs.Contains(h.Bore.Entity)) &&
                        n.Text==Rules.NoteText(RecessText(hole,group.Length,true,group.Length>=3 &&
                            BoltPattern(parent,group.Select(h=>h.Bore).ToArray(),out _,out _))))) return true;
                }
                return false;
            }
            var pending=MissingOpenings(current,openings).Where(o=>matrices.Any(m=>Rules.ProjectionCosine(o.Normal,m)<-0.9999) &&
                !matrices.Any(m=>Rules.FacesOpening(o.Normal,m))).ToArray();
            if (pending.Length>0) audit.PendingSections.Add(list=>
            {
                var missing=pending.Count(o=>!ShownInSection(o));
                if (missing>0) list.Add(sheet+" · "+current[0].View.GetName2()+" · HS12 另一端有 "+missing+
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

    private ViewGeometry[] AddOpeningViews(ViewGeometry[] primary, ViewGeometry[] existing, bool fitScale, List<string> findings,IView iso)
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
            var targets = MissingOpenings(primary.Concat(existing).ToArray()).Where(o =>
            {
                if(CoveredBack(primary[0],o)) return false;
                foreach(var parent in parents)
                {
                    if (ReverseFromFront(parent.Shape,o,parent.Matrix) is not Counterbore hole) continue;
                    parent.Shape.ReverseCuts.Add(hole);
                    return false;
                }
                return true;
            }).GroupBy(o =>
                (Math.Round(o.Normal[0],7),Math.Round(o.Normal[1],7),Math.Round(o.Normal[2],7)))
                .OrderByDescending(g => g.Count()).ToArray();
            if (targets.Length == 0) return result.ToArray();
            var orientations = model.GetModelViewNames() as string[] ?? Array.Empty<string>();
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
                var guide = standard == 0 ? OpeningGuide(primary,openings) : default;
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
                        if (standard != 0 && standard < orientations.Length)
                            created = drawing.CreateDrawViewFromModelView3(model.GetPathName(),orientations[standard],page.X,page.Y,0) as IView;
                        else if (guide.Parent != null && guide.Parent.SelectEntity(guide.Edge,false))
                            created = drawing.CreateAuxiliaryViewAt2(page.X,page.Y,0,true,((char)('A'+index-1)).ToString(),true,attempt>0) as IView;
                        if (created == null) break;
                        if (!string.Equals(created.ReferencedConfiguration,configuration,StringComparison.OrdinalIgnoreCase))
                            created.ReferencedConfiguration = configuration;
                        if (!Rules.FacesOpening(normal,created.ModelToViewTransform?.ArrayData as double[])) continue;
                        if (standard != 0 && !created.SetName2(label)) break;
                        if (standard == 0) AlignAuxiliaryRow(created,openings);
                        var origin = primary.FirstOrDefault(v => ReferenceEquals(v.View,guide.Parent)) ??
                            primary.FirstOrDefault(v => Math.Abs(Rules.ProjectionCosine(normal,
                                v.View.ModelToViewTransform?.ArrayData as double[]))<1e-7) ?? primary[0];
                        var matrix=origin.View.ModelToViewTransform?.ArrayData as double[];
                        var dx=0d;
                        var dy=0d;
                        if (standard!=0 && matrix?.Length>=9)
                        {
                            dx=normal[0]*matrix[0]+normal[1]*matrix[3]+normal[2]*matrix[6];
                            dy=normal[0]*matrix[1]+normal[1]*matrix[4]+normal[2]*matrix[7];
                        }
                        if (!PlaceOpening(created,occupied,origin.Bounds,primary[0].Scale,fitScale,dx,dy,firstAngle,iso,isoIndex,out var omitIso)) break;
                        var geometry = ReadGeometry(created,true);
                        // 模型域和视图域的边对象不能互换。只带入孔口数值，成图后从当前可见边取两邻面。
                        var actual = geometry.Circles.Where(c => openings.Any(o => Rules.SameOpening(o.Circle,c.Axis))).ToArray();
                        var slotRims=openings.Any(o=>o.Slot) ? SlotEdges(geometry).Select(ArcCircle).ToArray() : Array.Empty<double[]>();
                        var shown=openings.Count(o=>o.Slot ? slotRims.Any(c=>Rules.SameOpening(c,o.Circle)) :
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
                        if (shown < openings.Length) findings.Add(label+" · 部分孔口仍受遮挡，请核对孔位和加工标注。");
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
                    findings.Add("CL12 · "+openings.Length+" 个孔口未找到可核实的投影或可用留白，请补充辅助视图或局部剖视。");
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
            if (candidates.Length > 0) return (view.View,candidates[0].Entity);
        }
        return default;
    }

    // 仅旋转刚创建的辅助投影。行内所有孔心必须共线、等距，并在旋转后保留孔口朝向。
    private static void AlignAuxiliaryRow(IView view, Opening[] openings)
    {
        if (openings.Length < Rules.MinimumChainHoleCount || view.ModelToViewTransform?.ArrayData is not double[] matrix ||
            matrix.Length < 13 || !(matrix[12] > 0)) return;
        var points = openings.Select(o => Rules.ProjectPoint(o.Circle,matrix)).ToArray();
        if (points.Any(p => p == null)) return;
        var horizontal = points.Max(p=>p[0])-points.Min(p=>p[0]) >= points.Max(p=>p[1])-points.Min(p=>p[1]);
        var row = points.OrderBy(p=>p[horizontal?0:1]).Select(p => (X:p[0]/matrix[12],Y:p[1]/matrix[12])).ToArray();
        if (!Rules.RowPitch(row,out _)) return;
        var last = row[row.Length-1];
        var offset = (horizontal ? 0 : Math.PI/2) - Math.Atan2(last.Y-row[0].Y,last.X-row[0].X);
        if (Math.Abs(offset) <= 1e-7) return;
        var prior = view.Angle;
        view.Angle = prior+offset;
        if (!Rules.FacesOpening(openings[0].Normal,view.ModelToViewTransform?.ArrayData as double[])) view.Angle = prior;
    }

    private Anchor[] LocateRings(ViewGeometry view,Anchor[] holes)
    {
        if (holes.Length < 3 || !view.OpeningAxis.HasValue ||
            document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) != (int)swLengthUnit_e.swMM)
            return holes;
        var represented = new HashSet<object>();
        foreach (var (packed,anchor,rims) in RingGroups(view,holes,view.OpeningAxis.Value))
        {
            var note=packed;
            if (packed.Contains("、"))
            {
                if (!PlaceRingDiameters(view,view.OpeningAxis.Value,rims)) continue;
                note=packed.Substring(packed.IndexOf("PCD",StringComparison.Ordinal));
            }
            var x = view.Bounds.Left;
            var y = view.Bounds.Top+Offset*(1+view.PatternRows++);
            if (!CanPlace(x,y) || !InsertVerifiedHoleNote(view,anchor,note,x,y)) continue;
            var name = view.View.GetName2();
            if (!ringProof.TryGetValue(name,out var entries)) ringProof[name] = entries = new();
            entries.Add((note,anchor.Axis,((double[])view.View.ModelToViewTransform.ArrayData).Take(9).ToArray(),rims.Length));
            view.Indexed.AddRange(rims);
            foreach (var item in rims) represented.Add(item.Entity);
        }
        if (represented.Count == holes.Length) allIndexed.Add(view.View.GetName2());
        if (represented.Count > 0)
            PluginDiagnosticLog.Record("工程图节圆定位",view.View.GetName2()+" · 孔数 "+represented.Count);
        return holes.Where(h=>!represented.Contains(h.Entity)).ToArray();
    }

    private static IEnumerable<Anchor[]> BoltRows(ViewGeometry geometry,Anchor origin,Anchor[] rims) =>
        rims.GroupBy(h=>Math.Round(Math.Sqrt(Math.Pow(h.X-origin.X,2)+Math.Pow(h.Y-origin.Y,2))/
            (geometry.Scale*Rules.StationTolerance))).OrderBy(g=>g.Key).Select(g=>g.ToArray());

    // 以相对孔心为尺寸界线，两端均关联原模型。禁止把节圆值写成替代读数。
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
            var last=row.FirstOrDefault(r=>Rules.OppositeHoles(ax,ay,(r.X-origin.X)/scale,(r.Y-origin.Y)/scale,diameter));
            if (last.Entity==null) break;
            var reach=Math.Max(view.Bounds.Width,view.Bounds.Height)/2+(i+1)*Offset;
            var x=origin.X+reach*ay*2/diameter;
            var y=origin.Y-reach*ax*2/diameter;
            if (!CanPlace(x,y)) {x=2*origin.X-x;y=2*origin.Y-y;}
            if (!CanPlace(x,y) || !TryCreate(view,first.Entity,last.Entity,diameter,swDimensionType_e.swLinearDimension,
                ()=>document.AddDimension2(x,y,0) as IDisplayDimension,
                accepted:d=>{d.SetText(TextPrefix,"<MOD-DIAM>");d.SetText(TextSuffix,uniform ? " "+Rules.PitchCircleSuffix : " PCD");placed.Add(d);},
                prepare:UseArcCenters)) break;
        }
        if (placed.Count==rows.Length) return true;
        foreach (var d in placed) HideDimension(d);
        PluginDiagnosticLog.Record("工程图节圆定位",view.View.GetName2()+" · 已关联直径 "+placed.Count+" / "+rows.Length);
        return false;
    }

    private static IEnumerable<(string Text,Anchor Anchor,Anchor[] Group)> RingGroups(ViewGeometry view,Anchor[] holes,Anchor center)
    {
        var rings = holes.GroupBy(h => (Radius: Math.Round(Math.Sqrt(Math.Pow(h.X-center.X,2)+Math.Pow(h.Y-center.Y,2))/
            (view.Scale*Rules.StationTolerance)), Diameter: Math.Round(h.Diameter/Rules.StationTolerance), Plane:view.OpeningFor(h).Face));
        var rows = new List<(Anchor[] Holes, double Diameter, double Start, IFace2 Plane)>();
        foreach (var group in rings)
        {
            var rim = group.GroupBy(h=>(Math.Round(h.X/Rules.StationTolerance),Math.Round(h.Y/Rules.StationTolerance))).Select(g=>g.First()).ToArray();
            if (!BoltPattern(view,rim,out var diameter,out var start)) continue;
            var face = view.OpeningFor(rim[0]).Face;
            if (face == null || !rim.All(r => ReferenceEquals(view.OpeningFor(r).Face,face))) continue;
            rows.Add((rim,diameter,start,face));
        }
        foreach (var index in rows.GroupBy(r => (r.Plane,r.Holes.Length,Size:Millimetres(r.Holes[0].Diameter),Start:Rules.PatternNumber(r.Start))))
        {
            var sorted = index.OrderBy(r=>r.Diameter).ToArray();
            var count = index.Key.Length;
            var label = string.Join("、",sorted.Select(r=>"⌀"+Millimetres(r.Diameter)))+" PCD";
            var note = label+"，每圈 "+count+" 孔均布，分度 "+Rules.PatternNumber(360d/count)+"°"+
                "\n首孔自右向逆时针 "+index.Key.Start+"°";
            var anchor = sorted[sorted.Length-1].Holes.OrderByDescending(h=>h.Y).ThenByDescending(h=>h.X).First();
            yield return (note,anchor,sorted.SelectMany(r=>r.Holes).ToArray());
        }
    }

    private bool PlaceOpening(IView view,List<DrawingBounds> occupied,DrawingBounds parent,double baseScale,bool fitScale,
        double nx,double ny,bool firstAngle,IView iso,int isoIndex,out bool omitIso)
    {
        omitIso=false;
        var padding = Rules.OpeningClearance;
        var area = new DrawingBounds((page.Right+.009)*.095,page.Bottom+padding,page.Right-padding,(page.Top+.012)*.87);
        var obstacles = occupied.Concat(title.Valid ? new[] { title } : Array.Empty<DrawingBounds>()).ToArray();
        var box = DrawingBounds.Read(view);
        var initial = view.ScaleDecimal;
        if (!box.Valid || !(initial > 0)) return false;
        var scales = Rules.LayoutScales(baseScale,baseScale,fitScale);
        DrawingBounds Fit(double w,double h,DrawingBounds[] obstacles, IReadOnlyList<DrawingBounds> anchors)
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
                orderby Rules.EndProjectionRank(bounds.X-parent.X,bounds.Y-parent.Y,nx,ny,firstAngle),
                    Rules.ProjectionAlignments(dx,dy) descending,
                    Rules.AlignmentDistance(bounds.X-parent.X,bounds.Y-parent.Y,false)>Rules.AlignmentTolerance,
                    gap+Rules.StationTolerance < padding*2,
                    Rules.AlignmentDistance(bounds.X-parent.X,bounds.Y-parent.Y,false),
                    anchors.Min(o=>Rules.AlignmentDistance(bounds.X-o.X,bounds.Y-o.Y,false)),
                    gap descending,
                    Math.Min(x-area.Left,area.Right-x-w)+Math.Min(y-area.Bottom,area.Top-y-h) descending
                select bounds).FirstOrDefault();
        }
        foreach (var scale in scales)
        {
            var w = (box.Width-2*viewBorder)*scale/initial + 2*viewBorder;
            var h = (box.Height-2*viewBorder)*scale/initial + 2*viewBorder;
            var place=Fit(w,h,obstacles,occupied);
            if (!place.Valid && isoIndex>=0)
            {
                // 仅在原布局放不下当前档时试排。先在内存中换位、降档，再一次写入并回读实际轮廓。
                var fixedViews=occupied.Where((_,i)=>i!=isoIndex).ToList();
                var reserved=obstacles.Where((_,i)=>i!=isoIndex).ToArray();
                var proposed=Fit(w,h,reserved,fixedViews);
                if(!proposed.Valid) continue;
                fixedViews.Add(proposed);
                var busy=reserved.Concat(new[]{proposed}).ToArray();
                var isoBox=occupied[isoIndex];
                var isoScale=iso.ScaleDecimal;
                if(!(isoScale>0)) continue;
                foreach(var ratio in Rules.LayoutScales(isoScale,baseScale,true))
                {
                    var iw=(isoBox.Width-2*viewBorder)*ratio/isoScale+2*viewBorder;
                    var ih=(isoBox.Height-2*viewBorder)*ratio/isoScale+2*viewBorder;
                    var slot=Fit(iw,ih,busy,fixedViews);
                    if(!slot.Valid) continue;
                    if(Math.Abs(ratio-isoScale)>1e-9) { iso.UseSheetScale=0; iso.ScaleDecimal=ratio; }
                    DrawingSheetLayout.MoveCenter(iso,DrawingBounds.Read(iso),slot.X,slot.Y);
                    var moved=DrawingBounds.Read(iso);
                    if(!moved.Valid || !area.Contains(moved,EntityTolerance) || busy.Any(o=>o.Intersects(moved,0))) return false;
                    occupied[isoIndex]=obstacles[isoIndex]=moved;
                    place=proposed;
                    break;
                }
                if(Rules.OmitIsometric(isoIndex>=0,false,place.Valid,scale,baseScale))
                {
                    omitIso=true;
                    obstacles=reserved;
                    place=proposed;
                }
            }
            if (!place.Valid) continue;
            if (Math.Abs(scale-baseScale)<=1e-9)
            {
                DrawingSheetLayout.LinkScale(view);
                box = DrawingBounds.Read(view);
            }
            else if (Math.Abs(scale-initial)>1e-9)
            {
                view.UseSheetScale=0;
                view.ScaleDecimal=scale;
                box = DrawingBounds.Read(view);
            }
            DrawingSheetLayout.MoveCenter(view,box,place.X,place.Y);
            var actual = DrawingBounds.Read(view);
            return actual.Valid && area.Contains(actual,EntityTolerance) && !obstacles.Any(o => o.Intersects(actual,0));
        }
        return false;
    }
}
