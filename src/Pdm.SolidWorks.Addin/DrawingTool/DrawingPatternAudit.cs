using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private static void CheckPatternText(string text, string label, List<string> findings, double span)
    {
        if (DrawingAnnotationRules.InvalidGroupCount(text))
            findings.Add(label + " · HS17 请核对组数、每组数量与圆周阵列总数。");
        if (DrawingAnnotationRules.AmbiguousFaceCount(text))
            findings.Add(label + " · CL03 请注明每面数量或两面合计，保留适用端面。");
        foreach (Match expression in DrawingAnnotationRules.PitchExpression.Matches(text))
            if (!DrawingAnnotationRules.MatchesPitch(expression,0,0,span))
                findings.Add(label + " · CL13 间隔数、节距与首末实际跨度不一致。");
    }

    // 后台只读模式可能没有可见组件。只给自检提供模型证据，绝不把背面轮廓当可选可见边。
    private readonly Dictionary<(string Model,string Config), (IEdge Edge,ICurve Curve)[]> auditRims = new();

    private (IEdge Edge,ICurve Curve)[] ModelRims(IView view)
    {
        if (view.ReferencedDocument is not IModelDoc2 model || model is not IPartDoc part ||
            !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,view.ReferencedConfiguration,
                StringComparison.OrdinalIgnoreCase)) return Array.Empty<(IEdge,ICurve)>();
        var key = (model.GetPathName(),view.ReferencedConfiguration);
        if (auditRims.TryGetValue(key,out var rims)) return rims;
        var bodies = (part.GetBodies2((int)swBodyType_e.swSolidBody,true) as object[] ?? Array.Empty<object>()).OfType<IBody2>();
        var edges = bodies.SelectMany(b => (b.GetEdges() as object[] ?? Array.Empty<object>()).OfType<IEdge>())
            .Take(EntityLimit+1).ToArray();
        if (edges.Length > EntityLimit) return auditRims[key] = Array.Empty<(IEdge,ICurve)>();
        return auditRims[key] = edges.Select(edge => (Edge:edge, Curve:edge.GetCurve() as ICurve))
            .Where(pair => pair.Curve?.IsCircle() == true).ToArray();
    }

    private ViewGeometry ProjectedEvidence(ViewGeometry view)
    {
        var transform = view.View.ModelToViewTransform;
        if (transform == null) return view;
        var matrix = transform.ArrayData as double[];
        var result = new ViewGeometry(view.View,view.Border,view.OriginalDimensions);
        foreach (var (edge,curve) in ModelRims(view.View))
        {
            if (curve.CircleParams is not double[] axis || axis.Length < 7) continue;
            if (matrix?.Length >= 9 && !DrawingAnnotationRules.TrueShape(
                axis[3]*matrix[2]+axis[4]*matrix[5]+axis[5]*matrix[8])) continue;
            var neighbours = AdjacentFaces(edge).ToArray();
            var face = neighbours.FirstOrDefault(f => IsPerpendicularPlane(f,axis));
            if (face?.Normal is not double[] normal)
            {
                // 外圆与倒角相接时没有垂直端面。外圆只提供已核实的实体回转轴，不作为孔口。
                if (axis[6]*2*view.Scale >= Math.Min(view.Bounds.Width,view.Bounds.Height)-2*view.Border-DrawingAnnotationRules.ContactTolerance &&
                    neighbours.Any(f=>!f.FaceInSurfaceSense() && f.GetSurface() is ISurface s && s.IsCylinder()))
                    AddCircle(result,edge,curve,null,transform);
                continue;
            }
            var from = Project(axis,null,transform);
            var to = Project(new[] {axis[0]+normal[0],axis[1]+normal[1],axis[2]+normal[2]},null,transform);
            if (from == null || to == null || to[2] <= from[2]) continue;
            AddCircle(result,edge,curve,null,transform);
        }
        return result;
    }

    // 从平底或钻尖反查孔壁，避免在每个视图上对全部通孔的两端重复解析特征。
    private static IEnumerable<IFace2> SolidFaces(IView view)
    {
        if (view.ReferencedDocument is not IModelDoc2 model || model is not IPartDoc part ||
            !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,view.ReferencedConfiguration,
                StringComparison.OrdinalIgnoreCase)) yield break;
        foreach (var body in (part.GetBodies2((int)swBodyType_e.swSolidBody,true) as object[] ?? Array.Empty<object>()).OfType<IBody2>())
        foreach (var face in (body.GetFaces() as object[] ?? Array.Empty<object>()).OfType<IFace2>())
            yield return face;
    }

    private IEnumerable<HoleProfile> BlindMouths(IView view,ViewGeometry[] inspected,List<double[]> outsideCylinders,
        List<(IFace2 Wall,double[] Axis)> openings)
    {
        var geometry = new ViewGeometry(view,viewBorder,Array.Empty<IDisplayDimension>());
        // 限同一次只读核对、同一来源和配置。底面实体相同且孔壁唯一时，复用已沿整圆柱壁读到的孔口。
        var verified=inspected.SelectMany(g=>g.Profiles.Values).Where(p=>p!=null && !p.Reverse.HasValue &&
            p.End is DrawingAnnotationRules.HoleEnd.Flat or DrawingAnnotationRules.HoleEnd.DrillPoint)
            .ToLookup(p=>p.Exit);
        foreach (var bottom in SolidFaces(view))
        {
            var previous=verified[bottom].FirstOrDefault();
            if (previous!=null && verified[bottom].All(p=>ReferenceEquals(previous.Wall,p.Wall)) &&
                previous.Face.GetLoopCount()>1 && bottom.GetEdgeCount()==1)
            {
                yield return previous;
                continue;
            }
            var edgeCount = bottom.GetEdgeCount();
            if (edgeCount<1 || edgeCount>3 && outsideCylinders==null && openings==null || bottom.GetSurface() is not ISurface end) continue;
            // 同一配置已有整件表面检查，顺便提取外圆柱，避免为轴线再次逐边访问模型。
            if ((outsideCylinders!=null || openings!=null) && end.IsCylinder())
            {
                if (end.CylinderParams is double[] axis && axis.Length>=7)
                {
                    if (bottom.FaceInSurfaceSense()) openings?.Add((bottom,axis));
                    else outsideCylinders?.Add(axis);
                }
                continue;
            }
            if (edgeCount>3 || !(edgeCount==1 && end.IsPlane() || end.IsCone())) continue;
            var rim = CircleEdges(bottom).FirstOrDefault();
            if (rim.Edge == null) continue;
            var wall = AdjacentFaces(rim.Edge).FirstOrDefault(face => !ReferenceEquals(face,bottom) &&
                IsInternalCylinder(face,rim.Circle,rim.Circle[6]*2));
            if (wall == null) continue;
            foreach (var far in CircleEdges(wall).Where(r => !ReferenceEquals(r.Edge,rim.Edge)))
            {
                var profile = Profile(geometry,new Anchor(far.Edge,0,0,far.Circle[6]*2,far.Circle));
                if (profile != null && !profile.Reverse.HasValue && profile.Face.GetLoopCount() > 1 &&
                    profile.End is DrawingAnnotationRules.HoleEnd.Flat or DrawingAnnotationRules.HoleEnd.DrillPoint)
                    yield return profile;
            }
        }
    }

    // CL04 整页再查一次同面同径异深。即使三个标准投影均看不见孔口，也不能静默漏检。
    private void CheckBlindGroups(IView[] views, string sheet, List<string> findings, List<ViewGeometry> inspected)
    {
        foreach (var scope in views.Where(v => v.ReferencedDocument is IPartDoc && !v.IsFlatPatternView())
            .GroupBy(v => (Model: ((IModelDoc2)v.ReferencedDocument).GetPathName(), Config: v.ReferencedConfiguration)))
        {
            var first = scope.First();
            var axial = inspected.Where(g=>scope.Contains(g.View)).ToArray();
            if (axial.Length>0) PreferWallThickness(axial,findings,inspect:true);
            var cylinders = axial.Length>=2 && axial.All(g=>g.Circles.Count==0) ? new List<double[]>() : null;
            // HS12 与 CL04 共用本次模型及配置的面扫描；不在图页或重建之间缓存 COM 引用。
            var openings=axial.Any(g=>g.Circles.Count>0 || g.Lines.Count>0)
                ? new List<(IFace2 Wall,double[] Axis)>() : null;
            var profiles = BlindMouths(first,axial,cylinders,openings);
            var groups = profiles.GroupBy(p => (p.Face, Diameter:Millimetres(p.Rim.Diameter)))
                .Where(g => g.Select(p => p.Termination).Distinct().Count() > 1).ToArray();
            if (openings!=null) CheckEndOpenings(axial,openings,sheet,findings);
            if (axial.Length>=2)
            {
                try { CheckCylinderProfiles(axial,cylinders,findings); }
                catch (COMException error)
                {
                    RecordNativeAnnotation("轴线自检",first,error);
                    findings.Add(sheet+" · 圆柱中心线的贯穿范围需复核。");
                }
            }
            if (groups.Length == 0) continue;
            var texts = scope.SelectMany(v => (AuditDimensions(v) ?? audit.Dimensions(v)).Where(d => audit.Annotation(d) is IAnnotation a &&
                (AuditDimensions(v) != null || a.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden) &&
                !audit.Dangling(a)).Select(CheckedText)
                .Concat(audit.Notes(v)
                    .Where(n => n.GetAnnotation() is IAnnotation a && !audit.Dangling(a) &&
                        a.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden).Select(n => n.GetText() ?? ""))).ToArray();
            foreach (var group in groups)
            foreach (var depth in group.GroupBy(p => p.Termination))
            {
                var sample = depth.First();
                if (texts.Any(text => DrawingAnnotationRules.MentionsDiameter(text,sample.Rim.Diameter) &&
                    DrawingAnnotationRules.MatchesEnd(text,sample.End,sample.Depth))) continue;
                findings.Add(sheet + " · CL04 未核实 " + depth.Count() + " 个 ⌀" + group.Key.Diameter + " " + depth.Key +
                    " 的独立标注，请在正对孔口的视图或剖视中核对。");
            }
        }
    }

    // 自动补投影只需覆盖其它正投影视图尚未表达的孔口。复查时反查相同圆柱壁的另一端，
    // 避免把同心底孔或背面透出的通孔加入这张图的节圆。新视图中也可能有独立加工的同心沉孔。
    private Anchor[] OpeningStations(ViewGeometry evidence,Anchor center,double[][] attached)
    {
        var view=evidence.View;
        var primary=audit.Views.Where(v=>!Auxiliary(v) && v.GetSection()==null && v.GetDetail()==null &&
            v.GetReferencedModelName()==view.GetReferencedModelName() && v.ReferencedConfiguration==view.ReferencedConfiguration)
            .Select(v=>v.ModelToViewTransform?.ArrayData as double[]).ToArray();
        var result=new List<Anchor>();
        foreach (var rim in evidence.Circles)
        {
            if (SameCenter(rim,center)) continue;
            var (face,wall)=evidence.OpeningFor(rim);
            if (wall==null || face==null || face.GetLoopCount()<2 || ShoulderFace(face,rim.Axis)) continue;
            if (!attached.Any(axis=>DrawingAnnotationRules.SameOpening(axis,rim.Axis)) &&
                CircleEdges(wall).Any(other=>!DrawingAnnotationRules.SameOpening(other.Circle,rim.Axis) &&
                    SameAxis(other.Circle,rim.Axis) && AdjacentFaces(other.Edge).Any(end=>!ReferenceEquals(end,wall) &&
                    end.Normal is double[] normal && end.GetLoopCount()>1 &&
                    primary.Any(matrix=>DrawingAnnotationRules.FacesOpening(normal,matrix))))) continue;
            result.Add(rim);
        }
        return result.ToArray();
    }

    private bool AuxiliaryHoleLocated(ViewGeometry shape,Anchor[] holes,IDisplayDimension[] dimensions)
    {
        var linear=dimensions.Where(LinearOrOrdinate).ToArray();
        if (linear.Any(d=>holes.Any(h=>HasHoleReference(d,h,shape)))) return true;
        var spans=ReadLinearSpans(shape.View,linear);
        var origins=new Dictionary<bool,List<double>>();
        var body=shape.Bounds.Inset(shape.Border);
        foreach(var span in spans)
        {
            if(audit.Overridden(span.Dimension) || span.Annotation.GetAttachedEntityCount3()!=2) continue;
            var h=span.Horizontal;
            if (!origins.TryGetValue(h,out var stations))
            {
                var common=CommonStation(shape.View,h);
                origins[h]=stations=new List<double>();
                if(common.HasValue) stations.Add(common.Value);
                else
                {
                    var origin=LocationOrigin(shape,h,CornerDatum(shape));
                    if(origin.HasValue) stations.Add(Coordinate(origin.Value,h));
                    foreach(var circle in shape.Circles.Where(c=>ExteriorCylinderRim(c) && CircleFillsBody(shape,c)))
                        stations.Add(Coordinate(circle,h));
                    if (shape.Circles.Count>1 && FindMainCircle(shape) is Anchor axis) stations.Add(Coordinate(axis,h));
                }
            }
            foreach(var hole in holes)
            {
                if (!stations.Any(d=>DrawingAnnotationRules.LocatedFromDatum(span.Start,span.End,
                        Coordinate(hole,h),d,2,EntityTolerance))) continue;
                if(dimensions.Any(d=>(audit.Kind(d)==swDimensionType_e.swDiameterDimension || audit.Callout(d)) &&
                    HasHoleReference(d,hole,shape)) && !WitnessOutsideBody(span,body)) return true;
            }
        }
        return false;
    }

    private readonly List<(IModelDoc2 Model,string Config,double[][] Exits)> throughGroups = new();
    private readonly List<(IView View,IModelDoc2 Model,string Config,Counterbore Hole)> verifiedRecessMouths=new();

    private void RecordRecessMouths(ViewGeometry view)
    {
        if(view.View.ReferencedDocument is not IModelDoc2 model) return;
        var specs=RecessDimensions(view).ToArray();
        if(specs.Length==0) return;
        var holes=VerifiedCounterbores(view);
        if(holes.Length==0) return;
        var config=view.View.ReferencedConfiguration;
        foreach(var spec in specs)
        {
            var edges=spec.Refs.OfType<IEdge>().Select(edge=>edge.GetCurve()).OfType<ICurve>()
                .Where(curve=>curve.IsCircle()).Select(curve=>curve.CircleParams as double[]).ToArray();
            var seeds=holes.Where(hole=>edges.Any(axis=>DrawingAnnotationRules.SameOpening(axis,hole.Mouth.Axis))).ToArray();
            if(seeds.Length!=1 || seeds[0].PilotEnd.Length==0) continue;
            var seed=seeds[0];
            var group=holes.Where(hole=>SameSectionSpec(seed,hole,view.Scale)).ToArray();
            bool Matches(int count) => new[]{false,true}.Any(uniform=>DrawingAnnotationRules.SameRecessCallout(
                spec.Text,RecessText(seed,count,false,uniform)));
            if(group.Length>1 && Matches(group.Length))
                foreach(var hole in group) verifiedRecessMouths.Add((view.View,model,config,hole));
            else if(Matches(1)) verifiedRecessMouths.Add((view.View,model,config,seed));
        }
    }

    private void CheckReverseRecessGroup(ViewGeometry view,HoleProfile[] group,string[] linked,
        string label,List<string> findings)
    {
        var holes=group.Select(p=>p.Reverse).ToArray();
        if(holes.Any(h=>!h.HasValue))
        {
            findings.Add(label+" · CL03 核对反面沉孔加工方向、数量与深度。");
            return;
        }
        var seed=holes[0].Value;
        // 本视图选中的是底孔，反面说明必须与实际整组加工尺寸相符。
        if(linked.Any(text=>new[]{false,true}.Any(uniform=>DrawingAnnotationRules.SameRecessCallout(
            text,RecessText(seed,group.Length,true,uniform))))) return;
        if(view.View.ReferencedDocument is not IModelDoc2 model)
        {
            findings.Add(label+" · CL03 核对反面沉孔加工方向、数量与深度。");
            return;
        }
        var cfg=view.View.ReferencedConfiguration;
        // 待本页其它视图读完再核对，避免因视图读取顺序重复要求同一沉孔规格。
        audit.PendingSections.Add(list=>
        {
            bool Verified(Counterbore hole) => verifiedRecessMouths.Any(e=>
                !ReferenceEquals(e.View,view.View) && ReferenceEquals(e.Model,model) && e.Config==cfg &&
                SameCounterbore(e.Hole,hole) && SameOpeningDirection(e.Hole,hole) &&
                DrawingAnnotationRules.SameRecessWalls(e.Hole.Mouth.Axis,e.Hole.Floor,hole.Mouth.Axis,hole.Floor));
            if(holes.All(hole=>Verified(hole.Value)))
                PluginDiagnosticLog.Record("工程图反面沉孔关联",label+" · 已核实 "+holes.Length+" 个孔的另一侧原生标注");
            else list.Add(label+" · CL03 核对反面沉孔加工方向、数量与深度。");
        });
    }

    private void CheckPatterns(ViewGeometry view, string label, List<string> findings)
    {
        var holes = InteriorCircles(view,FindMainCircle(view));
        ViewGeometry projected = null;
        var dimensions = view.OriginalDimensions.Where(d => audit.Annotation(d) is IAnnotation a && !audit.Dangling(a)).ToArray();
        var notes = audit.Notes(view.View)
            .Where(n => n.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                a.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden)
            .Select(n => (Text: DrawingAnnotationRules.NoteText(n.GetText()), Attached: ((IAnnotation)n.GetAnnotation()).GetAttachedEntities3()
                as object[] ?? Array.Empty<object>())).ToArray();
        var table=VerifiedTableFor(view,holes,findings);
        var confirmedRows=new List<(Anchor[] Row,bool Horizontal)>();
        CheckHoleRows(view,holes,dimensions,label,findings,table);
        if (!view.View.IsFlatPatternView())
        {
            SlotMeasures(view,label,findings,inspect:true);
            CheckFeatureGroups(view,label,findings,notes);
        }
        var auxiliary = Auxiliary(view.View);
        var indexed = audit.AllIndexed.Contains(view.View);
        var patterns = notes.Where(n => n.Text.Contains("PCD") && n.Text.Contains("每圈")).ToArray();
        if (auxiliary && patterns.Length > 0 && (!audit.VerifiedPatterns.ContainsKey(view.View) || patterns.Any(p=>p.Text.StartsWith("PCD",StringComparison.Ordinal))))
        {
            // 复核实际模型的圆心、各圈孔数、首孔、分度、节圆和注解所附实体。
            var evidence = holes.Length > 0 ? view : projected = ProjectedEvidence(view);
            var axis = FindMainCircle(evidence);
            if (axis.HasValue)
            {
                var byNote=patterns.Select(n=>n.Attached.OfType<IEdge>().Select(e=>e.GetCurve()).OfType<ICurve>()
                    .Where(c=>c.IsCircle()).Select(c=>c.CircleParams as double[]).Where(a=>a?.Length>=7).ToArray()).ToArray();
                var stations=OpeningStations(evidence,axis.Value,byNote.SelectMany(a=>a).ToArray());
                var rings = RingGroups(evidence,stations,axis.Value).ToArray();
                var unmatched = rings.ToList();
                var covered = new HashSet<object>();
                for (var pi=0;pi<patterns.Length;pi++)
                {
                    var pattern=patterns[pi];
                    var axes=byNote[pi];
                    bool Matches((string Text,Anchor Anchor,Anchor[] Group) group)
                    {
                        if (pattern.Text==group.Text) return !group.Text.Contains("、");
                        if (!pattern.Text.StartsWith("PCD",StringComparison.Ordinal) ||
                            pattern.Text!=group.Text.Substring(group.Text.IndexOf("PCD",StringComparison.Ordinal))) return false;
                        return BoltRows(evidence,axis.Value,group.Group).All(row=>BoltPattern(evidence,row,out var diameter,out _) &&
                            dimensions.Any(d=>PcdDimension(d) && !d.GetOverride() && EquivalentValue(ReadValue(d),diameter) &&
                            audit.Prefix(d).Contains("<MOD-DIAM>") && audit.Annotation(d).GetAttachedEntities3() is object[] pair &&
                            pair.Length==2 && pair.All(e=>row.Any(r=>ReferenceEquals(e,r.Entity) ||
                                e is IEdge edge && edge.GetCurve() is ICurve c && c.IsCircle() &&
                                DrawingAnnotationRules.SameOpening(c.CircleParams as double[],r.Axis)))));
                    }
                    var index = unmatched.FindIndex(group => Matches(group) &&
                        group.Group.Any(r => pattern.Attached.Contains(r.Entity) ||
                            axes.Any(a => DrawingAnnotationRules.SameOpening(a,r.Axis))));
                    if (index < 0) continue;
                    view.Indexed.AddRange(unmatched[index].Group);
                    foreach (var rim in unmatched[index].Group) covered.Add(rim.Entity);
                    unmatched.RemoveAt(index);
                }
                indexed = rings.Length-unmatched.Count == patterns.Length && stations.All(s=>covered.Contains(s.Entity));
                PluginDiagnosticLog.Record("工程图节圆复查",label+" · 实际孔口 "+stations.Length+" · 已覆盖 "+covered.Count+
                    " · 孔组 "+string.Join(" / ",rings.Select(g=>g.Text.Replace("\n"," ")))+" · 注解 "+patterns.Length);
                if (rings.Length-unmatched.Count != patterns.Length || unmatched.Any(g=>!g.Group.Any(h=>
                    dimensions.Any(d=>(IsOrdinate(d) || FitsDimensionType(d,swDimensionType_e.swHorLinearDimension) ||
                        FitsDimensionType(d,swDimensionType_e.swVertLinearDimension)) && HasHoleReference(d,h,evidence)))))
                    findings.Add(label+" · CL02 请核对各圈节圆直径、首孔与实体引用。");
            }
            else findings.Add(label+" · CL02 无法核实节圆中心基准。");
        }
        if (auxiliary && !indexed && view.Circles.Count == 0 && view.Arcs.Count == 0 &&
            !dimensions.Any(d => IsOrdinate(d) || FitsDimensionType(d,swDimensionType_e.swHorLinearDimension) ||
                FitsDimensionType(d,swDimensionType_e.swVertLinearDimension)))
        {
            // 同一次保存复开、来源与配置核对通过且朝向未变，已确认的孔口无需再扫全部模型边。
            if (verifiedOpeningViews?.Contains(view.View) == true ||
                (projected ??= ProjectedEvidence(view)).Circles.Any(IsInternalCircle))
                findings.Add(label + " · CL12 模型有正对辅助视图的孔口，请核对孔位表达。");
        }
        if (Auxiliary(view.View) && view.ObliqueCircles > 0 && holes.Length == 0)
            findings.Add(label + " · CL12 请核对辅助视图方向，避免以缩短的投影代替真实孔距。");
        if (auxiliary && !indexed && holes.Length > 0)
        {
            var anchors = holes.Where(view.InternalCircle).ToArray();
            if (anchors.Length > 0 && !AuxiliaryHoleLocated(view,anchors,dimensions))
                findings.Add(label + " · CL12 辅助视图可正对孔口，请核对真形孔位及定位基准。");
        }
        foreach (var dim in dimensions.Where(d => audit.Prefix(d).IndexOfAny(new[] {'=','＝'}) >= 0))
        {
            var expression = DrawingAnnotationRules.PitchExpression.Match(CheckedText(dim));
            if (!expression.Success) continue;
            var ends = holes.Where(h => HasHoleReference(dim,h,view)).ToArray();
            if (ends.Length != 2)
            {
                if (MatchesMeasuredRow(view,holes,expression,ReadValue(dim))) continue;
                projected ??= ProjectedEvidence(view);
                if (!MatchesMeasuredRow(projected,InteriorCircles(projected,null),expression,ReadValue(dim)))
                    findings.Add(label + " · CL13 首末实体未能逐一匹配，请核对阵列定位和节距。");
                continue;
            }
            var horizontal = Math.Abs(ends[0].X-ends[1].X) > Math.Abs(ends[0].Y-ends[1].Y);
            var min = ends.Min(h => Coordinate(h,horizontal));
            var max = ends.Max(h => Coordinate(h,horizontal));
            var row = holes.Where(h => Close(Coordinate(h,!horizontal), Coordinate(ends[0],!horizontal)) &&
                Coordinate(h,horizontal) >= min && Coordinate(h,horizontal) <= max).OrderBy(h => Coordinate(h,horizontal)).ToArray();
            if (!ConfirmRow(view,row,horizontal,out var pitch) ||
                !DrawingAnnotationRules.MatchesExistingRow(expression,row.Length,pitch,ReadValue(dim)))
                findings.Add(label + " · CL13 逐孔核对未通过，请复核缺位、间隔数和实测节距。");
            else if(!audit.Overridden(dim)) confirmedRows.Add((row,horizontal));
        }
        foreach (var note in notes)
        foreach (Match expression in DrawingAnnotationRules.PitchExpression.Matches(note.Text))
        {
            if (!double.TryParse(expression.Groups["s"].Value,System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,out var mm)) continue;
            if (MatchesMeasuredRow(view,holes,expression,mm/1000)) continue;
            projected ??= ProjectedEvidence(view);
            if (!MatchesMeasuredRow(projected,InteriorCircles(projected,null),expression,mm/1000))
                findings.Add(label + " · CL13 请核对参考跨度与当前阵列的实体、间隔数和节距。");
        }
        if (holes.Length == 0)
        {
            CheckPositionCoverage(view,holes,dimensions,label,findings,table,confirmedRows);
            return;
        }
        var sizes = dimensions.Where(d => audit.Callout(d) ||
            audit.Kind(d) == swDimensionType_e.swDiameterDimension && !PcdDimension(d)).ToArray();
        var groups = HoleGroups(view,holes).ToArray();
        RecordRecessMouths(view);
        foreach (var group in groups)
        {
            var rims = group.Select(p => p.Rim).ToArray();
            var linked = notes.Where(n => rims.Any(r => n.Attached.Contains(r.Entity))).Select(n => n.Text)
                .Concat(sizes.Where(d => RefersToHole(d,rims)).Select(CheckedText))
                .Concat(DetailHoleTexts(view.View,rims,label,findings)).ToArray();
            var profile = group[0];
            if(DrawingAnnotationRules.InlineThrough(profile.Termination) && linked.Any(DrawingAnnotationRules.SeparateThrough))
                findings.Add(label+" · 请把贯穿说明合并到对应孔径和公差之后。");
            if (profile.Reverse.HasValue) CheckReverseRecessGroup(view,group,linked,label,findings);
            else if (profile.Termination.Length==0 || DrawingAnnotationRules.IsSingleWallText(profile.Scope) &&
                profile.Extent!=DrawingAnnotationRules.WallExtent.Single)
                findings.Add(label + " · HS14 侧壁范围未核实，请检查孔轴所穿壁数及开口面和终止面。");
            else
            {
                bool Matches(string text) => DrawingAnnotationRules.MatchesScopedEnd(text,profile.End,profile.Depth,profile.Extent);
                var confirmed=linked.Any(Matches);
                if (profile.End==DrawingAnnotationRules.HoleEnd.Through && profile.Extent==DrawingAnnotationRules.WallExtent.Through &&
                    !profile.Diagonal && string.IsNullOrEmpty(profile.Scope) && view.View.ReferencedDocument is IModelDoc2 source)
                {
                    var config=view.View.ReferencedConfiguration;
                    if (!auxiliary && confirmed && (group.Length==1 ||
                        linked.Any(t=>Matches(t) && Regex.IsMatch(t,@"^\s*"+group.Length+@"\s*[-×xX*]"))))
                        throughGroups.Add((source,config,group.Select(p=>p.OppositeRim??p.ExitCircle).ToArray()));
                    else if (auxiliary && linked.Length==0)
                        confirmed=throughGroups.Any(g=>ReferenceEquals(g.Model,source) && g.Config==config &&
                            DrawingAnnotationRules.SameThroughOpenings(g.Exits,rims.Select(r=>r.Axis).ToArray()));
                }
                if (!confirmed) findings.Add(label + " · CL04 请核对 ⌀" + Millimetres(profile.Rim.Diameter) + " " +
                    profile.Termination + " 的孔口引用与通盲标注。");
            }
            if (profile.Diagonal ? !linked.Any(DrawingAnnotationRules.StatesDiagonalPair) :
                linked.Any(t => t.Contains("对角")))
                findings.Add(label + " · HS20 对角孔说明与实际孔对未能互证，请核对两孔的规格、孔深和面别。");
            CheckIndex(view,rims,linked,dimensions,label,findings);
        }
        foreach (var rims in CounterborePatterns(view))
        {
            var linked = notes.Where(n => rims.Any(r => n.Attached.Contains(r.Entity))).Select(n => n.Text)
                .Concat(sizes.Where(d => RefersToHole(d,rims)).Select(DisplayText)).ToArray();
            CheckIndex(view,rims,linked,dimensions,label,findings);
        }
        CheckPositionCoverage(view,holes,dimensions,label,findings,table,confirmedRows);
    }

    // 反面辅助视图只复用同一组真实圆柱壁的节圆，不按直径或同轴位置推断。
    private readonly List<(IModelDoc2 Model,string Configuration,double[][] Exits)> measuredRings=new();
    private void CheckIndex(ViewGeometry view, Anchor[] rims, string[] linked, IDisplayDimension[] dimensions,
        string label, List<string> findings)
    {
        if (linked.Any(text=>text.Contains("组圆周均布")))
        {
            findings.Add(label+" · HS17 禁止分组标注孔均布，请核对全部孔的实际位置。");
            return;
        }
        if (!BoltPattern(view,rims,out var diameter,out var start))
        {
            if (linked.Any(text=>text.Contains("圆周均布") || text.Contains("分度") && text.Contains("均布")))
                findings.Add(label+" · HS17 孔位未形成完整等分圆周，不能分组标均布，请按实际孔心定位。");
            return;
        }
        var hasPitch=dimensions.Any(d=>!d.GetOverride() && (d.GetText(TextSuffix)??"").Trim()==DrawingAnnotationRules.PitchCircleSuffix &&
            DrawingAnnotationRules.DiameterPrefix(audit.Prefix(d)) && EquivalentValue(ReadValue(d),diameter) &&
            audit.Annotation(d)?.GetAttachedEntityCount3()==2 && RefersToHole(d,rims));
        var phase=linked.Any(t=>DrawingAnnotationRules.ConfirmedPhase(t,rims.Length,start,diameter));
        var noted=linked.Any(t=>t.Contains("PCD") && DrawingAnnotationRules.MatchesIndex(t,rims.Length,start,diameter));
        if (DrawingAnnotationRules.RingLocation(true,hasPitch || noted,phase,FindMainCircle(view).HasValue))
        {
            view.Indexed.AddRange(rims);
            var ends=rims.Select(r=>Profile(view,r)).ToArray();
            if (ends.All(p=>p?.End==DrawingAnnotationRules.HoleEnd.Through && !p.Reverse.HasValue) &&
                view.View.ReferencedDocument is IModelDoc2 model)
                measuredRings.Add((model,view.View.ReferencedConfiguration,ends.Select(p=>p.ExitCircle).ToArray()));
            return;
        }
        if (measuredRings.Count>0 && !linked.Any(t=>t.Contains("均布") || t.Contains("分度")) &&
            view.View.ReferencedDocument is IModelDoc2 referenced)
        {
            var openings=rims.Select(r=>r.Axis).ToArray();
            if (measuredRings.Any(g=>ReferenceEquals(g.Model,referenced) && g.Configuration==view.View.ReferencedConfiguration &&
                DrawingAnnotationRules.SameRingExits(g.Exits,openings)))
            {
                view.Indexed.AddRange(rims);
                return;
            }
        }
        if (!linked.Any(text => text.Contains("均布")) ||
            linked.Any(text => text.Contains("均布") && !DrawingAnnotationRules.MatchesIndex(text,rims.Length,start,diameter)))
            findings.Add(label + " · CL01 请复核 " + rims.Length + " 孔均布、分度及首孔定位。");
        if (!dimensions.Any(d => PcdDimension(d) && EquivalentValue(ReadValue(d),diameter)) &&
            !linked.Any(text => Regex.IsMatch(text, @"PCD|节圆", RegexOptions.IgnoreCase) &&
                DrawingAnnotationRules.MatchesIndex(text,rims.Length,start,diameter)))
            findings.Add(label + " · CL02 请核对 ⌀" + Millimetres(diameter) + " PCD 及其独立公差，勿与孔径、外径混用。");
    }
}
