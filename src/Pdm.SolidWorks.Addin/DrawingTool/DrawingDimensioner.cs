using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 所有请求保持在各自的 STA。跨独立 SW 实例仅串行化孔向导定义的原生文件读取。
    internal sealed class HoleDefinitions : IDisposable
    {
        [ThreadStatic] private static HoleDefinitions active;
        private readonly HoleDefinitions previous;
        private readonly DrawingAnnotationRules.DefinitionReads<IFeature,IWizardHoleFeatureData2> cache=new();
        private System.Threading.Mutex gate;
        internal HoleDefinitions()
        {
            previous=active;
            active=this;
        }

        internal static IWizardHoleFeatureData2 Get(IFeature feature)
        {
            if(active!=null) return active.cache.Get(feature,active.Load);
            using var single=new HoleDefinitions();
            return single.Load(feature);
        }

        private IWizardHoleFeatureData2 Load(IFeature feature)
        {
            gate??=new System.Threading.Mutex(false,@"Local\UPLM.SolidWorks.HoleDefinition");
            bool entered=false;
            try
            {
                try { entered=gate.WaitOne(TimeSpan.FromSeconds(10)); }
                catch(System.Threading.AbandonedMutexException) { entered=true; }
                if(!entered) throw new System.Runtime.InteropServices.COMException("其他实例正在读取孔向导，请稍后复核孔规格。");
                return feature.GetDefinition() as IWizardHoleFeatureData2;
            }
            finally { if(entered) gate.ReleaseMutex(); }
        }

        public void Dispose()
        {
            active=previous;
            cache.Clear();
            gate?.Dispose();
            if(cache.Reads>0)
                PluginDiagnosticLog.Record("工程图孔向导","原生读取 "+cache.Reads+" 次，复用 "+cache.Reused+" 次。");
        }
    }

    private const int EntityLimit = 2000;
    private const double Offset = 0.007;
    private const double EntityTolerance = 0.0001;
    private readonly IModelDoc2 document;
    private readonly IMathUtility math;
    private readonly DrawingBounds page;
    private readonly DrawingBounds title;
    private readonly double viewBorder;
    private readonly double sheetWidth,sheetHeight;

    private readonly DrawingReadback audit;
    internal DrawingDimensioner(IModelDoc2 document, IMathUtility math, double width, double height, DrawingBounds title,
        DrawingReadback readback = null)
    {
        audit = readback;
        this.document = document;
        this.math = math;
        this.title = title;
        sheetWidth=width;
        sheetHeight=height;
        page = new DrawingBounds(Math.Max(0.007,width*0.085), 0.008, width - 0.009, height - 0.012);
        viewBorder = DrawingSheetLayout.ViewBorder(width, height);
    }

    private ViewGeometry layoutTop;
    internal long OpeningMilliseconds { get; private set; }

    internal void Supplement(DrawingOrthographicViews views, List<string> findings, bool fitScale,IView iso)
    {
        if (math == null || !page.Valid)
        {
            findings.Add("未能识别可可靠补标的正投影视图，请人工补充尺寸。");
            return;
        }

        // CL12 预定义辅助视图可以独立存在，不依赖模板是否恰好含三个正投影视图。
        var auxiliary = SheetModelViews((IDrawingDoc)document).Where(Auxiliary)
            .Select(view => ReadGeometry(view, includeCircles: true)).ToArray();
        if (views == null)
        {
            SeedDesignLocations(auxiliary);
            findings.Add("未能识别完整的正投影视图，请核对其余尺寸。");
            FinishHoleViews(auxiliary, null, null, findings);
            return;
        }
        var front = ReadGeometry(views.Front, includeCircles: true);
        var side = new Lazy<ViewGeometry>(() => ReadGeometry(views.Side, includeCircles: true));
        var top = new Lazy<ViewGeometry>(() => ReadGeometry(views.Top, includeCircles: true));
        var end = new[] { new Lazy<ViewGeometry>(() => front), side, top }
            .FirstOrDefault(item => FindMainCircle(item.Value).HasValue);
        var geometryViews = new[] { front, side.Value, top.Value };
        foreach(var shape in geometryViews) RegisterBoundary(shape,true);
        foreach(var shape in auxiliary) RegisterBoundary(shape,false);
        SeedDesignLocations(geometryViews.Concat(auxiliary).ToArray());
        var openingTime = System.Diagnostics.Stopwatch.StartNew();
        layoutFront=front;
        layoutTop=top.Value;
        PrepareDoubleRecess(front);
        var added = AddOpeningViews(geometryViews,auxiliary,fitScale,findings,iso);
        foreach(var shape in added) RegisterBoundary(shape,false);
        OpeningMilliseconds = openingTime.ElapsedMilliseconds;
        var main=end==null ? null : FindMainCircle(end.Value);
        if (main is Anchor hub)
        {
            foreach (var profile in auxiliary.Concat(added))
                if (AxialProjection(profile.View,hub.Axis,out var along,out var center))
                    EnsureProfileAxis(profile,hub.Axis,along,center,findings);
            foreach (var g in geometryViews.Concat(auxiliary).Concat(added))
            {
                if (AxialProjection(g.View,hub.Axis,out var along,out var center))
                {
                    g.AxisStation[along ? 1 : 0]=center;
                    continue;
                }
                var concentric=g.Circles.FirstOrDefault(c=>SameAxis(c.Axis,hub.Axis));
                if (concentric.Entity==null) continue;
                g.AxisStation[0]=concentric.X;
                g.AxisStation[1]=concentric.Y;
            }
        }
        auxiliary = auxiliary.Concat(added).ToArray();
        var preferredRims = auxiliary.SelectMany(view => view.Circles.Where(view.InternalCircle)).ToArray();
        foreach (var other in geometryViews) other.AuxiliaryRims.AddRange(preferredRims);
        PluginDiagnosticLog.Record("工程图标注阶段", "开始核对倒角原生引用。");
        var chamferViews = front.OriginalDimensions.Take(DrawingAnnotationRules.PreferredFrontDimensionCount + 1).Count() <=
            DrawingAnnotationRules.PreferredFrontDimensionCount
                ? geometryViews : new[] { side.Value, front, top.Value };
        try { ApplyChamfers(geometryViews, chamferViews, findings); }
        finally { coneOutlines.Clear(); }
        foreach (var geometry in geometryViews) RepairFeatureDimensions(geometry, findings);
        PluginDiagnosticLog.Record("工程图标注阶段", "开始核对基准、中心线和同径孔。");
        if (end != null)
        {
            var geometry = end.Value;
            var axis = main.Value;
            AddRotationalDimensions(geometry, axis, geometryViews, findings);
            SeedMainCenters(front);
            SupplementCircles(geometry, axis, findings);
            if (!CircleFillsBody(geometry, axis)) AddOverallDimensions(front, side.Value, top.Value, findings);
        }
        else
        {
            AddOverallDimensions(front, side.Value, top.Value, findings);
            AddProfileCenterlines(geometryViews, findings);
            SeedMainCenters(front);
            SupplementCircles(front, null, findings);
        }

        try { PinDimensions(front,top.Value,side.Value,findings); }
        catch(System.Runtime.InteropServices.COMException ex) { RecordNativeAnnotation("对尖及外径",front.View,ex); findings.Add("请核对对尖和主体外径的尺寸引用。"); }
        PreferWallThickness(geometryViews.Concat(auxiliary).ToArray(),findings,inspect:false);
        // 辅助孔口先用于识别真实加工面，待主投影确定定位基准后再标注。
        var ordered=geometryViews.Concat(auxiliary).OrderBy(g=>DatumViewOrder(g.View,views)).ToArray();
        FinishHoleViews(ordered, end?.Value, end?.Value ?? front, findings);
    }

    private void FinishHoleViews(ViewGeometry[] holeViews, ViewGeometry end, ViewGeometry diameterView, List<string> findings)
    {
        foreach (var geometry in holeViews)
        {
            if (geometry != end) AddHoleCenters(geometry, findings);
            if (Auxiliary(geometry.View))
            {
                if (geometry.Circles.Count > 0) SupplementCircles(geometry, FindMainCircle(geometry), findings);
                else if (geometry.ObliqueCircles > 0)
                    findings.Add(geometry.View.GetName2() + " · CL12 孔口未正对投影面，不能使用缩短后的孔距。");
            }
            else if (geometry != diameterView)
            {
                var axis=FindMainCircle(geometry);
                var holes=InteriorCircles(geometry,axis);
                if(holes.Length>0 && !LocateAndAnnotateHoles(geometry,holes,axis,findings))
                    CompleteViewLocations(geometry,holes.Where(h=>geometry.InternalCircle(h) ||
                        CounterboreCircle(geometry,h) || Profile(geometry,h)!=null).ToArray(),axis,findings);
            }
            CompletePitch(geometry, findings);
            AddSlotPitch(geometry, findings);
            AddSlotCenters(geometry, findings);
            AddThreadedHoleQuantities(geometry, findings);
            if (geometry.LinkedLocations) ConsolidateHoleLocations(geometry);
        }

        AddCounterbores(holeViews, findings);
        try { AddThroughSlotCounterbores(holeViews); }
        catch(System.Runtime.InteropServices.COMException error)
        {
            PluginDiagnosticLog.Record("工程图沉头槽关联",error.ToString());
            findings.Add("沉头槽原生孔标注未能核实，请核对实际加工尺寸。");
        }
    }

    private void AddOverallDimensions(ViewGeometry front, ViewGeometry side, ViewGeometry top, List<string> findings)
    {
        if (!AddPreferredOverall(front, top, horizontal: true))
            findings.Add("未能核实外形宽度的标注位置，请人工补标。");
        if (!AddPreferredOverall(front, side, horizontal: false))
            findings.Add("未能核实外形高度的标注位置，请人工补标。");
        if (!AddOverall(side, horizontal: true) && !AddOverall(top, horizontal: false))
            findings.Add("未能核实侧向尺寸的标注位置，请人工补标。");
    }

    internal static IEnumerable<IDisplayDimension> Dimensions(IView view)
    {
        // SW 2022 的批量返回可能漏掉坐标组的零点。沿原生链完整读取，自检在图页内复用结果。
        for (IDisplayDimension dimension = view.GetFirstDisplayDimension5(); dimension != null; dimension = dimension.GetNext5())
            yield return dimension;
    }

    private bool AddOverall(ViewGeometry geometry, bool horizontal)
    {
        var body = geometry.Bounds.Inset(viewBorder);
        if (!body.Valid || geometry.Scale <= 0) return false;
        var low = horizontal ? body.Left : body.Bottom;
        var high = horizontal ? body.Right : body.Top;
        var axis = horizontal ? 0 : 1;
        var edges = geometry.Lines.Where(line => line.Aligned(!horizontal) && line.Length > EntityTolerance)
            .OrderByDescending(line => line.Length).Select(line => new Anchor(line.Entity, line.Start[0], line.Start[1]));
        var matrix = geometry.View.ModelToViewTransform?.ArrayData as double[];
        var rims = geometry.Rims.Concat(geometry.EndArcs).Where(p => p.Axis?.Length>=6 && matrix?.Length>=9 &&
            Math.Abs(p.Axis[3]*matrix[axis]+p.Axis[4]*matrix[axis+3]+p.Axis[5]*matrix[axis+6]) > .999999);
        var candidates = edges.Concat(rims).Concat(geometry.Vertices).Concat(geometry.OutlineVertices)
            .Where(p => Coordinate(p,horizontal)>=low-DrawingAnnotationRules.ContactTolerance &&
                Coordinate(p,horizontal)<=high+DrawingAnnotationRules.ContactTolerance)
            .OrderBy(p => Coordinate(p,horizontal)).ToArray();
        if (candidates.Length<2 || !DrawingAnnotationRules.OverallRange(Coordinate(candidates[0],horizontal),
                Coordinate(candidates[candidates.Length-1],horizontal),low,high))
        {
            if (DiameterCovers(geometry,horizontal,low,high)) return true;
            if (ClippedDiameterSpan(geometry,horizontal,low,high,candidates)) return true;
        }
        if (candidates.Length < 2) return false;
        var min = Coordinate(candidates[0], horizontal);
        var max = Coordinate(candidates[candidates.Length-1], horizontal);
        if (!DrawingAnnotationRules.OverallRange(min,max,low,high) &&
            !VerifiedPartExtremes(geometry, matrix, axis, min, max))
        {
            PluginDiagnosticLog.Record("工程图外形",geometry.View.GetName2() + " · 方向 " + axis +
                " · 外轮廓 " + low + "/" + high + " · 实体投影 " + min + "/" + max);
            return false;
        }
        if (MatchingLinearDimensions(geometry,horizontal,min,max).Any()) return true;
        // 同一极值只取不同类别的少量关联对象，避免曲面端点单次选择失败后丢失总高。
        Anchor[] At(double extreme) => candidates.Where(p =>
                Math.Abs(Coordinate(p,horizontal)-extreme) <= DrawingAnnotationRules.StationTolerance*geometry.Scale)
            .GroupBy(p => p.Entity is IVertex ? 0 : p.Axis == null ? 1 : 2).Select(g => g.First()).ToArray();
        var starts = At(min);
        var ends = At(max);
        foreach (var first in starts)
        foreach (var last in ends)
            if (AddLinear(geometry, first.Entity, last.Entity, (max-min)/geometry.Scale, horizontal, Offset, fromDatum: true))
                return true;
        PluginDiagnosticLog.Record("工程图外形",geometry.View.GetName2()+" · 方向 "+axis+
            " · 原生关联未通过 "+min+"/"+max+" · 两端候选 "+starts.Length+"/"+ends.Length);
        return false;
    }

    private static bool VerifiedPartExtremes(ViewGeometry geometry,double[] matrix,int axis,double min,double max) =>
        SolidExtent(geometry.View,matrix,axis,out var low,out var high) &&
        DrawingAnnotationRules.MeasuredExtremes(min,max,low,high,geometry.Scale);

    internal static bool SolidExtent(IView view,double[] matrix,int axis,out double low,out double high)
    {
        low=double.PositiveInfinity;
        high=double.NegativeInfinity;
        if (matrix == null || matrix.Length < 13) return false;
        try
        {
            if (view.ReferencedDocument is not IModelDoc2 model || model is not IPartDoc part ||
                string.IsNullOrEmpty(view.ReferencedConfiguration) ||
                !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,view.ReferencedConfiguration,
                    StringComparison.OrdinalIgnoreCase) ||
                part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] bodies || bodies.Length == 0)
                return false;
            foreach (var solid in bodies)
            {
                if (solid is not IBody2 body) return false;
                for (var sign=-1;sign<=1;sign+=2)
                {
                    if (!body.GetExtremePoint(sign*matrix[axis],sign*matrix[axis+3],sign*matrix[axis+6],
                            out var x,out var y,out var z) ||
                        DrawingAnnotationRules.ProjectPoint(new[]{x,y,z},matrix) is not double[] point) return false;
                    if (sign<0) low=Math.Min(low,point[axis]);
                    else high=Math.Max(high,point[axis]);
                }
            }
            return high>low;
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            RecordNativeAnnotation("外形端点核对",view,error);
            return false;
        }
    }

    private bool AddLinear(ViewGeometry geometry, object first, object second, double expected, bool horizontal,
        double offset, bool fromDatum = false, double? featureHeight = null, double? midpoint = null,
        Func<IDisplayDimension,bool> verify = null)
    {
        var type = horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
        if (verify==null && (fromDatum ? geometry.HasDatumDimension(expected, type, first, second) : geometry.HasDimension(expected, type))) return true;
        var box = geometry.Bounds;
        var x = horizontal ? midpoint ?? box.X : offset < 0 ? box.Right - offset : box.Left - offset;
        var y = horizontal ? (offset < 0 ? box.Bottom + offset : (featureHeight ?? box.Top) + offset) : midpoint ?? box.Y;
        if (!CanPlace(x, y))
        {
            if (horizontal) y = (offset < 0 ? box.Top : box.Bottom) - offset;
            else x = (offset < 0 ? box.Left : box.Right) + offset;
        }
        if (!CanPlace(x, y)) return false;
        return TryCreate(geometry, first, second, expected, type,
            () => (horizontal ? document.AddHorizontalDimension2(x, y, 0)
                : document.AddVerticalDimension2(x, y, 0)) as IDisplayDimension,
            prepare: fromDatum ? UseArcCenters : null, verify:verify);
    }

    private void SupplementCircles(ViewGeometry geometry, Anchor? axis, List<string> findings)
    {
        var interior = InteriorCircles(geometry, axis);
        if (interior.Length == 0) return;
        var hasDatum=LocateAndAnnotateHoles(geometry,interior,axis,findings);
        var groups = interior.Where(circle => Profile(geometry,circle) == null &&
                !CounterboreCircle(geometry,circle) && CanAddBareDiameter(circle))
            .GroupBy(circle => Math.Round(circle.Diameter / EntityTolerance)).ToArray();
        var index = 0;
        foreach (var group in groups.OrderByDescending(group => group.Count()))
        {
            var circle = group.OrderByDescending(item => item.X).First();
            var type = swDimensionType_e.swDiameterDimension;
            if (geometry.HasDimension(circle.Diameter, type)) continue;

            var x = geometry.Bounds.Right + Offset;
            var y = Math.Min(geometry.Bounds.Top, Math.Max(geometry.Bounds.Bottom, circle.Y)) - index * Offset;
            if (!CanPlace(x, y) ||
                !TryCreate(geometry, circle.Entity, null, circle.Diameter, type,
                    () => document.AddDiameterDimension2(x, y, 0) as IDisplayDimension))
                findings.Add("有圆形特征的直径未能可靠标注，请人工核对。");
            index++;
        }

        if (!hasDatum) CompleteViewLocations(geometry,interior,axis,findings);
    }

    private void CompleteViewLocations(ViewGeometry geometry,Anchor[] interior,Anchor? axis,List<string> findings)
    {
        interior = interior.Where(h => !geometry.Indexed.Any(r=>SameCenter(h,r))).ToArray();
        if (interior.Length == 0) return;

        var datum = axis ?? CornerDatum(geometry);
        if (PlanCoordinates(geometry,interior,datum,findings)) return;
        if (Auxiliary(geometry.View)) PluginDiagnosticLog.Record("工程图定位",geometry.View.GetName2()+
            " · 孔数 "+interior.Length+" · 同轴 "+geometry.OpeningAxis.HasValue+" · 角点 "+CornerDatum(geometry).HasValue);
        if (geometry.OpeningAxis.HasValue)
        {
            interior = LocateRings(geometry,interior);
            if (interior.Length == 0) return;
        }
        bool Locate(bool horizontal)
        {
            if (interior.All(c=>AxisLocated(geometry,c,horizontal))) return true;
            if (!geometry.LinkedLocations && LocateSymmetricPairs(geometry,interior,horizontal,findings)) return true;
            if (Auxiliary(geometry.View))
                PluginDiagnosticLog.Record("工程图孔站位",geometry.View.GetName2()+" · "+horizontal+" · 轴 "+geometry.AxisStation[horizontal ? 0 : 1]+
                    " · 基准 "+CommonStation(geometry.View,horizontal)+" · 孔 "+string.Join("/",interior.Select(h=>Coordinate(h,horizontal))));
            var reference = LocationOrigin(geometry,horizontal,datum);
            if (!reference.HasValue) return false;
            var pending=PendingStations(geometry,interior,horizontal,reference.Value);
            if(pending.Length==0) return true;
            var done = AddHoleChain(geometry,pending,reference.Value,horizontal,out var complete,findings) ?
                complete : AddLocations(geometry,pending,reference.Value,horizontal,findings:findings);
            if (done) foreach (var h in interior) geometry.Located.Add((horizontal,StationKey(h,horizontal)));
            if (done && interior.Any(c=>!Close(Coordinate(c,horizontal),Coordinate(reference.Value,horizontal))))
                RememberStation(geometry.View,horizontal,Coordinate(reference.Value,horizontal));
            return done;
        }
        // 预先核对两个方向，先处理 X 或先处理 Y 均应得到相同的联动条件。
        geometry.LinkedLocations |= DenseLocationSide(geometry,interior);
        var xDone = Locate(true);
        var yDone = Locate(false);
        if (xDone && yDone) return;
        PluginDiagnosticLog.Record("工程图定位",geometry.View.GetName2()+" · 水平 "+xDone+" · 竖直 "+yDone);
        findings.Add("有圆形特征的定位尺寸需从同一设计基准人工核对。");
    }

    private bool CanPlace(double x, double y) => page.Contains(x, y) && (!title.Valid || !title.Contains(x, y));

    internal IReadOnlyList<DrawingDimensionLabel> Arrange(IView[] views)
    {
        var ranges=new Dictionary<IDisplayDimension,LinearSpan>();
        foreach (var view in views) ArrangeLinearDimensions(view,ranges);
        return DrawingDimensionLabel.Arrange(views,page,title,viewBorder,verifiedHoleNotes,ranges,projectionBodies);
    }

    private static Anchor? CornerDatum(ViewGeometry geometry)
    {
        var corner = geometry.Bounds.Inset(geometry.Border);
        bool AtCorner(double x,double y)=>DrawingAnnotationRules.DatumCorner(x,y,corner.Left,corner.Bottom,geometry.Scale);
        foreach (var edge in geometry.Lines)
        {
            if (edge.Entity is not IEdge native) continue;
            if (AtCorner(edge.Start[0],edge.Start[1]) &&
                native.GetStartVertex() is IVertex start) return new Anchor(start, edge.Start[0], edge.Start[1]);
            if (AtCorner(edge.End[0],edge.End[1]) &&
                native.GetEndVertex() is IVertex end) return new Anchor(end, edge.End[0], edge.End[1]);
        }
        var vertex = geometry.Vertices.FirstOrDefault(item => AtCorner(item.X,item.Y));
        return vertex.Entity == null ? (Anchor?)null : vertex;
    }

    private static Anchor? EdgeDatum(ViewGeometry geometry, bool horizontal,double? station=null)
    {
        var index = horizontal ? 0 : 1;
        var box = geometry.Bounds.Inset(geometry.Border);
        var limit = station ?? (horizontal ? box.Left : box.Bottom);
        foreach (var edge in geometry.Lines.Where(line => DrawingAnnotationRules.DatumEdge(line.Start[index],
            line.End[index],limit,line.Length,geometry.Scale)).OrderByDescending(line => line.Length))
        {
            if (edge.Entity is not IEdge entity) continue;
            var start = edge.Start[1-index] < edge.End[1-index];
            var point = start ? edge.Start : edge.End;
            if ((start ? entity.GetStartVertex() : entity.GetEndVertex()) is IVertex vertex)
                return new Anchor(vertex,point[0],point[1]);
        }
        return null;
    }

    private bool AddLocations(ViewGeometry geometry, Anchor[] circles, Anchor datum, bool horizontal,bool tableOverview=false,List<string> findings=null)
    {
        var centered = datum.Axis != null && circles.All(circle => circles.Any(other =>
            EquivalentValue(circle.Diameter, other.Diameter) &&
            Close(Coordinate(other, horizontal), 2 * Coordinate(datum, horizontal) - Coordinate(circle, horizontal)) &&
            Close(Coordinate(other, !horizontal), Coordinate(circle, !horizontal))));
        var offsets = circles.Select(circle => (Circle: circle, Delta: Coordinate(circle, horizontal) - Coordinate(datum, horizontal)))
            .Where(item => centered ? item.Delta > EntityTolerance : Math.Abs(item.Delta) > EntityTolerance)
            .GroupBy(item => Math.Round(item.Delta / (DrawingAnnotationRules.StationTolerance*geometry.Scale)))
            .Select(group => horizontal ? group.OrderByDescending(item=>item.Circle.Y).First() :
                group.OrderBy(item=>item.Circle.X).First()).OrderBy(item => Math.Abs(item.Delta)).ToArray();
        var previousAxes=verifiedOrdinateAxes.Count;
        var deltas=offsets.Select(o=>o.Delta).ToArray();
        var sides=tableOverview && offsets.Length>=2*DrawingAnnotationRules.ChainPair
            ? DrawingAnnotationRules.PerimeterSides(offsets.Select(item=>(item.Delta,Coordinate(item.Circle,!horizontal))).ToArray(),
                horizontal ? geometry.Bounds.Y : geometry.Bounds.X) : null;
        DrawingDimensionLabel[] obstacles=null;
        var estimates=new Dictionary<(int Index,int Side),(double Cost,Anchor Point)>();
        double Estimate(int index,int side,out Anchor h)
        {
            var key=(index,side);
            if(!estimates.TryGetValue(key,out var e))
            {
                var cost=Evaluate(index,side,out var point);
                estimates[key]=e=(cost,point);
            }
            h=e.Point;
            return e.Cost;
        }
        double Evaluate(int index,int side,out Anchor h)
        {
            obstacles??=Dimensions(geometry.View).Where(d=>!IsOrdinate(d))
                .Select(d=>DrawingDimensionLabel.Read(geometry.View,d,d.GetAnnotation() as IAnnotation))
                .Where(l=>l!=null).ToArray();
            var item=offsets[index];
            h=circles.Where(a=>Math.Abs(Coordinate(a,horizontal)-Coordinate(item.Circle,horizontal))<=
                DrawingAnnotationRules.StationTolerance*geometry.Scale).OrderByDescending(a=>side*Coordinate(a,!horizontal)).First();
            var point=h;
            var x=horizontal ? h.X : side>0 ? geometry.Bounds.Right+3*Offset : geometry.Bounds.Left-3*Offset;
            var y=horizontal ? (side>0 ? geometry.Bounds.Top+3*Offset : geometry.Bounds.Bottom-3*Offset) : h.Y;
            var box=new DrawingBounds(x-Offset/3,y-Offset/3,x+Offset/3,y+Offset/3);
            var crossings=obstacles.Sum(o=>o.CalloutPenalty(point.X,point.Y,x,y));
            if(double.IsInfinity(crossings)) return double.PositiveInfinity;
            var interference=obstacles.Sum(o=>o.RouteInterference(point.X,point.Y,x,y,box))+Math.Abs(x-h.X)+Math.Abs(y-h.Y);
            return crossings+interference/(1+interference);
        }
        double Penalty(int index)
        {
            var cost=Estimate(index,sides?[index]??1,out var near);
            offsets[index]=(near,Coordinate(near,horizontal)-Coordinate(datum,horizontal));
            return cost;
        }
        if(tableOverview)
        {
            if(sides!=null)
            {
                var order=Enumerable.Range(0,sides.Length).ToArray();
                sides=DrawingAnnotationRules.RouteSides(sides,order.Select(i=>Estimate(i,-1,out _)).ToArray(),
                    order.Select(i=>Estimate(i,1,out _)).ToArray());
            }
            var results=true;
            var viewName=geometry.View.GetName2();
            foreach(var side in sides==null ? new[]{1} : new[]{-1,1})
            {
                var main=DrawingAnnotationRules.MainStations(deltas,i=>sides==null || sides[i]==side ? Penalty(i) : double.PositiveInfinity,fillRail:true);
                PluginDiagnosticLog.Record("工程图主图代表坐标",geometry.View.GetName2()+" · "+(horizontal?"水平":"垂直")+
                    " · 侧 "+side+" · "+main.Length+"/"+deltas.Length);
                if(main.Length==0) { results=false; continue; }
                var stations=main.Select(i=>offsets[i].Circle).ToArray();
                var expected=stations.Select(h=>Coordinate(h,horizontal)).ToArray();
                foreach(var value in expected)
                    plannedMain.Add((viewName,horizontal,(value-Coordinate(datum,horizontal))/geometry.Scale));
                if(datum.Entity is IVertex &&
                    AddOrdinateAxis(geometry,datum,stations,horizontal,perimeter:side)) continue;
                var partial=verifiedOrdinateAxes.Skip(previousAxes).Where(a=>a.View==viewName)
                    .SelectMany(a=>a.Stations).ToArray();
                var remainingMain=DrawingAnnotationRules.PendingLocations(expected,partial,geometry.Scale);
                if(remainingMain.Length==0) continue;
                // CL13 有孔表时不把部分失败转换为普通线性尺寸。保留计划供 H05 复开逐站核对。
                results=false;
                findings?.Add(viewName+" · "+(horizontal?"X":"Y")+" · "+DrawingAnnotationRules.MissingLinkedAxis);
                PluginDiagnosticLog.Record("工程图主图缺站",viewName+" · "+(horizontal?"X":"Y")+" · "+
                    string.Join("/",remainingMain.Select(i=>Millimetres((expected[i]-Coordinate(datum,horizontal))/geometry.Scale))));
            }
            return results;
        }
        if(geometry.LinkedLocations && datum.Entity is IVertex && offsets.Length>0)
        {
            // CL13 无孔表时全部站位参与分排，不能只取可读子集后再把余项逐个改成普通线性。
            var stations=offsets.Select(item=>item.Circle).ToArray();
            if(AddOrdinateAxis(geometry,datum,stations,horizontal)) return true;
            var done=verifiedOrdinateAxes.Skip(previousAxes).SelectMany(axis=>axis.Stations).ToArray();
            var missing=DrawingAnnotationRules.PendingLocations(stations.Select(o=>Coordinate(o,horizontal)).ToArray(),
                done,geometry.Scale);
            if(missing.Length==0) return true;
            var viewName=geometry.View.GetName2();
            findings?.Add(viewName+" · "+(horizontal?"X":"Y")+" · "+DrawingAnnotationRules.MissingLinkedAxis);
            PluginDiagnosticLog.Record("工程图主图缺站",viewName+" · "+(horizontal?"X":"Y")+" · "+
                string.Join("/",missing.Select(i=>Millimetres(offsets[i].Delta/geometry.Scale))));
            return false;
        }
        var verified=true;
        var row = 2;
        var opposite = 2;
        DrawingBounds[] Neighbours() => geometry.Neighbours ??= SheetModelViews((IDrawingDoc)document)
            .Where(v=>!ReferenceEquals(v,geometry.View)).Select(DrawingBounds.Read).Where(b=>b.Valid).ToArray();
        bool Free(double mid,double offset)
        {
            var neighbours=Neighbours();
            var box=geometry.Bounds;
            var x=horizontal ? mid : offset>0 ? box.Left-offset : box.Right-offset;
            var y=horizontal ? (offset>0 ? box.Top+offset : box.Bottom+offset) : mid;
            var area=new DrawingBounds(x-Offset,y-Offset,x+Offset,y+Offset);
            return page.Contains(area,0) && (!title.Valid || !area.Intersects(title,0)) &&
                !neighbours.Any(b=>area.Intersects(b.Inset(viewBorder),0));
        }
        var priority=DrawingAnnotationRules.SpreadLocations(offsets.Select(o=>o.Delta).ToArray());
        var max=DrawingAnnotationRules.MaximumLocationRows+1;
        foreach(var item in priority.Concat(Enumerable.Range(0,offsets.Length).Except(priority)).Select(i=>offsets[i]))
        {
            var span = Math.Abs(item.Delta) / geometry.Scale;
            var current = Coordinate(item.Circle,horizontal);
            if (MatchingLinearDimensions(geometry,horizontal,Math.Min(current,current-item.Delta),Math.Max(current,current-item.Delta))
                .Any(d => !d.GetOverride() && Math.Abs(ReadValue(d)-span)<=DrawingAnnotationRules.StationTolerance &&
                    HasHoleReference(d,item.Circle,geometry))) continue;
            var mid = current-item.Delta/2;
            var crowdedAxis=offsets.Length>=DrawingAnnotationRules.MinimumChainHoleCount;
            var primary=row<=max && (!crowdedAxis || Free(mid,Offset*row));
            var flip=crowdedAxis && (!primary || geometry.LinkedLocations && row>opposite) &&
                opposite<=max && Free(mid,-Offset*opposite);
            var station = item.Circle;
            if (flip)
                station = circles.Where(s=>Close(Coordinate(s,horizontal),current)).OrderBy(s=>horizontal ? s.Y : -s.X).First();
            var offset=flip?-Offset*opposite:Offset*row;
            bool Measure(object basis)=>AddLinear(geometry,basis,station.Entity,span,horizontal,offset,
                fromDatum:true,midpoint:crowdedAxis ? mid : (double?)null);
            var placed=(primary || flip) && Measure(datum.Entity);
            if(DrawingAnnotationRules.RetryHoleEdge(placed,primary || flip,datum.Entity is IVertex))
            {
                // 顶点选择失败时只重试同一基准上的实体直边，保持本孔和原始尺寸方向。
                int i=horizontal?0:1;
                var at=Coordinate(datum,horizontal);
                var edge=geometry.Lines.Where(e=>e.Aligned(!horizontal) &&
                    DrawingAnnotationRules.DatumEdge(e.Start[i],e.End[i],at,e.Length,geometry.Scale))
                    .OrderByDescending(e=>e.Length).FirstOrDefault();
                if(edge.Entity is IEdge)
                    placed=Measure(edge.Entity);
            }
            if(placed) { if(flip) opposite++; else row++; }
            if(!placed) placed=TryLocationDetail(geometry,datum,station,horizontal,findings);
            if(placed) geometry.Located.Add((horizontal,StationKey(station,horizontal)));
            else verified=false;
        }
        return verified;
    }

    private Anchor[] PendingStations(ViewGeometry geometry,Anchor[] holes,bool horizontal,Anchor origin,
        IDisplayDimension[] current=null,LinearSpan[] known=null)
    {
        var design=current ?? geometry.OriginalDimensions;
        var zero=Coordinate(origin,horizontal);
        var spans=known ?? (design.Length==0 ? Array.Empty<LinearSpan>() :
                ReferenceEquals(design,geometry.OriginalDimensions)
                    ? (geometry.OriginalLocationSpans??=ReadLinearSpans(geometry.View,design))
                    : ReadLinearSpans(geometry.View,design));
        // CL13 已导入的普通孔位不得抢占站位。仅在原生坐标实际成功后撤掉对应普通读数。
        if(geometry.LinkedLocations)
            spans=spans.Where(s=>!DatumHoleSpan(geometry,holes,s,horizontal,zero)).ToArray();
        var proven=ConfirmedStations(geometry,holes,horizontal,zero,design,spans);
        return holes.Where(h=>!AxisLocated(geometry,h,horizontal) &&
            !DrawingAnnotationRules.LocationCovered(Coordinate(h,horizontal),proven,geometry.Scale)).ToArray();
    }

    // H02 同一方向的尺寸必须确实从选定基准到孔心。两孔间距、孔规格、覆盖值均不能充当定位。
    private double[] ConfirmedStations(ViewGeometry view,IEnumerable<Anchor> points,bool horizontal,double origin,
        IDisplayDimension[] dimensions,LinearSpan[] spans)
    {
        var tolerance=DrawingAnnotationRules.StationTolerance*view.Scale;
        var type=horizontal?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension;
        bool Visible(IDisplayDimension d)=>audit!=null || d.GetAnnotation() is IAnnotation annotation &&
            !annotation.IsDangling() && annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
        var ordinates=dimensions.Where(d=>(audit?.Kind(d) ?? (swDimensionType_e)d.Type2)==type &&
            !(audit?.Overridden(d) ?? d.GetOverride()) && Visible(d)).Select(d=>(Dim:d,Span:Math.Abs(audit?.Value(d) ?? ReadValue(d))*view.Scale)).ToArray();
        var linear=spans.Where(s=>s.Horizontal==horizontal && !(audit?.Overridden(s.Dimension) ?? s.Dimension.GetOverride()) &&
            !DrawingAnnotationRules.PitchExpression.IsMatch((audit?.Prefix(s.Dimension) ?? s.Dimension.GetText(TextPrefix)) ?? ""))
            // ReadLinearSpans 已把生成时的模型实测值或自检时的双箭头跨度与两条界线逐一配对。
            // 后台复开时重复访问导入草图的 IDimension.SystemValue 会触发 RPC_E_SERVERFAULT。
            .Select(s=>(Item:s,Span:audit==null ? Math.Abs(ReadValue(s.Dimension))*view.Scale : audit.Span(s.Dimension)*view.Scale))
            .ToArray();
        bool HoleEnd(LinearSpan s,Anchor hole)
        {
            if(HasHoleReference(s.Dimension,hole,view)) return true;
            if(hole.Diameter>0 && (audit?.Attached(s.Annotation) ?? s.Annotation.GetAttachedEntities3()) is object[] pair &&
                pair.Length==2 && pair.Any(e=>e is IEdge || e is IVertex) && pair.Any(e=>e is ISketchLine) &&
                !WitnessOutsideBody(s,view.Bounds.Inset(view.Border),both:true))
            {
                foreach(var line in pair.OfType<ISketchLine>())
                    if(HoleAxisReference(view,ProjectHoleAxis(view,line),horizontal,hole)) return true;
            }
            if(audit==null || !(hole.Diameter>0) ||
                !DrawingAnnotationRules.HoleWitness(s.WitnessLines,horizontal,origin,Coordinate(hole,horizontal),
                    Coordinate(hole,!horizontal),view.Scale,hole.Diameter*view.Scale/2,WitnessGap(),s.Annotation.GetAttachedEntityCount3()) ||
                WitnessOutsideBody(s,view.Bounds.Inset(view.Border),both:true)) return false;
            return dimensions.Any(d=>audit.Kind(d)==swDimensionType_e.swDiameterDimension && !audit.Overridden(d) &&
                HasHoleReference(d,hole,view));
        }
        var result=new List<double>();
        foreach(var p in points)
        {
            var at=Coordinate(p,horizontal);
            var length=Math.Abs(at-origin);
            if(ordinates.Any(o=>Math.Abs(o.Span-length)<=tolerance && (HasHoleReference(o.Dim,p,view) ||
                    audit!=null && audit.CheckedOrdinates.TryGetValue(o.Dim,out var proof) &&
                    proof.Direction==(int)type && Math.Abs(proof.Origin-origin)<=tolerance &&
                    DrawingAnnotationRules.StationMatches(at,origin,audit.Value(o.Dim),view.Scale))) ||
                linear.Any(l=>Math.Abs(l.Span-length)<=tolerance &&
                    DrawingAnnotationRules.SameLinearExtent(l.Item.Start,l.Item.End,origin,at,tolerance) &&
                    HoleEnd(l.Item,p))) result.Add(at);
        }
        return result.ToArray();
    }

    private bool HasDesignLocation(ViewGeometry geometry,Anchor[] holes,bool horizontal) =>
        geometry.OriginalDimensions.Any(dimension => FitsDimensionType(dimension, horizontal
            ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension) &&
            holes.Any(hole => HasHoleReference(dimension, hole, geometry)));

    private bool AddHoleChain(ViewGeometry geometry, Anchor[] holes, Anchor datum, bool horizontal, out bool complete,List<string> findings)
    {
        complete = false;
        var reference = Coordinate(datum, horizontal);
        // Existing design locations keep their established datum and tolerance.
        if (geometry.LinkedLocations || holes.Length < DrawingAnnotationRules.MinimumChainHoleCount || datum.Axis != null ||
            HasDesignLocation(geometry,holes,horizontal)) return false;
        var rows = holes.Where(geometry.InternalCircle)
            .GroupBy(hole => Math.Round(Coordinate(hole, !horizontal) / EntityTolerance))
            .Where(row => row.Count() >= DrawingAnnotationRules.MinimumChainHoleCount)
            .Select(row=>row.OrderBy(hole=>Coordinate(hole,horizontal)).ToArray())
            .OrderByDescending(row => row.Length).ToArray();
        if (rows.Length==0) return false;
        var stations=rows[0];
        if (DrawingAnnotationRules.PreferChain(holes.Length) && geometry.Scale>0)
        {
            // 密集视图先选同一排实际等距孔组，不能将不同排的投影站位交替串标。
            var best=rows.SelectMany(row=>DrawingAnnotationRules.EqualRuns(
                    row.Select(h=>Coordinate(h,horizontal)/geometry.Scale).ToArray())
                    .Select(run=>row.Skip(run.Start).Take(run.Count).ToArray()))
                .OrderByDescending(r=>r.Length)
                .FirstOrDefault(r=>ConfirmRow(geometry,r,horizontal,out _));
            if (best==null) return false;
            stations=best;
            PluginDiagnosticLog.Record("工程图孔位链",geometry.View.GetName2()+" · 等距孔 "+stations.Length);
        }
        var reversed = reference>Coordinate(stations[stations.Length-1],horizontal)+EntityTolerance;
        if (!reversed && reference>=Coordinate(stations[0],horizontal)-EntityTolerance) return false;

        var pitch = 0d;
        var compress = ConfirmRow(geometry,stations,horizontal,out pitch) &&
            document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) == (int)swLengthUnit_e.swMM;
        if (!compress) return false;
        if (reversed) Array.Reverse(stations);
        var previous = datum;
        complete = true;
        foreach (var current in new[] { stations[0],stations[stations.Length-1] })
        {
            var first = Coordinate(previous, horizontal);
            var last = Coordinate(current, horizontal);
            var length = Math.Abs(last-first) / geometry.Scale;
            if (length > EntityTolerance)
            {
                var x = horizontal ? (first + last) / 2 : geometry.Bounds.Left - Offset * 2;
                var y = horizontal ? geometry.Bounds.Top + Offset * 2 : (first + last) / 2;
                var type = horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
                complete &= CanPlace(x, y) && TryCreate(geometry, previous.Entity, current.Entity, length, type, () =>
                     (horizontal ? document.AddHorizontalDimension2(x, y, 0) : document.AddVerticalDimension2(x, y, 0)) as IDisplayDimension,
                    accepted: dimension =>
                    {
                        if (previous.Entity == datum.Entity) return;
                        SetPitch(dimension,stations.Length,pitch);
                    }, prepare: UseArcCenters);
            }
            previous = current;
        }
        var remaining = holes.Where(hole => !stations.Any(station =>
            Close(Coordinate(hole, horizontal), Coordinate(station, horizontal)))).ToArray();
        if(!complete)
        {
            var live=Dimensions(geometry.View).ToArray();
            remaining=PendingStations(geometry,holes,horizontal,datum,live);
            complete=remaining.Length==0 || AddLocations(geometry,remaining,datum,horizontal,findings:findings);
        }
        else if(remaining.Length>0) complete=AddLocations(geometry,remaining,datum,horizontal,findings:findings);
        return true;
    }

    private bool TryCreate(ViewGeometry geometry, object first, object second, double expected, swDimensionType_e type,
        Func<IDisplayDimension> add, Action<IDisplayDimension> accepted = null, Action<IDisplayDimension> prepare = null,
        Func<IDisplayDimension,bool> verify = null)
    {
        document.ClearSelection2(true);
        try
        {
            var view = geometry.View;
            if (!SelectInView(view,first,false) || (second!=null && !SelectInView(view,second,true))) return false;
            var dimension = add();
            if (dimension == null) return false;
            prepare?.Invoke(dimension);
            var annotation = dimension.GetAnnotation() as IAnnotation;
            var value = ReadValue(dimension);
            if (annotation != null && !annotation.IsDangling() && FitsDimensionType(dimension, type) && EquivalentValue(value, expected) &&
                (verify == null || verify(dimension)))
            {
                geometry.Measured.Add((type, value));
                accepted?.Invoke(dimension);
                return true;
            }

            document.ClearSelection2(true);
            if (annotation == null || !annotation.Select3(false, null) || !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("自动标注无法核对测量值，且不能安全撤除该尺寸，草稿未保存。");
            return false;
        }
        finally { document.ClearSelection2(true); }
    }

    private static void UseArcCenters(IDisplayDimension displayed)
    {
        var dimension = displayed.GetDimension2(0);
        if (dimension == null) return;
        var center = (int)swArcEndCondition_e.swArcEndConditionCenter;
        for (var endpoint = 1; endpoint <= 2; endpoint++)
            if (dimension.GetArcEndCondition(endpoint) > (int)swArcEndCondition_e.swArcEndConditionNone)
                dimension.SetArcEndCondition(endpoint, center);
    }

    private static double ReadValue(IDisplayDimension dimension) =>
        dimension.GetDimension2(0)?.SystemValue ?? double.NaN;

    private static bool EquivalentValue(double first, double second) =>
        Math.Abs(first - second) <= Math.Max(0.00002, Math.Abs(second) * 0.0001);

    // 仅自检本次只读图页时复用，生成过程中新增或隐藏尺寸后仍重新读取。
    private readonly Dictionary<IView,IDisplayDimension[]> auditDimensions = new();
    internal void RegisterDimensions(IView view,IEnumerable<IDisplayDimension> visible) =>
        auditDimensions[view] = visible.ToArray();
    private IDisplayDimension[] AuditDimensions(IView view) =>
        auditDimensions.TryGetValue(view,out var known) ? known : null;

    private ViewGeometry ReadGeometry(IView view, bool includeCircles, bool partCoordinates = false,bool tableOnly=false)
    {
        currentTransform = null;
        var geometry = new ViewGeometry(view, viewBorder, tableOnly ? Array.Empty<IDisplayDimension>() : AuditDimensions(view));
        var transform = view.ModelToViewTransform;
        if (transform == null || geometry.Scale <= 0 || !geometry.Bounds.Valid) return geometry;
        var partView = partCoordinates || DrawingToolProtocol.IsPart(view.GetReferencedModelName()) ||
            view.ReferencedDocument is IModelDoc2 model && model.GetType() == (int)swDocumentTypes_e.swDocPART;
        foreach (var component in (view.GetVisibleComponents() as object[] ?? Array.Empty<object>()).OfType<Component2>())
        {
            // A part drawing component already carries the sheet placement. Its edge vertices are in part space.
            var componentTransform = partView ? null : component.Transform2;
            if(!tableOnly)
            {
                // 只读自检仅有部分规则需要顶点。局限在当前视图和本轮复核内，出图时仍在改图前读取。
                void LoadVertices()
                {
                    var vertices = view.GetVisibleEntities2(component, (int)swViewEntityType_e.swViewEntityType_Vertex) as object[];
                    if (vertices != null && geometry.ModelAnchors.Count + geometry.PaperAnchors.Count + vertices.Length <= EntityLimit)
                        foreach (var vertex in vertices.OfType<IVertex>())
                        {
                            var raw = vertex.GetPoint() as double[];
                            var box = geometry.Bounds.Inset(viewBorder);
                            var point = DrawingAnnotationRules.VisibleVertex(raw,Project(raw,componentTransform,transform),
                                box.Left,box.Bottom,box.Right,box.Top);
                            if (point == null) continue;
                            // 视图级顶点可能包括倒角前的虚交点。纸面候选仅供总尺寸与原生模型值双重核实。
                            var anchors = ReferenceEquals(point,raw) ? geometry.PaperAnchors : geometry.ModelAnchors;
                            anchors.Add(new Anchor(vertex, point[0], point[1]));
                        }
                }
                if(audit==null) LoadVertices();
                else geometry.LoadAnchors+=LoadVertices;
            }
            if (!includeCircles) continue;
            var edges = view.GetVisibleEntities2(component, (int)swViewEntityType_e.swViewEntityType_Edge) as object[];
            if (edges == null || edges.Length > EntityLimit) continue;
            foreach (var edge in edges.OfType<IEdge>())
            {
                if (!(edge.GetCurve() is ICurve curve)) continue;
                if (curve.IsCircle()) AddCircle(geometry, edge, curve, componentTransform, transform);
                else if (curve.IsLine()) AddProjectedEdge(geometry, edge, componentTransform, transform);
                else { geometry.CurvedEdges.Add(edge); geometry.HasUnverifiedCurves = true; }
            }
        }
        return geometry;
    }

    private void AddCircle(ViewGeometry geometry, IEdge edge, ICurve curve, MathTransform component, MathTransform transform)
    {
        if (!(curve.CircleParams is double[] circle) || circle.Length < 7 || circle[6] <= EntityTolerance) return;

        var center = Project(circle, component, transform);
        var perpendicular = Project(new[] { circle[0] + circle[3], circle[1] + circle[4], circle[2] + circle[5] }, component, transform);
        if (center == null || perpendicular == null) return;
        var angleToSheet = Math.Abs(perpendicular[2] - center[2]) / geometry.Scale;
        // 已取 GetCurve。整圆直接批读区间，修剪弧仍用原生边的准确区间和中点。
        var values=edge.GetCurveParams2() as double[];
        var sweep=values?.Length>=8 ? Math.Abs(values[7]-values[6]) : 0;
        var range=sweep>=6.2 ? null : edge.GetCurveParams3();
        if(range!=null) sweep=Math.Abs(range.UMaxValue-range.UMinValue);
        if (sweep < 6.2)
        {
            if(range==null) return;
            var start = Project(range.StartPoint as double[], component, transform);
            var end = Project(range.EndPoint as double[], component, transform);
            // GetCurveParams3 的区间属于修剪后的边，基础曲线可能使用不同的起始参数。
            var midpoint = Project(edge.Evaluate2((range.UMinValue + range.UMaxValue) / 2, 0) as double[], component, transform);
            if (start == null || end == null || midpoint == null) { geometry.HasUnverifiedCurves = true; return; }
            if (angleToSheet < 0.02)
            {
                // 端面圆弧在轴向视图投影为直线。只将投影无深度歧义的轴向坐标用于端部总尺寸。
                if (Math.Abs(start[0]-end[0]) > EntityTolerance || Math.Abs(start[1]-end[1]) > EntityTolerance)
                    geometry.EndArcs.Add(new Anchor(edge,center[0],center[1],circle[6]*2,circle));
                return;
            }
            geometry.Arcs.Add(new ProjectedArc(edge, center, start, end, midpoint, circle[6], sweep, angleToSheet >= 0.99));
            return;
        }
        if (angleToSheet < 0.02)
            geometry.Rims.Add(new Anchor(edge, center[0], center[1], circle[6] * 2, circle));
        if (!DrawingAnnotationRules.TrueShape(angleToSheet))
        {
            if (angleToSheet >= 0.02) geometry.ObliqueCircles++;
            return;
        }
        var box = geometry.Bounds;
        var r = circle[6] * geometry.Scale;
        if (!box.Contains(new DrawingBounds(center[0] - r, center[1] - r, center[0] + r, center[1] + r), 0)) return;
        geometry.Circles.Add(new Anchor(edge, center[0], center[1], circle[6] * 2, circle));
    }

    private MathTransform currentTransform;
    private double[] currentMatrix;

    private double[] Project(double[] source, MathTransform component, MathTransform transform)
    {
        if (source == null || source.Length < 3 || transform == null) return null;
        if (component == null)
        {
            if (!ReferenceEquals(currentTransform,transform))
            {
                currentMatrix = transform.ArrayData as double[];
                currentTransform = transform;
            }
            if (DrawingAnnotationRules.ProjectPoint(source,currentMatrix) is double[] projected) return projected;
        }
        var point = math.CreatePoint(new[] { source[0], source[1], source[2] }) as IMathPoint;
        if (component != null) point = point?.MultiplyTransform(component) as IMathPoint;
        return (point?.MultiplyTransform(transform) as IMathPoint)?.ArrayData as double[];
    }

    private static double Coordinate(Anchor point, bool horizontal) => horizontal ? point.X : point.Y;

    private sealed partial class ViewGeometry
    {
        internal ViewGeometry(IView view, double border, IDisplayDimension[] audit = null)
        {
            View = view;
            Scale = view.ScaleDecimal;
            Border = border;
            Bounds = DrawingBounds.Projection(view,border);
            OriginalDimensions = audit ?? Dimensions(view).ToArray();
            Imported = audit != null ? Array.Empty<(IDisplayDimension,swDimensionType_e,double)>() :
                OriginalDimensions.Select(d => (d,(swDimensionType_e)d.Type2,ReadValue(d))).ToArray();
            Measured = Imported.Select(item => (item.Type,item.Value)).ToList();
        }

        internal bool LinkedLocations;
        internal IView View { get; }
        internal DrawingBounds Bounds { get; }
        internal double Scale { get; }
        internal double Border { get; }
        internal List<ProjectedEdge> Lines { get; } = new List<ProjectedEdge>();
        internal List<ProjectedArc> Arcs { get; } = new List<ProjectedArc>();
        internal HashSet<object> CurvedEdges { get; } = new HashSet<object>();
        internal bool HasUnverifiedCurves { get; set; }
        internal (IDisplayDimension Dimension,swDimensionType_e Type,double Value)[] Imported { get; }
        internal Dictionary<IDisplayDimension,Anchor[]> HoleReferences { get; } = new();
        internal readonly double?[] AxisStation=new double?[2];
        internal readonly HashSet<(bool Horizontal,long Station)> Located=new();
        internal Anchor? OpeningAxis { get; set; }
        internal IDisplayDimension[] OriginalDimensions { get; }
        internal LinearSpan[] OriginalLocationSpans;
        internal HashSet<object> WrittenQuantityEntities { get; set; }
        internal List<Anchor> EndArcs { get; } = new();
        internal Action LoadAnchors;
        internal readonly List<Anchor> ModelAnchors=new();
        internal readonly List<Anchor> PaperAnchors=new();
        private void EnsureAnchors()
        {
            var load=LoadAnchors;
            LoadAnchors=null;
            load?.Invoke();
        }
        internal List<Anchor> Vertices { get { EnsureAnchors(); return ModelAnchors; } }
        internal List<Anchor> OutlineVertices { get { EnsureAnchors(); return PaperAnchors; } }
        // 从视图内真实边按需读取孔壁与开口面。不同视图、重新打开和配置切换不共享 COM 引用。
        private readonly Dictionary<object,(IFace2 Face,IFace2 Wall)> Openings = new();
        private readonly Dictionary<IFace2,IFeature> owners = new();
        private readonly Dictionary<IFeature,string> wizardKinds = new();
        private readonly Dictionary<object,IFace2[]> circleFaces = new();
        private readonly Dictionary<object,bool> internalCircles = new();

        // 同一投影快照内，链式定位、中心标记、孔轴和孔口复核共享圆边相邻面。
        private IFace2[] CircleFaces(Anchor hole) =>
            circleFaces.TryGetValue(hole.Entity,out var faces) ? faces :
                circleFaces[hole.Entity]=AdjacentFaces(hole.Entity).ToArray();

        internal bool InternalCircle(Anchor hole) =>
            internalCircles.TryGetValue(hole.Entity,out var value) ? value :
                internalCircles[hole.Entity]=IsCylinderOpening(CircleFaces(hole));

        internal (IFace2 Face,IFace2 Wall) OpeningFor(Anchor hole)
        {
            if (Openings.TryGetValue(hole.Entity,out var pair)) return pair;
            var faces = CircleFaces(hole);
            return Openings[hole.Entity] = (faces.FirstOrDefault(face => hole.Axis != null && IsPerpendicularPlane(face,hole.Axis)),
                faces.FirstOrDefault(face => IsInternalCylinder(face,hole.Axis,hole.Diameter)));
        }
        internal IFeature Owner(IFace2 face)
        {
            if (face == null) return null;
            return owners.TryGetValue(face,out var source) ? source : owners[face] = HoleSource(face);
        }
        internal string WizardKind(IFeature source)
        {
            if (source == null) return null;
            if (wizardKinds.TryGetValue(source,out var type)) return type;
            return wizardKinds[source] = source.GetTypeName2() == "HoleWzd" &&
                HoleDefinitions.Get(source) is IWizardHoleFeatureData2 data ? ((swWzdHoleTypes_e)data.Type).ToString() : null;
        }
        internal List<Counterbore> ReverseCuts { get; } = new();
        internal Dictionary<object,HoleProfile> Profiles { get; } = new Dictionary<object,HoleProfile>();
        internal List<Anchor> AuxiliaryRims { get; } = new List<Anchor>();
        internal int ObliqueCircles { get; set; }
        internal DrawingBounds[] Neighbours { get; set; }
        internal List<Anchor> Indexed { get; } = new();
        internal int PatternRows { get; set; }
        internal List<Anchor> Circles { get; } = new List<Anchor>();
        internal List<Anchor> Rims { get; } = new List<Anchor>();
        internal Counterbore[] Counterbores { get; set; }
        internal List<(swDimensionType_e Type, double Value)> Measured { get; }

        internal bool HasDimension(double value, swDimensionType_e type) =>
            Measured.Any(dimension => (dimension.Type == type ||
                dimension.Type == swDimensionType_e.swLinearDimension && type != swDimensionType_e.swDiameterDimension)
                && EquivalentValue(dimension.Value, value));

        internal bool HasDatumDimension(double value, swDimensionType_e type, object first, object second) =>
            Imported.Any(item =>
                (item.Type == type || item.Type == swDimensionType_e.swLinearDimension)
                && !item.Dimension.GetOverride() && Math.Abs(item.Value-value)<=DrawingAnnotationRules.StationTolerance
                && item.Dimension.GetAnnotation() is IAnnotation annotation && !annotation.IsDangling()
                && annotation.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden
                && annotation.GetAttachedEntities3() is object[] attached && attached.Length == 2
                && attached.Contains(first) && attached.Contains(second));
    }

    private readonly struct Anchor
    {
        internal Anchor(object entity, double x, double y, double diameter = 0, double[] axis = null)
        { Entity = entity; X = x; Y = y; Diameter = diameter; Axis = axis; }

        internal object Entity { get; }
        internal double X { get; }
        internal double Y { get; }
        internal double Diameter { get; }
        internal double[] Axis { get; }
    }
}
