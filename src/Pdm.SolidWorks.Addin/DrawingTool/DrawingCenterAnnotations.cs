using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private static IEnumerable<ICenterMark> CenterMarks(IView view)
    {
        for (ICenterMark mark = view.GetFirstCenterMark(); mark != null; mark = mark.GetNext())
            yield return mark;
    }

    private bool InsertFullViewCenterline(ViewGeometry geometry, bool horizontal, double position)
    {
        var body = geometry.Bounds.Inset(viewBorder);
        if (!body.Valid || geometry.View.GetSketch() is not ISketch sketch || sketch.ModelToSketchTransform == null)
            return false;
        var length = horizontal ? body.Width : body.Height;
        var extension = DrawingAnnotationRules.AxisExtension(length);
        var x1 = horizontal ? body.Left - extension : position;
        var x2 = horizontal ? body.Right + extension : position;
        var y1 = horizontal ? position : body.Bottom - extension;
        var y2 = horizontal ? position : body.Top + extension;
        if (!CanPlace(x1, y1) || !CanPlace(x2, y2)) return false;
        var from = Project(new[] { x1, y1, 0d }, null, sketch.ModelToSketchTransform);
        var to = Project(new[] { x2, y2, 0d }, null, sketch.ModelToSketchTransform);
        if (from == null || to == null) return false;
        var drawing = (IDrawingDoc)document;
        var sheet = drawing.GetCurrentSheet() as ISheet;
        try
        {
            if (!drawing.ActivateView(geometry.View.GetName2())) return false;
            document.ClearSelection2(true);
            var manager = document.SketchManager;
            var restore = manager.AddToDB;
            manager.AddToDB = true;
            try { return manager.CreateCenterLine(from[0], from[1], 0, to[0], to[1], 0) != null; }
            finally { manager.AddToDB = restore; }
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            RecordNativeAnnotation("贯穿中心线", geometry.View, error);
            return false;
        }
        finally
        {
            document.ClearSelection2(true);
            if (sheet != null) drawing.ActivateView(sheet.GetName());
        }
    }

    // 核对草图构造中心线和原生中心线的纸面端点。仅判断中心线的数量会把局部孔轴误认为整根轴线。
    private bool HasFullAxis(IView view, bool horizontal, double center)
    {
        var outline = DrawingBounds.Read(view).Inset(viewBorder);
        if (!outline.Valid) return false;
        var low = horizontal ? outline.Left : outline.Bottom;
        var high = horizontal ? outline.Right : outline.Top;
        bool Covers(double x1,double y1,double x2,double y2) => horizontal
            ? DrawingAnnotationRules.FullCylinderAxis(low,high,x1,x2,y1,y2,center,EntityTolerance)
            : DrawingAnnotationRules.FullCylinderAxis(low,high,y1,y2,x1,x2,center,EntityTolerance);
        if (view.GetSketch() is ISketch sketch && sketch.GetSketchSegments() is object[] segments &&
            sketch.ModelToSketchTransform?.IInverse() is MathTransform transform)
        {
            foreach (var segment in segments.OfType<ISketchSegment>())
            {
                if (!segment.ConstructionGeometry || segment is not ISketchLine line ||
                    line.GetStartPoint2() is not ISketchPoint start || line.GetEndPoint2() is not ISketchPoint finish) continue;
                var a=Project(new[] {start.X,start.Y,0d},null,transform);
                var b=Project(new[] {finish.X,finish.Y,0d},null,transform);
                if (a!=null && b!=null && Covers(a[0],a[1],b[0],b[1])) return true;
            }
        }
        if (view.GetCenterLineCount()<=0 || view.GetCenterLines() is not object[] lines) return false;
        foreach (var line in lines.OfType<ICenterLine>())
        {
            if (line.GetAnnotation() is not IAnnotation an || an.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                an.IsDangling() || an.GetDisplayData() is not IDisplayData data) continue;
            var count=data.GetLineCount();
            for (var i=0;i<count;i++)
            {
                if (data.GetLineAtIndex3(i) is not double[] values || values.Length<10) continue;
                var k=values.Length-6;
                if (Covers(values[k],values[k+1],values[k+3],values[k+4])) return true;
            }
        }
        return false;
    }

    private readonly Dictionary<string,double[]> axialViews = new();
    private bool AxialProjection(IView view,double[] axis,out bool horizontal,out double center)
    {
        horizontal=false;
        center=0;
        var transform=view.ModelToViewTransform;
        var start=Project(axis,null,transform);
        var finish=Project(new[] {axis[0]+axis[3],axis[1]+axis[4],axis[2]+axis[5]},null,transform);
        if (start==null || finish==null) return false;
        var dx=Math.Abs(finish[0]-start[0]);
        var dy=Math.Abs(finish[1]-start[1]);
        horizontal=dx>dy;
        center=start[horizontal ? 1 : 0];
        return Math.Max(dx,dy)>0 && Math.Max(Math.Abs(finish[2]-start[2]),Math.Min(dx,dy))<=Math.Max(dx,dy)*1e-6;
    }

    // 先找端面内的同心圆，再从轴向视图中真实的外圆柱边确认。端面被削扁或切成多边形时，
    // 这里仅产生轴线证据，不能将孔径或短轴直径当作整件的外形尺寸。
    private double[] CenteredBossAxis(ViewGeometry[] views, List<double[]> outside)
    {
        if (views.Length < 3) return null;
        foreach (var end in views)
        {
            var body = end.Bounds.Inset(end.Border);
            if (!body.Valid) continue;
            var centers = end.Circles.Where(c => Close(c.X,body.X) && Close(c.Y,body.Y)).ToArray();
            if (centers.Length == 0 && (outside == null || outside.Count < 2)) continue;
            var transform = end.View.ModelToViewTransform;
            if (transform?.ArrayData is not double[] matrix || matrix.Length < 9) continue;

            bool Supported(double[] axis)
            {
                if (axis == null || axis.Length < 7 ||
                    !DrawingAnnotationRules.TrueShape(axis[3]*matrix[2]+axis[4]*matrix[5]+axis[5]*matrix[8])) return false;
                var point = Project(axis,null,transform);
                if (point == null || !DrawingAnnotationRules.CenteredBossProfile(body.Width,body.Height,
                    2*axis[6]*end.Scale,point[0]-body.X,point[1]-body.Y)) return false;
                if (centers.Length > 0) return centers.Any(c => SameAxis(c.Axis,axis) &&
                    !EquivalentValue(c.Diameter,2*axis[6]));
                // 后台没有可见边时，必须有两种直径的同轴外圆柱，不能只看包围框或内孔。
                return outside.Any(other => SameAxis(other,axis) && !EquivalentValue(other[6],axis[6]));
            }

            if (outside != null)
            {
                var axis = outside.OrderByDescending(p => p[6]).FirstOrDefault(Supported);
                if (axis != null) return axis;
                continue;
            }
            foreach (var rim in views.Where(v => v != end).SelectMany(v => v.Rims).OrderByDescending(r => r.Diameter))
                if (Supported(rim.Axis) && ExteriorCylinderRim(rim)) return rim.Axis;

            // 圆柱的投影轮廓可能只有剪影而没有整圆边。只对端面为同轴多圈、无偏心孔的情况补查外圆柱。
            if (centers.Length != end.Circles.Count || !centers.Any(c => !EquivalentValue(c.Diameter,centers[0].Diameter))) continue;
            foreach (var face in SolidFaces(end.View).Take(EntityLimit))
                if (!face.FaceInSurfaceSense() && face.GetSurface() is ISurface surface && surface.IsCylinder() &&
                    surface.CylinderParams is double[] cylinder && Supported(cylinder)) return cylinder;
        }
        return null;
    }

    private void EnsureProfileAxis(ViewGeometry view, double[] axis, bool horizontal, double center, List<string> findings)
    {
        axialViews[view.View.GetName2()] = axis;
        if (!HasFullAxis(view.View,horizontal,center) && !InsertFullViewCenterline(view,horizontal,center) &&
            !InsertAxis((IDrawingDoc)document,view.View,axis))
            findings.Add(view.View.GetName2() + " · 未能插入可关联的轴线，请人工核对。");
    }

    private void AddProfileCenterlines(ViewGeometry[] views, List<string> findings)
    {
        var axis = CenteredBossAxis(views,null);
        if (axis == null)
        {
            AddMirroredCenterlines(views[0], findings);
            return;
        }
        foreach (var view in views)
            if (AxialProjection(view.View,axis,out var horizontal,out var center))
                EnsureProfileAxis(view,axis,horizontal,center,findings);
    }

    private void CheckCylinderProfiles(ViewGeometry[] profiles,List<double[]> cylinders,List<string> findings)
    {
        var axis=profiles.Select(FindMainCircle).FirstOrDefault(c=>c.HasValue && ExteriorCylinderRim(c.Value))?.Axis;
        if (axis==null && cylinders?.Count>0)
        {
            // 后台无可见组件时只认可正对端面且与整幅轮廓相符的真实外圆。
            foreach (var end in profiles)
            {
                var box=end.Bounds.Inset(viewBorder);
                var transform=end.View.ModelToViewTransform;
                if (!box.Valid || transform?.ArrayData is not double[] m || m.Length<9) continue;
                foreach (var p in cylinders.OrderByDescending(c=>c[6]))
                {
                    var diameter=2*p[6]*end.Scale;
                    if (Math.Min(Math.Abs(box.Width-diameter),Math.Abs(box.Height-diameter))>EntityTolerance ||
                        !DrawingAnnotationRules.TrueShape(m[2]*p[3]+m[5]*p[4]+m[8]*p[5])) continue;
                    var origin=Project(p,null,transform);
                    if (origin==null || !CircleFillsBody(end,new Anchor(null,origin[0],origin[1],2*p[6],p))) continue;
                    axis=p;
                    break;
                }
                if (axis!=null) break;
            }
        }
        axis ??= CenteredBossAxis(profiles,cylinders);
        if (axis!=null)
            foreach (var profile in profiles) CheckCylinderAxis(profile.View,axis,findings);
    }

    private void CheckCylinderAxis(IView view,double[] axis,List<string> findings)
    {
        if (!AxialProjection(view,axis,out var horizontal,out var center)) return;
        var box=DrawingBounds.Read(view).Inset(viewBorder);
        if (!box.Valid || (horizontal ? center<box.Bottom || center>box.Top : center<box.Left || center>box.Right)) return;
        if (!HasFullAxis(view,horizontal,center))
            findings.Add(view.GetName2()+" · 未核实贯穿整个轮廓的圆柱中心线，请核对回转轴和两端。");
        else PluginDiagnosticLog.Record("工程图轴线自检",view.GetName2()+" · 已核实圆柱中心线贯穿轴向轮廓。");
    }

    internal void VerifyCylinderAxes(DrawingReadback saved,List<string> findings)
    {
        if (axialViews.Count==0) return;
        foreach (var view in saved.Views)
            if (axialViews.TryGetValue(view.GetName2(),out var axis))
                try { CheckCylinderAxis(view,axis,findings); }
                catch (System.Runtime.InteropServices.COMException error)
                {
                    RecordNativeAnnotation("圆柱轴线复核",view,error);
                    findings.Add(view.GetName2()+" · 圆柱中心线的贯穿范围需复核。");
                }
    }

    private void AddHoleCenters(ViewGeometry geometry, List<string> findings)
    {
        var circles = InteriorCircles(geometry, null);
        var complete = true;
        foreach (var hole in circles.Take(60))
        {
            if (!geometry.InternalCircle(hole)) continue;
            complete &= AddCenterMark(geometry.View, hole, extend: true);
        }
        if (!complete) findings.Add(geometry.View.GetName2() + " · 部分圆孔需人工补充中心标记。");
    }

    private static bool IsInternalCircle(Anchor circle) => IsCylinderOpening(AdjacentFaces(circle.Entity));

    private static bool IsCylinderOpening(IEnumerable<IFace2> faces) => faces.Any(face =>
        face.FaceInSurfaceSense() && face.GetSurface() is ISurface wall && wall.IsCylinder());

    private void AddSlotCenters(ViewGeometry geometry, List<string> findings)
    {
        var drawing = (IDrawingDoc)document;
        foreach (var (first,second,firstSide,secondSide) in Slots(geometry))
        {
            var axis = InsertCenterline(drawing, geometry.View, firstSide.Entity, secondSide.Entity);
            var firstMark = AddCenterMark(geometry.View, new Anchor(first.Edge, first.Center[0], first.Center[1]), extend: false);
            var secondMark = AddCenterMark(geometry.View, new Anchor(second.Edge, second.Center[0], second.Center[1]), extend: false);
            if (!(axis && firstMark && secondMark))
                findings.Add(geometry.View.GetName2() + " · 腰形孔的轴线或端部中心标记需人工复核。");
        }
    }

    private static (ProjectedArc First,ProjectedArc Second,ProjectedEdge Left,ProjectedEdge Right)[] Slots(ViewGeometry geometry)=>
        geometry.DetectedSlots ??= ReadSlots(geometry).ToArray();

    private static IEnumerable<(ProjectedArc First, ProjectedArc Second, ProjectedEdge Left, ProjectedEdge Right)> ReadSlots(
        ViewGeometry geometry)
    {
        var ends = geometry.Arcs.Where(arc => arc.FaceOn && DrawingAnnotationRules.IsSemicircle(arc.Sweep)).Take(80).ToArray();
        var used = new HashSet<IEdge>();
        for (var i = 0; i < ends.Length; i++)
        {
            var first = ends[i];
            if (used.Contains(first.Edge)) continue;
            for (var j = i + 1; j < ends.Length; j++)
            {
                var second = ends[j];
                if (used.Contains(second.Edge) || !EquivalentValue(first.Radius, second.Radius) ||
                    !DrawingAnnotationRules.FormsStraightSlot(first.Center[0], first.Center[1], first.Midpoint[0], first.Midpoint[1],
                        second.Center[0], second.Center[1], second.Midpoint[0], second.Midpoint[1])) continue;
                var firstSide = geometry.Lines.FirstOrDefault(line => Joins(line, first.Start, second.Start) ||
                    Joins(line, first.Start, second.End));
                var secondSide = geometry.Lines.FirstOrDefault(line => Joins(line, first.End, second.Start) ||
                    Joins(line, first.End, second.End));
                if (firstSide.Entity == null || secondSide.Entity == null || ReferenceEquals(firstSide.Entity, secondSide.Entity)) continue;
                if (!IsInternalArc(first) || !IsInternalArc(second)) continue;

                used.Add(first.Edge);
                used.Add(second.Edge);
                yield return (first,second,firstSide,secondSide);
                break;
            }
        }
    }

    private static bool IsInternalArc(ProjectedArc arc) => IsInternalCircle(new Anchor(arc.Edge, arc.Center[0], arc.Center[1]));

    private static bool Joins(ProjectedEdge line, double[] first, double[] second) =>
        ProjectedEdge.SamePoint(line.Start, first) && ProjectedEdge.SamePoint(line.End, second) ||
        ProjectedEdge.SamePoint(line.Start, second) && ProjectedEdge.SamePoint(line.End, first);

    private readonly struct ProjectedArc
    {
        internal ProjectedArc(IEdge edge, double[] center, double[] start, double[] end, double[] midpoint,
            double radius, double sweep, bool faceOn)
        {
            Edge = edge;
            Center = center;
            Start = start;
            End = end;
            Midpoint = midpoint;
            Radius = radius;
            Sweep = sweep;
            FaceOn = faceOn;
        }

        internal IEdge Edge { get; }
        internal double[] Center { get; }
        internal double[] Start { get; }
        internal double[] End { get; }
        internal double[] Midpoint { get; }
        internal double Radius { get; }
        internal double Sweep { get; }
        internal bool FaceOn { get; }

        internal bool MatchesMirror(ProjectedArc other, DrawingBounds body, bool horizontal)
        {
            if (FaceOn != other.FaceOn || !EquivalentValue(Radius, other.Radius) ||
                !Close(Sweep, other.Sweep)) return false;
            double[] Mirror(double[] point) => new[] { horizontal ? point[0] : 2 * body.X - point[0],
                horizontal ? 2 * body.Y - point[1] : point[1] };
            var start = Mirror(Start);
            var end = Mirror(End);
            return ProjectedEdge.SamePoint(Mirror(Center), other.Center) && ProjectedEdge.SamePoint(Mirror(Midpoint), other.Midpoint) &&
                (ProjectedEdge.SamePoint(start, other.Start) && ProjectedEdge.SamePoint(end, other.End) ||
                 ProjectedEdge.SamePoint(start, other.End) && ProjectedEdge.SamePoint(end, other.Start));
        }
    }
}
