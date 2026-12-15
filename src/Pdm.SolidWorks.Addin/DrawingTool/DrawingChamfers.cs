using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private const int ChamferC = (int)swDetailingChamferDimLeaderTextStyle_e.swDetailChamferDimCDist;
    private const int ChamferDistanceAngle = (int)swDetailingChamferDimLeaderTextStyle_e.swDetailChamferDimDistAng;
    private readonly List<(string Annotation, double Length)> linkedChamfers = new List<(string Annotation, double Length)>();
    private readonly Dictionary<ViewGeometry,List<DrawingDimensionLabel>> chamferObstacles = new();
    private ViewGeometry[] chamferViews = Array.Empty<ViewGeometry>();
    private readonly List<(string View,string Annotation,int Count,double Size)> groupedChamfers = new();
    private readonly List<string> linkedChamferNotes = new List<string>();

    internal static bool ReadChamfer(IDisplayDimension displayed, out double length, out double angle)
    {
        length = angle = 0;
        return displayed.Type2 == (int)swDimensionType_e.swChamferDimension &&
            displayed.GetDimension2(0)?.GetSystemChamferValues(ref length, ref angle) == true && length > 0;
    }

    internal static bool Is45Degrees(double angle) => DrawingAnnotationRules.IsFortyFiveDegreeChamfer(angle);

    internal static bool NeedsChamferStyle(IDisplayDimension dimension) =>
        ReadChamfer(dimension, out _, out var angle) && Is45Degrees(angle) &&
        dimension.ChamferTextStyle != ChamferC && dimension.ChamferTextStyle != ChamferDistanceAngle;

    private void ApplyChamfers(ViewGeometry[] views, ViewGeometry[] allowedViews, List<string> findings)
    {
        var model = views[0].View.ReferencedDocument as IModelDoc2;
        var features = new Dictionary<string, IFeature>(StringComparer.OrdinalIgnoreCase);
        for (var feature = model?.FirstFeature() as IFeature; feature != null; feature = feature.GetNextFeature() as IFeature)
            if (feature.GetTypeName2() == "Chamfer") features[feature.Name] = feature;
        if (features.Count == 0) return;
        var featureNames = new HashSet<string>(features.Keys, StringComparer.OrdinalIgnoreCase);
        chamferViews = views;
        var visibleInView = allowedViews.ToDictionary(view => view, view => VisibleChamfers(view, featureNames));
        var completed = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var geometry in allowedViews)
        {
            foreach (var dimension in geometry.OriginalDimensions)
            {
                if (!ReadChamfer(dimension, out var size, out var angle) || !Is45Degrees(angle) || dimension.GetOverride()) continue;
                var owner = dimension.GetDimension2(0)?.GetFeatureOwner() as IFeature;
                if (owner == null || !visibleInView[geometry].Contains(owner.Name) || !IsVisibleChamferAttachment(geometry, dimension, owner.Name)) continue;
                dimension.ChamferTextStyle = ChamferC;
                if (dimension.GetAnnotation() is IAnnotation original &&
                    original.GetAttachedEntities3() is object[] attached)
                {
                    var diagonal = geometry.Lines.FirstOrDefault(line => attached.Contains(line.Entity) &&
                        DrawingAnnotationRules.SameChamfer(line.Dx/geometry.Scale,line.Dy/geometry.Scale,
                            (line.Start[2]-line.End[2])/geometry.Scale,size));
                    if (diagonal.Entity != null)
                    {
                        ApplyChamferQuantity(geometry,diagonal,dimension,size,findings);
                        if (original.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden)
                        {
                            var leader = ChamferLeader(geometry, diagonal, original);
                            if (leader.Valid && original.SetPosition2(leader.X, leader.Y, 0))
                                RememberChamfer(geometry, dimension, original);
                        }
                    }
                }
                completed[owner.Name] = size;
            }

            var profile = geometry.Lines;
            // 逐条试建会把同组倒角固定在枚举到的第一条边。先比较可见边及引线路径，再建一次原生尺寸。
            var candidates = from edge in profile
                where edge.Dx > EntityTolerance && edge.Dy > EntityTolerance &&
                    Math.Abs(edge.Dx - edge.Dy) <= Math.Max(0.000025, edge.Length * 0.015)
                let owner = ChamferOwner(edge.Entity, visibleInView[geometry])
                where owner != null && !completed.ContainsKey(owner)
                let reference = profile.FirstOrDefault(item => item.Length > edge.Length &&
                    (item.Aligned(true) || item.Aligned(false)) && edge.Touches(item))
                where reference.Entity != null
                select (Edge: edge, Reference: reference, Owner: owner);
            foreach (var group in candidates.GroupBy(item => item.Owner, StringComparer.OrdinalIgnoreCase))
            {
                var ranked = group.Select(item => (item.Edge, item.Reference, Leader: ChamferLeader(geometry,item.Edge)))
                    .Where(item => item.Leader.Valid).OrderBy(item => item.Leader.Score);
                foreach (var item in ranked)
                {
                    var expected = Math.Max(item.Edge.Dx, item.Edge.Dy) / geometry.Scale;
                    if (!MakeChamfer(geometry,item.Edge,item.Reference,expected,findings,item.Leader)) continue;
                    completed[group.Key] = expected;
                    break;
                }
            }
        }

        var imported = views.SelectMany(view => view.OriginalDimensions.Select(item => (View: view, Dimension: item,
            Owner: item.GetDimension2(0)?.GetFeatureOwner() as IFeature)))
            .Where(item => item.Owner != null && featureNames.Contains(item.Owner.Name) && !item.Dimension.GetOverride()).ToArray();
        var configuration = views[0].View.ReferencedConfiguration;
        foreach (var featureName in featureNames.Except(completed.Keys, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            var items = imported.Where(item => string.Equals(item.Owner.Name, featureName, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Dimension).ToArray();
            var angleDimension = items.FirstOrDefault(item => item.Type2 == (int)swDimensionType_e.swAngularDimension);
            var angle = angleDimension != null ? ReadValue(angleDimension) : ReadFeatureAngle(features[featureName], configuration);
            if (!double.IsNaN(angle) && !Is45Degrees(angle))
            {
                var distances = items.Where(d => LinearChamferSize(d) && CanReplacePlainDimension(d)).ToArray();
                PluginDiagnosticLog.Record("工程图非等边倒角",featureName+" · 导入 "+items.Length+" · 可替换 "+distances.Length+" · 角度 "+angle);
                if (distances.Length == 1 && distances[0].GetAnnotation() is IAnnotation annotation &&
                    !annotation.IsDangling() && (angleDimension == null || CanReplacePlainDimension(angleDimension)) &&
                    AttachCurvedChamfer(allowedViews,features[featureName],configuration,ReadValue(distances[0]),angle,distances[0],angleDimension))
                {
                    HideDimension(distances[0]);
                    if (angleDimension != null) HideDimension(angleDimension);
                }
                continue;
            }
            var plainDistances = items.Where(item => LinearChamferSize(item) &&
                item.GetAnnotation() is IAnnotation annotation && !annotation.IsDangling()).ToArray();
            var candidate = plainDistances.Length > 0 &&
                plainDistances.All(item => EquivalentValue(ReadValue(item), ReadValue(plainDistances[0])))
                ? plainDistances[0] : null;
            var eligible = allowedViews.Where(view => visibleInView[view].Contains(featureName)).ToArray();
            var candidateSize = candidate == null ? 0 : ReadValue(candidate);
            if (candidate!=null && Is45Degrees(angle) && CanReplacePlainDimension(candidate) &&
                ConeLeader(allowedViews,featureName,candidateSize,angle,"C\""+candidate.GetNameForSelection()+"\""))
            {
                completed[featureName]=candidateSize;
                continue;
            }
            if (eligible.Length == 0)
            {
                var sectionSize = TrySectionInternalChamfer(views, featureName, candidateSize);
                if (sectionSize > 0) completed[featureName] = sectionSize;
                else findings.Add("倒角「" + featureName + "」 · " + DrawingAnnotationRules.HiddenChamferFinding);
                continue;
            }

            var size = CreateCoaxialChamfer(eligible,featureName,candidateSize,findings);
            if (size > 0) completed[featureName] = size;
            else if (candidate != null && Is45Degrees(angle) && MakeLinkedChamferNote(eligible, featureName, candidate, angleDimension))
                completed[featureName] = candidateSize;
            else
            {
                var sectionSize = TrySectionInternalChamfer(views, featureName, candidateSize);
                if (sectionSize > 0) completed[featureName] = sectionSize;
                else findings.Add("倒角「" + featureName + "」 · " + DrawingAnnotationRules.HiddenChamferFinding);
            }
        }
        foreach (var (geometry, item, source) in imported)
        {
            if (DrawingAnnotationRules.PerimeterText((item.GetText(TextPrefix)??"")+" "+item.GetText(TextSuffix)) ||
                !CanReplacePlainDimension(item)) continue;
            var type = (swDimensionType_e)item.Type2;
            var visible = IsVisibleChamferAttachment(geometry, item, source.Name);
            if (type == swDimensionType_e.swChamferDimension)
            {
                if (!visible && ReadChamfer(item, out _, out _)) HideDimension(item);
                continue;
            }
            var angle = ReadFeatureAngle(source, configuration);
            var anglePart = type == swDimensionType_e.swAngularDimension && Is45Degrees(ReadValue(item));
            var replaced = completed.TryGetValue(source.Name, out var size);
            var distancePart = LinearChamferSize(item) && (replaced ? EquivalentValue(ReadValue(item), size) : Is45Degrees(angle) ||
                imported.Any(other => other.Owner.Name == source.Name &&
                    other.Dimension.Type2 == (int)swDimensionType_e.swAngularDimension && Is45Degrees(ReadValue(other.Dimension))));
            if ((anglePart || distancePart) && (replaced || !visible)) HideDimension(item);
        }
    }

    private double TrySectionInternalChamfer(ViewGeometry[] views, string feature, double knownSize)
    {
        foreach (var parent in views)
        {
            foreach (var opening in parent.Circles)
            {
                var faces = AdjacentFaces(opening.Entity).Where(face => face.GetSurface() is ISurface surface && surface.IsCone() &&
                    face.GetFeature() is IFeature owner && string.Equals(owner.Name, feature, StringComparison.OrdinalIgnoreCase));
                foreach (var cone in faces)
                {
                    var rings = CircleEdges(cone).Where(ring => SameAxis(opening.Axis, ring.Circle)).ToArray();
                    if (rings.Length != 2) continue;
                    var inner = rings.OrderBy(ring => ring.Circle[6]).First();
                    var outer = rings.OrderByDescending(ring => ring.Circle[6]).First();
                    var radialSize = outer.Circle[6] - inner.Circle[6];
                    var axialSize = AxisDistance(outer.Circle, inner.Circle);
                    if (!EquivalentValue(opening.Diameter, outer.Circle[6] * 2) ||
                        !EquivalentValue(AxisDistance(outer.Circle, opening.Axis), 0) ||
                        radialSize <= EntityTolerance || !EquivalentValue(radialSize, axialSize) ||
                        knownSize > 0 && !EquivalentValue(knownSize, radialSize) ||
                        !AdjacentFaces(inner.Edge).Any(face => IsInternalCylinder(face, inner.Circle, inner.Circle[6] * 2)))
                        continue;

                    // 仅读取孔口不会改变视图。真正开始剖切时才使原生轮廓引用失效。
                    coneOutlines.Clear();
                    if (TryPartialSection(parent, opening, cut =>
                    {
                        var matchCount = 0;
                        var projectedOuter = ProjectSectionRim(parent, cut, outer.Circle, outer.Circle[6]);
                        var projectedInner = ProjectSectionRim(parent, cut, inner.Circle, inner.Circle[6]);
                        foreach (var edge in cut.Lines.Where(line => line.Dx > EntityTolerance && line.Dy > EntityTolerance))
                        {
                            if (edge.Entity is not IEdge native) continue;
                            var openingVertex = SectionRimVertex(edge, native, outer.Circle, outer.Circle[6], projectedOuter);
                            var insideVertex = SectionRimVertex(edge, native, inner.Circle, inner.Circle[6], projectedInner);
                            if (!SectionEdgeJoinsRims(edge, projectedOuter, projectedInner) &&
                                (openingVertex == null || insideVertex == null || ReferenceEquals(openingVertex, insideVertex))) continue;
                            matchCount++;
                            var reference = cut.Lines.FirstOrDefault(line => (line.Aligned(true) || line.Aligned(false)) &&
                                edge.Touches(line));
                            if (reference.Entity != null && MakeChamfer(cut, edge, reference, radialSize)) return true;
                            if (openingVertex != null && insideVertex != null && !ReferenceEquals(openingVertex, insideVertex) &&
                                MakeSectionChamferNote(cut, edge, openingVertex, insideVertex, radialSize)) return true;
                            var leader = ChamferLeader(cut,edge);
                            if (leader.Valid && InsertVerifiedHoleNote(cut, ChamferAnchor(edge), "C" + Millimetres(radialSize), leader.X, leader.Y))
                                return true;
                        }
                        PluginDiagnosticLog.Record("工程图局部剖视", cut.View.GetName2() +
                            " · 核实倒角斜边 " + matchCount + " 条 · 预期孔口 " + string.Join(" / ", projectedOuter.Select(SectionPointLog)) +
                            "，孔底 " + string.Join(" / ", projectedInner.Select(SectionPointLog)) +
                            "，剖面斜边 " + string.Join(" / ", cut.Lines.Where(line => line.Dx > EntityTolerance && line.Dy > EntityTolerance)
                                  .Take(4).Select(line => SectionPointLog(line.Start) + "→" + SectionPointLog(line.End))));
                        return false;
                    })) return radialSize;
                }
            }
        }
        return 0;
    }

    private bool MakeSectionChamferNote(ViewGeometry cut, ProjectedEdge edge, IVertex opening, IVertex inside, double size)
    {
        var midX = (edge.Start[0] + edge.End[0]) / 2;
        var midY = (edge.Start[1] + edge.End[1]) / 2;
        var leader = ChamferLeader(cut,edge);
        if (!leader.Valid) return false;
        var x = leader.X;
        var y = leader.Y;

        IDisplayDimension measured = null;
        var nativeValue = TryCreate(cut, opening, inside, size, swDimensionType_e.swHorLinearDimension,
            () => document.AddHorizontalDimension2(midX, y, 0) as IDisplayDimension, created => measured = created);
        if (!nativeValue || string.IsNullOrWhiteSpace(measured.GetNameForSelection()))
        {
            // The cut edge itself is native and has just been verified against both model rims.
            // A draft may therefore carry the measured C value if a native reference dimension is unavailable.
            return InsertVerifiedHoleNote(cut, new Anchor(edge.Entity, midX, midY), "C" + Millimetres(size), x, y);
        }
        var link = "C\"" + measured.GetNameForSelection() + "\"";
        if (InsertLinkedChamferNote(cut, edge, link, x, y) ||
            InsertVerifiedHoleNote(cut, new Anchor(edge.Entity, midX, midY), "C" + Millimetres(size), x, y))
        {
            HideDimension(measured);
            return true;
        }
        return false;
    }

    // 异形曲面没有可选的斜直线，选择同时看得见两条边界且能分辨倒角宽度的视图。
    private bool AttachCurvedChamfer(ViewGeometry[] views, IFeature owner, string configuration, double length, double angle,IDisplayDimension distance,IDisplayDimension degrees)
    {
        var text = DrawingAnnotationRules.CurvedChamfer(length,angle);
        var expected = CurvedFeatureText(owner,configuration);
        PluginDiagnosticLog.Record("工程图曲面倒角",owner.Name+" · 特征 "+expected+" · 视图 "+text+" · 曲边 "+string.Join("/",views.Select(v => v.CurvedEdges.Count)));
        if (text.Length == 0 || document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)
            != (int)swLengthUnit_e.swMM || expected != text) return false;
        var expression=degrees==null ? text : "\""+distance.GetNameForSelection()+"\"×\""+degrees.GetNameForSelection()+"\"";
        if (ConeLeader(views,owner.Name,length,angle,expression)) return true;
        var faces = (owner.GetFaces() as object[] ?? Array.Empty<object>()).OfType<IFace2>().ToArray();
        if (faces.Length != 1 || faces[0].GetSurface() is not ISurface surface || surface.IsPlane() ||
            faces[0].GetEdges() is not object[] edges || edges.Length != 2 || edges.Any(e => e is not IEdge)) return false;
        foreach (var v in views)
        {
            // 来自零件特征和工程图组件的 COM 对象可能不同。使用当前视图的实际可选边，
            // 通过两侧面的特征和曲边数量核对，不能直接选择零件域的边。
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { owner.Name };
            var visible = v.CurvedEdges.OfType<IEdge>().Where(x=>ChamferOwner(x,known) != null).ToArray();
            if (visible.Length != 2) continue;
            PluginDiagnosticLog.Record("工程图曲面倒角",owner.Name+" · 已核对两边界 "+v.View.GetName2());
            var transform = v.View.ModelToViewTransform;
            var p = visible.Select(e => Project(e.GetCurveParams3()?.StartPoint as double[],null,transform)).ToArray();
            if (p.Any(x => x == null)) continue;
            var span = Math.Sqrt(Math.Pow(p[0][0]-p[1][0],2)+Math.Pow(p[0][1]-p[1][1],2));
            // 该长度取自模型，不按曲面边界的纸面投影间隔量取；仅要求两边界在该视图中可分辨。
            if (span <= DrawingAnnotationRules.StationTolerance) continue;
            var x = p[0][0] > v.Bounds.X ? v.Bounds.Right+Offset : v.Bounds.Left-Offset;
            var y = p[0][1] > v.Bounds.Y ? v.Bounds.Top+Offset : v.Bounds.Bottom-Offset;
            if (!CanPlace(x,y)) continue;
            for (var i = 0; i < visible.Length; i++)
                if (InsertVerifiedHoleNote(v,new Anchor(visible[i],p[i][0],p[i][1]),text,x,y)) return true;
        }
        return false;
    }

    private static string CurvedFeatureText(IFeature owner,string configuration)
    {
        double length = 0, angle = 0;
        if (string.IsNullOrEmpty(configuration)) return "";
        for (var dim = owner.GetFirstDisplayDimension() as IDisplayDimension; dim != null;
            dim = owner.GetNextDisplayDimension(dim) as IDisplayDimension)
        {
            var native = dim.GetDimension2(0);
            if (native?.GetSystemValue3((int)swInConfigurationOpts_e.swSpecifyConfiguration,new[]{configuration})
                is not double[] values || values.Length != 1 || native.Tolerance?.Type > 0) return "";
            if (dim.Type2 == (int)swDimensionType_e.swAngularDimension && angle == 0) angle = values[0];
            else if (dim.Type2 == (int)swDimensionType_e.swLinearDimension && length == 0) length = values[0];
            else return "";
        }
        return DrawingAnnotationRules.CurvedChamfer(length,angle);
    }

    // 圆锥倒角沿轴向投影时，斜边是轮廓线。两端圆边只用于核对尺寸，不能用跨圆心的线性尺寸代替引线。
    private double CreateCoaxialChamfer(ViewGeometry[] views, string feature,
        double candidateSize,List<string> findings)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { feature };
        foreach (var geometry in views)
        {
            var rims = geometry.Rims.Where(rim => ChamferOwner(rim.Entity, known) != null).ToArray();
            for (var i = 0; i < rims.Length; i++)
            {
                for (var j = i + 1; j < rims.Length; j++)
                {
                    var first = rims[i];
                    var second = rims[j];
                    var size = Math.Abs(first.Diameter - second.Diameter) / 2;
                    if (size <= EntityTolerance || !SameAxis(first.Axis, second.Axis) ||
                        candidateSize > 0 && !EquivalentValue(size, candidateSize)) continue;
                    var dx = Math.Abs(first.X - second.X);
                    var dy = Math.Abs(first.Y - second.Y);
                    var horizontal = dx > dy;
                    var distance = (horizontal ? dx : dy) / geometry.Scale;
                    if (!EquivalentValue(distance, size) || !Is45Degrees(Math.Atan2(size, distance)) ||
                        Math.Min(dx, dy) > EntityTolerance) continue;
                    // 不在重建前后持有临时轮廓边。真实斜边由 MakeLinkedChamferNote 处理。
                    // 老版本或简化视图可能不提供可选轮廓。仅在两圆边都可见且实际测量已核实后保留原生尺寸。
                    var above = Math.Max(first.Y, second.Y) >= geometry.Bounds.Y;
                    var right = Math.Max(first.X, second.X) >= geometry.Bounds.X;
                    var x = horizontal ? (first.X + second.X) / 2 : right ? geometry.Bounds.Right + Offset : geometry.Bounds.Left - Offset;
                    var y = horizontal ? above ? geometry.Bounds.Top + Offset : geometry.Bounds.Bottom - Offset : (first.Y + second.Y) / 2;
                    if (!CanPlace(x, y)) continue;
                    var type = horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
                    IDisplayDimension label = null;
                    if (!TryCreate(geometry, first.Entity, second.Entity, size, type, () => (horizontal
                            ? document.AddHorizontalDimension2(x, y, 0) : document.AddVerticalDimension2(x, y, 0)) as IDisplayDimension,
                        created => label = created)) continue;
                    if (ConeLeader(views,feature,size,Math.PI/4,"C\""+label.GetNameForSelection()+"\""))
                    {
                        HideDimension(label);
                        return size;
                    }
                    label.SetText(TextPrefix, "C");
                    if (label.GetText(TextPrefix) != "C" || !(label.GetAnnotation() is IAnnotation annotation)) return 0;
                    linkedChamfers.Add((annotation.GetName(), size));
                    findings.Add(geometry.View.GetName2()+" · 倒角「"+feature+"」已核对尺寸，未能关联轮廓引线，请核对标注位置。");
                    return size;
                }
            }
        }
        return 0;
    }

    private bool MakeLinkedChamferNote(ViewGeometry[] views, string feature, IDisplayDimension distance, IDisplayDimension angle)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { feature };
        var distanceName = distance.GetNameForSelection();
        var angleName = angle?.GetNameForSelection();
        if (string.IsNullOrWhiteSpace(distanceName) || distanceName.Contains("\"")) return false;
        var prefix = "\"" + distanceName + "\"";
        var link = !string.IsNullOrWhiteSpace(angleName) && !angleName.Contains("\"")
            ? prefix + "×\"" + angleName + "\"" : "C" + prefix;
        foreach (var geometry in views)
        {
            var candidates = geometry.Lines.Where(edge => edge.Dx > EntityTolerance && edge.Dy > EntityTolerance &&
                    ChamferOwner(edge.Entity,known) != null)
                .Select(edge => (Edge: edge, Leader: ChamferLeader(geometry,edge)))
                .Where(item => item.Leader.Valid).OrderBy(item => item.Leader.Score);
            foreach (var item in candidates)
                if (InsertLinkedChamferNote(geometry,item.Edge,
                    DrawingAnnotationRules.PerimeterText(feature) && ContinuousRim(item.Edge.Entity,feature) ? "沿周倒角 "+link : link,
                    item.Leader.X,item.Leader.Y)) return true;
        }
        return false;
    }

    private bool InsertLinkedChamferNote(ViewGeometry geometry, ProjectedEdge diagonal, string link, double x, double y)
    {
        var edge = diagonal.Entity;
        var tip = ChamferAnchor(diagonal);
        var normal = DrawingAnnotationRules.ChamferNormal(diagonal.End[0]-diagonal.Start[0],diagonal.End[1]-diagonal.Start[1],
            tip.X-geometry.Bounds.X,tip.Y-geometry.Bounds.Y);
        document.ClearSelection2(true);
        INote note = null;
        var discarding = false;
        bool Discard()
        {
            if (note == null) return false;
            discarding = true;
            document.ClearSelection2(true);
            if (note.GetAnnotation() is not IAnnotation invalid || !invalid.Select3(false,null) ||
                !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("未能安全撤除未通过关联核对的倒角文字，草稿未保存。");
            return false;
        }
        try
        {
            if (!SelectInView(geometry.View,edge,false)) return false;
            note = document.InsertNote(link) as INote;
            if (note == null) return false;
            note.PropertyLinkedText = link;
            var height = note.GetHeight();
            if (!(height>.001 && height<.006)) height=.0035;
            var width = DrawingAnnotationRules.InkWidth(note.GetText()??"",height);
            // SetPosition2 采用文字左端，左向引线要为文字和水平折段留出完整宽度。
            var left = DrawingAnnotationRules.ChamferTextLeft(x,normal.X,width);
            if (!CanPlace(left,y) || !CanPlace(left+width,y)) return Discard();
            x = left;
            var annotation = note.GetAnnotation() as IAnnotation;
            annotation?.SetLeader3((int)swLeaderStyle_e.swBENT,(int)swLeaderSide_e.swLS_SMART,true,false,false,false);
            if (annotation != null && annotation.SetPosition2(x, y, 0) && annotation.GetLeaderCount() > 0 &&
                annotation.GetAttachedEntityCount3() > 0 && !annotation.IsDangling() && ValidChamferNote(note, link))
            {
                // 引线坐标按文字、折点、尖端排列。以实际末段校验，防止自动折弯后朝向反转。
                if (!DrawingAnnotationRules.ExternalChamferPath(normal.X,normal.Y,annotation.GetLeaderPointsAtIndex(0) as double[]))
                {
                    var retryX=x+Offset*normal.X;
                    var retryY=y+Offset*normal.Y;
                    if (!CanPlace(retryX,retryY) || !CanPlace(retryX+width,retryY) ||
                        !annotation.SetPosition2(retryX,retryY,0) || annotation.IsDangling() ||
                        !DrawingAnnotationRules.ExternalChamferPath(normal.X,normal.Y,annotation.GetLeaderPointsAtIndex(0) as double[]))
                        return Discard();
                }
                chamferNormals[link]=normal;
                linkedChamferNotes.Add(link);
                return true;
            }
            return Discard();
        }
        catch (COMException error) when (!discarding)
        {
            RecordNativeAnnotation("倒角引线",geometry.View,error);
            return Discard();
        }
        finally { document.ClearSelection2(true); }
    }

    private static bool ValidChamferNote(INote note, string link)
    {
        var text = note.GetText() ?? string.Empty;
        return note.PropertyLinkedText == link && !text.Contains("@") &&
            text.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) < 0 && text.Any(char.IsDigit);
    }

    private readonly Dictionary<string,(double X,double Y)> chamferNormals = new();

    internal void VerifyLinkedChamfers(DrawingReadback saved,List<string> findings)
    {
        foreach (var group in groupedChamfers)
        {
            var prefix = DrawingAnnotationRules.ChamferPrefix(group.Count);
            var count = saved.Views.Where(v => v.GetName2() == group.View).SelectMany(saved.Dimensions)
                .Count(d => saved.Prefix(d) == prefix && saved.Annotation(d) is IAnnotation a &&
                    a.GetName() == group.Annotation && !saved.Dangling(a) && a.GetAttachedEntityCount3() > 0 &&
                    a.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    ReadChamfer(d,out var value,out var angle) && DrawingAnnotationRules.MatchesChamfer(value,angle,group.Size));
            if (count != 1) findings.Add(group.View+" · 同面倒角数量或尺寸关联待核对。");
        }
        if (linkedChamfers.Count == 0 && linkedChamferNotes.Count == 0) return;
        var views = saved.Pages.SelectMany(sheet => sheet.OfType<IView>()).ToArray();
        var found = views.SelectMany(saved.Dimensions)
            .Where(dimension => saved.Prefix(dimension) == "C")
            .Select(dimension => (Annotation: saved.Annotation(dimension), Length: ReadValue(dimension)))
            .Where(item => item.Annotation != null && !saved.Dangling(item.Annotation) && item.Annotation.GetAttachedEntityCount3() > 0)
            .Select(item => (item.Annotation.GetName(), item.Length)).ToArray();
        var notes = linkedChamferNotes.Count == 0 ? Array.Empty<INote>() : views.SelectMany(saved.Notes).ToArray();
        foreach (var pair in chamferNormals)
            if (!notes.Any(n=>ValidChamferNote(n,pair.Key) && n.GetAnnotation() is IAnnotation a && a.GetLeaderCount()>0 &&
                DrawingAnnotationRules.ExternalChamferPath(pair.Value.X,pair.Value.Y,a.GetLeaderPointsAtIndex(0) as double[])))
                findings.Add("倒角引线重开后未能核实从外侧指向斜边，请复核箭头方向。");
        if (linkedChamfers.Any(expected => !found.Any(actual => actual.Item1 == expected.Annotation &&
                EquivalentValue(actual.Item2, expected.Length))) || linkedChamferNotes.Any(link =>
                !notes.Any(note => ValidChamferNote(note,link) && note.GetAnnotation() is IAnnotation annotation &&
                    !saved.Dangling(annotation) && annotation.GetLeaderCount() > 0 && annotation.GetAttachedEntityCount3() > 0)))
            throw new DrawingToolException("草稿重开后未能核对关联倒角标注，已保留原图，请核对模型后重试。");
    }

    private static double ReadFeatureAngle(IFeature feature, string configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration)) return double.NaN;
        for (var displayed = feature.GetFirstDisplayDimension() as IDisplayDimension; displayed != null;
            displayed = feature.GetNextDisplayDimension(displayed) as IDisplayDimension)
            if (displayed.Type2 == (int)swDimensionType_e.swAngularDimension
                && displayed.GetDimension2(0)?.GetSystemValue3((int)swInConfigurationOpts_e.swSpecifyConfiguration,
                    new[] { configuration }) is double[] values && values.Length == 1)
                return values[0];
        return double.NaN;
    }

    private static bool LinearChamferSize(IDisplayDimension item)
    {
        var type = (swDimensionType_e)item.Type2;
        return (type == swDimensionType_e.swLinearDimension || type == swDimensionType_e.swHorLinearDimension ||
            type == swDimensionType_e.swVertLinearDimension) && item.ShowDimensionValue && ReadValue(item) > 0
            && string.IsNullOrEmpty(item.GetText(TextPrefix))
            && string.IsNullOrEmpty(item.GetText((int)swDimensionTextParts_e.swDimensionTextSuffix));
    }

    private static HashSet<string> VisibleChamfers(ViewGeometry geometry, HashSet<string> features)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var edge in geometry.Lines)
        {
            if (edge.Dx <= EntityTolerance || edge.Dy <= EntityTolerance) continue;
            var owner = ChamferOwner(edge.Entity, features);
            if (owner != null) result.Add(owner);
        }

        var profiles = geometry.Rims.Select(rim => ChamferOwner(rim.Entity, features)).Where(owner => owner != null)
            .GroupBy(owner => owner, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (profiles.Count == 0) return result;
        foreach (var component in (geometry.View.GetVisibleComponents() as object[] ?? Array.Empty<object>()).OfType<Component2>())
        {
            var visible = geometry.View.GetVisibleEntities2(component, (int)swViewEntityType_e.swViewEntityType_Face) as object[];
            foreach (var face in (visible ?? Array.Empty<object>()).OfType<IFace2>())
            {
                if (face.GetSurface() is ISurface surface && surface.IsCone() &&
                    face.GetFeature() is IFeature feature && profiles.Contains(feature.Name))
                    result.Add(feature.Name);
            }
        }
        return result;
    }

    private static bool IsVisibleChamferAttachment(ViewGeometry geometry, IDisplayDimension dimension, string feature)
    {
        if (dimension.GetAnnotation() is not IAnnotation annotation || annotation.IsDangling() ||
            annotation.GetAttachedEntities3() is not object[] attached) return false;
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { feature };
        return attached.Any(entity => geometry.Lines.Any(edge => ReferenceEquals(edge.Entity, entity) &&
            edge.Dx > EntityTolerance && edge.Dy > EntityTolerance && ChamferOwner(edge.Entity, known) != null));
    }

    private static string ChamferOwner(object entity, HashSet<string> known)
    {
        var faces = (entity as IEdge)?.GetTwoAdjacentFaces2() as object[];
        foreach (var face in (faces ?? Array.Empty<object>()).OfType<IFace2>())
            if (face.GetFeature() is IFeature feature && known.Contains(feature.Name)) return feature.Name;
        return null;
    }

    private static (IFace2 Plane,string Feature) ChamferScope(object edge)
    {
        IFace2 plane = null;
        string feature = null;
        foreach (var face in AdjacentFaces(edge))
        {
            if (face.GetFeature() is IFeature f && f.GetTypeName2() == "Chamfer") feature = f.Name;
            else if (face.GetSurface() is ISurface s && s.IsPlane()) plane = face;
        }
        return (plane,feature);
    }

    // HS18 只从实际斜边相邻的倒角面出发。相邻平面必须有整个闭环由同一等距特征加工。
    // 圆柱口/锥口也可能只有一条完整圆边。不能按可见线段数折算倒角数量。
    private static bool ContinuousRim(object edge,string feature)
    {
        foreach (var bevel in AdjacentFaces(edge))
        {
            if (bevel.GetFeature() is not IFeature owner || owner.Name!=feature || owner.GetTypeName2()!="Chamfer" ||
                owner.GetDefinition() is not IChamferFeatureData2 spec) continue;
            var uniform = spec.Type == (int)swChamferType_e.swChamferEqualDistance ||
                spec.Type == (int)swChamferType_e.swChamferAngleDistance && Is45Degrees(spec.EdgeChamferAngle) ||
                spec.Type == (int)swChamferType_e.swChamferDistanceDistance && spec.EqualDistance;
            if (!uniform) continue;
            foreach (var boundary in (bevel.GetEdges() as object[] ?? Array.Empty<object>()).OfType<IEdge>())
            foreach (var face in AdjacentFaces(boundary))
            {
                if (face.GetFeature() is IFeature ownerFace && ownerFace.Name==feature ||
                    face.GetSurface() is not ISurface surface || !surface.IsPlane()) continue;
                foreach (var loop in (face.GetLoops() as object[] ?? Array.Empty<object>()).OfType<ILoop2>())
                {
                    if (loop.GetEdges() is not object[] edges || edges.Length==0 || edges.Length>EntityLimit ||
                        !edges.Contains(boundary) || edges.Length!=loop.GetEdgeCount()) continue;
                    if (edges.All(e=>AdjacentFaces(e).Any(f=>f.GetFeature() is IFeature other &&
                        other.GetTypeName2()=="Chamfer" && other.Name==feature))) return true;
                }
            }
        }
        return false;
    }

    private static bool PerimeterInstruction(object edge,IDisplayDimension dimension,string text,
        string label,List<string> findings,bool writing)
    {
        var owner = AdjacentFaces(edge).Select(face=>face.GetFeature()).OfType<IFeature>()
            .FirstOrDefault(feature=>feature.GetTypeName2()=="Chamfer");
        var explicitText=DrawingAnnotationRules.PerimeterText(text);
        if (!explicitText && !DrawingAnnotationRules.PerimeterText(owner?.Name)) return false;
        var instruction=explicitText ? text : owner.Name;
        if (owner==null || DrawingAnnotationRules.HasCornerCount(text) ||
            !DrawingAnnotationRules.CanExpressPerimeter(instruction,ContinuousRim(edge,owner.Name),true,true,true))
            findings.Add(label+" · HS18 沿周倒角的闭合范围或离散数量待核实，保留原标注。");
        else if (!explicitText)
        {
            if (writing && string.IsNullOrWhiteSpace(dimension.GetText(TextPrefix)) &&
                string.IsNullOrWhiteSpace(dimension.GetText(TextSuffix)))
                dimension.SetText(TextPrefix,"沿周倒角 ");
            if (!DrawingAnnotationRules.PerimeterText(dimension.GetText(TextPrefix)))
                findings.Add(label+" · HS18 请核对倒角是否需注明沿周范围。");
        }
        return true;
    }

    private static int ChamferPositions(IEnumerable<ProjectedEdge> lines,double scale,double size,
        (IFace2 Plane,string Feature) scope)
    {
        var positions = new HashSet<(double X,double Y)>();
        var unit = DrawingAnnotationRules.StationTolerance*scale;
        foreach (var line in lines)
        {
            if (!DrawingAnnotationRules.SameChamfer(line.Dx/scale,line.Dy/scale,(line.Start[2]-line.End[2])/scale,size)) continue;
            var other = ChamferScope(line.Entity);
            if (!ReferenceEquals(scope.Plane,other.Plane) || scope.Feature != other.Feature) continue;
            positions.Add((Math.Round((line.Start[0]+line.End[0])/(2*unit)),Math.Round((line.Start[1]+line.End[1])/(2*unit))));
        }
        return positions.Count;
    }

    // 只读打开时可见边集可能为空，从原生倒角附着的实际加工平面反查同一特征。
    private void CheckChamferGroups(ViewGeometry geometry,string label,List<string> findings)
    {
        var seen = new HashSet<(IFace2,string,string)>();
        foreach (var dim in geometry.OriginalDimensions)
        {
            if (audit.Kind(dim) != swDimensionType_e.swChamferDimension || !ReadChamfer(dim,out var a,out var b) ||
                audit.Annotation(dim) is not IAnnotation an || audit.Dangling(an) ||
                an.GetAttachedEntities3() is not object[] attached) continue;
            var scale = geometry.Scale;
            if (!(scale>0) || geometry.View.ModelToViewTransform is not MathTransform transform) continue;
            foreach (var edge in attached.OfType<IEdge>())
            {
                var scope = ChamferScope(edge);
                if (DrawingAnnotationRules.PerimeterText(CheckedText(dim)) ||
                    DrawingAnnotationRules.PerimeterText(scope.Feature))
                {
                    if (!AdjacentFaces(edge).Any(face=>face.GetFeature() is IFeature f && f.GetTypeName2()=="Chamfer")) continue;
                    PerimeterInstruction(edge,dim,CheckedText(dim),label,findings,false);
                    break;
                }
                if (scope.Plane == null || scope.Feature == null) continue;
                var edges = scope.Plane.GetEdges() as object[] ?? Array.Empty<object>();
                if (edges.Length > EntityLimit) continue;
                var measured = new ViewGeometry(geometry.View,viewBorder,Array.Empty<IDisplayDimension>());
                foreach (var other in edges.OfType<IEdge>())
                    if (other.GetCurve() is ICurve curve && curve.IsLine())
                        AddProjectedEdge(measured,other,null,transform);
                var source = measured.Lines.FirstOrDefault(line=>ReferenceEquals(line.Entity,edge));
                if (source.Entity == null) continue;
                var size = source.Dx/scale;
                if (!DrawingAnnotationRules.SameChamfer(size,source.Dy/scale,(source.Start[2]-source.End[2])/scale,size) ||
                    !DrawingAnnotationRules.MatchesChamfer(a,b,size)) continue;
                var count = ChamferPositions(measured.Lines,scale,size,scope);
                if (!seen.Add((scope.Plane,scope.Feature,Millimetres(size))))
                    findings.Add(label+" · 同面同特征的相同倒角重复标注，请核对独立公差后合并。");
                if (count>1 && audit.Prefix(dim)!=DrawingAnnotationRules.ChamferPrefix(count))
                    findings.Add(label+" · 同面等边倒角共 "+count+" 处，请核对倒角数量前缀。");
                break;
            }
        }
    }

    private void ApplyChamferQuantity(ViewGeometry geometry,ProjectedEdge source,IDisplayDimension dimension,
        double size,List<string> findings)
    {
        var scale = geometry.Scale;
        var scope = ChamferScope(source.Entity);
        if (scale <= 0 || dimension.GetOverride() ||
            dimension.GetDimension2(0)?.Tolerance?.Type > 0 || dimension.GetAnnotation() is not IAnnotation annotation ||
            annotation.IsDangling() || annotation.GetAttachedEntityCount3() == 0) return;
        var text=(dimension.GetText(TextPrefix)??"")+" "+(dimension.GetText(TextSuffix)??"");
        if (PerimeterInstruction(source.Entity,dimension,text,geometry.View.GetName2(),findings,true)) return;
        if (scope.Plane == null || scope.Feature == null) return;
        var count = ChamferPositions(geometry.Lines,scale,size,scope);
        if (count < 2) return;
        var name = geometry.View.GetName2();
        var key = (geometry.View,scope.Plane,scope.Feature,Millimetres(size));
        if (retainedChamfers.Contains(key))
        {
            if (CanReplacePlainDimension(dimension)) HideDimension(dimension);
            return;
        }
        var prefix = DrawingAnnotationRules.ChamferPrefix(count);
        var previous = dimension.GetText(TextPrefix) ?? "";
        if (previous.Length != 0 && previous != prefix) return;
        if (previous != prefix) dimension.SetText(TextPrefix,prefix);
        if (dimension.GetText(TextPrefix) != prefix)
        {
            findings.Add(name+" · 未能写入倒角数量，请核对同面倒角。");
            return;
        }
        retainedChamfers.Add(key);
        groupedChamfers.Add((name,annotation.GetName(),count,size));
        PluginDiagnosticLog.Record("工程图同面倒角",name+" · "+scope.Feature+" · "+prefix+"C"+Millimetres(size));
    }

    private readonly HashSet<(IView,IFace2,string,string)> retainedChamfers = new();

    private static Anchor ChamferAnchor(ProjectedEdge edge) =>
        new Anchor(edge.Entity,(edge.Start[0]+edge.End[0])/2,(edge.Start[1]+edge.End[1])/2);

    private static DrawingDimensionLabel ReadChamferObstacle(ViewGeometry geometry,IDisplayDimension dimension,
        IAnnotation annotation = null)
    {
        try { return DrawingDimensionLabel.Read(geometry.View,dimension,annotation ?? (dimension.GetAnnotation() as IAnnotation)); }
        catch (COMException error) { RecordNativeAnnotation("倒角引线避让",geometry.View,error); return null; }
    }

    private void RememberChamfer(ViewGeometry geometry, IDisplayDimension dimension, IAnnotation annotation)
    {
        if (!chamferObstacles.TryGetValue(geometry,out var obstacles)) return;
        obstacles.RemoveAll(item => ReferenceEquals(item.Annotation,annotation));
        if (ReadChamferObstacle(geometry,dimension,annotation) is DrawingDimensionLabel label)
            obstacles.Add(label);
    }

    // 只在首次遇到倒角时读取本视图的尺寸线和文字。候选斜边和延长距离的比较不再访问 COM。
    private (bool Valid,double X,double Y,double Score) ChamferLeader(ViewGeometry geometry,ProjectedEdge edge,
        IAnnotation moving = null)
    {
        var start = ChamferAnchor(edge);
        var bounds = geometry.Bounds;
        var normal = DrawingAnnotationRules.ChamferNormal(edge.End[0]-edge.Start[0],edge.End[1]-edge.Start[1],
            start.X-bounds.X,start.Y-bounds.Y);
        if (normal.X == 0 && normal.Y == 0) return default;
        if (!chamferObstacles.TryGetValue(geometry,out var obstacles))
        {
            obstacles = geometry.OriginalDimensions.Select(d => ReadChamferObstacle(geometry,d))
                .Where(label => label != null).ToList();
            chamferObstacles.Add(geometry,obstacles);
        }

        static double Exit(double origin,double direction,double low,double high) => direction == 0
            ? double.PositiveInfinity : ((direction > 0 ? high + Offset : low - Offset) - origin)/direction;
        (bool Valid,double X,double Y,double Score) best = default;
        void Consider(double dx,double dy,double penalty)
        {
            var distance = Math.Max(Offset,Math.Min(Exit(start.X,dx,bounds.Left,bounds.Right),
                Exit(start.Y,dy,bounds.Bottom,bounds.Top)));
            for (var step = 0; step < 4; step++)
            {
                var length = distance + step*Offset;
                var x = start.X + length*dx;
                var y = start.Y + length*dy;
                var text = new DrawingBounds(x-Offset,y-Offset/2,x+Offset,y+Offset/2);
                if (!CanPlace(x,y) || !page.Contains(text,0) || title.Intersects(text,0) ||
                    chamferViews.Any(other => other != geometry && other.Bounds.Intersects(text,0))) continue;
                var score = obstacles.Where(item => !ReferenceEquals(item.Annotation,moving))
                    .Sum(item => item.RouteInterference(start.X,start.Y,x,y,text));
                // 优先避开文字和尺寸线；冲突相同且引线相近时，给上方的外形尺寸留出空间。
                var cost = score + penalty + length/(length+Offset)*0.5 + (dy > 0 ? 0.05 : 0);
                if (!best.Valid || cost < best.Score) best = (true,x,y,cost);
                if (score == 0) break;
            }
        }
        Consider(normal.X,normal.Y,0);
        // 法向出框或压字才试同侧的偏转方向，锚点仍在原斜边。
        if (!best.Valid || best.Score >= 4)
        {
            Consider(normal.X*0.8-normal.Y*0.6,normal.Y*0.8+normal.X*0.6,2);
            Consider(normal.X*0.8+normal.Y*0.6,normal.Y*0.8-normal.X*0.6,2);
        }
        return best;
    }

    private bool MakeChamfer(ViewGeometry geometry, ProjectedEdge edge, ProjectedEdge reference, double expected,
        List<string> findings = null, (bool Valid,double X,double Y,double Score) leader = default)
    {
        var view = geometry.View;
        if (!leader.Valid) leader = ChamferLeader(geometry,edge);
        if (!leader.Valid) return false;
        var x = leader.X;
        var y = leader.Y;
        document.ClearSelection2(true);
        try
        {
            if (!view.SelectEntity(edge.Entity, false) || !view.SelectEntity(reference.Entity, true)) return false;
            var dimension = ((IDrawingDoc)document).AddChamferDim(x, y, 0) as IDisplayDimension;
            if (dimension == null) return false;
            var annotation = dimension.GetAnnotation() as IAnnotation;
            if (annotation != null && !annotation.IsDangling() && ReadChamfer(dimension, out var value, out var angle) &&
                EquivalentValue(value, expected) && Is45Degrees(angle))
            {
                dimension.ChamferTextStyle = ChamferC;
                if (findings != null) ApplyChamferQuantity(geometry,edge,dimension,value,findings);
                RememberChamfer(geometry,dimension,annotation);
                return true;
            }
            document.ClearSelection2(true);
            if (annotation == null || !annotation.Select3(false, null) || !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("未能安全撤除未通过核对的倒角标注，草稿未保存。");
            return false;
        }
        catch (COMException error) { RecordNativeAnnotation("倒角", view, error); return false; }
        finally { document.ClearSelection2(true); }
    }
}
