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
        if (!AddOverall(front, horizontal)) return AddOverall(alternate, horizontal);
        var outline = front.Bounds.Inset(viewBorder);
        var alternateOutline = alternate.Bounds.Inset(viewBorder);
        if (!front.Bounds.Valid || !alternate.Bounds.Valid ||
            !EquivalentValue((horizontal ? outline.Width : outline.Height) / front.View.ScaleDecimal,
                (horizontal ? alternateOutline.Width : alternateOutline.Height) / alternate.View.ScaleDecimal))
            return true;

        var first = horizontal ? alternateOutline.Left : alternateOutline.Bottom;
        var last = horizontal ? alternateOutline.Right : alternateOutline.Top;
        foreach (var dimension in MatchingLinearDimensions(alternate, horizontal, first, last).Where(CanReplacePlainDimension))
            HideDimension(dimension);
        return true;
    }

    private static bool FitsDimensionType(IDisplayDimension dimension, swDimensionType_e type)
    {
        var actual = (swDimensionType_e)dimension.Type2;
        return actual == type || actual == swDimensionType_e.swLinearDimension &&
            (type == swDimensionType_e.swHorLinearDimension || type == swDimensionType_e.swVertLinearDimension);
    }

    private bool PlainLinearCandidate(IDisplayDimension dimension)
    {
        if (audit == null) return CanReplacePlainDimension(dimension);
        return !dimension.ShowParenthesis && !dimension.IsLinked && !dimension.GetOverride() &&
            dimension.ShowDimensionValue && !dimension.IsHoleCallout() &&
            DrawingAnnotationRules.PlainLinearForAudit(dimension.GetNameForSelection(),CheckedText(dimension));
    }

    private static bool CanReplacePlainDimension(IDisplayDimension dimension)
    {
        if (ProtectedDesignDimension(dimension) || dimension.GetOverride() || !dimension.ShowDimensionValue || dimension.IsHoleCallout()) return false;
        var tolerance = dimension.GetDimension2(0)?.Tolerance;
        return (tolerance == null || tolerance.Type == (int)swTolType_e.swTolNONE) &&
            new[] { swDimensionTextParts_e.swDimensionTextPrefix, swDimensionTextParts_e.swDimensionTextSuffix,
                swDimensionTextParts_e.swDimensionTextCalloutAbove, swDimensionTextParts_e.swDimensionTextCalloutBelow }
            .All(part => string.IsNullOrEmpty(dimension.GetText((int)part)));
    }

    private static void HideDimension(IDisplayDimension dimension)
    {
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
            if (firstWitness && lastWitness) yield return dimension;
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

    private ProjectedEdge? CaptureRaisedProfile(ViewGeometry geometry)
    {
        if (audit != null) CheckRadiusTips(geometry);
        var body = geometry.Bounds.Inset(viewBorder);
        if (!body.Valid || geometry.Scale <= 0 ||
            audit == null && geometry.View.ReferencedDocument is not IPartDoc) return null;
        if (geometry.Lines.Count > 150)
        {
            // 复杂轮廓不推断凸台，仍复用已读取的投影边核对尺寸界线。
            witnessEdges[geometry.View] = geometry.Lines.ToArray();
            witnessGeometry[geometry.View] = geometry;
            return null;
        }
        CaptureContourStations(geometry,body);
        var tolerance = DrawingAnnotationRules.StationTolerance * geometry.Scale;
        var flanks = geometry.Lines.Where(line => line.Aligned(horizontal:false) && line.Length > EntityTolerance &&
            WitnessNear(Math.Max(line.Start[1],line.End[1]),body.Top)).ToArray();
        var horizontal = geometry.Lines.Where(line => line.Aligned(horizontal:true) && line.Length > EntityTolerance).ToArray();
        foreach (var edge in horizontal.Where(line => WitnessNear(line.Start[1],body.Top)))
        {
            var left = Math.Min(edge.Start[0],edge.End[0]);
            var right = Math.Max(edge.Start[0],edge.End[0]);
            if (!DrawingAnnotationRules.CenteredFeatureSpan(body.Left,body.Right,left,right,tolerance)) continue;
            var first = flanks.FirstOrDefault(f => Close(f.Start[0],left) && edge.Touches(f));
            var last = flanks.FirstOrDefault(f => Close(f.Start[0],right) && edge.Touches(f));
            if (first.Entity == null || last.Entity == null) continue;
            if (ChamferNetWidth(geometry,body,true,left,right)) continue;

            // 两侧均有同高且向外延至底座外缘的台肩，才将单边退距改成凸台全宽。
            var level = Math.Min(first.Start[1],first.End[1]);
            if (level > body.Bottom + EntityTolerance &&
                Math.Abs(level - Math.Min(last.Start[1],last.End[1])) <= tolerance &&
                horizontal.Any(h => h.Touches(first) && Close(h.Start[1],level) &&
                    WitnessNear(Math.Min(h.Start[0],h.End[0]),body.Left)) &&
                horizontal.Any(h => h.Touches(last) && Close(h.Start[1],level) &&
                    WitnessNear(Math.Max(h.Start[0],h.End[0]),body.Right)))
                raisedProfiles[geometry.View] = (left,right,level);
            return edge;
        }
        return null;
    }

    private void ReplaceRaisedProfileHalfWidth(ViewGeometry geometry, List<string> findings)
    {
        if (CaptureRaisedProfile(geometry) is not ProjectedEdge edge || edge.Entity is not IEdge topEdge) return;
        var body = geometry.Bounds.Inset(viewBorder);
        var left = Math.Min(edge.Start[0],edge.End[0]);
        var right = Math.Max(edge.Start[0],edge.End[0]);
        var shouldered = raisedProfiles.ContainsKey(geometry.View);
        var previous = MatchingLinearDimensions(geometry,true,left,body.X,EntityTolerance)
            .Concat(MatchingLinearDimensions(geometry,true,body.X,right,EntityTolerance))
            .Where(d => CanReplacePlainDimension(d) && IsVirtualFeatureCenter(d)).ToList();
        if (shouldered)
            previous.AddRange(MatchingLinearDimensions(geometry,true,body.Left,left,EntityTolerance)
                .Concat(MatchingLinearDimensions(geometry,true,right,body.Right,EntityTolerance))
                .Where(d => CanReplacePlainDimension(d) && ContourReferences(d.GetAnnotation() as IAnnotation)));
        if (!shouldered && previous.Count == 0) return;

        // 绑定两端真实顶点并核实原生实测值后，才允许隐藏普通半宽或边距。
        var width = (right - left) / geometry.Scale;
        var present = MatchingLinearDimensions(geometry,true,left,right,EntityTolerance).Any(d => !d.GetOverride() &&
            d.ShowDimensionValue && ContourReferences(d.GetAnnotation() as IAnnotation));
        if (present || topEdge.GetStartVertex() is IVertex start && topEdge.GetEndVertex() is IVertex end &&
            AddLinear(geometry,start,end,width,true,Offset,fromDatum:true,featureHeight:body.Top))
        {
            foreach (var dimension in previous.Distinct()) HideDimension(dimension);
        }
        else findings.Add(geometry.View.GetName2() + " · 凸台宽度应标在实体两侧，请人工复核。");
    }

    private static bool ContourReferences(IAnnotation annotation) =>
        annotation?.GetAttachedEntities3() is object[] references && StraightReferences(references);

    private static bool StraightReferences(object[] references) =>
        references.Length > 0 && references.All(reference => reference is IVertex or ISketchLine or ISketchPoint ||
            reference is IEdge edge && edge.GetCurve() is ICurve curve && curve.IsLine());

    private void CheckRaisedWidth(IView view, LinearSpan[] dimensions, string label, List<string> findings)
    {
        if (misplacedRadii.Contains(view)) findings.Add(label + "半径箭头未落在实际可见圆弧上，请核对圆角标注。");
        if (!raisedProfiles.TryGetValue(view,out var profile)) return;
        if (!dimensions.Any(d => d.Horizontal && DrawingAnnotationRules.SameLinearExtent(
            d.Start,d.End,profile.Left,profile.Right,EntityTolerance) && !d.Dimension.GetOverride() &&
            d.Dimension.ShowDimensionValue && ContourReferences(d.Annotation)))
            findings.Add(label + "居中凸台缺少两侧实体间的全宽尺寸，请复核。");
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
                    geometry.Located.Add((horizontal,StationKey(hole,horizontal)));
                    foreach (var d in previous) HideDimension(d);
                }
                else findings.Add(geometry.View.GetName2()+" · 孔中心至公共基准的定位尺寸需人工复核。");
            }
        }
    }

    // 同一视图内多个孔共享一次解析，跨视图、重建或复开不保留 COM 实体。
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
                    var toModel = (point.GetSketch() as ISketch)?.ModelToSketchTransform?.Inverse() as MathTransform;
                    var modelPoint = Project(new[] { point.X, point.Y, point.Z }, null, toModel);
                    center = Project(modelPoint,null,geometry.View.ModelToViewTransform);
                }
                return center?.Length >= 2 ? new Anchor(entity,center[0],center[1]) :
                    new Anchor(entity,double.NaN,double.NaN);
            }).ToArray();
            geometry.HoleReferences.Add(dimension,references);
        }
        return references.Any(r => ReferenceEquals(r.Entity,hole.Entity) ||
            (r.Axis != null ? SameAxis(hole.Axis,r.Axis) : Close(r.X,hole.X) && Close(r.Y,hole.Y)));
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
            if (!(radius > EntityTolerance && arc.Sweep > 0 && distance > 0)) return null;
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

    private void CheckRadiusTips(ViewGeometry geometry)
    {
        var arcs = geometry.Arcs.Where(arc => arc.FaceOn).ToArray();
        if (arcs.Length == 0) return;
        foreach (var dimension in geometry.OriginalDimensions.Where(d => audit.Kind(d) == swDimensionType_e.swRadialDimension))
        {
            var annotation = audit.Annotation(dimension);
            if (annotation == null || audit.Dangling(annotation)) continue;
            // 复开后的模型尺寸代理可能失效。直接关联的轮廓边优先，草图弧按圆心、轴线和半径核对。
            var linked = LinkedRadii(dimension,annotation,arcs);
            if (RadiusTipFits(dimension,linked.Length > 0 ? linked : arcs) == false)
            {

                misplacedRadii.Add(geometry.View);
                return;
            }
        }
    }

    private void RepairRadiusLeaders(ViewGeometry geometry, List<string> findings)
    {
        var arcs = geometry.Arcs.Where(arc => arc.FaceOn).ToArray();
        if (arcs.Length == 0) return;
        foreach (var dimension in geometry.OriginalDimensions.Where(dimension =>
            dimension.Type2 == (int)swDimensionType_e.swRadialDimension))
        {
            if (dimension.GetAnnotation() is not IAnnotation annotation ||
                annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            var radius = ReadValue(dimension);
            var related = arcs.Where(arc => EquivalentValue(radius, arc.Radius)).ToArray();

            if (related.Length == 0) continue;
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
                if (linked.Length != 1 || RadiusTipFits(dimension,linked) != false) continue;
            }
            else
            {
                if (!CanReplacePlainDimension(dimension)) continue;
                var owner = dimension.GetDimension2(0)?.GetFeatureOwner() as IFeature;
                if (owner == null) continue;
                var namedFeature = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { owner.Name };
                linked = related.Where(arc => ChamferOwner(arc.Edge, namedFeature) != null).Take(2).ToArray();
                if (linked.Length != 1) continue;
            }
            var candidate = linked[0];
            var multiplier = 1 + Offset / (candidate.Radius * geometry.Scale);
            var x = candidate.Center[0] + (candidate.Midpoint[0] - candidate.Center[0]) * multiplier;
            var y = candidate.Center[1] + (candidate.Midpoint[1] - candidate.Center[1]) * multiplier;
            if (reposition && CanPlace(x,y) && annotation.GetPosition() is double[] old && old.Length >= 3 &&
                annotation.SetPosition2(x,y,old[2]))
            {
                var accepted = false;
                try { accepted = !annotation.IsDangling() && RadiusTipFits(dimension,linked) == true; }
                finally { if (!accepted) annotation.SetPosition2(old[0],old[1],old[2]); }
                if (accepted) continue;
            }
            else if (!reposition && CanPlace(x,y))
            {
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
