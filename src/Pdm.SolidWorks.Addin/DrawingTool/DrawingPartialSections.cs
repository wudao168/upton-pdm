using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private const int PartialSectionOptions = (int)(swCreateSectionViewAtOptions_e.swCreateSectionView_NotAligned |
        swCreateSectionViewAtOptions_e.swCreateSectionView_Partial);
    private const int MaxPartialSections = 2;
    private readonly Dictionary<string,(bool Full, double[] Axis)> sectionEvidence =
        new(StringComparer.OrdinalIgnoreCase);

    private bool TryPartialSection(ViewGeometry parent, Anchor mouth, Func<ViewGeometry, bool> addMeasurements,
        DrawingAnnotationRules.CutRange range=default, bool longitudinal=false)
    {
        if (TrySection(parent,mouth,addMeasurements,true,out var triedFull,range,longitudinal)) return true;
        // 原生全剖可能超出估算宽度，或不返回可验证的台阶边。确认原生剖视与草图均撤除后再尝试局部剖。
        if (!triedFull) return false;
        PluginDiagnosticLog.Record("工程图剖视",parent.View.GetName2()+" · 全剖未通过关联或空间复核，改用独立留白区。");
        return TrySection(parent,mouth,addMeasurements,false,out _,range,longitudinal);
    }

    private bool TrySection(ViewGeometry parent,Anchor mouth,Func<ViewGeometry,bool> addMeasurements,
        bool allowFull,out bool triedFull,DrawingAnnotationRules.CutRange range,bool longitudinal)
    {
        triedFull=false;
        var drawing = (IDrawingDoc)document;
        if (sectionEvidence.Count >= MaxPartialSections || mouth.Axis == null || !parent.Bounds.Valid || !(parent.Scale > 0) ||
            parent.View.GetSketch() is not ISketch sketch || sketch.ModelToSketchTransform is not MathTransform plane ||
            drawing.GetCurrentSheet() is not ISheet sheet || sheet.GetProperties2() is not double[] properties ||
            properties.Length < 4 || !(properties[2] > 0) || !(properties[3] > 0)) return false;
        var scale = properties[2] / properties[3];
        var all = SheetModelViews(drawing).ToArray();
        var outlines = all.ToDictionary(v => v,DrawingBounds.Read);
        var occupied = outlines.Values.Where(bounds => bounds.Valid).ToArray();
        var padding = Offset * 1.5;
        // 剖切线用母视图坐标，剖视占位按图纸比例。辅助母视图可能有独立比例。
        var vertical=range.Vertical;
        var station=vertical ? mouth.Y : mouth.X;
        var radius=mouth.Diameter*parent.Scale/2;
        var start=(range.Count>1 ? range.Start : station-radius)-Offset/2;
        var end=(range.Count>1 ? range.End : station+radius)+Offset/2;
        var body = parent.Bounds.Inset(viewBorder);
        var partWidth = (vertical ? body.Height : body.Width) * scale / parent.Scale;
        var axial = all.Where(view => !ReferenceEquals(view, parent.View) && !DrawingSheetLayout.Isometric(view))
            .Select(view => (Scale: view.ScaleDecimal, Box: outlines[view].Inset(viewBorder), Direction: ProjectDirection(view, mouth.Axis)))
            .Where(item => item.Box.Valid && item.Scale > 0 && item.Direction != null &&
                Math.Abs(item.Direction[2]) < item.Scale * 0.01)
            .Select(item => (Math.Abs(item.Direction[0]) > Math.Abs(item.Direction[1]) ? item.Box.Width : item.Box.Height) *
                scale / item.Scale)
            .DefaultIfEmpty(0).Min();
        // HS03、HS10 同列或同行孔优先共用一剖，纵剖优先覆盖整根轴。按实际母图方向排入同列或同行。
        var full = allowFull && body.Valid && axial>0 && (longitudinal || range.Types>1 ||
            DrawingAnnotationRules.PreferFullSection(partWidth,
                Math.Max(axial,(vertical ? body.Width : body.Height)*scale/parent.Scale),
                DrawingSheetLayout.MinimumViewGap*Math.Min(1,scale)));
        DrawingBounds Estimate(double halfSpan,bool aligned)
        {
            var radial=halfSpan+padding+viewBorder;
            var length=axial/2+padding+viewBorder;
            return FindSectionSlot(occupied,parent.Bounds,vertical ? length : radial,
                vertical ? radial : length,aligned,vertical:vertical);
        }
        var slot=full ? Estimate(partWidth/2,true) : default;
        full=slot.Valid;
        triedFull=full;
        if (!full)
        {
            padding=2*Offset;
            slot=Estimate((end-start)*scale/(2*parent.Scale),false);
            if (!slot.Valid && range.Count>1)
            {
                start=station-radius-Offset/2;
                end=station+radius+Offset/2;
                slot=Estimate((end-start)*scale/(2*parent.Scale),false);
            }
        }
        if (!slot.Valid) return false;
        if (full)
        {
            start=vertical ? parent.Bounds.Bottom : parent.Bounds.Left;
            end=vertical ? parent.Bounds.Top : parent.Bounds.Right;
        }
        double[] Endpoint(double p) => Project(vertical ? new[] { mouth.X,p,0d } : new[] { p,mouth.Y,0d },null,plane);
        var left=Endpoint(start);
        var right=Endpoint(end);
        if (left == null || right == null) return false;

        var previousNames = new HashSet<string>(all.Select(view => view.GetName2()), StringComparer.OrdinalIgnoreCase);
        var oldLineCount = parent.View.GetSectionLineCount2(out _);
        var oldSketchCount = ActiveSketchSegments(parent.View).Length;
        var drawingName = sheet.GetName();
        var label = Enumerable.Range('A', 26).Select(letter => ((char)letter).ToString())
            .FirstOrDefault(candidate => !previousNames.Any(name => name.IndexOf(candidate + "-" + candidate, StringComparison.OrdinalIgnoreCase) >= 0));
        if (label == null) return false;

        ISketchSegment line = null;
        IView cut = null;
        var retained = false;
        try
        {
            if (!drawing.ActivateView(parent.View.GetName2())) return false;
            document.ClearSelection2(true);
            var manager = document.SketchManager;
            var restoreAddToDb = manager.AddToDB;
            manager.AddToDB = true;
            try { line = manager.CreateLine(left[0], left[1], 0, right[0], right[1], 0); }
            finally { manager.AddToDB = restoreAddToDb; }
            document.ClearSelection2(true);
            if (line == null || !line.Select4(false, null)) return false;
            cut = drawing.CreateSectionViewAt5(slot.X, slot.Y, 0, label, full ? 0 : PartialSectionOptions, null, 0) as IView;
            if (cut == null || cut.GetSection() is not IDrSection sectionLine ||
                sectionLine.GetLabel() != label || sectionLine.GetView() is not IView sourceView ||
                sourceView.GetName2() != parent.View.GetName2()) return false;
            // 模板可能沿用上一次的显示状态。只改本次新建的剖视，共用原有重建及布局检查。
            if (!DrawingAnnotationRules.SectionDisplayMatches(sectionLine.GetDisplayOnlySurfaceCut()))
                sectionLine.SetDisplayOnlySurfaceCut(DrawingAnnotationRules.SectionSurfaceOnly);
            DrawingSheetLayout.LinkScale(cut);
            document.ForceRebuild3(false);
            var actual = DrawingBounds.Read(cut);
            if (!DrawingAnnotationRules.SectionDisplayMatches(sectionLine.GetDisplayOnlySurfaceCut()))
            {
                PluginDiagnosticLog.Record("工程图剖视", label + " · " + DrawingAnnotationRules.SectionSurfaceFinding);
                return false;
            }
            if (!actual.Valid || sectionLine.GetPartialSection() == full ||
                !DrawingAnnotationRules.ScaleLinked(DrawingSheetLayout.HasLinkedScale(cut), cut.ScaleDecimal, scale)) return false;
            var arrow = SectionDirection(parent.View, cut, sectionLine);
            var target = FindSectionSlot(occupied, parent.Bounds, actual.Width / 2 + padding, actual.Height / 2 + padding,
                full, arrow.X, arrow.Y, vertical ? actual.Y : actual.X,vertical);
            if (!target.Valid) return false;
            if (Math.Abs(actual.X - target.X) > EntityTolerance || Math.Abs(actual.Y - target.Y) > EntityTolerance)
                DrawingSheetLayout.MoveCenter(cut, actual, target.X, target.Y);
            // 视图位置及比例确定后才读取边线，避免保存移动前的投影坐标。
            var geometry = ReadGeometry(cut, includeCircles: true, partCoordinates: true);
            AlignSectionOutline(geometry);
            var envelope = geometry.Bounds.Inset(-padding);
            if (!geometry.Bounds.Valid || !SectionArea().Contains(envelope, EntityTolerance) || title.Valid && title.Intersects(envelope, 0) ||
                occupied.Any(bounds => bounds.Intersects(envelope, 0)))
            {
                PluginDiagnosticLog.Record("工程图局部剖视", parent.View.GetName2() + " · 剖视边界无法放入图纸可用区域。");
                return false;
            }
            if (!addMeasurements(geometry))
            {
                PluginDiagnosticLog.Record("工程图局部剖视", parent.View.GetName2() + " · 未能核实剖面尺寸的实际引用。");
                return false;
            }
            // 水平及竖直剖切均用实测模型轴心，不拿视图中心代替。
            if (AxialProjection(cut,mouth.Axis,out var horizontal,out var center))
            {
                if (!HasFullAxis(cut,horizontal,center) && !InsertFullViewCenterline(geometry,horizontal,center))
                    PluginDiagnosticLog.Record("工程图剖视轴线",cut.GetName2()+" · 未能插入贯穿轴线。");
            }
            var name = cut.GetName2();
            sectionEvidence[name] = (full, mouth.Axis);
            PluginDiagnosticLog.Record("工程图剖视", name + (full ? " · 全剖" : " · 局部剖") +
                " · 跟随图纸比例 · " + (DrawingAnnotationRules.SectionDirectionPenalty(geometry.Bounds.X - parent.Bounds.X,
                    geometry.Bounds.Y - parent.Bounds.Y, arrow.X, arrow.Y) == 0 ? "箭头同侧" : "避让邻图"));
            retained = true;
            return true;
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("局部剖视", parent.View, error);
            return false;
        }
        finally
        {
            document.ClearSelection2(true);
            if (!retained && (cut != null || line != null))
            {
                RollbackDerived(drawing,parent,previousNames,oldSketchCount,line);
                if (parent.View.GetSectionLineCount2(out _) != oldLineCount)
                    throw new DrawingToolException("未能核实局部剖视已撤除，草稿未保存。");
            }
            if (drawingName.Length > 0) drawing.ActivateView(drawingName);
            document.ClearSelection2(true);
        }
    }

    private void AlignSectionOutline(ViewGeometry section)
    {
        // Some native partial views return their transient edge vertices with the view origin already applied.
        // Accept a single native origin offset only when it puts the actual linework inside the unannotated view.
        if (section.Lines.Count < 4 || section.View.Position is not double[] origin || origin.Length < 2) return;
        var sheet = section.Bounds;
        var points = section.Lines.SelectMany(line => new[] { line.Start, line.End }).ToArray();
        var linework = new DrawingBounds(points.Min(point => point[0]), points.Min(point => point[1]),
            points.Max(point => point[0]), points.Max(point => point[1]));
        if (!sheet.Valid || !linework.Valid || sheet.Contains(linework, WitnessTolerance)) return;
        var frames = new[] { (X: -origin[0], Y: 0d), (X: 0d, Y: -origin[1]), (X: -origin[0], Y: -origin[1]) }
            .Where(offset => sheet.Contains(linework.Offset(offset.X, offset.Y), WitnessTolerance))
            .Distinct().Take(2).ToArray();
        if (frames.Length != 1) return;
        var (dx, dy) = frames[0];
        double[] Translate(double[] point) => new[] { point[0] + dx, point[1] + dy, point[2] };
        for (var index = 0; index < section.Lines.Count; index++)
        {
            var line = section.Lines[index];
            section.Lines[index] = new ProjectedEdge(line.Entity, Translate(line.Start), Translate(line.End));
        }
    }

    private static object[] ActiveSketchSegments(IView view) =>
        ((view.GetSketch() as ISketch)?.GetSketchSegments() as object[] ?? Array.Empty<object>());

    private static IEnumerable<IView> SheetModelViews(IDrawingDoc drawing)
    {
        for (var view = (drawing.GetFirstView() as IView)?.GetNextView() as IView; view != null; view = view.GetNextView() as IView)
            yield return view;
    }

    private double[] ProjectDirection(IView view, double[] axis)
    {
        if (axis == null || axis.Length < 6) return null;
        var transform = view.ModelToViewTransform;
        var start = Project(axis, null, transform);
        var end = Project(new[] { axis[0] + axis[3], axis[1] + axis[4], axis[2] + axis[5] }, null, transform);
        return start == null || end == null ? null : new[] { end[0] - start[0], end[1] - start[1], end[2] - start[2] };
    }

    private DrawingBounds SectionArea()
    {
        // 保留图框左栏和上方修订栏。标题栏左侧的下部空白可供局部剖视利用。
        var area = DrawingSheetLayout.WorkingArea(page.Right + .009, page.Top + .012, title);
        return new DrawingBounds(Math.Max(page.Left, area.Left), page.Bottom, Math.Min(page.Right, area.Right), area.Top);
    }

    private static (double X, double Y) SectionDirection(IView parent, IView cut, IDrSection section)
    {
        try
        {
            if (section.GetArrowInfo() is double[] a && a.Length == 12 &&
                DrawingAnnotationRules.SectionArrowIssue(a, section.GetLineInfo() as double[], false) == null)
                return (a[3] - a[0], a[4] - a[1]);
        }
        catch (COMException) { } // 暂停图形刷新时可能尚未生成箭头，使用与自检一致的投影方向。
        if (parent.ModelToViewTransform?.ArrayData is double[] p && p.Length >= 9 &&
            cut.ModelToViewTransform?.ArrayData is double[] s && s.Length >= 9)
            return (-(p[0]*s[2] + p[3]*s[5] + p[6]*s[8]), -(p[1]*s[2] + p[4]*s[5] + p[7]*s[8]));
        return default;
    }

    private DrawingBounds FindSectionSlot(DrawingBounds[] occupied, DrawingBounds parent, double width, double height,
        bool full, double arrowX = 0, double arrowY = 0, double? aligned = null, bool vertical = false)
    {
        // width、height 是含尺寸留白的半宽及半高。所有候选只比较纸面数值，不反复移动原生视图。
        var area = SectionArea();
        if (!area.Valid || !(width > 0 && height > 0) || width*2 > area.Width || height*2 > area.Height) return default;
        var obstacles = title.Valid ? occupied.Concat(new[] { title }).ToArray() : occupied;
        var xs = new HashSet<double> { parent.X };
        var ys = new HashSet<double> { area.Bottom + height, area.Top - height, area.Y, parent.Y };
        if (!full || vertical)
        {
            xs.Add(area.Left + width);
            xs.Add(area.Right - width);
            xs.Add(area.X);
            for (var x = area.Left + width; x <= area.Right - width; x += Offset) xs.Add(x);
        }
        for (var y = area.Bottom + height; y <= area.Top - height; y += Offset) ys.Add(y);
        foreach (var other in obstacles)
        {
            if (!full || vertical) { xs.Add(other.X); xs.Add(other.Left - width); xs.Add(other.Right + width); }
            ys.Add(other.Top + height);
            ys.Add(other.Bottom - height);
        }
        if (full && vertical) ys=new HashSet<double> { aligned ?? parent.Y };
        if (full && !vertical) xs=new HashSet<double> { aligned ?? parent.X };
        var best = default(DrawingBounds);
        var bestRank = (double.MaxValue, double.MaxValue, double.MaxValue);
        foreach (var x in xs)
        foreach (var y in ys)
        {
            var box = new DrawingBounds(x-width, y-height, x+width, y+height);
            if (!area.Contains(box, EntityTolerance)) continue;
            var space = Math.Min(Math.Min(box.Left-area.Left, area.Right-box.Right),
                Math.Min(box.Bottom-area.Bottom, area.Top-box.Top));
            foreach (var other in obstacles)
            {
                space = Math.Min(space, Math.Max(box.HorizontalClearance(other), box.VerticalClearance(other)));
                if (space < 0) break;
            }
            if (space < 0) continue;
            var penalty = DrawingAnnotationRules.SectionDirectionPenalty(x-parent.X, y-parent.Y, arrowX, arrowY);
            // 全剖保持同列或同行，优先箭头一侧并与母视图适当靠拢。局部剖先填较大的空白区，再选方向。
            (double, double, double) rank = full
                ? (penalty, space < Offset ? 1 : 0, Math.Abs(vertical ? x-parent.X : y-parent.Y))
                : (-(int)(space/Offset), penalty, -space);
            if (rank.CompareTo(bestRank) >= 0) continue;
            bestRank = rank;
            best = box;
        }
        return best;
    }

    private static bool MatchesRimPoint(double[] point, double[] rim, double radius) =>
        DrawingAnnotationRules.SectionRimPoint(point,rim,radius);

    private double[][] ProjectSectionRim(ViewGeometry parent, ViewGeometry section, double[] rim, double radius,bool? axialHorizontal=null)
    {
        // 纵剖的径向从剖面反投影，允许两端的母图方向相反。倒角沿原有母图方向取点。
        var inverse = (axialHorizontal.HasValue ? section.View : parent.View).ModelToViewTransform?.Inverse() as MathTransform;
        var first = Project(new[] { 0d, 0d, 0d }, null, inverse);
        var next = Project(axialHorizontal==true ? new[] { 0d, 1d, 0d } : new[] { 1d, 0d, 0d }, null, inverse);
        if (first == null || next == null) return Array.Empty<double[]>();
        var dx = next[0] - first[0];
        var dy = next[1] - first[1];
        var dz = next[2] - first[2];
        var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (length <= EntityTolerance || Math.Abs(dx * rim[3] + dy * rim[4] + dz * rim[5]) / length > 0.02)
            return Array.Empty<double[]>();
        var scale = radius / length;
        var transform = section.View.ModelToViewTransform;
        return new[] {
            Project(new[] { rim[0] - scale * dx, rim[1] - scale * dy, rim[2] - scale * dz }, null, transform),
            Project(new[] { rim[0] + scale * dx, rim[1] + scale * dy, rim[2] + scale * dz }, null, transform)
        }.Where(point => point != null).ToArray();
    }

    private static bool SectionEdgeJoinsRims(ProjectedEdge line, double[][] first, double[][] second) =>
        first.Any(point => ProjectedEdge.SamePoint(line.Start, point)) &&
            second.Any(point => ProjectedEdge.SamePoint(line.End, point)) ||
        first.Any(point => ProjectedEdge.SamePoint(line.End, point)) &&
            second.Any(point => ProjectedEdge.SamePoint(line.Start, point));

    private static IVertex SectionRimVertex(ProjectedEdge line, IEdge edge, double[] rim, double radius, double[][] projected)
    {
        if (projected.Length>0 && !projected.Any(p=>ProjectedEdge.SamePoint(line.Start,p) ||
            ProjectedEdge.SamePoint(line.End,p))) return null;
        // 纸面投影只筛选候选边，实际标注必须回到模型上的同一端口。
        var first=edge.GetStartVertex() as IVertex;
        var second=edge.GetEndVertex() as IVertex;
        var p=first?.GetPoint() as double[];
        var q=second?.GetPoint() as double[];
        if (MatchesRimPoint(p,rim,radius)) return first;
        if (MatchesRimPoint(q,rim,radius)) return second;
        // 临时剖面实体可能包含平移量。核实参数曲线与拓扑顶点坐标的一一对应关系。
        if (projected.Length==0 || p?.Length<3 || q?.Length<3 || p==null || q==null) return null;
        var curve=edge.GetCurveParams3();
        if (curve?.StartPoint is not double[] s || curve.EndPoint is not double[] e) return null;
        var order=DrawingAnnotationRules.SectionVertexOrder(p,q,s,e);
        var start=MatchesRimPoint(s,rim,radius);
        var end=MatchesRimPoint(e,rim,radius);
        if (start!=end && order!=0) return start==(order==1) ? first : second;
        return null;
    }

    private static string SectionPointLog(double[] point) =>
        point == null ? "无" : Math.Round(point[0] * 1000, 2) + "," + Math.Round(point[1] * 1000, 2);

    private static DrawingBounds SectionLabelBox(INote note)
    {
        if (note.GetExtent() is not double[] e || e.Length < 6) return default;
        var box = new DrawingBounds(e[0], e[1], e[3], e[4]);
        return box.Valid ? box.Inset(-DrawingAnnotationRules.TextClearance) : default;
    }

    // 只调整这次新建剖视的原生 A-A 等标题。尺寸排完再移动，保留原文字、母视图关联和模板格式。
    internal void ArrangeSectionLabels(IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,List<string> findings)
    {
        if (audit==null && sectionEvidence.Count == 0) return;
        var area = SectionArea();
        var bodies = views.Select(v => (View: v, Box: DrawingBounds.Read(v))).Where(v => v.Box.Valid).ToArray();
        var occupied = bodies.Select(b => b.Box.Inset(viewBorder)).Where(b => b.Valid).ToList();
        if (title.Valid) occupied.Add(title);
        foreach (var (view, box) in bodies)
        {
            var name = view.GetName2();
            if (audit==null && !sectionEvidence.ContainsKey(name)) continue;
            try
            {
                if (view.GetSection() is not IDrSection section) continue;
                var letter = section.GetLabel();
                if (string.IsNullOrWhiteSpace(letter)) continue;
                var notes = audit?.Notes(view) ?? (view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>();
                var label = notes.FirstOrDefault(n => (n.PropertyLinkedText ?? "").Contains("<VLLABEL>") ||
                    DrawingAnnotationRules.NoteText(n.GetText()).Replace(" ", "")
                    .Replace("－", "-").Replace("–", "-").Replace("—", "-").Contains(letter + "-" + letter));
                if (label == null || label.GetAnnotation() is not IAnnotation annotation ||
                    annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                var angle=view.Angle;
                var caption=DrawingAnnotationRules.RotationCaption(angle);
                if (audit==null && caption.Length>0 && !DrawingAnnotationRules.RotationMatches(label.GetText(),angle))
                {
                    var native=label.PropertyLinkedText;
                    if (!string.IsNullOrWhiteSpace(native) && !label.GetText().Contains("°"))
                        label.PropertyLinkedText=native+"  "+caption;
                    if (!DrawingAnnotationRules.RotationMatches(label.GetText(),angle))
                        findings.Add(name+" · HS11 请核对剖视标题的实际转角。");
                }
                var original = SectionLabelBox(label);
                if (!original.Valid || annotation.GetPosition() is not double[] p || p.Length < 3)
                {
                    findings.Add(name + " · 请核对剖视标题和尺寸的间距。");
                    continue;
                }
                var dims=labels.Where(d=>d.View==view).ToArray();
                var bottom=Math.Min(box.Bottom,dims.Select(d=>d.LowestPoint).DefaultIfEmpty(box.Bottom).Min());
                var top=Math.Max(box.Top,dims.Select(d=>d.HighestPoint).DefaultIfEmpty(box.Top).Max());
                bool Clear(DrawingBounds candidate) => candidate.Valid && area.Contains(candidate,0) &&
                    !occupied.Any(b=>b.Intersects(candidate,0)) &&
                    !labels.Any(d=>d.Bounds.Intersects(candidate,0) || d.CrossesText(candidate));
                bool Below(DrawingBounds candidate) => DrawingAnnotationRules.SectionBelow(candidate.Top,bottom);
                var clear=Clear(original);
                if(clear && Below(original) && Close(original.X,box.X)) { occupied.Add(original); continue; }
                var positions=(from below in new[]{true,false}
                               from shift in new[]{0d,-box.Width/3,box.Width/3,-box.Width/2,box.Width/2}
                               from row in Enumerable.Range(0,DrawingAnnotationRules.PlacementAttempts)
                               let y=DrawingAnnotationRules.SectionTitleY(below,bottom,top,original.Height,row*Offset)
                               let target=original.Offset(box.X+shift-original.X,y-original.Y)
                               where Clear(target)
                               select target).Take(DrawingAnnotationRules.PlacementAttempts).ToArray();
                if(audit!=null)
                {
                    if(!clear || !Below(original) && positions.Any(Below))
                        findings.Add(name+" · "+DrawingAnnotationRules.SectionTitleFinding);
                    occupied.Add(original);
                    continue;
                }
                if(clear && !positions.Any(Below)) { occupied.Add(original); continue; }
                var placed=false;
                var locked=label.LockPosition;
                PluginDiagnosticLog.Record("工程图剖视标题",name+" · 锁定 "+locked+" · 可用位置 "+positions.Length+" · 原位置 "+original.X+","+original.Y);
                if (!locked)
                {
                    foreach (var target in positions)
                    {
                        var xTarget=p[0]+target.X-original.X;
                        var yTarget=p[1]+target.Y-original.Y;
                        if (!annotation.SetPosition2(xTarget,yTarget,p[2])) continue;
                        try
                        {
                            var moved = SectionLabelBox(label);
                            if (!Clear(moved) || Below(target) && !Below(moved))
                            {
                                if (!moved.Valid || !Close(moved.X,original.X) || !Close(moved.Y,original.Y) ||
                                    !DrawingAnnotationRules.SectionAnchorReached(annotation.GetPosition() as double[],xTarget,yTarget))
                                    continue;
                                moved=target;
                            }
                            occupied.Add(moved);
                            placed = true;
                            break;
                        }
                        finally { if (!placed) annotation.SetPosition2(p[0], p[1], p[2]); }
                    }
                }
                if (!placed)
                {
                    occupied.Add(original);
                    if(clear) { findings.Add(name+" · "+DrawingAnnotationRules.SectionTitleFinding); continue; }
                    findings.Add(name + " · 剖视标题与图框或尺寸间距不足，请核对。");
                }
            }
            catch (COMException error)
            {
                RecordNativeAnnotation("剖视标题", view, error);
                findings.Add(name + " · 未能核实剖视标题位置，请核对。");
            }
        }
    }

    private static void CheckSectionRotation(IView view, IDrSection section, string[] notes, string label, List<string> findings)
    {
        var radians=view.Angle;
        var caption=DrawingAnnotationRules.RotationCaption(radians);
        if (caption.Length==0) return;
        var letter=section.GetLabel();
        if (!notes.Any(n=>DrawingAnnotationRules.NoteText(n).Replace(" ","").Replace("－","-")
            .Replace("–","-").Replace("—","-").Contains(letter+"-"+letter) &&
            DrawingAnnotationRules.RotationMatches(n,radians)))
            findings.Add(label+" · HS11 请核对剖视标题，实际转角为"+caption+"。");
    }

    private void CheckCutAxis(IView view,double[] axis,List<string> findings)
    {
        if (!AxialProjection(view,axis,out var horizontal,out var center) || !HasFullAxis(view,horizontal,center))
            findings.Add(view.GetName2()+" · 请补齐贯穿孔口、台阶及底孔的中心线。");
        else PluginDiagnosticLog.Record("工程图剖视轴线",view.GetName2()+" · 已核实孔轴贯穿完整剖视。");
    }

    internal void VerifyPartialSections(DrawingReadback saved,List<string> findings)
    {
        if (sectionEvidence.Count == 0) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in saved.Views)
        {
            var name = view.GetName2();
            if (!sectionEvidence.TryGetValue(name, out var expected) || view.GetSection() is not IDrSection section) continue;
            names.Add(name);
            // 重开后的比例由 DrawingEngine.ReadFindings 与同页其他视图统一核查。
            if (section.GetPartialSection() == expected.Full) findings.Add(name + " · 剖视范围发生变化，请核对。");
            CheckCutAxis(view, expected.Axis, findings);
        }
        if (sectionEvidence.Keys.Any(name => !names.Contains(name)))
            throw new DrawingToolException("草稿重开后未能核对关联剖视，已保留原图。");
    }
}
