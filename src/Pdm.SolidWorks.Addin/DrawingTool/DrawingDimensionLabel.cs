using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed class DrawingDimensionLabel
{
    private static readonly Regex DisplaySymbol = new Regex("<[^>]+>", RegexOptions.Compiled);
    private const double ContactTolerance = DrawingAnnotationRules.ContactTolerance;
    private const double RowStep = DrawingAnnotationRules.VisualRowStep;
    private readonly swDimensionType_e type;
    private readonly double textAngle;
    private readonly bool movable;
    private readonly bool holeNote;
    // 只比较平行于测量方向的尺寸线，排除两端界线及普通孔引线。
    private readonly int LinearAxis;
    private (double Rail,double Start,double End)[] railSegments;
    private DrawingBounds lineBounds;

    private bool RailConflict(DrawingDimensionLabel other,double shift=0)
    {
        if(LinearAxis<0 || LinearAxis!=other.LinearAxis || !ReferenceEquals(View,other.View)) return false;
        foreach(var line in railSegments)
        foreach(var segment in other.railSegments)
            if(DrawingAnnotationRules.LinearRailOverlap(line.Rail+shift,line.Start,line.End,
                segment.Rail,segment.Start,segment.End)) return true;
        return false;
    }

    private static (double Start,double End)? ReadArrowSpan(IDisplayDimension dimension,int axis)
    {
        if(dimension.GetDisplayData() is not IDisplayData data || data.GetArrowHeadCount()!=2 ||
            data.GetArrowHeadAtIndex2(0) is not double[] first || data.GetArrowHeadAtIndex2(1) is not double[] last ||
            !(DrawingAnnotationRules.ArrowSpan(first,last,1)>0) ||
            Math.Abs(first[1-axis]-last[1-axis])>DrawingAnnotationRules.AlignmentTolerance) return null;
        return (Math.Min(first[axis],last[axis]),Math.Max(first[axis],last[axis]));
    }

    private bool ColumnLabel => DrawingAnnotationRules.ColumnCandidate(
        type==swDimensionType_e.swDiameterDimension,holeNote,Ordinate,textAngle,Bounds.Width);

    private bool Routed => holeNote || Ordinate ||
        type is swDimensionType_e.swDiameterDimension or swDimensionType_e.swRadialDimension;
    internal IView View { get; }
    internal IAnnotation Annotation { get; }
    internal string Text { get; }
    internal double[] Position { get; private set; }
    internal DrawingBounds Bounds { get; private set; }
    private bool Ordinate => type == swDimensionType_e.swHorOrdinateDimension || type == swDimensionType_e.swVertOrdinateDimension;
    private Segment[] Lines { get; set; }
    internal double LowestPoint => Lines.Aggregate(Bounds.Bottom,(v,s)=>Math.Min(v,s.Low));
    internal double HighestPoint => Lines.Aggregate(Bounds.Top,(v,s)=>Math.Max(v,s.High));

    private DrawingDimensionLabel(IView view, IAnnotation annotation, swDimensionType_e type,
        double[] position, DrawingBounds bounds, string text, double angle, bool movable, Segment[] lines,bool holeNote=false)
    {
        View = view;
        Annotation = annotation;
        this.type = type;
        Position = position;
        Bounds = bounds;
        Text = text;
        textAngle = angle;
        this.movable = movable;
        this.holeNote = holeNote;
        Lines = lines;
        LinearAxis = type==swDimensionType_e.swHorLinearDimension ? 0 :
            type==swDimensionType_e.swVertLinearDimension ? 1 :
            type!=swDimensionType_e.swLinearDimension ? -1 :
            Math.Abs(Math.Cos(angle))>.95 ? 0 : Math.Abs(Math.Sin(angle))>.95 ? 1 : -1;
        if(lines.Length>0)
            lineBounds=new DrawingBounds(lines.Min(line=>line.Left),lines.Min(line=>line.Low),
                lines.Max(line=>line.Right),lines.Max(line=>line.High));
        railSegments=Array.Empty<(double Rail,double Start,double End)>();
        if(LinearAxis>=0)
        {
            var rails=new List<(double Rail,double Start,double End)>();
            foreach(var line in lines)
                if(line.Measurement(LinearAxis,out var rail,out var start,out var end)) rails.Add((rail,start,end));
            railSegments=rails.ToArray();
        }
    }

    private void AdoptPlacement(DrawingDimensionLabel moved)
    {
        Bounds=moved.Bounds;
        Position=moved.Position;
        Lines=moved.Lines;
        lineBounds=moved.lineBounds;
        railSegments=moved.railSegments;
    }

    internal static DrawingDimensionLabel Read(IView view, IDisplayDimension dimension, IAnnotation annotation)
    {
        if (annotation == null || annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) return null;
        return ReadVisible(view,dimension,annotation,null);
    }

    internal static DrawingDimensionLabel ReadVisible(IView view, IDisplayDimension dimension, IAnnotation annotation, DrawingReadback audit)
    {
        if (!(annotation.GetPosition() is double[] position) || position.Length < 3)
            return null;

        var data = dimension.GetDisplayData() as IDisplayData;
        if (data == null) return null;
        var bounds = default(DrawingBounds);
        var text = new List<string>();
        double angle = 0;
        var originalCount=data.GetTextCount();
        var count = Math.Min(originalCount, 32);
        var full=audit!=null && originalCount==count ? new string[count] : null;
        for (var i = 0; i < count; i++)
        {
            var run = data.GetTextAtIndex(i);
            if (full!=null) full[i]=run;
            if (string.IsNullOrWhiteSpace(run)) continue;
            var height = data.GetTextHeightAtIndex(i);
            if (height <= 0 || double.IsNaN(height) || height > 0.04) continue;
            var width = DrawingAnnotationRules.InkWidth(DisplaySymbol.Replace(run, "Ø"),height);
            var point = data.GetTextPositionAtIndex(i) as double[];
            var x = position[0] - width / 2;
            var y = position[1];
            if (point?.Length >= 2)
            {
                // SW2022 returns the runs in sheet coordinates for dimensions.
                // Some annotation providers return offsets from the parent origin.
                if (Math.Abs(point[0] - position[0]) < 0.06 && Math.Abs(point[1] - position[1]) < 0.06)
                { x = point[0]; y = point[1]; }
                else if (Math.Abs(point[0]) < 0.035 && Math.Abs(point[1]) < 0.035)
                { x = point[0] + position[0]; y = point[1] + position[1]; }
            }
            var runAngle = data.GetTextAngleAtIndex(i);
            if (audit!=null && i==0) audit.FirstAngles[dimension]=runAngle;
            var cos = Math.Cos(runAngle);
            var sin = Math.Sin(runAngle);
            var x1 = width * cos;
            var y1 = width * sin;
            var x2 = -height * sin;
            var y2 = height * cos;
            bounds = bounds.Union(new DrawingBounds(x + Math.Min(0, x1) + Math.Min(0, x2),
                y + Math.Min(0, y1) + Math.Min(0, y2), x + Math.Max(0, x1) + Math.Max(0, x2),
                y + Math.Max(0, y1) + Math.Max(0, y2)));
            if (text.Count == 0) angle = runAngle;
            text.Add(run);
        }
        if (full!=null) audit.FullTexts[dimension]=string.Join(" ",full);
        if (!bounds.Valid) return null;
        var lines = new List<Segment>();
        var lineCount = Math.Min(data.GetLineCount(), 32);
        var nativeLines = audit == null ? null : new List<double[]>(lineCount);
        for (var index = 0; index < lineCount; index++)
        {
            if (!(data.GetLineAtIndex3(index) is double[] values) || values.Length < 10) continue;
            nativeLines?.Add(values);
            var start = values.Length - 6;
            lines.Add(new Segment(values[start], values[start + 1], values[start + 3], values[start + 4]));
        }
        if (audit != null)
        {
            audit.Witnesses[dimension] = (position,nativeLines.ToArray());
            audit.CaptureSpan(dimension,data,audit.Scale(view));
        }
        return new DrawingDimensionLabel(view, annotation, audit?.Kind(dimension) ?? (swDimensionType_e)dimension.Type2, position,
            bounds.Inset(-DrawingAnnotationRules.TextClearance), string.Concat(text).Replace("<MOD-DIAM>", "⌀").Trim(),
            angle, !(audit?.Dangling(annotation) ?? annotation.IsDangling()), lines.ToArray());
    }

    internal static IReadOnlyList<DrawingDimensionLabel> Arrange(IView[] views, DrawingBounds page, DrawingBounds title, double viewBorder,
        ICollection<string> createdNotes, IReadOnlyDictionary<IDisplayDimension,DrawingDimensioner.LinearSpan> ranges,
        IReadOnlyDictionary<IView,DrawingBounds> projections)
    {
        var bodies = views.Select(view => (View: view, Bounds: projections.TryGetValue(view,out var exact) ?
            exact : DrawingBounds.Read(view).Inset(viewBorder))).ToArray();
        var entries = views.SelectMany(view => DrawingDimensioner.Dimensions(view).Take(240)
            .Select(dimension => (Dimension: dimension, Label: Read(view, dimension, dimension.GetAnnotation() as IAnnotation))))
            .Where(item => item.Label != null).ToArray();
        // 先把已存在的孔说明作为障碍。尺寸移位不能侵入后续才重排的孔说明和首孔方向引线。
        var holeNotes=views.SelectMany(view=>
                (view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>()
                .Select(note=>(View:view,Note:note,Label:ReadHoleNote(view,note))))
            .Where(row=>row.Label!=null).ToArray();
        var labels = entries.Select(item => item.Label).Concat(holeNotes.Select(row=>row.Label)).ToArray();

        // 移动长引线后可能压到已排好的读数。只对仍被穿过的读数再做一次局部修正。
        var ordered = entries.OrderByDescending(item => labels.Any(other => other != item.Label &&
            other.Bounds.Intersects(item.Label.Bounds,ContactTolerance))).ToArray();
        for (var pass=0; pass<2; pass++)
        foreach (var item in ordered)
        {
            var label = item.Label;
            // 半径引线已经在可见弧段上核对过箭尖，不能在最后的文字排版时拉离圆弧。
            if (!label.movable || label.type is swDimensionType_e.swOrdinateDimension or swDimensionType_e.swRadialDimension) continue;
            var leader=label.MeasureLeaderConflicts(labels,label);
            var crossLeaders=label.Routed && !label.Ordinate && leader.Crossings>0;
            if (pass>0 && !DrawingAnnotationRules.RouteAgain(
                labels.Any(other=>other!=label && other.CrossesText(label.Bounds)),label.Routed,crossLeaders)) continue;
            var conflicts=Conflicts(label,label.Bounds,labels,bodies,page,title);
            if (!DrawingAnnotationRules.NeedsTextMove(label.Ordinate,conflicts,
                label.Ordinate && conflicts==0 && labels.Any(other=>other!=label && label.CrossesText(other.Bounds)))) continue;
            var oldScore = conflicts + leader.Cost;
            if (oldScore == 0) continue;
            var own = bodies.First(body => ReferenceEquals(body.View, label.View)).Bounds;
            var previous = label.Position;
            var overlaps = labels.Count(other => other != label && label.Bounds.Intersects(other.Bounds,ContactTolerance));
            var crossingsOnly=crossLeaders && conflicts==0 && overlaps==0;
            var anchor=crossingsOnly ? ReadLeaderAnchor(item.Dimension) : null;
            var options = label.FindPlacements(own, labels, bodies, page, title, oldScore,anchor);
            if (pass>0 && label.type is swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension)
                options=options.Where(p=>Math.Abs(Math.Cos(label.textAngle))>.95 ? p.Y==0 : p.X==0);
            var routes=options;
            if(crossingsOnly)
            {
                var candidates=routes.ToArray();
                routes=candidates.GroupBy(shift=>DrawingAnnotationRules.LeaderSide(
                    label.Bounds.X+shift.X,label.Bounds.Y+shift.Y,own.Left,own.Bottom,own.Right,own.Top))
                    .Select(side=>side.First()).Concat(candidates).Distinct();
            }
            var placements = routes.Take(label.Ordinate && overlaps==0
                ? DrawingAnnotationRules.RailMoveAttempts : DrawingAnnotationRules.PlacementAttempts).ToArray();
            if (placements.Length == 0) continue;
            var jogged = label.Ordinate && item.Dimension.Jogged;
            var accepted = false;
            try
            {
                if (label.Ordinate && !jogged) item.Dimension.Jogged = true;
                foreach (var shift in placements)
                {
                    if (!label.Annotation.SetPosition2(previous[0] + shift.X, previous[1] + shift.Y, previous[2])) continue;
                    var moved = Read(label.View, item.Dimension, label.Annotation);
                    if (moved == null || !moved.movable || moved.Text!=label.Text) continue;
                    var route=moved.MeasureLeaderConflicts(labels,label);
                    if(!DrawingAnnotationRules.RoutePreservesCrossings(leader.Crossings,route.Crossings)) continue;
                    var score = Conflicts(label, moved.Bounds, labels, bodies, page, title) + route.Cost;
                    var remaining = labels.Count(other => other != label && moved.Bounds.Intersects(other.Bounds,ContactTolerance));
                    if (score >= 100 || !DrawingAnnotationRules.AcceptPlacement(overlaps,oldScore,remaining,score)) continue;
                    if(crossingsOnly && labels.Any(o=>o!=label &&
                        (moved.CrossesText(o.Bounds) && !label.CrossesText(o.Bounds) ||
                         o.CrossesText(moved.Bounds) && !o.CrossesText(label.Bounds)))) continue;
                    if(!page.Contains(label.Bounds,0) &&
                        (remaining!=0 || labels.Any(o=>o!=label && (moved.CrossesText(o.Bounds) || o.CrossesText(moved.Bounds))))) continue;
                    if(anchor is { Radius:>0 } ring && !SameLeaderCircle(ring,ReadLeaderAnchor(item.Dimension))) continue;
                    label.AdoptPlacement(moved);
                    accepted = true;
                    break;
                }
            }
            finally
            {
                if (!accepted)
                {
                    if (label.Ordinate) item.Dimension.Jogged = jogged;
                    label.Annotation.SetPosition2(previous[0], previous[1], previous[2]);
                }
            }
        }
        // 同一排的尺寸共享基线。用纸上字框为后一个读数预留距离，避开模板重建后的紧贴。
        foreach (var group in entries.Where(item => item.Label.Ordinate)
            .GroupBy(item => (item.Label.View, item.Label.type, Rail: Math.Round(item.Label.Position[
                item.Label.type == swDimensionType_e.swHorOrdinateDimension ? 1 : 0] / ContactTolerance))))
        {
            var horizontal = group.Key.type == swDimensionType_e.swHorOrdinateDimension;
            DrawingDimensionLabel before = null;
            var axis = horizontal ? 0 : 1;
            var rail = group.OrderBy(item => item.Label.Position[axis]).ToArray();
            if (DrawingAnnotationRules.PreferChain(rail.Length)) continue;
            var stops = labels.Where(label => ReferenceEquals(label.View, group.Key.View) &&
                label.type == swDimensionType_e.swOrdinateDimension &&
                Math.Round(label.Position[1-axis] / ContactTolerance) == group.Key.Rail)
                .Select(label => label.Position[axis]).Concat(rail.Select(item => item.Label.Position[axis])).ToArray();
            foreach (var item in rail)
            {
                var label = item.Label;
                if (before != null && label.movable)
                {
                    const double textGap = .002;
                    // 个别模板的旋转文字在首次存盘时才换成最终字高。按字框和纸面最小中心距同时留白。
                    const double minimumPitch = DrawingAnnotationRules.ReadingPitch;
                    var shift = horizontal ? before.Bounds.Right + textGap - label.Bounds.Left
                        : before.Bounds.Top + textGap - label.Bounds.Bottom;
                    shift = Math.Max(shift, minimumPitch - (label.Position[axis] - before.Position[axis]));
                    if (shift > 0 && shift <= RowStep * 2 && DrawingAnnotationRules.RailClear(label.Position[axis]+shift,stops,label.Position[axis]))
                    {
                        var box = label.Bounds.Offset(horizontal ? shift : 0, horizontal ? 0 : shift);
                        if (page.Contains(box, 0) && !title.Intersects(box, 0) &&
                            !bodies.Any(body => !ReferenceEquals(body.View, label.View) && body.Bounds.Intersects(box, 0)))
                        {
                            var wasJogged = item.Dimension.Jogged;
                            item.Dimension.Jogged = true;
                            var p = label.Position;
                            if (label.Annotation.SetPosition2(p[0] + (horizontal ? shift : 0), p[1] + (horizontal ? 0 : shift), p[2])
                                && Read(label.View, item.Dimension, label.Annotation) is DrawingDimensionLabel moved)
                            {
                                label.AdoptPlacement(moved);
                            }
                            else item.Dimension.Jogged = wasJogged;
                        }
                    }
                }
                before = label;
            }
        }

        // 共线只调整垂直于尺寸线的偏移。已成行的尺寸不拆开，跨段的尺寸不换层。
        foreach (var body in bodies)
        {
            var local=entries.Where(i=>ReferenceEquals(i.Label.View,body.View)).ToArray();
            foreach (var group in local.Where(i=>ranges.ContainsKey(i.Dimension)).GroupBy(i=>ranges[i.Dimension].Horizontal))
            {
                var axis=group.Key ? 1 : 0;
                var center=group.Key ? body.Bounds.Y : body.Bounds.X;
                var low=group.Key ? body.Bounds.Bottom : body.Bounds.Left;
                var high=group.Key ? body.Bounds.Top : body.Bounds.Right;
                foreach (var side in group.Where(i=>i.Label.Position[axis]<low || i.Label.Position[axis]>high)
                    .GroupBy(i=>i.Label.Position[axis]>center))
                {
                    var rail=side.OrderBy(i=>Math.Abs(i.Label.Position[axis]-center)).ToArray();
                    for (var i=0;i<rail.Length;i++)
                    {
                        var entry=rail[i];
                        var label=entry.Label;
                        var from=label.Position[axis];
                        var span=ranges[entry.Dimension];
                        if (!label.movable || span.ChainAnchor==entry.Dimension || span.ChainAnchor==null &&
                            rail.Any(o=>o.Label!=label && Math.Abs(o.Label.Position[axis]-from)<=DrawingAnnotationRules.AlignmentTolerance)) continue;
                        bool Independent(IDisplayDimension other)
                        {
                            var s=ranges[other];
                            return DrawingAnnotationRules.ShareLinearRail(span.Start,span.End,s.Start,s.End);
                        }
                        var anchor=span.ChainAnchor!=null
                            ? rail.FirstOrDefault(o=>o.Dimension==span.ChainAnchor)
                            : rail.Take(i).Reverse().FirstOrDefault(o=>Independent(o.Dimension) &&
                                Math.Abs(o.Label.Position[axis]-from)<=RowStep*2);
                        if (anchor.Label==null) continue;
                        var to=anchor.Label.Position[axis];
                        if (rail.Any(o=>o.Label!=label && !Independent(o.Dimension) &&
                            !DrawingAnnotationRules.KeepDimensionLayer(from,to,o.Label.Position[axis],RowStep,
                                Math.Abs(to-center)<Math.Abs(from-center) && DrawingAnnotationRules.StrictlyContainsDimension(
                                    ranges[o.Dimension].Start,ranges[o.Dimension].End,span.Start,span.End,ContactTolerance)))) continue;
                        TryAlign(label,entry.Dimension,body.Bounds,axis,to);
                    }
                }
            }

            // 共线整理完成后再检查实际线段。长尺寸先向外试排，空间不够才把短尺寸移向轮廓。
            // 共端点无需分层。只改变标注偏移，核对原生回读后才接受。
            var linear=local.Where(i=>i.Label.LinearAxis>=0 && ranges.ContainsKey(i.Dimension))
                .OrderByDescending(i=>ranges[i.Dimension].Length).ToArray();
            foreach(var entry in linear)
            {
                var label=entry.Label;
                var span=ranges[entry.Dimension];
                var cross=1-label.LinearAxis;
                var low=cross==0 ? body.Bounds.Left : body.Bounds.Bottom;
                var high=cross==0 ? body.Bounds.Right : body.Bounds.Top;
                var from=label.Position[cross];
                if(!label.movable || from>=low && from<=high) continue;
                var conflicts=linear.Where(o=>o.Label!=label && label.RailConflict(o.Label)).ToArray();
                if(conflicts.Length==0) continue;
                bool longer=conflicts.All(o=>ranges[o.Dimension].Length<=span.Length);
                var step=DrawingAnnotationRules.RailShift(from>high,longer,RowStep);
                // 两条尺寸共用边界时，原生外置箭头仍可能相压。内层被占用也可试同侧外层。
                var alternative=conflicts.All(o=>DrawingAnnotationRules.ShareLinearRail(
                    span.Start,span.End,ranges[o.Dimension].Start,ranges[o.Dimension].End));
                foreach(var move in alternative ? new[]{step,-step} : new[]{step})
                {
                    for(int n=1;n<=DrawingAnnotationRules.PlacementAttempts;n++)
                    {
                        var to=from+n*move;
                        if(from>high ? to<high+RowStep : to>low-RowStep) break;
                        if(linear.Any(o=>o.Label!=label && (label.RailConflict(o.Label,to-from) ||
                            o.Label.LinearAxis==label.LinearAxis &&
                            Math.Abs(to-o.Label.Position[cross])<RowStep-DrawingAnnotationRules.AlignmentTolerance &&
                            !DrawingAnnotationRules.ShareLinearRail(span.Start,span.End,ranges[o.Dimension].Start,ranges[o.Dimension].End)))) continue;
                        if(move!=step && linear.Any(o=>o.Label!=label && o.Label.LinearAxis==label.LinearAxis &&
                            (from>high ? o.Label.Position[cross]>high : o.Label.Position[cross]<low) &&
                            !DrawingAnnotationRules.DimensionsKeepOrder(span.Start,span.End,ranges[o.Dimension].Start,
                                ranges[o.Dimension].End,(from>high ? 1 : -1)*(to-o.Label.Position[cross])))) continue;
                        TryAlign(label,entry.Dimension,body.Bounds,cross,to,true);
                        if(Math.Abs(label.Position[cross]-from)>DrawingAnnotationRules.AlignmentTolerance) break;
                    }
                    if(Math.Abs(label.Position[cross]-from)>DrawingAnnotationRules.AlignmentTolerance) break;
                }
            }

            // V01～V03 先按实际测量范围确定层号。只移动本层的显示位置，已建立的坐标组不拆分。
            foreach(var side in linear.Where(e=>e.Label.movable && !e.Label.Ordinate &&
                ranges[e.Dimension].ChainAnchor==null && e.Label.LinearAxis==(ranges[e.Dimension].Horizontal?0:1))
                .GroupBy(e=>(Axis:1-e.Label.LinearAxis,High:ranges[e.Dimension].Side(body.Bounds))))
            {
                var axis=side.Key.Axis;
                var sign=side.Key.High?1:-1;
                var border=axis==1 ? (sign>0 ? body.Bounds.Top:body.Bounds.Bottom) :
                    (sign>0 ? body.Bounds.Right:body.Bounds.Left);
                var row=side.Where(e=>sign*(e.Label.Position[axis]-border)>0).ToArray();
                if(row.Length<2) continue;
                var layers=DrawingAnnotationRules.VisualLayers(row.Select(e=>
                    (ranges[e.Dimension].Start,ranges[e.Dimension].End)).ToArray());
                var first=Math.Max(RowStep,Math.Min(2*RowStep,row.Min(e=>sign*(e.Label.Position[axis]-border))));
                foreach(var i in Enumerable.Range(0,row.Length).OrderBy(n=>DrawingAnnotationRules.VisualMoveOrder(
                    layers[n],sign*(row[n].Label.Position[axis]-border),first+layers[n]*RowStep)))
                {
                    var item=row[i];
                    var label=item.Label;
                    var span=ranges[item.Dimension];
                    var to=border+sign*(first+layers[i]*RowStep);
                    if(Math.Abs(to-label.Position[axis])>DrawingAnnotationRules.MaxColumnShift) continue;
                    if(linear.Any(o=>o.Label!=label && o.Label.LinearAxis==label.LinearAxis &&
                        !DrawingAnnotationRules.ShareLinearRail(span.Start,span.End,ranges[o.Dimension].Start,ranges[o.Dimension].End) &&
                        Math.Abs(to-o.Label.Position[axis])<RowStep-DrawingAnnotationRules.AlignmentTolerance)) continue;
                    TryAlign(label,item.Dimension,body.Bounds,axis,to);
                }
            }

            // 最后检查同侧嵌套顺序。内层被占用时先试移动总尺寸，无法落实仍留给复开自检。
            foreach(var outer in linear)
            {
                var outerSpan=ranges[outer.Dimension];
                var axis=1-outer.Label.LinearAxis;
                var edgeLow=axis==0 ? body.Bounds.Left : body.Bounds.Bottom;
                var edgeHigh=axis==0 ? body.Bounds.Right : body.Bounds.Top;
                var p=outer.Label.Position[axis];
                if(p>=edgeLow && p<=edgeHigh) continue;
                var sign=p>edgeHigh ? 1 : -1;
                var edge=sign>0 ? edgeHigh : edgeLow;
                foreach(var inner in linear.Where(i=>i.Label!=outer.Label && i.Label.LinearAxis==outer.Label.LinearAxis))
                {
                    var q=inner.Label.Position[axis];
                    if(sign*(q-edge)<=0 || sign*(q-outer.Label.Position[axis])<=ContactTolerance) continue;
                    var innerSpan=ranges[inner.Dimension];
                    if(!DrawingAnnotationRules.StrictlyContainsDimension(outerSpan.Start,outerSpan.End,
                        innerSpan.Start,innerSpan.End,ContactTolerance)) continue;
                    for(var layer=1;layer<=DrawingAnnotationRules.PlacementAttempts;layer++)
                    {
                        var to=outer.Label.Position[axis]-sign*layer*RowStep;
                        if(sign*(to-edge)<RowStep) break;
                        TryAlign(inner.Label,inner.Dimension,body.Bounds,axis,to,true);
                        if(DrawingAnnotationRules.DimensionsKeepOrder(outerSpan.Start,outerSpan.End,innerSpan.Start,
                            innerSpan.End,sign*(outer.Label.Position[axis]-inner.Label.Position[axis]))) break;
                    }
                    if(sign*(inner.Label.Position[axis]-outer.Label.Position[axis])<=ContactTolerance) continue;
                    for(var layer=1;layer<=DrawingAnnotationRules.PlacementAttempts;layer++)
                    {
                        TryAlign(outer.Label,outer.Dimension,body.Bounds,axis,inner.Label.Position[axis]+sign*layer*RowStep,true);
                        if(sign*(inner.Label.Position[axis]-outer.Label.Position[axis])<=ContactTolerance) break;
                    }
                }
            }

            // 未纳入实体尺寸分层的导入尺寸也可能共有箭尖。只在实际尺寸线冲突时读取箭尖。
            var measured=local.Where(e=>e.Label.LinearAxis>=0).ToArray();
            var arrowSpans=new Dictionary<IDisplayDimension,(double Start,double End)?>();
            var extraTrials=0;
            foreach (var entry in measured)
            {
                var label=entry.Label;
                if(!label.movable) continue;
                foreach(var other in measured)
                {
                    if(other.Label==label || !label.RailConflict(other.Label)) continue;
                    var axis=label.LinearAxis;
                    if(Span(entry.Dimension,axis) is not { } span || Span(other.Dimension,axis) is not { } peer ||
                        span.End-span.Start>peer.End-peer.Start+DrawingAnnotationRules.AlignmentTolerance) continue;
                    var nested=DrawingAnnotationRules.StrictlyContainsDimension(peer.Start,peer.End,
                        span.Start,span.End,DrawingAnnotationRules.AlignmentTolerance);
                    var commonEnd=DrawingAnnotationRules.CommonLinearEnd(span.Start,span.End,peer.Start,peer.End);
                    var length=span.End-span.Start;
                    if(!commonEnd && !DrawingAnnotationRules.CanTrialShortRail(length,extraTrials)) continue;
                    var containsPeer=DrawingAnnotationRules.StrictlyContainsDimension(span.Start,span.End,
                        peer.Start,peer.End,DrawingAnnotationRules.AlignmentTolerance);
                    if(containsPeer) continue;
                    var cross=1-axis;
                    var from=label.Position[cross];
                    var low=cross==0 ? body.Bounds.Left : body.Bounds.Bottom;
                    var high=cross==0 ? body.Bounds.Right : body.Bounds.Top;
                    if(from>=low && from<=high) continue;
                    foreach(var delta in DrawingAnnotationRules.ShortRailOffsets(from>high,!nested,commonEnd))
                    {
                        var to=from+delta;
                        var clearance=RowStep/2;
                        if(from>high ? to<high+clearance : to>low-clearance) continue;
                        if(!commonEnd)
                        {
                            if(!DrawingAnnotationRules.CanTrialShortRail(length,extraTrials)) break;
                            if(measured.Any(other=>other.Label!=label && label.RailConflict(other.Label,delta))) continue;
                            extraTrials++;
                        }
                        TryAlign(label,entry.Dimension,body.Bounds,cross,to,true,()=>
                            ReadArrowSpan(entry.Dimension,axis) is { } actual &&
                            DrawingAnnotationRules.SameLinearExtent(span.Start,span.End,actual.Start,actual.End,
                                DrawingAnnotationRules.AlignmentTolerance));
                        if(Math.Abs(label.Position[cross]-from)<=DrawingAnnotationRules.AlignmentTolerance) continue;
                        PluginDiagnosticLog.Record("工程图尺寸错层",label.View.GetName2()+" · "+label.Text+" / "+other.Label.Text);
                        break;
                    }
                    // 以上尝试按当前尺寸和纸面上下文确定，遇到另一处压线时不重复写同一候选。
                    break;
                }
            }
            if(extraTrials>0)
                PluginDiagnosticLog.Record("工程图短尺寸试排",body.View.GetName2()+" · 候选 "+extraTrials);
            (double Start,double End)? Span(IDisplayDimension dimension,int axis)
            {
                if(!arrowSpans.TryGetValue(dimension,out var span))
                    arrowSpans[dimension]=span=ReadArrowSpan(dimension,axis);
                return span;
            }

            foreach (var band in local.Where(i=>i.Label.movable && i.Label.ColumnLabel &&
                (i.Label.Bounds.Right<=body.Bounds.Left || i.Label.Bounds.Left>=body.Bounds.Right))
                .GroupBy(i=>(Left:i.Label.Position[0]<body.Bounds.X,Upper:i.Label.Position[1]>body.Bounds.Y)))
            {
                var rail=band.OrderByDescending(i=>Math.Abs(i.Label.Position[0]-body.Bounds.X)).ToArray();
                for (int i=1;i<rail.Length;i++)
                {
                    var entry=rail[i];
                    var label=entry.Label;
                    var p=label.Position;
                    var outer=rail.Take(i).Select(r=>r.Label).FirstOrDefault(r=>
                        DrawingAnnotationRules.NearbyLabel(r.Position[0]-p[0],r.Position[1]-p[1],RowStep));
                    if (outer!=null)
                    {
                        var dx=band.Key.Left ? outer.Bounds.Left-label.Bounds.Left : outer.Bounds.Right-label.Bounds.Right;
                        if(Math.Abs(dx)<=DrawingAnnotationRules.MaxColumnShift)
                            TryAlign(label,entry.Dimension,body.Bounds,0,p[0]+dx);
                    }
                }
            }
        }

        // 先用纸面空间筛选。原生回读未满足条件或异常均撤销本次试移。
        void TryAlign(DrawingDimensionLabel label,IDisplayDimension dimension,DrawingBounds body,int axis,double to,
            bool separate=false,Func<bool> checkSpan=null)
        {
            var p=label.Position;
            var delta=to-p[axis];
            if (Math.Abs(delta)<=DrawingAnnotationRules.AlignmentTolerance) return;
            var dx=axis==0 ? delta : 0;
            var dy=axis==1 ? delta : 0;
            var target=label.Bounds.Offset(dx,dy);
            if (body.Intersects(target,0) || (!separate ? Conflicts(label,target,labels,bodies,page,title)>0 :
                IntroducesTextConflict(target)) || !label.Annotation.SetPosition2(p[0]+dx,p[1]+dy,p[2])) return;
            bool IntroducesTextConflict(DrawingBounds box) =>
                !page.Contains(box,0) || title.Valid && title.Intersects(box,ContactTolerance) ||
                bodies.Any(o=>o.View!=label.View && o.Bounds.Valid && box.Intersects(o.Bounds,ContactTolerance)) ||
                labels.Any(o=>o!=label &&
                    (box.Intersects(o.Bounds,ContactTolerance) && !label.Bounds.Intersects(o.Bounds,ContactTolerance) ||
                     o.CrossesText(box) && !o.CrossesText(label.Bounds)));
            var accepted=false;
            try
            {
                var moved=Read(label.View,dimension,label.Annotation);
                if (moved==null || !moved.movable || body.Intersects(moved.Bounds,0) ||
                    Math.Abs(moved.Position[axis]-to)>DrawingAnnotationRules.AlignmentTolerance ||
                    (checkSpan==null && Math.Abs(moved.Position[1-axis]-p[1-axis])>DrawingAnnotationRules.AlignmentTolerance) ||
                    moved.Text!=label.Text ||
                    (!separate ? Conflicts(label,moved.Bounds,labels,bodies,page,title)>0 : IntroducesTextConflict(moved.Bounds)) ||
                    labels.Any(o=>o!=label && (moved.RailConflict(o) && (separate || !label.RailConflict(o)) ||
                        moved.CrossesText(o.Bounds) && !label.CrossesText(o.Bounds) ||
                        (o.Routed || label.Routed) && ReferenceEquals(o.View,label.View) &&
                        moved.LineIntersects(o) && !label.LineIntersects(o))) ||
                    checkSpan!=null && !checkSpan()) return;
                label.AdoptPlacement(moved);
                accepted=true;
            }
            finally
            {
                if (!accepted) label.Annotation.SetPosition2(p[0],p[1],p[2]);
            }
        }

        // 尺寸位置稳定后再排孔说明。只移动本次插入的注解，在内存中试排，最后读回实际位置。
        if (createdNotes.Count==0) return labels;
        var placed=labels.ToList();
        foreach (var (view,note,label) in holeNotes)
        {
            if (!createdNotes.Contains(label.Text)) continue;
            var item=label;
            placed.Remove(label);
            int Cost(DrawingBounds box)
            {
                if (!page.Contains(box,0) || title.Valid && title.Intersects(box,0) ||
                    bodies.Any(b=>b.Bounds.Intersects(box,0))) return int.MaxValue;
                return placed.Sum(other=>(other.Bounds.Intersects(box,ContactTolerance) ? 100 : 0)+
                    (other.CrossesText(box) ? 20 : 0));
            }
            var p=item.Position;
            bool ThroughView(Segment line)=>bodies.Any(b=>b.View!=view && line.Crosses(b.Bounds));
            int NoteCost(DrawingDimensionLabel noteLabel)
            {
                var c=Cost(noteLabel.Bounds);
                return c==int.MaxValue ? c : c+noteLabel.LeaderConflicts(placed,noteLabel)+
                    (noteLabel.Lines.Any(ThroughView) ? 100 : 0);
            }
            var best=NoteCost(item);
            if (best>0)
            {
                var end=item.Lines.SelectMany(l=>l.Endpoints).OrderByDescending(e=>Math.Pow(e.X-p[0],2)+Math.Pow(e.Y-p[1],2)).FirstOrDefault();
                var own=bodies.First(body=>ReferenceEquals(body.View,view)).Bounds;
                var routes=placed.Where(o=>o.Routed && ReferenceEquals(o.View,view)).SelectMany(o=>o.Lines).ToArray();
                var targets=from offset in DrawingAnnotationRules.NoteOffsets(p[0],p[1],end.X,end.Y,
                        own.Left,own.Bottom,own.Right,own.Top,item.Bounds.Width,RowStep)
                    let dx=offset.X let dy=offset.Y let zone=item.Bounds.Offset(dx,dy)
                    let cost=Cost(zone) where cost<=best && cost<int.MaxValue
                    let edge=Math.Abs(end.X-zone.Left)<Math.Abs(end.X-zone.Right) ? zone.Left : zone.Right
                    let route=new Segment(end.X,end.Y,edge,zone.Y)
                    where item.Lines.Length==0 || !ThroughView(route)
                    let crosses=item.Lines.Length>0 && routes.Any(route.Crosses)
                    let score=cost+(item.Lines.Length==0 ? 0 : placed.Sum(o=>o.RouteInterference(end.X,end.Y,edge,zone.Y,zone)))
                    orderby cost,score,crosses, Math.Abs(end.X-edge)+Math.Abs(end.Y-zone.Y), Math.Abs(dx)+Math.Abs(dy)
                    select (dx,dy);
                var previous=item;
                foreach (var shift in targets.Take(DrawingAnnotationRules.PlacementAttempts).ToArray())
                {
                    if (!item.Annotation.SetPosition2(p[0]+shift.dx,p[1]+shift.dy,0)) continue;
                    var moved=ReadHoleNote(view,note);
                    var score=moved==null ? int.MaxValue : NoteCost(moved);
                    if (score>=best) continue;
                    item=moved;
                    best=score;
                    if(best==0) break;
                }
                if(best!=0)
                {
                    item.Annotation.SetPosition2(item.Position[0],item.Position[1],item.Position[2]);
                    item=ReadHoleNote(view,note) ?? previous;
                }
                PluginDiagnosticLog.Record("工程图说明避让",item.Text+" · 复核代价 "+NoteCost(item));
            }
            placed.Add(item);
        }
        return placed;
    }

    internal static DrawingDimensionLabel ReadHoleNote(IView view,INote note)
    {
        var text=DrawingAnnotationRules.NoteText(note.GetText());
        if (!(text.Contains("首孔") || text.Contains("均布") || text.Contains("孔均") || DrawingAnnotationRules.RecessSymbol(text) || text.Contains("底孔") || text.Contains("沉孔") || text.Contains("PCD") ||
            Regex.IsMatch(text,@"^\d+-[M⌀]")) || note.GetAnnotation() is not IAnnotation a ||
            a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || a.GetPosition() is not double[] p ||
            p.Length<3 || a.IsDangling()) return null;
        var lines=new List<Segment>();
        for(var i=0;i<a.GetLeaderCount();i++)
            if (a.GetLeaderPointsAtIndex(i) is double[] pts)
                for (var j=3;j+2<pts.Length;j+=3) lines.Add(new Segment(pts[j-3],pts[j-2],pts[j],pts[j+1]));
        // GetExtent 含整段引线，不能把空白区域也当作文字。文字起点和行高均取图纸空间。
        var rows=text.Split('\n');
        var h=note.GetHeight();
        if (!(h>.001 && h<.006)) h=.0035;
        var width=rows.Max(r=>DrawingAnnotationRules.InkWidth(r,h));
        var box=new DrawingBounds(p[0],p[1]-rows.Length*h*1.35,p[0]+width,p[1]);
        return new DrawingDimensionLabel(view,a,0,p,box.Inset(-DrawingAnnotationRules.TextClearance),text,0,false,lines.ToArray(),holeNote:true);
    }

    private static (double X,double Y,double Radius)? ReadLeaderAnchor(IDisplayDimension dimension)
    {
        if(dimension.GetDisplayData() is not IDisplayData data) return null;
        var count=data.GetArrowHeadCount();
        if(count is <1 or >2 || data.GetArrowHeadAtIndex2(0) is not double[] first || first.Length<2) return null;
        if(count==1) return (first[0],first[1],0);
        if(data.GetArrowHeadAtIndex2(1) is not double[] second || second.Length<2) return null;
        var dx=first[0]-second[0];
        var dy=first[1]-second[1];
        return ((first[0]+second[0])/2,(first[1]+second[1])/2,Math.Sqrt(dx*dx+dy*dy)/2);
    }

    private static bool SameLeaderCircle((double X,double Y,double Radius) old,
        (double X,double Y,double Radius)? actual) =>
        actual is { } circle && Math.Abs(old.X-circle.X)<=DrawingAnnotationRules.AlignmentTolerance &&
        Math.Abs(old.Y-circle.Y)<=DrawingAnnotationRules.AlignmentTolerance &&
        Math.Abs(old.Radius-circle.Radius)<=DrawingAnnotationRules.AlignmentTolerance;

    private IEnumerable<(double X, double Y)> FindPlacements(DrawingBounds own, DrawingDimensionLabel[] labels,
        (IView View, DrawingBounds Bounds)[] bodies, DrawingBounds page, DrawingBounds title, int oldScore,
        (double X,double Y,double Radius)? nativeAnchor)
    {
        var permitted = new List<(double X, double Y, int Score)>();
        var examined = new HashSet<(double X,double Y)>();
        var linear = type == swDimensionType_e.swLinearDimension;
        var horizontal = type == swDimensionType_e.swHorLinearDimension ||
            linear && Math.Abs(Math.Cos(textAngle)) > 0.95;
        var vertical = type == swDimensionType_e.swVertLinearDimension ||
            linear && Math.Abs(Math.Sin(textAngle)) > 0.95;
        var outsideX = Bounds.X >= own.X ? 1 : -1;
        var outsideY = Bounds.Y >= own.Y ? 1 : -1;
        var shifts = horizontal ? new[] { (0, outsideY), (0, -outsideY), (outsideX, outsideY), (-outsideX, outsideY) }
            : vertical ? new[] { (outsideX, 0), (-outsideX, 0), (outsideX, outsideY), (outsideX, -outsideY) }
            : new[] { (outsideX, 0), (0, outsideY), (-outsideX, 0), (0, -outsideY), (outsideX, outsideY), (-outsideX, outsideY) };
        var holeLabel = (holeNote || type == swDimensionType_e.swDiameterDimension || type == swDimensionType_e.swRadialDimension ||
            type == swDimensionType_e.swChamferDimension) && Lines.Length > 0;
        var anchor = nativeAnchor is { } native ? (native.X,native.Y) :
            holeLabel ? Lines.SelectMany(line => line.Endpoints)
                .OrderByDescending(point => Math.Pow(point.X-Position[0],2) + Math.Pow(point.Y-Position[1],2)).First() : default;
        if (Ordinate)
        {
            // SW 2022 垂直于测量轴的位移会拖动整个对齐组。仅沿测量轴折弯单根引线，
            // 保留表列原有的对齐高度、零点以及读数次序。
            var horizontalAxis = type == swDimensionType_e.swHorOrdinateDimension;
            var coordinate = Position[horizontalAxis ? 0 : 1];
            var peers = labels.Where(label => label != this && ReferenceEquals(label.View, View) &&
                (label.type == type || label.type == swDimensionType_e.swOrdinateDimension) &&
                Math.Abs(label.Position[horizontalAxis ? 1 : 0] - Position[horizontalAxis ? 1 : 0]) < ContactTolerance)
                .Select(label => label.Position[horizontalAxis ? 0 : 1]).ToArray();
            for (var step = 1; step <= 12; step++)
                foreach (var sign in new[] { -1, 1 })
                {
                    var shift = sign * step * 0.0015;
                    var target = coordinate + shift;
                    if (peers.Any(peer => (coordinate-peer)*(target-peer) <= 0 ||
                        Math.Abs(target-peer)<DrawingAnnotationRules.StationReadSpace-ContactTolerance)) continue;
                    AddCandidate(horizontalAxis ? shift : 0, horizontalAxis ? 0 : shift);
                }
            return permitted.OrderBy(item => item.Score).ThenBy(item => Math.Abs(item.X) + Math.Abs(item.Y))
                .Select(item => (item.X, item.Y));
        }
        void AddCandidate(double x, double y)
        {
            if(!examined.Add((x,y))) return;
            var candidate = Bounds.Offset(x, y);
            if (candidate.Intersects(own, ContactTolerance)) return;
            var placement = Conflicts(this, candidate, labels, bodies, page, title);
            var score = placement;
            bool Eligible()=>score<100 && DrawingAnnotationRules.TrialLeaderRoute(oldScore,placement,score,nativeAnchor!=null);
            if(!Eligible()) return;
            if (holeLabel)
            {
                var targetX=Position[0]+x;
                var targetY=Position[1]+y;
                var dx=targetX-anchor.X;
                var dy=targetY-anchor.Y;
                var radius=nativeAnchor?.Radius ?? 0;
                var distance=Math.Sqrt(dx*dx+dy*dy);
                var fraction=distance>radius ? radius/distance : 0;
                var line = new Segment(anchor.X+dx*fraction,anchor.Y+dy*fraction,targetX,targetY);
                foreach (var other in labels)
                {
                    if(other==this) continue;
                    score+=DrawingAnnotationRules.RouteCost(line.Crosses(other.Bounds),
                        ReferenceEquals(View,other.View) && other.Routed && other.IntersectsLine(line));
                    if(!Eligible()) return;
                }
            }
            permitted.Add((x, y, score));
        }
        if (horizontal || vertical)
        {
            // 保持原测量方向，优先沿尺寸线移动读数，再向两侧空白处错层。
            for (var row=1; row<=6; row++)
            foreach (var sign in new[] { -1,1 })
            {
                var gap = row*RowStep;
                var along = sign*gap;
                if (horizontal)
                {
                    AddCandidate(along,0);
                    AddCandidate(0,sign > 0 ? own.Top+gap-Bounds.Bottom : own.Bottom-gap-Bounds.Top);
                }
                else
                {
                    AddCandidate(0,along);
                    AddCandidate(sign > 0 ? own.Right+gap-Bounds.Left : own.Left-gap-Bounds.Right,0);
                }
            }
        }
        if (!horizontal && !vertical)
        {
            if(holeLabel)
            {
                if(!page.Contains(Bounds,0))
                {
                    var w=Bounds.Width/2+ContactTolerance;
                    var h=Bounds.Height/2+ContactTolerance;
                    foreach(var p in DrawingAnnotationRules.InsideFrame(Bounds.X,Bounds.Y,
                        page.Left+w,page.Bottom+h,page.Right-w,page.Top-h))
                        AddCandidate(p.X-Bounds.X,p.Y-Bounds.Y);
                    // 孔口在外边界时，以上下空白区为优先候选，避免长说明再次溢出。
                    if(page.Width>2*w)
                    {
                        var x=Math.Max(page.Left+w,Math.Min(anchor.X,page.Right-w));
                        for(var row=1;row<=6;row++)
                        {
                            AddCandidate(x-Bounds.X,own.Top+row*RowStep-Bounds.Bottom);
                            AddCandidate(x-Bounds.X,own.Bottom-row*RowStep-Bounds.Top);
                        }
                    }
                }
                // 从孔口就近向四侧试排，优先采用不穿过其他读数的短路线，最终仍按原生回读验收。
                foreach(var delta in new[]{0d,-RowStep,RowStep})
                {
                    var dx=anchor.X+delta-Bounds.X;
                    var dy=anchor.Y+delta-Bounds.Y;
                    AddCandidate(dx,own.Top+RowStep-Bounds.Bottom);
                    AddCandidate(dx,own.Bottom-RowStep-Bounds.Top);
                    AddCandidate(own.Left-RowStep-Bounds.Right,dy);
                    AddCandidate(own.Right+RowStep-Bounds.Left,dy);
                }
            }
            foreach (var x in new[] { own.Left - 2*RowStep, own.Right + 2*RowStep })
                foreach (var y in new[] { own.Bottom, own.Top, own.Bottom - RowStep, own.Top + RowStep })
                    AddCandidate(x - Position[0], y - Position[1]);
            foreach (var fraction in new[] { 0d, .25, .5, .75, 1d })
                foreach (var gap in new[] { RowStep, 2*RowStep })
                {
                    var x = own.Left + fraction*own.Width - Bounds.X;
                    var y = own.Bottom + fraction*own.Height - Bounds.Y;
                    AddCandidate(x, own.Top + gap - Bounds.Bottom);
                    AddCandidate(x, own.Bottom - gap - Bounds.Top);
                    AddCandidate(own.Left - gap - Bounds.Right, y);
                    AddCandidate(own.Right + gap - Bounds.Left, y);
                }
        }
        for (var step = 1; step <= 7; step++)
        {
            foreach (var (dx, dy) in shifts)
            {
                var x = dx * step * RowStep;
                var y = dy * step * RowStep;
                AddCandidate(x, y);
            }
        }
        // 严重度相同时优先选较空的一侧，并使同侧孔说明尽可能平行。
        if(holeLabel && permitted.Count>1)
        {
            var nearby=labels.Where(o=>o!=this && ReferenceEquals(o.View,View) && o.ColumnLabel).ToArray();
            double Cost(double x,double y)
            {
                var tx=Position[0]+x;
                var ty=Position[1]+y;
                var dx=tx-anchor.X;
                var dy=ty-anchor.Y;
                double cost=Math.Sqrt(dx*dx+dy*dy);
                foreach(var o in nearby)
                {
                    if((o.Position[0]-own.X)*(tx-own.X)<=0 || Math.Abs(o.Position[1]-ty)>RowStep*4) continue;
                    cost+=RowStep;
                    if(o.Lines.Length==0) continue;
                    var points=o.Lines[0].Endpoints;
                    var vx=points[1].X-points[0].X;
                    var vy=points[1].Y-points[0].Y;
                    var length=Math.Sqrt((dx*dx+dy*dy)*(vx*vx+vy*vy));
                    if(length>1e-12) cost+=RowStep*Math.Abs(dx*vy-dy*vx)/length;
                }
                return cost;
            }
            return permitted.OrderBy(p=>p.Score).ThenBy(p=>Cost(p.X,p.Y))
                .ThenBy(p=>Math.Abs(p.X)+Math.Abs(p.Y)).Select(p=>(p.X,p.Y));
        }
        // 已排好的内外层优先沿原尺寸线避让，防止短尺寸换到长尺寸的外侧。
        return permitted.OrderBy(item => item.Score)
            .ThenBy(item=>horizontal ? Math.Abs(item.Y) : vertical ? Math.Abs(item.X) : 0)
            .ThenBy(item => Math.Abs(item.X) + Math.Abs(item.Y)).Select(item => (item.X, item.Y));
    }

    private static int Conflicts(DrawingDimensionLabel current, DrawingBounds box, DrawingDimensionLabel[] labels,
        (IView View, DrawingBounds Bounds)[] bodies, DrawingBounds page, DrawingBounds title)
    {
        if (!page.Contains(box, 0) || title.Valid && box.Intersects(title, ContactTolerance)) return 1000;
        var score=0;
        foreach(var label in labels)
        {
            if(label==current) continue;
            if(box.Intersects(label.Bounds,ContactTolerance)) score+=20;
            if(label.CrossesText(box)) score+=DrawingAnnotationRules.LeaderTextCost;
        }
        return score+bodies.Count(body => !ReferenceEquals(body.View, current.View) && body.Bounds.Valid
            && box.Intersects(body.Bounds, ContactTolerance))*100;
    }

    private int LeaderConflicts(IEnumerable<DrawingDimensionLabel> labels, DrawingDimensionLabel original) =>
        MeasureLeaderConflicts(labels,original).Cost;

    private (int Cost,int Crossings) MeasureLeaderConflicts(
        IEnumerable<DrawingDimensionLabel> labels,DrawingDimensionLabel original)
    {
        int score=0,crossings=0;
        foreach(var other in labels)
        {
            if(other==original) continue;
            var crosses=CrossesLeader(other);
            score+=DrawingAnnotationRules.RouteCost(CrossesText(other.Bounds),crosses);
            if(crosses) crossings++;
        }
        return (score,crossings);
    }

    private bool CompareLeaders(DrawingDimensionLabel other) =>
        DrawingAnnotationRules.CompareLeaders(ReferenceEquals(View,other.View),Routed,other.Routed,
            Ordinate && other.Ordinate && type!=other.type);

    private bool CrossesLeader(DrawingDimensionLabel other) => CompareLeaders(other) && LineIntersects(other);

    private bool LineIntersects(DrawingDimensionLabel other)
    {
        if(other.Lines.Length==0 || !NearLines(other.lineBounds)) return false;
        foreach(var a in Lines)
        foreach(var b in other.Lines)
            if(a.Crosses(b)) return true;
        return false;
    }

    private bool NearLines(DrawingBounds bounds) =>
        Lines.Length>0 && DrawingAnnotationRules.LineBoundsMeet(lineBounds.Left,lineBounds.Bottom,lineBounds.Right,
            lineBounds.Top,bounds.Left,bounds.Bottom,bounds.Right,bounds.Top);

    private bool IntersectsLine(Segment line)
    {
        if(!NearLines(new DrawingBounds(line.Left,line.Low,line.Right,line.High))) return false;
        foreach(var other in Lines)
            if(line.Crosses(other)) return true;
        return false;
    }

    internal double CalloutPenalty(double x,double y,double endX,double endY)
    {
        if (!holeNote && type is not (swDimensionType_e.swDiameterDimension or swDimensionType_e.swRadialDimension)) return 0;
        var line=new Segment(x,y,endX,endY);
        if(line.Crosses(Bounds.Inset(-DrawingAnnotationRules.TextClearance))) return double.PositiveInfinity;
        return Lines.Any(line.Crosses) ? 1 : 0;
    }

    internal int RouteInterference(double x, double y, double endX, double endY, DrawingBounds text)
    {
        var route = new Segment(x,y,endX,endY);
        return (text.Intersects(Bounds, ContactTolerance) ? 20 : 0) + (route.Crosses(Bounds) ? 4 : 0)
            + (CrossesText(text) ? 4 : 0) + (Lines.Any(route.Crosses) ? 1 : 0);
    }

    private DrawingBounds Ink => TextInk(Bounds);

    private static DrawingBounds TextInk(DrawingBounds box) =>
        box.Inset(DrawingAnnotationRules.TextClearance-DrawingAnnotationRules.LeaderTextClearance);

    internal bool CrossesText(DrawingBounds text)
    {
        var inside=TextInk(text);
        if(!inside.Valid || !NearLines(inside)) return false;
        foreach(var line in Lines)
            if(line.Crosses(inside)) return true;
        return false;
    }

    private readonly struct Segment
    {
        private readonly double x1, y1, x2, y2;
        internal double Left => Math.Min(x1,x2);
        internal double Right => Math.Max(x1,x2);
        internal double Low => Math.Min(y1,y2);
        internal double High => Math.Max(y1,y2);

        internal (double X, double Y)[] Endpoints => new[] { (x1,y1), (x2,y2) };

        internal Segment(double x1, double y1, double x2, double y2)
        {
            this.x1 = x1;
            this.y1 = y1;
            this.x2 = x2;
            this.y2 = y2;
        }

        internal bool Measurement(int axis,out double rail,out double start,out double end)
        {
            start=axis==0 ? x1 : y1;
            end=axis==0 ? x2 : y2;
            rail=axis==0 ? y1 : x1;
            return Math.Abs(rail-(axis==0 ? y2 : x2))<=DrawingAnnotationRules.StationTolerance &&
                Math.Abs(end-start)>DrawingAnnotationRules.StationTolerance;
        }

        internal bool Crosses(Segment b) => DrawingAnnotationRules.LeadersCross(x1,y1,x2,y2,b.x1,b.y1,b.x2,b.y2);

        internal bool Crosses(DrawingBounds bounds)
        {
            if(Math.Max(x1,x2)<=bounds.Left || Math.Min(x1,x2)>=bounds.Right ||
                Math.Max(y1,y2)<=bounds.Bottom || Math.Min(y1,y2)>=bounds.Top) return false;
            double enter = 0, leave = 1;
            return Clip(x1, x2, bounds.Left, bounds.Right, ref enter, ref leave)
                && Clip(y1, y2, bounds.Bottom, bounds.Top, ref enter, ref leave);
        }

        private static bool Clip(double start, double end, double low, double high, ref double enter, ref double leave)
        {
            var delta = end - start;
            if (Math.Abs(delta) < 1e-8) return start > low && start < high;
            var a = (low - start) / delta;
            var b = (high - start) / delta;
            enter = Math.Max(enter, Math.Min(a, b));
            leave = Math.Min(leave, Math.Max(a, b));
            return leave > enter;
        }
    }

    internal static void Check(List<DrawingDimensionLabel> labels, List<(IView View, DrawingBounds Bounds)> outlines,
        DrawingBounds page, DrawingBounds title, double viewBorder, string name, List<string> findings)
    {
        var viewNames = labels.Select(label => label.View).Distinct().ToDictionary(view => view, view => view.GetName2());
        foreach (var label in labels)
        {
            var heading = name + " · " + viewNames[label.View] + " · 尺寸「" + label.Text + "」";
            if (page.Valid && !page.Contains(label.Bounds, ContactTolerance))
                findings.Add(heading + "文字超出图页。");
            if (title.Valid && label.Bounds.Intersects(title, ContactTolerance))
                findings.Add(heading + "文字进入标题栏区域。");
            if (outlines.Any(item => !ReferenceEquals(item.View, label.View) && item.Bounds.Valid
                && label.Bounds.Intersects(item.Bounds.Inset(viewBorder), ContactTolerance)))
                findings.Add(heading + "文字进入相邻视图。");
            if (labels.Any(other => other != label && other.CrossesText(label.Bounds)))
                findings.Add(heading + "文字与其他尺寸线或引线相交。");
        }
        foreach(var view in labels.GroupBy(label=>label.View))
        {
            var local=view.ToArray();
            for (var i = 0; i < local.Length; i++)
            for (var j = i + 1; j < local.Length; j++)
                if(local[i].RailConflict(local[j]))
                    findings.Add(name+" · "+viewNames[view.Key]+" · "+DrawingAnnotationRules.RailConflictFinding+
                        "（"+local[i].Text+" / "+local[j].Text+"）");
                else if (local[i].CrossesLeader(local[j]))
                    findings.Add(name+" · "+viewNames[view.Key]+(local[i].holeNote || local[j].holeNote ? " · 孔说明引线交叉（" :
                        local[i].Ordinate || local[j].Ordinate ? " · 坐标引线交叉（" : " · 尺寸引线交叉（")+
                        local[i].Text+" / "+local[j].Text+"）。");
        }
        foreach(var body in outlines)
        {
            var box=body.Bounds.Inset(viewBorder);
            foreach(var band in labels.Where(o=>o.ColumnLabel && ReferenceEquals(o.View,body.View) &&
                (o.Bounds.Right<=box.Left || o.Bounds.Left>=box.Right))
                .GroupBy(o=>(Left:o.Bounds.X<box.X,High:o.Bounds.Y>box.Y)))
            {
                var row=band.OrderBy(o=>o.Bounds.Y).ToArray();
                for(int i=1;i<row.Length;i++)
                {
                    var a=row[i-1].Bounds;
                    var b=row[i].Bounds;
                    var offset=band.Key.Left?a.Left-b.Left:a.Right-b.Right;
                    if(Math.Abs(offset)<=DrawingAnnotationRules.AlignmentTolerance ||
                        !DrawingAnnotationRules.NearbyLabel(offset,b.Y-a.Y,RowStep)) continue;
                    findings.Add(name+" · "+viewNames[body.View]+" · V04 同侧孔说明未对齐，请核对「"+
                        row[i-1].Text+"」与「"+row[i].Text+"」的文字列。");
                }
            }
        }
        var ordered = labels.OrderBy(label => label.Bounds.Left).ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            var first = ordered[i];
            for (var j = i + 1; j < ordered.Length && ordered[j].Bounds.Left < first.Bounds.Right; j++)
            {
                var second = ordered[j];
                if (first.Bounds.Intersects(second.Bounds, ContactTolerance))
                    findings.Add(name + " · 尺寸文字重叠（" + first.Text + " / " + second.Text + "）。");
            }
        }
    }
}
