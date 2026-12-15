using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private const int TextPrefix = (int)swDimensionTextParts_e.swDimensionTextPrefix;

    // 仅建立图纸级关联直径。模型导入尺寸的公差、格式、文本均保持原样，失败时仍显示原件。
    private bool InlineThroughHole(ViewGeometry view,Anchor rim,IDisplayDimension source,int count,string end)
    {
        if(ProtectedDesignDimension(source) || !source.ShowDimensionValue ||
            source.GetAnnotation() is not IAnnotation old || old.GetPosition() is not double[] p || p.Length<2 ||
            source.GetDimension2(0)?.Tolerance is not IDimensionTolerance tol) return false;
        var prefix=source.GetText(TextPrefix)??"";
        if(!string.IsNullOrWhiteSpace(prefix) && prefix!="<MOD-DIAM>" ||
            !string.IsNullOrWhiteSpace(source.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutAbove)) ||
            !string.IsNullOrWhiteSpace(source.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutBelow))) return false;
        var kind=tol.Type;
        var low=tol.GetMinValue();
        var high=tol.GetMaxValue();
        var fit=kind==(int)swTolType_e.swTolFIT || kind==(int)swTolType_e.swTolFITWITHTOL ||
            kind==(int)swTolType_e.swTolFITTOLONLY;
        var fitHole=fit?tol.GetHoleFitValue():"";
        var fitShaft=fit?tol.GetShaftFitValue():"";
        var head=DrawingAnnotationRules.SectionDiameterPrefix(count);
        var suffix=" "+end;
        bool Complete(IDisplayDimension d)
        {
            try
            {
                if(d.GetDimension2(0)?.Tolerance is not IDimensionTolerance copy ||
                    d.GetOverride() || !RefersToHole(d,new[]{rim})) return false;
                copy.Type=kind;
                if(fit)
                {
                    copy.FitType=tol.FitType;
                    copy.SetFitValues(fitHole,fitShaft);
                    copy.FitDisplayStyle=tol.FitDisplayStyle;
                }
                else if(kind!=(int)swTolType_e.swTolNONE) copy.SetValues(low,high);
                d.SetPrecision3(source.GetPrimaryPrecision2(),source.GetAlternatePrecision2(),
                    source.GetPrimaryTolPrecision2(),source.GetAlternateTolPrecision2());
                d.SetText(TextPrefix,head);
                d.SetText(TextSuffix,suffix);
                return copy.Type==kind && Math.Abs(copy.GetMinValue()-low)<1e-10 && Math.Abs(copy.GetMaxValue()-high)<1e-10 &&
                    (!fit || copy.GetHoleFitValue()==fitHole && copy.GetShaftFitValue()==fitShaft &&
                        copy.FitDisplayStyle==tol.FitDisplayStyle) &&
                    d.GetPrimaryPrecision2()==source.GetPrimaryPrecision2() &&
                    d.GetPrimaryTolPrecision2()==source.GetPrimaryTolPrecision2() &&
                    d.GetText(TextPrefix)==head && d.GetText(TextSuffix)?.Trim()==end && d.ShowDimensionValue;
            }
            catch(COMException ex) { RecordNativeAnnotation("贯穿公差核对",view.View,ex); return false; }
        }
        if(!TryCreate(view,rim.Entity,null,rim.Diameter,swDimensionType_e.swDiameterDimension,
            ()=>document.AddDiameterDimension2(p[0],p[1],0) as IDisplayDimension,verify:Complete)) return false;
        HideDimension(source);
        return true;
    }

    private bool AddHoleQuantity(ViewGeometry geometry, Anchor[] circles, string termination, int row, List<string> findings)
    {
        try
        {
            // 本批新建的坐标尺寸也会占用引线路径，不能只读导入时的尺寸快照。
            var dimensions = Dimensions(geometry.View).ToArray();
            var qualified = dimensions.Where(dimension => (dimension.IsHoleCallout() ||
                dimension.Type2 == (int)swDimensionType_e.swDiameterDimension && !PlainDiameter(dimension))
                && !PcdDimension(dimension) && RefersToHole(dimension, circles)).ToArray();
            if (qualified.Length > 0)
            {
                // 原生公差、附注和数量不覆盖。只补缺失的终止说明，有冲突交由自检。
                if (qualified.Length != 1 || qualified[0].IsHoleCallout() || qualified[0].GetOverride()) return true;
                var original = DisplayText(qualified[0]);
                var previous=qualified[0].GetText(TextSuffix) ?? "";
                if (!DrawingAnnotationRules.MayAppendEnd(original,previous,termination)) return true;
                // 导入尺寸可能驱动模型，不能写其前后缀。仅给已核实孔口添加图纸级关联说明。
                if (!EquivalentValue(ReadValue(qualified[0]),circles[0].Diameter)) return true;
                var target=circles.FirstOrDefault(h=>RefersToHole(qualified[0],new[]{h}));
                if (target.Entity==null) return true;
                if(DrawingAnnotationRules.InlineThrough(termination))
                {
                    if(!InlineThroughHole(geometry,target,qualified[0],circles.Length,termination))
                        findings.Add(geometry.View.GetName2()+" · 已保留原孔径和公差，请核对直径后的贯穿说明。");
                    return true;
                }
                var xNote = geometry.Bounds.Right + Offset;
                var yNote = target.Y - row*Offset;
                if(geometry.View==tableParent && target.X<geometry.Bounds.X && CanPlace(geometry.Bounds.Left-Offset,target.Y+Offset))
                {
                    xNote=geometry.Bounds.Left-Offset;
                    yNote=target.Y+Offset;
                }
                var scope=circles.Length>1 ? circles.Length+" 孔均" : "";
                return CanPlace(xNote,yNote) && InsertVerifiedHoleNote(geometry,target,
                    scope+termination + (termination.StartsWith("深",StringComparison.Ordinal) ? " mm" : ""), xNote,yNote);
            }
            var group = circles.OrderByDescending(circle => circle.X).ThenByDescending(circle => circle.Y).ToArray();
            var diameter = group[0].Diameter;
            var type = swDimensionType_e.swDiameterDimension;
            var related = dimensions.Where(dimension =>
                dimension.Type2 == (int)type && EquivalentValue(ReadValue(dimension), diameter)
                && PlainDiameter(dimension) && RefersToHole(dimension, group)).ToArray();
            var count = group.Length > 1 ? group.Length.ToString(CultureInfo.InvariantCulture) + "-" : "";
            IDisplayDimension representative = null;
            var center = group[0];
            var x = geometry.Bounds.Right + Offset;
            var y = Math.Min(geometry.Bounds.Top, center.Y + Offset) - row*Offset;
            var displayEnd=DrawingAnnotationRules.WithDistribution(termination,
                group.Length>=3 && BoltPattern(geometry,group,out _,out _));
            var routing = HoleRouting(geometry,dimensions);
            var ordinate = dimensions.Any(IsOrdinate) || routing.Dense;
            if (ordinate)
            {
                var obstacles = dimensions.Select(d => DrawingDimensionLabel.Read(geometry.View, d, d.GetAnnotation() as IAnnotation))
                    .Where(label => label != null).ToArray();
                var callout = count + "⌀" + DrawingAnnotationRules.PatternNumber(diameter*1000) + " " + displayEnd;
                if (document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) != (int)swLengthUnit_e.swMM)
                    callout += " mm";
                var halfWidth = Math.Max(Offset, callout.Sum(c => c > 255 ? 1d : 0.64)*0.0035/2);
                var routes = from hole in @group
                    from end in new[] {
                        (X: geometry.Bounds.Left - 2*Offset, Y: geometry.Bounds.Top + Offset),
                        (X: geometry.Bounds.Right + 2*Offset, Y: geometry.Bounds.Top + Offset),
                        (X: geometry.Bounds.Left - 2*Offset, Y: geometry.Bounds.Bottom - Offset),
                        (X: geometry.Bounds.Right + 2*Offset, Y: geometry.Bounds.Bottom - Offset),
                        (X: geometry.Bounds.Left - 2*Offset, Y: hole.Y + Offset),
                        (X: geometry.Bounds.Right + 2*Offset, Y: hole.Y + Offset),
                        // 轮廓和总尺寸之间仍有一行空间时，优先沿孔列外侧的空隙引出。
                        (X: hole.X - halfWidth, Y: geometry.Bounds.Top + Offset/2),
                        (X: hole.X - Offset, Y: geometry.Bounds.Top + 2*Offset),
                        (X: hole.X + Offset, Y: geometry.Bounds.Bottom - 2*Offset) }
                    let box = related.Length == 0
                        ? new DrawingBounds(end.X-0.001,end.Y-0.0045,end.X+2*halfWidth,end.Y+0.001)
                        : new DrawingBounds(end.X-halfWidth,end.Y-Offset/2,end.X+halfWidth,end.Y+Offset/2)
                    where page.Contains(box,0) && !title.Intersects(box,0) && CanPlace(end.X,end.Y)
                    let distance = Math.Sqrt(Math.Pow(end.X-hole.X,2) + Math.Pow(end.Y-hole.Y,2))
                    let ratio = diameter*geometry.Scale/(2*distance)
                    where ratio > 0 && ratio < 1
                    // 注解只从近侧孔缘起算，孔内的中心标记、同孔坐标线不属于引线。
                    let startX = hole.X + (end.X-hole.X)*ratio
                    let startY = hole.Y + (end.Y-hole.Y)*ratio
                    let score = obstacles.Sum(label => label.RouteInterference(startX,startY,end.X,end.Y,box))
                    orderby score, routing.Penalty(hole.X,hole.Y,end.X,end.Y), Math.Abs(hole.X-end.X) + Math.Abs(hole.Y-end.Y)
                    select (Hole: hole, End: end, Score: score);
                var route = routes.FirstOrDefault();
                if (route.Hole.Entity != null)
                {
                    center = route.Hole;
                    x = route.End.X;
                    y = route.End.Y;
                    // 优先将直径线直接关联孔圆，沿避障后的方向绘制双箭头。
                }
            }
            if (related.Length==0 && TryRepresentativeDetail(geometry,group,displayEnd,findings)) return true;
            if (!CanPlace(x, y) || !TryCreate(geometry, center.Entity, null, diameter, type,
                () => document.AddDiameterDimension2(x, y, 0) as IDisplayDimension, created => representative = created))
            {
                if (related.Length>0 || !CanPlace(x,y)) return false;
                var unit=document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)==
                    (int)swLengthUnit_e.swMM ? "" : " mm";
                return InsertVerifiedHoleNote(geometry,center,count+"⌀"+Millimetres(diameter)+" "+displayEnd+unit,x,y);
            }
            var prefix = count + "<MOD-DIAM>";
            representative.SetText(TextPrefix, prefix);
            var suffix = DrawingAnnotationRules.NativeNote(" " + displayEnd);
            if (termination.StartsWith("深",StringComparison.Ordinal) &&
                document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) != (int)swLengthUnit_e.swMM)
                suffix += " mm";
            representative.SetText(TextSuffix, suffix);
            if (representative.GetText(TextPrefix) != prefix || representative.GetText(TextSuffix)?.Trim() != suffix.Trim())
            {
                HideDimension(representative);
                return false;
            }
            foreach (var dimension in related)
                if (dimension.GetAnnotation() is IAnnotation annotation)
                    annotation.Visible = (int)swAnnotationVisibilityState_e.swAnnotationHidden;
            return true;
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("孔径合并", geometry.View, error);
            findings.Add("同径孔数量标注待复核。");
            return false;
        }
    }

    private static bool HasWrittenHoleQuantity(ViewGeometry geometry, Anchor[] holes)
    {
        if (geometry.WrittenQuantityEntities == null)
        {
            var entities = new HashSet<object>();
            foreach (var note in (geometry.View.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>())
            {
                var text = note.GetText() ?? "";
                if ((!DrawingAnnotationRules.HasSpecialHoleScope(text) && !DrawingAnnotationRules.HasFaceScope(text) && !Regex.IsMatch(text, @"\d+\s*[-×x]\s*(?:[⌀ØΦφ∅]|M\d|G\s*\d|底孔|沉孔|<MOD-DIAM>)", RegexOptions.IgnoreCase)) ||
                    note.GetAnnotation() is not IAnnotation annotation || annotation.IsDangling() ||
                    annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                foreach (var entity in annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>()) entities.Add(entity);
            }
            // 带有局部销孔、螺套、螺母、单侧贯穿或对角要求的原始直径尺寸也保护其孔组。
            foreach (var dimension in geometry.OriginalDimensions)
            {
                if (dimension.Type2 != (int)swDimensionType_e.swDiameterDimension && !dimension.IsHoleCallout()) continue;
                if (!DrawingAnnotationRules.HasSpecialHoleScope(DisplayText(dimension)) ||
                    dimension.GetAnnotation() is not IAnnotation annotation || annotation.IsDangling() ||
                    annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                foreach (var entity in annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>()) entities.Add(entity);
            }
            geometry.WrittenQuantityEntities = entities;
        }
        return holes.Any(hole => geometry.WrittenQuantityEntities.Contains(hole.Entity));
    }

    private static IFace2 HoleOpeningFace(Anchor hole) => AdjacentFaces(hole.Entity)
        .FirstOrDefault(face => hole.Axis != null && IsPerpendicularPlane(face, hole.Axis));

    private static bool PlainDiameter(IDisplayDimension dimension)
    {
        if (ProtectedDesignDimension(dimension) || dimension.GetOverride() || !dimension.ShowDimensionValue || dimension.IsHoleCallout()) return false;
        var tolerance = dimension.GetDimension2(0)?.Tolerance;
        if (tolerance != null && tolerance.Type != (int)swTolType_e.swTolNONE) return false;
        var prefix = dimension.GetText(TextPrefix);
        if (!string.IsNullOrEmpty(prefix) && prefix != "<MOD-DIAM>") return false;
        return new[] { swDimensionTextParts_e.swDimensionTextSuffix, swDimensionTextParts_e.swDimensionTextCalloutAbove,
            swDimensionTextParts_e.swDimensionTextCalloutBelow }
            .All(part => string.IsNullOrEmpty(dimension.GetText((int)part)));
    }

    // 复开自检只读期间，同一尺寸的原生附着和圆参数只取一次。生成中会增删和重建，始终重新读取。
    private readonly Dictionary<IDisplayDimension,Anchor[]> checkedRims = new();

    private bool RefersToHole(IDisplayDimension dimension, Anchor[] holes)
    {
        if (!checkedRims.TryGetValue(dimension,out var refs))
        {
            var annotation = audit == null ? dimension.GetAnnotation() as IAnnotation : audit.Annotation(dimension);
            var entities = annotation?.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
            refs = entities.Select(entity =>
            {
                var curve = (entity as IEdge)?.GetCurve() as ICurve;
                var axis = curve != null && curve.IsCircle() && curve.CircleParams is double[] circle
                    ? circle : SketchCircleReference(entity);
                return new Anchor(entity,0,0,0,axis);
            }).ToArray();
            if (audit != null) checkedRims.Add(dimension,refs);
        }
        return refs.Length > 0 && refs.All(r => holes.Any(h => ReferenceEquals(h.Entity,r.Entity) ||
            r.Axis != null && DrawingAnnotationRules.SameOpening(h.Axis,r.Axis)));
    }

    private double[] SketchCircleReference(object entity)
    {
            if (!(entity is ISketchArc arc) || !(entity is ISketchSegment segment) ||
                !(arc.GetCenterPoint2() is ISketchPoint center)) return null;
            var transform = (segment.GetSketch() as ISketch)?.ModelToSketchTransform?.Inverse() as MathTransform;
            var point = Project(new[] { center.X, center.Y, center.Z }, null, transform);
            var normal = Project(new[] { center.X, center.Y, center.Z + 1 }, null, transform);
            if (point == null || normal == null) return null;
            return new[] { point[0], point[1], point[2], normal[0] - point[0], normal[1] - point[1],
                normal[2] - point[2], arc.GetRadius() };
    }

    private static bool CanAddBareDiameter(Anchor circle)
    {
        var adjacent = (circle.Entity as IEdge)?.GetTwoAdjacentFaces2() as object[] ?? Array.Empty<object>();
        return !adjacent.OfType<IFace2>().Any(face => (face.GetSurface() as ISurface)?.IsCylinder() == true
            && face.FaceInSurfaceSense() && !IsPlainHoleWall(face));
    }

    internal static IFeature HoleSource(IFace2 face)
    {
        var feature = face.GetFeature() as IFeature;
        if (feature == null) return null;
        var type = feature.GetTypeName2();
        if (type.EndsWith("Pattern",StringComparison.Ordinal) || type.StartsWith("Mirror",StringComparison.Ordinal))
        {
            // 阵列本身不携带种子孔的螺纹。按父特征真实圆柱壁匹配，混合或未知种子不可降为普通孔。
            if (face.GetSurface() is not ISurface cylinder || cylinder.CylinderParams is not double[] axis) return null;
            var parents = (feature.GetParents() as object[] ?? Array.Empty<object>()).OfType<IFeature>().ToArray();
            var seeds = parents.Where(parent => parent.GetTypeName2() == "HoleWzd").ToArray();
            if (seeds.Length == 0)
            {
                var cuts = parents
                    .Where(parent => parent.GetTypeName2() == "ICE" || parent.GetTypeName2() == "Cut").ToArray();
                return cuts.Length == 1 ? cuts[0] : null;
            }
            var matched = seeds.Where(parent => (parent.GetFaces() as object[] ?? Array.Empty<object>()).OfType<IFace2>()
                .Any(f => f.FaceInSurfaceSense() && f.GetSurface() is ISurface wall && wall.IsCylinder() &&
                    wall.CylinderParams is double[] seed && Math.Abs(axis[6]-seed[6]) <= DrawingAnnotationRules.StationTolerance)).ToArray();
            if (matched.Length != 1) return null;
            feature = matched[0];
        }
        return feature;
    }

    private static bool IsPlainHoleWall(IFace2 face) => IsPlainHoleSource(HoleSource(face));

    private static bool IsPlainHoleSource(IFeature feature)
    {
        if (feature == null) return false;
        var type = feature.GetTypeName2();
        if (type == "HoleWzd")
        {
            if (!(HoleDefinitions.Get(feature) is IWizardHoleFeatureData2 hole)) return false;
            return (swWzdHoleTypes_e)hole.Type is swWzdHoleTypes_e.swSimple or swWzdHoleTypes_e.swSimpleDrilled or
                swWzdHoleTypes_e.swHoleThru or swWzdHoleTypes_e.swHoleBlind;
        }
        if (type == "CosmeticThread" || type == "Thread") return false;
        for (var child = feature.GetFirstSubFeature() as IFeature; child != null; child = child.GetNextSubFeature() as IFeature)
            if (child.GetTypeName2() == "CosmeticThread" || child.GetTypeName2() == "Thread") return false;
        return true;
    }

    private static readonly Regex MetricTapSize = new Regex(
        @"^M\s*\d+(?:[.,]\d+)?(?:\s*[xX×]\s*\d+(?:[.,]\d+)?)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private void AddThreadedHoleQuantities(ViewGeometry geometry, List<string> findings)
    {
        if (geometry.Circles.Count == 0) return;
        try
        {
            var groups = geometry.Circles.Select(hole =>
                {
                    var (face,wall) = geometry.OpeningFor(hole);
                    var source = geometry.Owner(wall);
                    if (face != null && geometry.WizardKind(source) == null)
                        source = AdjacentFaces(hole.Entity).Where(f => f.GetSurface() is ISurface surface && surface.IsCone())
                            .Select(geometry.Owner).FirstOrDefault(owner => geometry.WizardKind(owner) != null);
                    return (Hole:hole,Face:face,Feature:source);
                })
                .Where(item => item.Face != null && geometry.WizardKind(item.Feature) != null)
                .GroupBy(item => (item.Face, item.Feature.Name), item => item)
                .ToArray();
            // 仅补少量独立螺纹的缺失坐标。整圈、阵列和密集孔仍由原来的节圆、坐标和尺寸链处理。
            var taps = groups.Where(g => geometry.WizardKind(g.First().Feature).StartsWith("swTap",StringComparison.Ordinal)
                    && !geometry.WizardKind(g.First().Feature).StartsWith("swTapered",StringComparison.Ordinal))
                .SelectMany(g => g).Select(item => item.Hole).OrderByDescending(h => h.Diameter)
                .GroupBy(h => (Math.Round(h.X/EntityTolerance),Math.Round(h.Y/EntityTolerance)))
                .Select(station => station.First()).ToArray();
            if (taps.Length > 0 && taps.Length < DrawingAnnotationRules.MinimumChainHoleCount)
                AddMissingThreadLocations(geometry,taps,findings);
            var row = 0;
            var singles=new List<(Anchor Hole,IFace2 Face,IFeature Owner,IWizardHoleFeatureData2 Spec,IDisplayDimension Native,string Text)>();
            var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                var feature = group.First().Feature;
                if (covered.Contains(group.Key.Name)) continue;
                var type = geometry.WizardKind(feature);
                if (!IsThreadOrCountersink(type) || HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 wizard) continue;
                var holes = group.Select(item => item.Hole).OrderByDescending(hole => hole.Diameter)
                    .GroupBy(hole => (Math.Round(hole.X / EntityTolerance), Math.Round(hole.Y / EntityTolerance)))
                    .Select(station => station.First()).OrderByDescending(hole => hole.X).ToArray();
                AddPatternNote(geometry, holes, findings);
                var existing = geometry.OriginalDimensions.Where(dimension => dimension.IsHoleCallout() &&
                    RefersToHole(dimension, holes)).ToArray();
                // A native callout may carry class, handedness or an explicit tolerance. Leave those callouts intact.
                if (existing.Length != 0 || HasWrittenHoleQuantity(geometry, holes)) continue;
                // 保留已有公差和功能尺寸；单独的底孔直径不能证明已经标注了螺纹。
                if (type.StartsWith("swCounter",StringComparison.Ordinal) &&
                    holes.Any(hole => HasQualifiedHoleDimension(geometry,hole))) continue;
                // 同一孔口特征已包含整个组时，直接把向导规格放在有实体关联的双箭头直径线上。
                // 同面多个独立建孔继续按下方完整的原生加工标注比对，避免提前拆散。
                var scoped = DrawingAnnotationRules.HasSpecialHoleScope(group.Key.Name);
                if (!scoped && type.StartsWith("swTap",StringComparison.Ordinal) && groups.Count(g => g.Key.Name == group.Key.Name) == 1 &&
                    (holes.Length > 1 || groups.Count(g => ReferenceEquals(g.Key.Face,group.Key.Face) &&
                        geometry.WizardKind(g.First().Feature).StartsWith("swTap",StringComparison.Ordinal)) == 1) &&
                    TryThreadDiameter(geometry,group.Key.Face,feature,wizard,holes,row))
                {
                    row++;
                    continue;
                }
                // R02/R03. 原生孔标注按向导带入管螺纹制式、等级、螺距及锥口角度。
                if (scoped || Auxiliary(geometry.View) || holes.Length == 1 || (swWzdHoleTypes_e)wizard.Type is not
                    (swWzdHoleTypes_e.swTapThruThreadThru or swWzdHoleTypes_e.swTapBlindCosmeticThread) ||
                    !MetricTapSize.IsMatch(wizard.FastenerSize?.Trim() ?? ""))
                {
                    var edge = holes[0];
                    if (type.StartsWith("swCounter", StringComparison.Ordinal))
                    {
                        var coneMouth = geometry.Circles.Where(c => SameCenter(c, edge) && SameAxis(c.Axis, edge.Axis) &&
                            AdjacentFaces(c.Entity).Any(f => f.GetSurface() is ISurface surface && surface.IsCone() &&
                                ReferenceEquals(f.GetFeature(), feature))).OrderByDescending(c => c.Diameter).FirstOrDefault();
                        if (coneMouth.Entity == null) continue;
                        edge = coneMouth;
                    }
                    if (!AddWizardCallout(geometry, edge, row++, out var rendered,out var native))
                        findings.Add(geometry.View.GetName2() + " · " + feature.Name + " 的孔标注需按原设计规格复核。");
                    else if (scoped || DrawingAnnotationRules.HasSpecialHoleScope(rendered))
                    {
                        // 特殊加工交给孔向导保留原规格。不能从特征名推断螺套材质、底孔或有效长度。
                        if (scoped && !DrawingAnnotationRules.HasSpecialHoleScope(rendered))
                            findings.Add(geometry.View.GetName2() + " · " + feature.Name + " 的特殊孔加工说明需与原设计核对。");
                    }
                    else if (type.StartsWith("swTap",StringComparison.Ordinal) &&
                        DrawingAnnotationRules.CoversThreadGroup(rendered,wizard.FastenerSize,
                            groups.Where(g => g.Key.Name == group.Key.Name).SelectMany(g => g)
                            .Select(g => (Math.Round(g.Hole.X/EntityTolerance),Math.Round(g.Hole.Y/EntityTolerance))).Distinct().Count()))
                    {
                        covered.Add(group.Key.Name);
                        MergeCosmeticThreads(geometry,feature,wizard,holes,new[]{native},rendered,findings);
                    }
                    else if (holes.Length==1 && (swWzdHoleTypes_e)wizard.Type==swWzdHoleTypes_e.swTapThruCosmeticThread &&
                        feature.GetFaceCount()==1 && ReferenceEquals(geometry.OpeningFor(edge).Wall?.GetFeature(),feature) &&
                        !Regex.IsMatch(rendered,@"^\s*\d+\s*[xX×-]"))
                        singles.Add((edge,group.Key.Face,feature,wizard,native,rendered));
                    continue;
                }
                var size = Regex.Replace(wizard.FastenerSize.ToUpperInvariant(), @"\s+", "").Replace("X", "×");
                var through = (swWzdHoleTypes_e)wizard.Type == swWzdHoleTypes_e.swTapThruThreadThru;
                if (!through && !(wizard.ThreadDepth > 0 && wizard.TapDrillDepth >= wizard.ThreadDepth)) continue;
                var depth = through ? " 通" : " 螺纹深 " + Millimetres(wizard.ThreadDepth) + "，底孔深 " +
                    Millimetres(wizard.TapDrillDepth) + " mm";
                var threadClass = (wizard.ThreadClass ?? "").Trim();
                if (threadClass.Length > 0 && !Regex.IsMatch(threadClass, @"^[0-9][A-Za-z]$")) continue;
                var text = holes.Length.ToString(CultureInfo.InvariantCulture) + "-" + size +
                    (threadClass.Length == 0 ? "" : "-" + threadClass) + depth;
                var x = geometry.Bounds.Right + Offset;
                var y = holes[0].Y + Offset * (1 + row++);
                if (!CanPlace(x, y)) x = geometry.Bounds.Left - Offset;
                if (!CanPlace(x, y) || !InsertVerifiedHoleNote(geometry, holes[0], text, x, y))
                    findings.Add(geometry.View.GetName2() + " · 同面螺纹孔的数量和规格需核对。");
            }
            // 独立建孔必须同时通过同面、向导参数和完整原生标注的比对。
            foreach (var same in singles.GroupBy(s=>(s.Face,s.Text)))
            {
                var first=same.First();
                var set=same.Where(s=>MatchingTaps(first.Spec,s.Spec,first.Hole.Diameter,s.Hole.Diameter)).ToArray();
                if (set.Length<2 || set.Length!=same.Count() || set.Select(s=>s.Owner.Name).Distinct().Count()!=set.Length)
                    continue;
                MergeCosmeticThreads(geometry,first.Owner,first.Spec,set.Select(s=>s.Hole).ToArray(),
                    set.Select(s=>s.Native).ToArray(),set.Length+" x "+first.Text,findings,set.Select(s=>s.Owner).ToArray());
            }
        }
        catch (COMException error) { RecordNativeAnnotation("螺纹孔数量", geometry.View, error); }
    }

    private static long StationKey(Anchor h,bool horizontal) =>
        (long)Math.Round(Coordinate(h,horizontal)/DrawingAnnotationRules.StationTolerance);

    private bool AxisLocated(ViewGeometry g,Anchor h,bool horizontal) =>
        g.Located.Contains((horizontal,StationKey(h,horizontal))) ||
        g.AxisStation[horizontal ? 0 : 1] is double axis &&
        DrawingAnnotationRules.OnDatumAxis(Coordinate(h,horizontal),axis,g.Scale,CommonStation(g.View,horizontal));

    private bool TableContains(ViewGeometry geometry,Anchor h) =>
        tableParent==geometry.View && tableHoles!=null && tableHoles.Any(pair=>
            Math.Abs(pair.X-(h.X-geometry.Bounds.Left-geometry.Border)/geometry.Scale)<=DrawingAnnotationRules.StationTolerance &&
            Math.Abs(pair.Y-(h.Y-geometry.Bounds.Bottom-geometry.Border)/geometry.Scale)<=DrawingAnnotationRules.StationTolerance);

    private void AddMissingThreadLocations(ViewGeometry geometry,Anchor[] holes,List<string> findings)
    {
        if (geometry.Scale <= 0) return;
        holes=holes.Where(h=>!geometry.Indexed.Any(c=>SameCenter(h,c)) &&
            !TableContains(geometry,h)).ToArray();
        if(holes.Length==0) return;
        try
        {
            bool Located(Anchor h,bool x) => AxisLocated(geometry,h,x);
            if (holes.All(h=>Located(h,true) && Located(h,false))) return;
            var existing = Dimensions(geometry.View).ToArray();
            var spans = ReadLinearSpans(geometry.View,existing);
            var corner = CornerDatum(geometry);
            foreach (var horizontal in new[] { true,false })
            {
                if(holes.All(h=>Located(h,horizontal))) continue;
                if(LocationOrigin(geometry,horizontal,corner) is not Anchor origin)
                {
                    findings.Add(geometry.View.GetName2()+" · 螺纹孔缺少明确的公共基准。");
                    continue;
                }
                var missing=PendingStations(geometry,holes,horizontal,origin,existing,spans);
                if(missing.Length==0) continue;
                if(!AddLocations(geometry,missing,origin,horizontal,findings:findings))
                {
                    findings.Add(geometry.View.GetName2()+" · 螺纹孔"+(horizontal ? "水平" : "竖直")+"定位尺寸未能关联公共基准，请复核。");
                    continue;
                }
                if (missing.Any(h => !Close(Coordinate(h,horizontal),Coordinate(origin,horizontal))))
                    RememberStation(geometry.View,horizontal,Coordinate(origin,horizontal));
            }
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("螺纹孔定位",geometry.View,error);
            findings.Add(geometry.View.GetName2()+" · 螺纹孔定位尺寸未能完整核对。");
        }
    }

    private static bool BareThread(IDisplayDimension dimension,IFeature owner,string size,Anchor[] holes,double scale)
    {
        if (dimension.Type2 != (int)swDimensionType_e.swDiameterDimension || dimension.IsHoleCallout() ||
            dimension.GetAnnotation() is not IAnnotation a || a.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            a.IsDangling() || ProtectedDesignDimension(dimension) || dimension.GetOverride() ||
            (dimension.GetDimension2(0)?.Tolerance?.Type ?? (int)swTolType_e.swTolNONE) != (int)swTolType_e.swTolNONE) return false;
        // 只移除无修饰的规格。附带螺距、深度、公差或功能说明的原标必须保留。
        var displayed = Regex.Replace(DisplayText(dimension).ToUpperInvariant(),@"\s+","").Replace("X","×");
        if (displayed != size) return false;
        var source = CosmeticTap(dimension);
        if (source != null) return ReferenceEquals(source,owner);
        // 部分装饰螺纹在投影视图中不返回附着实体。只在实际两箭尖中点、孔位和直径均吻合时消重。
        if (a.GetAttachedEntityCount3() != 0 || dimension.GetDisplayData() is not IDisplayData data ||
            data.GetArrowHeadCount() != 2 || data.GetArrowHeadAtIndex2(0) is not double[] first || first.Length < 3 ||
            data.GetArrowHeadAtIndex2(1) is not double[] last || last.Length < 3 || scale <= 0) return false;
        var diameter = Math.Sqrt(Math.Pow(first[0]-last[0],2)+Math.Pow(first[1]-last[1],2))/scale;
        var nominal = ReadValue(dimension);
        return holes.Any(h => Close((first[0]+last[0])/2,h.X) && Close((first[1]+last[1])/2,h.Y) &&
            (EquivalentValue(diameter,h.Diameter) || EquivalentValue(diameter,nominal)));
    }

    private static bool ThroughThread(ViewGeometry geometry,Anchor hole,double threadDepth)
    {
        var (face,wall) = geometry.OpeningFor(hole);
        if (wall == null || face?.Normal is not double[] normal) return false;
        var far = CircleEdges(wall).Where(rim => SameAxis(hole.Axis,rim.Circle) &&
            AxisDistance(hole.Axis,rim.Circle) > DrawingAnnotationRules.StationTolerance).Take(2).ToArray();
        if (far.Length != 1 || threadDepth + DrawingAnnotationRules.StationTolerance <
            AxisDistance(hole.Axis,far[0].Circle)) return false;
        var exit = AdjacentFaces(far[0].Edge).FirstOrDefault(f => !ReferenceEquals(f,wall));
        return exit != null && ReadEnd(exit,hole.Axis,normal) == DrawingAnnotationRules.HoleEnd.Through;
    }

    private bool TryThreadDiameter(ViewGeometry geometry,IFace2 face,IFeature source,IWizardHoleFeatureData2 wizard,
        Anchor[] holes,int row)
    {
        IDisplayDimension created = null;
        var verified = false;
        try
        {
            var type = (swWzdHoleTypes_e)wizard.Type;
            var blind = type == swWzdHoleTypes_e.swTapBlindCosmeticThread;
            if (!blind && type != swWzdHoleTypes_e.swTapThruThreadThru &&
                type != swWzdHoleTypes_e.swTapThruCosmeticThread) return false;
            if (type == swWzdHoleTypes_e.swTapThruCosmeticThread &&
                wizard.ThreadEndCondition != (int)swWzdHoleThreadEndCondition_e.swEndThreadTypeTHROUGH_ALL &&
                !holes.All(h => ThroughThread(geometry,h,wizard.ThreadDepth))) return false;
            var size = Regex.Replace((wizard.FastenerSize ?? "").ToUpperInvariant(),@"\s+","").Replace("X","×");
            if (!MetricTapSize.IsMatch(size) || holes.Any(h =>
                !EquivalentValue(h.Diameter,holes[0].Diameter) || !ReferenceEquals(geometry.OpeningFor(h).Face,face) ||
                !ReferenceEquals(geometry.OpeningFor(h).Wall?.GetFeature(),source))) return false;
            var grade = (wizard.ThreadClass ?? "").Trim();
            // 公制孔不显示旧向导的英制默认占位等级。其余非默认等级、细牙螺距保留。
            if (grade.Length > 0 && grade != "1B" && grade != "6H" && !Regex.IsMatch(grade,@"^\d+[A-Za-z]$")) return false;
            var text = (holes.Length == 1 ? "" : holes.Length.ToString(CultureInfo.InvariantCulture)+"-") + size;
            if (grade.Length > 0 && grade != "1B" && grade != "6H") text += "-"+grade;
            if (blind)
            {
                var depth = wizard.ThreadDepth;
                if (!(depth > 0 && wizard.TapDrillDepth >= depth)) return false;
                text += DrawingAnnotationRules.NativeNote(" 深 "+Millimetres(depth));
                if (document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) !=
                    (int)swLengthUnit_e.swMM) text += " mm";
            }
            else text += " 通";
            text=DrawingAnnotationRules.WithDistribution(text,holes.Length>=3 && BoltPattern(geometry,holes,out _,out _));

            var duplicates = geometry.OriginalDimensions.Where(d => BareThread(d,source,size,holes,geometry.Scale)).ToArray();
            PluginDiagnosticLog.Record("工程图螺纹候选",source.Name+" · "+text+" · "+type+" · 原规格 "+duplicates.Length);
            var hole = holes[0];
            var pilots = holes.Length==1 ? Dimensions(geometry.View).Where(d =>
                d.Type2==(int)swDimensionType_e.swDiameterDimension && d.GetAnnotation() is IAnnotation a &&
                !a.IsDangling() && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                PlainDiameter(d) && EquivalentValue(ReadValue(d),hole.Diameter) && RefersToHole(d,new[]{hole}))
                .Take(2).ToArray() : Array.Empty<IDisplayDimension>();
            var pilot = DrawingAnnotationRules.CombineThreadPilot(holes.Length,pilots.Length) ? pilots[0] : null;
            var x = geometry.Bounds.Right + 2*Offset;
            var y = hole.Y - Offset*(row+2);
            if (!CanPlace(x,y)) y = hole.Y + Offset*(row+2);
            if (!CanPlace(x,y)) x = geometry.Bounds.Left - 2*Offset;
            if (!CanPlace(x,y) || !TryCreate(geometry,hole.Entity,null,hole.Diameter,swDimensionType_e.swDiameterDimension,
                () => document.AddDiameterDimension2(x,y,0) as IDisplayDimension,d => created=d)) return false;
            // 直径线始终引用真实孔口。M 规格和有效深度来自同一个向导，不把底孔直径改写成螺纹公称直径。
            created.DisplayAsLinear = false;
            created.LeaderVisibility = (int)swLeaderLineVisibility_e.swLeaderLineBoth;
            var prefix = pilot==null ? text : text+"，底孔 <MOD-DIAM>";
            if (pilot==null) created.SetText((int)swDimensionTextParts_e.swDimensionTextAll,text);
            else
            {
                created.SetPrecision3(pilot.GetPrimaryPrecision2(),pilot.GetAlternatePrecision2(),
                    pilot.GetPrimaryTolPrecision2(),pilot.GetAlternateTolPrecision2());
                created.SetText(TextPrefix,prefix);
            }
            if (created.DisplayAsLinear || created.LeaderVisibility != (int)swLeaderLineVisibility_e.swLeaderLineBoth ||
                created.ShowDimensionValue!=(pilot!=null) || created.GetText(TextPrefix)?.Trim()!=prefix ||
                pilot!=null && (!EquivalentValue(ReadValue(created),hole.Diameter) ||
                    created.GetPrimaryPrecision2()!=pilot.GetPrimaryPrecision2()) ||
                created.GetAnnotation() is not IAnnotation annotation || annotation.IsDangling() ||
                annotation.GetAttachedEntityCount3() == 0 || !RefersToHole(created,new[] { hole }))
            {
                PluginDiagnosticLog.Record("工程图螺纹直径复核",source.Name+" · 前缀 "+created.GetText(TextPrefix)+
                    " · 箭头 "+created.LeaderVisibility+" · 显示测量值 "+created.ShowDimensionValue);
                return false;
            }
            verified = true;
            foreach (var duplicate in duplicates) HideDimension(duplicate);
            if (pilot!=null) HideDimension(pilot);
            PluginDiagnosticLog.Record("工程图螺纹直径",source.Name+" · "+text+" · 移除重复规格 "+duplicates.Length+
                (pilot==null ? "" : " · 同一孔口底孔合并"));
            return true;
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("螺纹直径",geometry.View,error);
            return verified;
        }
        finally
        {
            if (!verified && created != null) HideDimension(created);
        }
    }

    private static IFeature CosmeticTap(IDisplayDimension d)
    {
        if (d.Type2!=(int)swDimensionType_e.swDiameterDimension || d.IsHoleCallout() ||
            d.GetDimension2(0)?.GetFeatureOwner() is not IFeature owner || owner.GetTypeName2()!="CosmeticThread") return null;
        return owner.GetOwnerFeature() as IFeature;
    }

    private static bool MatchingTaps(IWizardHoleFeatureData2 a,IWizardHoleFeatureData2 b,double first,double other) =>
        a.Type==b.Type && a.ThreadEndCondition==b.ThreadEndCondition &&
        DrawingAnnotationRules.SameThroughTap(a.FastenerSize,b.FastenerSize,a.ThreadClass,b.ThreadClass,
            a.ThreadDepth,b.ThreadDepth,first,other);

    private void MergeCosmeticThreads(ViewGeometry view,IFeature feature,IWizardHoleFeatureData2 wizard,
        Anchor[] holes,IDisplayDimension[] native,string rendered,List<string> findings,IFeature[] sources=null)
    {
        if (holes.Length<2 || (swWzdHoleTypes_e)wizard.Type!=swWzdHoleTypes_e.swTapThruCosmeticThread ||
            !MetricTapSize.IsMatch(wizard.FastenerSize?.Trim()??"") ||
            !DrawingAnnotationRules.CoversThreadGroup(rendered,wizard.FastenerSize,holes.Length) ||
            holes.Any(h=>!EquivalentValue(h.Diameter,holes[0].Diameter))) return;
        var seed=sources!=null ? holes : holes.Where(h=>ReferenceEquals(view.OpeningFor(h).Wall?.GetFeature(),feature)).ToArray();
        var owners=sources ?? new[]{feature};
        var duplicates=view.OriginalDimensions.Where(d=>owners.Contains(CosmeticTap(d))).ToArray();
        PluginDiagnosticLog.Record("工程图同面螺纹候选",feature.Name+" · 种子 "+seed.Length+" · 孔 "+holes.Length+
            " · 装饰螺纹 "+duplicates.Length+" · 标注 "+rendered+" · 可替换 "+duplicates.Count(PlainDiameter));
        if (seed.Length<2 || holes.Length%seed.Length!=0 || duplicates.Length!=seed.Length && duplicates.Length!=0 ||
            duplicates.Any(d=>!PlainDiameter(d) || !DrawingAnnotationRules.HasThreadSize(DisplayText(d),wizard.FastenerSize))) return;
        // 保留向导解析出的螺纹等级和两个通孔信息。遇到附加公差、深度或特殊标记时不简化原生标注。
        var raw=Regex.Replace(rendered,@"\s","").Replace("<MOD-DIAM>","⌀").Replace("完全贯穿","通").Replace("贯穿","通");
        var size=Regex.Replace(wizard.FastenerSize.ToUpperInvariant(),@"\s","").Replace("X","×");
        var design=Regex.Match(raw,@"^\d+[xX×-](?:⌀[\d.,]+通)?(?<spec>"+Regex.Escape(size)+@"(?:-\d+[A-Za-z])?)通(?:⌀[\d.,]+通)?$");
        if (!design.Success || !DrawingAnnotationRules.MentionsDiameter(raw,holes[0].Diameter)) return;
        var label=DrawingAnnotationRules.ThreadQuantity(seed.Length,holes.Length,design.Groups["spec"].Value);
        var hole=seed.OrderByDescending(h=>h.X).ThenByDescending(h=>h.Y).First();
        var x=view.Bounds.Right+Offset;
        var y=hole.Y+2*Offset;
        if (!CanPlace(x,y)) x=view.Bounds.Left-Offset;
        IDisplayDimension grouped=null;
        var prefix=label+" 通，底孔 <MOD-DIAM>";
        if (!CanPlace(x,y) || !TryCreate(view,hole.Entity,null,hole.Diameter,swDimensionType_e.swDiameterDimension,
            ()=>document.AddDiameterDimension2(x,y,0) as IDisplayDimension, d=>{
                grouped=d;
                d.SetText(TextPrefix,prefix);
                d.SetText(TextSuffix," 通");
            })) return;
        if (grouped.GetText(TextPrefix)!=prefix || grouped.GetAnnotation() is not IAnnotation a ||
            a.GetAttachedEntityCount3()==0 || !RefersToHole(grouped,seed))
        {
            HideDimension(grouped);
            findings.Add(view.View.GetName2()+" · 螺纹组引线未能关联原孔，已保留原孔标注。");
            return;
        }
        foreach (var callout in native) HideDimension(callout);
        foreach(var d in duplicates) HideDimension(d);
        PluginDiagnosticLog.Record("工程图同面螺纹",feature.Name+" · "+label+" · 移除重复规格 "+duplicates.Length);
    }

    private static bool IsThreadOrCountersink(string type) =>
        type.StartsWith("swTap", StringComparison.Ordinal) && !type.StartsWith("swTapered", StringComparison.Ordinal) ||
        type.StartsWith("swPipeTap", StringComparison.Ordinal) || type.StartsWith("swCounterSink", StringComparison.Ordinal) ||
        type.StartsWith("swCounterSunk", StringComparison.Ordinal);

    private bool AddWizardCallout(ViewGeometry geometry, Anchor hole, int row, out string rendered,out IDisplayDimension native,
        Func<IDisplayDimension,string,bool> verify=null)
    {
        native=null;
        rendered = string.Empty;
        var x = geometry.Bounds.Right + Offset;
        var y = hole.Y + Offset * (1 + row);
        if (!CanPlace(x, y)) x = geometry.Bounds.Left - Offset;
        if (!CanPlace(x, y)) return false;
        document.ClearSelection2(true);
        try
        {
            if (!geometry.View.SelectEntity(hole.Entity, false)) return false;
            var callout = ((IDrawingDoc)document).AddHoleCallout2(x, y, 0) as IDisplayDimension;
            if (callout == null) return false;
            if (callout.IsHoleCallout() && callout.GetAnnotation() is IAnnotation a &&
                !a.IsDangling() && a.GetAttachedEntityCount3() > 0)
            {
                rendered = DisplayText(callout);
                if(verify==null || verify(callout,rendered))
                {
                    native=callout;
                    return true;
                }
            }
            if (callout.GetAnnotation() is not IAnnotation invalid || !invalid.Select3(false, null) ||
                !document.Extension.DeleteSelection2(0)) throw new DrawingToolException("无法撤除未关联的孔标注，草稿未保存。");
            return false;
        }
        finally { document.ClearSelection2(true); }
    }

    private static double[] PlanarRimNormal(IEdge edge) =>
        (edge.GetTwoAdjacentFaces2() as object[] ?? Array.Empty<object>()).OfType<IFace2>()
            .FirstOrDefault(face => (face.GetSurface() as ISurface)?.IsPlane() == true)?.Normal as double[];
}
