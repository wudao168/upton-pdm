using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private const int TextPrefix = (int)swDimensionTextParts_e.swDimensionTextPrefix;

    // 仅建立图纸级关联直径。模型导入尺寸的公差、格式、文本均保持原样，失败时仍显示原件。
    private bool InlineHoleEnd(ViewGeometry view,Anchor rim,IDisplayDimension source,Anchor[] members,string end)
    {
        if(ProtectedDesignDimension(source) || !source.ShowDimensionValue ||
            source.GetAnnotation() is not IAnnotation old || old.GetPosition() is not double[] p || p.Length<2 ||
            DimensionParameter(source)?.Tolerance is not IDimensionTolerance tol) return false;
        var prefix=source.GetText(TextPrefix)??"";
        if(!string.IsNullOrWhiteSpace(prefix) && prefix!="<MOD-DIAM>" ||
            !string.IsNullOrWhiteSpace(source.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutAbove)) ||
            !string.IsNullOrWhiteSpace(source.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutBelow))) return false;
        if(PreferNativeHole(view,rim,p[0],p[1],new DrawingAnnotationRules.NativeHole(members.Length,rim.Diameter,end),
            out _,d=>SameTolerance(source,tol,d) &&
                    DrawingAnnotationRules.PreservesFit(DisplayText(source),DisplayText(d)),members:members))
        {
            HideDimension(source);
            return true;
        }
        return false;
    }

    private bool AddHoleQuantity(ViewGeometry geometry, Anchor[] circles, string termination, int row, List<string> findings,string scope="")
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
                if (qualified.Length != 1 || qualified[0].IsHoleCallout() || qualified[0].GetOverride())
                {
                    if(DrawingAnnotationRules.InlinePlainDepth(termination) && !qualified.Any(d=>
                        !d.GetOverride() && new DrawingAnnotationRules.NativeHole(circles.Length,circles[0].Diameter,termination)
                            .Conflict(DisplayText(d)).Length==0))
                    {
                        if(circles.Length==1 && QueueBlindDepth(geometry,circles[0])) return true;
                        findings.Add(geometry.View.GetName2()+" · H52 已有孔标注未核实有效孔深，请核对 "+termination+"。");
                    }
                    return true;
                }
                var original = DisplayText(qualified[0]);
                var previous=qualified[0].GetText(TextSuffix) ?? "";
                if (!DrawingAnnotationRules.MayAppendEnd(original,previous,termination)) return true;
                // 导入尺寸可能驱动模型，不能写其前后缀。仅给已核实孔口添加图纸级关联说明。
                if (!EquivalentValue(ReadValue(qualified[0]),circles[0].Diameter)) return true;
                var target=circles.FirstOrDefault(h=>RefersToHole(qualified[0],new[]{h}));
                if (target.Entity==null) return true;
                var through=DrawingAnnotationRules.InlineThrough(termination);
                var depth=DrawingAnnotationRules.InlinePlainDepth(termination);
                var unit=depth && document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) !=
                    (int)swLengthUnit_e.swMM ? " mm" : "";
                if(through || depth)
                {
                    if(InlineHoleEnd(geometry,target,qualified[0],circles,termination+unit)) return true;
                    if(depth && circles.Length==1 && QueueBlindDepth(geometry,target)) return true;
                    if(depth && DrawingAnnotationRules.FitEvidence(original) &&
                        DrawingAnnotationRules.HoleCountMatches(original,circles.Length) &&
                        DrawingAnnotationRules.PreservesFit(scope,original) &&
                        Profile(geometry,target) is HoleProfile profile &&
                        profile.End is DrawingAnnotationRules.HoleEnd.Flat or DrawingAnnotationRules.HoleEnd.DrillPoint && profile.ExitCircle!=null &&
                        !pendingFitDepths.Any(item=>ReferenceEquals(item.Hole.Wall,profile.Wall)))
                    {
                        pendingFitDepths.Add((geometry,profile));
                        return true;
                    }
                    findings.Add(geometry.View.GetName2()+" · 已保留原孔径和公差，请核对直径后的通孔或孔深说明。");
                    if(through) return true;
                }
                if(!depth) findings.Add(geometry.View.GetName2()+" · SW32 请核对原孔标注的加工范围与终止条件。");
                return true;
            }
            var group = circles.OrderByDescending(circle => circle.X).ThenByDescending(circle => circle.Y).ToArray();
            var diameter = group[0].Diameter;
            var opposite=group.Length==1 && DrawingAnnotationRules.SeparateThrough(termination) &&
                !DrawingAnnotationRules.IsSingleWallText(termination)
                ? ExistingOppositeHoleCallout(geometry,group[0],dimensions) : null;
            if(opposite!=null && DrawingInspection.Protected(opposite)) return true;
            var oppositeText=opposite==null?null:NormalizedHoleCallout(DisplayText(opposite));
            var type = swDimensionType_e.swDiameterDimension;
            var related = dimensions.Where(dimension =>
                dimension.Type2 == (int)type && EquivalentValue(ReadValue(dimension), diameter)
                && PlainDiameter(dimension) && RefersToHole(dimension, group)).ToArray();
            var count = group.Length > 1 ? group.Length.ToString(CultureInfo.InvariantCulture) + "-" : "";
            var center = group[0];
            var x = geometry.Bounds.Right + Offset;
            var y = Math.Min(geometry.Bounds.Top, center.Y + Offset) - row*Offset;
            var displayEnd=DrawingAnnotationRules.WithDistribution(termination,
                group.Length>=3 && BoltPattern(geometry,group,out _,out _));
            var routing = HoleRouting(geometry,dimensions);
            var ordinate = dimensions.Any(IsOrdinate) || routing.Dense;
            if (ordinate || group.Length>1 || DrawingAnnotationRules.FitRequired(scope))
            {
                var obstacles = dimensions.Select(d => DrawingDimensionLabel.Read(geometry.View, d, d.GetAnnotation() as IAnnotation))
                    .Where(label => label != null).ToArray();
                var callout = count + "⌀" + DrawingAnnotationRules.PatternNumber(diameter*1000) + " " + displayEnd;
                if (document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) != (int)swLengthUnit_e.swMM)
                    callout += " mm";
                var style=ToleranceStyle(swDimensionType_e.swDiameterDimension,true);
                if(!(style.Main>0))
                {
                    findings.Add(geometry.View.GetName2()+" · SW12 未读到孔标注字高，请核对孔口排版。");
                    return false;
                }
                var halfWidth = Math.Max(Offset, DrawingAnnotationRules.InkWidth(callout,style.Main)/2);
                var route=HoleExit(geometry,group,row,obstacles,halfWidth,routing,related.Length!=0);
                if (route.Hole.Entity != null)
                {
                    center = route.Hole;
                    x = route.X;
                    y = route.Y;
                    // 仅指定孔口与文字位置，引线形式和箭头数量由模板决定。
                }
            }
            if(termination.Length>0 && PreferNativeHole(geometry,center,x,y,
                new DrawingAnnotationRules.NativeHole(group.Length,diameter,termination,uniform:displayEnd!=termination),out var rendered,
                extraCheck:d=>(!DrawingAnnotationRules.FitEvidence(scope) ||
                    DrawingAnnotationRules.PreservesFit(scope,DisplayText(d))) &&
                    (opposite==null || SameNativeHoleDefinition(opposite,d) &&
                        oppositeText==NormalizedHoleCallout(DisplayText(d))),
                members:group,issues:findings))
            {
                if(DrawingAnnotationRules.FitRequired(scope) &&
                    (!DrawingAnnotationRules.FitEvidence(rendered) || !DrawingAnnotationRules.PreservesFit(scope,rendered)))
                {
                    findings.Add(geometry.View.GetName2()+" · H78 原生孔标注的配合或偏差待核实，保留独立关联尺寸。");
                    return true;
                }
                foreach(var d in related) HideDimension(d);
                return true;
            }
            if(opposite!=null)
            {
                findings.Add(geometry.View.GetName2()+" · H72 未能在可见端圆复用完整规格，保留原生通孔标注。");
                return true;
            }
            if(group.Length==1 && related.Length!=0 && DrawingAnnotationRules.InlinePlainDepth(termination) &&
                QueueBlindDepth(geometry,center)) return true;
            if (related.Length==0 && TryRepresentativeDetail(geometry,group,displayEnd,findings)) return true;
            findings.Add(geometry.View.GetName2()+" · SW32 ⌀"+Millimetres(diameter)+" 未能核实原生孔标注，保留原有尺寸，请核对数量及终止条件。");
            return false;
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
        var tolerance = DimensionParameter(dimension)?.Tolerance;
        if (tolerance?.Type != (int)swTolType_e.swTolNONE) return false;
        return PlainDiameterText(dimension);
    }

    private static bool PlainDiameterText(IDisplayDimension dimension)
    {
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
            var entities = annotation!=null && audit!=null ? audit.Attached(annotation) :
                annotation?.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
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
            if (face.GetSurface() is not ISurface cylinder) return null;
            if(cylinder.IsCone())
            {
                var throat=ConeThroat(face,feature);
                if(throat.Cylinder==null) return null;
                var owner=HoleSource(throat.Cylinder);
                if(owner?.GetTypeName2()!="HoleWzd" || HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 hole)
                    return null;
                var kind=(swWzdHoleTypes_e)hole.Type;
                var matches=throat.Slot ? ThroughConeSlot(kind) : ThroughRoundCone(kind) || BlindRoundCone(kind);
                return matches ? owner : null;
            }
            if(!cylinder.IsCylinder() || cylinder.CylinderParams is not double[] axis) return null;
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

    private void AddThreadedHoleQuantities(ViewGeometry geometry, List<string> findings,List<Func<IView,bool>> tapDepths)
    {
        if (geometry.Circles.Count == 0) return;
        try
        {
            var groups = geometry.Circles.Where(h=>!FaceTableCovers(geometry,h)).Select(hole =>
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
            DrawingDimensionLabel[] routingLabels=null;
            var combined=new HashSet<object>();
            if(groups.Length>1 && taps.Length>1)
            foreach(var (members,definition,end) in RelatedTapSets(geometry))
            {
                if(members.Any(h=>FaceTableCovers(geometry,h))) continue;
                geometry.TapCenterRows.Add(members);
                // 若几个完整原生阵列各自占独立区域，向导只能保证本阵列的数量，直接按阵列标注。
                if(SeparateTapArrays(geometry,members) || HasWrittenHoleQuantity(geometry,members) ||
                    HasQualifiedHoleDimension(geometry,members)) continue;
                var route=HoleExit(geometry,members,row,routingLabels??=ThreadObstacles(geometry));
                if(route.Hole.Entity==null) continue;
                var spec=new DrawingAnnotationRules.NativeHole(members.Length,route.Hole.Diameter,
                    end==DrawingAnnotationRules.TapExtent.Through?DrawingAnnotationRules.ThroughLabel:
                        "深"+Millimetres(definition.ThreadDepth),definition.FastenerSize,
                    uniform:members.Length>=3 && BoltPattern(geometry,members,out _,out _),
                    grade:definition.ThreadClass??"");
                if(!PreferNativeHole(geometry,route.Hole,route.X,route.Y,spec,out _,
                    limitedTap:end==Rules.TapExtent.Depth || (swWzdHoleTypes_e)definition.Type==swWzdHoleTypes_e.swTapThruCosmeticThread,members:members,issues:findings))
                {
                    findings.Add(geometry.View.GetName2()+" · H72 "+definition.FastenerSize+" 合并孔数或规格未核实，按原向导分别标注。");
                    continue;
                }
                routingLabels=null;
                combined.UnionWith(members.Select(h=>h.Entity));
                AddPatternNote(geometry,members,findings);
                row++;
            }
            foreach (var group in groups)
            {
                var feature = group.First().Feature;
                var type = geometry.WizardKind(feature);
                if (!IsThreadOrCountersink(type) || HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 wizard) continue;
                var holes = group.Select(item => item.Hole).OrderByDescending(hole => hole.Diameter)
                    .GroupBy(hole => (Math.Round(hole.X / EntityTolerance), Math.Round(hole.Y / EntityTolerance)))
                    .Select(station => station.First()).OrderByDescending(hole => hole.X).ToArray();
                if(holes.All(h=>combined.Contains(h.Entity))) continue;
            if(holes.Length>1 && !CompatibleOpeningControls(geometry,holes))
            {
                findings.Add(geometry.View.GetName2()+" · D245 "+feature.Name+" 孔组公差不同或未核实，保留各孔原标，请分别核对。");
                continue;
            }
                AddPatternNote(geometry, holes, findings);
                var checkTap=(swWzdHoleTypes_e)wizard.Type is swWzdHoleTypes_e.swTapThruCosmeticThread or
                    swWzdHoleTypes_e.swTapThruThreadThru or swWzdHoleTypes_e.swTapBlindCosmeticThread;

                var pilotSize = type.StartsWith("swCounterSink",StringComparison.Ordinal)
                    ? (BlindRoundCone((swWzdHoleTypes_e)wizard.Type) ? wizard.HoleDiameter : wizard.ThruHoleDiameter) : 0;
                CollectMarkGroup(geometry,holes,group.Key.Face,type+" "+wizard.FastenerSize,pilotSize);
                var existing = geometry.OriginalDimensions.Where(dimension => dimension.IsHoleCallout() &&
                    RefersToHole(dimension, holes)).ToArray();
                // A native callout may carry class, handedness or an explicit tolerance. Leave those callouts intact.
                if(!checkTap && (existing.Length!=0 || HasWrittenHoleQuantity(geometry,holes))) continue;
                if(checkTap)
                {
                    var prior=existing.Where(d=>d.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                        a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !d.GetOverride())
                        .Select(DisplayText).Where(t=>DrawingAnnotationRules.HasThreadSize(t,wizard.FastenerSize)).ToList();
                    if(HasWrittenHoleQuantity(geometry,holes))
                        prior.AddRange((geometry.View.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>()
                            .Where(n=>n.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                                a.GetAttachedEntities3() is object[] refs && holes.Any(h=>refs.Contains(h.Entity)))
                            .Select(n=>n.GetText()).Where(t=>DrawingAnnotationRules.HasThreadSize(t,wizard.FastenerSize)));
                    if(prior.Count>0 && (holes.Length==1 || prior.Any(t=>!Rules.BareMetricThread(t))))
                    {
                        if(!prior.Any(t=>DrawingAnnotationRules.HoleCountMatches(t,holes.Length) &&
                            holes.All(h=>DrawingAnnotationRules.VerifiedThreadLabel(t,wizard.FastenerSize,
                                wizard.ThreadDepth,TapWall(geometry,h,wizard),wizard.ThreadClass))))
                            findings.Add(geometry.View.GetName2()+" · H74 "+feature.Name+" 已有螺纹标注，请核对数量、等级及有效深度。");
                        continue;
                    }
                }
                // 保留已有公差和功能尺寸；单独的底孔直径不能证明已经标注了螺纹。
                if (type.StartsWith("swCounter",StringComparison.Ordinal) &&
                    holes.Any(hole => HasQualifiedHoleDimension(geometry,hole))) continue;
                // 同一特征先以实际孔口核对原生孔标注。
                // 同面多个独立建孔继续按下方完整的原生加工标注比对，避免提前拆散。
                var scoped = DrawingAnnotationRules.HasSpecialHoleScope(group.Key.Name);
                var exit=holes.Length>1 ? HoleExit(geometry,holes,row,routingLabels??=ThreadObstacles(geometry)):default;
                if (!scoped && type.StartsWith("swTap",StringComparison.Ordinal) && groups.Count(g => g.Key.Name == group.Key.Name) == 1 &&
                    (holes.Length > 1 || !groups.Any(g => g.Key.Name!=group.Key.Name &&
                        ReferenceEquals(g.Key.Face,group.Key.Face) && geometry.WizardKind(g.First().Feature).StartsWith("swTap",StringComparison.Ordinal) &&
                        HoleDefinitions.Get(g.First().Feature) is IWizardHoleFeatureData2 other &&
                        MatchingTaps(wizard,other,holes[0].Diameter,g.First().Hole.Diameter))) &&
                    TryThreadDiameter(geometry,group.Key.Face,feature,wizard,holes,row,tapDepths,findings,ref exit))
                {
                    routingLabels=null;
                    row++;
                    continue;
                }
                // R02/R03. 原生孔标注按向导带入管螺纹制式、等级、螺距及锥口角度。
                {
                    var edge = exit.Hole.Entity!=null?exit.Hole:holes[0];
                    if (type.StartsWith("swCounter", StringComparison.Ordinal))
                    {
                        var coneMouth = geometry.Circles.Where(c => SameCenter(c, edge) && SameAxis(c.Axis, edge.Axis) &&
                            AdjacentFaces(c.Entity).Any(f => f.GetSurface() is ISurface surface && surface.IsCone() &&
                                (ReferenceEquals(f.GetFeature(), feature) ||
                                 ReferenceEquals(geometry.Owner(f),feature) &&
                                 geometry.OpeningFor(c).Face?.Normal is double[] outward &&
                                 ReferenceEquals(VerifiedConeMouth(f,c.Axis,outward,false).Owner,feature))))
                            .OrderByDescending(c => c.Diameter).FirstOrDefault();
                        if (coneMouth.Entity == null) continue;
                        edge = coneMouth;
                    }
                    bool ValidTapDepth(IDisplayDimension candidate,string text) =>
                        !checkTap || RefersToHole(candidate,new[]{edge}) &&
                        (scoped && DrawingAnnotationRules.HasThreadSize(text,wizard.FastenerSize) ||
                        (document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)==(int)swLengthUnit_e.swMM &&
                        DrawingAnnotationRules.HoleCountMatches(text,holes.Length) &&
                        holes.All(h=>DrawingAnnotationRules.VerifiedThreadLabel(text,wizard.FastenerSize,wizard.ThreadDepth,
                        TapWall(geometry,h,wizard),wizard.ThreadClass))));
                    if (!AddWizardCallout(geometry, edge, row++, out var rendered,out var created,ValidTapDepth,
                        exit.Hole.Entity==null ? null : (exit.X,exit.Y)))
                    {
                        if(checkTap && TapWall(geometry,edge,wizard)==DrawingAnnotationRules.TapExtent.Depth &&
                            DrawingAnnotationRules.ConflictingTapDepth(rendered,wizard.FastenerSize,wizard.ThreadDepth))
                            findings.Add(geometry.View.GetName2()+" · H42 「"+feature.Name+"」原生孔标注为「"+
                                DrawingAnnotationRules.FindingLabel(rendered)+"」，孔向导有效螺纹深度为 "+Millimetres(wizard.ThreadDepth)+
                                " 毫米，未采用冲突标注，请核对螺纹特征和孔标注文件。");
                        else findings.Add(geometry.View.GetName2() + " · " + feature.Name + " 的孔标注需按原设计规格复核。");
                    }
                    else if (scoped || DrawingAnnotationRules.HasSpecialHoleScope(rendered))
                    {
                        // 特殊加工交给孔向导保留原规格。不能从特征名推断螺套材质、底孔或有效长度。
                        if (scoped && !DrawingAnnotationRules.HasSpecialHoleScope(rendered))
                            findings.Add(geometry.View.GetName2() + " · " + feature.Name + " 的特殊孔加工说明需与原设计核对。");
                    }
                    else if(checkTap && !DrawingAnnotationRules.HoleCountMatches(rendered,holes.Length))
                        findings.Add(geometry.View.GetName2()+" · SW32 "+feature.Name+" 请核对原生螺纹标注的数量和规格。");
                    else if(created!=null && checkTap && !scoped && holes.Length>1)
                    {
                        ExtendGroupLeaders(geometry,created,edge,holes,findings);
                        CaptureWizardGroup(geometry,created,holes,wizard);
                    }
                    if(created!=null) routingLabels=null;
                }
            }
            if(taps.Length>0)
            {
                ReadExistingThreadGroups(geometry,geometry.OriginalDimensions);
                if(nativeMembers.Keys.Any(k=>k.View==geometry.View.GetName2()))
                    ReviewThreadLeaders(geometry.View,null,findings,geometry);
            }
        }
        catch (COMException error) { RecordNativeAnnotation("螺纹孔数量", geometry.View, error); }
    }

    // 位置共享的范围是当前投影中的实体加工面。未读到面时只承认同一实际边。
    private static object StationOwner(ViewGeometry g,Anchor hole) =>
        hole.Entity is IEdge && hole.Axis!=null && hole.Diameter>0
            ? (object)g.OpeningFor(hole).Face??hole.Entity : hole.Entity;
    private static (object Face,long At) StationKey(ViewGeometry g,Anchor h,bool horizontal) =>
        (StationOwner(g,h),(long)Math.Round(Coordinate(h,horizontal)/(DrawingAnnotationRules.StationTolerance*
            (DrawingAnnotationRules.Positive(g.Scale)?g.Scale:1))));

    private bool AxisLocated(ViewGeometry g,Anchor h,bool horizontal) =>
        g.Located.Contains((horizontal,StationKey(g,h,horizontal))) ||
        g.AxisStation[horizontal ? 0 : 1] is double axis &&
        DrawingAnnotationRules.OnDatumAxis(Coordinate(h,horizontal),axis,g.Scale,CommonStation(g.View,horizontal));

    private void AddMissingThreadLocations(ViewGeometry geometry,Anchor[] holes,List<string> findings,string kind="螺纹孔")
    {
        if (geometry.Scale <= 0) return;
        holes=holes.Where(h=>!geometry.Indexed.Any(c=>SameCenter(h,c)) &&
            !SkipAutomaticHoleLocation(geometry,h)).ToArray();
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
                var ordinary=!geometry.LinkedLocations && !faceTables.ContainsKey(geometry.View) &&
                    !manualTableLocations.ContainsKey(geometry.View);
                if(LocationOrigin(geometry,horizontal,kind=="沉孔"?FindMainCircle(geometry)??corner:corner,ordinary) is not Anchor origin)
                {
                    findings.Add(geometry.View.GetName2()+" · "+kind+"缺少明确的公共基准。");
                    continue;
                }
                var missing=PendingStations(geometry,holes,horizontal,origin,existing,spans);
                if(missing.Length==0) continue;
                if(QueueLocations(geometry,missing,origin,horizontal,findings)) continue;
                if(!AddLocations(geometry,missing,origin,horizontal,findings:findings,verifyHole:ordinary))
                {
                    findings.Add(geometry.View.GetName2()+" · "+kind+""+(horizontal ? "水平" : "竖直")+"定位尺寸未能关联公共基准，请复核。");
                    continue;
                }
                if (missing.Any(h => !Close(Coordinate(h,horizontal),Coordinate(origin,horizontal))))
                    RememberStation(geometry.View,horizontal,Coordinate(origin,horizontal));
            }
        }
        catch (COMException error)
        {
            RecordNativeAnnotation(kind+"定位",geometry.View,error);
            findings.Add(geometry.View.GetName2()+" · "+kind+"定位尺寸未能完整核对。");
        }
    }

    private static bool BareThread(IDisplayDimension dimension,IFeature owner,string size,Anchor[] holes,double scale)
    {
        if (dimension.Type2 != (int)swDimensionType_e.swDiameterDimension || dimension.IsHoleCallout() ||
            dimension.GetAnnotation() is not IAnnotation a || a.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            a.IsDangling() || ProtectedDesignDimension(dimension) || dimension.GetOverride() ||
            DimensionParameter(dimension)?.Tolerance?.Type != (int)swTolType_e.swTolNONE) return false;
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

    // H71 只认当前入口的同一段内壁。相交曲线允许分段，不能有第三个邻面或对侧出口。
    private static bool MeetsBore(IFace2 entrance,IFace2 wall,double[] axis,out double[] cross)
    {
        cross=null;
        if(axis==null || axis.Length<7 || !IsInternalCylinder(wall,axis,axis[6]*2) ||
            wall.GetEdges() is not object[] edges) return false;
        IFace2 bore=null;
        bool mouth=false;
        foreach(var edge in edges.OfType<IEdge>())
        foreach(var adjacent in AdjacentFaces(edge))
        {
            if(ReferenceEquals(adjacent,wall)) continue;
            if(ReferenceEquals(adjacent,entrance)) { mouth=true; continue; }
            if(bore!=null && !ReferenceEquals(bore,adjacent)) return false;
            if(!adjacent.FaceInSurfaceSense() || adjacent.GetSurface() is not ISurface s ||
                !s.IsCylinder() || s.CylinderParams is not double[] {Length:>=7} other ||
                other[6]<=axis[6] || Math.Abs(axis[3]*other[3]+axis[4]*other[4]+axis[5]*other[5])>1e-6)
                return false;
            bore=adjacent;
            cross=other;
        }
        return mouth && bore!=null;
    }

    private static DrawingAnnotationRules.TapExtent TapWall(IFace2 face, IFace2 wall,double[] axis,
        IWizardHoleFeatureData2 wizard)
    {
        if(wall==null || face?.Normal is not double[] normal || axis==null)
            return DrawingAnnotationRules.TapExtent.Unverified;
        var type=(swWzdHoleTypes_e)wizard.Type;
        if(type==swWzdHoleTypes_e.swTapThruCosmeticThread &&
            wizard.ThreadEndCondition==(int)swWzdHoleThreadEndCondition_e.swEndThreadTypeTHROUGH_NEXT &&
            MeetsBore(face,wall,axis,out _)) return DrawingAnnotationRules.TapExtent.CrossHole;
        var limited=type==swWzdHoleTypes_e.swTapBlindCosmeticThread ||
            type==swWzdHoleTypes_e.swTapThruCosmeticThread &&
            wizard.ThreadEndCondition==(int)swWzdHoleThreadEndCondition_e.swEndThreadTypeBLIND;
        var far=CircleEdges(wall).Where(r=>SameAxis(axis,r.Circle) &&
            AxisDistance(axis,r.Circle)>DrawingAnnotationRules.StationTolerance).Take(2).ToArray();
        if(far.Length!=1)
        {
            // 相交孔会截断底孔端圆。盲孔只保留向导内已明确的有效深度，不推断贯穿。
            return limited &&
                wizard.ThreadDepth>0 && wizard.TapDrillDepth>=wizard.ThreadDepth ?
                DrawingAnnotationRules.TapExtent.Depth:DrawingAnnotationRules.TapExtent.Unverified;
        }
        var length=AxisDistance(axis,far[0].Circle);
        var exit=AdjacentFaces(far[0].Edge).FirstOrDefault(f=>!ReferenceEquals(f,wall));
        var throughType=type is swWzdHoleTypes_e.swTapThruCosmeticThread or swWzdHoleTypes_e.swTapThruThreadThru;
        var depth=wizard.ThreadDepth;
        if(type==swWzdHoleTypes_e.swTapThruThreadThru && depth==0) depth=length;
        // 反向法线也可能属于较大内腔的台肩。只有确认为出口时才允许写通孔。
        var through=throughType && exit!=null && ReadEnd(exit,axis,normal)==DrawingAnnotationRules.HoleEnd.Through &&
            !CircleEdges(exit,false).Any(r=>r.Circle[6]>axis[6]+EntityTolerance && SameAxis(axis,r.Circle) &&
                AdjacentFaces(r.Edge).Any(f=>IsInternalCylinder(f,r.Circle,r.Circle[6]*2)));
        return DrawingAnnotationRules.ThreadLimit(limited,throughType,through,length,depth);
    }

    private sealed partial class ViewGeometry
    {
        internal readonly Dictionary<(object Rim,IWizardHoleFeatureData2 Wizard),DrawingAnnotationRules.TapExtent> TapLimits=new();
    }

    private static DrawingAnnotationRules.TapExtent TapWall(ViewGeometry geometry,Anchor rim,IWizardHoleFeatureData2 wizard)
    {
        if(geometry.TapLimits.TryGetValue((rim.Entity,wizard),out var known)) return known;
        var (face,wall)=geometry.OpeningFor(rim);
        return geometry.TapLimits[(rim.Entity,wizard)]=TapWall(face,wall,rim.Axis,wizard);
    }

    private static bool SeparateTapArrays(ViewGeometry geometry,Anchor[] members)
    {
        var groups=members.GroupBy(h=>geometry.Owner(geometry.OpeningFor(h).Wall)).ToArray();
        if(groups.Length<2 || groups.Any(x=>x.Key==null || x.Count()<2)) return false;
        var regions=groups.Select(row=>new DrawingBounds(row.Min(h=>h.X),row.Min(h=>h.Y),
            row.Max(h=>h.X),row.Max(h=>h.Y))).ToArray();
        var clearance=members.Max(h=>h.Diameter)*geometry.Scale;
        return regions.SelectMany((a,i)=>regions.Skip(i+1).Select(b=>
            a.Right+clearance<b.Left || b.Right+clearance<a.Left ||
            a.Top+clearance<b.Bottom || b.Top+clearance<a.Bottom)).All(separate=>separate);
    }

    // H72 独立向导可在同一真实入口面合组。按整个向导核实，不截取其中一部分凑数量。
    private IEnumerable<(Anchor[] Holes,IWizardHoleFeatureData2 Wizard,DrawingAnnotationRules.TapExtent End)>
        RelatedTapSets(ViewGeometry view)
    {
        var sets=new List<(List<Anchor> Holes,IFace2 Face,IWizardHoleFeatureData2 Wizard,
            DrawingAnnotationRules.TapExtent End,int Owners)>();
        foreach(var row in view.Circles.Select(h=>(Hole:h,Opening:view.OpeningFor(h)))
            .Where(p=>p.Opening.Face!=null && p.Opening.Wall!=null)
            .GroupBy(p=>(p.Opening.Face,Owner:view.Owner(p.Opening.Wall))))
        {
            var owner=row.Key.Owner;
            if(owner==null || view.WizardKind(owner)?.StartsWith("swTap",StringComparison.Ordinal)!=true ||
                DrawingAnnotationRules.HasSpecialHoleScope(owner.Name) ||
                HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 wizard ||
                (swWzdHoleTypes_e)wizard.Type is not (swWzdHoleTypes_e.swTapBlindCosmeticThread or
                    swWzdHoleTypes_e.swTapThruThreadThru or swWzdHoleTypes_e.swTapThruCosmeticThread) ||
                !MetricTapSize.IsMatch(wizard.FastenerSize??"")) continue;
            var members=row.Select(p=>p.Hole).GroupBy(h=>h.Entity).Select(g=>g.First()).ToArray();
            var end=TapWall(view,members[0],wizard);
            if(end is not (DrawingAnnotationRules.TapExtent.Depth or DrawingAnnotationRules.TapExtent.Through) ||
                members.Any(h=>OpeningRequirements(view).ContainsKey(h.Entity) ||
                    !EquivalentValue(h.Diameter,members[0].Diameter) || TapWall(view,h,wizard)!=end)) continue;
            var i=sets.FindIndex(s=>ReferenceEquals(s.Face,row.Key.Face) && s.End==end &&
                MatchingTaps(wizard,s.Wizard,members[0].Diameter,s.Holes[0].Diameter) &&
                Math.Abs(wizard.TapDrillDepth-s.Wizard.TapDrillDepth)<=DrawingAnnotationRules.StationTolerance);
            if(i<0) sets.Add((members.ToList(),row.Key.Face,wizard,end,1));
            else
            {
                var s=sets[i];
                s.Holes.AddRange(members);
                sets[i]=(s.Holes,s.Face,s.Wizard,s.End,s.Owners+1);
            }
        }
        foreach(var s in sets.Where(s=>s.Owners>1))
        {
            var holes=s.Holes.ToArray();
            if(holes.Any(h=>holes.Count(o=>SameCenter(h,o))!=1)) continue;
            yield return (holes,s.Wizard,s.End);
        }
    }

    // H42/H60 共用同一入口和穿轴剖面的深度证据，只在本次只读复核中使用。
    private readonly Dictionary<(IView Parent,IFace2 Wall,double Depth),List<double[]>> approvedThreadSections=new();
    private bool VerifiedThreadSection(IView parent,IFace2 wall,double[] axis,string text,string size,
        double depth,DrawingAnnotationRules.TapExtent extent)
    {
        if(audit==null || wall==null || axis==null ||
            !DrawingAnnotationRules.CanUseThreadSection(text,size,depth,extent)) return false;
        var key=(parent,wall,depth);
        if(!approvedThreadSections.TryGetValue(key,out var openings))
            approvedThreadSections[key]=openings=new List<double[]>();
        if(openings.Any(r=>DrawingAnnotationRules.SameOpening(axis,r))) return true;
        if(!audit.SectionParents()[parent].Any(cut=>SectionThreadDepth(parent,cut,wall,axis,depth,false))) return false;
        openings.Add(axis);
        return true;
    }

    private bool SectionThreadDepth(IView parent,IView cut,IFace2 wall,double[] axis,double depth,bool create)
    {
        if(cut.GetSection() is not IDrSection line || !CutPasses(parent,line,axis)) return false;
        var far=CircleEdges(wall).Where(r=>SameAxis(axis,r.Circle) &&
            Math.Abs(AxisDistance(axis,r.Circle)-depth)<=DrawingAnnotationRules.StationTolerance).Take(2).ToArray();
        if(far.Length!=1) return false;
        var matrix=Frame(cut).Matrix;
        var first=DrawingAnnotationRules.ProjectPoint(axis,matrix);
        var last=DrawingAnnotationRules.ProjectPoint(far[0].Circle,matrix);
        if(first==null || last==null) return false;
        const string prefix="螺纹深";
        // 母图可能先于剖视图自检，按需采集深度箭尖并复用，不能把尚未读取当作漏标。
        var depths=create?null:audit.Dimensions(cut).Where(d=>audit.Prefix(d).Trim()==prefix).ToArray();
        if(depths!=null)
            foreach(var depthDim in depths) audit.ProjectionSpan(depthDim);
        var spans=ReadLinearSpans(cut,depths);
        PluginDiagnosticLog.Record("H42 剖面核对",cut.GetName2()+" · "+(create?"生成":"自检")+" · 候选 "+spans.Length);
        foreach(var span in spans)
        {
            var i=span.Horizontal?0:1;
            if(!DrawingAnnotationRules.SameLinearExtent(span.Start,span.End,first[i],last[i],
                DrawingAnnotationRules.StationTolerance*matrix[12]) || !EquivalentValue(span.CapturedSpan,depth)) continue;
            var d=span.Dimension;
            if(!d.ShowDimensionValue || (audit?.Annotation(d) ?? d.GetAnnotation() as IAnnotation) is not IAnnotation a ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (audit?.Dangling(a) ?? a.IsDangling()) ||
                a.GetAttachedEntityCount3()!=2 || (audit?.Overridden(d) ?? d.GetOverride())) continue;
            if(create && PlainLinearCandidate(d) && string.IsNullOrWhiteSpace(d.GetText(TextPrefix)))
            {
                d.SetText(TextPrefix,prefix);
                PluginDiagnosticLog.Record("H42 剖面深度",cut.GetName2()+" · "+DisplayText(d));
            }
            if(d.GetText(TextPrefix)?.Trim()==prefix) return true;
        }
        return false;
    }

    // H54～56 原生标注已存在时也核对同一实际攻丝孔，绝不按公称直径推算底孔。
    private void ReviewTapPilots(ViewGeometry g,IDisplayDimension[] dimensions,List<string> findings)
    {
        var sizes=dimensions.Where(d=>(audit?.Kind(d) ?? (swDimensionType_e)d.Type2)==swDimensionType_e.swDiameterDimension &&
            !(audit?.Callout(d) ?? d.IsHoleCallout()) && d.ShowDimensionValue &&
            !(audit?.Overridden(d) ?? d.GetOverride())).ToArray();
        if(sizes.Length==0) return;
        foreach(var hole in g.Circles)
        {
            var (face,wall)=g.OpeningFor(hole);
            if(face==null || wall==null || g.Owner(wall) is not IFeature owner ||
                g.WizardKind(owner)?.StartsWith("swTap",StringComparison.Ordinal)!=true ||
                DrawingAnnotationRules.HasSpecialHoleScope(owner.Name) ||
                HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 wizard) continue;
            var candidates=sizes.Where(d=>EquivalentValue(audit?.Span(d) ?? ReadValue(d),hole.Diameter) &&
                RefersToHole(d,new[]{hole})).ToArray();
            if(candidates.Length==0) continue;
            var extent=TapWall(g,hole,wizard);
            if(extent==DrawingAnnotationRules.TapExtent.Unverified || !dimensions.Any(d=>
                (audit?.Annotation(d) ?? d.GetAnnotation() as IAnnotation) is IAnnotation a &&
                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !(audit?.Dangling(a) ?? a.IsDangling()) &&
                RefersToHole(d,new[]{hole}) && DrawingAnnotationRules.VerifiedThreadLabel(
                    audit==null?DisplayText(d):CheckedText(d),wizard.FastenerSize,wizard.ThreadDepth,extent,wizard.ThreadClass))) continue;
            foreach(var d in candidates)
            {
                // 单独的底孔直径不能由 M 规格抵扣。装饰性直径统一在 ThreadCopies 核实。
                if(audit!=null && string.IsNullOrWhiteSpace(audit.Suffix(d)) &&
                    Regex.IsMatch(DrawingAnnotationRules.NoteText(CheckedText(d)),@"^[⌀ØΦφ∅]?\d+(?:[.,]\d+)?$"))
                    findings.Add(g.View.GetName2()+" · H55 请核对 "+owner.Name+" 的单独底孔直径是否有独立加工要求。");
            }
        }
    }

    // D169、H76 同一投影视图按本轮有效标注试排，增删标注后重读。
    private static DrawingDimensionLabel[] ThreadObstacles(ViewGeometry g) =>
        Dimensions(g.View).Select(d=>DrawingDimensionLabel.Read(g.View,d,d.GetAnnotation() as IAnnotation))
            .Where(l=>l!=null).ToArray();

    private (Anchor Hole,double X,double Y,int Load) HoleExit(ViewGeometry geometry,Anchor[] group,int row,
        DrawingDimensionLabel[] obstacles,double halfWidth=0,DrawingAnnotationRules.HoleRoute routing=default,bool centered=true)
    {
        if(halfWidth<=0) halfWidth=Offset;
        var neighbours=geometry.Neighbours ??= SheetModelViews((IDrawingDoc)document)
            .Where(v=>!ReferenceEquals(v,geometry.View)).Select(DrawingBounds.Read).Where(b=>b.Valid).ToArray();
        // 引线从近侧圆周出发，按实际线段至各孔的最近距离计穿孔，不按外接矩形误判。
        var tables=TableClearance;
        bool CrossesOpening(Anchor other,double x,double y,double u,double v)
        {
            var dx=u-x;
            var dy=v-y;
            var length=dx*dx+dy*dy;
            if(length<=0) return false;
            var t=Math.Max(0,Math.Min(1,((other.X-x)*dx+(other.Y-y)*dy)/length));
            var ex=x+t*dx-other.X;
            var ey=y+t*dy-other.Y;
            var radius=other.Diameter*geometry.Scale*.5+DrawingAnnotationRules.TextClearance;
            return ex*ex+ey*ey<=radius*radius;
        }
        var routes = from hole in @group
            where hole.Entity is IEdge && hole.Axis!=null && hole.Diameter>0
            from end in new[] {
                (X: geometry.Bounds.Left - 2*Offset, Y: geometry.Bounds.Top + Offset),
                (X: geometry.Bounds.Right + 2*Offset, Y: geometry.Bounds.Top + Offset),
                (X: geometry.Bounds.Left - 2*Offset, Y: geometry.Bounds.Bottom - Offset),
                (X: geometry.Bounds.Right + 2*Offset, Y: geometry.Bounds.Bottom - Offset),
                (X: geometry.Bounds.Left - 2*Offset, Y: hole.Y + Offset),
                (X: geometry.Bounds.Right + 2*Offset, Y: hole.Y + Offset),
                (X: geometry.Bounds.Left - 2*Offset, Y: hole.Y - Offset),
                (X: geometry.Bounds.Right + 2*Offset, Y: hole.Y - Offset),
                (X: geometry.Bounds.Left - 2*Offset, Y: hole.Y + (row+2)*Offset),
                (X: geometry.Bounds.Right + 2*Offset, Y: hole.Y - (row+2)*Offset),
                // 轮廓和总尺寸之间仍有一行空间时，优先沿孔列外侧的空隙引出。
                (X: hole.X - halfWidth, Y: geometry.Bounds.Top + Offset/2),
                (X: hole.X - Offset, Y: geometry.Bounds.Top + 2*Offset),
                (X: hole.X + Offset, Y: geometry.Bounds.Bottom - 2*Offset) }
            let box = !centered
                ? new DrawingBounds(end.X-0.001,end.Y-0.0045,end.X+2*halfWidth,end.Y+0.001)
                : new DrawingBounds(end.X-halfWidth,end.Y-Offset/2,end.X+halfWidth,end.Y+Offset/2)
            where page.Contains(box,0) && !title.Intersects(box,0) && CanPlace(end.X,end.Y)
                && !neighbours.Any(b=>b.Intersects(box,DrawingAnnotationRules.NeighbourTextGap))
            let distance = Math.Sqrt(Math.Pow(end.X-hole.X,2) + Math.Pow(end.Y-hole.Y,2))
            let ratio = hole.Diameter*geometry.Scale/(2*distance)
            where ratio > 0 && ratio < 1
            // 注解只从近侧孔缘起算，孔内的中心标记、同孔坐标线不属于引线。
            let startX = hole.X + (end.X-hole.X)*ratio
            let startY = hole.Y + (end.Y-hole.Y)*ratio
            let score = obstacles.Sum(label => label.RouteInterference(startX,startY,end.X,end.Y,box))
            where !tables.Any(b=>b.Intersects(box,0) ||
                new DrawingDimensionLabel.Segment(startX,startY,end.X,end.Y).Crosses(b))
            let load=geometry.Circles.Count(c=>!SameCenter(hole,c) &&
                CrossesOpening(c,startX,startY,end.X,end.Y))
            orderby score, load, routing.Penalty(hole.X,hole.Y,end.X,end.Y), distance
            select (Hole: hole, End: end, Score: score);
        var best=routes.FirstOrDefault();
        return (best.Hole,best.End.X,best.End.Y,best.Score);
    }

    private bool TryThreadDiameter(ViewGeometry geometry,IFace2 face,IFeature source,IWizardHoleFeatureData2 wizard,
        Anchor[] holes,int row,List<Func<IView,bool>> tapDepths,List<string> findings,
        ref (Anchor Hole,double X,double Y,int Load) route)
    {
        try
        {
            var type = (swWzdHoleTypes_e)wizard.Type;
            if(type is not (swWzdHoleTypes_e.swTapBlindCosmeticThread or swWzdHoleTypes_e.swTapThruThreadThru
                or swWzdHoleTypes_e.swTapThruCosmeticThread)) return false;
            var extent=TapWall(geometry,holes[0],wizard);
            if(extent==DrawingAnnotationRules.TapExtent.Unverified ||
                holes.Skip(1).Any(h=>TapWall(geometry,h,wizard)!=extent)) return false;
            var cross=extent==DrawingAnnotationRules.TapExtent.CrossHole;
            if(cross && holes.Length!=1) return false;
            var blind=extent==DrawingAnnotationRules.TapExtent.Depth;
            var size = Regex.Replace((wizard.FastenerSize ?? "").ToUpperInvariant(),@"\s+","").Replace("X","×");
            if (!MetricTapSize.IsMatch(size) || holes.Any(h =>
                !EquivalentValue(h.Diameter,holes[0].Diameter) || !ReferenceEquals(geometry.OpeningFor(h).Face,face) ||
                !SameNativeEntity(geometry.Owner(geometry.OpeningFor(h).Wall),source))) return false;
            var grade = (wizard.ThreadClass ?? "").Trim();
            // 公制孔不显示旧向导的英制默认占位等级。其余非默认等级、细牙螺距保留。
            if (grade.Length > 0 && grade != "1B" && grade != "6H" && !Regex.IsMatch(grade,@"^\d+[A-Za-z]$")) return false;
            var text = DrawingAnnotationRules.RepeatedSizePrefix(holes.Length);
            if (blind)
            {
                var depth = wizard.ThreadDepth;
                if (!(depth > 0) || wizard.TapDrillDepth>0 && wizard.TapDrillDepth<depth) return false;
                text += DrawingAnnotationRules.ThreadCallout(size,grade,false,Millimetres(depth));
                if (document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) !=
                    (int)swLengthUnit_e.swMM) text += " mm";
            }
            else if(cross) text+=size+" "+DrawingAnnotationRules.TapToIntersection;
            else text += DrawingAnnotationRules.ThreadCallout(size,grade,true,"");
            text=DrawingAnnotationRules.WithDistribution(text,holes.Length>=3 && BoltPattern(geometry,holes,out _,out _));

            var duplicates = geometry.OriginalDimensions.Where(d => BareThread(d,source,size,holes,geometry.Scale)).ToArray();
            PluginDiagnosticLog.Record("工程图螺纹候选",source.Name+" · "+text+" · "+type+" · 原规格 "+duplicates.Length);
            var hole = route.Hole.Entity!=null?route.Hole:holes[0];
            var x = geometry.Bounds.Right + 2*Offset;
            var y = hole.Y - Offset*(row+2);
            if (!CanPlace(x,y)) y = hole.Y + Offset*(row+2);
            if (!CanPlace(x,y)) x = geometry.Bounds.Left - 2*Offset;
            if(route.Hole.Entity!=null) { x=route.X; y=route.Y; }
            var expected=new DrawingAnnotationRules.NativeHole(holes.Length,hole.Diameter,
                cross ? DrawingAnnotationRules.TapToIntersection :
                blind ? "深"+Millimetres(wizard.ThreadDepth) : DrawingAnnotationRules.ThroughLabel,
                DrawingAnnotationRules.ThreadCallout(size,grade,true,"").Split(' ')[0],
                uniform:text.Contains("圆周均布"),grade:grade);
            // 辅助视图旁常有主视图的总高线，优先利用孔下方的空白。
            var below=geometry.Bounds.Bottom-Offset*(row+1);
            var nativeY=route.Hole.Entity==null && Auxiliary(geometry.View) && CanPlace(x,below) ? below : y;
            if(blind) PluginDiagnosticLog.Record("螺纹深度依据",source.Name+" · 有效牙深 "+Millimetres(wizard.ThreadDepth)+
                " · 底孔深 "+Millimetres(wizard.TapDrillDepth)+" · 孔口 "+holes.Length);
            if(PreferNativeHole(geometry,hole,x,nativeY,expected,out _,
                limitedTap:blind || type==swWzdHoleTypes_e.swTapThruCosmeticThread,members:holes,issues:findings))
            {
                // 普通简称在最终重建后按每个实际孔口统一处理，避免按特征误隐同组未覆盖的孔。
                return true;
            }
            // 同组的原生回退沿用已核实的成员清单，换一个真实孔口，避免在同一落点重复试建。
            if(holes.Length>1)
            {
                var alternate=holes.Where(h=>!SameCenter(hole,h)).ToArray();
                if(alternate.Length!=0)
                {
                    var next=HoleExit(geometry,alternate,row,ThreadObstacles(geometry));
                    if(next.Hole.Entity!=null) route=next;
                }
            }
            // H42 原生孔标注若误报贯穿，不能用底孔直径的箭头代替现有的公称螺纹线。
            var threadOnRim=blind && type==swWzdHoleTypes_e.swTapThruCosmeticThread && holes.Length==1 &&
                duplicates.Length==1 && text.StartsWith(size+"深",StringComparison.Ordinal) &&
                ReferenceEquals(CosmeticTap(duplicates[0]),source) && hole.Axis!=null;
            if(threadOnRim)
            {
                    var wall=geometry.OpeningFor(hole).Wall;
                    var depth=wizard.ThreadDepth;
                    var name=source.Name;
                    tapDepths.Add(cut=>{
                        if(cut==null)
                        {
                            findings.Add(geometry.View.GetName2()+" · H42 "+name+" 未核实剖面有效螺纹深度，请核对 "+text+"。");
                            return false;
                        }
                        try { return SectionThreadDepth(geometry.View,cut,wall,hole.Axis,depth,true); }
                        catch(COMException error) { RecordNativeAnnotation("螺纹深度",cut,error); return false; }
                    });
                return true;
            }
            return false;
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("原生螺纹标注",geometry.View,error);
            return false;
        }
    }

    private static IFeature CosmeticTap(IDisplayDimension d)
    {
        if (d.Type2!=(int)swDimensionType_e.swDiameterDimension || d.IsHoleCallout() ||
            DimensionParameter(d)?.GetFeatureOwner() is not IFeature owner || owner.GetTypeName2()!="CosmeticThread") return null;
        return owner.GetOwnerFeature() as IFeature;
    }

    private static bool MatchingTaps(IWizardHoleFeatureData2 a,IWizardHoleFeatureData2 b,double first,double other) =>
        a.Type==b.Type && a.ThreadEndCondition==b.ThreadEndCondition &&
        DrawingAnnotationRules.SameThroughTap(a.FastenerSize,b.FastenerSize,a.ThreadClass,b.ThreadClass,
            a.ThreadDepth,b.ThreadDepth,first,other);

    private static bool IsThreadOrCountersink(string type) =>
        type.StartsWith("swTap", StringComparison.Ordinal) && !type.StartsWith("swTapered", StringComparison.Ordinal) ||
        type.StartsWith("swPipeTap", StringComparison.Ordinal) || type.StartsWith("swCounterSink", StringComparison.Ordinal) ||
        type.StartsWith("swCounterSunk", StringComparison.Ordinal);

    internal Lazy<string[]> TapFormats { get; set; }

    private readonly List<(string View,double[] Axis,DrawingAnnotationRules.NativeHole Spec,string Annotation)> nativeProof=new();
    private readonly Dictionary<(string View,string Name),(string Model,string Config,double[][] Axes,DrawingAnnotationRules.NativeHole Spec)> nativeMembers=new();
    internal void SupplyHoleMembers(DrawingReadback snapshot)
    {
        foreach(var group in nativeMembers) snapshot.HoleMembers[group.Key]=group.Value;
    }
    private readonly Dictionary<double[],(string Prefix,string Suffix)> nativeDefinitions=new();
    private static (string Prefix,string Suffix) NativeParts(IDisplayDimension d) =>
        (d.GetText((int)swDimensionTextParts_e.swDimensionTextPrefixDefinition)??"",
         d.GetText((int)swDimensionTextParts_e.swDimensionTextSuffixDefinition)??"");

    // H67 仅追加完整均布组的加工说明，不替换任何孔向导变量或格式。
    // 部分版本不支持写入孔标注定义。原地读回进行判定，忽略写入则保留原注并由 H47 提醒。
    private string WithPitchScope(IDisplayDimension d,DrawingAnnotationRules.NativeHole expected,string rendered,bool radial=false)
    {
        if(!expected.MissingDistribution(rendered) || expected.Count<(radial?2:3)) return rendered;
        var original=NativeParts(d);
        var amended=DrawingAnnotationRules.NativePrefix(original.Prefix,true);
        if(amended==original.Prefix || original.Suffix.Contains(DrawingAnnotationRules.PitchCircleSuffix)) return rendered;
        // 通过前缀写，定义仅用于回读。向定义写入会使某些多行孔标注失去首行。
        const int definition=TextPrefix;
        try
        {
            d.SetText(definition,amended);
            var current=NativeParts(d);
            var after=DisplayText(d);
            if(current==(amended,original.Suffix) && DrawingAnnotationRules.ConfirmedPatternText(rendered,after))
                return after;
        }
        catch(COMException error) { PluginDiagnosticLog.Record("H67 原生附文","写入未确认 "+error.ErrorCode); }
        // 已经核实过原始标注。若任何行、变量或关联发生变化，撤掉试建项后从孔口重新创建。
        return NativeParts(d)==original && DisplayText(d)==rendered ? rendered : "";
    }

    private bool PreferNativeHole(ViewGeometry geometry,Anchor rim,double x,double y,DrawingAnnotationRules.NativeHole spec) =>
        PreferNativeHole(geometry,rim,x,y,spec,out _);

    private bool PreferNativeHole(ViewGeometry geometry,Anchor rim,double x,double y,DrawingAnnotationRules.NativeHole spec,out string rendered,
        Func<IDisplayDimension,bool> extraCheck=null,bool limitedTap=false,Anchor[] members=null,List<string> issues=null)
    {
        rendered="";
        if(rim.Axis==null || rim.Entity is not IEdge || !CanPlace(x,y) ||
            document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)!=(int)swLengthUnit_e.swMM)
            return false;
        if(members?.Length>1 && !CompatibleOpeningControls(geometry,members)) return false;
        var why="没有可核实的原生孔标注";
        var view=geometry.View.GetName2();
        bool Accept(IDisplayDimension d,string text)
        {
            why=d.GetAnnotation() is not IAnnotation a || !DetailRefersTo(a,rim.Axis) ?
                "未关联目标孔口" : spec.CreationConflict(text);
            if(why.Length==0 && extraCheck!=null && !extraCheck(d)) why="原设计公差或精度不符";
            return why.Length==0;
        }
        var nativeTime=System.Diagnostics.Stopwatch.StartNew();
        var triedScope=false;
        string Scope(IDisplayDimension dim,string initial)
        {
            triedScope=true;
            return WithPitchScope(dim,spec,initial);
        }
        string ConfirmDepth(IDisplayDimension d,string before)
        {
            if(members?.Length==spec.Count && DrawingAnnotationRules.SingleNativeBore(spec,before) &&
                d.GetAnnotation() is IAnnotation note && DetailRefersTo(note,rim.Axis) && !d.GetOverride())
            {
                var profiles=members.Select(h=>Profile(geometry,h)).ToArray();
                if(profiles.Any(p=>p==null || p.Reverse.HasValue || !SameSpec(profiles[0],p)) ||
                    profiles.Select(p=>p.Wall).Distinct().Count()!=spec.Count ||
                    members.Any(h=>h.Axis==null || members.Count(m=>SameCenter(h,m))!=1)) return before;
                var parts=NativeParts(d);
                var count=spec.Count.ToString(CultureInfo.InvariantCulture)+"-";
                d.SetText(TextPrefix,count+parts.Prefix);
                var after=DisplayText(d);
                if(NativeParts(d)!=(count+parts.Prefix,parts.Suffix) || note.IsDangling() ||
                    !after.Trim().StartsWith(count,StringComparison.Ordinal) ||
                    after.Trim().Substring(count.Length).Trim()!=before.Trim()) return "";
                return after;
            }
            if(!limitedTap || TapFormats==null || spec.CreationConflict(before).Length==0 ||
                d.GetAnnotation() is not IAnnotation a || !DetailRefersTo(a,rim.Axis)) return before;
            var through=spec.End==DrawingAnnotationRules.ThroughLabel;
            var cross=spec.End==DrawingAnnotationRules.TapToIntersection;
            if(!through && !cross && (!Rules.HasThreadSize(before,spec.Thread) ||
                !Rules.HoleCountMatches(before,spec.Count) || !Rules.ThreadGradeMatches(before,spec.Grade) ||
                members?.Length!=spec.Count || members.Any(h=>
                {
                    var wall=geometry.OpeningFor(h).Wall;
                    var owner=wall==null?null:geometry.Owner(wall);
                    return owner==null || HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 tap ||
                        TapWall(geometry,h,tap)!=Rules.TapExtent.Depth || !(tap.ThreadDepth>0) ||
                        tap.TapDrillDepth>0 && tap.ThreadDepth>tap.TapDrillDepth+Rules.StationTolerance ||
                        spec.End!="深"+Millimetres(tap.ThreadDepth) || !Rules.HasThreadSize(before,tap.FastenerSize);
                }))) return before;
            var original=NativeParts(d);
            if(original.Suffix.Length!=0) return before;
            var next=cross ? DrawingAnnotationRules.IntersectionTapDefinition(original.Prefix,spec,TapFormats.Value)
                : through ? DrawingAnnotationRules.ThroughTapDefinition(original.Prefix,spec,TapFormats.Value)
                : DrawingAnnotationRules.TapDepthDefinition(original.Prefix,spec,TapFormats.Value);
            PluginDiagnosticLog.Record("H70 原生定义",view+" · "+original.Prefix+" → "+next);
            if(next==original.Prefix && !through && !cross &&
                original.Prefix.IndexOf("<hw-threaddepth>",StringComparison.OrdinalIgnoreCase)>=0)
            {
                // 原定义已使用牙深时只回读，不用底孔深度或固定文字覆盖原生变量。
                var refreshed=DisplayText(d);
                if(spec.CreationConflict(refreshed).Length!=0)
                    PluginDiagnosticLog.Record("H42 牙深待核",view+" · 要求 "+spec.End+" · 回读 "+refreshed);
                return refreshed;
            }
            if(next==original.Prefix) return before;
            // 此时尚在试建。必须重新读出向导变量和实际深度，核实后才能隐藏原装饰尺寸。
            using (DrawingBatchObservation.During("更新螺纹孔原生定义")) d.SetText(TextPrefix,next);
            using var depthTrace = DrawingBatchObservation.During("回读螺纹孔深度及向导变量");
            var result=DisplayText(d);
            PluginDiagnosticLog.Record("H42 有效螺纹深度",view+" · "+before+" → "+result);
            return NativeParts(d)==(next,original.Suffix) && !a.IsDangling() &&
                d.GetHoleCalloutVariables() is object[] vars && vars.OfType<ICalloutVariable>().Any(v=>
                    string.Equals(v.VariableName,(through||cross)?"hw-fstsze":"hw-threaddepth",StringComparison.OrdinalIgnoreCase)) ? result : "";
        }
        var ok=AddWizardCallout(geometry,rim,0,out rendered,out var adopted,Accept,(x,y),
            spec.Uniform ? Scope : null,limitedTap || members?.Length>1 ? ConfirmDepth : null);
        if(!ok && triedScope)
            ok=AddWizardCallout(geometry,rim,0,out rendered,out adopted,Accept,(x,y),resolveDepth:ConfirmDepth);
        if(ok && spec.MissingDistribution(rendered))
            PluginDiagnosticLog.Record("H67 原生附文",view+" · 保留原生孔组，待核实均布说明。");
        PluginDiagnosticLog.Record("原生标注耗时",(ok?"创建与核实 ":"试建与撤除 ")+nativeTime.ElapsedMilliseconds+" 毫秒");
        PluginDiagnosticLog.Record("原生孔标注",view+" · "+(ok?"采用":("回退 "+why))+" · "+rendered);
        if(ok)
        {
            if(members?.Length>1) ExtendGroupLeaders(geometry,adopted,rim,members,issues);
            RegisterNativeGroup(geometry,adopted,rim,spec,members,rendered);
        }
        return ok;
    }

    // 个别原生孔注无注解名，使用同一视图内的选择名。另存后仅文档后缀会变。
    private static string NativeHoleIdentity(IDisplayDimension dimension,IAnnotation note)
    {
        var name=note?.GetName();
        if(!string.IsNullOrWhiteSpace(name)) return name;
        try
        {
            var key=Rules.OrdinateKey(dimension.GetNameForSelection());
            return string.IsNullOrWhiteSpace(key)?null:"@"+key;
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode)) { return null; }
    }

    // H72 主路径和按向导分组路径共用同一实体记录。独立检查旧图时只建立只读证据。
    private void RegisterNativeGroup(ViewGeometry g,IDisplayDimension keeper,Anchor rim,Rules.NativeHole spec,
        Anchor[] members,string text,bool original=false)
    {
        var view=g.View.GetName2();
        var name=NativeHoleIdentity(keeper,keeper.GetAnnotation() as IAnnotation);
        if(!original)
        {
            nativeProof.Add((view,rim.Axis,spec,name));
            nativeDefinitions[rim.Axis]=NativeParts(keeper);
        }
        if(members==null || members.Length==0 || members.Length!=spec.Count || members.Any(m=>m.Axis==null || m.Axis.Length<7) ||
            string.IsNullOrWhiteSpace(name) || spec.CreationConflict(text).Length!=0) return;
        var index=audit?.HoleMembers??nativeMembers;
        index[(view,name)]=(g.View.GetReferencedModelName(),g.View.ReferencedConfiguration,
            members.Select(m=>m.Axis.ToArray()).ToArray(),spec);
    }

    private void CaptureWizardGroup(ViewGeometry g,IDisplayDimension keeper,Anchor[] holes,
        IWizardHoleFeatureData2 wizard,bool original=false)
    {
        if(holes.Length<2 || !keeper.IsHoleCallout() || keeper.GetOverride() ||
            keeper.GetAnnotation() is not IAnnotation note || note.IsDangling() ||
            note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            !MetricTapSize.IsMatch(wizard.FastenerSize??"") || holes.Any(h=>h.Axis==null)) return;
        var rim=holes.FirstOrDefault(h=>DetailRefersTo(note,h.Axis));
        if(rim.Entity==null) return;
        var end=TapWall(g,rim,wizard);
        if(end is not (Rules.TapExtent.Depth or Rules.TapExtent.Through) ||
            holes.Any(h=>!EquivalentValue(h.Diameter,rim.Diameter) || TapWall(g,h,wizard)!=end ||
                holes.Count(other=>SameCenter(h,other))!=1)) return;
        var spec=new Rules.NativeHole(holes.Length,rim.Diameter,end==Rules.TapExtent.Through?
            Rules.ThroughLabel:"深"+Millimetres(wizard.ThreadDepth),wizard.FastenerSize,grade:wizard.ThreadClass??"");
        var text=DisplayText(keeper);
        if(spec.CreationConflict(text).Length==0) RegisterNativeGroup(g,keeper,rim,spec,holes,text,original);
    }

    // 仅认真实入口面、同一向导及其完整数量。旧图不能从相同直径或同一行文字推断成员。
    private void ReadExistingThreadGroups(ViewGeometry g,IDisplayDimension[] dimensions)
    {
        var keepers=dimensions.Where(d=>d.IsHoleCallout() && Regex.IsMatch(CheckedText(d)??"",
            @"^\s*[1-9]\d*\s*[-×xX*]\s*M\s*\d",RegexOptions.IgnoreCase)).ToArray();
        if(keepers.Length==0) return;
        foreach(var set in g.Circles.Where(h=>h.Entity!=null && h.Axis!=null)
            .Select(h=>(Hole:h,Opening:g.OpeningFor(h))).Where(x=>x.Opening.Face!=null && x.Opening.Wall!=null)
            .GroupBy(x=>(x.Opening.Face,Feature:g.Owner(x.Opening.Wall)),x=>x.Hole))
        {
            var source=set.Key.Feature;
            if(source==null || g.WizardKind(source)?.StartsWith("swTap",StringComparison.Ordinal)!=true ||
                Rules.HasSpecialHoleScope(source.Name) || HoleDefinitions.Get(source) is not IWizardHoleFeatureData2 wizard) continue;
            var holes=set.GroupBy(x=>x.Entity).Select(x=>x.First()).ToArray();
            if(holes.Length<2 || !CompatibleOpeningControls(g,holes)) continue;
            foreach(var keeper in keepers.Where(d=>Rules.HoleCountMatches(CheckedText(d),holes.Length) && RefersToHole(d,holes)))
                CaptureWizardGroup(g,keeper,holes,wizard,true);
        }
    }

    // 共用孔表的逐孔判据。合注必须仍关联本面真实孔口，且显示数量、规格、终止完整。
    private void ReviewThreadLeaders(IView view,DrawingReadback saved,List<string> findings,ViewGeometry shape=null)
    {
        var name=view.GetName2();
        var config=view.ReferencedConfiguration;
        var source=view.GetReferencedModelName();
        var groups=(saved?.HoleMembers??nativeMembers).Where(p=>p.Key.View==name &&
            p.Value.Config==config && DrawingEngine.SamePath(p.Value.Model,source) &&
            !string.IsNullOrEmpty(p.Value.Spec.Thread)).ToArray();
        if(groups.Length==0) return;
        try
        {
            var dims=saved?.Dimensions(view)??Dimensions(view).ToArray();
            var g=shape??ReadGeometry(view,true);
            var openings=g.Circles.Where(h=>h.Entity!=null && h.Axis!=null &&
                (g.InternalCircle(h) || g.OpeningFor(h).Wall!=null)).GroupBy(h=>h.Entity).Select(r=>r.First()).ToArray();
            var keepers=dims.Where(d=>d.IsHoleCallout() && d.GetAnnotation() is IAnnotation a &&
                !a.IsDangling() && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                .ToLookup(d=>NativeHoleIdentity(d,(IAnnotation)d.GetAnnotation()));
            var covered=new Dictionary<object,string>();
            var ambiguous=new HashSet<object>();
            var protectedNotes=new HashSet<IAnnotation>();
            foreach(var p in groups)
            {
                var matches=keepers[p.Key.Name].ToArray();
                if(matches.Length!=1 || matches[0].GetAnnotation() is not IAnnotation mark || matches[0].GetOverride())
                {
                    findings.Add(name+" · H72 孔组合注未能唯一读回，保留原有孔注。");
                    continue;
                }
                protectedNotes.Add(mark);
                var text=DisplayText(matches[0]);
                if(p.Value.Spec.CreationConflict(text).Length!=0 || mark.GetAttachedEntities3() is not object[] refs ||
                    !refs.OfType<IEdge>().Select(e=>(e.GetCurve() as ICurve)?.CircleParams as double[])
                    .Any(r=>r!=null && p.Value.Axes.Any(axis=>Rules.SameOpening(r,axis))))
                {
                    findings.Add(name+" · H72 "+text+" 的加工规格或引线孔口待核实。");
                    continue;
                }
                var holes=p.Value.Axes.Select(axis=>openings.Where(h=>Rules.SameOpening(h.Axis,axis)).Take(2).ToArray()).ToArray();
                if(holes.Any(h=>h.Length!=1) || holes.Select(h=>h[0].Entity).Distinct().Count()!=p.Value.Axes.Length)
                {
                    findings.Add(name+" · H72 "+text+" 的成品孔口与记录未能逐孔对应。");
                    continue;
                }
                foreach(var hit in holes)
                {
                    var entity=hit[0].Entity;
                    if(covered.ContainsKey(entity)) ambiguous.Add(entity);
                    else covered.Add(entity,text);
                }
            }
            foreach(var e in ambiguous) covered.Remove(e);
            if(covered.Count==0) return;
            var chosen=openings.Where(h=>covered.ContainsKey(h.Entity)).ToArray();
            var copies=ThreadCopies(g,chosen,openings,dims,covered,protectedNotes).ToArray();
            int hidden=0;
            foreach(var copy in copies)
            {
                if(saved!=null) findings.Add(name+" · "+covered[copy.Rim]+" 旁仍有同孔重复引线。");
                else
                {
                    copy.Annotation.Visible=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                    if(copy.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                        findings.Add(name+" · 同孔螺纹简称未能隐藏。");
                    else hidden++;
                }
            }
            PluginDiagnosticLog.Record("同孔螺纹去重",name+" · 已核孔口 "+covered.Count+" · 同孔简称 "+copies.Length+
                (saved==null?" · 已隐藏 "+hidden:" · 只读核对"));
        }
        catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
        { RecordNativeAnnotation("同孔螺纹复核",view,ex); }
    }

    private void VerifyNativeHoles(DrawingReadback saved,List<string> findings)
    {
        if(nativeProof.Count==0) return;
        var views=saved.Pages.SelectMany(sheet=>sheet.OfType<IView>()).ToLookup(v=>v.GetName2());
        foreach(var group in nativeProof.GroupBy(p=>p.View))
        {
            var remaining=group.ToList();
            foreach(var view in views[group.Key])
            foreach(var d in saved.Dimensions(view))
            {
                if(remaining.Count==0) break;
                if(!saved.Callout(d) || saved.Annotation(d) is not IAnnotation a ||
                    a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                var identity=NativeHoleIdentity(d,a);
                var owned=string.IsNullOrWhiteSpace(identity)?-1:remaining.FindIndex(p=>p.Annotation==identity);
                if(saved.Dangling(a))
                {
                    if(owned>=0) throw new DrawingToolException(group.Key+" · H23 新建的原生孔注已失联，本件未提交。");
                    continue;
                }
                var edges=saved.Attached(a).OfType<IEdge>().Select(e=>e.GetCurve()).OfType<ICurve>()
                    .Where(c=>c.IsCircle()).Select(c=>c.CircleParams as double[]).Where(c=>c!=null).ToArray();
                if(owned>=0 && edges.Length>0 && !edges.Any(axis=>DrawingAnnotationRules.SameOpening(axis,remaining[owned].Axis)))
                    throw new DrawingToolException(group.Key+" · H23 新建的孔注已指向其他孔口，本件未提交。");
                var index=owned>=0 && edges.Length>0 ? owned : remaining.FindIndex(p=>edges.Any(axis=>DrawingAnnotationRules.SameOpening(axis,p.Axis)));
                if(index<0) continue;
                var rendered=saved.FullTexts.TryGetValue(d,out var cached)?cached:DisplayText(d);
                var expected=remaining[index].Spec;
                var reason=expected.CreationConflict(rendered);
                if(reason.Length==0 && expected.MissingDistribution(rendered))
                    findings.Add(group.Key+" · H47 原生孔标注已保留，缺少圆周均布说明，请核对节圆和首孔方向。");
                if(reason.Length!=0 && expected.ProvenConflict(rendered))
                    throw new DrawingToolException(group.Key+" · H23 孔标注复开后"+reason+"，本件未提交，请核对模型与孔向导。");
                if(reason.Length!=0) findings.Add(group.Key+" · H23 孔标注复开后"+reason+"，请核对模型与孔向导。");
                if(nativeDefinitions.TryGetValue(remaining[index].Axis,out var before) && NativeParts(d)!=before)
                    findings.Add(group.Key+" · H32 复开后的原生孔变量或附文已变化，请核对孔标注。");
                remaining.RemoveAt(index);
            }
            if(remaining.Count!=0) findings.Add(group.Key+" · H23 复开后有 "+remaining.Count+" 处孔标注未能确认实体引用，请核对孔口。");
        }
    }

    // 只改变本次新建孔注中原生数量变量后的分隔符，保留孔向导变量与完整附文。
    private static string NormalizeHoleSeparator(IDisplayDimension d,string text)
    {
        if(!Regex.IsMatch(text??"", @"^\s*[1-9]\d*\s*[xX×*]\s*(?=M|[⌀ØΦφ∅]|<MOD-DIAM>)")) return text;
        var old=NativeParts(d);
        var next=Regex.Replace(old.Prefix,@"^(\s*<NUM_INST>)\s*[xX×*]\s*","$1-",RegexOptions.IgnoreCase);
        if(next==old.Prefix) return text;
        try
        {
            d.SetText(TextPrefix,next);
            var after=DisplayText(d);
            string Canonical(string s)=>Regex.Replace(s??"", @"^\s*(\d+)\s*[-×xX*]\s*","$1-");
            if(NativeParts(d)==(next,old.Suffix) && Canonical(after)==Canonical(text)) return after;
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        { PluginDiagnosticLog.Record("孔注分隔符",ex.Message); }
        if(NativeParts(d)!=old) d.SetText(TextPrefix,old.Prefix);
        return DisplayText(d);
    }

    private bool AddWizardCallout(ViewGeometry geometry, Anchor hole, int row, out string rendered,out IDisplayDimension native,
        Func<IDisplayDimension,string,bool> verify=null,(double X,double Y)? position=null,
        Func<IDisplayDimension,string,string> extraScope=null,Func<IDisplayDimension,string,string> resolveDepth=null)
    {
        native=null;
        rendered = string.Empty;
        var x = geometry.Bounds.Right + Offset;
        var y = hole.Y + Offset * (1 + row);
        if(position.HasValue) (x,y)=position.Value;
        if (!CanPlace(x, y)) x = geometry.Bounds.Left - Offset;
        if (!CanPlace(x, y)) return false;
        using var trace = DrawingBatchObservation.During("选择孔口及核实孔标注");
        DrawingSheetLayout.ClearPlacementSelection(document);
        try
        {
            if (!geometry.View.SelectEntity(hole.Entity, false)) return false;
            var phase=System.Diagnostics.Stopwatch.StartNew();
            IDisplayDimension callout;
            try { callout=DrawingSheetLayout.PlaceNativeAnnotation(document,
                ()=>((IDrawingDoc)document).AddHoleCallout2(x,y,0) as IDisplayDimension,"原生孔标注"); }
            catch(COMException error) { RecordNativeAnnotation("创建原生孔标注",geometry.View,error); return false; }
            PluginDiagnosticLog.Record("原生孔创建",phase.ElapsedMilliseconds+" 毫秒");
            if (callout == null) return false;
            try
            {
                if (callout.IsHoleCallout() && callout.GetAnnotation() is IAnnotation a &&
                    !a.IsDangling() && a.GetAttachedEntityCount3() > 0)
                {
                    rendered=DisplayText(callout);
                    // SW21～24 留存原生返回时的公差标注，不把图层颜色或字体差异当成公差错误。
                    LogNativeHoleStyle(callout,rendered);
                    if(resolveDepth!=null) rendered=resolveDepth(callout,rendered);
                    if(verify!=null && !string.IsNullOrWhiteSpace(rendered)) rendered=NormalizeHoleSeparator(callout,rendered);

                    if(verify==null || verify(callout,rendered))
                    {
                        if(extraScope!=null) rendered=extraScope(callout,rendered);
                        if(extraScope==null || verify==null || verify(callout,rendered))
                        {
                            native=callout;
                            return true;
                        }
                    }
                }
            }
            catch(COMException error) { RecordNativeAnnotation("核对原生孔标注",geometry.View,error); }
            using var removal = DrawingBatchObservation.During("撤除未通过核实的孔标注");
            DrawingSheetLayout.ClearPlacementSelection(document);
            phase.Restart();
            if (callout.GetAnnotation() is not IAnnotation invalid || !invalid.Select3(false, null) ||
                !document.Extension.DeleteSelection2(0)) throw new DrawingToolException("无法撤除未关联的孔标注，草稿未保存。");
            PluginDiagnosticLog.Record("原生孔撤除",phase.ElapsedMilliseconds+" 毫秒");
            return false;
        }
        finally { DrawingSheetLayout.ClearPlacementSelection(document); }
    }

}
