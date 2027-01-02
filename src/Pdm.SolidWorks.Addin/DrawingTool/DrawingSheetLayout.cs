using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal readonly struct DrawingBounds
{
    internal DrawingBounds(double left, double bottom, double right, double top)
    { Left = left; Bottom = bottom; Right = right; Top = top; }

    internal double Left { get; }
    internal double Bottom { get; }
    internal double Right { get; }
    internal double Top { get; }
    internal double Width => Right - Left;
    internal double Height => Top - Bottom;
    internal double X => (Left + Right) / 2;
    internal double Y => (Bottom + Top) / 2;
    internal bool Valid => Width > 0 && Height > 0;

    internal static DrawingBounds Read(IView view) =>
        view.GetOutline() is double[] values && values.Length >= 4
            ? new DrawingBounds(values[0], values[1], values[2], values[3])
            : default;

    internal static DrawingBounds Projection(IView view,double border) => Projection(view,border,out _);

    internal static DrawingBounds Projection(IView view,double border,out DrawingBounds solid)
    {
        solid=default;
        var raw=Read(view);
        if (!raw.Valid || !(border>0) || view.IsBroken() || view.Type is (int)swDrawingViewTypes_e.swDrawingSectionView
            or (int)swDrawingViewTypes_e.swDrawingDetailView or (int)swDrawingViewTypes_e.swDrawingAuxiliaryView ||
            view.IsFlatPatternView() || !DrawingToolProtocol.IsPart(view.GetReferencedModelName())) return raw;
        var matrix=view.ModelToViewTransform?.ArrayData as double[];
        if (!DrawingDimensioner.SolidExtent(view,matrix,0,out var x0,out var x1) ||
            !DrawingDimensioner.SolidExtent(view,matrix,1,out var y0,out var y1)) return raw;
        solid=new DrawingBounds(x0,y0,x1,y1);
        var scale=view.ScaleDecimal;
        var box=raw.Inset(border);
        var trimX=DrawingAnnotationRules.ExcessOutline(box.Left,box.Right,x0,x1,scale);
        var trimY=DrawingAnnotationRules.ExcessOutline(box.Bottom,box.Top,y0,y1,scale);
        if (!trimX && !trimY) return raw;
        return new DrawingBounds(trimX?x0-border:raw.Left,trimY?y0-border:raw.Bottom,
            trimX?x1+border:raw.Right,trimY?y1+border:raw.Top);
    }

    internal bool Contains(DrawingBounds item, double tolerance) =>
        item.Left >= Left - tolerance && item.Bottom >= Bottom - tolerance
            && item.Right <= Right + tolerance && item.Top <= Top + tolerance;

    internal bool Intersects(DrawingBounds item, double tolerance) =>
        Math.Min(Right, item.Right) - Math.Max(Left, item.Left) > tolerance
            && Math.Min(Top, item.Top) - Math.Max(Bottom, item.Bottom) > tolerance;

    internal DrawingBounds Offset(double x, double y) => new DrawingBounds(Left + x, Bottom + y, Right + x, Top + y);
    internal DrawingBounds Inset(double distance) => new DrawingBounds(Left + distance, Bottom + distance, Right - distance, Top - distance);
    internal DrawingBounds Union(DrawingBounds other) => Valid
        ? new DrawingBounds(Math.Min(Left, other.Left), Math.Min(Bottom, other.Bottom), Math.Max(Right, other.Right), Math.Max(Top, other.Top))
        : other;
    internal double HorizontalClearance(DrawingBounds other) => Math.Max(other.Left - Right, Left - other.Right);
    internal double VerticalClearance(DrawingBounds other) => Math.Max(other.Bottom - Top, Bottom - other.Top);

    internal bool Contains(double x, double y) =>
        x >= Left && x <= Right && y >= Bottom && y <= Top;
}

// 只用于同一轮只读投影核对。配置、角度、比例、位置或重建发生变化后不得继续使用。
internal sealed class DrawingProjectionRead
{
    private readonly Dictionary<IView,double[]> positions = new();
    private readonly Dictionary<IView,IView> parents = new();

    internal double[] Position(IView view)
    {
        if (positions.TryGetValue(view, out var value)) return value;
        value = view.Position as double[];
        if (value?.Length >= 2) positions.Add(view, value);
        return value;
    }

    internal IView Parent(IView view)
    {
        if (parents.TryGetValue(view, out var value)) return value;
        value = view.GetBaseView() as IView;
        if (value != null) parents.Add(view, value);
        return value;
    }
}

internal sealed class DrawingOrthographicViews
{
    internal DrawingOrthographicViews(IView front, IView top, IView side, bool sideOnRight,bool above)
    { Front = front; Top = top; Side = side; SideOnRight = sideOnRight; Above = above; }
    internal bool Above { get; }

    internal IView Front { get; }
    internal IView Top { get; }
    internal IView Side { get; }
    internal bool SideOnRight { get; }

    internal static DrawingOrthographicViews Identify(IView[] views, DrawingProjectionRead read = null)
    {
        if (views.Length != 3) return null;

        // SOLIDWORKS creates the front view first. For a predefined group, prefer
        // the native parent recorded on both projected views.
        read ??= new DrawingProjectionRead();
        var parents = views.Select(read.Parent).ToArray();
        var front = views.FirstOrDefault(view => parents.Count(parent => SameView(parent, view)) == 2) ?? views[0];
        var center = read.Position(front);
        if (center?.Length < 2 || center == null) return null;

        IView top = null;
        IView side = null;
        var sideOnRight = false;
        foreach (var view in views.Where(view => !SameView(view, front)))
        {
            var point = read.Position(view);
            if (point == null || point.Length < 2) return null;
            var dx = Math.Abs(point[0] - center[0]);
            var dy = Math.Abs(point[1] - center[1]);
            if (dy > dx && top == null) top = view;
            else if (dx > dy && side == null)
            {
                side = view;
                sideOnRight = point[0] > center[0];
            }
        }
        return top == null || side == null ? null : new DrawingOrthographicViews(front, top, side, sideOnRight,
            read.Position(top)[1]>center[1]);
    }

    private static bool SameView(IView left, IView right) => left != null && right != null
        && (ReferenceEquals(left, right) || string.Equals(left.GetName2(), right.GetName2(), StringComparison.Ordinal));
}

internal static partial class DrawingSheetLayout
{
    internal const double MinimumViewGap = 0.022;
    // 上限与复杂度档位由 LayoutDemand.ProjectionGap 统一给出。
    private const double DimensionSpace = 0.009;
    // SOLIDWORKS includes a view border on each side of GetOutline.
    internal static double ViewBorder(double width, double height) => Math.Min(width, height) * 0.02;

    internal static DrawingBounds ReferenceBounds(IView view,double border)
    {
        var m=view.ModelToViewTransform?.ArrayData as double[];
        if(DrawingDimensioner.SolidExtent(view,m,0,out var x0,out var x1) &&
           DrawingDimensioner.SolidExtent(view,m,1,out var y0,out var y1)) return new DrawingBounds(x0,y0,x1,y1);
        return DrawingBounds.Read(view).Inset(border);
    }

    internal static bool Isometric(IView view)
    {
        var name = view.GetOrientationName();
        return string.Equals(name, "*Isometric", StringComparison.OrdinalIgnoreCase)
            || (view.Type==(int)swDrawingViewTypes_e.swDrawingProjectedView &&
                DrawingAnnotationRules.IsIsometric(view.ModelToViewTransform?.ArrayData as double[]))
            || name == "*等轴测" || name == "*等軸測";
    }

    internal static DrawingBounds ReadTitleBlock(ISheet sheet, INote[] sheetNotes, double width, double height)
    {
        var title = sheet?.TitleBlock as ITitleBlock;
        if (title != null)
        {
            double x1 = 0, y1 = 0, x2 = 0, y2 = 0;
            title.GetExtents(ref x1, ref y1, ref x2, ref y2);
            var bounds = new DrawingBounds(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
            if (bounds.Valid) return bounds;
        }

        // The company format has a sketched title block, rather than an
        // ITitleBlock feature. Recognize its lower-right technical note.
        foreach (var note in sheetNotes)
        {
            if (!(note.GetText() ?? string.Empty).Contains("技术要求")) continue;
            if (note.GetAnnotation() is IAnnotation annotation &&
                annotation.GetPosition() is double[] p && p.Length >= 2 && p[0] > width / 2 && p[1] < height * 0.32)
                return new DrawingBounds(width * 0.50, height * 0.02, width * 0.98, Math.Max(height * 0.19, p[1]));
        }
        return default;
    }

    internal static DrawingBounds WorkingArea(double width, double height, DrawingBounds title)
    {
        if (width <= 0 || height <= 0) return default;
        var bottom = height * 0.24;
        if (title.Valid && title.Bottom < height * 0.32) bottom = Math.Max(bottom, title.Top + DimensionSpace);
        return new DrawingBounds(width * 0.095, bottom, width * 0.965, height * 0.86);
    }

    internal static bool ParentAligned(IView view) =>
        (view.GetAlignment() & (int)swViewAlignment_e.swViewAligned)!=0;

    [ThreadStatic] internal static Action VerifyPlacementInput;
    [ThreadStatic] internal static Action<IModelDoc2> VerifyPlacementDocument;

    internal static T PlaceNativeView<T>(IModelDoc2 document,Func<T> place,
        [System.Runtime.CompilerServices.CallerMemberName] string operation=null)
    {
        using var trace = DrawingBatchObservation.During("原生视图 · " + operation);
        var clock=System.Diagnostics.Stopwatch.StartNew();
        PluginDiagnosticLog.Record("工程图原生视图开始",operation);
        VerifyPlacementInput?.Invoke();
        VerifyPlacementDocument?.Invoke(document);
        try { return place(); }
        finally
        {
            var native=clock.ElapsedMilliseconds;
            try { FinishPlacement(document); }
            finally
            {
                PluginDiagnosticLog.Record("工程图原生视图耗时",operation+" · 创建 "+native+
                    " 毫秒 · 退出放置 "+(clock.ElapsedMilliseconds-native)+" 毫秒");
            }
        }
    }

    internal static T PlaceNativeAnnotation<T>(IModelDoc2 document,Func<T> place,string description=null)
    {
        using var trace = DrawingBatchObservation.During(description ?? "创建原生标注");
        VerifyPlacementInput?.Invoke();
        VerifyPlacementDocument?.Invoke(document);
        var clock=System.Diagnostics.Stopwatch.StartNew();
        if(description!=null) PluginDiagnosticLog.Record("工程图原生标注开始",description);
        try { return place(); }
        finally
        {
            var native=clock.ElapsedMilliseconds;
            try { FinishPlacement(document); }
            finally
            {
                if(description!=null || native>=1000)
                    PluginDiagnosticLog.Record("工程图原生标注耗时",(description??"自动标注")+
                        " · 创建 "+native+" 毫秒 · 退出放置 "+(clock.ElapsedMilliseconds-native)+" 毫秒");
            }
        }
    }

    internal static void PlaceNativeAnnotation(IModelDoc2 document,Action place,string description=null) =>
        PlaceNativeAnnotation(document,()=>{place();return true;},description);

    // 调用前保留已核实的父视图和剖切草图。完成或失败时结束放置并清理本次选择集。
    internal static void FinishPlacement(IModelDoc2 document)
    {
        using var trace = DrawingBatchObservation.During("退出本次放置");
        VerifyPlacementDocument?.Invoke(document);
        try { document.SetPickMode(); }
        finally
        {
            try { ClearPlacementSelection(document); }
            finally { VerifyPlacementInput?.Invoke(); }
        }
    }

    // 不重复触发空选择集的清除事件。无法读取选择状态时仍沿用原清理。
    internal static void ClearPlacementSelection(IModelDoc2 document)
    {
        try
        {
            if (document.SelectionManager is ISelectionMgr selection && selection.GetSelectedObjectCount2(-1) == 0) return;
        }
        catch (System.Runtime.InteropServices.COMException ex) when (!DrawingAnnotationRules.IsDraftDisconnect(ex.HResult)) { }
        document.ClearSelection2(true);
    }

    internal static bool ActivateForPlacement(IDrawingDoc drawing, IView target)
    {
        using var trace = DrawingBatchObservation.During("核对放置视图");
        if (target == null) return false;
        try
        {
            if (ReferenceEquals(drawing.ActiveDrawingView, target)) return true;
        }
        catch (System.Runtime.InteropServices.COMException ex) when (!DrawingAnnotationRules.IsDraftDisconnect(ex.HResult)) { }
        return drawing.ActivateView(target.GetName2());
    }

    internal static IView Project(IModelDoc2 document,IDrawingDoc drawing,IView parent,double x,double y,bool unaligned=false)
    {
        using var trace = DrawingBatchObservation.During("选择投影母视图");
        var alreadySelected=false;
        try
        {
            // 不能复用“同一视图内的边”或带标记的选择，必须直接选中了唯一的母视图。
            alreadySelected=document.SelectionManager is ISelectionMgr existing &&
                existing.GetSelectedObjectCount2(-1)==1 && existing.GetSelectedObjectMark(1)==0 &&
                ReferenceEquals(existing.GetSelectedObject6(1,-1),parent);
        }
        catch (System.Runtime.InteropServices.COMException ex) when (!DrawingAnnotationRules.IsDraftDisconnect(ex.HResult)) { }
        if(!alreadySelected)
        {
            ClearPlacementSelection(document);
            if(!document.Extension.SelectByID2(parent.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0)) return null;
        }
        if (document.SelectionManager is not ISelectionMgr selected || selected.GetSelectedObjectCount2(-1)!=1 ||
            !(ReferenceEquals(selected.GetSelectedObject6(1,-1),parent) ||
              ReferenceEquals(selected.GetSelectedObjectsDrawingView2(1,-1),parent)))
        {
            document.ClearSelection2(true);
            return null;
        }
        var child=PlaceNativeView(document,()=>drawing.CreateUnfoldedViewAt3(x,y,0,unaligned)) as IView;
        if(child!=null && !unaligned && !ParentAligned(child)) child.UseDefaultAlignment();
        return child;
    }

    // F07～F14 也复核两视图、四视图和带有其他补图的图页，不依赖恰好三个正投影。
    internal static void CheckFamily(IView[] views,List<(IView View,DrawingBounds Bounds)> outlines,IView front,
        bool firstAngle,double border,string page,List<string> findings)
    {
        var main=outlines.FirstOrDefault(o=>ReferenceEquals(o.View,front)).Bounds.Inset(border);
        foreach(var item in outlines)
        {
            var v=item.View;
            if(ReferenceEquals(v,front)) continue;
            if(Isometric(v))
            {
                var box=ReferenceBounds(v,border);
                if(main.Valid && box.Valid && DrawingAnnotationRules.OversizedIsometric(Math.Max(main.Width,main.Height),
                    Math.Max(box.Width,box.Height))) findings.Add(page+" · "+DrawingAnnotationRules.OversizedReference);
                continue;
            }
            var type=(swDrawingViewTypes_e)v.Type;
            var oblique=type==swDrawingViewTypes_e.swDrawingAuxiliaryView;
            if(!oblique && type!=swDrawingViewTypes_e.swDrawingProjectedView && !DrawingDimensioner.Auxiliary(v))
            {
                // 同一模型的独立标准正投影也须核对。任意角度、局部及跨配置视图不强行配对。
                if(front==null || type!=swDrawingViewTypes_e.swDrawingNamedView || v.IsCropped() || v.IsBroken() ||
                    !string.Equals(front.ReferencedConfiguration,v.ReferencedConfiguration,StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(front.GetReferencedModelName(),v.GetReferencedModelName(),StringComparison.OrdinalIgnoreCase) ||
                    v.ModelToViewTransform?.ArrayData is not double[] m || m.Length<9 ||
                    DrawingAnnotationRules.ProjectionRay(front.ModelToViewTransform?.ArrayData as double[],new[]{m[2],m[5],m[8]},firstAngle)==0) continue;
            }
            var parent=v.GetBaseView() as IView;
            if(parent==null || !views.Contains(parent) || !ParentAligned(v) ||
               !string.Equals(parent.ReferencedConfiguration,v.ReferencedConfiguration,StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(parent.GetReferencedModelName(),v.GetReferencedModelName(),StringComparison.OrdinalIgnoreCase) ||
               (!oblique && !v.IsCropped() && !v.IsBroken() && !DrawingAnnotationRules.ProjectionMatches(
                   parent.ModelToViewTransform?.ArrayData as double[],v.ModelToViewTransform?.ArrayData as double[],firstAngle)))
                findings.Add(page+" · "+v.GetName2()+" · "+(oblique ? DrawingAnnotationRules.SlopingViewFinding:DrawingAnnotationRules.AlignmentFinding));
        }
    }

    private static bool FollowsParent(IView view) =>
        (swDrawingViewTypes_e)view.Type is swDrawingViewTypes_e.swDrawingProjectedView or swDrawingViewTypes_e.swDrawingSectionView
            or swDrawingViewTypes_e.swDrawingAuxiliaryView
        && view.GetBaseView() is IView parent
        && parent.Type != (int)swDrawingViewTypes_e.swDrawingDetailView;

    internal static bool RequiresScale(IView view) => DrawingAnnotationRules.NeedsScaleLink(
        view.Type == (int)swDrawingViewTypes_e.swDrawingDetailView, Isometric(view));

    internal static void LinkScale(IView view)
    {
        if (FollowsParent(view))
        {
            if (view.UseParentScale) return;
            view.UseParentScale = true;
            if (view.UseParentScale) return;
        }
        if (view.UseSheetScale != 1) view.UseSheetScale = 1;
    }

    internal static bool HasLinkedScale(IView view)
    {
        var visited=new HashSet<IView>();
        while(view!=null && visited.Add(view))
        {
            if(view.UseSheetScale==1) return true;
            if(!view.UseParentScale) return false;
            view=view.GetBaseView() as IView;
        }
        return false;
    }

    // SW 2022 的 SetScale 会以图幅枚举重新套用内置格式，即使 GetTemplateName 指向公司图框。
    internal static bool SetSheetScale(ISheet sheet, double numerator, double denominator, double[] properties=null)
    {
        var p=properties ?? sheet.GetProperties2() as double[];
        if (DrawingAnnotationRules.SameSheetScale(p,numerator,denominator)) return true;
        if (p==null || p.Length<8) return false;
        if (p[1]==(int)swDwgTemplates_e.swDwgTemplateNone && string.IsNullOrWhiteSpace(sheet.GetTemplateName()))
            return sheet.SetScale(numerator,denominator,false,false);
        sheet.SetProperties2((int)p[0],(int)swDwgTemplates_e.swDwgTemplateCustom,
            numerator,denominator,p[4]!=0,p[5],p[6],p[7]!=0);
        return DrawingAnnotationRules.SameSheetScale(sheet.GetProperties2() as double[],numerator,denominator);
    }

    internal static void SetExplicitScale(ISheet sheet, string scale, double[] template)
    {
        if (DrawingAnnotationRules.IsAutomaticScale(scale)) return;
        // SW 插入首个模型视图时可能重新选择比例，按模板应采用插入前的图页值。
        if (DrawingAnnotationRules.UseTemplateScale(scale))
        {
            if(template==null || template.Length<4 || !(template[2]>0) || !(template[3]>0))
                throw new DrawingToolException("未能读取原模板比例，请核对模板或明确选择图纸比例。");
            var current=sheet.GetProperties2() as double[];
            if(!DrawingAnnotationRules.SameSheetScale(current,template[2],template[3]) &&
                !SetSheetScale(sheet,template[2],template[3],current))
                throw new DrawingToolException("未能恢复模板指定的图纸比例，请核对图页设置。");
            return;
        }
        var value = scale.Split(':');
        if (value.Length != 2 || !double.TryParse(value[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var numerator)
            || !double.TryParse(value[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var denominator)
            || numerator <= 0 || denominator <= 0)
            throw new DrawingToolException("无法应用所选图纸比例。");
        if (!SetSheetScale(sheet,numerator,denominator))
            throw new DrawingToolException("无法应用所选图纸比例。");
    }

    internal static void Apply(IModelDoc2 document, ISheet sheet, DrawingOrthographicViews group, IView iso,
        DrawingBounds area, DrawingBounds title, double width, double height, bool firstAngle, bool fitScale, List<string> findings,
        DrawingAnnotationRules.MainOrientation plan, DrawingBounds frame,Func<IView,int> visibleDimensions=null,
        DrawingBounds[] reserved=null)
    {
        if (group == null || !area.Valid)
        {
            findings.Add("未能识别可自动排版的三视图或图页可用区域，请核对工程图模板。");
            return;
        }

        var margin=ViewBorder(width,height);
        DrawingBounds Measure(IView v)=>DrawingBounds.Projection(v,margin);
        const double gap = MinimumViewGap;
        var features=plan?.LayoutFeatures() ?? (0,0,0,false);
        var counts=new[]{group.Front,group.Side,group.Top}.Select(v=>Math.Max(0,visibleDimensions?.Invoke(v)??v.GetDisplayDimensionCount())).ToArray();
        // 先估算三张正投影相对侧负荷。外框留白与实体轮廓间距单独计算，预估仅用于试排。
        (int Left,int Right,int Bottom,int Top) SideLoad(IView view)
        {
            if(plan==null || view.ModelToViewTransform?.ArrayData is not double[] matrix) return default;
            return plan.SideDemand(DrawingAnnotationRules.ViewAxis(matrix,2),DrawingAnnotationRules.ViewAxis(matrix,0),
                DrawingAnnotationRules.ViewAxis(matrix,1));
        }
        var f=SideLoad(group.Front);
        var t=SideLoad(group.Top);
        var s=SideLoad(group.Side);
        var across=group.SideOnRight?f.Right+s.Left:f.Left+s.Right;
        var between=group.Above?f.Top+t.Bottom:f.Bottom+t.Top;
        var demand=new DrawingAnnotationRules.LayoutDemand(counts.Sum(),features.Item1,features.Item2,features.Item3,
            crowdedSide:Math.Max(across,between),local:features.Item4);
        double Clearance(int load)=>load==0 ? DimensionSpace :
            Math.Max(DimensionSpace,DrawingAnnotationRules.LocationOffset(
                Math.Min(load,demand.Band+1),DrawingAnnotationRules.FirstDimensionOffset,margin));
        area=Constrain(area,frame);
        var primary = iso == null ? area : new DrawingBounds(area.Left, area.Bottom, area.Left + area.Width * 0.73, area.Top);
        var leftOfTitle = title.Valid ? title.Left : width * 0.5;
        var tall = Constrain(new DrawingBounds(area.Left, height * 0.08, Math.Min(primary.Right, leftOfTitle - DimensionSpace), height * 0.91),frame);
        var front = Measure(group.Front);
        var top = Measure(group.Top);
        var side = Measure(group.Side);
        if (!front.Valid || !top.Valid || !side.Valid)
        {
            findings.Add("未能测得三个正投影视图的边界，请手动核对布局。");
            return;
        }

        // 模板已有视图保留原布局约束。自动新增的参考图不参与主比例求解。
        var isoBounds = iso == null ? default : Measure(iso);
        var border = ViewBorder(width, height) * 2;
        if (fitScale)
        {
            var outlineWidth = Math.Max(UnitSize(front.Width, group.Front.ScaleDecimal, border),
                UnitSize(top.Width, group.Top.ScaleDecimal, border)) + UnitSize(side.Width, group.Side.ScaleDecimal, border);
            var outlineHeight = Math.Max(UnitSize(front.Height, group.Front.ScaleDecimal, border),
                UnitSize(side.Height, group.Side.ScaleDecimal, border)) + UnitSize(top.Height, group.Top.ScaleDecimal, border);
            var plateSpace=DrawingAnnotationRules.PlateSpace(f,t,s,group.SideOnRight,group.Above);
            double Limit(DrawingBounds box)
            {
                var ordinary=FitLimit(box,outlineWidth,outlineHeight,gap,border);
                if(plan?.LongPlate!=true || !box.Valid) return ordinary;
                var available=Math.Min((box.Width-plateSpace.X-2*border)/outlineWidth,
                    (box.Height-plateSpace.Y-2*border)/outlineHeight);
                var trial=DrawingAnnotationRules.FitScale(Math.Min(available,ordinary));
                if(trial.Denominator<=0) return ordinary;
                var scaleFactor=trial.Numerator/trial.Denominator;
                return demand.Small(Math.Max(outlineWidth,outlineHeight)*scaleFactor,
                    Math.Min(front.Width,front.Height)*scaleFactor/group.Front.ScaleDecimal)?ordinary:Math.Min(available,ordinary);
            }
            var limit = Limit(area);
            var tallLimit = Limit(tall);
            var length=Math.Max(UnitSize(front.Width,group.Front.ScaleDecimal,border),
                UnitSize(front.Height,group.Front.ScaleDecimal,border));
            (double Numerator,double Denominator) Pick(double available,DrawingBounds region) =>
                demand.Choose(available,length,outlineWidth,outlineHeight,region.Width,region.Height,gap+2*(DimensionSpace+border),
                    UnitSize(Math.Min(front.Width,front.Height),group.Front.ScaleDecimal,border));
            var scale=Pick(limit,area);
            if(tallLimit>limit)
            {
                var alternative=Pick(tallLimit,tall);
                if(alternative.Denominator>0 && alternative.Numerator/alternative.Denominator>limit)
                    scale=alternative;
            }
            // 第一角法的下投影可利用标题栏左上方留白。侧向及轴测仍保留原工作区。
            if (firstAngle && !group.Above && group.SideOnRight && title.Valid && scale.Denominator>0)
            {
                var extra=Constrain(new DrawingBounds(area.Left,height*.08,area.Right,area.Top),frame);
                var room=Limit(extra);
                var trial=Pick(room,extra);
                var ratio=trial.Denominator>0 ? trial.Numerator/trial.Denominator : 0;
                var current=scale.Numerator/scale.Denominator;
                var right=area.Right;
                var sideReserve=gap+border+DimensionSpace+UnitSize(side.Width,group.Side.ScaleDecimal,border)*ratio;
                var required=outlineWidth*ratio+gap+2*(DimensionSpace+border);
                right=DrawingAnnotationRules.ProjectionColumnRight(area.Left,right,required,sideReserve,title.Left);
                var lowerRight=right-sideReserve;
                if (ratio>current && lowerRight<title.Left && right-area.Left>=required)
                {
                    // 孔位可能集中在俯视或侧视投影。只在较大比例确实能放入时按需读可见边数。
                    int EdgeCount(IView v)=>(v.GetVisibleComponents() as object[] ?? Array.Empty<object>()).OfType<Component2>()
                        .Sum(c=>v.GetVisibleEntityCount2(c,(int)swViewEntityType_e.swViewEntityType_Edge));
                    var edges=EdgeCount(group.Front);
                    if(edges<DrawingAnnotationRules.DenseEdgeThreshold) edges=Math.Max(edges,EdgeCount(group.Top));
                    if(edges<DrawingAnnotationRules.DenseEdgeThreshold) edges=Math.Max(edges,EdgeCount(group.Side));
                    if (DrawingAnnotationRules.DenseProjection(edges,current,ratio,lowerRight,title.Left))
                    {
                        primary=new DrawingBounds(area.Left,extra.Bottom,right,area.Top);
                        limit=room;
                        scale=trial;
                        PluginDiagnosticLog.Record("工程图密集主视图","可见边 "+edges+" · 自动比例 "+trial.Numerator+":"+trial.Denominator);
                    }
                }
            }
            if(title.Valid && frame.Valid && scale.Denominator>0 && plan!=null)
            {
                var chosen=scale.Numerator/scale.Denominator;
                var span=UnitSize(top.Width,group.Top.ScaleDecimal,border)*chosen;
                if(DrawingAnnotationRules.NeedsRailReserve(outlineHeight*chosen,span,length*chosen,
                    frame.Top-title.Top-DrawingAnnotationRules.LayoutTitleGap,
                    title.Left-frame.Left-DrawingAnnotationRules.LayoutTitleGap,features.Item1,features.Item2,features.Item4))
                {
                    var smaller=DrawingAnnotationRules.FitScale(chosen-1e-7);
                    if(smaller.Denominator>0 && length*smaller.Numerator/smaller.Denominator>=demand.Target.Readable)
                        scale=smaller;
                }
            }
            // MR06 仅在自动比例且图幅一致时参考同批已完成件，不突破净空、可读范围或既定降档。
            if(plan!=null && plan.PairScale>0 && scale.Denominator>0 && plan.PairScale<=scale.Numerator/scale.Denominator &&
                plan.PairScale<=limit && !demand.Small(length*plan.PairScale,
                    UnitSize(Math.Min(front.Width,front.Height),group.Front.ScaleDecimal,border)*plan.PairScale))
            {
                var peer=DrawingAnnotationRules.PreferredScales.FirstOrDefault(s=>
                    Math.Abs(s.Numerator/s.Denominator-plan.PairScale)<1e-8);
                if(peer.Denominator>0) scale=peer;
            }
            PluginDiagnosticLog.Record("工程图布局初排",$"导入 {counts.Sum()} · 孔位 {features.Item1} · 面 {features.Item3} · 档 {demand.Band+1} · 比例 {scale.Numerator}:{scale.Denominator}");
            if (scale.Denominator > 0 && scale.Numerator / scale.Denominator > limit) primary = tall;
            var properties=sheet.GetProperties2() as double[];
            if (scale.Denominator == 0) findings.Add(DrawingAnnotationRules.AutomaticScaleFinding);
            else if (!DrawingAnnotationRules.SameSheetScale(properties,scale.Numerator,scale.Denominator))
            {
                if (!SetSheetScale(sheet,scale.Numerator,scale.Denominator,properties))
                    findings.Add(DrawingAnnotationRules.AutomaticScaleFinding);
                else
                {
                    RefreshPlacement(document);
                    front = Measure(group.Front);
                    top = Measure(group.Top);
                    side = Measure(group.Side);
                }
            }
        }

        if (isoBounds.Valid && primary.Bottom == area.Bottom)
        {
            isoBounds = Measure(iso);
            var split = area.Right - isoBounds.Width - 2*DimensionSpace;
            var need = Math.Max(front.Width,top.Width) + side.Width + gap + 2*DimensionSpace;
            primary = new DrawingBounds(area.Left,area.Bottom,Math.Min(split,Math.Max(primary.Right,area.Left+need)),area.Top);
        }
        var mainWidth = Math.Max(front.Width, top.Width);
        var mainHeight = Math.Max(front.Height, side.Height);
        var neededWidth = mainWidth + side.Width + gap + DimensionSpace * 2;
        var neededHeight = mainHeight + top.Height + gap + DimensionSpace * 2;
        if ((neededWidth > primary.Width || neededHeight > primary.Height) && neededWidth <= tall.Width && neededHeight <= tall.Height)
            primary = tall;
        if (neededWidth > primary.Width || neededHeight > primary.Height)
        {
            var finding = fitScale ? DrawingAnnotationRules.AutomaticScaleFinding : DrawingAnnotationRules.FixedScaleFinding;
            if (!findings.Contains(finding)) findings.Add(finding);
            return;
        }

        double Corridor(int count,bool along,double spare)
        {
            var desired=Math.Max(demand.ProjectionGap(along),Clearance(count)+DimensionSpace);
            var occupancy=new DrawingAnnotationRules.LayoutDemand(count,0,0,0,crowdedSide:count);
            var baseGap=new DrawingAnnotationRules.LayoutDemand(0,0,0,0).ProjectionGap(along);
            return Math.Min(desired+occupancy.ProjectionGap(along)-baseGap,gap+spare*.5);
        }
        var horizontalGap=Corridor(across,mainWidth>mainHeight,primary.Width-neededWidth);
        var verticalGap=Corridor(between,mainHeight>=mainWidth,primary.Height-neededHeight);
        var sideDirection = group.SideOnRight ? 1 : -1;
        var topDirection = group.Above ? 1 : -1;
        var x = primary.X - sideDirection * (side.Width + horizontalGap) / 2;
        var y = primary.Y - topDirection * (top.Height + verticalGap) / 2;
        // F09/F13 反面特征只影响留白分布，主比例和主视方向不变。
        if(plan!=null && plan.Difference(group.Front.ModelToViewTransform?.ArrayData as double[])==null)
        {
            if(plan.RequiresReverse(-plan.SideFace))
                x=DrawingAnnotationRules.ReserveOpposite(x,primary.Left,primary.Right,mainWidth,side.Width,gap,-sideDirection);
            if(plan.RequiresReverse(-plan.VerticalFace))
            {
                var low=height*.08;
                var high=height*.87-DimensionSpace;
                var balanced=DrawingAnnotationRules.ReserveOpposite(y,low,high,mainHeight,top.Height,gap,-topDirection);
                var leftLimit=primary.Left+mainWidth/2+(group.SideOnRight && !plan.RequiresReverse(-plan.SideFace)?0:side.Width+gap);
                if(title.Valid && balanced-mainHeight/2-verticalGap-top.Height<title.Top+DimensionSpace)
                {
                    var shift=DrawingAnnotationRules.TitleSafeColumn(leftLimit,title.Left,top.Width,DimensionSpace);
                    if(shift.HasValue) x=Math.Min(x,shift.Value);
                    else if(x+top.Width/2>title.Left-DimensionSpace) balanced=y;
                }
                if(balanced!=y)
                {
                    y=balanced;
                    if(title.Valid && x+top.Width/2>title.Left-DimensionSpace)
                        low=Math.Max(low,title.Top+DimensionSpace);
                    verticalGap=DrawingAnnotationRules.RetainProjectionGap(y,low,high,mainHeight,top.Height,
                        gap,verticalGap,topDirection);
                }
            }
        }
        if(primary.Valid)
        {
            // 在移位前为每一侧的尺寸和引线留纸面空间，三视图作为一个对齐的投影组平移。
            DrawingBounds Envelope(DrawingBounds body,double cx,double cy,(int Left,int Right,int Bottom,int Top) load)
            {
                double Rail(int count)=>Clearance(count);
                return new DrawingBounds(cx-body.Width/2-Rail(load.Left),cy-body.Height/2-Rail(load.Bottom),
                    cx+body.Width/2+Rail(load.Right),cy+body.Height/2+Rail(load.Top));
            }
            var envelopes=new[]{Envelope(front,x,y,f),
                Envelope(top,x,y+topDirection*((mainHeight+top.Height)/2+verticalGap),t),
                Envelope(side,x+sideDirection*((mainWidth+side.Width)/2+horizontalGap),y,s)};
            var groupBox=envelopes.Aggregate((a,b)=>a.Union(b));
            var obstacles=(reserved??Array.Empty<DrawingBounds>()).Concat(new[]{title}).Where(b=>b.Valid).ToArray();
            double dx=primary.X-groupBox.X,dy=primary.Y-groupBox.Y;
            var xs=new HashSet<double>{0,dx,primary.Left-groupBox.Left,primary.Right-groupBox.Right};
            var ys=new HashSet<double>{0,dy,primary.Bottom-groupBox.Bottom,primary.Top-groupBox.Top};
            foreach(var obstacle in obstacles)
            foreach(var box in envelopes)
            {
                xs.Add(obstacle.Left-box.Right-margin); xs.Add(obstacle.Right-box.Left+margin);
                ys.Add(obstacle.Bottom-box.Top-margin); ys.Add(obstacle.Top-box.Bottom+margin);
            }
            var shifts=from a in xs where groupBox.Left+a>=primary.Left && groupBox.Right+a<=primary.Right
                       from b in ys where groupBox.Bottom+b>=primary.Bottom && groupBox.Top+b<=primary.Top
                       // 下方空间有标题栏或工艺要求时，允许上沿对齐；等价方案优先整体居中。
                       let upper=primary.Top-groupBox.Top
                       let under=obstacles.Any(o=>o.Top>=primary.Bottom && o.Top<=groupBox.Bottom+dy &&
                           o.Right>groupBox.Left+a && o.Left<groupBox.Right+a)
                       orderby (a-dx)*(a-dx)+(b-(under?upper:dy))*(b-(under?upper:dy))
                       select (X:a,Y:b);
            foreach(var shift in shifts)
            {
                if(envelopes.Any(box=>obstacles.Any(o=>o.Intersects(box.Offset(shift.X,shift.Y),0)))) continue;
                x+=shift.X; y+=shift.Y;
                break;
            }
        }
        MoveCenter(group.Front, front, x, y);
        MoveCenter(group.Top, Measure(group.Top), x,
            y + topDirection * ((mainHeight + top.Height) / 2 + verticalGap));
        MoveCenter(group.Side, Measure(group.Side),
            x + sideDirection * ((mainWidth + side.Width) / 2 + horizontalGap), y);

        if (iso != null)
        {
            var isoZone = new DrawingBounds(Math.Max(primary.Right, leftOfTitle) + DimensionSpace, area.Bottom + DimensionSpace,
                area.Right - DimensionSpace, area.Top - DimensionSpace);
            var bounds = Measure(iso);
            if (isoZone.Valid && bounds.Valid)
            {
                if (bounds.Width > isoZone.Width+1e-6 || bounds.Height > isoZone.Height+1e-6)
                    findings.Add(fitScale ? DrawingAnnotationRules.AutomaticScaleFinding : DrawingAnnotationRules.FixedScaleFinding);
                MoveCenter(iso, bounds, isoZone.X, isoZone.Y);
            }
        }
        RefreshPlacement(document);
    }

    internal static bool RemoveReference(IModelDoc2 document,IView iso,bool createdHere=false)
    {
        if (iso==null || !createdHere && !Isometric(iso) || DrawingDimensioner.Dimensions(iso).Any() ||
            iso.GetNotes() is object[] notes && notes.Length!=0) return false;
        document.ClearSelection2(true);
        try
        {
            return document.Extension.SelectByID2(iso.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0) &&
                document.Extension.DeleteSelection2(0);
        }
        finally { document.ClearSelection2(true); }
    }

    private static double FitLimit(DrawingBounds area, double width, double height, double gap, double border) =>
        Math.Min((area.Width - gap - 2 * (DimensionSpace + border)) / width,
            (area.Height - gap - 2 * (DimensionSpace + border)) / height);

    private static double UnitSize(double size, double scale, double border) =>
        Math.Max(size - border, 0.001) / Math.Max(scale, 0.000001);

    // 中间调整只要求活动草稿更新已变更的特征。保存前由引擎统一执行一次完整重建。
    internal static void RefreshPlacement(IModelDoc2 document)
    {
        if (!document.EditRebuild3()) document.ForceRebuild3(false);
    }

    // 模型注解与中心线可能改变投影边界。仅校正本次新建且无依赖子视图的正投影。
    internal static void SeparateProjections(IModelDoc2 doc, DrawingOrthographicViews group, IView[] views,
        DrawingBounds title,double width,double height,bool firstAngle)
    {
        if(group==null || !views.Contains(group.Front) || !(width>0 && height>0)) return;
        var main=DrawingBounds.Read(group.Front);
        if(!main.Valid) return;
        var area=new DrawingBounds(width*.095,height*.08,width*.965,height*.86);
        Correct(group.Top,false,group.Above?1:-1);
        Correct(group.Side,true,group.SideOnRight?1:-1);
        void Correct(IView view,bool alongX,int sign)
        {
            if(!views.Contains(view)) return;
            var box=DrawingBounds.Read(view);
            if(!box.Valid || !main.Intersects(box,DrawingAnnotationRules.ViewOverlapTolerance)) return;
            if(views.Any(v=>v.GetBaseView() is IView parent && ReferenceEquals(parent,view))) return;
            var overlap=alongX ? (sign>0?main.Right-box.Left:box.Right-main.Left)
                               : (sign>0?main.Top-box.Bottom:box.Top-main.Bottom);
            var occupied=views.Where(v=>!ReferenceEquals(v,view)).Select(DrawingBounds.Read).Where(b=>b.Valid).ToArray();
            bool Free(DrawingBounds candidate) => candidate.Valid && area.Contains(candidate,0)
                && (!title.Valid || !title.Intersects(candidate,-DrawingAnnotationRules.VisualGapTolerance))
                && !occupied.Any(b=>b.Intersects(candidate,-DrawingAnnotationRules.VisualGapTolerance));
            foreach(var offset in DrawingAnnotationRules.ProjectionClearance(overlap,MinimumViewGap))
            {
                var target=box.Offset(alongX?sign*offset:0,alongX?0:sign*offset);
                if(!Free(target)) continue;
                if(view.Position is not double[] original || original.Length<2) return;
                var accepted=false;
                try
                {
                    MoveCenter(view,box,target.X,target.Y);
                    RefreshPlacement(doc);
                    var read=DrawingBounds.Read(view);
                    accepted=Free(read) && Math.Abs((alongX?read.Y-box.Y:read.X-box.X))<=DrawingAnnotationRules.VisualGapTolerance;
                    if(accepted) PluginDiagnosticLog.Record("工程图投影避让",view.GetName2()+" · 已沿投影方向移开重叠视图。");
                }
                finally
                {
                    if(!accepted) { view.Position=original; RefreshPlacement(doc); }
                }
                return;
            }
        }
    }

    internal static void MoveCenter(IView view, DrawingBounds bounds, double x, double y)
    {
        if (bounds.Valid && view.Position is double[] p && p.Length >= 2)
            view.Position = new[] { p[0] + (x - bounds.X), p[1] + (y - bounds.Y) };
    }
}
