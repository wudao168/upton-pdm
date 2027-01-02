using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensionLabel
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
    private string ordinateGroup;

    // D204/D208 复用本次读取的原生读数、箭尖和组名。折弯后的文字坐标不用于判定零点。
    internal static void CheckChainAxes(IEnumerable<DrawingDimensionLabel> labels,IView view,DrawingBounds body,
        DrawingReadback audit,string prefix,List<string> findings)
    {
        var candidates=labels.Where(l=>ReferenceEquals(l.View,view) &&
            (l.Ordinate || l.type==swDimensionType_e.swOrdinateDimension) && l.sourceDimension!=null &&
            l.Annotation!=null && !audit.Overridden(l.sourceDimension) && !audit.Dangling(l.Annotation)).ToArray();
        if(candidates.Length==0) return;
        var scale=audit.Scale(view);
        if(!(scale>0)) return;
        foreach(var h in new[]{true,false})
        {
            var kind=h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension;
            bool InAxis(DrawingDimensionLabel l)=>audit.OrdinateDirections.TryGetValue(l.sourceDimension,out var axisKind)
                ? axisKind==(int)kind : l.type==kind;
            var members=candidates.Where(InAxis).ToArray();
            if(members.Length==0) continue;
            var axis=prefix+(h?"X":"Y")+" · ";
            var extent=h?body.Width:body.Height;
            var middle=h?body.Y:body.X;
            var counts=new int[2];
            var overall=0;
            var origins=new List<double>();
            foreach(var group in members.GroupBy(l=>
            {
                var rail=h?l.ordinateRail.Y:l.ordinateRail.X;
                return (double.IsNaN(rail)?l.Position[h?1:0]:rail)>middle?1:0;
            }))
            {
                var values=new List<double>();
                foreach(var member in group)
                {
                    var d=member.sourceDimension;
                    var value=audit.Value(d);
                    if(audit.CheckedOrdinates.TryGetValue(d,out var proven))
                    {
                        origins.Add(proven.Origin);
                        value=(proven.Target-proven.Origin)/scale;
                    }
                    if(DrawingAnnotationRules.LocationReading(value,extent,scale)) values.Add(value);
                    else if(Math.Abs(Math.Abs(value)*scale-extent)<=DrawingAnnotationRules.StationTolerance*scale)
                        overall++;
                }
                counts[group.Key]=DrawingAnnotationRules.CountLocations(values,DrawingAnnotationRules.StationTolerance);
            }
            if(origins.Count>1 && origins.Max()-origins.Min()>DrawingAnnotationRules.StationTolerance*scale)
                findings.Add(axis+"D203 同向坐标组的零位不一致，请核对实体基准及独立加工要求。");
            if(DrawingAnnotationRules.RailOverloaded(Math.Max(counts[0],counts[1]),extent) &&
                !DrawingAnnotationRules.RailOverloaded(Math.Min(counts[0],counts[1])+1,extent))
                findings.Add(axis+"D204 坐标集中在一侧，请核对"+(h?"上下":"左右")+"两侧净空及可分流站位。");
            if(overall>1) findings.Add(axis+"D207 同方向出现多个全跨度读数，请核实外缘引用与独立公差。");
            var stations=candidates.Where(l=>l.ordinateGroup!=null &&
                (InAxis(l) || l.type==swDimensionType_e.swOrdinateDimension && !audit.OrdinateDirections.ContainsKey(l.sourceDimension)))
                .Select(l=>(l.ordinateGroup,h?l.ordinateRail.Y:l.ordinateRail.X,
                    h?l.ordinateRail.X:l.ordinateRail.Y,audit.Value(l.sourceDimension),
                    l.type==swDimensionType_e.swOrdinateDimension)).ToArray();
            var edges=h?new[]{body.Left,body.Right}:new[]{body.Bottom,body.Top};
            if(edges.Any(edge=>DrawingAnnotationRules.IsolatedOverallAtEdge(stations,edge,extent,scale)))
                findings.Add(axis+DrawingAnnotationRules.IsolatedOverallFinding);
        }
    }

    private (double X,double Y) ordinateRail=(double.NaN,double.NaN);
    private (double X,double Y,double Radius)? diameterCircle;
    private bool SharedCenterOnly(DrawingDimensionLabel other) =>
        diameterCircle is { } a && other.diameterCircle is { } b && DrawingAnnotationRules.CommonDiameterCenter(a,b)
        && Lines.All(x=>other.Lines.All(y=>!x.Crosses(y) || x.CrossAtCenter(y,a.X,a.Y)));

    private bool CrossesRail(DrawingDimensionLabel other)
    {
        if(!Routed || Ordinate || other.LinearAxis<0 || !NearLines(other.lineBounds)) return false;
        foreach(var r in other.railSegments)
        {
            if(Math.Abs(r.Rail-other.Position[1-other.LinearAxis])>DrawingAnnotationRules.AlignmentTolerance) continue;
            var segment=other.LinearAxis==0 ? new Segment(r.Start,r.Rail,r.End,r.Rail) :
                new Segment(r.Rail,r.Start,r.Rail,r.End);
            if(IntersectsLine(segment)) return true;
        }
        return false;
    }

    private bool RailConflict(DrawingDimensionLabel other,double shift=0)
    {
        if(LinearAxis<0 || LinearAxis!=other.LinearAxis || !ReferenceEquals(View,other.View)) return false;
        foreach(var line in railSegments)
        foreach(var segment in other.railSegments)
            if(DrawingAnnotationRules.LinearRailOverlap(line.Rail+shift,line.Start,line.End,
                segment.Rail,segment.Start,segment.End)) return true;
        return false;
    }

    private static (double Start,double End)? ReadArrowSpan(IDisplayDimension dimension,int axis) =>
        ReadArrowSpan(dimension,axis,out _);

    private static (double Start,double End)? ReadArrowSpan(IDisplayDimension dimension,int axis,out double rail)
    {
        rail=double.NaN;
        if(dimension.GetDisplayData() is not IDisplayData data || data.GetArrowHeadCount()!=2 ||
            data.GetArrowHeadAtIndex2(0) is not double[] {Length:>=2} first ||
            data.GetArrowHeadAtIndex2(1) is not double[] {Length:>=2} last ||
            !(DrawingAnnotationRules.ArrowSpan(first,last,1)>0) ||
            Math.Abs(first[1-axis]-last[1-axis])>DrawingAnnotationRules.AlignmentTolerance) return null;
        rail=(first[1-axis]+last[1-axis])/2;
        return (Math.Min(first[axis],last[axis]),Math.Max(first[axis],last[axis]));
    }

    private bool ColumnLabel => DrawingAnnotationRules.ColumnCandidate(
        type==swDimensionType_e.swDiameterDimension,holeNote,Ordinate,textAngle,Bounds.Width);

    private bool Routed => holeNote || Ordinate ||
        type is swDimensionType_e.swDiameterDimension or swDimensionType_e.swRadialDimension or swDimensionType_e.swChamferDimension;
    internal IView View { get; }
    internal IAnnotation Annotation { get; }
    internal string Text { get; }
    internal double[] Position { get; private set; }
    internal DrawingBounds Bounds { get; private set; }
    private bool Ordinate => type == swDimensionType_e.swHorOrdinateDimension || type == swDimensionType_e.swVertOrdinateDimension;
    private Segment[] Lines { get; set; }
    internal DrawingBounds Envelope => Lines.Length==0 ? Bounds : Bounds.Union(lineBounds.Inset(-.00001));
    internal bool LayoutContact(DrawingDimensionLabel peer) => peer!=this &&
        (Bounds.Intersects(peer.Bounds,ContactTolerance) || CrossesText(peer.Bounds) ||
         peer.CrossesText(Bounds) || RailConflict(peer) || CrossesLeader(peer));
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

    internal double RailBias(DrawingDimensioner.LinearSpan span,double step) =>
        LinearAxis==(span.Horizontal?0:1) ? DrawingAnnotationRules.RailOffset(railSegments,
            Position[1-LinearAxis],span.Start,span.End,step) : 0;

    internal static void CheckDeferredCenters(IModelDoc2 document,IReadOnlyList<DrawingDimensionLabel> labels,
        IView[] views,double border,DrawingBounds page,DrawingBounds title,DrawingAnnotationRules.LinearPitch pitch)
    {
        if(!page.Valid) return;
        // 最终重建后的两箭尖和实际字框决定是否居中，覆盖所有独立线性尺寸。
        var obstacles=views.Select(v=>DrawingBounds.Read(v).Inset(border)).ToArray();
        var currentViews=new HashSet<IView>(views);
        foreach(var item in labels)
        {
            var d=item.sourceDimension;
            var axis=item.LinearAxis;
            if(d==null || !currentViews.Contains(item.View) || !item.movable || item.Ordinate || d.DisplayAsChain ||
                d.GetOverride() || !d.ShowDimensionValue || d.IsHoleCallout()) continue;
            var kind=(swDimensionType_e)d.Type2;
            var linearDiameter=item.isLinearDiameter || kind==swDimensionType_e.swDiameterDimension && d.DisplayAsLinear;
            if(!linearDiameter && kind is not (swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or
                swDimensionType_e.swVertLinearDimension)) continue;
            (double Start,double End)? SpanAt(int measurement,out double rail) =>
                linearDiameter?ReadLinearDiameterSpan(item.View,d,measurement,out rail):ReadArrowSpan(d,measurement,out rail);
            if(axis<0 && linearDiameter)
            {
                if(SpanAt(0,out _) is { } x && x.End>x.Start) axis=0;
                else if(SpanAt(1,out _) is { } y && y.End>y.Start) axis=1;
            }
            if(axis<0) continue;
            if(SpanAt(axis,out var originalRail) is not { } actual ||
                Read(item.View,d,item.Annotation) is not DrawingDimensionLabel drawn || drawn.Text!=item.Text ||
                !drawn.movable) continue;
            item.AdoptPlacement(drawn);
            if(!CanCenterOnRail(d,actual.End-actual.Start,axis==0?item.Bounds.Width:item.Bounds.Height,pitch)) continue;
            if(DrawingAnnotationRules.CenteredOnSpan(actual.Start,actual.End,axis==0?item.Bounds.X:item.Bounds.Y)) continue;
            var p=item.Position;
            var target=(double[])p.Clone();
            target[axis]=(actual.Start+actual.End)*.5;
            var originalCenter=d.CenterText;
            var accepted=false;
            IModelView canvas=null;
            var enable=false;
            double InkCenter(DrawingDimensionLabel label)=>axis==0?label.Bounds.X:label.Bounds.Y;
            bool Accept(DrawingDimensionLabel moved)
            {
                if(moved==null || !moved.movable || moved.Text!=item.Text ||
                    !DrawingAnnotationRules.CenteredOnSpan(actual.Start,actual.End,InkCenter(moved)) ||
                    !DrawingAnnotationRules.RetainsWitnesses(actual,SpanAt(axis,out var rail)) ||
                    Math.Abs(rail-originalRail)>DrawingAnnotationRules.AlignmentTolerance ||
                    !page.Contains(moved.Bounds,0) || title.Valid && title.Intersects(moved.Bounds,0) ||
                    obstacles.Any(b=>b.Valid && b.Intersects(moved.Bounds,0)) ||
                    labels.Any(o=>o!=item && (o.Bounds.Intersects(moved.Bounds,-DrawingAnnotationRules.TextGap(o.View==item.View)) ||
                        o.CrossesText(moved.Bounds)))) return false;
                item.AdoptPlacement(moved);
                return true;
            }
            try
            {
                if(originalCenter) d.CenterText=false;
                if(!item.Annotation.SetPosition2(target[0],target[1],target[2])) continue;
                d.CenterText=true;
                accepted=Accept(Read(item.View,d,item.Annotation));
                if(!accepted)
                {
                    // 普通线性和线性直径共用实绘字框校正，继续保护原箭尖、读数及尺寸线。
                    canvas=document.ActiveView as IModelView;
                    enable=canvas!=null && !canvas.EnableGraphicsUpdate;
                    if(enable) canvas.EnableGraphicsUpdate=true;
                    d.CenterText=false;
                    document.GraphicsRedraw2();
                    for(int attempt=0;attempt<2 && !accepted;attempt++)
                    {
                        var current=Read(item.View,d,item.Annotation);
                        if(current==null || current.Text!=item.Text ||
                            !DrawingAnnotationRules.RetainsWitnesses(actual,SpanAt(axis,out var rail))) break;
                        var next=(double[])current.Position.Clone();
                        next[axis]+=target[axis]-InkCenter(current);
                        next[1-axis]+=originalRail-rail;
                        if(!item.Annotation.SetPosition2(next[0],next[1],next[2])) break;
                        document.GraphicsRedraw2();
                        accepted=Accept(Read(item.View,d,item.Annotation));
                    }
                }
                if(accepted) PluginDiagnosticLog.Record("尺寸避让后居中",item.Text);
            }
            finally
            {
                if(!accepted)
                {
                    d.CenterText=false;
                    item.Annotation.SetPosition2(p[0],p[1],p[2]);
                    if(originalCenter) d.CenterText=true;
                }
                if(enable) canvas.EnableGraphicsUpdate=false;
            }
        }
    }

    internal int DiameterScore(IReadOnlyList<DrawingDimensionLabel> labels,DrawingDimensionLabel previous)
    {
        var score=0;
        foreach(var other in labels)
        {
            if(other==previous) continue;
            if(Bounds.Intersects(other.Bounds,-DrawingAnnotationRules.TextGap(ReferenceEquals(View,other.View))) || CrossesText(other.Bounds) ||
                other.CrossesText(Bounds)) return 100;
            if(CrossesLeader(other) && !SharedCenterOnly(other) || CrossesRail(other)) score++;
        }
        return score;
    }

    private static (double Start,double End)? ReadLinearDiameterSpan(IView view,IDisplayDimension d,int axis,
        out double rail,DrawingReadback saved=null) =>
        ReadArrowSpan(d,axis,out rail)??DrawingDimensioner.VisibleDiameterWitnesses(view,d,axis,out rail,saved);

    internal static void ReviewLinearDiameterCenters(IView view,IReadOnlyList<DrawingDimensionLabel> labels,
        DrawingBounds[] obstacles,DrawingBounds page,DrawingBounds title,DrawingAnnotationRules.LinearPitch pitch,
        DrawingReadback saved,List<string> findings)
    {
        foreach(var ink in labels.Where(l=>l.View==view && l.isLinearDiameter && l.movable))
        {
            var d=ink.sourceDimension;
            if(d==null || saved.Overridden(d) || !d.ShowDimensionValue || d.DisplayAsChain || saved.Callout(d)) continue;
            for(var axis=0;axis<2;axis++)
            {
                if(ReadLinearDiameterSpan(view,d,axis,out _,saved) is not { } actual || actual.End<=actual.Start) continue;
                var center=axis==0?ink.Bounds.X:ink.Bounds.Y;
                if(!DrawingAnnotationRules.CenteredOnSpan(actual.Start,actual.End,center) &&
                    CanCenterOnRail(d,actual.End-actual.Start,axis==0?ink.Bounds.Width:ink.Bounds.Height,pitch))
                {
                    var shift=(actual.Start+actual.End)/2-center;
                    var box=ink.Bounds.Offset(axis==0?shift:0,axis==1?shift:0);
                    if(page.Contains(box,0) && (!title.Valid || !title.Intersects(box,0)) &&
                        !obstacles.Any(b=>b.Valid && b.Intersects(box,0)) && !labels.Any(o=>o!=ink &&
                            (o.Bounds.Intersects(box,-DrawingAnnotationRules.TextGap(o.View==view)) || o.CrossesText(box))))
                    {
                        var finding=saved.ViewName(view)+" · D87 "+ink.Text+" 文字偏离真实直径跨度中点，请核对居中位置。";
                        if(!findings.Contains(finding)) findings.Add(finding);
                    }
                }
                break;
            }
        }
    }

    private bool hasTolerance;
    internal void AdoptPlacement(DrawingDimensionLabel moved)
    {
        Bounds=moved.Bounds;
        Position=moved.Position;
        Lines=moved.Lines;
        lineBounds=moved.lineBounds;
        railSegments=moved.railSegments;
        ordinateRail=moved.ordinateRail;
        ordinateGroup=moved.ordinateGroup;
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
        var kind=audit?.Kind(dimension) ?? DrawingDimensioner.SheetKind(view,dimension);
        var factor=0d;
        bool linearDiameter=false;
        if(kind==swDimensionType_e.swDiameterDimension)
        {
            try
            {
                linearDiameter=dimension.DisplayAsLinear;
                if(linearDiameter && annotation.GetTextFormat(0) is ITextFormat format) factor=format.WidthFactor;
            }
            catch(System.Runtime.InteropServices.COMException) { linearDiameter=true; /* 未核实表达方式时不参与引线移动。 */ }
        }
        // 单行倒角的实测起点已经含文字肩偏移，字宽仍须使用对应文档格式。
        if(kind==swDimensionType_e.swChamferDimension && annotation.GetTextFormat(0) is ITextFormat chamferFormat)
            factor=chamferFormat.WidthFactor;
        double textHeight=0;
        var originalCount=data.GetTextCount();
        var count = originalCount; // D247 偏差和配合代号可能在多行孔标注的末尾。
        var full=audit!=null ? new string[count] : null;
        var heights=full!=null ? new double[count] : null;
        var baselines=full!=null ? new (double Level,double Angle,bool Located)[count] : null;
        for (var i = 0; i < count; i++)
        {
            var run = data.GetTextAtIndex(i);
            if (full!=null) full[i]=run;
            if (string.IsNullOrWhiteSpace(run)) continue;
            var height = data.GetTextHeightAtIndex(i);
            if(heights!=null) heights[i]=height;
            if (height <= 0 || double.IsNaN(height) || height > 0.04) { audit?.RenderedText.MissingPosition(); continue; }
            textHeight=Math.Max(textHeight,height);
            var glyphs=DisplaySymbol.Replace(run,"Ø");
            var width=DrawingAnnotationRules.InkWidth(glyphs,height);
            var point = data.GetTextPositionAtIndex(i) as double[];
            var x = position[0] - width / 2;
            var y = position[1];
            var located=false;
            if (point?.Length >= 2)
            {
                // SW2022 returns the runs in sheet coordinates for dimensions.
                // Some annotation providers return offsets from the parent origin.
                if (Math.Abs(point[0] - position[0]) < 0.06 && Math.Abs(point[1] - position[1]) < 0.06)
                { x = point[0]; y = point[1]; located=true; }
                else if (Math.Abs(point[0]) < 0.035 && Math.Abs(point[1]) < 0.035)
                { x = point[0] + position[0]; y = point[1] + position[1]; located=true; }
            }
            var runAngle = data.GetTextAngleAtIndex(i);
            var cos = Math.Cos(runAngle);
            var sin = Math.Sin(runAngle);
            if(factor>0 && located)
            {
                var ink=DrawingAnnotationRules.DiameterInk(glyphs,height,factor);
                x+=ink.Offset*cos;
                y+=ink.Offset*sin;
                width=ink.Width;
            }
            if(located && baselines!=null) baselines[i]=(y*cos-x*sin,runAngle,true);
            if(located) audit?.RenderedText.Add(view,run,x,y,width,height,runAngle);
            else audit?.RenderedText.MissingPosition();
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
        if (full!=null)
        {
            audit.CaptureRuns(dimension,full,i=>heights[i],baselines);
        }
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
        var result=new DrawingDimensionLabel(view, annotation, kind, position,
            bounds.Inset(-DrawingAnnotationRules.TextClearance), string.Concat(text).Replace("<MOD-DIAM>", "⌀").Trim(),
            angle, !(audit?.Dangling(annotation) ?? annotation.IsDangling()), lines.ToArray())
            { sourceDimension=dimension, isLinearDiameter=linearDiameter,nativeHeight=textHeight };
        result.hasTolerance=DrawingAnnotationRules.ToleranceInk(result.Text) ||
            audit!=null && (audit.DeviationHeights.ContainsKey(dimension) || audit.FitHeights.ContainsKey(dimension));
        if((result.Ordinate || kind==swDimensionType_e.swOrdinateDimension) && data.GetArrowHeadCount()==1 && data.GetArrowHeadAtIndex2(0) is double[] {Length:>=2} tip)
        {
            var name=audit?.SelectionName(dimension)??dimension.GetNameForSelection();
            if(DrawingDimensioner.NativeRailOwner(name,view.GetName2()) is string owner)
            {
                result.ordinateGroup=owner;
                result.ordinateRail=(tip[0],tip[1]);
            }
        }
        if(audit!=null && result.type==swDimensionType_e.swDiameterDimension &&
            audit.ArrowPairs.TryGetValue(dimension,out var pair) && !dimension.DisplayAsLinear)
            result.diameterCircle=CircleFromArrows(pair.First,pair.Last);
        return result;
    }

    internal static IReadOnlyList<DrawingDimensionLabel> Arrange(IView[] views, DrawingBounds page, DrawingBounds title, double viewBorder,
        ICollection<string> createdNotes, IReadOnlyDictionary<IDisplayDimension,DrawingDimensioner.LinearSpan> ranges,
        IReadOnlyDictionary<IView,DrawingBounds> projections,DrawingAnnotationRules.LinearPitch pitch,
        Action<IReadOnlyList<DrawingDimensionLabel>> checkCircles=null,ISet<IDisplayDimension> controls=null,
        Dictionary<(IView,IDisplayDimension,DrawingBounds),int> attempts=null,DrawingBounds[] tableSpace=null)
    {
        var modelBodies = views.Select(view => (View: view, Bounds: projections.TryGetValue(view,out var exact) ?
            exact : DrawingBounds.Read(view).Inset(viewBorder))).ToArray();
        // 孔表参与净空判定，不作为引用或尺寸分组所属视图。
        var bodies=tableSpace==null || tableSpace.Length==0?modelBodies:
            modelBodies.Concat(tableSpace.Select(b=>(View:(IView)null,Bounds:b))).ToArray();
        var entries = views.SelectMany(view => DrawingDimensioner.Dimensions(view)
            .Select(dimension => (Dimension: dimension, Label: Read(view, dimension, dimension.GetAnnotation() as IAnnotation))))
            .Where(item => item.Label != null).ToArray();
        if(controls?.Count>0)
            foreach(var e in entries)
                if(controls.Contains(e.Dimension)) e.Label.hasTolerance=true;
        // 先把已存在的孔说明作为障碍。尺寸移位不能侵入后续才重排的孔说明和首孔方向引线。
        var viewNotes=views.SelectMany(view=>
                (view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>()
                .Select(note=>(View:view,Note:note,Label:ReadHoleNote(view,note))))
            .ToArray();
        var holeNotes=viewNotes.Where(row=>row.Label!=null).ToArray();
        var labels = entries.Select(item => item.Label).Concat(holeNotes.Select(row=>row.Label))
            .Concat(viewNotes.Where(r=>r.Label==null).Select(r=>ReadHoleNote(r.View,r.Note,ordinary:true)).Where(l=>l!=null))
            .Concat(views.SelectMany(v=>DrawingGeometricControls.FromView(v,true).Labels)).ToArray();

        AttachAxes(views,labels,pitch.Step);
        // 仅在实际交点已确认后读取相邻直径的箭尖。试排成功后丢弃该尺寸的旧坐标。
        var rings=new Dictionary<DrawingDimensionLabel,(double X,double Y,double Radius)?>();
        bool OnlySharedCenter(DrawingDimensionLabel label,IDisplayDimension dimension,
            (double X,double Y,double Radius) center)
        {
            if(label.type!=swDimensionType_e.swDiameterDimension || dimension.DisplayAsLinear) return false;
            rings[label]=center;
            var found=false;
            foreach(var other in labels)
            {
                if(other==label) continue;
                if(label.CrossesText(other.Bounds) || other.CrossesText(label.Bounds)) return false;
                if(!label.CrossesLeader(other)) continue;
                if(other.type!=swDimensionType_e.swDiameterDimension) return false;
                if(!rings.TryGetValue(other,out var peer))
                {
                    var d=entries.FirstOrDefault(e=>e.Label==other).Dimension;
                    rings[other]=peer=d==null || d.DisplayAsLinear ? null : ReadLeaderAnchor(d);
                }
                if(peer is not { } circle || !DrawingAnnotationRules.CommonDiameterCenter(center,circle)) return false;
                foreach(var a in label.Lines)
                foreach(var b in other.Lines)
                {
                    if(!a.Crosses(b)) continue;
                    if(!a.CrossAtCenter(b,center.X,center.Y)) return false;
                    found=true;
                }
            }
            return found;
        }

        // 移动长引线后可能压到已排好的读数。只对仍被穿过的读数再做一次局部修正。
        var locked=new HashSet<DrawingDimensionLabel>();
        var railAttempts=new HashSet<(IDisplayDimension,long,long)>();
        bool FirstAttempt(IDisplayDimension d,double x,double y) =>
            railAttempts.Add((d,(long)Math.Round(x*1e6),(long)Math.Round(y*1e6)));
        var clock=System.Diagnostics.Stopwatch.StartNew();
        var missing=entries.Where(e=>e.Label.LinearAxis>=0 && !ranges.ContainsKey(e.Dimension)).Select(e=>e.Label.Text).ToArray();
        if(missing.Length>0) PluginDiagnosticLog.Record("尺寸分层","无法核实跨度或引用 · "+string.Join("、",missing));
        long writes=0,reads=0;
        var outlines=bodies.Select(b=>b.Bounds).ToArray();
        foreach(var body in modelBodies.Where(b=>b.Bounds.Valid))
            ReviewRailSides(body.View,body.Bounds,entries.Where(e=>e.Label.View==body.View && ranges.ContainsKey(e.Dimension))
                .Select(e=>ranges[e.Dimension]),labels,outlines,page,title,pitch);
        foreach(var body in modelBodies.Where(b=>b.Bounds.Valid))
        foreach(var group in entries.Where(e=>ReferenceEquals(e.Label.View,body.View) && e.Label.movable &&
            ranges.TryGetValue(e.Dimension,out var s) && s.ChainAnchor==null && s.Outside(body.Bounds) &&
            (e.Label.LinearAxis==(s.Horizontal?0:1) || e.Label.type==swDimensionType_e.swDiameterDimension &&
                e.Dimension.DisplayAsLinear)).GroupBy(e=>(Horizontal:ranges[e.Dimension].Horizontal,High:ranges[e.Dimension].Side(body.Bounds))))
        {
            var row=group.OrderBy(e=>ranges[e.Dimension].Length).ThenByDescending(e=>e.Label.hasTolerance).ToArray();
            var levels=DrawingAnnotationRules.VisualLayers(row.Select(e=>(ranges[e.Dimension].Start,ranges[e.Dimension].End)).ToArray(),
                row.Select(e=>group.Key.Horizontal?e.Label.Bounds.Width:e.Label.Bounds.Height).ToArray(),pitch.Arrow);
            var along=group.Key.Horizontal?0:1;
            var normal=1-along;
            var sign=group.Key.High?1:-1;
            var edge=along==0?(sign>0?body.Bounds.Top:body.Bounds.Bottom):(sign>0?body.Bounds.Right:body.Bounds.Left);
            var plan=new List<(int Index,double[] Point,bool Center,DrawingBounds Box)>();
            var biases=row.Select(e=>e.Label.RailBias(ranges[e.Dimension],pitch.Step)).ToArray();
            for(int i=0;i<row.Length;i++)
            {
                var item=row[i];
                var s=ranges[item.Dimension];
                var ink=item.Label.Bounds;
                var p=(double[])item.Label.Position.Clone();
                p[normal]=edge+sign*pitch.At(levels[i])-biases[i];
                var width=along==0?ink.Width:ink.Height;
                var center=CanCenterOnRail(s,width,pitch);
                var middle=(s.Start+s.End)/2;
                var gap=width/2+DrawingAnnotationRules.NeighbourTextGap;
                var side=middle>(along==0?body.Bounds.X:body.Bounds.Y)?1:-1;
                var choices=new[]{middle,middle+side*(s.Length/2+gap),middle-side*(s.Length/2+gap)};
                for(int k=center?0:1;k<choices.Length;k++)
                {
                    p[along]=choices[k];
                    var box=ink.Offset(p[0]-(along==0?ink.X:item.Label.Position[0]),p[1]-(along==1?ink.Y:item.Label.Position[1]));
                    var obstruction=!page.Contains(box,0)?"图框":title.Valid && title.Intersects(box,ContactTolerance)?"标题栏":
                        bodies.Any(b=>b.Bounds.Valid && b.Bounds.Intersects(box,ContactTolerance))?"视图轮廓":
                        plan.Any(other=>other.Box.Intersects(box,ContactTolerance))?"同组文字":
                        locked.Any(other=>other.Bounds.Intersects(box,ContactTolerance))?"相邻组文字":null;
                    if(obstruction!=null)
                    {
                        if(k==0) PluginDiagnosticLog.Record("尺寸居中避让",item.Label.Text+" · "+obstruction);
                        continue;
                    }
                    plan.Add((i,p,k==0,box));
                    break;
                }
            }
            var placedRails=new Dictionary<int,DrawingAnnotationRules.RailBand>();
            void AcceptRail(int level,double offset)
            {
                placedRails[level]=placedRails.TryGetValue(level,out var band)?band.Include(offset):new DrawingAnnotationRules.RailBand(offset);
            }
            // D84 原生智能箭头先尝试居中。SW 实际绘制仍无法居中时，再按同一层两端试排。
            for(int attempt=0;attempt<plan.Count;attempt++)
            {
                var move=plan[attempt];
                var (d,label)=row[move.Index];
                var p=move.Point;
                var old=label.Position;
                var s=ranges[d];
                if(biases[move.Index]!=0) PluginDiagnosticLog.Record("尺寸线校正",label.Text+" · 偏移 "+biases[move.Index]*1000);
                if(!move.Center) PluginDiagnosticLog.Record("尺寸外置",label.Text+" · "+(s.Length<move.Box.Width && along==0 || s.Length<move.Box.Height && along==1?"跨度不足":"文字净空不足"));
                var level=levels[move.Index];
                var offset=sign*(old[normal]+biases[move.Index]-edge);
                if(Math.Abs(old[normal]-p[normal])<=DrawingAnnotationRules.AlignmentTolerance &&
                   DrawingAnnotationRules.FitsRail(placedRails,level,offset,pitch) &&
                    Math.Abs(old[along]-p[along])<=DrawingAnnotationRules.CenterTolerance &&
                    (!move.Center || DrawingAnnotationRules.CenteredOnSpan(s.Start,s.End,along==0?label.Bounds.X:label.Bounds.Y)))
                { AcceptRail(level,offset); locked.Add(label); continue; }
                if(!FirstAttempt(d,p[0],p[1])) continue;
                var wasCentered=d.CenterText;
                var accepted=false;
                try
                {
                    var start=clock.ElapsedTicks;
                    if(wasCentered && !move.Center) d.CenterText=false;
                    var railPlaced=label.Annotation.SetPosition2(p[0],p[1],p[2]);
                    if(railPlaced && move.Center) d.CenterText=true;
                    writes+=clock.ElapsedTicks-start;
                    if(!railPlaced) continue;
                    start=clock.ElapsedTicks;
                    var moved=Read(label.View,d,label.Annotation);
                    reads+=clock.ElapsedTicks-start;
                    if(moved==null || !moved.movable || moved.Text!=label.Text) continue;
                    offset=sign*(moved.Position[normal]+moved.RailBias(s,pitch.Step)-edge);
                    if(move.Center && !DrawingAnnotationRules.CenteredOnSpan(s.Start,s.End,along==0?moved.Bounds.X:moved.Bounds.Y) ||
                        !DrawingAnnotationRules.FitsRail(placedRails,level,offset,pitch) ||
                        !page.Contains(moved.Bounds,0) || title.Valid && title.Intersects(moved.Bounds,ContactTolerance) ||
                        bodies.Any(b=>b.Bounds.Valid && b.Bounds.Intersects(moved.Bounds,0)) ||
                        locked.Any(o=>o.Bounds.Intersects(moved.Bounds,ContactTolerance))) continue;
                    AcceptRail(level,offset);
                    accepted=true;
                    label.AdoptPlacement(moved);
                    s.Position=label.Position;
                    locked.Add(label);
                }
                finally
                {
                    if(!accepted)
                    {
                        var restored=label.Annotation.SetPosition2(old[0],old[1],old[2]);
                        d.CenterText=wasCentered;
                        if(restored && move.Center && label.LinearAxis==along)
                        {
                            var width=along==0?label.Bounds.Width:label.Bounds.Height;
                            var middle=(s.Start+s.End)*.5;
                            foreach(var target in DrawingAnnotationRules.ExteriorCenters(middle,s.Start,s.End,width,pitch,true))
                            {
                                var box=move.Box.Offset(along==0?target-middle:0,along==1?target-middle:0);
                                if(!page.Contains(box,0) || title.Valid && title.Intersects(box,0) ||
                                    bodies.Any(b=>b.Bounds.Valid && b.Bounds.Intersects(box,0)) ||
                                    plan.Any(o=>o.Index!=move.Index && o.Box.Intersects(box,-DrawingAnnotationRules.TextGap(true))) ||
                                    labels.Any(l=>l!=label && (l.Bounds.Intersects(box,-DrawingAnnotationRules.TextGap(l.View==label.View)) ||
                                        l.CrossesText(box)))) continue;
                                var next=(double[])p.Clone();
                                next[along]=target;
                                plan.Add((move.Index,next,false,box));
                                break;
                            }
                        }
                        PluginDiagnosticLog.Record("尺寸分层",label.Text+" · 原生位置或净空复核未通过，已尝试恢复原位");
                    }
                }
            }
        }
        long Ms(long ticks)=>ticks*1000/System.Diagnostics.Stopwatch.Frequency;
        PluginDiagnosticLog.Record("尺寸整组排版","核实 "+locked.Count+" · 移位 "+Ms(writes)+" 毫秒 · 回读 "+Ms(reads)+" 毫秒 · 合计 "+clock.ElapsedMilliseconds+" 毫秒");
        var ordered = entries.Where(e=>!locked.Contains(e.Label)).OrderByDescending(item => !page.Contains(item.Label.Bounds,0))
            .ThenBy(item=>item.Label.hasTolerance)
            .ThenByDescending(item => labels.Any(other => other != item.Label &&
            other.Bounds.Intersects(item.Label.Bounds,ContactTolerance))).ToArray();
        var stalled=new HashSet<DrawingDimensionLabel>();
        for (var pass=0; pass<DrawingAnnotationRules.VisualRepairRounds; pass++)
        {
            var improved=false;
            foreach (var item in ordered)
            {
                if(stalled.Contains(item.Label)) continue;
                var label = item.Label;
                // 半径与倒角分别按可见圆弧及真实斜边排布。通用文字平移会改变箭尖或引线法向。
                if (!label.movable || label.type is swDimensionType_e.swOrdinateDimension or swDimensionType_e.swRadialDimension ||
                    label.NativeChamfer!=null && DrawingDimensioner.ReadChamfer(label.NativeChamfer,out _,out var bevelAngle) &&
                    DrawingDimensioner.Is45Degrees(bevelAngle)) continue;
                var own=bodies.First(b=>b.View==label.View).Bounds;
                var leader=label.MeasureLeaderConflicts(labels,label,own);
                var crossLeaders=label.Routed && !label.Ordinate && leader.Crossings>0;
                if (pass>0 && !DrawingAnnotationRules.RouteAgain(
                    labels.Any(other=>other!=label && other.CrossesText(label.Bounds)),label.Routed,crossLeaders)) continue;
                var conflicts=Conflicts(label,label.Bounds,labels,bodies,page,title);
                if (!DrawingAnnotationRules.NeedsTextMove(label.Ordinate,conflicts,
                    label.Ordinate && conflicts==0 && labels.Any(other=>other!=label && label.CrossesText(other.Bounds)))) continue;
                var oldScore = conflicts + leader.Cost;
                if (oldScore == 0) continue;
                var previous = label.Position;
                var overlaps = labels.Count(other => other != label && label.Bounds.Intersects(other.Bounds,ContactTolerance));
                var crossingsOnly=crossLeaders && conflicts==0 && overlaps==0;
                var outsideHole=label.Routed && !label.Ordinate && !page.Contains(label.Bounds,0);
                var anchor=label.Routed && !label.Ordinate ? ReadLeaderAnchor(item.Dimension) : null;
                if(crossingsOnly && !outsideHole && anchor is { Radius:>0 } center &&
                    OnlySharedCenter(label,item.Dimension,center)) continue;
                if(attempts!=null)
                {
                    var conflict=(label.View,item.Dimension,own);
                    attempts.TryGetValue(conflict,out var count);
                    if(count>=DrawingAnnotationRules.VisualRepairRounds) continue;
                    attempts[conflict]=count+1;
                }
                var options = label.FindPlacements(own, labels, bodies, page, title, oldScore,anchor);
                if (pass>0 && label.type is swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension)
                    options=options.Where(p=>Math.Abs(Math.Cos(label.textAngle))>.95 ? p.Y==0 : p.X==0);
                var routes=options;
                if(crossingsOnly || outsideHole)
                {
                    var candidates=routes.ToArray();
                    if(anchor.HasValue)
                    {
                        var side=DrawingAnnotationRules.LeaderSide(anchor.Value.X,anchor.Value.Y,own.Left,own.Bottom,own.Right,own.Top);
                        candidates=candidates.OrderBy(c=>{
                            int dest=DrawingAnnotationRules.LeaderSide(label.Bounds.X+c.X,label.Bounds.Y+c.Y,own.Left,own.Bottom,own.Right,own.Top);
                            return side==dest?0:side/2==dest/2?2:1;
                        }).ToArray();
                    }
                    routes=candidates.GroupBy(shift=>DrawingAnnotationRules.LeaderSide(
                        label.Bounds.X+shift.X,label.Bounds.Y+shift.Y,own.Left,own.Bottom,own.Right,own.Top))
                        .Select(side=>side.First()).Concat(candidates).Distinct();
                }
                var placements = routes.Take(label.Ordinate && overlaps==0
                    ? DrawingAnnotationRules.RailMoveAttempts : DrawingAnnotationRules.PlacementAttempts).ToArray();
                if (placements.Length == 0) { stalled.Add(label); continue; }
                var jogged = label.Ordinate && item.Dimension.Jogged;
                var accepted = false;
                try
                {
                    if (label.Ordinate && !jogged) item.Dimension.Jogged = true;
                    foreach (var shift in placements)
                    {
                        if (!FirstAttempt(item.Dimension,previous[0]+shift.X,previous[1]+shift.Y) || !label.Annotation.SetPosition2(previous[0] + shift.X, previous[1] + shift.Y, previous[2])) continue;
                        var moved = Read(label.View, item.Dimension, label.Annotation);
                        if (moved == null || !moved.movable || moved.Text!=label.Text) continue;
                        var route=moved.MeasureLeaderConflicts(labels,label,own);
                        if(!DrawingAnnotationRules.RoutePreservesCrossings(leader.Crossings,route.Crossings)) continue;
                        var score = Conflicts(label, moved.Bounds, labels, bodies, page, title) + route.Cost;
                        var remaining = labels.Count(other => other != label && moved.Bounds.Intersects(other.Bounds,ContactTolerance));
                        if (score >= 100 || !DrawingAnnotationRules.AcceptPlacement(overlaps,oldScore,remaining,score)) continue;
                        if(crossingsOnly && labels.Any(o=>o!=label &&
                            (moved.CrossesText(o.Bounds) && !label.CrossesText(o.Bounds) ||
                             o.CrossesText(moved.Bounds) && !o.CrossesText(label.Bounds)))) continue;
                        if(!page.Contains(label.Bounds,0) &&
                            (remaining!=0 || labels.Any(o=>o!=label && (moved.CrossesText(o.Bounds) || o.CrossesText(moved.Bounds))))) continue;
                        if(outsideHole && moved.Bounds.Intersects(own,ContactTolerance)) continue;
                        if(anchor is { Radius:>0 } ring && !SameLeaderCircle(ring,ReadLeaderAnchor(item.Dimension))) continue;
                        label.AdoptPlacement(moved);
                        rings.Remove(label);
                        improved=true;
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
                if(!accepted) stalled.Add(label);
            }
            if(!improved) break;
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
                    if (shift > 0 && shift <= pitch.Step * 2 && DrawingAnnotationRules.RailClear(label.Position[axis]+shift,stops,label.Position[axis]))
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
        foreach (var body in modelBodies)
        {
            var local=entries.Where(i=>!locked.Contains(i.Label) && ReferenceEquals(i.Label.View,body.View)).ToArray();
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
                                Math.Abs(o.Label.Position[axis]-from)<=pitch.Step*2);
                        if (anchor.Label==null) continue;
                        var to=anchor.Label.Position[axis];
                        if (rail.Any(o=>o.Label!=label && !Independent(o.Dimension) &&
                            !DrawingAnnotationRules.KeepDimensionLayer(from,to,o.Label.Position[axis],pitch.Step,
                                Math.Abs(to-center)<Math.Abs(from-center) && DrawingAnnotationRules.StrictlyContainsDimension(
                                    ranges[o.Dimension].Start,ranges[o.Dimension].End,span.Start,span.End,ContactTolerance)))) continue;
                        TryAlign(label,entry.Dimension,body.Bounds,axis,to);
                    }
                }
            }

            // 共线整理完成后再检查实际线段。长尺寸先向外试排，空间不够才把短尺寸移向轮廓。
            // 共端点无需分层。只改变标注偏移，核对原生回读后才接受。
            var linear=local.Where(i=>i.Label.LinearAxis>=0 && ranges.ContainsKey(i.Dimension))
                .OrderBy(i=>i.Label.hasTolerance).ThenByDescending(i=>ranges[i.Dimension].Length).ToArray();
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
                var step=DrawingAnnotationRules.RailShift(from>high,longer,pitch.Step);
                // 两条尺寸共用边界时，原生外置箭头仍可能相压。内层被占用也可试同侧外层。
                var alternative=conflicts.All(o=>DrawingAnnotationRules.ShareLinearRail(
                    span.Start,span.End,ranges[o.Dimension].Start,ranges[o.Dimension].End));
                foreach(var move in alternative ? new[]{step,-step} : new[]{step})
                {
                    for(int n=1;n<=DrawingAnnotationRules.PlacementAttempts;n++)
                    {
                        var to=from+n*move;
                        if(from>high ? to<high+pitch.Step : to>low-pitch.Step) break;
                        if(linear.Any(o=>o.Label!=label && (label.RailConflict(o.Label,to-from) ||
                            o.Label.LinearAxis==label.LinearAxis &&
                            Math.Abs(to-o.Label.Position[cross])<pitch.Step-DrawingAnnotationRules.AlignmentTolerance &&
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
                    (ranges[e.Dimension].Start,ranges[e.Dimension].End)).ToArray(),
                    row.Select(e=>axis==1 ? e.Label.Bounds.Width : e.Label.Bounds.Height).ToArray(),pitch.Arrow);
                var first=pitch.First;
                foreach(var i in Enumerable.Range(0,row.Length).OrderBy(n=>DrawingAnnotationRules.VisualMoveOrder(
                    layers[n],sign*(row[n].Label.Position[axis]-border),first+layers[n]*pitch.Step)))
                {
                    var item=row[i];
                    var label=item.Label;
                    var span=ranges[item.Dimension];
                    var to=border+sign*(first+layers[i]*pitch.Step);
                    if(Math.Abs(to-label.Position[axis])>DrawingAnnotationRules.MaxColumnShift) continue;
                    if(linear.Any(o=>o.Label!=label && o.Label.LinearAxis==label.LinearAxis &&
                        !DrawingAnnotationRules.ShareLinearRail(span.Start,span.End,ranges[o.Dimension].Start,ranges[o.Dimension].End) &&
                        Math.Abs(to-o.Label.Position[axis])<pitch.Step-DrawingAnnotationRules.AlignmentTolerance)) continue;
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
                        var to=outer.Label.Position[axis]-sign*layer*pitch.Step;
                        if(sign*(to-edge)<pitch.Step) break;
                        TryAlign(inner.Label,inner.Dimension,body.Bounds,axis,to,true);
                        if(DrawingAnnotationRules.DimensionsKeepOrder(outerSpan.Start,outerSpan.End,innerSpan.Start,
                            innerSpan.End,sign*(outer.Label.Position[axis]-inner.Label.Position[axis]))) break;
                    }
                    if(sign*(inner.Label.Position[axis]-outer.Label.Position[axis])<=ContactTolerance) continue;
                    for(var layer=1;layer<=DrawingAnnotationRules.PlacementAttempts;layer++)
                    {
                        TryAlign(outer.Label,outer.Dimension,body.Bounds,axis,inner.Label.Position[axis]+sign*layer*pitch.Step,true);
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
                        var clearance=pitch.Step/2;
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
                    // 短尺寸向内被实体或邻层挡住时，按原生两箭尖将长尺寸外移。与短尺寸共用试排预算。
                    if(nested && other.Label.movable && label.RailConflict(other.Label) &&
                        (!ranges.TryGetValue(other.Dimension,out var longer) || longer.ChainAnchor==null) &&
                        (!ranges.TryGetValue(entry.Dimension,out var shorter) || shorter.ChainAnchor==null))
                    {
                        var outer=other.Label;
                        var origin=outer.Position[cross];
                        foreach(var to in DrawingAnnotationRules.OuterRailTargets(span.Start,span.End,
                            peer.Start,peer.End,from,origin,low,high))
                        {
                            if(!DrawingAnnotationRules.CanTrialShortRail(length,extraTrials)) break;
                            if(measured.Any(o=>o.Label!=outer && outer.RailConflict(o.Label,to-origin)) ||
                                measured.Any(o=>o.Label!=outer && o.Label.LinearAxis==axis &&
                                    (from>high ? o.Label.Position[cross]>high : o.Label.Position[cross]<low) &&
                                    !KeepsOrder(o.Dimension,(from>high ? 1 : -1)*(to-o.Label.Position[cross])))) continue;
                            extraTrials++;
                            TryAlign(outer,other.Dimension,body.Bounds,cross,to,true,()=>
                                ReadArrowSpan(other.Dimension,axis) is { } actual &&
                                DrawingAnnotationRules.SameLinearExtent(peer.Start,peer.End,actual.Start,actual.End,
                                    DrawingAnnotationRules.StationTolerance));
                            if(Math.Abs(outer.Position[cross]-origin)<=DrawingAnnotationRules.AlignmentTolerance) continue;
                            PluginDiagnosticLog.Record("工程图总尺寸外移",outer.View.GetName2()+" · "+outer.Text+" / "+label.Text);
                            break;
                        }
                        bool KeepsOrder(IDisplayDimension neighbor,double outward)
                        {
                            if(ranges.TryGetValue(neighbor,out var known))
                                return DrawingAnnotationRules.DimensionsKeepOrder(peer.Start,peer.End,known.Start,known.End,outward);
                            // 曾被过滤的另一端短倒角也要留足一层，避免总长移过去后只差几十分之一毫米。
                            if(outward>=pitch.Step) return true;
                            return Span(neighbor,axis) is { } adjacent &&
                                DrawingAnnotationRules.DimensionsKeepOrder(peer.Start,peer.End,adjacent.Start,adjacent.End,outward);
                        }
                    }
                    // 以上尝试按当前尺寸和纸面上下文确定，遇到另一处压线时不重复写同一候选。
                    break;
                }
            }
            // 面对相邻投影的独立尺寸层由内向外收紧，保留共线关系和原箭尖跨度。
            foreach(var side in measured.Where(e=>e.Label.movable && !e.Label.Ordinate)
                .GroupBy(e=>(Axis:1-e.Label.LinearAxis,High:e.Label.LinearAxis==0?
                    e.Label.Position[1]>body.Bounds.Y:e.Label.Position[0]>body.Bounds.X)))
            {
                int cross=side.Key.Axis,axis=1-cross;
                int sign=side.Key.High?1:-1;
                var edge=cross==0?(sign>0?body.Bounds.Right:body.Bounds.Left):(sign>0?body.Bounds.Top:body.Bounds.Bottom);
                var group=side.Where(e=>sign*(e.Label.Position[cross]-edge)>0)
                    .OrderBy(e=>sign*e.Label.Position[cross]).ToArray();
                if(group.Length==0 || group.Any(e=>ranges.TryGetValue(e.Dimension,out var linked) && linked.ChainAnchor!=null) ||
                    !group.Any(e=>labels.Any(o=>o.View!=e.Label.View && DrawingAnnotationRules.LayoutGapTooSmall(
                        Math.Max(e.Label.Envelope.HorizontalClearance(o.Envelope),e.Label.Envelope.VerticalClearance(o.Envelope)))))) continue;
                var minPitch=pitch.Step;
                var next=pitch.First;
                for(int i=0;i<group.Length;i++)
                {
                    var item=group[i];
                    var label=item.Label;
                    var from=label.Position[cross];
                    var to=edge+sign*next;
                    if(sign*(from-to)>DrawingAnnotationRules.AlignmentTolerance &&
                        group.All(o=>o.Label==label || Math.Abs(o.Label.Position[cross]-from)>DrawingAnnotationRules.AlignmentTolerance) &&
                        Span(item.Dimension,axis) is { } before)
                        TryAlign(label,item.Dimension,body.Bounds,cross,to,true,()=>
                            ReadArrowSpan(item.Dimension,axis) is { } actual &&
                            DrawingAnnotationRules.SameLinearExtent(before.Start,before.End,actual.Start,actual.End,
                                DrawingAnnotationRules.StationTolerance));
                    next=sign*(label.Position[cross]-edge)+minPitch;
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

        // BL17 对齐后再避让尺寸链和穿过原生孔说明的邻视图尺寸线，保留原生关联。
        var chains=labels.Where(l=>l.Ordinate).ToLookup(l=>l.View);
        foreach(var entry in entries.OrderBy(e=>e.Label.hasTolerance))
        {
            var label=entry.Label;
            if(!label.movable || label.type!=swDimensionType_e.swDiameterDimension || entry.Dimension.DisplayAsLinear) continue;
            var own=bodies.First(b=>b.View==label.View).Bounds;
            // BL41 靠近相邻视图时，先在本侧缩短水平段，再尝试沿原列错开一层。
            int sign=label.Bounds.Left>own.Right ? 1 : label.Bounds.Right<own.Left ? -1 : 0;
            var nearest=sign==0 || !label.ColumnLabel ? double.PositiveInfinity :
                labels.Where(o=>o.View!=label.View && sign*(o.Envelope.X-label.Bounds.X)>0 &&
                o.Envelope.VerticalClearance(label.Envelope)<DrawingAnnotationRules.LayoutGapFloor)
                .Select(o=>sign>0?o.Envelope.Left-label.Bounds.Right:label.Bounds.Left-o.Envelope.Right)
                .DefaultIfEmpty(double.PositiveInfinity).Min();
            var blocked=chains[label.View].Any(c=>label.Bounds.Intersects(c.Bounds,ContactTolerance)) ||
                labels.Any(o=>o!=label && (o.CrossesText(label.Bounds) || label.CrossesText(o.Bounds)));
            if(!blocked && !DrawingAnnotationRules.LayoutGapTooSmall(nearest) ||
                ReadLeaderAnchor(entry.Dimension) is not { Radius:>0 } ring) continue;
            var p=label.Position;
            var old=label.MeasureLeaderConflicts(labels,label,own);
            var targets=DrawingAnnotationRules.NoteOffsets(p[0],p[1],ring.X,ring.Y,
                own.Left,own.Bottom,own.Right,own.Top,label.Bounds.Width,RowStep);
            // 多行沉孔说明靠近尺寸界线时，优先沿原文字列避让一层，保留圆心和双箭头。
            var nearby=new[]{(X:0d,Y:RowStep),(X:0d,Y:-RowStep),(X:RowStep,Y:0d),(X:-RowStep,Y:0d)};
            var moves=from move in targets.Distinct()
                let box=label.Bounds.Offset(move.X,move.Y)
                where !box.Intersects(own,0) && Conflicts(label,box,labels,bodies,page,title)==0
                let edge=Math.Abs(ring.X-box.Left)<Math.Abs(ring.X-box.Right) ? box.Left : box.Right
                let path=new Segment(ring.X,ring.Y,edge,box.Y)
                where !bodies.Any(b=>b.View!=label.View && path.Crosses(b.Bounds))
                let cost=labels.Where(o=>o!=label).Sum(o=>o.RouteInterference(ring.X,ring.Y,edge,box.Y,box))
                orderby cost, Math.Abs(move.X)+Math.Abs(move.Y)
                select move;
            bool attempted=false,accepted=false;
            try
            {
                var local=nearby.Where(m=>!label.Bounds.Offset(m.X,m.Y).Intersects(own,0) &&
                    Conflicts(label,label.Bounds.Offset(m.X,m.Y),labels,bodies,page,title)==0);
                var available=(sign>0 ? label.Bounds.Left-own.Right:own.Left-label.Bounds.Right)-ContactTolerance;
                var steps=DrawingAnnotationRules.InwardSteps(available,DrawingAnnotationRules.LayoutGapFloor-nearest);
                var inward=from dy in new[]{0d,p[1]<own.Y?-RowStep:RowStep,p[1]<own.Y?RowStep:-RowStep}
                    from pull in steps
                    let move=(X:-sign*pull,Y:dy)
                    let box=label.Bounds.Offset(move.X,move.Y)
                    where Conflicts(label,box,labels,bodies,page,title)==0
                    select move;
                var candidates=blocked ? moves.Concat(local) : inward;
                foreach(var move in candidates.Distinct().Take(DrawingAnnotationRules.PlacementAttempts).ToArray())
                {
                    attempted=true;
                    if(!label.Annotation.SetPosition2(p[0]+move.X,p[1]+move.Y,p[2])) continue;
                    var moved=Read(label.View,entry.Dimension,label.Annotation);
                    if(moved==null || !moved.movable || moved.Text!=label.Text ||
                        own.Intersects(moved.Bounds,0) || Conflicts(label,moved.Bounds,labels,bodies,page,title)!=0) continue;
                    if(!blocked && sign*(moved.Bounds.X-label.Bounds.X)>=-DrawingAnnotationRules.AlignmentTolerance) continue;
                    var score=moved.MeasureLeaderConflicts(labels,label,own);
                    if(!DrawingAnnotationRules.ClearChainText(SameLeaderCircle(ring,ReadLeaderAnchor(entry.Dimension)),
                        !labels.Any(o=>o!=label && (moved.CrossesText(o.Bounds) || o.CrossesText(moved.Bounds))) &&
                        !bodies.Any(b=>b.View!=label.View && moved.Lines.Any(l=>l.Crosses(b.Bounds))),
                        old.Crossings,score.Crossings)) continue;
                    label.AdoptPlacement(moved);
                    accepted=true;
                    break;
                }
            }
            finally
            {
                if(attempted && !accepted) label.Annotation.SetPosition2(p[0],p[1],p[2]);
            }
            PluginDiagnosticLog.Record("工程图尺寸链避让",label.Text+" · "+(accepted ? "已避让" : "保留原位"));
        }
        // 图组尚未最终分离。原已外置者检查全页，居中者先处理同视图内不会随图组移动消失的冲突。
        IReadOnlyList<DrawingDimensionLabel> ProtectOutsideText(DrawingDimensionLabel[] all)
        {
            foreach(var (d,label) in entries)
            {
                if(!label.movable || label.Ordinate || !ranges.TryGetValue(d,out var span) || span.ChainAnchor!=null) continue;
                var axis=span.Horizontal?0:1;
                if(label.LinearAxis!=axis && label.type!=swDimensionType_e.swDiameterDimension) continue;
                var normal=1-axis;
                var center=axis==0?label.Bounds.X:label.Bounds.Y;
                var outside=DrawingAnnotationRules.OutsideReading(center,span.Start,span.End);
                var blocked=all.Any(o=>o!=label && DrawingAnnotationRules.CheckBeforeProjectionFit(outside,o.View==label.View)
                    && o.CrossesText(label.Bounds));
                if(!blocked && !(outside && all.Any(o=>o!=label &&
                    o.Bounds.Intersects(label.Bounds,-DrawingAnnotationRules.TextGap(o.View==label.View))))) continue;
                var linearDiameter=label.LinearAxis!=axis;
                var witnesses=linearDiameter?ReadArrowSpan(d,axis):null;
                if(linearDiameter && (!d.DisplayAsLinear || !DrawingAnnotationRules.RetainsWitnesses(
                    (Math.Min(span.Start,span.End),Math.Max(span.Start,span.End)),witnesses))) continue;
                var p=label.Position;
                var width=axis==0?label.Bounds.Width:label.Bounds.Height;
                var trials=DrawingAnnotationRules.ExteriorCenters(center,span.Start,span.End,width,pitch,blocked);
                if(linearDiameter) PluginDiagnosticLog.Record("线性直径净空",label.Text+" · 字宽 "+width*1000+
                    " · 字框中心 "+center*1000+" · 原生点 "+p[axis]*1000);
                if(!outside && linearDiameter && blocked)
                    trials=DrawingAnnotationRules.InteriorCenters(span.Start,span.End,width).Concat(trials);
                var accepted=false;
                var attempted=false;
                var original=d.CenterText;
                try
                {
                    foreach(var target in trials)
                    {
                        var shift=target-center;
                        var dx=axis==0?shift:0;
                        var dy=axis==0?0:shift;
                        var box=label.Bounds.Offset(dx,dy);
                        if(Conflicts(label,box,all,bodies,page,title)!=0 ||
                            bodies.Any(b=>b.Bounds.Intersects(box,ContactTolerance)) ||
                            !FirstAttempt(d,p[0]+dx,p[1]+dy)) continue;
                        if(!attempted && original) d.CenterText=false;
                        attempted=true;
                        if(!label.Annotation.SetPosition2(p[0]+dx,p[1]+dy,p[2])) continue;
                        var next=Read(label.View,d,label.Annotation);
                        if(next==null || !next.movable || next.Text!=label.Text ||
                            linearDiameter && !DrawingAnnotationRules.RetainsWitnesses(witnesses,ReadArrowSpan(d,axis)) ||
                            linearDiameter && !DrawingAnnotationRules.OutsideReading(target,span.Start,span.End) &&
                            ((axis==0?next.Bounds.Left:next.Bounds.Bottom)<Math.Min(span.Start,span.End) ||
                             (axis==0?next.Bounds.Right:next.Bounds.Top)>Math.Max(span.Start,span.End)) ||
                            Math.Abs(next.Position[normal]-p[normal])>DrawingAnnotationRules.AlignmentTolerance ||
                            Conflicts(label,next.Bounds,all,bodies,page,title)!=0 ||
                            bodies.Any(b=>b.Bounds.Intersects(next.Bounds,ContactTolerance)) ||
                            all.Any(o=>o!=label && (next.CrossesText(o.Bounds) && !label.CrossesText(o.Bounds) ||
                                next.RailConflict(o) && !label.RailConflict(o) || next.CrossesLeader(o) && !label.CrossesLeader(o)))) continue;
                        accepted=true;
                        label.AdoptPlacement(next);
                        span.Position=label.Position;
                        break;
                    }
                }
                finally
                {
                    if(attempted && !accepted)
                    {
                        label.Annotation.SetPosition2(p[0],p[1],p[2]);
                        if(original) d.CenterText=true;
                    }
                }
                PluginDiagnosticLog.Record("外置尺寸净空",label.Text+(accepted?" · 原层已避让":" · 需要复核"));
            }
            // 线性斜向节圆和带固定箭尖的半径不能采用普通横竖尺寸的换端策略。
            foreach(var (d,label) in entries)
            {
                if(!label.movable) continue;
                var ring=label.type==swDimensionType_e.swLinearDimension && label.LinearAxis<0 &&
                    DrawingAnnotationRules.PitchCircleLabel(label.Text);
                if(!ring && label.type!=swDimensionType_e.swRadialDimension) continue;
                if(!all.Any(o=>o!=label && (label.CrossesText(o.Bounds) || o.CrossesText(label.Bounds)))) continue;
                if(ReadLeaderAnchor(d) is not { } anchor || ring!=(anchor.Radius>0)) continue;
                var body=bodies.First(b=>b.View==label.View).Bounds;
                var p=label.Position;
                var step=pitch.Step;
                var moves=ring
                    ? DrawingAnnotationRules.PitchSideMoves(label.textAngle,anchor.X-body.X,anchor.Y-body.Y,pitch)
                        .Concat(DrawingAnnotationRules.PitchSideMoves(label.textAngle,anchor.X-body.X,anchor.Y-body.Y,pitch,true))
                    : DrawingAnnotationRules.RadialExtensions(label.SiteAt(body),step).Concat(
                        new (double X,double Y)[]{(-step,0),(step,0),(0,step),(0,-step),(-step,step),(step,step)});
                var restore=false;
                try
                {
                    foreach(var move in moves)
                    {
                        var box=label.Bounds.Offset(move.X,move.Y);
                        if(body.Intersects(box,0) || Conflicts(label,box,all,bodies,page,title)!=0 ||
                            !FirstAttempt(d,p[0]+move.X,p[1]+move.Y)) continue;
                        restore=true;
                        if(!label.Annotation.SetPosition2(p[0]+move.X,p[1]+move.Y,p[2])) continue;
                        var next=Read(label.View,d,label.Annotation);
                        if(next==null || !next.movable || next.Text!=label.Text || body.Intersects(next.Bounds,0) ||
                            Conflicts(label,next.Bounds,all,bodies,page,title)!=0 ||
                            ReadLeaderAnchor(d) is not { } moved ||
                            (ring ? Math.Abs(moved.Radius-anchor.Radius)>DrawingAnnotationRules.StationTolerance ||
                                Math.Abs(Math.Sin(label.textAngle-next.textAngle))>1e-5 :
                                !SameLeaderCircle(anchor,moved)) ||
                            all.Any(o=>o!=label && (next.CrossesText(o.Bounds) ||
                                next.CrossesLeader(o) && !label.CrossesLeader(o) || next.CrossesRail(o) && !label.CrossesRail(o)))) continue;
                        label.AdoptPlacement(next);
                        restore=false;
                        PluginDiagnosticLog.Record("尺寸净空复核",label.Text+(ring?" · 节圆避让":" · 保留弧线箭尖"));
                        break;
                    }
                }
                finally
                {
                    if(restore) label.Annotation.SetPosition2(p[0],p[1],p[2]);
                }
            }
            return all;
        }
        checkCircles?.Invoke(labels);
        // 外圆试排后，若小圆的对侧箭尾仍穿过外圆尺寸线，在本侧按模板层距试移。
        if(checkCircles!=null)
        foreach(var (d,small) in entries)
        {
            if(small.type!=swDimensionType_e.swDiameterDimension || !small.movable ||
                !labels.Any(o=>o!=small && o.type==swDimensionType_e.swDiameterDimension && small.CrossesLeader(o)) ||
                d.DisplayAsLinear || d.IsHoleCallout() || ReadLeaderAnchor(d) is not {Radius:>0} inner ||
                inner.Radius>=pitch.Arrow) continue;
            foreach(var (other,large) in entries)
            {
                if(large==small || large.type!=swDimensionType_e.swDiameterDimension || !small.CrossesLeader(large) ||
                    other.DisplayAsLinear || ReadLeaderAnchor(other) is not {Radius:>0} outer ||
                    DrawingAnnotationRules.CommonDiameterCenter(inner,outer)) continue;
                var dx=inner.X-outer.X;var dy=inner.Y-outer.Y;
                if(Math.Sqrt(dx*dx+dy*dy)+inner.Radius>=outer.Radius) continue;
                var saved=small.Position;
                var yShift=Math.Abs(saved[0]-inner.X)>Math.Abs(saved[1]-inner.Y);
                var accepted=false;
                try
                {
                    foreach(var step in new[]{1d,-1d,.5,-.5,1.5,-1.5})
                    {
                        var x=yShift?0:step*pitch.Step;
                        var y=yShift?step*pitch.Step:0;
                        var zone=small.Bounds.Offset(x,y);
                        if(!page.Contains(zone,0) || title.Intersects(zone,0) ||
                            bodies.Any(b=>b.Bounds.Intersects(zone,0)) ||
                            !small.Annotation.SetPosition2(saved[0]+x,saved[1]+y,saved[2])) continue;
                        var next=Read(small.View,d,small.Annotation);
                        if(next==null || !next.movable || next.Text!=small.Text ||
                            !SameLeaderCircle(inner,ReadLeaderAnchor(d)) || next.CrossesLeader(large) ||
                            !page.Contains(next.Bounds,0) || title.Intersects(next.Bounds,0) ||
                            bodies.Any(b=>b.Bounds.Intersects(next.Bounds,0)) ||
                            labels.Any(o=>o!=small && (next.Bounds.Intersects(o.Bounds,-DrawingAnnotationRules.TextGap(o.View==next.View)) ||
                                next.CrossesText(o.Bounds) || o.CrossesText(next.Bounds) ||
                                next.CrossesLeader(o) && !small.CrossesLeader(o) ||
                                next.CrossesRail(o) && !small.CrossesRail(o)))) continue;
                        small.AdoptPlacement(next);
                        accepted=true;
                        break;
                    }
                }
                finally { if(!accepted) small.Annotation.SetPosition2(saved[0],saved[1],saved[2]); }
                break;
            }
        }
        PlaceFrames(labels,bodies,page,title,pitch.First);
        if (createdNotes.Count==0) return ProtectOutsideText(labels);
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
                return placed.Sum(other=>(other.Bounds.Intersects(box,-DrawingAnnotationRules.TextGap(ReferenceEquals(other.View,view))) ? 100 : 0)+
                    (other.CrossesText(box) ? 20 : 0));
            }
            var p=item.Position;
            var own=bodies.First(body=>ReferenceEquals(body.View,view)).Bounds;
            bool ThroughView(Segment line)=>bodies.Any(b=>b.View!=view && line.Crosses(b.Bounds));
            int NoteCost(DrawingDimensionLabel noteLabel)
            {
                var c=Cost(noteLabel.Bounds);
                return c==int.MaxValue ? c : c+noteLabel.MeasureLeaderConflicts(placed,noteLabel,own).Cost+
                    (noteLabel.Lines.Any(ThroughView) ? 100 : 0);
            }
            var best=NoteCost(item);
            if (best>0)
            {
                var end=item.Lines.SelectMany(l=>l.Endpoints).OrderByDescending(e=>Math.Pow(e.X-p[0],2)+Math.Pow(e.Y-p[1],2)).FirstOrDefault();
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
        return ProtectOutsideText(placed.ToArray());
    }

    internal string ChamferObstacle(DrawingDimensionLabel peer)
    {
        if(CrossesText(peer.Bounds) || peer.CrossesText(Bounds)) return "穿字";
        if(Bounds.Intersects(peer.Bounds,-DrawingAnnotationRules.LeaderTextClearance)) return "字距";
        foreach(var line in Lines)
            foreach(var b in peer.Lines)
                if(line.Crosses(b)) return "相交 "+string.Join("/",b.Endpoints);
        return "同层";
    }

    internal bool ChamferContact(DrawingDimensionLabel peer,DrawingBounds body)
    {
        if(peer.Annotation==Annotation) return false;
        if(Bounds.Intersects(peer.Bounds,-DrawingAnnotationRules.LeaderTextClearance) ||
            CrossesText(peer.Bounds) || peer.CrossesText(Bounds) || RailConflict(peer)) return true;
        if(!LineIntersects(peer)) return false;
        // C06 只放行贴在轮廓尖端的界线接触，截去尖端后仍相交或穿字均拒绝。
          if((peer.type!=swDimensionType_e.swDiameterDimension && peer.LinearAxis<0) ||
              !ReferenceEquals(View,peer.View)) return true;
        for(int i=0;i<Lines.Length;i++)
            foreach(var witness in peer.Lines)
                if(Lines[i].Crosses(witness) &&
                    (i!=Lines.Length-1 || !Lines[i].TouchesWitnessEnd(witness,peer.Position,body))) return true;
        return false;
    }

    internal static DrawingDimensionLabel ReadHoleNote(IView view,INote note,bool chamfer=false,bool ordinary=false)
    {
        var text=DrawingAnnotationRules.NoteText(note.GetText());
        if (string.IsNullOrWhiteSpace(text) || !(ordinary || chamfer || text.Contains("首孔") || text.Contains("均布") || text.Contains("孔均") || DrawingAnnotationRules.RecessSymbol(text) || text.Contains("底孔") || text.Contains("沉孔") || text.Contains("PCD") ||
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
        return new DrawingDimensionLabel(view,a,0,p,box.Inset(-DrawingAnnotationRules.TextClearance),text,0,false,lines.ToArray(),holeNote:!ordinary)
            { sourceNote=note, linkedChamfer=chamfer,nativeHeight=h };
    }

    internal static (double X,double Y,double Radius)? ReadLeaderAnchor(IDisplayDimension dimension)
    {
        if(dimension.GetDisplayData() is not IDisplayData data) return null;
        return ReadLeaderAnchor(data);
    }
    private static (double X,double Y,double Radius)? ReadLeaderAnchor(IDisplayData data)
    {
        var count=data.GetArrowHeadCount();
        if(count is <1 or >2 || data.GetArrowHeadAtIndex2(0) is not double[] first || first.Length<2) return null;
        if(count==1) return (first[0],first[1],0);
        if(data.GetArrowHeadAtIndex2(1) is not double[] second || second.Length<2) return null;
        return CircleFromArrows(first,second);
    }
    private static (double X,double Y,double Radius) CircleFromArrows(double[] first,double[] second)
    {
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
                if(nativeAnchor.HasValue)
                {
                    var gap=RowStep+Bounds.Width/2;
                    foreach(var delta in new[]{0d,-RowStep,RowStep,-2*RowStep,2*RowStep})
                    {
                        AddCandidate(own.Left-gap-Bounds.X,anchor.Y+delta-Bounds.Y);
                        AddCandidate(own.Right+gap-Bounds.X,anchor.Y+delta-Bounds.Y);
                        AddCandidate(anchor.X+delta-Bounds.X,own.Top+RowStep-Bounds.Y);
                        AddCandidate(anchor.X+delta-Bounds.X,own.Bottom-RowStep-Bounds.Y);
                    }
                }
                if(!page.Contains(Bounds,0))
                {
                    var w=Bounds.Width/2+ContactTolerance;
                    var h=Bounds.Height/2+ContactTolerance;
                    if(nativeAnchor.HasValue)
                        foreach(var p in DrawingAnnotationRules.ShorterLeaderPositions(Bounds.X,Bounds.Y,anchor.X,anchor.Y,
                            page.Left+w,page.Bottom+h,page.Right-w,page.Top-h))
                            AddCandidate(p.X-Bounds.X,p.Y-Bounds.Y);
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
                // 同等可读时优先空闲象限，避免沿孔中心线引出。
                cost+=Math.Max(0,Math.Max(nativeHeight,DrawingAnnotationRules.LeaderTextClearance)-Math.Min(Math.Abs(dx),Math.Abs(dy)));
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
        var score=current.AxisThrough(box) ? DrawingAnnotationRules.LeaderTextCost : 0;
        foreach(var label in labels)
        {
            if(label==current) continue;
            if(box.Intersects(label.Bounds,-current.Clearance(label)))
                score+=20;
            if(label.CrossesLabel(current,box)) score+=DrawingAnnotationRules.LeaderTextCost;
        }
        return score+bodies.Count(body => !ReferenceEquals(body.View, current.View) && body.Bounds.Valid
            && box.Intersects(body.Bounds, ContactTolerance))*100;
    }

    private (int Cost,int Crossings) MeasureLeaderConflicts(
        IEnumerable<DrawingDimensionLabel> labels,DrawingDimensionLabel original,DrawingBounds body)
    {
        int score=0,crossings=0;
        foreach(var other in labels)
        {
            if(other==original) continue;
            var crosses=CrossesLeader(other) || CrossesRail(other) || CrossesWitness(other,body);
            score+=DrawingAnnotationRules.RouteCost(CrossesLabel(other,other.Bounds),crosses);
            if(crosses) crossings++;
        }
        return (score,crossings);
    }

    private bool CompareLeaders(DrawingDimensionLabel other) =>
        DrawingAnnotationRules.CompareLeaders(ReferenceEquals(View,other.View),Routed,other.Routed,
            Ordinate && other.Ordinate && type!=other.type);

    private bool CrossesLeader(DrawingDimensionLabel other) => CompareLeaders(other) && LineIntersects(other);

    private bool LineIntersects(DrawingDimensionLabel other,DrawingBounds body=default)
    {
        if(other.Lines.Length==0 || !NearLines(other.lineBounds)) return false;
        foreach(var a in Lines)
        foreach(var b in other.Lines)
        {
            if(!a.Crosses(b)) continue;
            if(body.Valid && ReferenceEquals(View,other.View) && other.LinearAxis>=0 && !other.Ordinate &&
                b.Measurement(1-other.LinearAxis,out var edge,out var start,out var end))
            {
                var vertical=other.LinearAxis==0;
                var p=a.Coordinates;
                if(Math.Min(Math.Abs(edge-(vertical?body.Left:body.Bottom)),Math.Abs(edge-(vertical?body.Right:body.Top)))
                   <=DrawingAnnotationRules.ContactTolerance &&
                    DrawingAnnotationRules.BoundaryWitness(edge,vertical?body.Bottom:body.Left,vertical?body.Top:body.Right,
                        start,end,vertical?p.X:p.Y,vertical?p.Y:p.X,vertical?p.U:p.V,vertical?p.V:p.U)) continue;
            }
            return true;
        }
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

    internal (int Text,int Lines) ProfileInterference(double x,double y,double endX,double endY)
    {
        var line=new Segment(x,y,endX,endY);
        return (line.Crosses(Bounds.Inset(-DrawingAnnotationRules.TextClearance)) ? 1 : 0,
            Routed && Lines.Any(line.Crosses) ? 1 : 0);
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

    private static DrawingBounds TextInk(DrawingBounds box) =>
        box.Inset(DrawingAnnotationRules.TextClearance-DrawingAnnotationRules.LeaderTextClearance);

    internal bool CenterBlocked(DrawingDimensioner.LinearSpan span,List<DrawingDimensionLabel> all)
    {
        var middle=(span.Start+span.End)*.5;
        var box=span.Horizontal ? Bounds.Offset(middle-Bounds.X,0) : Bounds.Offset(0,middle-Bounds.Y);
        return all.Any(o=>o!=this && o.CrossesText(box));
    }

    private bool CrossesLabel(DrawingDimensionLabel target,DrawingBounds text)
    {
        if(ordinateGroup==null || ordinateGroup!=target.ordinateGroup || !ReferenceEquals(View,target.View))
            return CrossesText(text);
        // 原生零点没有独立的水平/竖直类别。只从同组、同文字方向且箭头同线的非零读数取得方向。
        var direction=Ordinate?type:target.type;
        if(type!=target.type && (Ordinate==target.Ordinate || !(Math.Abs(Math.Sin(textAngle-target.textAngle))<1e-6)) ||
            !Ordinate && !target.Ordinate) return CrossesText(text);
        var area=TextInk(text);
        if(!area.Valid || !NearLines(area)) return false;
        bool h=direction==swDimensionType_e.swHorOrdinateDimension;
        foreach(var line in Lines)
        {
            if(!line.Crosses(area)) continue;
            if(line.Crosses(text) || !DrawingAnnotationRules.NativeOrdinateRail(ordinateGroup,target.ordinateGroup,
               h?ordinateRail.Y:ordinateRail.X,h?target.ordinateRail.Y:target.ordinateRail.X,
               h?line.Low:line.Left,h?line.High:line.Right,
               h?text.Bottom:text.Left,h?text.Top:text.Right)) return true;
        }
        return false;
    }

    internal bool BlocksPick(DrawingBounds area) =>
        Bounds.Intersects(area,0) || NearLines(area) && Lines.Any(l=>l.Crosses(area));

    internal bool CrossesText(DrawingBounds text)
    {
        var inside=TextInk(text);
        if(!inside.Valid || !NearLines(inside)) return false;
        foreach(var line in Lines)
            if(line.Crosses(inside)) return true;
        return false;
    }

    internal readonly struct Segment
    {
        private readonly double x1, y1, x2, y2;
        internal double Left => Math.Min(x1,x2);
        internal double Right => Math.Max(x1,x2);
        internal double Low => Math.Min(y1,y2);
        internal double High => Math.Max(y1,y2);

        internal (double X, double Y)[] Endpoints => new[] { (x1,y1), (x2,y2) };
        internal (double X,double Y,double U,double V) Coordinates => (x1,y1,x2,y2);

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

        internal bool TouchesWitnessEnd(Segment b,double[] origin,DrawingBounds body)
        {
            var gap=DrawingAnnotationRules.LeaderTextClearance;
            if(!DrawingAnnotationRules.ChamferWitnessEnd(x2,y2,b.x1,b.y1,b.x2,b.y2,body.Left,body.Bottom,body.Right,body.Top) ||
                (b.High-b.Low<=DrawingAnnotationRules.StationTolerance ?
                    Math.Abs(b.Low-origin[1]) : Math.Abs(b.Left-origin[0]))<=ContactTolerance) return false;
            var dx=x1-x2;
            var dy=y1-y2;
            var length=Math.Sqrt(dx*dx+dy*dy);
            return length>gap && !new Segment(x1,y1,x2+dx*gap/length,y2+dy*gap/length).Crosses(b);
        }

        internal bool CrossAtCenter(Segment b,double x,double y) =>
            DrawingAnnotationRules.CrossAtCenter(x1,y1,x2,y2,b.x1,b.y1,b.x2,b.y2,x,y);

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
        DrawingBounds page, DrawingBounds title, double viewBorder, string name, List<string> findings,double leaderStep,bool historical=false)
    {
        AttachAxes(outlines.Select(o=>o.View),labels,leaderStep,findings);
        CheckAdjacentViews(labels,name,findings);
        var viewNames = labels.Select(label => label.View).Distinct().ToDictionary(view => view, view => view.GetName2());
        foreach (var label in labels)
        {
            var heading = name + " · " + viewNames[label.View] + (label.sourceNote==null ? " · 尺寸「" : " · 注释「") + DrawingAnnotationRules.FindingLabel(label.Text) + "」";
            if(label.AxisThrough(label.Bounds)) findings.Add(heading+"V31 中心线穿过字框，请沿尺寸线移开文字。");
            if (page.Valid && !page.Contains(label.Bounds, ContactTolerance))
                findings.Add(heading + "文字超出图页。");
            if (title.Valid && label.Bounds.Intersects(title, ContactTolerance))
                findings.Add(heading + "文字进入标题栏区域。");
            if (outlines.Any(item => !ReferenceEquals(item.View, label.View) && item.Bounds.Valid
                && label.Bounds.Intersects(item.Bounds.Inset(viewBorder), ContactTolerance)))
                findings.Add(heading + "文字进入相邻视图。");
            var contact = labels.FirstOrDefault(other => other != label && other.CrossesLabel(label,label.Bounds));
            if (contact != null)
                findings.Add(heading + DrawingAnnotationRules.TextContactFinding(contact.Text));
        }
        foreach(var view in labels.GroupBy(label=>label.View))
        {
            var local=view.ToArray();
            foreach(var surface in local.Where(l=>l.finishSymbol))
                if(local.Any(peer=>peer!=surface && surface.LayoutContact(peer)))
                    findings.Add(name+" · "+viewNames[view.Key]+" · D253 "+surface.Text+" 与其他标注相交，请核对加工面和引线净空。");
            foreach(var frame in local.Where(l=>l.geometricFrame))
                if(local.Any(peer=>peer!=frame && frame.LayoutContact(peer)))
                    findings.Add(name+" · "+viewNames[view.Key]+" · D250 "+frame.Text+" 框格或引线仍有冲突，请核对关联尺寸与外侧净空。");
            foreach(var tap in local.Where(l=>System.Text.RegularExpressions.Regex.IsMatch(l.Text??"", @"^\s*\d+\s*[-×x]\s*M\s*\d")))
                if(local.Any(other=>other!=tap && (tap.CrossesRail(other) || tap.CrossesText(other.Bounds) ||
                    tap.CrossesLeader(other) && !tap.SharedCenterOnly(other))))
                    findings.Add(name+" · "+viewNames[view.Key]+" · D169 "+DrawingAnnotationRules.FindingLabel(tap.Text)+
                        " 引出区域拥挤，请核对另一侧同组孔口。");
            for (var i = 0; i < local.Length; i++)
            for (var j = i + 1; j < local.Length; j++)
                if(local[i].RailConflict(local[j]))
                    findings.Add(name+" · "+viewNames[view.Key]+" · "+DrawingAnnotationRules.RailConflictFinding+
                        "（"+local[i].Text+" / "+local[j].Text+"）");
                else if(local[i].CrossesRail(local[j]) || local[j].CrossesRail(local[i]))
                    findings.Add(name+" · "+viewNames[view.Key]+" · D89 引线穿过尺寸线，请核对（"+local[i].Text+" / "+local[j].Text+"）。");
                // C06 已按实际轮廓和界线末端核实关联倒角，不能再按孔说明重复判为交叉。
                else if(local[i].linkedChamfer || local[j].linkedChamfer) continue;
                else if (!local[i].CrossesLeader(local[j])) continue;
                else if (local[i].SharedCenterOnly(local[j]))
                    PluginDiagnosticLog.Record("D90 同心直径交点",viewNames[view.Key]+" · "+local[i].Text+" / "+local[j].Text);
                else
                    findings.Add(name+" · "+viewNames[view.Key]+(local[i].holeNote || local[j].holeNote ? " · H76 孔说明引线交叉（" :
                        local[i].Ordinate || local[j].Ordinate ? " · 坐标引线交叉（" : " · 尺寸引线交叉（")+
                        DrawingAnnotationRules.FindingLabel(local[i].Text)+" / "+DrawingAnnotationRules.FindingLabel(local[j].Text)+"）。");
        }
        var leaderBodies=outlines.Select(b=>(b.View,Bounds:b.Bounds.Inset(viewBorder))).ToArray();
        ReviewLeaders(labels,leaderBodies,leaderStep,name,findings,historical);
        if(!historical) ReviewChamferSpace(labels,leaderBodies.Select(b=>b.Bounds).ToArray(),page,title,leaderStep,name,findings);
        var ordered = labels.OrderBy(label => label.Bounds.Left).ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            var first = ordered[i];
            for (var j = i + 1; j < ordered.Length && ordered[j].Bounds.Left < first.Bounds.Right+DrawingAnnotationRules.MaxVisualGap; j++)
            {
                var second = ordered[j];
                if ((first.hasTolerance || second.hasTolerance) &&
                    first.Bounds.Intersects(second.Bounds,-first.Clearance(second)))
                    findings.Add(name+" · D247 公差或配合文字净空不足（"+first.Text+" / "+second.Text+"），请优先移开普通尺寸。");
                else if (first.Bounds.Intersects(second.Bounds, ContactTolerance))
                    findings.Add(name + " · 尺寸文字重叠（" + first.Text + " / " + second.Text + "）。");
                else if(first.Bounds.Intersects(second.Bounds,-first.Clearance(second)))
                    findings.Add(name+" · Q08 标注文字净距不足（"+first.Text+" / "+second.Text+"）。");
            }
        }
    }
}
