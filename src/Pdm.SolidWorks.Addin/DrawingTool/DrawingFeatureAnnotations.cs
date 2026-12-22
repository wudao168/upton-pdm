using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private static bool SameCenter(Anchor first, Anchor second) =>
        Math.Abs(first.X - second.X) <= EntityTolerance && Math.Abs(first.Y - second.Y) <= EntityTolerance;

    private static Anchor? FindMainCircle(ViewGeometry geometry)
    {
        if (geometry.OpeningAxis.HasValue) return geometry.OpeningAxis;
        var box = geometry.Bounds.Inset(geometry.Border);
        return geometry.Circles.OrderByDescending(item => item.Diameter).Where(item =>
        {
            var size = item.Diameter * geometry.Scale;
            var nearCenter = Math.Abs(item.X - box.X) < Math.Max(box.Width, size) * 0.15 &&
                Math.Abs(item.Y - box.Y) < Math.Max(box.Height, size) * 0.15;
            return nearCenter && (CircleFillsBody(geometry, item) ||
                size >= Math.Max(box.Width, box.Height) * DrawingAnnotationRules.MainCylinderRatio && ExteriorCylinderRim(item) &&
                geometry.Circles.Any(other => SameCenter(item, other) && !EquivalentValue(other.Diameter, item.Diameter)
                    && CylinderRim(other)));
        }).Select(item => (Anchor?)item).FirstOrDefault();
    }

    private static bool CircleFillsBody(ViewGeometry geometry, Anchor circle)
    {
        var box = geometry.Bounds.Inset(geometry.Border);
        var diameter = circle.Diameter * geometry.Scale;
        var tolerance = Math.Max(0.00035, diameter * 0.015);
        return Math.Abs(box.Width - diameter) < tolerance && Math.Abs(box.X - circle.X) < tolerance ||
            Math.Abs(box.Height - diameter) < tolerance && Math.Abs(box.Y - circle.Y) < tolerance;
    }

    private static bool ExteriorCylinderRim(Anchor rim) =>
        (rim.Entity as IEdge)?.GetTwoAdjacentFaces2() is object[] faces && faces.OfType<IFace2>().Any(face =>
            !face.FaceInSurfaceSense() && face.GetSurface() is ISurface surface && surface.IsCylinder());

    private static Anchor[] InteriorCircles(ViewGeometry geometry, Anchor? axis)
    {
        var interior = geometry.Bounds.Inset(geometry.Border + EntityTolerance);
        var circles = new List<Anchor>();
        foreach (var item in geometry.Circles.OrderBy(item => item.Diameter))
        {
            var radius = item.Diameter * geometry.Scale / 2;
            if (geometry.WireEnds.Contains(item.Entity) ||
                geometry.AuxiliaryRims.Any(rim => SameAxis(rim.Axis,item.Axis) &&
                    AxisDistance(rim.Axis,item.Axis) <= DrawingAnnotationRules.StationTolerance &&
                    EquivalentValue(item.Diameter,rim.Diameter)) ||
                axis.HasValue && SameCenter(item, axis.Value) ||
                circles.Any(other => SameCenter(other, item)) ||
                !interior.Contains(new DrawingBounds(item.X - radius, item.Y - radius, item.X + radius, item.Y + radius), 0))
                continue;
            circles.Add(item);
        }
        return circles.ToArray();
    }

    private void AddRotationalDimensions(ViewGeometry end, Anchor axis, ViewGeometry[] views, List<string> findings)
    {
        var circles = end.Circles.Where(item => SameCenter(item, axis))
            .GroupBy(item => Math.Round(item.Diameter / EntityTolerance))
            .Select(group => group.First()).OrderByDescending(item => item.Diameter).ToArray();
        var mark = AddCenterMark(end.View, axis);
        if (!mark) findings.Add(end.View.GetName2() + " · 部分圆中心线或孔中心标记需人工核对。");

        // 优先把圆柱外径与轴向台阶尺寸放在同一视图。没有可靠的成对母线则保留端面直径。
        var profileDiameters = new List<double>();
        // 端面本身是主视图时，最大外径留在本视图。其余台阶直径仍与对应轴向尺寸同图。
        var axialViewsForSize = views.Where(v=>v!=end && v.View.GetSection()==null && AxialProjection(v.View,axis.Axis,out _,out _)).ToArray();
        if(sleeveMain!=null && AxialProjection(sleeveMain.View,axis.Axis,out _,out _))
            axialViewsForSize=new[]{sleeveMain}.Concat(axialViewsForSize).ToArray();
        foreach (var profile in axialViewsForSize)
        {
            var placed = PlaceCylinderDiameters(profile,axis,views,profileDiameters);
            if (placed) break;
        }

        var row = 0;
        foreach (var circle in circles.Where(CylinderRim).Take(4))
        {
            var type = swDimensionType_e.swDiameterDimension;
            if (TransferredCylinder(circle) || CounterboreCircle(end, circle) || end.HasDimension(circle.Diameter, type) ||
                ExteriorCylinderRim(circle) && profileDiameters.Any(d=>EquivalentValue(d,circle.Diameter))) continue;
            var x = row%2==0 ? end.Bounds.Right+Offset : end.Bounds.Left-Offset;
            var y = row<2 ? end.Bounds.Top+Offset : end.Bounds.Bottom-Offset;
            row++;
            if (!CanPlace(x,y)) x = 2*end.Bounds.X-x;
            if (!(CanPlace(x, y) && TryCreate(end, circle.Entity, null, circle.Diameter, type,
                    () => document.AddDiameterDimension2(x, y, 0) as IDisplayDimension)))
                findings.Add(end.View.GetName2() + " · 部分同轴直径需人工核对。");
        }

        var axialDimension = false;
        // D236 待所有纵向视图和局部功能尺寸就绪后，在 ReviewShaftCuts 统一补轴肩。
        foreach (var view in axialViewsForSize)
        {
            if (!AxialProjection(view.View,axis.Axis,out var horizontal,out var center)) continue;
            if (!axialDimension) axialDimension = AddOverall(view, horizontal) || AddAxialTotal(view, axis, horizontal);
            EnsureProfileAxis(view,axis.Axis,horizontal,center,findings);
        }
        if (!axialDimension) findings.Add("未能从已识别的轴线方向核实零件总长，请人工核对。");
    }

    // HS10 两张图都标了同一外圆实体才提醒，不按数值相同误报内外径或不同台肩。
    private void CheckAxialRoles(ViewGeometry[] profiles,string sheet,List<string> findings)
    {
        if(profiles.Length>0 && !Auxiliary(profiles[0].View))
        {
            var first=profiles[0];
            var body=first.Bounds.Inset(first.Border);
            var outsideRim=first.Rims.Where(r=>DrawingAnnotationRules.MainProfileSpan(body.Height,first.Scale,r.Diameter) ||
                    DrawingAnnotationRules.MainProfileSpan(body.Width,first.Scale,r.Diameter))
                .Where(ExteriorCylinderRim).OrderByDescending(r=>r.Diameter).FirstOrDefault();
            if(outsideRim.Entity!=null && !first.OriginalDimensions.Any(d=>
                (audit.Kind(d)==swDimensionType_e.swDiameterDimension || DrawingAnnotationRules.DiameterPrefix(audit.Prefix(d))) &&
                !audit.Overridden(d) && !audit.Callout(d) && EquivalentValue(audit.ProjectionSpan(d),outsideRim.Diameter)) &&
                profiles.Skip(1).Any(g=>g.OriginalDimensions.Any(d=>audit.Kind(d)==swDimensionType_e.swDiameterDimension &&
                    !audit.Overridden(d) && !audit.Callout(d) && d.ShowDimensionValue && !IsThreadOrPitch(d) &&
                    RefersToHole(d,new[]{outsideRim}))))
                findings.Add(sheet+" · "+DrawingAnnotationRules.MainProfileFinding);
        }
        var sections=profiles.SelectMany(g=>audit.SectionParents()[g.View]).Distinct().ToArray();
        if (sections.Length==0) return;
        IEnumerable<(IEdge Edge,double[] Circle)> ExteriorDimensions(IView view)
        {
            foreach (var d in audit.Dimensions(view))
            {
                if (audit.Kind(d)!=swDimensionType_e.swDiameterDimension || audit.Annotation(d) is not IAnnotation a ||
                    audit.Dangling(a) || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    a.GetAttachedEntities3() is not object[] items || items.Length!=1 ||
                    items[0] is not IEdge edge || edge.GetCurve() is not ICurve curve || !curve.IsCircle() ||
                    curve.CircleParams is not double[] rim || rim.Length<7 || !ExteriorCylinderRim(new Anchor(edge,0,0)) ||
                    !AxialProjection(view,rim,out _,out _)) continue;
                yield return (edge,rim);
            }
        }
        var outside=profiles.SelectMany(g=>ExteriorDimensions(g.View)).ToArray();
        if (outside.Length==0) return;
        foreach (var cut in sections)
            if (ExteriorDimensions(cut).Any(r=>outside.Any(o=>ReferenceEquals(o.Edge,r.Edge) &&
                DrawingAnnotationRules.SameOpening(o.Circle,r.Circle))))
                findings.Add(sheet+" · "+cut.GetName2()+" · HS10 同一外径已在外形图表达，请核对纵剖中的重复外径与配合要求。");
    }

    // 圆边在纵向视图显示为直线，必须由 SW 读回真实直径和该实体引用。
    private readonly List<(IView View,Anchor Rim,IDisplayDimension D)> createdRimSizes=new();
    private bool CreateRimDiameter(ViewGeometry g,Anchor rim,double x,double y)
    {
        if(AlreadySizedRim(g.View,new[]{rim})) return true;
        bool Place(bool smart)=>TryCreate(g,rim.Entity,null,rim.Diameter,swDimensionType_e.swDiameterDimension,
            ()=> (smart?document.AddDimension2(x,y,0):document.AddDiameterDimension2(x,y,0)) as IDisplayDimension,
            accepted:d=>createdRimSizes.Add((g.View,rim,d)),
            prepare:d=>{if(d.Type2==(int)swDimensionType_e.swDiameterDimension) d.DisplayAsLinear=true;},
            verify:d=>!d.GetOverride() && d.ShowDimensionValue &&
                (d.Type2==(int)swDimensionType_e.swLinearDimension || d.DisplayAsLinear) &&
                RefersToHole(d,new[]{rim}),allowRim:true);
        var ok=Place(false) || Place(true);
        if(!ok) PluginDiagnosticLog.Record("轴段投影直径",g.View.GetName2()+" · 未核实实体关联 "+Millimetres(rim.Diameter));
        return ok;
    }

    private bool AlreadySizedRim(IView view,Anchor[] edges)
    {
        foreach(var known in createdRimSizes)
        {
            if(!EquivalentValue(known.Rim.Diameter,edges[0].Diameter) ||
                view.ReferencedConfiguration!=known.View.ReferencedConfiguration ||
                !Equals(view.ReferencedDocument,known.View.ReferencedDocument) ||
                known.D.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            foreach(var e in edges)
            {
                if(DrawingAnnotationRules.SameOpening(e.Axis,known.Rim.Axis)) return true;
                if(!SameAxis(e.Axis,known.Rim.Axis)) continue;
                if(AdjacentFaces(e.Entity).Intersect(AdjacentFaces(known.Rim.Entity)).Any(f=>
                    !f.FaceInSurfaceSense() && f.GetSurface() is ISurface surf && surf.IsCylinder() &&
                    surf.CylinderParams is double[] c && SameAxis(c,e.Axis) && EquivalentValue(c[6]*2,e.Diameter))) return true;
            }
        }
        return false;
    }

    private bool PlaceCylinderDiameters(ViewGeometry profile,Anchor axis,ViewGeometry[] views,List<double> placed)
    {
        if (!AxialProjection(profile.View,axis.Axis,out var horizontal,out var center)) return false;
        // 正对轴向的外圆边在图上投影为直径。只选取模型中可持久引用的整圆边，
        // 不跨重建使用临时轮廓。仅在原生直径的引用、实际测量均通过后才取代端面标注。
        var box=profile.Bounds;
        var low=1;
        var high=1;
        var diameterEdges=profile.Rims.Where(r=>SameAxis(axis.Axis,r.Axis) && ExteriorCylinderRim(r) && CylinderRim(r))
            .GroupBy(r=>Math.Round(r.Diameter/DrawingAnnotationRules.StationTolerance))
            .OrderByDescending(g=>g.Key);
        foreach(var pair in diameterEdges.Take(6))
        {
            if (views[0]!=profile && SameAxis(axis.Axis,pair.First().Axis) &&
                views[0].Circles.Any(c=>SameCenter(c,axis) && ReferenceEquals(c.Entity,axis.Entity)) &&
                EquivalentValue(pair.First().Diameter,axis.Diameter)) continue;
            var rim=pair.OrderByDescending(r=>Math.Abs(Coordinate(r,horizontal)-(horizontal?box.X:box.Y))).First();
            if(TransferredCylinder(rim)) continue;
            var radius=rim.Diameter*profile.Scale/2;
            var first=center-radius;
            var last=center+radius;
            var body=box.Inset(profile.Border);
            if (!DrawingAnnotationRules.CylinderSpan(first,last,center,rim.Diameter,profile.Scale,
                pair.Count()>1 ? Math.Abs(Coordinate(pair.First(),horizontal)-Coordinate(pair.Last(),horizontal)) : radius) ||
                first<(horizontal ? body.Bottom : body.Left)-EntityTolerance ||
                last>(horizontal ? body.Top : body.Right)+EntityTolerance) continue;
            var existing=views.SelectMany(v=>v.Imported.Where(d=>d.Type==swDimensionType_e.swDiameterDimension &&
                EquivalentValue(d.Value,rim.Diameter) && RefersToHole(d.Dimension,new[]{rim})).Select(d=>(v,d.Dimension))).ToArray();
            if (existing.Any(i=>i.v==profile || !PlainDiameter(i.Dimension)) ||
                MatchingLinearDimensions(profile,!horizontal,first,last)
                    .Any(d=>(d.GetText(TextPrefix)??"").Contains("<MOD-DIAM>")))
            {
                placed.Add(rim.Diameter);
                continue;
            }
            var primary=profile==views[0] && DrawingAnnotationRules.MainProfileSpan(
                horizontal?body.Height:body.Width,profile.Scale,rim.Diameter);
            var towardsStart=primary ? horizontal : Coordinate(rim,horizontal)<(horizontal ? box.X : box.Y);
            var towardLow=PinAxis(rim.Axis)
                ? DrawingAnnotationRules.PinLowSide(pair.Select(r=>Coordinate(r,horizontal)),horizontal?box.X:box.Y,towardsStart)
                : towardsStart;
            var gap=Offset*(towardLow ? low : high);
            var x=horizontal ? towardLow ? box.Left-gap : box.Right+gap : center;
            var y=horizontal ? center : towardLow ? box.Bottom-gap : box.Top+gap;
            if (!CanPlace(x,y)) continue;
            bool Place(Anchor edge)=>CreateRimDiameter(profile,edge,x,y);
            if (!Place(rim) && !(primary && pair.Where(r=>!ReferenceEquals(r.Entity,rim.Entity) &&
                EquivalentValue(r.Diameter,rim.Diameter)).Any(Place))) continue;
            placed.Add(rim.Diameter);
            if (towardLow) low++; else high++;
            foreach(var previous in existing) HideDimension(previous.Dimension);
        }
        return placed.Count>0;
    }

    private static bool CylinderRim(Anchor rim) =>
        (rim.Entity as IEdge)?.GetTwoAdjacentFaces2() is object[] faces && faces.OfType<IFace2>().Any(face =>
            face.GetSurface() is ISurface surface && surface.IsCylinder() && surface.CylinderParams is double[] cylinder
            && EquivalentValue(cylinder[6] * 2, rim.Diameter));

    private bool AddAxialTotal(ViewGeometry geometry, Anchor axis, bool horizontal)
    {
        var rims = geometry.Rims.Where(rim => SameAxis(axis.Axis, rim.Axis)).OrderBy(rim => Coordinate(rim, horizontal)).ToArray();
        if (rims.Length < 2) return false;
        var span = Coordinate(rims[rims.Length - 1], horizontal) - Coordinate(rims[0], horizontal);
        var size = horizontal ? geometry.Bounds.Width : geometry.Bounds.Height;
        if (!Close(span, size - 2 * viewBorder) || span <= EntityTolerance) return false;
        var measured = span / geometry.Scale;
        return MatchingLinearDimensions(geometry, horizontal, Coordinate(rims[0], horizontal), Coordinate(rims[rims.Length - 1], horizontal)).Any()
            || AddLinear(geometry, rims[0].Entity, rims[rims.Length - 1].Entity, measured, horizontal, Offset, fromDatum: true);
    }

    private bool AddCenterMark(IView view, Anchor center)
    {
        if(DrawingSheetLayout.Isometric(view)) return false;
        foreach (var existing in CenterMarks(view).Where(UsableMark))
            for(var member=0;member<existing.GroupCount;member++)
            if (existing.GetPosition(member) is double[] point && point.Length >= 2 &&
                Close(point[0], center.X) && Close(point[1], center.Y)) return true;

        return InsertSingleMark(view,center);
    }

    private bool InsertSingleMark(IView view,Anchor center)
    {
        document.ClearSelection2(true);
        try
        {
            if (!view.SelectEntity(center.Entity, false)) return false;
            var mark = DrawingSheetLayout.PlaceNativeAnnotation(document,
                ()=>((IDrawingDoc)document).InsertCenterMark3((int)swCenterMarkStyle_e.swCenterMark_Single,false,false));
            if (mark == null) return false;
            mark.UseDocDisplaySettings = true;
            return true;
        }
        catch (COMException error) { RecordNativeAnnotation("中心标记", view, error); return false; }
        finally { document.ClearSelection2(true); }
    }

    private bool InsertAxis(IDrawingDoc drawing, IView view, double[] axis)
    {
        foreach (var component in (view.GetVisibleComponents() as object[] ?? Array.Empty<object>()).OfType<Component2>())
        {
            var faces = view.GetVisibleEntities2(component, (int)swViewEntityType_e.swViewEntityType_Face) as object[];
            if (faces == null || faces.Length > EntityLimit) continue;
            var coaxial = faces.OfType<IFace2>().Select(face => (Face: face, Cylinder: face.GetSurface() as ISurface))
                .Where(item => item.Cylinder != null && item.Cylinder.IsCylinder())
                .Select(item => (item.Face, Axis: item.Cylinder.CylinderParams as double[]))
                .Where(item => SameAxis(axis, item.Axis)).OrderByDescending(item => item.Axis[6]);
            foreach (var item in coaxial.Take(3))
                if (InsertCenterline(drawing, view, item.Face, null)) return true;
        }
        return false;
    }

    private static bool SameAxis(double[] first, double[] second)
    {
        if (first == null || first.Length < 7 || second == null || second.Length < 7) return false;
        var dot = first[3] * second[3] + first[4] * second[4] + first[5] * second[5];
        if (Math.Abs(dot) < 0.9999) return false;
        var dx = second[0] - first[0];
        var dy = second[1] - first[1];
        var dz = second[2] - first[2];
        var along = dx * first[3] + dy * first[4] + dz * first[5];
        return (dx * dx + dy * dy + dz * dz - along * along) < EntityTolerance * EntityTolerance;
    }

    private bool InsertCenterline(IDrawingDoc drawing, IView view, object first, object second)
    {
        document.ClearSelection2(true);
        try
        {
            return view.SelectEntity(first, false) && (second == null || view.SelectEntity(second, true))
                && DrawingSheetLayout.PlaceNativeAnnotation(document,()=>drawing.InsertCenterLine2()) != null;
        }
        catch (COMException error) { RecordNativeAnnotation("中心线", view, error); return false; }
        finally { document.ClearSelection2(true); }
    }

    private static bool MirrorProfile(ViewGeometry geometry,DrawingBounds body,bool horizontal)
    {
        if (!body.Valid || geometry.HasUnverifiedCurves || geometry.Lines.Count < 4 || geometry.Lines.Count > 150) return false;
        var mirrored = geometry.Lines.All(line => geometry.Lines.Any(other =>
            line.MatchesMirror(other, body, horizontal)));
        if (!mirrored || !geometry.Arcs.All(arc => geometry.Arcs.Any(other => arc.MatchesMirror(other, body, horizontal))) ||
            !geometry.Circles.All(circle => geometry.Circles.Any(other =>
            EquivalentValue(other.Diameter, circle.Diameter) &&
            Close(other.X, horizontal ? circle.X : 2 * body.X - circle.X) &&
            Close(other.Y, horizontal ? 2 * body.Y - circle.Y : circle.Y)))) return false;

        return geometry.Lines.Where(line => line.Aligned(horizontal)).Any(near =>
            geometry.Lines.Any(far => near.MatchesMirror(far, body, horizontal) &&
                (horizontal ? Math.Abs(near.Start[1] - far.Start[1]) : Math.Abs(near.Start[0] - far.Start[0])) > EntityTolerance));
    }

    // D263 只在没有独立定位基准且内外两侧真实镜像时采用对称表达。
    private bool EnsureMirrorDatum(ViewGeometry g,bool horizontal,double low,double high,List<string> findings)
    {
        var body=g.Bounds.Inset(g.Border);
        var center=horizontal?body.X:body.Y;
        if(!body.Valid || !DrawingAnnotationRules.CenteredFeatureSpan(horizontal?body.Left:body.Bottom,
            horizontal?body.Right:body.Top,low,high,g.Scale*DrawingAnnotationRules.StationTolerance) ||
            DesignOrigin(g)!=null || !MirrorProfile(g,body,!horizontal)) return false;
        if(HasFullAxis(g.View,!horizontal,center)) return true;
        if(audit==null && InsertFullViewCenterline(g,!horizontal,center) && HasFullAxis(g.View,!horizontal,center))
            return true;
        var issue=g.View.GetName2()+" · D263 请核对对称中心线或独立定位尺寸，保留加工基准。";
        if(!findings.Contains(issue)) findings.Add(issue);
        return false;
    }

    private void AddProjectedEdge(ViewGeometry geometry, IEdge edge, MathTransform component, MathTransform view)
    {
        // 已由 ReadGeometry 调用 GetCurve 并确认直边。一次读取两个真实端点，避免为每条直边再跨进程两次。
        double[] start,end;
        double[] p=null;
        try { p=edge.GetCurveParams2() as double[]; }
        catch(System.Runtime.InteropServices.COMException) { /* 旧接口不适用时从原生参数对象读取。 */ }
        if(p!=null && DrawingAnnotationRules.LineCoordinates(p))
        {
            start=new[]{p[0],p[1],p[2]};
            end=new[]{p[3],p[4],p[5]};
        }
        else
        {
            var segment=edge.GetCurveParams3();
            start=segment?.StartPoint as double[];
            end=segment?.EndPoint as double[];
        }
        var first = Project(start, component, view);
        var last = Project(end, component, view);
        if (first != null && last != null)
            geometry.Lines.Add(new ProjectedEdge(edge, first, last));
    }

    private static bool Close(double a, double b) => Math.Abs(a - b) <= EntityTolerance;

    private readonly struct ProjectedEdge
    {
        internal ProjectedEdge(object entity, double[] start, double[] end)
        { Entity = entity; Start = start; End = end; }
        internal object Entity { get; }
        internal double[] Start { get; }
        internal double[] End { get; }
        internal double Dx => Math.Abs(End[0] - Start[0]);
        internal double Dy => Math.Abs(End[1] - Start[1]);
        internal double Length => Math.Sqrt(Dx * Dx + Dy * Dy);
        internal bool Aligned(bool horizontal) => horizontal ? Dy <= EntityTolerance : Dx <= EntityTolerance;
        internal bool OnBorder(DrawingBounds box, bool horizontal) =>
            horizontal ? Close(Start[1], box.Top) || Close(Start[1], box.Bottom) : Close(Start[0], box.Left) || Close(Start[0], box.Right);
        internal bool Touches(ProjectedEdge edge) =>
            SamePoint(Start, edge.Start) || SamePoint(Start, edge.End) || SamePoint(End, edge.Start) || SamePoint(End, edge.End);
        internal bool MatchesMirror(ProjectedEdge other, DrawingBounds body, bool horizontal)
        {
            double[] Mirror(double[] point) => new[] { horizontal ? point[0] : 2 * body.X - point[0],
                horizontal ? 2 * body.Y - point[1] : point[1] };
            var first = Mirror(Start);
            var second = Mirror(End);
            return SamePoint(first, other.Start) && SamePoint(second, other.End) ||
                SamePoint(first, other.End) && SamePoint(second, other.Start);
        }
        internal static bool SamePoint(double[] first, double[] second) => Close(first[0], second[0]) && Close(first[1], second[1]);
    }

    private static void RecordNativeAnnotation(string phase, IView view, COMException error) =>
        PluginDiagnosticLog.Record("工程图" + phase, view.GetName2() + " · " + error);
}
