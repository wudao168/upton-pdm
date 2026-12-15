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

    internal static DrawingBounds Projection(IView view,double border)
    {
        var raw=Read(view);
        if (!raw.Valid || !(border>0) || view.Type is (int)swDrawingViewTypes_e.swDrawingSectionView
            or (int)swDrawingViewTypes_e.swDrawingDetailView or (int)swDrawingViewTypes_e.swDrawingAuxiliaryView ||
            view.IsFlatPatternView() || !DrawingToolProtocol.IsPart(view.GetReferencedModelName())) return raw;
        var matrix=view.ModelToViewTransform?.ArrayData as double[];
        if (!DrawingDimensioner.SolidExtent(view,matrix,0,out var x0,out var x1) ||
            !DrawingDimensioner.SolidExtent(view,matrix,1,out var y0,out var y1)) return raw;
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

internal sealed class DrawingOrthographicViews
{
    internal DrawingOrthographicViews(IView front, IView top, IView side, bool sideOnRight)
    { Front = front; Top = top; Side = side; SideOnRight = sideOnRight; }

    internal IView Front { get; }
    internal IView Top { get; }
    internal IView Side { get; }
    internal bool SideOnRight { get; }

    internal static DrawingOrthographicViews Identify(IView[] views)
    {
        if (views.Length != 3) return null;

        // SOLIDWORKS creates the front view first. For a predefined group, prefer
        // the native parent recorded on both projected views.
        var parents = views.Select(view => view.GetBaseView() as IView).ToArray();
        var front = views.FirstOrDefault(view => parents.Count(parent => SameView(parent, view)) == 2) ?? views[0];
        var center = front.Position as double[];
        if (center?.Length < 2 || center == null) return null;

        IView top = null;
        IView side = null;
        var sideOnRight = false;
        foreach (var view in views.Where(view => !SameView(view, front)))
        {
            var point = view.Position as double[];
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
        return top == null || side == null ? null : new DrawingOrthographicViews(front, top, side, sideOnRight);
    }

    private static bool SameView(IView left, IView right) => left != null && right != null
        && (ReferenceEquals(left, right) || string.Equals(left.GetName2(), right.GetName2(), StringComparison.Ordinal));
}

internal static class DrawingSheetLayout
{
    internal const double MinimumViewGap = 0.022;
    private const double MaximumViewGap = 0.044;
    private const double DimensionSpace = 0.009;
    // SOLIDWORKS includes a view border on each side of GetOutline.
    internal static double ViewBorder(double width, double height) => Math.Min(width, height) * 0.02;

    internal static bool Isometric(IView view)
    {
        var name = view.GetOrientationName();
        return string.Equals(name, "*Isometric", StringComparison.OrdinalIgnoreCase)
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

    private static bool FollowsParent(IView view) =>
        (swDrawingViewTypes_e)view.Type is swDrawingViewTypes_e.swDrawingProjectedView or swDrawingViewTypes_e.swDrawingSectionView
        && view.GetBaseView() is IView parent && !DrawingDimensioner.Auxiliary(parent)
        && parent.Type != (int)swDrawingViewTypes_e.swDrawingDetailView;

    internal static bool RequiresScale(IView view) => DrawingAnnotationRules.NeedsScaleLink(
        view.Type == (int)swDrawingViewTypes_e.swDrawingDetailView, DrawingDimensioner.Auxiliary(view));

    internal static void LinkScale(IView view)
    {
        if (FollowsParent(view))
        {
            if (!view.UseParentScale) view.UseParentScale = true;
            if (view.UseParentScale) return;
        }
        if (view.UseSheetScale != 1) view.UseSheetScale = 1;
    }

    internal static bool HasLinkedScale(IView view) => view.UseSheetScale == 1 || FollowsParent(view) && view.UseParentScale;

    internal static void SetExplicitScale(ISheet sheet, string scale)
    {
        if (DrawingAnnotationRules.IsAutomaticScale(scale)) return;
        var value = scale.Split(':');
        if (value.Length != 2 || !double.TryParse(value[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var numerator)
            || !double.TryParse(value[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var denominator)
            || numerator <= 0 || denominator <= 0)
            throw new DrawingToolException("无法应用所选图纸比例。");
        if (!DrawingAnnotationRules.SameSheetScale(sheet.GetProperties2() as double[],numerator,denominator) &&
            !sheet.SetScale(numerator,denominator,false,false))
            throw new DrawingToolException("无法应用所选图纸比例。");
    }

    internal static void Apply(IModelDoc2 document, ISheet sheet, DrawingOrthographicViews group, ref IView iso, bool generatedIso,
        DrawingBounds area, DrawingBounds title, double width, double height, bool firstAngle, bool fitScale, List<string> findings)
    {
        if (group == null || !area.Valid)
        {
            findings.Add("未能识别可自动排版的三视图或图页可用区域，请核对工程图模板。");
            return;
        }

        var margin=ViewBorder(width,height);
        DrawingBounds Measure(IView v)=>DrawingBounds.Projection(v,margin);
        const double gap = MinimumViewGap;
        var reference = generatedIso && iso != null && !DrawingDimensioner.Dimensions(iso).Any();
        var primary = iso == null || reference ? area : new DrawingBounds(area.Left, area.Bottom, area.Left + area.Width * 0.73, area.Top);
        var leftOfTitle = title.Valid ? title.Left : width * 0.5;
        var tall = new DrawingBounds(area.Left, height * 0.08, Math.Min(primary.Right, leftOfTitle - DimensionSpace), height * 0.91);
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
        var isoWidth = isoBounds.Valid ? UnitSize(isoBounds.Width,iso.ScaleDecimal,border) : 0;
        var isoHeight = isoBounds.Valid ? UnitSize(isoBounds.Height,iso.ScaleDecimal,border) : 0;
        if (fitScale)
        {
            var outlineWidth = Math.Max(UnitSize(front.Width, group.Front.ScaleDecimal, border),
                UnitSize(top.Width, group.Top.ScaleDecimal, border)) + UnitSize(side.Width, group.Side.ScaleDecimal, border);
            var outlineHeight = Math.Max(UnitSize(front.Height, group.Front.ScaleDecimal, border),
                UnitSize(side.Height, group.Side.ScaleDecimal, border)) + UnitSize(top.Height, group.Top.ScaleDecimal, border);
            var limit = FitLimit(area, outlineWidth, outlineHeight, gap, border);
            var tallLimit = FitLimit(tall, outlineWidth, outlineHeight, gap, border);
            if (isoBounds.Valid && !reference)
            {
                var availableHeight = (area.Height - 2*DimensionSpace - border) / isoHeight;
                var availableWidth = (area.Width - gap - 4*DimensionSpace - 3*border) / (outlineWidth + isoWidth);
                var rightLimit = (area.Right - leftOfTitle - 2*DimensionSpace - border) / isoWidth;
                limit = Math.Min(limit,Math.Min(availableWidth,Math.Min(rightLimit,availableHeight)));
                tallLimit = Math.Min(tallLimit,Math.Min(rightLimit,availableHeight));
            }
            var scale = DrawingAnnotationRules.FitScale(Math.Max(limit, tallLimit));
            // 第一角法的下投影可利用标题栏左上方留白。侧向及轴测仍保留原工作区。
            if (firstAngle && group.SideOnRight && title.Valid && scale.Denominator>0)
            {
                var extra=new DrawingBounds(area.Left,Math.Max(height*.08,area.Bottom-gap),area.Right,area.Top);
                var room=FitLimit(extra,outlineWidth,outlineHeight,gap,border);
                if (isoBounds.Valid && !reference)
                    room=Math.Min(room,Math.Min((area.Width-gap-4*DimensionSpace-3*border)/(outlineWidth+isoWidth),
                        Math.Min((area.Right-leftOfTitle-2*DimensionSpace-border)/isoWidth,
                            (area.Height-2*DimensionSpace-border)/isoHeight)));
                var trial=DrawingAnnotationRules.FitScale(room);
                var ratio=trial.Denominator>0 ? trial.Numerator/trial.Denominator : 0;
                var current=scale.Numerator/scale.Denominator;
                var right=area.Right-(isoBounds.Valid && !reference ? ratio*isoWidth+border+2*DimensionSpace : 0);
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
            if (scale.Denominator > 0 && scale.Numerator / scale.Denominator > limit) primary = tall;
            if (scale.Denominator == 0) findings.Add(DrawingAnnotationRules.AutomaticScaleFinding);
            else if (!DrawingAnnotationRules.SameSheetScale(sheet.GetProperties2() as double[],scale.Numerator,scale.Denominator))
            {
                if (!sheet.SetScale(scale.Numerator, scale.Denominator, false, false))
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

        if (isoBounds.Valid && !reference && primary.Bottom == area.Bottom)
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

        if (reference && isoBounds.Valid)
        {
            var mainLength = Math.Max(front.Width,front.Height)-border;
            var split = Math.Max(area.Left + neededWidth, area.Left + area.Width * .65);
            var scale = DrawingAnnotationRules.ReferenceScale(group.Front.ScaleDecimal, mainLength, isoWidth, isoHeight,
                area.Right - Math.Max(Math.Min(primary.Right,split),leftOfTitle) - 2*DimensionSpace - border,
                area.Height - 2*DimensionSpace - border);
            if (scale>0)
            {
                iso.UseSheetScale=0;
                iso.ScaleDecimal=scale;
                RefreshPlacement(document);
                isoBounds=Measure(iso);
                split=Math.Max(area.Left+neededWidth,area.Right-isoBounds.Width-2*DimensionSpace);
                primary=new DrawingBounds(primary.Left,primary.Bottom,Math.Min(primary.Right,split),primary.Top);
            }
            else if (RemoveReference(document,iso)) iso=null;
            else findings.Add(DrawingAnnotationRules.OversizedReference);
        }

        var horizontalGap = Math.Min(MaximumViewGap, gap + (primary.Width - neededWidth) * 0.5);
        var verticalGap = Math.Min(MaximumViewGap, gap + (primary.Height - neededHeight) * 0.5);
        var sideDirection = group.SideOnRight ? 1 : -1;
        var topDirection = firstAngle ? -1 : 1;
        var x = primary.X - sideDirection * (side.Width + horizontalGap) / 2;
        var y = primary.Y - topDirection * (top.Height + verticalGap) / 2;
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

    internal static bool RemoveReference(IModelDoc2 document,IView iso)
    {
        if (iso==null || !Isometric(iso) || DrawingDimensioner.Dimensions(iso).Any()) return false;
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
        Correct(group.Top,false,firstAngle?-1:1);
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
