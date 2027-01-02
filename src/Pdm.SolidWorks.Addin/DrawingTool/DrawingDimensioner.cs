using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    internal Action<string> ReportStage { get; set; }

    // 复开只用保存证据及新枚举的对象。解除旧稿排版缓存对视图、实体和显示尺寸的持有，
    // 不对宿主共享的 RCW 强制 Release，也不在逐特征循环中强制回收。
    internal void FinishDraftPlacement()
    {
        layoutFront=layoutSide=layoutTop=sleeveMain=null;
        plannedSource=null;
        plannedSpecs=null;
        plannedDiameters.Clear();
        FinishHoleTablePlacement();
        draftArrayDimensions.Clear();
        machiningViews=chamferViews=Array.Empty<ViewGeometry>();
        layoutGeometry.Clear();
        witnessGeometry.Clear();
        entityIds.Clear();
        displayLinear.Clear();
        bevelLimits.Clear();
        pocketReadings.Clear();
        visualAttempts.Clear();
        slotFamilies.Clear();
        roundedEnds.Clear();
        faceDiameters.Clear();
        pitchRays.Clear();
        pendingFitDepths.Clear();
        checkedRims.Clear();
        markGroups.Clear();
        triedCones.Clear();
        chamferObstacles.Clear();
        chamferFamilies.Clear();
        outerCircuits.Clear();
        bevelGroups.Clear();
        cornerPlanes.Clear();
        retainedChamfers.Clear();
        savedChamferSources=replaceableChamferParameters.Values.ToArray();
        replaceableChamferParameters.Clear();
    }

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
    private const double Offset = DrawingAnnotationRules.FirstDimensionOffset;
    private const double EntityTolerance = 0.0001;
    private readonly IModelDoc2 document;
    private readonly IMathUtility math;
    private readonly DrawingBounds page;
    private readonly DrawingBounds title;
    private readonly double viewBorder;
    private readonly double sheetWidth,sheetHeight;

    private readonly DrawingAnnotationRules.LinearPitch pitch;
    internal DrawingAnnotationRules.LinearPitch LayoutPitch => pitch;
    internal void ReportPitch(List<string> findings)
    {
        if(pitch.FallbackNotice is string notice && !findings.Contains(notice)) findings.Add(notice);
    }
    private static DrawingAnnotationRules.LinearPitch ReadPitch(IModelDoc2 doc)
    {
        double ReadOffset(swUserPreferenceDoubleValue_e kind)
        {
            try
            {
                var offset=doc.Extension.GetUserPreferenceDouble((int)kind,0);
                if(offset>0 && !double.IsInfinity(offset)) return offset;
            }
            catch(System.Runtime.InteropServices.COMException ex)
            { PluginDiagnosticLog.Record("尺寸模板",kind+" · "+ex.ErrorCode); }
            PluginDiagnosticLog.Record("尺寸模板",kind+" 未取得有效纸面距离，采用后备距离。");
            return 0;
        }
        return new DrawingAnnotationRules.LinearPitch(ReadOffset(swUserPreferenceDoubleValue_e.swDetailingObjectToDimOffset),
            ReadOffset(swUserPreferenceDoubleValue_e.swDetailingDimToDimOffset),
            ReadOffset(swUserPreferenceDoubleValue_e.swDetailingArrowLength));
    }
    private readonly DrawingReadback audit;
    private readonly CancellationToken stop;
    private readonly ISldWorks nativeApplication;

    internal DrawingDimensioner(IModelDoc2 document, IMathUtility math, double width, double height, DrawingBounds title,
        DrawingReadback readback = null, CancellationToken stop = default, ISldWorks nativeApplication = null)
    {
        audit = readback;
        pitch=ReadPitch(document);
        this.stop = stop;
        this.nativeApplication = nativeApplication;
        this.document = document;
        this.math = math;
        this.title = title;
        sheetWidth=width;
        sheetHeight=height;
        page = new DrawingBounds(Math.Max(0.007,width*0.085), 0.008, width - 0.009, height - 0.012);
        viewBorder = DrawingSheetLayout.ViewBorder(width, height);
    }

    private ViewGeometry layoutTop,layoutSide;
    internal long OpeningMilliseconds { get; private set; }

    internal void Supplement(DrawingOrthographicViews views, List<string> findings, IView iso)
    {
        stop.ThrowIfCancellationRequested();
        if (math == null || !page.Valid)
        {
            findings.Add("未能识别可可靠补标的正投影视图，请人工补充尺寸。");
            return;
        }

        // CL12 预定义辅助视图可以独立存在，不依赖模板是否恰好含三个正投影视图。
        var auxiliary = SheetModelViews((IDrawingDoc)document).Where(Auxiliary)
            .Select(view => ReadGeometry(view, includeCircles: true)).ToArray();
        sleeveMain=null;
        attemptedSleeveSection=false;
        directedHoles.Clear();
        if (views == null)
        {
            var groups=SheetModelViews((IDrawingDoc)document).Where(v=>!Auxiliary(v) && v.ReferencedDocument is IPartDoc &&
                !v.IsFlatPatternView() && !DrawingSheetLayout.Isometric(v) && !v.IsBroken() && !v.IsCropped() &&
                v.GetDetail()==null && v.GetSection()==null).GroupBy(v=>(v.ReferencedDocument,v.ReferencedConfiguration));
            var measuredViews=new List<ViewGeometry>();
            foreach(var part in groups)
            {
                var shapes=part.Select(v=>ReadGeometry(v,true)).ToArray();
                measuredViews.AddRange(shapes);
                foreach(var shape in shapes) RegisterBoundary(shape,true,findings);
                SeedDesignLocations(shapes);
                ReviewComplexProfiles(shapes,findings);
                ReviewFilletQuantity(shapes,findings);
                ApplyChamfers(shapes,shapes.Concat(auxiliary.Where(g=>DrawingDerivedViews.SameSource(g.View,shapes[0].View))).ToArray(),findings);
                ReviewChamferLegs(shapes,findings);
                FinishHoleViews(shapes,null,null,findings);
                ReviewLocalChamferSpans(shapes,shapes.FirstOrDefault()?.View,findings);
                var pinFront=shapes.Where(g=>g.View.GetBaseView()==null).Take(2).ToArray();
                if(pinFront.Length==1) ReviewPinLocation(pinFront[0],shapes,findings);
            }
            SeedDesignLocations(auxiliary);
            findings.Add("未能识别完整投影组，已按现有清晰视图处理，请核对跨视图尺寸。");
            FinishHoleViews(auxiliary,null,null,findings);
            ReviewDuplicateHoleDiameters(measuredViews.Concat(auxiliary).ToArray(),findings);
            return;
        }
        var front = ReadGeometry(views.Front, includeCircles: true);
        var side = new Lazy<ViewGeometry>(() => ReadGeometry(views.Side, includeCircles: true));
        var top = new Lazy<ViewGeometry>(() => ReadGeometry(views.Top, includeCircles: true));
        var solids=OrdinaryBodies(front.View);
        var end = solids?.Separate==true ? null : new[] { new Lazy<ViewGeometry>(() => front), side, top }
            .FirstOrDefault(item => FindMainCircle(item.Value).HasValue);
        var geometryViews = new[] { front, side.Value, top.Value };
        stop.ThrowIfCancellationRequested();
        if(AllowSectionSubstitution && end!=null && end.Value!=front && Stock?.SingleStock!=true &&
            Transmission?.Wheel!=true && !SpringScope(front.View))
        {
            var duplicate=end.Value==top.Value?side.Value:top.Value;
            if(MergeEquivalentSide(front,duplicate,end.Value,geometryViews.Concat(auxiliary).Select(g=>g.View).ToArray(),findings,prepare:true))
                geometryViews=new[]{front,end.Value};
        }
        foreach(var shape in geometryViews) RegisterBoundary(shape,true,findings);
        foreach(var shape in auxiliary) RegisterBoundary(shape,false,findings);
        AddSpringWire(geometryViews.Concat(auxiliary).ToArray(),findings);
        foreach(var g in geometryViews) PrepareMirrorLocations(g,findings);
        SeedDesignLocations(geometryViews.Concat(auxiliary).ToArray());
        var openingTime = System.Diagnostics.Stopwatch.StartNew();
        layoutFront=front;
        layoutTop=top.Value;
        layoutSide=side.Value;
        foreach(var g in geometryViews.Concat(auxiliary)) PrepareDoubleRecess(g);
        var added = AddOpeningViews(geometryViews,auxiliary,findings,iso);
        stop.ThrowIfCancellationRequested();
        foreach(var shape in added) RegisterBoundary(shape,false,findings);
        OpeningMilliseconds = openingTime.ElapsedMilliseconds;
        var main=end==null ? null : FindMainCircle(end.Value);
        var shaft=LongitudinalSkinAxis(geometryViews)??(main is Anchor rim && ExteriorCylinderRim(rim)?rim.Axis:null);
        if(shaft!=null) SeedAxialEndDatum(front,shaft);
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
        ReportStage?.Invoke("正在核对倒角原生引用");
        stop.ThrowIfCancellationRequested();
        PluginDiagnosticLog.Record("工程图标注阶段", "开始核对倒角原生引用。");
        var chamferViews = geometryViews.Length==2 || front.OriginalDimensions.Take(DrawingAnnotationRules.PreferredFrontDimensionCount + 1).Count() <=
            DrawingAnnotationRules.PreferredFrontDimensionCount
                ? geometryViews : new[] { side.Value, front, top.Value };
        RestoreContourSpans(geometryViews.Concat(auxiliary).Concat(added).Distinct().ToArray(),findings);
        if(main is Anchor candidate)
        {
            try { PrepareSleeve(geometryViews,end.Value,candidate,findings); }
            catch(System.Runtime.InteropServices.COMException ex)
            {
                RecordNativeAnnotation("轴套过轴纵剖",end.Value.View,ex);
                findings.Add("D240 纵剖方向或实体引用未核实，请检查轴套内外轮廓。");
            }
        }
        if(sleeveMain!=null) chamferViews=new[]{sleeveMain}.Concat(chamferViews).ToArray();
        chamferViews=chamferViews.Concat(auxiliary.Where(g=>DrawingDerivedViews.SameSource(g.View,front.View))).Distinct().ToArray();
        ApplyChamfers(geometryViews, chamferViews, findings);
        stop.ThrowIfCancellationRequested();
        ReportStage?.Invoke("正在核对尺寸、基准和孔位");
        foreach (var geometry in geometryViews) RepairFeatureDimensions(geometry, findings);
        try { PreferMainBaseThickness(geometryViews,front,findings); }
        catch(System.Runtime.InteropServices.COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
        {
            RecordNativeAnnotation("主视底座厚度",front.View,ex);
            findings.Add(front.View.GetName2()+" · 底面与台肩面的厚度关联待核实。");
        }
        ReviewFilletQuantity(geometryViews,findings);
        ReviewLinearViews(geometryViews,front.View,findings);
        PluginDiagnosticLog.Record("工程图标注阶段", "开始核对基准、中心线和同径孔。");
        ReviewMainDiameters(geometryViews,front.View,findings);
        foreach(var g in geometryViews.Concat(auxiliary)) EnsureShoulderMarks(g);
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

        try
        {
            if(PinPlan?.PinProfile==true && Math.Abs(PinPlan.Right)==PinPlan.Shaft)
                PinDimensions(front,side.Value,top.Value,findings);
            else PinDimensions(front,top.Value,side.Value,findings);
        }
        catch(System.Runtime.InteropServices.COMException ex) { RecordNativeAnnotation("对尖及外径",front.View,ex); findings.Add("请核对对尖和主体外径的尺寸引用。"); }
        PreferWallThickness(geometryViews.Concat(auxiliary).ToArray(),findings,inspect:false);
        SupplementMember(geometryViews.ToArray(),front,findings);
        AddToothDiameter(geometryViews,findings);
        // 辅助孔口先用于识别真实加工面，待主投影确定定位基准后再标注。
        var ordered=geometryViews.Concat(auxiliary).OrderBy(g=>DatumViewOrder(g.View,views)).ToArray();
        FinishHoleViews(ordered, end?.Value, end?.Value ?? front, findings);
        ReviewDuplicateHoleDiameters(ordered,findings);
        if(axialViews.Count>0 || geometryViews.Any(v=>v.Circles.Count>0))
        {
            try
            {
                var axisForReview=main?.Axis ?? geometryViews.Select(g=>axialViews.TryGetValue(g.View.GetName2(),out var p)?p:null)
                    .FirstOrDefault(p=>p!=null);
                axisForReview ??= FacetedAxis(geometryViews) ?? FullConeAxis(geometryViews);
                if(axisForReview!=null) ReviewShaftEnvelope(geometryViews.Concat(auxiliary).Concat(added).Distinct().ToArray(),axisForReview,findings);
            }
            catch(System.Runtime.InteropServices.COMException ex)
            {
                RecordNativeAnnotation("轴件总长及最大外径",front.View,ex);
                findings.Add("D179～D182 请核对轴件总长、最大外径与重复尺寸。");
            }
        }
        ReviewChamferLegs(geometryViews,findings);
        try { ReviewCreatedRims(geometryViews,findings); }
        catch(System.Runtime.InteropServices.COMException ex)
        {
            RecordNativeAnnotation("外径重复核对",front.View,ex);
            findings.Add("D189 请核对同一实体圆边的重复直径。");
        }
        BodyDimensions(solids,geometryViews,null,"",findings);
        try
        {
            ReviewFlatSteps(front,top.Value,findings);
            ReviewLocalChamferSpans(geometryViews.Concat(auxiliary).Distinct().ToArray(),front.View,findings);
            if(shaft!=null) ReviewAxialEndDatum(front,shaft,findings);
            ReviewProjectedSegments(geometryViews,front.View,findings);
        }
        catch(System.Runtime.InteropServices.COMException ex)
        {
            RecordNativeAnnotation("台肩定位",top.Value.View,ex);
            findings.Add("D175 台肩定位未能完整核实，请复核端面至台肩的长度。");
        }
        ReviewPinLocation(front,geometryViews,findings);
    }

    private void FinishHoleViews(ViewGeometry[] holeViews, ViewGeometry end, ViewGeometry diameterView, List<string> findings)
    {
        var tapDepths=new List<Func<IView,bool>>();
        stop.ThrowIfCancellationRequested();
        machiningViews=holeViews;
        // 先验证带实体引用的沉头槽规格，再逐槽补定位。未成功时仍保留线性尺寸兜底。
        try { AddThroughSlotCounterbores(holeViews); }
        catch(System.Runtime.InteropServices.COMException error)
        {
            PluginDiagnosticLog.Record("工程图沉头槽关联",error.ToString());
            findings.Add("沉头槽原生孔标注未能核实，请核对实际加工尺寸。");
        }
        CollectSlots(holeViews);
        foreach (var geometry in holeViews.OrderByDescending(g=>g.MeasuredSlots?.Length??0))
        {
            stop.ThrowIfCancellationRequested();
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
            AddSlotPitch(geometry, findings);
            AddSlotCenters(geometry, findings);
            AddThreadedHoleQuantities(geometry, findings,tapDepths);
            ReviewNotches(geometry,findings);
        }

        ReviewComplexProfiles(holeViews,findings);
        if(addedProfileRadius)
        {
            ReviewFilletQuantity(holeViews,findings);
            addedProfileRadius=false;
        }
        AddCounterbores(holeViews, findings);
        // 先完成节圆、螺纹、沉孔及普通孔的分组，最后只为没有有效标记的孔心补标。
        foreach(var g in holeViews) ReviewCenterMarks(g,findings);
        AddKeyProfile(holeViews,findings);
        RemoveTransferredCopies(holeViews);
        ReviewDiameterViews(holeViews,findings);
        ReviewShortCuts(holeViews,findings);
        RestoreAxialWitnesses(holeViews,findings,tapDepths);
        foreach(var resolve in tapDepths) resolve(null);
        ReviewSlotDepths(holeViews,findings);
        CompleteFitDepths(holeViews,findings);
        ReviewDirectedHoles(holeViews,directedHoles,findings);
        ReviewCrossCuts(holeViews,findings);
        if(directedHoles.Any(p=>p.Curved && p.Intersection))
            ReviewCrossCuts(holeViews,findings,ports:directedHoles);
        ReviewPockets(holeViews,findings);
        ReviewFacetedProfiles(holeViews,findings);
        foreach(var g in holeViews.Where(v=>v.LinkedLocations))
        {
            FlushLocationPlan(g,findings);
            ConsolidateHoleLocations(g);
        }
    }

    private void AddOverallDimensions(ViewGeometry front, ViewGeometry side, ViewGeometry top, List<string> findings)
    {
        if (!AddPreferredOverall(front, top, horizontal: true))
            findings.Add("未能核实外形宽度的标注位置，请人工补标。");
        if (!AddPreferredOverall(front, side, horizontal: false))
            findings.Add("未能核实外形高度的标注位置，请人工补标。");
        // F04 两个简单矩形等效时从俯视开始。已有侧视设计标注仍优先沿用。
        bool Plain(ViewGeometry g)=>g.Lines.Count==4 && !g.HasUnverifiedCurves && g.Circles.Count==0 &&
            g.Arcs.Count==0 && g.CurvedEdges.Count==0 && g.EndArcs.Count==0;
        var preferTop=Plain(side) && Plain(top) && side.Imported.Length==0;
        if (!HasProjectedThickness(side,top) && !AddOverall(preferTop?top:side, horizontal: !preferTop) &&
            !AddOverall(preferTop?side:top, horizontal: preferTop))
            findings.Add("未能核实侧向尺寸的标注位置，请人工补标。");
    }

    internal static IEnumerable<IDisplayDimension> Dimensions(IView view)
    {
        // SW 2022 的批量返回可能漏掉坐标组的零点。沿原生链完整读取，自检在图页内复用结果。
        for (IDisplayDimension dimension = view.GetFirstDisplayDimension5(); dimension != null; dimension = dimension.GetNext5())
        {
            DraftDimensionAccess.Current?.Register(dimension,view);
            yield return dimension;
        }
    }

    // D190 有倒角、削边的回转头可能在端面仅剩数段弧。只从正投影真实端平面取边，
    // 双重核对实体极点和纸面位置，不用倒角根部或离端点最近的中间边补总长。
    private static IEnumerable<Anchor> EndPlaneAnchors(ViewGeometry g,double[] matrix,int axis,double station)
    {
        if(g.View.ReferencedDocument is not IPartDoc part ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] bodies ||
            bodies.Length!=1 || bodies[0] is not IBody2 body || body.GetFaceCount()>EntityLimit ||
            body.GetFaces() is not object[] faces) yield break;
        var tol=DrawingAnnotationRules.StationTolerance*g.Scale;
        var box=g.Bounds.Inset(g.Border);
        foreach(var face in faces.OfType<IFace2>())
        {
            if(face.Normal is not double[] normal || normal.Length<3 ||
                Math.Abs(normal[0]*matrix[axis]+normal[1]*matrix[axis+3]+normal[2]*matrix[axis+6])<.9999999 ||
                face.GetSurface() is not ISurface surface || !surface.IsPlane() ||
                surface.PlaneParams is not double[] plane || plane.Length<6 ||
                DrawingAnnotationRules.ProjectPoint(new[]{plane[3],plane[4],plane[5]},matrix) is not double[] origin ||
                Math.Abs(origin[axis]-station)>tol || face.GetLoops() is not object[] loops) continue;
            foreach(var loop in loops.OfType<ILoop2>().Where(l=>l.IsOuter()))
            foreach(var e in (loop.GetEdges() as object[] ?? Array.Empty<object>()).OfType<IEdge>())
            {
                if(e.GetCurve() is not ICurve curve) continue;
                if(curve.IsCircle() && curve.CircleParams is double[] c && c.Length>=7 &&
                    DrawingAnnotationRules.ProjectPoint(c,matrix) is double[] center &&
                    Math.Abs(center[axis]-station)<=tol)
                    yield return new Anchor(e,center[0],center[1],c[6]*2,c);
                if(e.GetStartVertex() is not IVertex v || v.GetPoint() is not double[] p ||
                    DrawingAnnotationRules.ProjectPoint(p,matrix) is not double[] pt ||
                    Math.Abs(pt[axis]-station)>tol ||
                    pt[1-axis]<(axis==0?box.Bottom:box.Left)-tol || pt[1-axis]>(axis==0?box.Top:box.Right)+tol) continue;
                yield return new Anchor(v,pt[0],pt[1]);
            }
        }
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
            if(geometry.Rims.Count+geometry.EndArcs.Count>0 &&
                SolidExtent(geometry.View,matrix,axis,out var left,out var right) &&
                DrawingAnnotationRules.MeasuredExtremes(left,right,low,high,geometry.Scale))
            {
                var missing=new[]{left,right}.Where(x=>!candidates.Any(p=>Math.Abs(Coordinate(p,horizontal)-x)<=
                    DrawingAnnotationRules.StationTolerance*geometry.Scale)).ToArray();
                if(missing.Length==1 && rims.Any() && CrownedOverall(geometry,matrix,axis,left,right,missing[0],candidates))
                    return true;
                var extra=missing.Where(x=>geometry.ProbedEnds.Add((axis,x)))
                    .SelectMany(x=>EndPlaneAnchors(geometry,matrix,axis,x).Take(8)).ToArray();
                if(missing.Length>0) PluginDiagnosticLog.Record("D190 端面",geometry.View.GetName2()+" · "+left+"/"+right+" · 补查 "+extra.Length);
                candidates=candidates.Concat(extra).OrderBy(p=>Coordinate(p,horizontal)).ToArray();
            }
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
        if (MatchingLinearDimensions(geometry,horizontal,min,max).Any() ||
            movedShoulders.Any(m=>m.Horizontal==horizontal && DrawingAnnotationRules.SameLinearExtent(m.Low,m.High,min,max,
                DrawingAnnotationRules.StationTolerance*geometry.Scale) && Dimensions(geometry.View).Any(d=>d.GetNameForSelection()==m.Target))) return true;
        // 同一极值只取不同类别的少量关联对象，避免曲面端点单次选择失败后丢失总高。
        Anchor[] At(double extreme) => candidates.Where(p =>
                Math.Abs(Coordinate(p,horizontal)-extreme) <= DrawingAnnotationRules.StationTolerance*geometry.Scale)
            .GroupBy(p => p.Entity is IVertex ? 0 : p.Axis == null ? 1 : 2).Select(g => g.First()).ToArray();
        var starts = At(min);
        var ends = At(max);
        foreach (var first in starts)
        foreach (var last in ends)
            if (AddLinear(geometry, first.Entity, last.Entity, (max-min)/geometry.Scale, horizontal, Offset, fromDatum: true,
                verify:d=>!DrawingAnnotationRules.DiameterPrefix(d.GetText(TextPrefix)) && !d.GetOverride(),
                    accepted:d=>
                    {
                        if(d.GetAnnotation() is IAnnotation note && note.GetPosition() is double[] {Length:>=2} p)
                            overallSides[(geometry.View,horizontal)]=horizontal?p[1]>body.Y:p[0]>body.X;
                    }))
                return true;
        PluginDiagnosticLog.Record("工程图外形",geometry.View.GetName2()+" · 方向 "+axis+
            " · 原生关联未通过 "+min+"/"+max+" · 两端候选 "+starts.Length+"/"+ends.Length);
        return false;
    }

    // 轴向总长使用当前实体的极值和真实端面。视图边框与倒角肩站均不能充当整轴的终点。
    private bool BoundShaftTotal(LinearSpan span,bool horizontal,double[] matrix,double low,double high)
    {
        if(span.Horizontal!=horizontal || !span.Dimension.ShowDimensionValue ||
            (audit?.Overridden(span.Dimension)??span.Dimension.GetOverride()) ||
            span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            !DrawingAnnotationRules.MeasuredExtremes(span.Start,span.End,low,high,span.CapturedScale) ||
            (audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[]) is not {Length:2} refs)
            return false;
        var axis=horizontal?0:1;
        var tolerance=DrawingAnnotationRules.StationTolerance*span.CapturedScale;
        var first=ChamferReferenceStation(refs[0],matrix,axis,tolerance);
        var last=ChamferReferenceStation(refs[1],matrix,axis,tolerance);
        return first.HasValue && last.HasValue && DrawingAnnotationRules.MeasuredExtremes(
            Math.Min(first.Value,last.Value),Math.Max(first.Value,last.Value),low,high,span.CapturedScale);
    }

    private bool EnsureShaftTotal(ViewGeometry g,bool horizontal)
    {
        var i=horizontal?0:1;
        if(g.View.ModelToViewTransform?.ArrayData is not double[] matrix ||
            !SolidExtent(g.View,matrix,i,out var low,out var high)) return false;
        var tolerance=DrawingAnnotationRules.StationTolerance*g.Scale;
        bool Bound(IDisplayDimension d)=>ReadLinearSpans(g.View,new[]{d})
            .Any(s=>BoundShaftTotal(s,horizontal,matrix,low,high));
        void Retain(IDisplayDimension d)
        {
            var name=g.View.GetName2();
            var id=d.GetNameForSelection();
            if(!retainedSpans.Any(s=>s.View==name && s.Dimension==id))
                retainedSpans.Add((name,id,(high-low)/g.Scale));
        }
        var existing=ReadLinearSpans(g.View).Where(s=>BoundShaftTotal(s,horizontal,matrix,low,high))
            .OrderBy(s=>CanReplacePlainDimension(s.Dimension)).ToArray();
        if(existing.Length!=0)
        {
            Retain(existing[0].Dimension);
            foreach(var s in existing.Skip(1).Where(s=>CanReplacePlainDimension(s.Dimension)))
                HideRedundantDimension(s.Dimension);
            return true;
        }
        var ends=new Dictionary<double,Anchor[]>();
        foreach(var at in new[]{low,high})
        {
            var candidates=EndPlaneAnchors(g,matrix,i,at)
                .Concat(g.Lines.Where(l=>l.Entity is IEdge && l.Aligned(!horizontal) &&
                    Math.Abs(l.Start[i]-at)<=tolerance).Select(l=>new Anchor(l.Entity,l.Start[0],l.Start[1])))
                .Concat(g.Rims.Concat(g.EndArcs).Concat(g.Vertices).Concat(g.OutlineVertices).Where(p=>
                    Math.Abs(Coordinate(p,horizontal)-at)<=tolerance &&
                    ChamferReferenceStation(p.Entity,matrix,i,tolerance) is double station && Math.Abs(station-at)<=tolerance))
                .Distinct().GroupBy(p=>p.Entity is IVertex?0:p.Axis==null?1:2)
                .OrderBy(p=>p.Key).SelectMany(group=>group.Take(2)).ToArray();
            if(candidates.Length==0) return false;
            ends.Add(at,candidates);
        }
        foreach(var first in ends[low])
        foreach(var last in ends[high])
            if(AddLinear(g,first.Entity,last.Entity,(high-low)/g.Scale,horizontal,Offset,
                fromDatum:true,midpoint:(low+high)/2,verify:Bound,accepted:Retain))
            {
                PluginDiagnosticLog.Record("D179 轴向总长",g.View.GetName2()+" · "+Millimetres((high-low)/g.Scale));
                return true;
            }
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
        Func<IDisplayDimension,bool> verify = null,Action<IDisplayDimension> accepted = null,
        Action<IDisplayDimension> prepare = null)
    {
        var type = horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
        if(verify==null && accepted==null && prepare==null && CoveredShoulderDistance(geometry,first,second,expected,horizontal))
            return true;
        if (verify==null && (fromDatum || SeparateBodies(geometry.View) ? geometry.HasDatumDimension(expected, type, first, second) : geometry.HasDimension(expected, type))) return true;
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
            prepare: prepare ?? (fromDatum ? UseArcCenters : null), verify:verify, accepted:accepted);
    }

    private void SupplementCircles(ViewGeometry geometry, Anchor? axis, List<string> findings)
    {
        var interior = InteriorCircles(geometry, axis);
        if (interior.Length == 0) return;
        var hasDatum=LocateAndAnnotateHoles(geometry,interior,axis,findings);
        var byBody=SeparateBodies(geometry.View);
        var groups = interior.Where(circle => !FaceTableCovers(geometry,circle) && Profile(geometry,circle) == null &&
                !CounterboreCircle(geometry,circle) && CanAddBareDiameter(circle))
            .GroupBy(circle => (Math.Round(circle.Diameter / EntityTolerance),Owner:byBody?(object)SolidOwner(circle.Entity)??circle.Entity:null)).ToArray();
        var index = 0;
        foreach (var group in groups.OrderByDescending(group => group.Count()))
        {
            var circle = group.OrderByDescending(item => item.X).First();
            var type = swDimensionType_e.swDiameterDimension;
            if (geometry.OriginalDimensions.Any(d=>d.Type2==(int)type && RefersToHole(d,group.ToArray()))) continue;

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
        interior = interior.Where(h => !SkipAutomaticHoleLocation(geometry,h) && !geometry.Indexed.Any(r=>SameCenter(h,r)) && !PinCenterHole(geometry,h)).ToArray();
        if (interior.Length == 0) return;

        var datum = axis ?? CornerDatum(geometry);
        // 圆周定位已覆盖的孔不参与密集站位预测。
        if (Auxiliary(geometry.View)) PluginDiagnosticLog.Record("工程图定位",geometry.View.GetName2()+
            " · 孔数 "+interior.Length+" · 同轴 "+geometry.OpeningAxis.HasValue+" · 角点 "+CornerDatum(geometry).HasValue);
        bool Locate(bool horizontal)
        {
            LocateSymmetricPairs(geometry,interior,horizontal,findings);
            if (interior.All(c=>AxisLocated(geometry,c,horizontal))) return true;
            if (Auxiliary(geometry.View))
                PluginDiagnosticLog.Record("工程图孔站位",geometry.View.GetName2()+" · "+horizontal+" · 轴 "+geometry.AxisStation[horizontal ? 0 : 1]+
                    " · 基准 "+CommonStation(geometry.View,horizontal)+" · 孔 "+string.Join("/",interior.Select(h=>Coordinate(h,horizontal))));
            var ordinary=!geometry.LinkedLocations && !faceTables.ContainsKey(geometry.View) &&
                !manualTableLocations.ContainsKey(geometry.View);
            var reference = LocationOrigin(geometry,horizontal,datum,ordinary);
            if (!reference.HasValue) return false;
            var pending=PendingStations(geometry,interior,horizontal,reference.Value);
            if(QueueLocations(geometry,pending,reference.Value,horizontal,findings)) return true;
            if(pending.Length==0) return true;
            var done = AddHoleChain(geometry,pending,reference.Value,horizontal,out var complete,findings) ?
                complete : AddLocations(geometry,pending,reference.Value,horizontal,findings:findings,verifyHole:ordinary);
            // 阵列、独立孔和沉孔各登记自身已核实的站位。整组返回成功不能给其他孔登记。
            if (done && interior.Any(c=>!Close(Coordinate(c,horizontal),Coordinate(reference.Value,horizontal))))
                RememberStation(geometry.View,horizontal,Coordinate(reference.Value,horizontal));
            return done;
        }
        // 预先核对两个方向，先处理 X 或先处理 Y 均应得到相同的联动条件。
        geometry.LinkedLocations |= DenseLocationSide(geometry,interior,datum);
        if(TryInclinedRow(geometry,interior,datum,findings)) return;
        var xDone = Locate(true);
        var yDone = Locate(false);
        if (xDone && yDone) return;
        PluginDiagnosticLog.Record("工程图定位",geometry.View.GetName2()+" · 水平 "+xDone+" · 竖直 "+yDone);
        findings.Add("有圆形特征的定位尺寸需从同一设计基准人工核对。");
    }

    private bool CanPlace(double x, double y) => page.Contains(x, y) && (!title.Valid || !title.Contains(x, y));

    private readonly Dictionary<(IView,IDisplayDimension,DrawingBounds),int> visualAttempts=new();
    internal IReadOnlyList<DrawingDimensionLabel> Arrange(IView[] views)
    {
        var ranges=new Dictionary<IDisplayDimension,LinearSpan>();
        foreach (var view in views)
        {
            // 补投影的避让可能已移动子视图，不能用移动前的轮廓挡住本可居中的读数。
            var current=DrawingBounds.Projection(view,viewBorder,out var solid).Inset(viewBorder);
            if(current.Valid) projectionBodies[view]=solid.Valid?solid:current;
            ArrangeLinearDimensions(view,ranges);
        }
        if(overallReview!=null && layoutFront!=null && layoutSide!=null && layoutTop!=null)
        {
            try { ReviewOverallPairs(layoutFront,layoutSide.View,layoutTop.View,overallReview,views); }
            catch(System.Runtime.InteropServices.COMException ex) { RecordNativeAnnotation("跨视图尺寸核对",layoutFront.View,ex); }
            overallReview=null;
        }
        return DrawingDimensionLabel.Arrange(views,page,title,viewBorder,verifiedHoleNotes,ranges,projectionBodies,pitch,faceDiameters.Count==0 && pitchRays.Count==0 ? null : VerifyFaceLeaders,toleranceLabels,visualAttempts,TableClearance);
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
        var vertex = geometry.Vertices.FirstOrDefault(item => item.Entity is IVertex && AtCorner(item.X,item.Y));
        return vertex.Entity == null ? (Anchor?)null : vertex;
    }

    private static Anchor? EdgeDatum(ViewGeometry geometry, bool horizontal,double? station=null,bool? highSide=null,
        bool asEdge=false)
    {
        var index = horizontal ? 0 : 1;
        var box = geometry.Bounds.Inset(geometry.Border);
        var limit = station ?? (horizontal ? box.Left : box.Bottom);
        foreach (var edge in geometry.Lines.Where(line => DrawingAnnotationRules.DatumEdge(line.Start[index],
            line.End[index],limit,line.Length,geometry.Scale))
            .OrderBy(line=>highSide.HasValue?DrawingAnnotationRules.ChainEdgeRank(line.Start[1-index],line.End[1-index],highSide.Value):0)
            .ThenByDescending(line => line.Length))
        {
            if (edge.Entity is not IEdge entity) continue;
            if (asEdge) return new Anchor(entity,(edge.Start[0]+edge.End[0])/2,(edge.Start[1]+edge.End[1])/2);
            var start = (edge.Start[1-index] < edge.End[1-index]) != (highSide==true);
            var point = start ? edge.Start : edge.End;
            if ((start ? entity.GetStartVertex() : entity.GetEndVertex()) is IVertex vertex)
                return new Anchor(vertex,point[0],point[1]);
        }
        return null;
    }

    private DrawingDimensionLabel[] LocationObstacles(ViewGeometry geometry) =>
        (audit==null ? Dimensions(geometry.View) : audit.Dimensions(geometry.View)).Where(d=>!IsOrdinate(d))
            .Select(d=>DrawingDimensionLabel.Read(geometry.View,d,d.GetAnnotation() as IAnnotation))
            .Where(label=>label!=null).ToArray();

    private int[] PlanStationSides(ViewGeometry geometry, Anchor[] circles, Anchor[] stations, bool horizontal,
        DrawingDimensionLabel[] obstacles=null)
    {
        obstacles??=LocationObstacles(geometry);
        var costsLow=new double[stations.Length];
        var costsHigh=new double[stations.Length];
        var low=new Anchor[stations.Length];
        var high=new Anchor[stations.Length];
        var points=new (double Along,double Across)[stations.Length];
        double RouteCost(Anchor point,int side)
        {
            var x=horizontal?point.X:side>0?geometry.Bounds.Right+3*Offset:geometry.Bounds.Left-3*Offset;
            var y=horizontal?(side>0?geometry.Bounds.Top+3*Offset:geometry.Bounds.Bottom-3*Offset):point.Y;
            var box=new DrawingBounds(x-Offset/3,y-Offset/3,x+Offset/3,y+Offset/3);
            var crossings=obstacles.Sum(o=>o.CalloutPenalty(point.X,point.Y,x,y));
            if(double.IsInfinity(crossings)) return double.PositiveInfinity;
            var interference=obstacles.Sum(o=>o.RouteInterference(point.X,point.Y,x,y,box))+Math.Abs(x-point.X)+Math.Abs(y-point.Y);
            return crossings+interference/(1+interference);
        }
        for(int i=0;i<stations.Length;i++)
        {
            stop.ThrowIfCancellationRequested();
            var at=Coordinate(stations[i],horizontal);
            var members=circles.Where(p=>DrawingAnnotationRules.DatumStation(Coordinate(p,horizontal),at,geometry.Scale))
                .OrderBy(p=>Coordinate(p,!horizontal)).ToArray();
            low[i]=members.First();
            high[i]=members.Last();
            points[i]=(at,(Coordinate(low[i],!horizontal)+Coordinate(high[i],!horizontal))/2);
            costsLow[i]=RouteCost(low[i],-1);
            costsHigh[i]=RouteCost(high[i],1);
        }
        var middle=horizontal?geometry.Bounds.Y:geometry.Bounds.X;
        var span=horizontal?geometry.Bounds.Width:geometry.Bounds.Height;
        var sides=DrawingAnnotationRules.BalanceChainSides(points,middle,span,costsLow,costsHigh);
        sides=DrawingAnnotationRules.PreferNearSides(points,middle,geometry.Scale,sides);
        for(int i=0;i<stations.Length;i++) stations[i]=sides[i]>0?high[i]:low[i];
        return sides;
    }

    private bool AddLocations(ViewGeometry geometry, Anchor[] circles, Anchor datum, bool horizontal,
        List<string> findings=null,bool verifyHole=false,bool linearRepair=false)
    {
        var linked=geometry.LinkedLocations && !linearRepair;
        // 孔、槽和轮廓共用这一入口。仅按已核实的真实孔口排除，不能按相同的 X 或 Y 值排除。
        if (faceTables.ContainsKey(geometry.View) || manualTableLocations.ContainsKey(geometry.View))
        {
            circles=circles.Where(c=>!SkipAutomaticHoleLocation(geometry,c)).ToArray();
            if (circles.Length==0) return true;
        }
        // H49/H50 未形成节圆与方向的整组关联时，正、负坐标是两个独立站位。
        var explicitStations=geometry.ShoulderRims.Any(s=>circles.Any(c=>SameCenter(c,s.Pilot)) &&
            !geometry.Indexed.Any(h=>SameCenter(h,s.Pilot)));
        var stationTolerance=DrawingAnnotationRules.StationTolerance*geometry.Scale;
        var centered = !linked && !linearRepair && !explicitStations && datum.Axis != null && circles.All(circle => circles.Any(other =>
            EquivalentValue(circle.Diameter, other.Diameter) &&
            Math.Abs(Coordinate(other,horizontal)+Coordinate(circle,horizontal)-2*Coordinate(datum,horizontal))<=stationTolerance &&
            Math.Abs(Coordinate(other,!horizontal)-Coordinate(circle,!horizontal))<=stationTolerance));
        var targets=circles.Select(circle=>(Circle:circle,Delta:Coordinate(circle,horizontal)-Coordinate(datum,horizontal)))
            .Where(item=>centered ? item.Delta>stationTolerance : Math.Abs(item.Delta)>stationTolerance).ToArray();
        var offsets=DrawingAnnotationRules.StationRuns(targets.Select(p=>p.Delta).ToArray(),geometry.Scale)
            .SelectMany(row=>row.GroupBy(i=>linked || !verifyHole?null:StationOwner(geometry,targets[i].Circle)))
            .Select(row=>targets[row.OrderBy(i=>horizontal?-targets[i].Circle.Y:targets[i].Circle.X).First()])
            .OrderBy(item=>Math.Abs(item.Delta)).ToArray();
        if(linked && offsets.Length>0)
        {
            var viewName=geometry.View.GetName2();
            var direction=(int)(horizontal?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
            if(!attemptedDenseLocationAxes.Add((geometry.View,horizontal))) return false;
            plannedChainAxes.Add((viewName,horizontal));
            // CL13 无孔表时全部站位参与分排，不能只取可读子集后再把余项逐个改成普通线性。
            var stations=offsets.Select(item=>item.Circle).ToArray();
            int[] planned=null;
            if(stations.Length>=2*DrawingAnnotationRules.ChainPair)
                planned=PlanStationSides(geometry,circles,stations,horizontal);
            if(AddOrdinateAxis(geometry,datum,stations,horizontal,plannedSides:planned,stationOptions:circles)) return true;
            var done=verifiedOrdinateAxes.Where(axis=>axis.View==viewName && axis.Direction==direction &&
                DrawingAnnotationRules.DatumStation(axis.Origin,Coordinate(datum,horizontal),geometry.Scale))
                .SelectMany(axis=>axis.Stations).ToArray();
            var missing=DrawingAnnotationRules.PendingLocations(stations.Select(o=>Coordinate(o,horizontal)).ToArray(),
                done,geometry.Scale);
            if(missing.Length==0) return true;
            PluginDiagnosticLog.Record("工程图主图缺站",viewName+" · "+(horizontal?"X":"Y")+" · "+
                string.Join("/",missing.Select(i=>Millimetres(offsets[i].Delta/geometry.Scale))));
            return false;
        }
        var verified=true;
        var crowdedAxis=offsets.Length>=DrawingAnnotationRules.MinimumChainHoleCount;
        var row = 1;
        var opposite = 1;
        double Rail(int level)=>DrawingAnnotationRules.LocationOffset(level,Offset,geometry.Border);
        DrawingBounds[] Neighbours() => geometry.Neighbours ??= SheetModelViews((IDrawingDoc)document)
            .Where(v=>!ReferenceEquals(v,geometry.View)).Select(DrawingBounds.Read).Where(b=>b.Valid).ToArray();
        var repairObstacles=linearRepair ? LocationObstacles(geometry) : null;
        var occupiedRows=linearRepair?new HashSet<int>():null;
        var tables=TableClearance;
        bool Free(double mid,double offset,bool allowLocalConflict=false)
        {
            var neighbours=Neighbours();
            var box=geometry.Bounds;
            var x=horizontal ? mid : offset>0 ? box.Left-offset : box.Right-offset;
            var y=horizontal ? (offset>0 ? box.Top+offset : box.Bottom+offset) : mid;
            var dx=horizontal ? Offset : DrawingAnnotationRules.VisualRowStep/2;
            var dy=horizontal ? DrawingAnnotationRules.VisualRowStep/2 : Offset;
            var area=new DrawingBounds(x-dx,y-dy,x+dx,y+dy);
            return page.Contains(area,0) && (!title.Valid || !area.Intersects(title,0)) &&
                !tables.Any(b=>area.Intersects(b,0)) &&
                (allowLocalConflict || repairObstacles==null || !repairObstacles.Any(label=>area.Intersects(label.Envelope,0))) &&
                !neighbours.Any(b=>area.Intersects(b.Inset(viewBorder),0));
        }
        var closeSides=DrawingAnnotationRules.NearStationSides(offsets.Select(o=>
            (o.Delta,Coordinate(o.Circle,!horizontal))).ToArray(),horizontal?geometry.Bounds.Y:geometry.Bounds.X,geometry.Scale);
        var priority=DrawingAnnotationRules.SpreadLocations(offsets.Select(o=>o.Delta).ToArray());
        var max=DrawingAnnotationRules.MaximumLocationRows;
        foreach(var stationIndex in priority.Concat(Enumerable.Range(0,offsets.Length).Except(priority)))
        {
            var item=offsets[stationIndex];
            var span = Math.Abs(item.Delta) / geometry.Scale;
            var current = Coordinate(item.Circle,horizontal);
            if (MatchingLinearDimensions(geometry,horizontal,Math.Min(current,current-item.Delta),Math.Max(current,current-item.Delta))
                .Any(d => !d.GetOverride() && Math.Abs(ReadValue(d)-span)<=DrawingAnnotationRules.StationTolerance &&
                    HasHoleReference(d,item.Circle,geometry) && (!verifyHole || KeepsDatumReference(d,datum.Entity)))) continue;
            var mid = current-item.Delta/2;
            // 当前层被其它标注占用时继续寻找可放的层，不能让一次遮挡阻断整轴后续站位。
            int Available(int start,int sign,bool allowLocalConflict=false)
            {
                for(var level=linearRepair?1:start;level<=max;level++)
                    if(occupiedRows?.Contains(sign*level)!=true && Free(mid,sign*Rail(level),allowLocalConflict)) return level;
                return max+1;
            }
            var top=Available(row,1);
            var bottom=Available(opposite,-1);
            if(linearRepair && top>max && bottom>max)
            {
                // 净空只影响首选层。仍须完全落在图框内，避开标题栏、孔表及其它视图。
                top=Available(row,1,true);
                bottom=Available(opposite,-1,true);
                if(top<=max || bottom<=max)
                    PluginDiagnosticLog.Record("线性补标待排版",geometry.View.GetName2()+" · "+(horizontal?"X":"Y")+
                        " · "+Millimetres(span)+" · 邻近标注较密，交由排版继续避让。");
            }
            var primary=top<=max;
            var near=horizontal ? item.Circle.Y<geometry.Bounds.Y : item.Circle.X>geometry.Bounds.X;
            var flip=(!primary || near || crowdedAxis && row>opposite+1) &&
                bottom<=max;
            if(closeSides[stationIndex]!=0)
            {
                // X 在上或下，Y 在左或右。换侧只改变放置位置，基准及原生测量对象不变。
                var preferOpposite=horizontal ? closeSides[stationIndex]<0 : closeSides[stationIndex]>0;
                if(preferOpposite && bottom<=max) flip=true;
                else if(!preferOpposite && primary) flip=false;
            }
            var station = item.Circle;
            if (flip)
                station = circles.Where(s=>(!verifyHole || Equals(StationOwner(geometry,s),StationOwner(geometry,item.Circle))) &&
                    DrawingAnnotationRules.DatumStation(Coordinate(s,horizontal),current,geometry.Scale)).OrderBy(s=>horizontal ? s.Y : -s.X).First();
            var offset=flip?-Rail(bottom):Rail(top);
            bool Measure(object basis)=>AddLinear(geometry,basis,station.Entity,span,horizontal,offset,
                fromDatum:true,midpoint:crowdedAxis || explicitStations || linearRepair ? mid : (double?)null,
                accepted:linearRepair ? d=>RecordLinearSupplement(geometry,horizontal,d,span,datum,station) : null,
                verify:verifyHole || explicitStations || closeSides[stationIndex]!=0 ?
                    d=>HasHoleReference(d,station,geometry) &&
                        Math.Abs(ReadValue(d)-span)<=DrawingAnnotationRules.StationTolerance &&
                        (!verifyHole || KeepsDatumReference(d,basis)) : null);
            var placed=(primary || flip) && Measure(datum.Entity);
            // 沿同一实际基准边换选端点或边本身。相同纸面坐标不能代替实体相接。
            if(!placed && (primary || flip) && DesignOrigin(geometry)==null)
            {
                var at=Coordinate(datum,horizontal);
                int axis=horizontal?0:1;
                bool AtDatum(ProjectedEdge edge)=>DrawingAnnotationRules.DatumEdge(edge.Start[axis],
                    edge.End[axis],at,edge.Length,geometry.Scale);
                if(DrawingAnnotationRules.RetryHoleEdge(false,true,datum.Entity is IVertex))
                {
                    var edge=geometry.Lines.Where(AtDatum).OrderByDescending(e=>e.Length)
                        .Select(e=>e.Entity).OfType<IEdge>().FirstOrDefault(e=>
                            Equals(e.GetStartVertex(),datum.Entity) || Equals(e.GetEndVertex(),datum.Entity));
                    if(edge!=null) placed=Measure(edge);
                }
                else if(verifyHole && datum.Entity is IEdge edge && geometry.Lines.Any(e=>Equals(e.Entity,edge) && AtDatum(e)) &&
                    (edge.GetStartVertex()??edge.GetEndVertex()) is IVertex vertex)
                    placed=Measure(vertex);
            }
            if(placed) { occupiedRows?.Add(flip?-bottom:top); if(flip) opposite=bottom+1; else row=top+1; }
            if(!placed && !SkipAutomaticHoleLocation(geometry,station))
            {
                // D86 优先保留同一基准，试另一侧的独立定位，禁止拆链。
                var room=flip?primary:bottom<=max;
                if(room && !linked)
                {
                    offset=flip?Rail(top):-Rail(bottom);
                    placed=Measure(datum.Entity);
                    if(placed) { occupiedRows?.Add(flip?top:-bottom); if(flip) row=top+1; else opposite=bottom+1; }
                }
                if(!placed && !linked && !explicitStations)
                    placed=TryLocationDetail(geometry,datum,station,horizontal,findings);
            }
            if(placed) geometry.Located.Add((horizontal,StationKey(geometry,station,horizontal)));
            else
            {
                verified=false;
                PluginDiagnosticLog.Record("定位尺寸待补",geometry.View.GetName2()+" · "+(horizontal?"X":"Y")+
                    " · "+Millimetres(item.Delta/geometry.Scale)+" · "+(primary || flip?"引用或读数未核实":"排布空间不足"));
            }
        }
        return verified;
    }

    private Anchor[] PendingStations(ViewGeometry geometry,Anchor[] holes,bool horizontal,Anchor origin,
        IDisplayDimension[] current=null,LinearSpan[] known=null,bool linearRepair=false)
    {
        var design=current ?? geometry.OriginalDimensions;
        var zero=Coordinate(origin,horizontal);
        var spans=known ?? (design.Length==0 ? Array.Empty<LinearSpan>() :
                ReferenceEquals(design,geometry.OriginalDimensions)
                    ? (geometry.OriginalLocationSpans??=ReadLinearSpans(geometry.View,design))
                    : ReadLinearSpans(geometry.View,design));
        // CL13 已导入的普通孔位不得抢占站位。仅在原生坐标实际成功后撤掉对应普通读数。
        if(geometry.LinkedLocations && !linearRepair)
            spans=spans.Where(s=>!DatumHoleSpan(geometry,holes,s,horizontal,zero)).ToArray();
        var proven=new HashSet<(object Face,long At)>();
        ConfirmedStations(geometry,holes,horizontal,zero,design,spans,p=>proven.Add(StationKey(geometry,p,horizontal)));
        return holes.Where(h=>!AxisLocated(geometry,h,horizontal) &&
            !proven.Contains(StationKey(geometry,h,horizontal)) &&
            (geometry.LinkedLocations && !linearRepair || !spans.Any(s=>MachiningPair(geometry,s,h,origin,horizontal)==DatumPairResult.Verified))).ToArray();
    }

    // H02 同一方向的尺寸必须确实从选定基准到孔心。两孔间距、孔规格、覆盖值均不能充当定位。
    private double[] ConfirmedStations(ViewGeometry view,IEnumerable<Anchor> points,bool horizontal,double origin,
        IDisplayDimension[] dimensions,LinearSpan[] spans,Action<Anchor> accept=null)
    {
        var tolerance=DrawingAnnotationRules.StationTolerance*view.Scale;
        var type=horizontal?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension;
        bool Visible(IDisplayDimension d)=>audit!=null || d.GetAnnotation() is IAnnotation annotation &&
            !annotation.IsDangling() && annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
        var ordinates=dimensions.Where(d=>(audit!=null && audit.CheckedOrdinates.TryGetValue(d,out var evidence)
                ? evidence.Direction==(int)type : (audit?.Kind(d) ?? view.SheetKind(d))==type) &&
            !(audit?.Overridden(d) ?? d.GetOverride()) && Visible(d)).Select(d=>(Dim:d,Span:Math.Abs(audit?.Value(d) ?? ReadValue(d))*view.Scale)).ToArray();
        var linear=spans.Where(s=>s.Horizontal==horizontal && !(audit?.Overridden(s.Dimension) ?? s.Dimension.GetOverride()) &&
            !PitchSpan(s.Dimension))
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
        var scoped=points.ToArray();
        var ambiguous=new HashSet<long>(scoped.GroupBy(p=>StationKey(view,p,horizontal).At)
            .Where(row=>row.Select(p=>StationOwner(view,p)).Distinct().Skip(1).Any()).Select(row=>row.Key));
        var viewName=audit?.ViewName(view.View)??view.View.GetName2();
        // 组级附件可能指向任一成员。用本次实际选中的圆边、已核零点和当前孔壁还原加工面。
        // 旧图没有生成期证据时仍按当前的实体引用及尺寸界线核实。
        var named=new Dictionary<IDisplayDimension,object>();
        var controlled=new HashSet<IDisplayDimension>();
        if(audit!=null && audit.StationOpenings.Count!=0 || audit==null && stationOpenings.Count!=0)
        foreach(var o in ordinates)
        {
            double[] axis;
            double zero,target;
            if(audit!=null)
            {
                if(!audit.StationOpenings.TryGetValue(o.Dim,out axis)) continue;
                controlled.Add(o.Dim);
                if(!audit.CheckedOrdinates.TryGetValue(o.Dim,out var proof) || proof.Direction!=(int)type) continue;
                zero=proof.Origin;
                target=proof.Target;
            }
            else
            {
                var id=(viewName,OrdinateIdentity(o.Dim));
                if(!stationOpenings.TryGetValue(id,out axis)) continue;
                controlled.Add(o.Dim);
                if(!ordinateProjection.TryGetValue(id,out var projection) ||
                    Frame(view.View).Matrix is not double[] {Length:>=13} matrix) continue;
                zero=projection.Origin*view.Scale+matrix[horizontal?9:10];
                target=projection.Target*view.Scale+matrix[horizontal?9:10];
            }
            if(!(Math.Abs(zero-origin)<=tolerance && Math.Abs(Math.Abs(target-zero)-o.Span)<=tolerance)) continue;
            var rims=view.Circles.Where(r=>r.Entity is IEdge && DrawingAnnotationRules.SameOpening(r.Axis,axis) &&
                Math.Abs(Coordinate(r,horizontal)-target)<=tolerance).GroupBy(r=>r.Entity).Select(r=>r.First()).Take(2).ToArray();
            if(rims.Length==1 && view.OpeningFor(rims[0]) is {Face:not null,Wall:not null})
                named[o.Dim]=rims[0].Entity;
        }
        // 部分原生线性补标没有两条可解析的界线。仅使用本次刚复核过两端持久引用、轴向和跨度的标注。
        if(audit!=null && audit.SupplementOpenings.Count>0)
        foreach(var d in dimensions)
        {
            if(!audit.SupplementOpenings.TryGetValue(d,out var check) || check.Horizontal!=horizontal ||
                !audit.ArrowPairs.TryGetValue(d,out var tips)) continue;
            var i=horizontal?0:1;
            var rims=scoped.Where(p=>p.Entity is IEdge && DrawingAnnotationRules.SameOpening(check.Axis,p.Axis))
                .GroupBy(p=>p.Entity).Select(s=>s.First()).Take(2).ToArray();
            if(rims.Length!=1 || view.OpeningFor(rims[0]) is not {Face:not null,Wall:not null}) continue;
            var at=Coordinate(rims[0],horizontal);
            if(!DrawingAnnotationRules.SameLinearExtent(Math.Min(tips.First[i],tips.Last[i]),Math.Max(tips.First[i],tips.Last[i]),
                Math.Min(at,origin),Math.Max(at,origin),tolerance)) continue;
            result.Add(at);
            accept?.Invoke(rims[0]);
        }
        bool OnStation(IDisplayDimension dim,Anchor p,double at)
        {
            if(controlled.Contains(dim)) return named.TryGetValue(dim,out var rim) && Equals(rim,p.Entity);
            if(audit!=null && audit.CheckedOrdinates.TryGetValue(dim,out var proof))
            {
                if(proof.Direction!=(int)type || Math.Abs(proof.Origin-origin)>tolerance ||
                    Math.Abs(proof.Target-at)>tolerance) return false;
                if(!ambiguous.Contains(StationKey(view,p,horizontal).At) &&
                    DrawingAnnotationRules.StationMatches(at,origin,audit.Value(dim),view.Scale)) return true;
            }
            return HasHoleReference(dim,p,view);
        }
        foreach(var p in scoped)
        {
            var at=Coordinate(p,horizontal);
            var length=Math.Abs(at-origin);
            if(ordinates.Any(o=>Math.Abs(o.Span-length)<=tolerance && OnStation(o.Dim,p,at)) ||
                linear.Any(l=>Math.Abs(l.Span-length)<=tolerance &&
                    DrawingAnnotationRules.SameLinearExtent(l.Item.Start,l.Item.End,origin,at,tolerance) &&
                    HoleEnd(l.Item,p)))
            {
                result.Add(at);
                accept?.Invoke(p);
            }
        }
        return result.ToArray();
    }

    private bool HasDesignLocation(ViewGeometry geometry,Anchor[] holes,bool horizontal) =>
        geometry.OriginalDimensions.Any(dimension => FitsDimensionType(dimension, horizontal
            ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension) &&
            holes.Any(hole => HasHoleReference(dimension, hole, geometry)));

    private bool TryCreate(ViewGeometry geometry, object first, object second, double expected, swDimensionType_e type,
        Func<IDisplayDimension> add, Action<IDisplayDimension> accepted = null, Action<IDisplayDimension> prepare = null,
        Func<IDisplayDimension,bool> verify = null,bool allowRim=false)
    {
        using var trace = DrawingBatchObservation.During("选择及核实尺寸 · " + type);
        DrawingSheetLayout.FinishPlacement(document);
        try
        {
            var view = geometry.View;
            if (!SelectInView(view,first,false) || (second!=null && !SelectInView(view,second,true))) return false;
            var dimension = DrawingSheetLayout.PlaceNativeAnnotation(document,add);
            if (dimension == null) return false;
            DraftDimensionAccess.Current?.Register(dimension,view);
            prepare?.Invoke(dimension);
            var annotation = dimension.GetAnnotation() as IAnnotation;
            var value = ReadValue(dimension);
            var kind=FitsDimensionType(dimension,type) || allowRim && type==swDimensionType_e.swDiameterDimension &&
                dimension.Type2==(int)swDimensionType_e.swLinearDimension &&
                DrawingAnnotationRules.DiameterPrefix(dimension.GetText(TextPrefix));
            if (annotation != null && !annotation.IsDangling() && kind && EquivalentValue(value, expected) &&
                (verify == null || verify(dimension)))
            {
                geometry.Measured.Add((type, value));
                if(type is swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension)
                    generatedLinear.Add(dimension);
                accepted?.Invoke(dimension);
                return true;
            }

            DrawingSheetLayout.ClearPlacementSelection(document);
            if (annotation == null || !annotation.Select3(false, null) || !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("自动标注无法核对测量值，且不能安全撤除该尺寸，草稿未保存。");
            return false;
        }
        finally { DrawingSheetLayout.ClearPlacementSelection(document); }
    }

    private static void UseArcCenters(IDisplayDimension displayed)
    {
        var dimension = DimensionParameter(displayed);
        if (dimension == null) return;
        var center = (int)swArcEndCondition_e.swArcEndConditionCenter;
        for (var endpoint = 1; endpoint <= 2; endpoint++)
            if (dimension.GetArcEndCondition(endpoint) > (int)swArcEndCondition_e.swArcEndConditionNone)
                dimension.SetArcEndCondition(endpoint, center);
    }

    // 复开期间的旧生成器也可能调用通用读取。保护该 STA 上的所有复开核对入口。
    internal sealed class ReopenedDimensionScope : IDisposable
    {
        [ThreadStatic] internal static DrawingReadback Current;
        private readonly DrawingReadback previous;
        internal ReopenedDimensionScope(DrawingReadback readback)
        {
            previous=Current;
            Current=readback;
        }
        public void Dispose()=>Current=previous;
    }

    private static double ReadValue(IDisplayDimension dimension) =>
        ReopenedDimensionScope.Current is DrawingReadback saved ? saved.SavedDimensionValue(dimension) :
            DraftDimensionAccess.Current?.Value(dimension) ?? double.NaN;

    internal static bool EquivalentValue(double first, double second) =>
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
        var border=audit!=null && audit.Borders.TryGetValue(view,out var sheetBorder)?sheetBorder:viewBorder;
        var geometry = new ViewGeometry(view, border, tableOnly ? Array.Empty<IDisplayDimension>() : AuditDimensions(view));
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
        if(includeCircles && !tableOnly) layoutGeometry[view]=geometry;
        return geometry;
    }

    // 仅复用本轮已投影的数值。真实共线段有重叠区间时才核对站距。
    private readonly Dictionary<IView,ViewGeometry> layoutGeometry=new();
    internal double KeyGap(IView view,double trialFactor=1)
    {
        if(view==null || !layoutGeometry.TryGetValue(view,out var g))
            return trialFactor<1 ? 0 : double.PositiveInfinity;
        // 降档前按候选比例扩大原图检索半径，避免漏掉缩小后才低于阈值的窄缝。
        var searchGap=DrawingAnnotationRules.LayoutFeatureGap/Math.Min(1,trialFactor);
        var gap=double.PositiveInfinity;
        var rings=g.Circles.Where(c=>c.Diameter>0).OrderBy(c=>c.X).ToArray();
        var maxRadius=rings.Length==0 ? 0 : rings.Max(c=>c.Diameter)*g.Scale/2;
        for(int i=0;i<rings.Length;i++)
        {
            var a=rings[i];
            double r=a.Diameter*g.Scale/2;
            gap=Math.Min(gap,2*r);
            for(int j=i+1;j<rings.Length;j++)
            {
                var b=rings[j];
                var dx=b.X-a.X;
                if(dx>r+maxRadius+searchGap) break;
                var dy=b.Y-a.Y;
                gap=Math.Min(gap,DrawingAnnotationRules.RingGap(Math.Sqrt(dx*dx+dy*dy),r,b.Diameter*g.Scale/2));
            }
        }
        for(int axis=0;axis<2;axis++)
        {
            var lines=g.Lines.Where(l=>l.Aligned(axis==1)).Select(l=>(Station:l.Start[axis],
                Low:Math.Min(l.Start[1-axis],l.End[1-axis]),High:Math.Max(l.Start[1-axis],l.End[1-axis])))
                .OrderBy(l=>l.Station).ToArray();
            for(int i=0;i<lines.Length;i++)
            for(int j=i+1;j<lines.Length;j++)
            {
                double delta=lines[j].Station-lines[i].Station;
                if(delta>=Math.Min(gap,searchGap)) break;
                if(delta>.00001 && Math.Min(lines[i].High,lines[j].High)-Math.Max(lines[i].Low,lines[j].Low)>.0001)
                    gap=delta;
            }
        }
        return gap;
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
            if(angleToSheet>=.99 && Math.Abs(sweep-Math.PI)>1e-4)
            {
                // 正反投影时原生参数可能沿反向圆弧读取。用两个真实端点与修剪角域恢复正对圆弧的中向量。
                var x=start[0]+end[0]-2*center[0];
                var y=start[1]+end[1]-2*center[1];
                var bisector=Math.Sqrt(x*x+y*y);
                if(bisector>geometry.Scale*DrawingAnnotationRules.StationTolerance)
                {
                    var radius=circle[6]*geometry.Scale*(sweep>Math.PI?-1:1);
                    midpoint[0]=center[0]+radius*x/bisector;
                    midpoint[1]=center[1]+radius*y/bisector;
                }
            }
            if (angleToSheet < 0.02)
            {
                // 端面圆弧在轴向视图投影为直线。只将投影无深度歧义的轴向坐标用于端部总尺寸。
                if (Math.Abs(start[0]-end[0]) > EntityTolerance || Math.Abs(start[1]-end[1]) > EntityTolerance ||
                    Math.Abs(start[0]-midpoint[0])>EntityTolerance || Math.Abs(start[1]-midpoint[1])>EntityTolerance)
                    geometry.EndArcs.Add(new Anchor(edge,center[0],center[1],circle[6]*2,circle));
                return;
            }
            geometry.Arcs.Add(new ProjectedArc(edge, center, start, end, midpoint, circle[6], sweep,
                angleToSheet >= 0.99, circle, DrawingAnnotationRules.TrueShape(angleToSheet)));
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
            Bounds = DrawingBounds.Projection(view,border,out var solidBounds);
            SolidBounds = solidBounds;
            RefreshImported(audit);
        }
        internal void RefreshImported(IDisplayDimension[] audit=null)
        {
            OriginalDimensions = audit ?? Dimensions(View).Where(d=>d.GetAnnotation() is IAnnotation a &&
                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
            Imported = audit != null ? Array.Empty<(IDisplayDimension,swDimensionType_e,double)>() :
                OriginalDimensions.Select(d => (d,SheetKind(d),ReadValue(d))).ToArray();
            Measured = Imported.Select(item => (item.Type,item.Value)).ToList();
        }

        internal readonly HashSet<(int Axis,double Station)> ProbedEnds=new();
        internal DrawingBounds SolidBounds { get; }
        internal bool LinkedLocations;
        private bool? swapOrdinateAxes;
        internal bool SwapsOrdinateAxes => swapOrdinateAxes ??= DrawingAnnotationRules.SwapOrdinateAxes(View.Angle);
        internal swDimensionType_e SheetKind(IDisplayDimension dimension)
        {
            var raw=(swDimensionType_e)dimension.Type2;
            if(raw==swDimensionType_e.swOrdinateDimension)
                return DraftDimensionAccess.Current?.OrdinateAxis(View,dimension)??raw;
            return raw is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension
                ? OrdinateKind(raw,SwapsOrdinateAxes) : raw;
        }
        internal IView View { get; }
        internal DrawingBounds Bounds { get; }
        internal double Scale { get; }
        internal double Border { get; }
        internal List<ProjectedEdge> Lines { get; } = new List<ProjectedEdge>();
        internal List<ProjectedArc> Arcs { get; } = new List<ProjectedArc>();
        internal HashSet<object> CurvedEdges { get; } = new HashSet<object>();
        internal bool HasUnverifiedCurves { get; set; }
        internal (IDisplayDimension Dimension,swDimensionType_e Type,double Value)[] Imported { get; private set; }
        internal Dictionary<IDisplayDimension,Anchor[]> HoleReferences { get; } = new();
        internal readonly double?[] AxisStation=new double?[2];
        internal readonly HashSet<(bool Horizontal,(object Face,long At) Station)> Located=new();
        internal Anchor? OpeningAxis { get; set; }
        internal IDisplayDimension[] OriginalDimensions { get; private set; }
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
        internal readonly HashSet<object> WireEnds=new();
        internal List<Anchor> Circles { get; } = new List<Anchor>();
        internal List<Anchor> Rims { get; } = new List<Anchor>();
        internal Counterbore[] Counterbores { get; set; }
        internal List<(swDimensionType_e Type, double Value)> Measured { get; private set; }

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
