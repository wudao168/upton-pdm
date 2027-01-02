using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private const double WitnessTolerance = 0.0007;

    private bool AddPreferredOverall(ViewGeometry front, ViewGeometry alternate, bool horizontal)
    {
        // D134 在完整投影和实体端点可核实后由 ReviewOverallPairs 统一去重。
        if(RoundLink(front,horizontal) is LinkEnds link && CompleteLink(front,link)) return true;
        return AddOverall(front,horizontal) || AddOverall(alternate,horizontal);
    }

    private static bool FitsDimensionType(IDisplayDimension dimension, swDimensionType_e type)
        => FitsDimensionKind((swDimensionType_e)dimension.Type2,type);

    private static bool FitsDimensionKind(swDimensionType_e actual, swDimensionType_e type)
    {
        return actual == type || actual == swDimensionType_e.swLinearDimension &&
            (type == swDimensionType_e.swHorLinearDimension || type == swDimensionType_e.swVertLinearDimension);
    }

    private bool PlainLinearCandidate(IDisplayDimension dimension)
    {
        if (audit == null) return CanReplacePlainDimension(dimension);
        if(audit.HasDisplayControl(dimension) || dimension.ShowParenthesis || dimension.IsLinked ||
            audit.Overridden(dimension) || !dimension.ShowDimensionValue || audit.Callout(dimension)) return false;
        var text=CheckedText(dimension);
        if(audit.Kind(dimension)==swDimensionType_e.swAngularDimension) text=text?.TrimEnd().TrimEnd('°');
        return DrawingAnnotationRules.PlainLinearForAudit(audit.SelectionName(dimension),text);
    }

    private static bool CanReplacePlainDimension(IDisplayDimension dimension) =>
        CanReplaceWithFilletCount(dimension,0);

    private static bool CanReplaceWithFilletCount(IDisplayDimension dimension,int filletCount)
    {
        if (ProtectedDesignDimension(dimension) || dimension.GetOverride() || !dimension.ShowDimensionValue || dimension.IsHoleCallout()) return false;
        var tolerance = DimensionParameter(dimension)?.Tolerance;
        return tolerance?.Type == (int)swTolType_e.swTolNONE &&
            new[] { swDimensionTextParts_e.swDimensionTextPrefix, swDimensionTextParts_e.swDimensionTextSuffix,
                swDimensionTextParts_e.swDimensionTextCalloutAbove, swDimensionTextParts_e.swDimensionTextCalloutBelow }
            .All(part => string.IsNullOrWhiteSpace(dimension.GetText((int)part)) ||
                filletCount>0 && part==swDimensionTextParts_e.swDimensionTextPrefix &&
                DrawingAnnotationRules.FilletCountMatches(dimension.GetText((int)part),filletCount));
    }

    private static void HideDimension(IDisplayDimension dimension)
    {
        if(DrawingInspection.Protected(dimension)) return;
        if (dimension.GetAnnotation() is IAnnotation annotation)
            annotation.Visible = (int)swAnnotationVisibilityState_e.swAnnotationHidden;
    }

    private static IEnumerable<IDisplayDimension> MatchingLinearDimensions(ViewGeometry geometry, bool horizontal,
        double first, double last, double tolerance = WitnessTolerance)
    {
        var type = horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
        if (geometry.Scale <= 0) yield break;
        var span = Math.Abs(last - first) / geometry.Scale;
        foreach (var (dimension,kind,value) in geometry.Imported)
        {
            if (kind != type && kind != swDimensionType_e.swLinearDimension || !EquivalentValue(value, span) ||
                dimension.GetAnnotation() is not IAnnotation annotation || annotation.IsDangling() ||
                annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            var data = dimension.GetDisplayData() as IDisplayData;
            if (data == null) continue;

            var firstWitness = false;
            var lastWitness = false;
            var count = Math.Min(data.GetLineCount(), 32);
            for (var i = 0; i < count && !(firstWitness && lastWitness); i++)
            {
                if (data.GetLineAtIndex3(i) is not double[] line || line.Length < 10) continue;
                var start = line.Length - 6;
                var axis = horizontal ? start : start + 1;
                if (Math.Abs(line[axis] - line[axis + 3]) > EntityTolerance) continue;
                firstWitness |= Math.Abs(line[axis] - first) <= tolerance;
                lastWitness |= Math.Abs(line[axis] - last) <= tolerance;
            }
            if (firstWitness && lastWitness && !ReferenceOnly(dimension)) yield return dimension;
        }
    }

    private void RepairFeatureDimensions(ViewGeometry geometry, List<string> findings)
    {
        try
        {
            ReplaceRaisedProfileHalfWidth(geometry, findings);
            RepairUnsupportedHalfSpans(geometry, findings);
            AlignHoleLocations(geometry, findings);
            RepairRadiusLeaders(geometry, findings);
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("定位尺寸核对", geometry.View, error);
            findings.Add(geometry.View.GetName2() + " · 部分原尺寸的几何引用需人工核对。");
        }
    }

    // 同页复用已读投影，不跨文档、重建或配置持有边的 COM 引用。
    private readonly Dictionary<IView,(double Left,double Right,double Shoulder)> raisedProfiles = new();

    // 只读阶段不再重做 GetVisibleEntities2。保留当前投影上可作尺寸界线依据的站位，
    // 未完整解析的曲线、缩短的斜孔和复杂视图均不作“无特征”的推断。
    private readonly HashSet<IView> partialContours = new();
    private readonly Dictionary<IView,double[][]> contourStations = new();
    private readonly Dictionary<IView,ViewGeometry> witnessGeometry=new();
    private readonly Dictionary<IView,ProjectedEdge[]> witnessEdges = new();

    private void CaptureContourStations(ViewGeometry geometry, DrawingBounds body)
    {
        // 回转体侧视图的轮廓可能只有端面圆边和剪影，不能要求可见直边。
        if (geometry.Lines.Count == 0 &&
            geometry.Rims.Count + geometry.EndArcs.Count < 2) return;
        if (geometry.HasUnverifiedCurves || geometry.ObliqueCircles != 0) partialContours.Add(geometry.View);
        witnessEdges[geometry.View] = geometry.Lines.ToArray();
        witnessGeometry[geometry.View] = geometry;
        var matrix = geometry.View.ModelToViewTransform?.ArrayData as double[];
        double[] Stations(int axis)
        {
            var stations = new List<double> { axis == 0 ? body.Left : body.Bottom, axis == 0 ? body.Right : body.Top };
            foreach (var line in geometry.Lines)
            {
                if (line.Aligned(axis==0)) continue;
                stations.Add(line.Start[axis]);
                stations.Add(line.End[axis]);
            }
            foreach (var vertex in geometry.Vertices) stations.Add(Coordinate(vertex,axis == 0));
            foreach (var circle in geometry.Circles)
            {
                var center = Coordinate(circle,axis == 0);
                var radius = circle.Diameter * geometry.Scale / 2;
                stations.Add(center);
                stations.Add(center - radius);
                stations.Add(center + radius);
            }
            foreach (var rim in geometry.Rims.Concat(geometry.EndArcs))
            {
                if (matrix?.Length < 9 || matrix == null || rim.Axis == null) continue;
                var component = rim.Axis[3]*matrix[axis]+rim.Axis[4]*matrix[axis+3]+rim.Axis[5]*matrix[axis+6];
                var center = Coordinate(rim, axis == 0);
                if (Math.Abs(component) > .999) stations.Add(center);
                else if (DrawingAnnotationRules.RimSpansStation(component))
                {
                    var radius = rim.Diameter * geometry.Scale / 2;
                    stations.Add(center-radius);
                    stations.Add(center+radius);
                }
            }
            foreach (var arc in geometry.Arcs)
            {
                stations.Add(arc.Start[axis]);
                stations.Add(arc.End[axis]);
                stations.Add(arc.Center[axis]);
                stations.Add(arc.Center[axis] - arc.Radius * geometry.Scale);
                stations.Add(arc.Center[axis] + arc.Radius * geometry.Scale);
            }
            return stations.Distinct().ToArray();
        }
        contourStations[geometry.View] = new[] { Stations(0), Stations(1) };
    }

    private bool UnsupportedStation(IView view, DrawingBounds body, bool horizontal, double station) =>
        station > (horizontal ? body.Left : body.Bottom) + WitnessTolerance &&
        station < (horizontal ? body.Right : body.Top) - WitnessTolerance &&
        contourStations.TryGetValue(view,out var stations) &&
        !stations[horizontal ? 0 : 1].Any(s => WitnessNear(s,station));

    // D188 仅筛新草稿的模型导入结果，工程图建立的中心线、节圆、引线和剖切草图不在此范围。
    internal static bool ModelSketchSource(IView view,IDisplayDimension d,IAnnotation a,DrawingReadback saved)
    {
        if((saved?.Callout(d)??d.IsHoleCallout()) ||
            (saved?.Kind(d)??(swDimensionType_e)d.Type2)==swDimensionType_e.swChamferDimension) return false;
        var feature=saved==null?DisplayFeature(view,d):saved.DisplayOwner(view,d);
        var kind=feature?.GetTypeName2();
        if(kind is "ProfileFeature" or "3DProfileFeature") return true;
        if(feature==null || kind is "HoleWzd" or "Chamfer") return false;
        var refs=saved?.Attached(a)??a.GetAttachedEntities3() as object[]??Array.Empty<object>();
        return DrawingAnnotationRules.SketchSource(kind,refs.Any(e=>e is ISketchSegment or ISketchPoint or ISketchArc),
            refs.Any(e=>e is IEdge or IVertex or IFace2 or ISilhouetteEdge),false);
    }

    // D188 在图纸尺寸承接结束后再报告，保留其他未核实的独立要求。
    private readonly Dictionary<string,string> pendingSketchTolerances=new();
    private readonly Dictionary<IView,List<(bool H,double Lo,double Hi,double Size,double Side)>> sketchSpans=new();
    private void RestoreContourSpans(ViewGeometry[] views,List<string> findings)
    {
        foreach(var g in views)
        {
            if(!sketchSpans.TryGetValue(g.View,out var requests) || g.Scale<=0 || g.View.IsBroken() || g.View.IsCropped()) continue;
            var tol=DrawingAnnotationRules.StationTolerance*g.Scale;
            foreach(var r in requests.Distinct())
            {
                // 只用真投影实边重新建立关联。不同方向的同数值孔、倒角、圆弧及隐藏线不作替代。
                var i=r.H?0:1;
                var lines=g.Lines.Where(l=>l.Entity is IEdge && l.Aligned(!r.H) &&
                    l.Length>EntityTolerance && Math.Abs(l.Start[2]-l.End[2])<=tol).ToArray();
                object[] At(double station)=>lines.Where(l=>Math.Abs(l.Start[i]-station)<=tol)
                    .Select(l=>l.Entity).Distinct().ToArray();
                var a=At(r.Lo);
                var b=At(r.Hi);
                if(!DrawingAnnotationRules.RebuildContourSpan(a.Length,b.Length,(r.Hi-r.Lo)/g.Scale,r.Size) ||
                    Equals(a[0],b[0]) || ReadLinearSpans(g.View,Dimensions(g.View).ToArray()).Any(t=>t.Horizontal==r.H &&
                    DrawingAnnotationRules.SameLinearExtent(t.Start,t.End,r.Lo,r.Hi,tol))) continue;
                var dir=r.H ? r.Side>=g.Bounds.Y : r.Side<g.Bounds.X;
                if(!AddLinear(g,a[0],b[0],r.Size,r.H,dir?Offset:-Offset,midpoint:(r.Lo+r.Hi)/2,
                    verify:d=>!d.GetOverride() && d.GetAnnotation() is IAnnotation note &&
                    note.GetAttachedEntities3() is object[] refs && refs.Contains(a[0]) && refs.Contains(b[0])))
                    findings.Add(g.View.GetName2()+" · D188 实体边未能承接原设计跨度 "+Millimetres(r.Size)+"，请核对。");
            }
        }
    }
    internal void FilterImportedSketches(IEnumerable<IView> views,List<string> findings)
    {
        foreach(var view in views)
        {
            stop.ThrowIfCancellationRequested();
            if(view.ReferencedDocument is not IPartDoc) continue;
            var viewName=view.GetName2();
            foreach(var d in Dimensions(view).ToArray())
            try
            {
                stop.ThrowIfCancellationRequested();
                if(d.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    a.IsDangling()) continue;
                var call=d.IsHoleCallout();
                if(!call && ReferenceOnly(d) && d.GetNameForSelection() is {Length:>0} reference)
                    originalReferences.Add((viewName,reference));
                var parameter=call?null:DimensionParameter(d);
                CaptureTolerance(view,d,call,parameter,findings);
                var owner=DisplayFeature(view,d);
                var move=string.Equals(owner?.GetTypeName2(),"MoveFace",StringComparison.OrdinalIgnoreCase);
                if(!move && !ModelSketchSource(view,d,a,null)) continue;
                if(CanReplacePlainDimension(d) || d.Type2==(int)swDimensionType_e.swDiameterDimension && PlainDiameter(d))
                {
                    if(!move && parameter?.IsReference()==false && a.GetPosition() is double[] pos && pos.Length>=2)
                    foreach(var span in ReadLinearSpans(view,new[]{d}))
                    {
                        if(!sketchSpans.TryGetValue(view,out var list)) sketchSpans.Add(view,list=new());
                        list.Add((span.Horizontal,span.Start,span.End,ReadValue(d),pos[span.Horizontal?1:0]));
                    }
                    HideDimension(d);
                    if(a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                }
                var message=viewName+" · D188 草图尺寸含独立要求或无法隐藏，请核对实体及公差。";
                if(d.Type2==(int)swDimensionType_e.swDiameterDimension && d.GetNameForSelection() is {Length:>0} key)
                    pendingSketchTolerances[key]=message;
                else findings.Add(message);
            }
            catch(System.Runtime.InteropServices.COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
            {
                PluginDiagnosticLog.Record("工程图导入草图来源",viewName+" · "+ex);
                findings.Add(viewName+" · D188 未核实尺寸来源，请检查草图及实体关联。");
            }
        }
    }

    private bool PlainModelSketch(IView view,IDisplayDimension dimension) =>
        dimension.GetAnnotation() is IAnnotation annotation && annotation.GetAttachedEntities3() is object[] attached &&
        attached.Any(r => r is ISketchPoint or ISketchLine) &&
        attached.All(r => r is IVertex or IEdge or ISketchPoint or ISketchLine) &&
        DisplayFeature(view,dimension) is IFeature owner &&
        (owner.GetTypeName2() is "ProfileFeature" or "3DProfileFeature") && PlainLinearCandidate(dimension);

    private void RepairUnsupportedHalfSpans(ViewGeometry geometry, List<string> findings)
    {
        if (!contourStations.ContainsKey(geometry.View) || partialContours.Contains(geometry.View)) return;
        var body = geometry.Bounds.Inset(viewBorder);
        // 仅接受一条连续可见的直边，两端都接到真实轮廓，虚端恰为此边中点。禁止就近猜测。
        foreach (var edge in geometry.Lines)
        {
            var horizontal = edge.Aligned(true);
            if ((!horizontal && !edge.Aligned(false)) || edge.Length <= 2 * WitnessTolerance ||
                edge.Entity is not IEdge entity) continue;
            var axis = horizontal ? 0 : 1;
            var a = Math.Min(edge.Start[axis],edge.End[axis]);
            var b = Math.Max(edge.Start[axis],edge.End[axis]);
            var middle = (a + b) / 2;
            if (!UnsupportedStation(geometry.View,body,horizontal,middle) ||
                !geometry.Imported.Any(d => EquivalentValue(d.Value,(b-a)/(2*geometry.Scale)))) continue;
            var sides = geometry.Lines.Where(other => other.Aligned(!horizontal) && other.Touches(edge)).ToArray();
            if (!sides.Any(side => Close(side.Start[axis],a)) || !sides.Any(side => Close(side.Start[axis],b))) continue;
            var previous = MatchingLinearDimensions(geometry,horizontal,a,middle,EntityTolerance)
                .Concat(MatchingLinearDimensions(geometry,horizontal,middle,b,EntityTolerance))
                .Where(d => IsVirtualFeatureCenter(d) && PlainModelSketch(geometry.View,d)).Distinct().ToArray();
            if (previous.Length == 0 || HasFullAxis(geometry.View,!horizontal,middle)) continue;
            if (MatchingLinearDimensions(geometry,horizontal,a,b,EntityTolerance).Any(d => !d.GetOverride() &&
                d.ShowDimensionValue && ContourReferences(d.GetAnnotation() as IAnnotation)) ||
                entity.GetStartVertex() is IVertex first && entity.GetEndVertex() is IVertex last &&
                AddLinear(geometry,first,last,(b-a)/geometry.Scale,horizontal,Offset,fromDatum:true,midpoint:middle))
            {
                foreach (var old in previous) HideDimension(old);
            }
            else findings.Add(geometry.View.GetName2() + " · 普通草图尺寸没有可见定位依据，请核对实体两端的尺寸。");
        }
    }

    // D219～220 圆角与直角共用相邻边，量取真实平行边间距而不是圆角切点间距。
    private void ReviewNotches(ViewGeometry g,List<string> findings,LinearSpan[] verified=null,CoverageIndex evidence=null)
    {
        if (!(g.Scale>0) || g.Lines.Count<3 || g.View.GetSection()!=null || g.View.GetDetail()!=null ||
            g.View.IsBroken() || g.View.IsCropped()) return;
        var ordinary=!g.LinkedLocations && !faceTables.ContainsKey(g.View) &&
            !manualTableLocations.ContainsKey(g.View) && g.CheckedTableHoles.Length==0 &&
            !g.OriginalDimensions.Any(IsOrdinate);
        var body=ordinary && g.SolidBounds.Valid && !SeparateBodies(g.View)?g.SolidBounds:g.Bounds.Inset(g.Border);
        if (!body.Valid) return;
        LinearSpan[] spans=verified;
        var edges=g.Lines.Where(e=>e.Entity is IEdge && e.Length>EntityTolerance).ToArray();
        var arcs=g.Arcs.Where(a=>a.TrueShape && Math.Abs(Math.Abs(a.Sweep)-Math.PI/2)<1e-5).ToArray();
        bool End(ProjectedEdge line,double[] p)=>ProjectedEdge.SamePoint(line.Start,p) || ProjectedEdge.SamePoint(line.End,p);
        var bevels=edges.Where(e=>!e.Aligned(true) && !e.Aligned(false) &&
            Math.Abs(Math.Abs(e.Start[0]-e.End[0])-Math.Abs(e.Start[1]-e.End[1]))<=DrawingAnnotationRules.StationTolerance*g.Scale &&
            AdjacentFaces(e.Entity).Any(f=>f.GetFeature() is IFeature feature && feature.GetTypeName2()=="Chamfer")).ToArray();
        var bevelFaces=new Dictionary<object,IFace2[]>();
        IFace2[] BevelFaces(object entity)
        {
            if(bevelFaces.TryGetValue(entity,out var faces)) return faces;
            return bevelFaces[entity]=AdjacentFaces(entity).Where(f=>f.GetFeature() is IFeature owner &&
                owner.GetTypeName2()=="Chamfer").ToArray();
        }
        bool Joined(ProjectedEdge a,ProjectedEdge b)=>a.Touches(b) || arcs.Any(r=>
            End(a,r.Start) && End(b,r.End) || End(a,r.End) && End(b,r.Start)) ||
            bevels.Any(r=>End(a,r.Start) && End(b,r.End) || End(a,r.End) && End(b,r.Start));
        var name=g.View.GetName2();
        var xProof=ProfileEvidence(g,true);
        var yProof=ProfileEvidence(g,false);
        var tol=DrawingAnnotationRules.StationTolerance*g.Scale;
        var added=new List<(bool H,double A,double B)>();
        var lineEntities=new HashSet<object>(edges.Select(e=>e.Entity));
        var declared=DesignOrigin(g);
        var missingDatum=declared.HasValue && declared.Value.Entity==null;
        var xDatum=LocationOrigin(g,true,null,ordinary);
        var yDatum=LocationOrigin(g,false,null,ordinary);
        double? Base(bool h,Anchor? datum)=>ordinary && datum is Anchor reference?
            Coordinate(reference,h):CommonStation(g.View,h);
        var xBase=Base(true,xDatum);
        var yBase=Base(false,yDatum);
        LinearSpan[] contour=null;
        IEnumerable<LinearSpan> ContourSpans(bool h)
        {
            spans??=ReadLinearSpans(g.View,audit?.Dimensions(g.View) ?? Dimensions(g.View).ToArray());
            contour??=spans.Where(s=>s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                !(audit?.Dangling(s.Annotation)??s.Annotation.IsDangling()) && !(audit?.Overridden(s.Dimension)??s.Dimension.GetOverride()) &&
                s.Dimension.ShowDimensionValue &&
                (audit?.Attached(s.Annotation)??s.Annotation.GetAttachedEntities3() as object[]) is { Length:2 } refs &&
                refs.All(r=>r is IVertex || r is IEdge && lineEntities.Contains(r))).ToArray();
            return contour.Where(s=>s.Horizontal==h);
        }
        bool Connected(bool h,double a,double b)=>DrawingAnnotationRules.ProfilePath(a,b,g.Scale,
            ContourSpans(h).Select(s=>(s.Start,s.End)).Concat(added.Where(v=>v.H==h).Select(v=>(v.A,v.B)))
            .Concat((h?xProof:yProof).Where(v=>!missingDatum && ((h?xBase:yBase) is not double zero ||
                DrawingAnnotationRules.DatumStation(v.Origin,zero,g.Scale)))));
        bool Station(bool horizontal,double x)
        {
            if(missingDatum) return false;
            var origin=horizontal?xBase:yBase;
            return (horizontal?xProof:yProof).Any(p=>
                (!origin.HasValue || DrawingAnnotationRules.DatumStation(p.Origin,origin.Value,g.Scale)) &&
                (DrawingAnnotationRules.DatumStation(x,p.Origin,g.Scale) ||
                 DrawingAnnotationRules.DatumStation(x,p.Target,g.Scale)));
        }
        bool Covers(bool horizontal,double a,double b)=>ContourSpans(horizontal).Any(s=>
            DrawingAnnotationRules.SameLinearExtent(s.Start,s.End,Math.Min(a,b),Math.Max(a,b),DrawingAnnotationRules.StationTolerance*g.Scale));
        bool Place(ProjectedEdge a,ProjectedEdge b,bool horizontal,double one,double two,double offset,bool direct=false)
        {
            if (added.Any(v=>v.H==horizontal && DrawingAnnotationRules.SameLinearExtent(Math.Min(v.A,v.B),Math.Max(v.A,v.B),Math.Min(one,two),Math.Max(one,two),tol)) ||
                Covers(horizontal,one,two) || !direct && !missingDatum && DrawingAnnotationRules.SameDatumCoverage(
                Math.Min(one,two),Math.Max(one,two),horizontal?xBase:yBase,
                horizontal?xProof:yProof,g.Scale)) return true;
            if (audit!=null || Connected(horizontal,one,two)) return false;
            var placed=AddLinear(g,a.Entity,b.Entity,Math.Abs(two-one)/g.Scale,horizontal,offset,midpoint:(one+two)/2,
                verify:d=>!d.GetOverride() && d.GetAnnotation() is IAnnotation note && !note.IsDangling() &&
                    note.GetAttachedEntities3() is object[] refs && refs.Contains(a.Entity) && refs.Contains(b.Entity));
            if (placed) added.Add((horizontal,one,two));
            return placed;
        }
        foreach (var h in new[]{true,false})
        {
            int i=h?0:1,j=1-i;
            var low=h?body.Bottom:body.Left;
            var high=h?body.Top:body.Right;
            var lower=h?body.Left:body.Bottom;
            var upper=h?body.Right:body.Top;
            var sides=edges.Where(e=>e.Aligned(!h)).ToArray();
            var flats=edges.Where(e=>e.Aligned(h)).ToArray();
            // 叉槽的底部是半圆，开口有两段独立端面。封闭腰型孔、圆头凸耳和跨实体投影不参与。
            if(!SeparateBodies(g.View))
            foreach(var arc in g.Arcs.Where(r=>r.TrueShape && DrawingAnnotationRules.IsSemicircle(r.Sweep) &&
                Math.Abs(r.Start[j]-r.End[j])<=tol && Math.Abs(r.Midpoint[i]-r.Center[i])<=tol && IsInternalArc(r)))
            {
                var a=arc.Start[i]<arc.End[i]?arc.Start:arc.End;
                var b=arc.Start[i]<arc.End[i]?arc.End:arc.Start;
                var lip=arc.Midpoint[j]<arc.Center[j]?high:low;
                bool AtLip(ProjectedEdge e)=>Math.Abs(e.Start[j]-lip)<=tol || Math.Abs(e.End[j]-lip)<=tol;
                // 端部圆头、切边及相切线可能把开口实线分段，顺着同一方向连续追到外端。
                ProjectedEdge ForkWall(double[] at)
                {
                    var line=sides.FirstOrDefault(e=>End(e,at) &&
                        (e.Start[j]+e.End[j]-2*at[j])*(lip-at[j])>0);
                    if(line.Entity==null) return default;
                    var stopAt=at[j];
                    var sign=Math.Sign(lip-at[j]);
                    if(sign==0) return default;
                    foreach(var section in sides.Where(e=>Math.Abs(e.Start[i]-at[i])<=tol)
                        .OrderBy(e=>Math.Min(sign*e.Start[j],sign*e.End[j])))
                    {
                        if(Math.Min(sign*section.Start[j],sign*section.End[j])>sign*stopAt+tol) break;
                        stopAt=sign*Math.Max(sign*stopAt,Math.Max(sign*section.Start[j],sign*section.End[j]));
                    }
                    return Math.Abs(stopAt-lip)<=tol?line:default;
                }
                var wallA=ForkWall(a);
                var wallB=ForkWall(b);
                if(wallA.Entity==null || wallB.Entity==null || a[i]<=lower+tol || b[i]>=upper-tol) continue;
                // 浅槽背后的完整边有时也可见。只有与槽底处于同一投影深度的真实口沿定义开口。
                var lips=flats.Where(e=>AtLip(e) && Math.Abs(e.Start[2]-arc.Center[2])<=tol &&
                    Math.Abs(e.End[2]-arc.Center[2])<=tol).ToArray();
                var firstLip=lips.FirstOrDefault(e=>Math.Abs(Math.Max(e.Start[i],e.End[i])-a[i])<=tol);
                if(firstLip.Entity==null || !lips.Any(e=>Math.Abs(Math.Min(e.Start[i],e.End[i])-b[i])<=tol) ||
                    lips.Any(e=>Math.Min(e.Start[i],e.End[i])<b[i]-tol && Math.Max(e.Start[i],e.End[i])>a[i]+tol)) continue;
                var id=name+" · DC05 叉槽 "+Millimetres((a[i]-lower)/g.Scale)+" · ";
                void CheckFork(string part,bool ok)
                {
                    audit?.Coverage.Set(id+part,ok?true:null);
                    if(!ok) findings.Add(id+part+"未能核实，请检查槽壁、开口端面及圆底引用。");
                }
                var outward=(h==(lip==high)?1:-1)*Offset;
                var width=Connected(h,a[i],b[i]);
                // 叉臂外宽、柄宽和过渡起点分别核对，不能用其他投影的厚度作证。
                var rails=sides.Where(e=>Math.Abs(e.Start[i]-lower)<=tol || Math.Abs(e.Start[i]-upper)<=tol).ToArray();
                var u=rails.FirstOrDefault(e=>Math.Abs(e.Start[i]-lower)<=tol && AtLip(e));
                var v=rails.FirstOrDefault(e=>Math.Abs(e.Start[i]-upper)<=tol && AtLip(e));
                if(u.Entity!=null && v.Entity!=null)
                    CheckFork("外宽",Place(u,v,h,lower,upper,2*outward,true));
                var back=lip==high?low:high;
                var tail=flats.FirstOrDefault(e=>Math.Abs(e.Start[j]-back)<=tol &&
                    Math.Min(e.Start[i],e.End[i])<(lower+upper)/2 && Math.Max(e.Start[i],e.End[i])>(lower+upper)/2);
                if(tail.Entity!=null && u.Entity!=null && v.Entity!=null)
                {
                    var neck=sides.Where(e=>e.Start[i]>lower+tol && e.Start[i]<upper-tol &&
                        Joined(e,tail) && (Joined(e,u) || Joined(e,v))).OrderBy(e=>e.Start[i]).ToArray();
                    if(neck.Length==2 && neck[1].Start[i]-neck[0].Start[i]>tol)
                    {
                        CheckFork("柄宽",Place(neck[0],neck[1],h,neck[0].Start[i],neck[1].Start[i],-outward,true));
                        double Shoulder(ProjectedEdge edge)=>lip==high?Math.Max(edge.Start[j],edge.End[j]):Math.Min(edge.Start[j],edge.End[j]);
                        var at=Shoulder(neck[0]);
                        if(Math.Abs(Shoulder(neck[1])-at)<=tol && !missingDatum &&
                            (!((h?yBase:xBase) is double datum) || Math.Abs(datum-back)<=tol) &&
                            g.View.ModelToViewTransform?.ArrayData is double[] matrix)
                        {
                            var point=Math.Abs(neck[0].Start[j]-at)<=tol?neck[0].Start:neck[0].End;
                            var vertex=PocketVertex(neck[0],point,matrix,tol);
                            var locatedStep=Covers(!h,back,at) || Connected(!h,back,at);
                            if(!locatedStep && audit==null && vertex!=null && !g.LinkedLocations)
                                locatedStep=AddLinear(g,tail.Entity,vertex,Math.Abs(at-back)/g.Scale,!h,Offset,midpoint:(at+back)/2,
                                    verify:d=>d.GetAnnotation() is IAnnotation note && !note.IsDangling() &&
                                    note.GetAttachedEntities3() is object[] refs && refs.Contains(tail.Entity) && refs.Contains(vertex));
                            CheckFork("柄部过渡起点",locatedStep);
                        }
                    }
                }
                bool located=EnsureMirrorDatum(g,h,a[i],b[i],findings) || Connected(h,lower,a[i]) || Connected(h,b[i],upper);
                if(!located && !missingDatum)
                {
                    var right=Math.Abs((h?xBase:yBase).GetValueOrDefault(lower)-upper)<=tol;
                    var edge=right?upper:lower;
                    var rim=sides.FirstOrDefault(s=>Math.Abs(s.Start[i]-edge)<=tol);
                    located=rim.Entity!=null && Place(rim,right?wallB:wallA,h,edge,right?b[i]:a[i],2*outward);
                }
                CheckFork("位置",located);
                var depth=Math.Abs(lip-arc.Midpoint[j])/g.Scale;
                var radius=Math.Abs(arc.Center[j]-arc.Midpoint[j])/g.Scale;
                var directDepth=false;
                var originDepth=false;
                var round=false;
                foreach(var d in audit?.Dimensions(g.View)??Dimensions(g.View).ToArray())
                {
                    if((audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation n ||
                        n.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (audit?.Dangling(n)??n.IsDangling()) ||
                        !d.ShowDimensionValue || (audit?.Overridden(d)??d.GetOverride()) ||
                        (audit?.Attached(n)??n.GetAttachedEntities3() as object[]) is not object[] refs || !refs.Contains(arc.Edge)) continue;
                    var value=audit?.Value(d)??ReadValue(d);
                    if(d.Type2==(int)swDimensionType_e.swRadialDimension)
                        round|=EquivalentValue(value,radius) && RadiusTipFits(d,new[]{arc})==true;
                    else if(refs.Any(e=>lips.Any(l=>Equals(l.Entity,e))) &&
                        d.Type2==(int)(h?swDimensionType_e.swVertLinearDimension:swDimensionType_e.swHorLinearDimension))
                    {
                        directDepth|=EquivalentValue(value,depth);
                        originDepth|=EquivalentValue(value,depth-radius);
                    }
                }
                if(!directDepth && !originDepth && audit==null)
                    directDepth=AddLinear(g,firstLip.Entity,arc.Edge,depth,!h,Offset,midpoint:(lip+arc.Midpoint[j])/2,
                        prepare:FurthestEnds,verify:d=>d.GetAnnotation() is IAnnotation n && n.GetAttachedEntities3() is object[] refs &&
                            refs.Contains(firstLip.Entity) && refs.Contains(arc.Edge));
                if(!round && !width && audit==null)
                {
                    if(OutsideRadiusPosition(g,arc,null,out var x,out var y))
                        round=TryCreate(g,arc.Edge,null,radius,swDimensionType_e.swRadialDimension,
                        ()=>document.AddDimension2(x,y,0) as IDisplayDimension,verify:d=>RadiusTipFits(d,new[]{arc})==true);
                    if(!round) width=Place(wallA,wallB,h,a[i],b[i],outward,true);
                }
                CheckFork("圆底半径或净宽",round || width);
                CheckFork("槽深和圆心位置",directDepth || originDepth && (round || width));
            }
            // LA17 等高外凸台按外沿和两壁构成的真实轮廓成组。宽度合注后仍逐处核实基准位置和高度。
            var bosses=new List<(ProjectedEdge A,ProjectedEdge B,ProjectedEdge Top,double Height,ProjectedEdge Root)>();
            foreach(var top in flats.Where(t=>Close(t.Start[j],low) || Close(t.Start[j],high)))
            {
                if(IsTransmissionRepeat(top.Entity) || Math.Min(top.Start[i],top.End[i])<=lower+tol ||
                    Math.Max(top.Start[i],top.End[i])>=upper-tol) continue;
                var pair=sides.Where(w=>w.Touches(top)).OrderBy(w=>w.Start[i]).Take(3).ToArray();
                if(pair.Length!=2 || Math.Abs(pair[0].Length-pair[1].Length)>tol) continue;
                var level=pair[0].Start[j]+pair[0].End[j]-top.Start[j];
                if(level<=low+tol || level>=high-tol) continue;
                var roots=flats.Where(r=>Math.Abs(r.Start[j]-level)<=tol).ToArray();
                var left=roots.FirstOrDefault(r=>r.Touches(pair[0]) && Math.Max(r.Start[i],r.End[i])<=pair[0].Start[i]+tol);
                if(left.Entity==null || !roots.Any(r=>r.Touches(pair[1]) && Math.Min(r.Start[i],r.End[i])>=pair[1].Start[i]-tol)) continue;
                bosses.Add((pair[0],pair[1],top,top.Start[j]-level,left));
            }
            if(bosses.Count>1)
            {
                var grouped=RepeatSizes(g,h,bosses.Select(t=>(t.A,t.B,t.Top,t.Height)),findings);
                foreach(var boss in bosses.Where(t=>grouped.Contains((t.A.Entity,t.B.Entity))))
                {
                    var start=boss.A.Start[i];
                    var level=boss.Root.Start[j];
                    var at=boss.Top.Start[j];
                    var height=Place(boss.Root,boss.Top,!h,level,at,pitch.First);
                    var located=Station(h,start) || Station(h,boss.B.Start[i]);
                    if(!located && !missingDatum && (h?xDatum:yDatum) is Anchor basis && basis.Entity is IEdge or IVertex)
                    {
                        var origin=Coordinate(basis,h);
                        located=Connected(h,origin,start) || Place(new ProjectedEdge(basis.Entity,null,null),boss.A,h,
                            origin,start,((at>level)==h?1:-1)*(pitch.First+pitch.Step));
                    }
                    var tag=name+" · LA17 "+(h?"横向":"纵向")+"凸台 "+Millimetres((start-lower)/g.Scale);
                    audit?.Coverage.Set(tag+" 高度与定位",height && located?true:(bool?)null);
                    if(!height || !located) findings.Add(tag+" 请复核凸台高度及相对基准的位置。");
                }
            }
            var cuts=new List<(ProjectedEdge Floor,ProjectedEdge[] Walls)>();
            foreach(var floor in flats)
            {
                if(IsTransmissionRepeat(floor.Entity) || floor.Start[j]<=low+EntityTolerance || floor.Start[j]>=high-EntityTolerance) continue;
                var walls=sides.Where(e=>Joined(floor,e)).OrderBy(e=>e.Start[i]).Take(3).ToArray();
                if(walls.Length!=2) continue;
                // 一条投影轮廓加两条来自同一倒角面的过渡边，不构成独立切入的槽底及槽壁。
                if(BevelFaces(floor.Entity).Any(face=>walls.Any(w=>BevelFaces(w.Entity).Contains(face)) &&
                    bevels.Any(b=>BevelFaces(b.Entity).Contains(face) && b.Touches(floor)))) continue;
                if(IsRepresentedShoulder(g,h,floor,walls,ContourSpans(h))) continue;
                cuts.Add((floor,walls));
            }
            var repeated=RepeatSizes(g,h,cuts.Where(c=>c.Walls.All(w=>w.Touches(c.Floor)) &&
                    Math.Abs(c.Walls[0].Length-c.Walls[1].Length)<=tol &&
                    c.Floor.Start[j]>low+tol && c.Floor.Start[j]<high-tol &&
                    (c.Walls[0].Start[j]+c.Walls[0].End[j]-2*c.Floor.Start[j])*
                    (c.Walls[1].Start[j]+c.Walls[1].End[j]-2*c.Floor.Start[j])>0 &&
                    c.Walls.All(w=>Close(w.Start[j],low) || Close(w.End[j],low) || Close(w.Start[j],high) || Close(w.End[j],high)))
                .Select(c=>(c.Walls[0],c.Walls[1],c.Floor,c.Walls[0].Start[j]+c.Walls[0].End[j]-2*c.Floor.Start[j])),findings);
            foreach(var (floor,walls) in cuts)
            {
                var at=floor.Start[j];
                var lo=walls[0].Start[i];
                var hi=walls[1].Start[i];
                if (hi-lo<=EntityTolerance || lo>Math.Min(floor.Start[i],floor.End[i])+EntityTolerance ||
                    hi<Math.Max(floor.Start[i],floor.End[i])-EntityTolerance) continue;
                bool Outside(ProjectedEdge w)=>Close(w.Start[i],lower) || Close(w.Start[i],upper);
                if (walls.All(Outside)) continue;
                double Far(ProjectedEdge w)=>Math.Abs(w.Start[j]-at)>Math.Abs(w.End[j]-at)?w.Start[j]:w.End[j];
                // 角部错台的外侧边延伸方向与内壁相反。仅由内壁确定开口侧。
                var direction=Math.Sign(Far(Outside(walls[0])?walls[1]:walls[0])-at);
                if (direction==0 || walls.Any(w=>!Outside(w) && direction!=Math.Sign(Far(w)-at))) continue;
                // DC05 两臂各自向外的同层口沿才确定开口面。其他凸耳的全图极点、槽背面、
                // 不同高度的两臂均不能用作同一个槽深基准。单侧缺口仍走外缘判定。
                var lip=direction>0?high:low;
                var opening=!walls.Any(Outside);
                ProjectedEdge shoulder;
                ProjectedEdge otherLip=default;
                if(opening)
                {
                    bool Coplanar(ProjectedEdge e)=>Math.Abs(e.Start[2]-floor.Start[2])<=tol &&
                        Math.Abs(e.End[2]-floor.Start[2])<=tol;
                    if(!Coplanar(floor) || walls.Any(w=>!Coplanar(w)) || SeparateBodies(g.View)) continue;
                    var rims=flats.Where(e=>Coplanar(e) && (e.Start[j]-at)*direction>tol).ToArray();
                    bool Clear(ProjectedEdge rim)=>!rims.Any(bridge=>Math.Abs(bridge.Start[j]-rim.Start[j])<=tol &&
                        Math.Min(bridge.Start[i],bridge.End[i])<hi-tol && Math.Max(bridge.Start[i],bridge.End[i])>lo+tol);
                    var left=rims.Where(e=>Math.Max(e.Start[i],e.End[i])<=lo+tol && Joined(walls[0],e) && Clear(e)).ToArray();
                    var right=rims.Where(e=>Math.Min(e.Start[i],e.End[i])>=hi-tol && Joined(walls[1],e) && Clear(e)).ToArray();
                    bool Unique(ProjectedEdge[] set)=>set.Length>0 && set.All(e=>Math.Abs(e.Start[j]-set[0].Start[j])<=tol);
                    if(!Unique(left) || !Unique(right))
                    {
                        if(walls.Any(w=>Close(Far(w),lip)))
                            findings.Add(name+" · DC05 开口两臂的端面未核实，请核对净宽、深度和定位。");
                        continue;
                    }
                    shoulder=left.OrderByDescending(e=>e.Length).First();
                    if(Math.Abs(shoulder.Start[j]-right[0].Start[j])>tol) otherLip=right[0];
                    lip=shoulder.Start[j];
                }
                else
                {
                    shoulder=flats.Where(e=>Close(e.Start[j],lip) && walls.Any(w=>!Outside(w) && Joined(w,e)) &&
                        (Math.Max(e.Start[i],e.End[i])<=lo+EntityTolerance ||
                         Math.Min(e.Start[i],e.End[i])>=hi-EntityTolerance)).OrderByDescending(e=>e.Length).FirstOrDefault();
                    if(shoulder.Entity==null) continue;
                }
                var symmetric=otherLip.Entity==null && EnsureMirrorDatum(g,h,lo,hi,findings);
                var directWidth=RequireProfileSpan(g,h,lo,hi,true,opening);
                RequireProfileSpan(g,!h,at,lip,preferDirect:opening);
                var side=(direction>0)==h?1:-1;
                var width=repeated.Contains((walls[0].Entity,walls[1].Entity)) ||
                    Place(walls[0],walls[1],h,lo,hi,side*pitch.First,directWidth);
                var depthSide=otherLip.Entity==null?((lo+hi>lower+upper)!=h?1:-1):(h?1:-1);
                var depth=Place(floor,shoulder,!h,at,lip,depthSide*pitch.First,opening);
                if(otherLip.Entity!=null)
                {
                    var other=otherLip.Start[j];
                    RequireProfileSpan(g,!h,at,other,preferDirect:true);
                    var placed=Place(floor,otherLip,!h,at,other,-depthSide*pitch.First,true);
                    var tag=name+" · DC05 不等臂开口另一端深度 "+Millimetres(Math.Abs(other-at)/g.Scale);
                    bool? proof=placed?true:evidence?.Span(g,!h,at,other,floor.Entity,otherLip.Entity);
                    audit?.Coverage.Set(tag,proof);
                    if(proof!=true) findings.Add(tag+" 请核对实际终止面及独立控制。");
                }
                var datum=(h?xBase:yBase)??lower;
                var position=symmetric && directWidth && width || walls.Any(Outside) || Station(h,lo) || Station(h,hi) ||
                    !missingDatum && (Connected(h,datum,lo) || Connected(h,datum,hi));
                foreach(var arc in arcs.Where(r=>walls.Any(w=>End(floor,r.Start) && End(w,r.End) ||
                    End(floor,r.End) && End(w,r.Start))))
                    CheckProfileRound(g,arc,"D228 缺口底部",findings);
                if (!position && !missingDatum && (h?xDatum:yDatum) is Anchor basis &&
                    basis.Entity is IEdge or IVertex)
                {
                    var preferred=Coordinate(basis,h);
                    var wall=Math.Abs(preferred-lo)<=Math.Abs(preferred-hi)?walls[0]:walls[1];
                    position=Place(new ProjectedEdge(basis.Entity,null,null),wall,h,preferred,wall.Start[i],
                        side*(pitch.First+pitch.Step));
                    if(position && opening) RequireProfileSpan(g,h,preferred,wall.Start[i],preferDirect:true);
                }
                if(audit!=null)
                {
                    var tag=name+" · DC05 "+(h?"横向":"纵向")+(opening?"开口板 ":"缺口 ")+Millimetres((lo-lower)/g.Scale)+" / "+Millimetres((at-low)/g.Scale)+" · ";
                    var widthProof=width?true:evidence?.Span(g,h,lo,hi,walls[0].Entity,walls[1].Entity);
                    var depthProof=depth?true:evidence?.Span(g,!h,at,lip,floor.Entity,shoulder.Entity);
                    bool? positionProof=position?true:missingDatum?null:
                        evidence?.Span(g,h,datum,lo,null,walls[0].Entity,true)==false &&
                        evidence?.Span(g,h,datum,hi,null,walls[1].Entity,true)==false?false:null;
                    audit.Coverage.Set(tag+"宽度",widthProof);
                    audit.Coverage.Set(tag+"深度",depthProof);
                    audit.Coverage.Set(tag+"位置",positionProof);
                    width=widthProof==true;
                    depth=depthProof==true;
                }
                if (!width || !depth || !position)
                        findings.Add(g.View.GetName2()+" · D220 外缘缺口（"+Millimetres((lo-lower)/g.Scale)+"）请核对"+
                            string.Join("、",new[]{width?null:"宽度",depth?null:"深度",position?null:"定位"}.Where(m=>m!=null))+"及对应的实体边。");
            }
        }
        ReviewPlaneContours(g,edges,arcs,findings,Connected,Place);
    }

    // D141～146 逐端核对。外框只能确定搜索范围，不能充当尺寸界线的落点。
    private bool MissingWitnessOrigin(ViewGeometry g,LinearSpan span,double station)
    {
        var h=span.Horizontal;
        var i=h?0:1;
        var j=1-i;
        var gap=WitnessGap();
        var body=g.Bounds.Inset(g.Border);
        var found=body.Valid && (station<(h?body.Left:body.Bottom)-WitnessTolerance ||
            station>(h?body.Right:body.Top)+WitnessTolerance);
        foreach(var line in span.WitnessLines)
        {
            var p=line.Length-6;
            if(p<0 || !WitnessNear(line[p+i],station) || !WitnessNear(line[p+3+i],station) ||
                Math.Abs(line[p+j]-line[p+3+j])<WitnessTolerance) continue;
            found=true;
            bool At(double low,double high)=>DrawingAnnotationRules.WitnessStartsAt(span.Position[j],
                line[p+j],line[p+3+j],low,high,gap);
            foreach(var e in g.Lines)
            {
                if(e.Aligned(!h) && WitnessNear(e.Start[i],station) && At(e.Start[j],e.End[j])) return false;
                if(WitnessNear(e.Start[i],station) && At(e.Start[j],e.Start[j]) ||
                    WitnessNear(e.End[i],station) && At(e.End[j],e.End[j])) return false;
            }
            foreach(var c in g.Circles.Concat(g.Rims).Concat(g.EndArcs))
            {
                var d=Math.Abs(Coordinate(c,h)-station);
                var r=c.Diameter*g.Scale/2;
                var mid=Coordinate(c,!h);
                if((WitnessNear(d,0) || WitnessNear(d,r)) && At(mid-r,mid+r)) return false;
            }
            if(g.Vertices.Any(v=>WitnessNear(Coordinate(v,h),station) && At(Coordinate(v,!h),Coordinate(v,!h))) ||
                g.Arcs.Any(a=>WitnessNear(a.Start[i],station) && At(a.Start[j],a.Start[j]) ||
                    WitnessNear(a.End[i],station) && At(a.End[j],a.End[j]) ||
                    WitnessNear(a.Center[i],station) && At(a.Center[j],a.Center[j]))) return false;
        }
        return found && !(g.AxisStation[i] is double center && WitnessNear(center,station)) &&
            !HasFullAxis(g.View,!h,station);
    }

    private bool UnresolvedSpan(ViewGeometry g,LinearSpan span) =>
        MissingWitnessOrigin(g,span,span.Start) | MissingWitnessOrigin(g,span,span.End);

    private readonly HashSet<string> repairedStations=new(StringComparer.Ordinal);

    private void RestoreAxialWitnesses(ViewGeometry[] views,List<string> findings,List<Func<IView,bool>> tapDepths)
    {
        var pending=new List<(ViewGeometry Source,LinearSpan Span)>();
        foreach(var g in views.Where(v=>v.Scale>0 && v.View.GetSection()==null && v.View.GetDetail()==null))
        foreach(var span in ReadLinearSpans(g.View,Dimensions(g.View).ToArray()))
        {
            if(replaceableChamferParameters.ContainsKey(span.Annotation) ||
                !UnresolvedSpan(g,span) || !PlainLinearCandidate(span.Dimension)) continue;
            pending.Add((g,span));
            PluginDiagnosticLog.Record("D141 未核实界线",g.View.GetName2()+" · "+Millimetres(span.CapturedSpan));
        }
        if(pending.Count==0) return;
        bool Move(ViewGeometry source,LinearSpan span,ViewGeometry target,bool section)
        {
            var from=Frame(source.View);
            var to=Frame(target.View);
            if(from.Set==null || !ReferenceEquals(from.Set,to.Set)) return false;
            if(!DrawingAnnotationRules.ProjectLinearStations(from.Matrix,to.Matrix,span.Horizontal?0:1,
                span.Start,span.End,out var i,out var a,out var b) ||
                !EquivalentValue(Math.Abs(b-a)/target.Scale,span.CapturedSpan)) return false;
            var h=i==0;
            // 轴向端面即使在图面只表现为圆边或断开的实线，仍可用真实平面的交线定位。
            bool IsEndFace(IFace2 face) => face.GetSurface() is ISurface surface && surface.IsPlane() &&
                face.Normal is double[] n && DrawingAnnotationRules.TrueShape(n[0]*to.Matrix[i]+n[1]*to.Matrix[i+3]+n[2]*to.Matrix[i+6]);
            IEnumerable<IEdge> EndEdges(double at) => target.Lines
                .Where(e=>e.Entity is IEdge && e.Aligned(!h) && WitnessNear(e.Start[i],at))
                .OrderByDescending(e=>e.Length).Select(e=>(IEdge)e.Entity)
                .Concat(target.Rims.Concat(target.EndArcs).Where(r=>WitnessNear(Coordinate(r,h),at) &&
                    r.Axis?.Length>=6 && DrawingAnnotationRules.TrueShape(r.Axis[3]*to.Matrix[i]+
                        r.Axis[4]*to.Matrix[i+3]+r.Axis[5]*to.Matrix[i+6])).Select(r=>r.Entity).OfType<IEdge>())
                .Distinct().Where(e=>AdjacentFaces(e).Any(IsEndFace));
            var firstEnd=EndEdges(a).FirstOrDefault();
            var lastEnd=firstEnd==null?null:EndEdges(b).FirstOrDefault(e=>!Equals(e,firstEnd) && Equals(e.GetBody(),firstEnd.GetBody()));
            object Support(double station)

            {
                var edge=target.Lines.Where(e=>e.Aligned(!h) && WitnessNear(e.Start[i],station))
                    .OrderByDescending(e=>e.Length).FirstOrDefault();
                if(source==target)
                {
                    // 原图重关联只选可证的单一实体站位，不使用相邻或恰好投影重叠的孔。
                    if(edge.Entity!=null && !target.Circles.Any(c=>WitnessNear(Coordinate(c,h),station))) return edge.Entity;
                    var coaxial=target.Rims.Concat(target.EndArcs).Where(c=>WitnessNear(Coordinate(c,h),station) &&
                        c.Axis!=null && Math.Abs(c.Axis[3]*to.Matrix[i]+c.Axis[4]*to.Matrix[3+i]+c.Axis[5]*to.Matrix[6+i])>.999)
                        .OrderByDescending(c=>c.Diameter).ToArray();
                    if(coaxial.Length>0 && coaxial.All(c=>SameAxis(c.Axis,coaxial[0].Axis))) return coaxial[0].Entity;
                    return null;
                }
                if(section && edge.Entity!=null) return edge.Entity;
                if(edge.Entity is IEdge real)
                    return real.GetStartVertex() as IVertex ?? edge.Entity;
                var vertex=target.Vertices.FirstOrDefault(v=>WitnessNear(Coordinate(v,h),station));
                if(vertex.Entity is IVertex) return vertex.Entity;
                var rim=target.Rims.Where(c=>WitnessNear(Coordinate(c,h),station) && c.Axis!=null &&
                    Math.Abs(c.Axis[3]*to.Matrix[i]+c.Axis[4]*to.Matrix[3+i]+c.Axis[5]*to.Matrix[6+i])>.999)
                    .OrderByDescending(c=>c.Diameter).FirstOrDefault();
                if(rim.Entity is IEdge circle)
                    return circle.GetStartVertex() as IVertex ?? rim.Entity;
                if(section) return null;
                // D191 含倒角的铣平线端点可能只在侧向实线末端投影，不能用相邻孔位代替。
                if(target.EndArcs.Count>0 && ProfileStation(target,h,station,true) is Anchor end &&
                    end.Entity is IVertex actual) return actual;
                var holes=target.Circles.Where(c=>WitnessNear(Coordinate(c,h),station) &&
                    target.InternalCircle(c)).Take(2).ToArray();
                return holes.Length==1?holes[0].Entity:null;
            }
            // 同一条可见直边恰好跨越原模型两站时，优先复制关联尺寸。不得借用附近的平行边。
            if(target!=source && !section && target.Lines.Any(e=>e.Entity is IEdge && e.Aligned(h) &&
                DrawingAnnotationRules.SameLinearExtent(e.Start[i],e.End[i],a,b,DrawingAnnotationRules.StationTolerance*target.Scale)) &&
                CopyShoulder(target,source.View,span,h,Math.Min(a,b),Math.Max(a,b),1)) return true;
            var x=lastEnd!=null?firstEnd:Support(a);
            var y=lastEnd!=null?lastEnd:Support(b);
            if(target!=source && !section && target.Circles.Any(c=>(ReferenceEquals(x,c.Entity) || ReferenceEquals(y,c.Entity)) &&
                target.InternalCircle(c)) && x!=null && y!=null &&
                CopyShoulder(target,source.View,span,h,Math.Min(a,b),Math.Max(a,b),1)) return true;
            if(x==null || y==null || ReferenceEquals(x,y)) return false;
            bool Valid(IDisplayDimension d)
            {
                if(!d.ShowDimensionValue || d.GetOverride() || d.GetAnnotation() is not IAnnotation an ||
                    an.IsDangling() || an.GetAttachedEntities3() is not object[] refs) return false;
                if(refs.Contains(x) && refs.Contains(y)) return true;
                bool Associated(IEdge edge,object reference) => Equals(edge,reference) ||
                    reference is IVertex v && (Equals(edge.GetStartVertex(),v) || Equals(edge.GetEndVertex(),v)) ||
                    reference is IFace2 face && IsEndFace(face) && AdjacentFaces(edge).Contains(face);
                if(lastEnd!=null && refs.Length==2 &&
                    ((Associated(firstEnd,refs[0]) && Associated(lastEnd,refs[1])) ||
                     (Associated(firstEnd,refs[1]) && Associated(lastEnd,refs[0])))) return true;
                return refs.Length==2 && target.Circles.Any(c=>(ReferenceEquals(x,c.Entity) && refs.Contains(y) ||
                    ReferenceEquals(y,c.Entity) && refs.Contains(x)) && HasHoleReference(d,c,target));
            }
            // 待清理的旧标注不能作为已验证的替代项，否则双方都可能被隐藏。
            void Remember(IDisplayDimension display)
            {
                var name=display.GetNameForSelection();
                if(!string.IsNullOrEmpty(name)) repairedStations.Add(name);
            }
            if(!MatchingLinearDimensions(target,h,Math.Min(a,b),Math.Max(a,b),WitnessTolerance)
                .Any(d=>!pending.Any(p=>p.Source==target && Equals(p.Span.Dimension,d)) && Valid(d)) &&
                !AddLinear(target,x,y,span.CapturedSpan,h,Offset,fromDatum:true,midpoint:(a+b)/2,verify:Valid,accepted:Remember) &&
                !AddLinear(target,y,x,span.CapturedSpan,h,-Offset,fromDatum:true,midpoint:(a+b)/2,verify:Valid,accepted:Remember)) return false;
            PluginDiagnosticLog.Record("D144 实体定位",from.Name+" → "+to.Name+" · "+Millimetres(span.CapturedSpan));
            return true;
        }
        foreach(var item in pending.OrderByDescending(p=>p.Source!=views[0]).ToArray())
        {
            if(!pending.Contains(item)) continue;
            // 同视图能以真实端面重建时不跨图来回交换。确认两端为实体后才撤原标。
            var target=!Auxiliary(item.Source.View) && !item.Source.LinkedLocations &&
                Move(item.Source,item.Span,item.Source,false) ? item.Source :
                views.FirstOrDefault(g=>g!=item.Source && !Auxiliary(g.View) && Move(item.Source,item.Span,g,false));
            if(target==null) continue;
            HideDimension(item.Span.Dimension);
            pending.Remove(item);
        }
        foreach(var parent in views)
        {
            if(pending.Count==0) break;
            if(FindMainCircle(parent) is not Anchor center || !CylinderRim(center)) continue;
            var opening=parent.Circles.Where(c=>SameAxis(c.Axis,center.Axis) && parent.InternalCircle(c))
                .OrderByDescending(c=>c.Diameter).FirstOrDefault();
            if(opening.Entity==null) continue;
            var axial=pending.Where(t=>{
                var m=Frame(t.Source.View).Matrix;
                var i=t.Span.Horizontal?0:1;
                return m!=null && Math.Abs(opening.Axis[3]*m[i]+opening.Axis[4]*m[i+3]+opening.Axis[5]*m[i+6])>.999;
            }).ToArray();
            if(axial.Length==0) continue;
            var verified=new List<(ViewGeometry Source,LinearSpan Span)>();
            IView retained=null;
            if(!TryPartialSection(parent,opening,cut=>{
                retained=cut.View;
                verified.Clear();
                foreach(var item in axial)
                    if(Move(item.Source,item.Span,cut,true)) verified.Add(item);
                return verified.Count>0;
            },longitudinal:true)) continue;
            tapDepths.RemoveAll(resolve=>resolve(retained));
            foreach(var item in verified)
            {
                HideDimension(item.Span.Dimension);
                pending.Remove(item);
            }
        }
        foreach(var item in pending)
            findings.Add(item.Source.View.GetName2()+" · D146 "+Millimetres(item.Span.CapturedSpan)+" 未核实两端实体，请复核原设计和定位。");
    }

    private bool UnsupportedSketchSpan(IView view, DrawingBounds body, LinearSpan span)
    {
        var first = UnsupportedStation(view,body,span.Horizontal,span.Start);
        var last = UnsupportedStation(view,body,span.Horizontal,span.End);
        if (witnessEdges.TryGetValue(view,out var projected))
        {
            var axis = span.Horizontal ? 0 : 1;
            var geometry = witnessGeometry[view];
            var center = geometry.AxisStation[axis];
            var mid = center ?? (span.Horizontal ? (body.Left+body.Right)/2 : (body.Bottom+body.Top)/2);
            // 轮廓中途的建模中心点（例如侧面铣平的半高）不构成实线。
            // 必须有与界线相接的可见线段，且其两端实际形成对应台肩，才能作此判断。
            bool EmptyMiddle(double station)
            {
                var cross=1-axis;
                if (!projected.Any(e=>e.Aligned(span.Horizontal) &&
                    DrawingAnnotationRules.UnsupportedMidpoint(station,e.Start[axis],e.End[axis],EntityTolerance,false) &&
                    span.WitnessLines.Any(line=>{
                        var p=line.Length-6;
                        return Math.Abs(line[p+axis]-station)<=EntityTolerance &&
                            Math.Abs(line[p+3+axis]-station)<=EntityTolerance &&
                            DrawingAnnotationRules.WitnessReachesEdge(station,station,line[p+cross],line[p+cross+3],
                                e.Start[cross],e.Start[cross],WitnessGap());
                    }))) return false;
                return !projected.Any(e=>WitnessNear(e.Start[axis],station) || WitnessNear(e.End[axis],station)) &&
                    !geometry.Circles.Any(c=>WitnessNear(Coordinate(c,span.Horizontal),station) ||
                        WitnessNear(Math.Abs(Coordinate(c,span.Horizontal)-station),c.Diameter*geometry.Scale/2)) &&
                    !geometry.Arcs.Any(a=>WitnessNear(a.Start[axis],station) || WitnessNear(a.End[axis],station) ||
                        WitnessNear(a.Center[axis],station)) &&
                    !(center.HasValue && WitnessNear(center.Value,station)) && !HasFullAxis(view,!span.Horizontal,station);
            }
            if ((EmptyMiddle(span.Start) || EmptyMiddle(span.End)) && PlainLinearCandidate(span.Dimension) &&
                (span.Annotation.GetAttachedEntityCount3()==0 || ContourReferences(span.Annotation))) return true;
            bool AxisOnly(double station) => Math.Abs(station-mid)<EntityTolerance &&
                !projected.Any(e=>e.Aligned(!span.Horizontal) && Math.Abs(e.Start[axis]-station)<EntityTolerance) &&
                !geometry.Circles.Any(c=>Math.Abs(Coordinate(c,span.Horizontal)-station)<EntityTolerance) &&
                (center.HasValue || HasFullAxis(view,!span.Horizontal,station));
            if ((first || last || WitnessNear(span.Start,mid) || WitnessNear(span.End,mid)) &&
                span.Annotation.GetAttachedEntityCount3()==0)
            {
                var feature=DisplayFeature(view,span.Dimension);
                var owner=feature?.GetTypeName2();
                if (owner=="ICE") owner=feature.GetTypeName();
                if (owner is "Cut" or "CutThin" &&
                    DrawingAnnotationRules.UnsupportedCut(PlainLinearCandidate(span.Dimension),false,
                        !AxisOnly(span.Start) && !(first && last),!AxisOnly(span.End) && !(first && last))) return true;
            }
        }
        if (!first && !last) return false;
        if (!PlainModelSketch(view,span.Dimension)) return false;
        // 局部直边可能仅有一段孤立投影。复用本轮读取的界线两端，不再访问原生图形。
        bool AtEndpoint(double station)
        {
            if (!witnessEdges.TryGetValue(view,out var edges)) return false;
            var axis=span.Horizontal ? 0 : 1;
            bool Matches(double[] point) => span.WitnessLines.Any(line =>
            {
                var i=line.Length-6;
                if (Math.Abs(line[i+axis]-station)>EntityTolerance ||
                    Math.Abs(line[i+axis+3]-station)>EntityTolerance) return false;
                bool Contact(int p) => DrawingAnnotationRules.WitnessAtEndpoint(station,line[p+1-axis],
                    point[axis],point[1-axis],WitnessTolerance);
                return Contact(i) || Contact(i+3);
            });
            return edges.Any(e=>e.Aligned(span.Horizontal) && (Matches(e.Start) || Matches(e.End)));
        }
        first = first && !AtEndpoint(span.Start) && !HasFullAxis(view,!span.Horizontal,span.Start);
        last = last && !AtEndpoint(span.End) && !HasFullAxis(view,!span.Horizontal,span.End);
        return partialContours.Contains(view) ? first && last : first || last;
    }

    private readonly Dictionary<IView,List<(IEdge Edge,bool Horizontal,bool High,double Low,double End,bool Shoulder,double Level)>> raisedWidths=new();

    private static DrawingBounds StraightProfileBounds(ViewGeometry geometry)
    {
        var xs=geometry.Lines.SelectMany(e=>new[]{e.Start[0],e.End[0]}).ToArray();
        var ys=geometry.Lines.SelectMany(e=>new[]{e.Start[1],e.End[1]}).ToArray();
        return xs.Length==0?default:new DrawingBounds(xs.Min(),ys.Min(),xs.Max(),ys.Max());
    }

    private void CaptureRaisedProfile(ViewGeometry geometry)
    {
        if (audit != null) CheckRadiusTips(geometry);
        var body = geometry.Bounds.Inset(viewBorder);
        if (!body.Valid || geometry.Scale <= 0 ||
            audit == null && geometry.View.ReferencedDocument is not IPartDoc) return;
        if (geometry.Lines.Count > 150)
        {
            // 复杂轮廓不推断凸台，仍复用已读取的投影边核对尺寸界线。
            witnessEdges[geometry.View] = geometry.Lines.ToArray();
            witnessGeometry[geometry.View] = geometry;
            return;
        }
        CaptureContourStations(geometry,body);
        var widths=raisedWidths[geometry.View]=new();
        // 视图外框的系统留白和斜边过渡会使反推边界偏离真实端点。
        // 双肩要求对照直边真实极值，仍以可见共线实体证明连续台肩。
        var profile=StraightProfileBounds(geometry);
        if(profile.Valid) body=profile;
        foreach(var along in new[]{true,false})
        foreach(var high in new[]{true,false})
        {
            // 统一映射到上侧。测量轴不反向，仍用原模型边的两个真实顶点标注。
            if(FindRaisedEdge(geometry,body,along,high) is not { } match || match.Edge.Entity is not IEdge edge) continue;
            var low=Math.Min(match.Edge.Start[0],match.Edge.End[0]);
            var end=Math.Max(match.Edge.Start[0],match.Edge.End[0]);
            widths.Add((edge,along,high,low,end,match.Shoulder,match.Level));
        }
    }

    private (ProjectedEdge Edge,bool Shoulder,double Level)? FindRaisedEdge(ViewGeometry geometry,DrawingBounds original,bool along,bool high)
    {
        var sign=high?1:-1;
        double[] Map(double[] pt)=>new[]{pt[along?0:1],sign*pt[along?1:0]};
        var lo=along?original.Bottom:original.Left;
        var hi=along?original.Top:original.Right;
        var body=new DrawingBounds(along?original.Left:original.Bottom,high?lo:-hi,
            along?original.Right:original.Top,high?hi:-lo);
        var edges=geometry.Lines.Select(e=>new ProjectedEdge(e.Entity,Map(e.Start),Map(e.End))).ToArray();
        (ProjectedEdge Edge,bool Shoulder,double Level)? fallback=null;
        var tolerance = DrawingAnnotationRules.StationTolerance * geometry.Scale;
        var flanks = edges.Where(line => line.Aligned(horizontal:false) && line.Length > EntityTolerance).ToArray();
        var horizontal = edges.Where(line => line.Aligned(horizontal:true) && line.Length > EntityTolerance).ToArray();
        // 圆角切线和换面会把同侧立边切成几段。只合并连续共线的真实边，不能跨过凹槽。
        double BaseOf(ProjectedEdge flank)
        {
            var level=Math.Min(flank.Start[1],flank.End[1]);
            foreach(var part in flanks.Where(f=>Math.Abs(f.Start[0]-flank.Start[0])<=tolerance && Math.Abs(f.End[0]-flank.Start[0])<=tolerance)
                .OrderByDescending(f=>Math.Max(f.Start[1],f.End[1])))
            {
                if(Math.Max(part.Start[1],part.End[1])<level-tolerance) break;
                level=Math.Min(level,Math.Min(part.Start[1],part.End[1]));
            }
            return level;
        }
        foreach (var edge in horizontal.OrderByDescending(line=>line.Start[1]))
        {
            var left = Math.Min(edge.Start[0],edge.End[0]);
            var right = Math.Max(edge.Start[0],edge.End[0]);
            if (!DrawingAnnotationRules.CenteredFeatureSpan(body.Left,body.Right,left,right,tolerance)) continue;
            var atEnvelope=WitnessNear(edge.Start[1],body.Top);
            // 上部转角为圆角时，真形凸台的整条横边可能位于可见轮廓内。
            // 这类候选必须直接连接两侧立边，并由下方连续双肩证实。
            if (ChamferNetWidth(geometry,original,along,left,right)) continue;
            var first = flanks.Where(f=>Close(f.Start[0],left) && edge.Touches(f)).OrderByDescending(f=>f.Length).FirstOrDefault();
            var last = flanks.Where(f=>Close(f.Start[0],right) && edge.Touches(f)).OrderByDescending(f=>f.Length).FirstOrDefault();
            if (first.Entity == null || last.Entity == null)
            {
                if(!atEnvelope) continue;
                // 顶边与立边之间可能投影为圆角。只承认下方具有真实双侧台肩且无中间转折的同宽实体。
                var l=flanks.Where(f=>Close(f.Start[0],left)).OrderBy(f=>Math.Min(f.Start[1],f.End[1])).FirstOrDefault();
                var r=flanks.Where(f=>Close(f.Start[0],right)).OrderBy(f=>Math.Min(f.Start[1],f.End[1])).FirstOrDefault();
                if(l.Entity==null || r.Entity==null) continue;
                var y=BaseOf(l);
                if(Math.Abs(y-BaseOf(r))>tolerance || y<=body.Bottom+EntityTolerance ||
                    Math.Abs(Math.Max(l.Start[1],l.End[1])-Math.Max(r.Start[1],r.End[1]))>tolerance ||
                    horizontal.Any(h=>h.Start[1]>y+tolerance && h.Start[1]<body.Top-tolerance &&
                        (Close(h.Start[0],left) || Close(h.End[0],right) || Close(h.End[0],left) || Close(h.Start[0],right)))) continue;
                first=l;
                last=r;
            }
            var level = BaseOf(first);
            var sameHeight=level>body.Bottom+EntityTolerance && edge.Start[1]-level>EntityTolerance &&
                Math.Abs(level-BaseOf(last))<=tolerance;
            if(sameHeight)
            {
                var shoulder=horizontal.Where(h=>Math.Abs(h.Start[1]-level)<=tolerance && Math.Abs(h.End[1]-level)<=tolerance)
                    .Select(h=>(h.Start[0],h.End[0])).ToArray();
                if(DrawingAnnotationRules.ContinuousShoulder(body.Left,left,tolerance,shoulder) &&
                    DrawingAnnotationRules.ContinuousShoulder(body.Right,right,tolerance,shoulder))
                {
                    if(along && high) raisedProfiles[geometry.View]=(left,right,level);
                    PluginDiagnosticLog.Record("对称凸台",geometry.View.GetName2()+" · 同高实边 "+shoulder.Length+
                        " · 全宽 "+Millimetres((right-left)/geometry.Scale));
                    return (edge,true,sign*level);
                }
            }
            if(along && high && atEnvelope) fallback??=(edge,false,sign*level);
        }
        return fallback;
    }

    private bool RaisedWidthEvidence(IAnnotation note)
    {
        if(note==null || (audit?.Dangling(note)??note.IsDangling()) ||
            note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return false;
        var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[];
        return refs?.Length==2 && refs.All(r=>r is IVertex || r is IFace2 f && (f.GetSurface() as ISurface)?.IsPlane()==true || r is IEdge e && e.GetCurve() is ICurve c && c.IsLine());
    }

    // 仅台肩实边上的两端可证明普通退距，同站位的其他槽、台阶不能一并撤掉。
    private bool ShoulderReferences(ViewGeometry g,IAnnotation note,bool horizontal,double level,
        double low,double high,double tolerance)
    {
        if(!RaisedWidthEvidence(note)) return false;
        var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[];
        return ShoulderReferences(g,refs,horizontal,level,low,high,tolerance);
    }

    private bool ShoulderReferences(ViewGeometry g,object[] refs,bool horizontal,double level,
        double low,double high,double tolerance)
    {
        var axis=horizontal?0:1;
        bool At(object entity,double station)
        {
            bool AtPoint(double[] p)=>p!=null && Math.Abs(p[axis]-station)<=tolerance &&
                Math.Abs(p[1-axis]-level)<=tolerance;
            entity=ModelEntity(g.View,entity);
            var boundary=g.Lines.Where(l=>l.Aligned(!horizontal) && (AtPoint(l.Start) || AtPoint(l.End))).ToArray();
            if(entity is IVertex vertex && vertex.GetPoint() is double[] point &&
                g.View.ModelToViewTransform?.ArrayData is double[] matrix)
            {
                if(AtPoint(DrawingAnnotationRules.ProjectPoint(point,matrix))) return true;
                return boundary.Any(l=>l.Entity is IEdge edge &&
                    (SameViewEntity(g.View,edge.GetStartVertex(),vertex) || SameViewEntity(g.View,edge.GetEndVertex(),vertex)));
            }
            return boundary.Any(l=>SameViewEntity(g.View,l.Entity,entity) || entity is IFace2 f &&
                AdjacentFaces(l.Entity).Any(adj=>SameViewEntity(g.View,adj,f)));
        }
        return refs?.Length==2 && (At(refs[0],low) && At(refs[1],high) ||
            At(refs[1],low) && At(refs[0],high));
    }

    private bool CoveredShoulderDistance(ViewGeometry g,object first,object second,double expected,bool horizontal)
    {
        if(!raisedWidths.TryGetValue(g.View,out var widths) || !widths.Any(w=>w.Shoulder && w.Horizontal==horizontal)) return false;
        var body=StraightProfileBounds(g);
        var low=horizontal?body.Left:body.Bottom;
        var high=horizontal?body.Right:body.Top;
        var tol=DrawingAnnotationRules.StationTolerance*g.Scale;
        foreach(var p in widths.Where(w=>w.Shoulder && w.Horizontal==horizontal &&
            Math.Abs((w.Low-low)-(high-w.End))<=tol && Math.Abs(expected*g.Scale-(w.Low-low))<=tol))
        {
            var refs=new[]{first,second};
            if(!ShoulderReferences(g,refs,horizontal,p.Level,low,p.Low,tol) &&
                !ShoulderReferences(g,refs,horizontal,p.Level,p.End,high,tol)) continue;
            bool Full(double a,double b)=>MatchingLinearDimensions(g,horizontal,a,b,tol)
                .Any(d=>d.ShowDimensionValue && !d.GetOverride() && RaisedWidthEvidence(d.GetAnnotation() as IAnnotation));
            if(HasFullAxis(g.View,!horizontal,(low+high)/2) && Full(low,high) && Full(p.Low,p.End)) return true;
        }
        return false;
    }

    private bool IsRepresentedShoulder(ViewGeometry g,bool horizontal,ProjectedEdge floor,ProjectedEdge[] walls,
        IEnumerable<LinearSpan> spans)
    {
        if(!raisedWidths.TryGetValue(g.View,out var widths) || widths.Count==0) return false;
        var i=horizontal?0:1;
        var j=1-i;
        var body=StraightProfileBounds(g);
        var lo=horizontal?body.Left:body.Bottom;
        var hi=horizontal?body.Right:body.Top;
        var tol=DrawingAnnotationRules.StationTolerance*g.Scale;
        bool Full(double a,double b)=>spans.Any(s=>s.Horizontal==horizontal &&
            DrawingAnnotationRules.SameLinearExtent(s.Start,s.End,a,b,tol) && RaisedWidthEvidence(s.Annotation));
        if(!body.Valid || !HasFullAxis(g.View,!horizontal,(lo+hi)/2) || !Full(lo,hi)) return false;
        foreach(var p in widths.Where(w=>w.Shoulder && w.Horizontal==horizontal))
        {
            if(Math.Abs(floor.Start[j]-p.Level)>tol || Math.Abs(floor.End[j]-p.Level)>tol ||
                Math.Abs((p.Low-lo)-(hi-p.End))>tol || !Full(p.Low,p.End)) continue;
            // 缺口的两壁向同一侧伸出；同高外肩包含外边及向相反方向伸出的凸台壁或外缘倒角分段。
            var a=Math.Min(floor.Start[i],floor.End[i]); var b=Math.Max(floor.Start[i],floor.End[i]);
            if((a>=lo-tol && b<=p.Low+tol || a>=p.End-tol && b<=hi+tol) &&
                walls.Any(w=>Math.Abs(w.Start[i]-lo)<=tol || Math.Abs(w.Start[i]-hi)<=tol)) return true;
        }
        return false;
    }

    private void ReplaceRaisedProfileHalfWidth(ViewGeometry geometry, List<string> findings)
    {
        CaptureRaisedProfile(geometry);
        if(!raisedWidths.TryGetValue(geometry.View,out var widths)) return;
        var body=StraightProfileBounds(geometry);
        if(!body.Valid) return;
        foreach(var (edge,h,high,low,end,shoulder,level) in widths)
        {
            var mid=h?body.X:body.Y;
            var tol=DrawingAnnotationRules.StationTolerance*geometry.Scale;
            var previous=MatchingLinearDimensions(geometry,h,low,mid,tol)
                .Concat(MatchingLinearDimensions(geometry,h,mid,end,tol))
                .Where(d=>CanReplacePlainDimension(d) && IsVirtualFeatureCenter(d)).ToList();
            if(!shoulder && previous.Count==0) continue;
            var centered=HasFullAxis(geometry.View,!h,mid) ||
                EnsureMirrorDatum(geometry,h,low,end,findings);
            if(shoulder && centered && MatchingLinearDimensions(geometry,h,h?body.Left:body.Bottom,h?body.Right:body.Top,tol)
                .Any(d=>RaisedWidthEvidence(d.GetAnnotation() as IAnnotation)))
                previous.AddRange(MatchingLinearDimensions(geometry,h,h?body.Left:body.Bottom,low,tol)
                    .Concat(MatchingLinearDimensions(geometry,h,end,h?body.Right:body.Top,tol))
                    .Where(d=>CanReplacePlainDimension(d) && d.GetAnnotation() is IAnnotation a &&
                        (ShoulderReferences(geometry,a,h,level,h?body.Left:body.Bottom,low,tol) ||
                         ShoulderReferences(geometry,a,h,level,end,h?body.Right:body.Top,tol))));
            var width=(end-low)/geometry.Scale;
            var present=MatchingLinearDimensions(geometry,h,low,end,tol).Any(d=>!d.GetOverride() &&
                d.ShowDimensionValue && RaisedWidthEvidence(d.GetAnnotation() as IAnnotation));
            if(present || AddRaisedProfileWidth(geometry,edge,h,high,low,end))
            {
                if(centered) foreach(var old in previous.Distinct()) HideDimension(old);
                else findings.Add(geometry.View.GetName2()+" · D103 全宽已标，未核实对称中心线，请核对位置基准。");
            }
            else findings.Add(geometry.View.GetName2()+" · D103 未能核实对称台阶全宽，请核对实体两端。");
        }
    }

    private bool AddRaisedProfileWidth(ViewGeometry geometry,IEdge edge,bool horizontal,bool high,double low,double end)
    {
        if(edge.GetStartVertex() is not IVertex start || edge.GetEndVertex() is not IVertex last) return false;
        return AddLinear(geometry,start,last,(end-low)/geometry.Scale,horizontal,high==horizontal?pitch.First:-pitch.First,
            fromDatum:true,midpoint:(low+end)/2,verify:d=>!d.GetOverride() && d.ShowDimensionValue &&
                RaisedWidthEvidence(d.GetAnnotation() as IAnnotation));
    }

    private static bool ContourReferences(IAnnotation annotation) =>
        annotation?.GetAttachedEntities3() is object[] references && StraightReferences(references);

    private static bool StraightReferences(object[] references) =>
        references.Length > 0 && references.All(reference => reference is IVertex or ISketchLine or ISketchPoint ||
            reference is IEdge edge && edge.GetCurve() is ICurve curve && curve.IsLine());

    private void CheckRaisedWidth(IView view, LinearSpan[] dimensions, string label, List<string> findings)
    {
        if (misplacedRadii.Contains(view)) findings.Add(label + "D167 未核实箭头与可见圆弧的关联，请核对圆角标注。");
        if(insideRadiusText.Contains(view)) findings.Add(label+"D173 半径文字位于轮廓内，请核对向外引出的净空。");
        if(!raisedWidths.TryGetValue(view,out var widths) || !witnessGeometry.TryGetValue(view,out var g)) return;
        var box=StraightProfileBounds(g);
        var tol=DrawingAnnotationRules.StationTolerance*g.Scale;
        foreach(var (_,h,_,low,end,_,level) in widths.Where(w=>w.Shoulder))
        {
            bool Span(LinearSpan d,double a,double b)=>d.Horizontal==h &&
                DrawingAnnotationRules.SameLinearExtent(d.Start,d.End,a,b,tol) &&
                !d.Dimension.GetOverride() && d.Dimension.ShowDimensionValue && RaisedWidthEvidence(d.Annotation);
            if(!dimensions.Any(d=>Span(d,low,end)))
                findings.Add(label+"D103 对称台阶缺少两侧实体间的全宽尺寸 "+Millimetres((end-low)/g.Scale)+"，请复核。");
            else if(!HasFullAxis(view,!h,h?box.X:box.Y))
                findings.Add(label+"D103 请核对台阶对称中心线或独立位置基准。");
            else if(dimensions.Any(d=>(Span(d,h?box.Left:box.Bottom,low) || Span(d,end,h?box.Right:box.Top)) &&
                PlainLinearCandidate(d.Dimension) && ShoulderReferences(g,d.Annotation,h,level,d.Start,d.End,tol)))
                findings.Add(label+"D103 已标对称全宽，仍有普通单侧退距，请复核是否重复。");
        }
    }

    private static bool IsVirtualFeatureCenter(IDisplayDimension dimension)
    {
        if (dimension.GetAnnotation() is not IAnnotation annotation) return false;
        return annotation.GetAttachedEntities3() is object[] attached && StraightReferences(attached) &&
            attached.Any(entity => entity is ISketchPoint or ISketchLine);
    }

    // 同一孔的上、下边距即使尺寸线分列左右，仍需按同一实体孔心判定。
    private IEnumerable<(Anchor Hole,LinearSpan Span,double Origin)> ReverseHoleLocations(ViewGeometry g,
        Anchor[] holes,LinearSpan[] spans,bool horizontal)
    {
        var body=g.Bounds.Inset(g.Border);
        var common=CommonStation(g.View,horizontal);
        if(!body.Valid || !(g.Scale>0) || !common.HasValue && g.AxisStation[horizontal?0:1].HasValue) yield break;
        var low=horizontal?body.Left:body.Bottom;
        var high=horizontal?body.Right:body.Top;
        var origin=DrawingAnnotationRules.LowerDatum(horizontal,body.Left,body.Bottom,common);
        foreach(var s in spans.Where(item=>item.Horizontal==horizontal))
        {
            if(!Close(s.Start,low) && !Close(s.End,high)) continue;
            var center=Close(s.Start,low)?s.End:s.Start;
            var candidates=holes.Where(h=>Close(Coordinate(h,horizontal),center)).ToArray();
            if(candidates.Length==0) continue;
            var value=audit==null?ReadValue(s.Dimension):audit.Span(s.Dimension);
            foreach(var p in candidates)
            {
                if(!DrawingAnnotationRules.OppositeHoleDatum(low,high,origin,Coordinate(p,horizontal),s.Start,s.End,
                    g.Scale,value,EntityTolerance)) continue;
                if(!HasHoleReference(s.Dimension,p,g)) continue;
                yield return (p,s,origin);
                break;
            }
        }
    }

    // 补标之后再次比对本视图最终可见尺寸。只在已有同一基准的孔心尺寸时消除普通反向边距。
    private LinearSpan[] RedundantHoleOffsets(IView view,LinearSpan[] spans)
    {
        if(!witnessGeometry.TryGetValue(view,out var g) || g.Circles.Count==0 || spans.Length<2)
            return Array.Empty<LinearSpan>();
        var holes=InteriorCircles(g,FindMainCircle(g)).Where(p=>g.InternalCircle(p) || CounterboreCircle(g,p) ||
            Profile(g,p)!=null).ToArray();
        var remove=new List<LinearSpan>();
        foreach(var h in new[]{false,true})
        foreach(var item in ReverseHoleLocations(g,holes,spans,h))
        {
            var at=Coordinate(item.Hole,h);
            if(!CanReplacePlainDimension(item.Span.Dimension)) continue;
            if(spans.Any(s=>s.Horizontal==h && s!=item.Span &&
                DrawingAnnotationRules.SameLinearExtent(s.Start,s.End,item.Origin,at,EntityTolerance) &&
                !s.Dimension.GetOverride() && s.Dimension.ShowDimensionValue && HasHoleReference(s.Dimension,item.Hole,g) &&
                DrawingAnnotationRules.LinkedHoleHeight(item.Origin,at,g.Scale,ReadValue(s.Dimension)))) remove.Add(item.Span);
        }
        return remove.ToArray();
    }

    private void AlignHoleLocations(ViewGeometry geometry, List<string> findings)
    {
        var body = geometry.Bounds.Inset(viewBorder);
        if (!body.Valid || geometry.Circles.Count==0 || geometry.Scale<=0) return;
        var holes=InteriorCircles(geometry,FindMainCircle(geometry)).Where(h=>geometry.InternalCircle(h) ||
            CounterboreCircle(geometry,h) || Profile(geometry,h)!=null).ToArray();
        if (holes.Length==0 || geometry.OriginalDimensions.Length==0) return;
        var spans=ReadLinearSpans(geometry.View,geometry.OriginalDimensions);
        foreach (var horizontal in new[] {false,true})
        {
            var known=CommonStation(geometry.View,horizontal);
            if (!known.HasValue && geometry.AxisStation[horizontal ? 0 : 1].HasValue) continue;
            var station=DrawingAnnotationRules.LowerDatum(horizontal,body.Left,body.Bottom,known);
            var i=horizontal ? 0 : 1;
            var reference=geometry.Lines.Where(line=>line.Aligned(!horizontal) && line.Length>EntityTolerance &&
                Close(line.Start[i],station) && Close(line.End[i],station)).ToArray();
            var reverse=ReverseHoleLocations(geometry,holes,spans,horizontal).ToArray();
            foreach(var group in reverse.GroupBy(item=>item.Hole.Entity))
            {
                var hole=group.First().Hole;
                var target=Coordinate(hole,horizontal);
                var previous=group.Select(item=>item.Span.Dimension).Where(CanReplacePlainDimension).Distinct().ToArray();
                if(previous.Length<group.Count() || reference.Length==0)
                    findings.Add(geometry.View.GetName2()+" · "+DrawingAnnotationRules.OppositeDatumFinding);
                if(reference.Length==0) continue;
                if (previous.Length==0) continue;
                var vertex=geometry.Vertices.Where(v=>reference.Any(line=>ProjectedEdge.SamePoint(line.Start,new[]{v.X,v.Y}) ||
                    ProjectedEdge.SamePoint(line.End,new[]{v.X,v.Y})))
                    .OrderBy(v=>Math.Abs(Coordinate(hole,!horizontal)-Coordinate(v,!horizontal))).FirstOrDefault();
                var edge=reference.OrderByDescending(e=>e.Length).First();
                var from=edge.Start[i];
                var length=Math.Abs(target-from)/geometry.Scale;
                bool Measure(object basis) => basis!=null && AddLinear(geometry,basis,hole.Entity,length,horizontal,Offset*2,
                    fromDatum:true,verify:d=>d.GetAnnotation() is IAnnotation a && a.GetAttachedEntityCount3()==2 &&
                        DrawingAnnotationRules.LinkedHoleHeight(from,target,geometry.Scale,ReadValue(d)) &&
                        HasHoleReference(d,hole,geometry));
                if (length>EntityTolerance && (MatchingLinearDimensions(geometry,horizontal,from,target)
                    .Any(d=>!d.GetOverride() && DrawingAnnotationRules.LinkedHoleHeight(from,target,geometry.Scale,ReadValue(d)) &&
                        HasHoleReference(d,hole,geometry)) || Measure(edge.Entity) || Measure(vertex.Entity)))
                {
                    RememberStation(geometry.View,horizontal,from);
                    geometry.Located.Add((horizontal,StationKey(geometry,hole,horizontal)));
                    foreach (var d in previous) HideDimension(d);
                }
                else findings.Add(geometry.View.GetName2()+" · 孔中心至公共基准的定位尺寸需人工复核。");
            }
        }
    }

    // 同一视图内多个孔共享一次解析，跨视图、重建或复开不保留 COM 实体。
    private double[] SketchPosition(ViewGeometry geometry,ISketchPoint point)
    {
        if(point.GetSketch() is not ISketch sketch ||
            sketch.ModelToSketchTransform?.Inverse() is not MathTransform toModel) return null;
        var projected=Project(new[]{point.X,point.Y,point.Z},null,toModel);
        // 视图草图的逆变换已在图页坐标内，只对模型草图再做一次视图投影。
        return Equals(sketch,geometry.View.GetSketch()) ? projected :
            Project(projected,null,geometry.View.ModelToViewTransform);
    }

    private bool HasHoleReference(IDisplayDimension dimension, Anchor hole, ViewGeometry geometry)
    {
        if (!geometry.HoleReferences.TryGetValue(dimension,out var references))
        {
            var a=audit==null ? dimension.GetAnnotation() as IAnnotation : audit.Annotation(dimension);
            var native=a==null ? Array.Empty<object>() : audit?.Attached(a) ?? a.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
            references = native.Select(entity =>
            {
                if ((entity as IEdge)?.GetCurve() is ICurve curve && curve.IsCircle() &&
                    curve.CircleParams is double[] axis && axis.Length >= 7) return new Anchor(entity,0,0,0,axis);
                if (SketchCircleReference(entity) is double[] circle) return new Anchor(entity,0,0,0,circle);
                double[] center = null;
                if (entity is ICenterMark mark) center = mark.GetPosition(0) as double[];
                else if (entity is ISketchPoint point)
                {
                    center=SketchPosition(geometry,point);
                }
                return center?.Length >= 2 ? new Anchor(entity,center[0],center[1]) :
                    new Anchor(entity,double.NaN,double.NaN);
            }).ToArray();
            geometry.HoleReferences.Add(dimension,references);
        }
        if(hole.Entity!=null && references.Any(r=>Equals(r.Entity,hole.Entity))) return true;
        var coincident=references.Any(r=>r.Axis!=null ? SameAxis(hole.Axis,r.Axis) :
            DrawingAnnotationRules.DatumStation(r.X,hole.X,geometry.Scale) &&
            DrawingAnnotationRules.DatumStation(r.Y,hole.Y,geometry.Scale));
        if(!coincident) return false;
        // 草图点、中心标记及同轴附件在多层孔口重合时不可单独证明加工面。
        return !geometry.Circles.Any(p=>!Equals(p.Entity,hole.Entity) &&
            DrawingAnnotationRules.DatumStation(p.X,hole.X,geometry.Scale) &&
            DrawingAnnotationRules.DatumStation(p.Y,hole.Y,geometry.Scale) &&
            !Equals(StationOwner(geometry,p),StationOwner(geometry,hole)));
    }

    private readonly HashSet<IView> misplacedRadii = new();

    // GetArrowHeadAtIndex2 前三项为实际箭尖。限于正对视图的圆弧，既核半径也核修剪后的角域，
    // 不把圆的延长段当成可见圆角。没有显示数据时保留原标，不能按文字位置推测箭尖。
    private static bool? RadiusTipFits(IDisplayDimension dimension, ProjectedArc[] arcs)
    {
        if (arcs.Length == 0 || dimension.GetDisplayData() is not IDisplayData data ||
            data.GetArrowHeadCount() != 1 || data.GetArrowHeadAtIndex2(0) is not double[] tip || tip.Length < 3) return null;
        foreach (var arc in arcs)
        {
            var ux = arc.Midpoint[0] - arc.Center[0];
            var uy = arc.Midpoint[1] - arc.Center[1];
            var radius = Math.Sqrt(ux*ux + uy*uy);
            var vx = tip[0] - arc.Center[0];
            var vy = tip[1] - arc.Center[1];
            var distance = Math.Sqrt(vx*vx + vy*vy);
            if (!(radius > EntityTolerance && arc.Sweep > 0 && distance > 0)) continue;
            if (DrawingAnnotationRules.TipOnArc(radius,distance,(vx*ux+vy*uy)/(radius*distance),arc.Sweep,EntityTolerance))
                return true;
        }
        return false;
    }

    private ProjectedArc[] LinkedRadii(IDisplayDimension dimension, IAnnotation annotation, ProjectedArc[] related)
    {
        var refs = annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
        var direct = related.Where(arc => refs.Contains(arc.Edge)).ToArray();
        if (direct.Length > 0 || refs.Length != 1 || refs[0] is not ISketchArc) return direct;
        // 普通导入半径有时关联到模型草图弧。复用同轴、同半径和同中心的原生引用核对。
        return related.Where(arc => arc.Edge.GetCurve() is ICurve curve &&
            curve.CircleParams is double[] axis && axis.Length >= 7 &&
            RefersToHole(dimension,new[] {new Anchor(arc.Edge,arc.Center[0],arc.Center[1],arc.Radius*2,axis)}))
            .Take(2).ToArray();
    }

    private readonly HashSet<IView> insideRadiusText=new();
    // D174 仅在同一张图的本次只读核对中登记通过核实的圆角壁。
    private readonly Dictionary<IFace2,IDisplayDimension> groupedFilletWalls=new();

    private void ReviewFilletQuantity(ViewGeometry[] views,List<string> findings)
    {
        groupedFilletWalls.Clear();
        try
        {
            foreach(var scope in views.Where(g=>g.Arcs.Count!=0 && g.View.ReferencedDocument is IPartDoc &&
                !string.IsNullOrWhiteSpace(g.View.ReferencedConfiguration))
                .GroupBy(g=>(g.View.ReferencedDocument,g.View.ReferencedConfiguration)))
                ReviewFilletScope(scope,findings);
        }
        catch(COMException error)
        {
            RecordNativeAnnotation("圆角数量",views.First().View,error);
            findings.Add("D174 圆角数量或原生引用未能完整核实，请复核。");
        }
    }

    private void ReviewFilletScope(IEnumerable<ViewGeometry> views,List<string> findings)
    {
        var features=new List<(ViewGeometry G,ProjectedArc Arc,IFeature Feature,IFace2 Plane,IFace2 Wall)>();
        var linked=new List<(ViewGeometry G,IDisplayDimension D,IAnnotation Note,object[] Refs)>();
        foreach(var g in views)
        {
            stop.ThrowIfCancellationRequested();
            foreach(var arc in g.Arcs.Where(a=>a.TrueShape && a.FaceOn && a.Sweep>0 && a.Sweep<Math.PI-1e-6))
            {
                var faces=AdjacentFaces(arc.Edge).ToArray();
                var plane=faces.FirstOrDefault(f=>IsPerpendicularPlane(f,arc.Rim.Axis));
                var wall=faces.FirstOrDefault(f=>f.GetSurface() is ISurface surf && surf.IsCylinder() &&
                    surf.CylinderParams is double[] axis && SameAxis(axis,arc.Rim.Axis) && EquivalentValue(axis[6],arc.Radius));
                if(plane==null || wall?.GetFeature() is not IFeature feature ||
                    feature.GetTypeName2().IndexOf("Fillet",StringComparison.OrdinalIgnoreCase)<0) continue;
                features.Add((g,arc,feature,plane,wall));
            }
            if(!features.Any(f=>f.G==g)) continue;
            foreach(var d in audit==null ? Dimensions(g.View).ToArray() : g.OriginalDimensions)
            {
                if((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swRadialDimension) continue;
                var a=audit?.Annotation(d)??d.GetAnnotation() as IAnnotation;
                if(a==null || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    (audit?.Dangling(a)??a.IsDangling())) continue;
                var refs=audit?.Attached(a)??a.GetAttachedEntities3() as object[];
                if(refs?.Length>0) linked.Add((g,d,a,refs));
            }
        }
        foreach(var feature in features.GroupBy(f=>f.Feature))
        {
            foreach(var members in DrawingAnnotationRules.FilletGroups(feature,f=>f.Plane,f=>f.Wall))
            {
                var walls=members.Select(m=>m.Wall).Distinct().ToArray();
                var dims=linked.Where(d=>members.Any(m=>m.G==d.G && d.Refs.Contains(m.Arc.Edge))).ToArray();
                var count=walls.Length;
                var radius=members[0].Arc.Radius;
                if(dims.Length==0 || count==1 && dims.Length==1 ||
                    members.Any(m=>!EquivalentValue(m.Arc.Radius,radius))) continue;
                var representative=dims.Select(d=>
                {
                    var arcs=members.Where(m=>m.G==d.G && d.Refs.Contains(m.Arc.Edge)).Select(m=>m.Arc).ToArray();
                    var pos=(audit?.Position(d.D)??d.Note.GetPosition()) as double[];
                    var clear=pos?.Length>=2 && !d.G.Bounds.Inset(d.G.Border).Contains(pos[0],pos[1]);
                    var distance=clear?arcs.Min(a=>Math.Pow(pos[0]-a.Midpoint[0],2)+Math.Pow(pos[1]-a.Midpoint[1],2)):double.MaxValue;
                    var valid=d.Refs.Length==1 && !d.D.GetOverride() && d.D.ShowDimensionValue &&
                        EquivalentValue(audit?.Value(d.D)??ReadValue(d.D),radius) && RadiusTipFits(d.D,arcs)==true;
                    return (d,arcs,clear,distance,valid);
                }).OrderByDescending(x=>x.valid).ThenByDescending(x=>x.clear).ThenBy(x=>x.distance).First();
                var keeper=representative.d.D;
                var note=representative.d.Note;
                var prefix=audit?.Prefix(keeper)??keeper.GetText(TextPrefix)??"";
                var matched=DrawingAnnotationRules.FilletCountMatches(prefix,count);
                // 已有核实数量的原生前缀时连同分隔符保留，未提供时沿用已有数量规则。
                var quantity=matched || audit!=null ? prefix :
                    dims.Select(d=>d.D.GetText(TextPrefix)).FirstOrDefault(text=>DrawingAnnotationRules.FilletCountMatches(text,count))
                    ?? DrawingAnnotationRules.RepeatedSizePrefix(count);
                var heading=representative.d.G.View.GetName2()+" · D174 R"+Millimetres(radius)+" 共 "+count+" 处";
                if(audit!=null)
                {
                    if(dims.Length==1 && matched && representative.valid)
                        foreach(var wall in walls) groupedFilletWalls[wall]=keeper;
                    else findings.Add(heading+"，请核对数量、跨视图重复及独立公差。");
                    continue;
                }
                if(matched && representative.valid)
                    foreach(var wall in walls) groupedFilletWalls[wall]=keeper;
                if(!representative.valid || !representative.clear ||
                    dims.Any(d=>!CanReplaceWithFilletCount(d.D,count) || !EquivalentValue(ReadValue(d.D),radius) ||
                        d.Refs.Length!=1 || d.Note.GetAttachedEntityCount3()!=1))
                {
                    if(!matched || dims.Length>1) findings.Add(heading+"，保留原标注，请核对加工要求、引线和公差。");
                    continue;
                }
                var accepted=false;
                var hidden=new List<(IAnnotation Note,int Visibility)>();
                try
                {
                    if(!matched) keeper.SetText(TextPrefix,quantity);
                    if(DrawingAnnotationRules.FilletCountMatches(keeper.GetText(TextPrefix),count) &&
                        keeper.ShowDimensionValue && !keeper.GetOverride() && !note.IsDangling() &&
                        note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                        note.GetAttachedEntities3() is object[] refs && refs.Length==1 &&
                        representative.arcs.Any(a=>refs.Contains(a.Edge)) &&
                        EquivalentValue(ReadValue(keeper),radius) && RadiusTipFits(keeper,representative.arcs)==true)
                    {
                        foreach(var other in dims.Where(d=>d.D!=keeper))
                        {
                            hidden.Add((other.Note,other.Note.Visible));
                            HideDimension(other.D);
                        }
                        accepted=hidden.All(a=>a.Note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) &&
                            note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                        if(accepted) foreach(var wall in walls) groupedFilletWalls[wall]=keeper;
                    }
                }
                finally
                {
                    if(!accepted)
                    {
                        foreach(var other in hidden) other.Note.Visible=other.Visibility;
                        if(!matched) keeper.SetText(TextPrefix,prefix);
                        findings.Add(heading+"，合并结果未核实，请核对原标注。");
                    }
                }
            }
        }
    }

    private void CheckRadiusTips(ViewGeometry geometry)
    {
        var arcs = geometry.Arcs.Where(arc => arc.FaceOn).ToArray();
        var radial=geometry.OriginalDimensions.Where(d=>audit.Kind(d)==swDimensionType_e.swRadialDimension).ToArray();
        foreach (var dimension in radial)
        {
            var annotation = audit.Annotation(dimension);
            if (annotation == null || annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            if(audit.Dangling(annotation)) { misplacedRadii.Add(geometry.View); continue; }
            if(audit.Position(dimension) is double[] position && position.Length>=2 &&
                geometry.Bounds.Inset(geometry.Border).Contains(position[0],position[1])) insideRadiusText.Add(geometry.View);
            // 复开后的模型尺寸代理可能失效。直接关联的轮廓边优先，草图弧按圆心、轴线和半径核对。
            var linked = LinkedRadii(dimension,annotation,arcs);
            if(linked.Length==0 && dimension.GetDisplayData() is IDisplayData shown &&
                shown.GetArrowHeadCount()==1 && shown.GetArrowHeadAtIndex2(0) is double[] {Length:>=6} tip)
            {
                // 原生模型半径复开时可能没有附着对象。箭尖、径向方向和唯一实际圆弧同时成立才接续检查。
                linked=arcs.Where(arc=>RadiusTipFits(dimension,new[]{arc})==true &&
                    Math.Abs((tip[0]-arc.Center[0])*tip[4]-(tip[1]-arc.Center[1])*tip[3])<=EntityTolerance)
                    .Take(2).ToArray();
                if(linked.Length!=1) linked=Array.Empty<ProjectedArc>();
            }
            if (linked.Length==0 || RadiusTipFits(dimension,linked) != true) misplacedRadii.Add(geometry.View);
        }
    }

    private bool OutsideRadiusPosition(ViewGeometry geometry,ProjectedArc candidate,IDisplayDimension dimension,
        out double x,out double y)
    {
        using var positions=OutsideRadiusPositions(geometry,candidate,dimension).GetEnumerator();
        var found=positions.MoveNext();
        (x,y)=found?positions.Current:default;
        return found;
    }

    private IEnumerable<(double X,double Y)> OutsideRadiusPositions(
        ViewGeometry geometry,ProjectedArc candidate,IDisplayDimension dimension)
    {
        var box=geometry.Bounds.Inset(geometry.Border);
        var dx=candidate.Midpoint[0]-candidate.Center[0];
        var dy=candidate.Midpoint[1]-candidate.Center[1];
        var radius=Math.Sqrt(dx*dx+dy*dy);
        if(!(radius>EntityTolerance)) yield break;
        var angle=Math.Atan2(dy,dx);
        double Exit(double p,double v,double low,double high)=>Math.Abs(v)<1e-8?double.PositiveInfinity:
            ((v>0?high:low)-p)/v;
        var labels=geometry.OriginalDimensions.Where(d=>d!=dimension &&
            d.GetAnnotation() is IAnnotation a && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            .Select(d=>DrawingDimensionLabel.Read(geometry.View,d,d.GetAnnotation() as IAnnotation))
            .Where(l=>l!=null).ToArray();
        foreach(var fraction in new[]{0d,-.24,.24,-.4,.4})
        {
            var azimuth=angle+fraction*candidate.Sweep;
            var ux=Math.Cos(azimuth);
            var uy=Math.Sin(azimuth);
            var mx=candidate.Center[0]+radius*ux;
            var my=candidate.Center[1]+radius*uy;
            var exit=Math.Max(0,Math.Min(Exit(mx,ux,box.Left,box.Right),Exit(my,uy,box.Bottom,box.Top)));
            foreach(var reach in new[]{exit+pitch.First,exit+pitch.First+pitch.Step})
            {
                var x=mx+reach*ux;
                var y=my+reach*uy;
                var ink=new DrawingBounds(x-Offset,y-Offset/2,x+Offset,y+Offset/2);
                if(!page.Contains(ink,0) || title.Intersects(ink,0) || layoutGeometry.Values.Any(o=>o.View!=geometry.View &&
                    o.Bounds.Intersects(ink,0)) || labels.Any(l=>l.RouteInterference(mx,my,x,y,ink)>=4)) continue;
                if(CanPlace(x,y)) yield return (x,y);
            }
        }
    }

    internal void FinishRadiusLeaders(IEnumerable<IView> views,List<string> findings)
    {
        foreach(var view in views)
        {
            if(!layoutGeometry.TryGetValue(view,out var previous) || previous.Arcs.Count==0 ||
                !Dimensions(view).Any(d=>d.Type2==(int)swDimensionType_e.swRadialDimension)) continue;
            try
            {
                var current=ReadGeometry(view,true);
                RepairRadiusLeaders(current,findings,positionOnly:true);
            }
            catch(System.Runtime.InteropServices.COMException error) when(!DrawingAnnotationRules.IsDraftDisconnect(error.ErrorCode))
            {
                RecordNativeAnnotation("最终圆弧落点",view,error);
                findings.Add(view.GetName2()+" · D173 排版后未能复核半径箭尖，请检查可见圆弧。");
            }
        }
    }

    private void RepairRadiusLeaders(ViewGeometry geometry, List<string> findings,bool positionOnly=false)
    {
        var arcs = geometry.Arcs.Where(arc => arc.FaceOn).ToArray();
        var radial=geometry.OriginalDimensions.Where(d=>d.Type2==(int)swDimensionType_e.swRadialDimension).ToArray();
        foreach (var dimension in radial)
        {
            if (dimension.GetAnnotation() is not IAnnotation annotation ||
                annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            var radius = ReadValue(dimension);
            var related = arcs.Where(arc => EquivalentValue(radius, arc.Radius)).ToArray();

            if (related.Length == 0)
            {
                findings.Add(geometry.View.GetName2()+" · D167 未核实半径对应的可见圆弧，请核对半径引线。");
                continue;
            }
            var linked = LinkedRadii(dimension,annotation,related);
            if (linked.Length == 0 && !annotation.IsDangling() && dimension.GetDisplayData() is IDisplayData data)
            {
                var segments = Enumerable.Range(0,Math.Min(data.GetLineCount(),32))
                    .Select(i=>data.GetLineAtIndex3(i) as double[]).Where(s=>s!=null).ToArray();
                linked = related.Where(a=>segments.Any(line=>DrawingAnnotationRules.RadiusCenterMatch(
                    line,a.Center,a.Radius*geometry.Scale,EntityTolerance))).ToArray();
                if (linked.Length>1 && linked.All(a=>Close(a.Midpoint[0],linked[0].Midpoint[0]) &&
                    Close(a.Midpoint[1],linked[0].Midpoint[1]))) linked=linked.Take(1).ToArray();
            }
            var reposition = !annotation.IsDangling() && linked.Length > 0;

            if (reposition)
            {
                if (linked.Length != 1) continue;
                if(RadiusTipFits(dimension,linked)==true && annotation.GetPosition() is double[] pos &&
                    pos.Length>=2 && !geometry.Bounds.Contains(pos[0],pos[1])) continue;
            }
            else
            {
                if (!CanReplacePlainDimension(dimension)) continue;
                var owner = DimensionParameter(dimension)?.GetFeatureOwner() as IFeature;
                if (owner == null) continue;
                var namedFeature = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { owner.Name };
                linked = related.Where(arc => ChamferOwner(arc.Edge, namedFeature) != null).Take(2).ToArray();
                if (linked.Length != 1) continue;
            }
            var candidate = linked[0];
            var positions=OutsideRadiusPositions(geometry,candidate,dimension).ToArray();
            bool repaired=false;
            if (reposition && annotation.GetPosition() is double[] old && old.Length >= 3)
            {
                try
                {
                    foreach(var (x,y) in positions)
                    {
                        if(!annotation.SetPosition2(x,y,old[2]) || annotation.IsDangling() || RadiusTipFits(dimension,linked)!=true) continue;
                        repaired=true;
                        break;
                    }
                }
                finally { if (!repaired) annotation.SetPosition2(old[0],old[1],old[2]); }
                if (repaired) continue;
            }
            if (!positionOnly && positions.Length>0 && CanReplacePlainDimension(dimension))
            {
                var (x,y)=positions[0];
                IDisplayDimension replacement = null;
                if (TryCreate(geometry,candidate.Edge,null,radius,swDimensionType_e.swRadialDimension,
                    () => document.AddDimension2(x,y,0) as IDisplayDimension,accepted: d => replacement = d))
                {
                    var accepted = false;
                    try
                    {
                        accepted = replacement?.GetAnnotation() is IAnnotation label &&
                            label.GetAttachedEntities3() is object[] refs && refs.Contains(candidate.Edge) &&
                            RadiusTipFits(replacement,linked) == true;
                    }
                    finally { if (!accepted && replacement != null) HideDimension(replacement); }
                    if (accepted)
                    {
                        HideDimension(dimension);
                        continue;
                    }
                }
            }
            findings.Add(geometry.View.GetName2() + " · 圆角半径引线需指向实际圆弧，请人工复核。");
        }
    }
}
