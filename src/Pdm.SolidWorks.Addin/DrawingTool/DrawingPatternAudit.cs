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
            var cylinders = axial.Length>=2 ? new List<double[]>() : null;
            // HS12 与 CL04 共用本次模型及配置的面扫描；不在图页或重建之间缓存 COM 引用。
            var openings=axial.Any(g=>g.Circles.Count>0 || g.Lines.Count>0)
                ? new List<(IFace2 Wall,double[] Axis)>() : null;
            var profiles = BlindMouths(first,axial,cylinders,openings);
            var groups = profiles.GroupBy(p => (p.Face, Diameter:Millimetres(p.Rim.Diameter)))
                .Where(g => g.Select(p => p.Termination).Distinct().Count() > 1).ToArray();
            if (openings!=null) CheckEndOpenings(axial,openings,sheet,findings);
            if (axial.Length>0)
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

    private readonly List<(IModelDoc2 Model,string Config,HoleProfile[] Paths)> throughGroups = new();
    private readonly List<(IView View,IModelDoc2 Model,string Config,Counterbore Hole)> verifiedRecessMouths=new();

    private void RecordRecessMouths(ViewGeometry view)
    {
        if(verifiedRecessMouths.Any(e=>ReferenceEquals(e.View,view.View)) ||
            view.View.ReferencedDocument is not IModelDoc2 model) return;
        var native=audit.Dimensions(view.View).Where(d=>audit.Callout(d) && Qualified(view.View,d))
            .Select(d=>(Text:CheckedText(d),Refs:audit.Attached(audit.Annotation(d)),Native:true))
            .Where(d=>DrawingAnnotationRules.RecessSymbol(d.Text));
        var specs=RecessDimensions(view).Select(d=>(d.Text,d.Refs,Native:false)).Concat(native).ToArray();
        if(specs.Length==0) return;
        var holes=VerifiedCounterbores(view);
        if(holes.Length==0) return;
        var config=view.View.ReferencedConfiguration;
        foreach(var spec in specs)
        {
            var edges=spec.Refs.OfType<IEdge>().Select(edge=>edge.GetCurve()).OfType<ICurve>()
                .Where(curve=>curve.IsCircle()).Select(curve=>curve.CircleParams as double[]).ToArray();
            var seeds=holes.Where(hole=>spec.Refs.Contains(hole.Mouth.Entity) || spec.Refs.Contains(hole.Bore.Entity) ||
                edges.Any(axis=>DrawingAnnotationRules.SameOpening(axis,hole.Mouth.Axis) ||
                    DrawingAnnotationRules.SameOpening(axis,hole.Bore.Axis))).Take(2).ToArray();
            if(seeds.Length!=1 || seeds[0].PilotEnd.Length==0) continue;
            var seed=seeds[0];
            var group=holes.Where(hole=>SameSectionSpec(seed,hole,view)).ToArray();
            bool Matches(int count) => spec.Native
                ? new DrawingAnnotationRules.NativeHole(count,seed.Bore.Diameter,seed.PilotEnd,
                    mouth:seed.Mouth.Diameter,recessDepth:seed.Depth).Conflict(spec.Text).Length==0
                : new[]{false,true}.Any(uniform=>DrawingAnnotationRules.SameRecessCallout(
                    spec.Text,RecessText(seed,count,false,uniform)));
            var represented=group.Length>1 && Matches(group.Length) ? group :
                Matches(1) ? new[]{seed} : Array.Empty<Counterbore>();
            foreach(var hole in represented)
            {
                verifiedRecessMouths.Add((view.View,model,config,hole));
                if(SharedPilotWall(hole)==null) RecordVerifiedBore(view,hole,model.GetPathName(),config);
            }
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
            else list.Add(label+" · CL03 核对反面沉孔加工方向、数量与深度，预期 "+
                RecessText(seed,holes.Length,true,false)+"，关联内容 "+
                (linked.Length==0?"未找到":string.Join("、",linked.Distinct()))+"。");
        });
    }

    private void CheckPatterns(ViewGeometry view, string label, List<string> findings)
    {
        var holes = InteriorCircles(view,FindMainCircle(view));
        ViewGeometry projected = null;
        var dimensions = view.OriginalDimensions.Where(d => audit.Annotation(d) is IAnnotation a &&
            a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !audit.Dangling(a)).ToArray();
        var table=VerifiedTableFor(view,holes,findings);
        AuditFaceTable(view,holes,label,findings);
        ReviewCombinedControls(view,holes.ToArray(),dimensions,label,findings);
        var notes = audit.Notes(view.View)
            .Where(n => n.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                a.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden)
            .Select(n => (Text: DrawingAnnotationRules.NoteText(n.GetText()), Attached: ((IAnnotation)n.GetAnnotation()).GetAttachedEntities3()
                as object[] ?? Array.Empty<object>())).ToArray();
        var combined=new HashSet<object>();
        if(view.Circles.Count>1)
        foreach(var (members,definition,end) in RelatedTapSets(view))
        {
            view.TapCenterRows.Add(members);
            var size=definition.FastenerSize;
            var native=dimensions.Where(d=>audit.Callout(d) && Qualified(view.View,d) && RefersToHole(d,members) &&
                DrawingAnnotationRules.CoversThreadGroup(CheckedText(d),size,members.Length) &&
                DrawingAnnotationRules.VerifiedThreadLabel(CheckedText(d),size,definition.ThreadDepth,end,definition.ThreadClass)).ToArray();
            if(native.Length==0) continue;
            foreach(var d in native) CheckGroupLeaders(view,members,d,label,findings);
            if(native.Length>1) findings.Add(label+" · H72 "+size+" 同面同规格孔组出现重复标注，请核对。");
            foreach(var member in members) audit.RecordBore(view.View,view.OpeningFor(member).Wall,true);
            combined.UnionWith(members.Select(h=>h.Entity));
            audit.Coverage.Set(label+" · DC03 "+size+" "+members.Length+" 孔合并规格及有效深度 "+
                Millimetres(members[0].X)+" / "+Millimetres(members[0].Y),true);
        }
        // H60 按入口面与向导分组，孔心位置或另一端同径螺纹均不能代替本面的规格。
        foreach(var group in view.Circles.Select(c=>(Rim:c,Opening:view.OpeningFor(c)))
            .Where(p=>p.Opening.Face!=null && p.Opening.Wall!=null)
            .GroupBy(p=>(p.Opening.Face,Owner:view.Owner(p.Opening.Wall))))
        {
            var owner=group.Key.Owner;
            if(owner==null || view.WizardKind(owner)?.StartsWith("swTap",StringComparison.Ordinal)!=true ||
                HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 spec ||
                (swWzdHoleTypes_e)spec.Type is not (swWzdHoleTypes_e.swTapBlindCosmeticThread or
                    swWzdHoleTypes_e.swTapThruThreadThru or swWzdHoleTypes_e.swTapThruCosmeticThread)) continue;
            var mouths=group.Select(p=>p.Rim).ToArray();
            if(mouths.Length>1 && CompatibleOpeningControls(view,mouths))
                CollectMarkGroup(view,mouths,group.Key.Face,spec.FastenerSize);
            if(mouths.All(h=>combined.Contains(h.Entity))) continue;
            if(mouths.Length>1)
                foreach(var d in dimensions.Where(d=>audit.Callout(d) && RefersToHole(d,mouths)))
                    CheckGroupLeaders(view,mouths,d,label,findings);
            var limits=group.GroupBy(p=>p.Rim.Entity).ToDictionary(p=>p.Key,p=>TapWall(view,p.First().Rim,spec));
            var depth=spec.ThreadDepth;
            var size=spec.FastenerSize;
            bool Complete(string text,Anchor h)=>DrawingAnnotationRules.VerifiedThreadLabel(text,size,depth,limits[h.Entity],spec.ThreadClass);
            bool SingleCosmetic(Anchor h)
            {
                if(mouths.Length!=1 || DrawingAnnotationRules.HasSpecialHoleScope(owner.Name)) return false;
                var opening=view.OpeningFor(h);
                var extent=limits[h.Entity];
                foreach(var d in dimensions)
                {
                    if(audit.Kind(d)!=swDimensionType_e.swDiameterDimension || audit.Callout(d) ||
                        audit.Overridden(d) || !d.ShowDimensionValue ||
                        audit.Annotation(d) is not IAnnotation a || !audit.OnPaper(a) || !audit.ViewOnPaper(view.View) ||
                        !DrawingAnnotationRules.ThreadGradeMatches(CheckedText(d),spec.ThreadClass) ||
                        !DrawingAnnotationRules.CanUseThreadSection(CheckedText(d),spec.FastenerSize,spec.ThreadDepth,extent) ||
                        audit.DisplayOwner(view.View,d) is not IFeature thread || thread.GetTypeName2()!="CosmeticThread" ||
                        thread.GetOwnerFeature() is not IFeature wizard || wizard.Name!=owner.Name ||
                        wizard.GetID()!=owner.GetID()) continue;
                    if(VerifiedThreadSection(view.View,opening.Wall,h.Axis,CheckedText(d),spec.FastenerSize,
                        spec.ThreadDepth,extent)) return true;
                }
                return false;
            }
            bool Single(string text,Anchor h)=>DrawingAnnotationRules.HoleCountMatches(text,1) && Complete(text,h);
            bool Covered(Anchor h)=>view.InCheckedTable(h) || SingleCosmetic(h) || dimensions.Any(d=>RefersToHole(d,new[]{h}) && Single(CheckedText(d),h)) ||
                notes.Any(n=>n.Attached.Contains(h.Entity) && Single(n.Text,h));
            var specification=mouths.All(Covered) || dimensions.Any(d=>RefersToHole(d,mouths) &&
                DrawingAnnotationRules.CoversThreadGroup(CheckedText(d),spec.FastenerSize,mouths.Length) &&
                mouths.All(h=>Complete(CheckedText(d),h))) || notes.Any(n=>mouths.Any(h=>n.Attached.Contains(h.Entity)) &&
                DrawingAnnotationRules.CoversThreadGroup(n.Text,spec.FastenerSize,mouths.Length) &&
                mouths.All(h=>Complete(n.Text,h)));
            var threadKey=label+" · DC03 "+owner.Name+" "+mouths.Length+" 孔 "+spec.FastenerSize;
            var cosmetic=mouths.Length==1 && SingleCosmetic(mouths[0]);
            var sizeLinked=cosmetic || mouths.All(view.InCheckedTable) || dimensions.Any(d=>RefersToHole(d,mouths) && Qualified(view.View,d) &&
                DrawingAnnotationRules.HasThreadSize(CheckedText(d),spec.FastenerSize));
            var referenceOnly=specification && !sizeLinked;
            var exactGroup=dimensions.Any(d=>Qualified(view.View,d) && RefersToHole(d,mouths) &&
                DrawingAnnotationRules.CoversThreadGroup(CheckedText(d),spec.FastenerSize,mouths.Length) &&
                mouths.All(h=>Complete(CheckedText(d),h)));
            foreach(var member in group)
            {
                var h=member.Rim;
                if(view.InCheckedTable(h) || cosmetic || exactGroup || dimensions.Any(d=>Qualified(view.View,d) &&
                    RefersToHole(d,new[]{h}) && Single(CheckedText(d),h)))
                    audit.RecordBore(view.View,member.Opening.Wall,true);
                else if(sizeLinked || referenceOnly) audit.RecordBore(view.View,member.Opening.Wall,false);
            }
            bool noSpec=!sizeLinked && !specification && !view.HasUnverifiedCurves &&
                !view.View.IsBroken() && !view.View.IsCropped() && !Auxiliary(view.View) &&
                !string.IsNullOrWhiteSpace(spec.FastenerSize) && mouths.All(h=>h.Entity!=null) &&
                !DrawingAnnotationRules.HasSpecialHoleScope(owner.Name) &&
                !notes.Any(n=>DrawingAnnotationRules.HasThreadSize(n.Text,spec.FastenerSize)) &&
                !dimensions.Any(d=>DrawingAnnotationRules.HasThreadSize(CheckedText(d),spec.FastenerSize)) &&
                !OtherEvidence(view.View,null,group.SelectMany(p=>new object[]{p.Rim.Entity,p.Opening.Wall}).ToArray()) &&
                !audit.Views.Any(v=>v.GetSection()!=null || v.GetBreakOutSectionCount()!=0 || v.GetDetail()!=null);
            audit.Coverage.Set(threadKey+" 螺纹规格",sizeLinked?true:noSpec?false:null);
            audit.Coverage.Set(threadKey+" 数量及有效深度",specification && sizeLinked?true:null);
            if(!specification)
            {
                PluginDiagnosticLog.Record("H69 螺纹终止",label+" · "+owner.Name+" · "+(swWzdHoleTypes_e)spec.Type+
                    " · "+(swWzdHoleThreadEndCondition_e)spec.ThreadEndCondition+" · 有效/底孔 "+depth+"/"+spec.TapDrillDepth+
                    " · "+string.Join("/",limits.Values));
                findings.Add(label+" · H60 未核实本面 "+owner.Name+" 的螺纹规格、数量及有效深度，请核对入口及剖视。");
            }
        }
        // RV08 仅复用已识别的实体孔口。比较模型坐标，不比较视图移动后的纸面坐标。
        if(audit!=null && holes.All(h=>h.Axis is { Length:>=7 }))
            audit.RevisionOpenings[view.View]=holes.Select(h=>string.Join(",",
                new[]{h.Axis[0],h.Axis[1],h.Axis[2],h.Diameter}.Select(value=>
                    Math.Round(value/DrawingAnnotationRules.StationTolerance).ToString(System.Globalization.CultureInfo.InvariantCulture)))).ToArray();
        var confirmedRows=new List<(Anchor[] Row,bool Horizontal)>();
        ReviewTapPilots(view,dimensions,findings);
        CheckHoleRows(view,holes,dimensions,label,findings);
        if (!view.View.IsFlatPatternView())
        {
            SlotMeasures(view,label,findings,inspect:true);
            CheckFeatureGroups(view,label,findings,notes);
        }
        var auxiliary = Auxiliary(view.View);
        // 旧版 PCD/分度文字仅作历史提示，定位统一从原生直径和首孔角度核对。
        if(auxiliary && notes.Any(n=>n.Text.Contains("PCD") && n.Text.Contains("每圈")))
            findings.Add(label+" · D116 辅助视图采用了旧版分度说明，请核对实际孔位、关联节圆及首孔方向。");
        if (auxiliary && view.Circles.Count == 0 && view.Arcs.Count == 0 &&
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
        foreach (var dim in dimensions.Where(d => audit.Prefix(d).IndexOfAny(new[] {'=','＝'}) >= 0))
        {
            var expression = DrawingAnnotationRules.PitchExpression.Match(CheckedText(dim));
            if(!expression.Success || !Qualified(view.View,dim) || ReferenceOnly(dim,audit))
            {
                findings.Add(label+" · LA19 阵列文字、数值或关联不完整，不能抵扣定位。");
                continue;
            }
            var refs=audit.Attached(audit.Annotation(dim));
            var ends=holes.Where(p=>refs.Contains(p.Entity)).ToArray();
            var span=audit.Value(dim);
            bool MatchRow(int count,double pitch)=>audit.Historical
                ? DrawingAnnotationRules.MatchesExistingRow(expression,count,pitch,span)
                : DrawingAnnotationRules.MatchesPitch(expression,count,pitch,span);
            bool ValidAxis(bool h)=>audit.Kind(dim)==swDimensionType_e.swLinearDimension ||
                audit.Kind(dim)==(h?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension);
            bool verified=false;
            if(refs.Length==2 && ends.Length==2)
            {
                var dx=ends[0].X-ends[1].X;
                var dy=ends[0].Y-ends[1].Y;
                var h=Math.Abs(dx)>Math.Abs(dy);
                var tol=DrawingAnnotationRules.StationTolerance*view.Scale;
                var lo=ends.Min(p=>Coordinate(p,h));
                var hi=ends.Max(p=>Coordinate(p,h));
                var row=holes.Where(p=>Math.Abs(Coordinate(p,!h)-Coordinate(ends[0],!h))<=tol &&
                    Coordinate(p,h)>=lo-tol && Coordinate(p,h)<=hi+tol).OrderBy(p=>Coordinate(p,h)).ToArray();
                if(ValidAxis(h) && row.Length>=2 && refs.Contains(row[0].Entity) && refs.Contains(row[row.Length-1].Entity) &&
                    ConfirmRow(view,row,h,out var step) && MatchRow(row.Length,step))
                {
                    confirmedRows.Add((row,h));
                    verified=true;
                }
                else if(Math.Abs(dx)>tol && Math.Abs(dy)>tol && audit.Kind(dim)==swDimensionType_e.swLinearDimension)
                {
                    var inclined=holes.OrderBy(p=>p.X).ToArray();
                    if(refs.Contains(inclined.First().Entity) && refs.Contains(inclined.Last().Entity) &&
                        SlopingRow(view,inclined,out var distance) && MatchRow(inclined.Length,distance) &&
                        RowAngleShown(view,dimensions,inclined.First(),inclined.Last(),Math.Atan2(Math.Abs(dy),Math.Abs(dx))))
                    {
                        confirmedRows.Add((inclined,true));
                        verified=true;
                    }
                }
            }
            else if(refs.Length==2)
            {
                foreach(var item in SlotRows(view))
                {
                    var h=Math.Abs(item.Uy)>Math.Abs(item.Ux);
                    if(!ValidAxis(h) || !DrawingAnnotationRules.TrueShape(h?item.Uy:item.Ux) ||
                        !refs.Contains(item.Row.First().Entity) || !refs.Contains(item.Row.Last().Entity) ||
                        !MatchRow(item.Row.Length,item.Pitch)) continue;
                    confirmedRows.Add((item.Row.OrderBy(p=>Coordinate(p,h)).ToArray(),h));
                    verified=true;
                    break;
                }
            }
            audit.Coverage.Set(label+" · LA19 "+audit.SelectionName(dim)+" 首末实体、间隔数与节距",verified?true:null);
            if(!verified) findings.Add(label+" · LA19 未能按首末实体逐站核实阵列方向、间隔数和真实跨度，请核对逐项定位。");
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
        RecordRecessMouths(view);
        if (holes.Length == 0)
        {
            CheckPositionCoverage(view,holes,dimensions,label,findings,table,confirmedRows);
            return;
        }
        var sizes = dimensions.Where(d => audit.Callout(d) ||
            audit.Kind(d) == swDimensionType_e.swDiameterDimension && !PcdDimension(d)).ToArray();
        var groups = HoleGroups(view,holes).ToArray();
        CollectPlainRows(view,groups);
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
                bool Valid(string text,int count) => DrawingAnnotationRules.PlainHoleEvidence(text,count,
                    profile.Rim.Diameter,profile.End,profile.Depth,profile.Extent);
                var confirmed=matchedByTable(group) || linked.Any(t=>Valid(t,group.Length));
                // 分孔标注必须对每一处孔口分别给出完整规格，不能用第一处的单孔标注覆盖整组。
                if(!confirmed && group.Length>1 && linked.Any(t=>Valid(t,1)))
                    confirmed=rims.All(r=>notes.Any(n=>n.Attached.Contains(r.Entity) && Valid(n.Text,1)) ||
                        sizes.Any(d=>Valid(CheckedText(d),1) && RefersToHole(d,new[]{r})));
                var verified=sizes.Where(d=>RefersToHole(d,rims) && Qualified(view.View,d)).ToArray();
                foreach(var d in verified) CheckGroupLeaders(view,rims,d,label,findings);
                var nativeProof=matchedByTable(group) || verified.Any(d=>Valid(CheckedText(d),group.Length)) ||
                    rims.All(r=>verified.Any(d=>Valid(CheckedText(d),1) && RefersToHole(d,new[]{r})));
                if(!nativeProof && group.Length==1 && verified.Any(d=>
                    DrawingAnnotationRules.MentionsDiameter(CheckedText(d),profile.Rim.Diameter)) &&
                    profile.End is DrawingAnnotationRules.HoleEnd.Flat or DrawingAnnotationRules.HoleEnd.DrillPoint &&
                    audit.Views.Where(v=>v.GetSection()!=null || v.GetBreakOutSectionCount()!=0)
                        .Any(v=>SplitFitDepth(view,profile,ReadGeometry(v,true,partCoordinates:true),false)))
                    nativeProof=confirmed=true;
                var fit=verified.Where(d=>DrawingAnnotationRules.FitEvidence(CheckedText(d))).ToArray();
                if(!matchedByTable(group) && (DrawingAnnotationRules.FitRequired(profile.Scope) || fit.Length>0))
                {
                    bool Integrated(IDisplayDimension d,int count)=>audit.Callout(d) && Valid(CheckedText(d),count) &&
                        DrawingAnnotationRules.PreservesFit(profile.Scope,CheckedText(d));
                    bool SplitFit()
                    {
                        if(profile.End is not (DrawingAnnotationRules.HoleEnd.Flat or DrawingAnnotationRules.HoleEnd.DrillPoint))
                            return false;
                        foreach(var d in fit)
                        {
                            var text=CheckedText(d);
                            if(audit.Callout(d) || !DrawingAnnotationRules.HoleCountMatches(text,group.Length) ||
                                !DrawingAnnotationRules.PreservesFit(profile.Scope,text) ||
                                !EquivalentValue(audit.Value(d),profile.Rim.Diameter) ||
                                !DrawingAnnotationRules.MayAppendEnd(text,"",profile.Termination)) continue;
                            var member=group.FirstOrDefault(p=>RefersToHole(d,new[]{p.Rim}));
                            if(member!=null && audit.Views.Where(v=>v.GetSection()!=null || v.GetBreakOutSectionCount()!=0)
                                .Any(v=>SplitFitDepth(view,member,ReadGeometry(v,true,partCoordinates:true),false))) return true;
                        }
                        return false;
                    }
                    if(!nativeProof && SplitFit()) nativeProof=confirmed=true;
                    else if(!fit.Any(d=>Integrated(d,group.Length)) &&
                        !rims.All(h=>fit.Any(d=>Integrated(d,1) && RefersToHole(d,new[]{h}))))
                    {
                        findings.Add(label+" · H78 请核对配合孔的原生配合、偏差和终止，分开表达时须分别保留设计关联。");
                        if(fit.Length==0 || !fit.Any(d=>DrawingAnnotationRules.PreservesFit(profile.Scope,CheckedText(d))))
                            nativeProof=false;
                    }
                }
                if(group.Length>1 && confirmed && !linked.Any(t=>Valid(t,group.Length)) &&
                    !group.Any(p=>p.Independent))
                    findings.Add(label+" · H72 同面同规格孔已分开标注，请核对能否合并为 "+group.Length+" 孔。");
                var ordinary=SharedThroughCandidate(group);
                if (ordinary && view.View.ReferencedDocument is IModelDoc2 source)
                {
                    var config=view.View.ReferencedConfiguration;
                    var openings=rims.Select(r=>r.Axis).ToArray();
                    var matched=CoveredThrough(source,config,group);
                    if(PendingRings.Count>0 && rims.Length>=3)
                        PluginDiagnosticLog.Record("H30 候选",label+" · "+rims.Length+" · 同组 "+matched+" · 完整 "+confirmed+" · 节圆 "+measuredRings.Count);
                    if(matched && confirmed)
                        findings.Add(label+" · H25 同一组通孔在另一视图已有完整规格，请核对独立公差后再决定是否合并。");
                    if(!auxiliary && nativeProof) RememberThrough(source,config,group);
                    else if(linked.Length==0 && matched)
                    {
                        confirmed=true;
                        nativeProof=true;
                        if(PendingRings.Count>0 &&
                            measuredRings.Any(g=>ReferenceEquals(g.Model,source) && g.Configuration==config &&
                                DrawingAnnotationRules.SameRingExits(g.Exits,openings)))
                        {
                            var name=view.View.GetName2();
                            var path=source.GetPathName();
                            var count=PendingRings.RemoveAll(p=>p.View==name && p.Config==config &&
                                string.Equals(path,p.Source,StringComparison.OrdinalIgnoreCase) &&
                                DrawingAnnotationRules.SameRingExits(p.Rims,openings));
                            if(count>0) PluginDiagnosticLog.Record("H30 复核",name+" · 同源配置、孔壁出口、数量及节圆已逐孔核实。");
                        }
                    }
                }
                var groupId=label+" · DC03 孔组 "+(Array.IndexOf(groups,group)+1)+" · "+group.Length+
                    " 孔 Ø"+Millimetres(profile.Rim.Diameter)+" "+profile.Termination;
                var missingDepth=profile.End is DrawingAnnotationRules.HoleEnd.Flat or DrawingAnnotationRules.HoleEnd.DrillPoint &&
                    profile.Depth>0 && !confirmed && !group.All(p=>view.InCheckedTable(p.Rim)) &&
                    !OtherEvidence(view.View,null,group.SelectMany(p=>new object[]{p.Rim.Entity,p.Wall,p.Exit}).ToArray()) &&
                    verified.Length>0 && verified.All(d=>!DrawingAnnotationRules.MatchesEnd(CheckedText(d),profile.End,profile.Depth));
                foreach(var member in group)
                {
                    if(nativeProof || view.InCheckedTable(member.Rim))
                        audit.RecordBore(view.View,member.Wall,true);
                    else if(confirmed || verified.Length>0 || linked.Length>0)
                        audit.RecordBore(view.View,member.Wall,false);
                }
                var absent=!confirmed && !matchedByTable(group) && linked.Length==0 && verified.Length==0 &&
                    !OtherEvidence(view.View,null,group.SelectMany(p=>new object[]{p.Rim.Entity,p.Wall,p.Exit}).ToArray());
                bool matchedByTable(HoleProfile[] items)=>items.All(p=>view.InCheckedTable(p.Rim));
                audit.Coverage.Set(groupId,nativeProof || matchedByTable(group)?true:missingDepth || absent?false:null);
                if(!confirmed && linked.Length!=0)
                    findings.Add(label+" · H24 请核对同一加工面的 "+group.Length+" 个孔，孔数、孔径和通盲说明必须对应实际孔口。");
                if (!confirmed) findings.Add(label + (profile.End is DrawingAnnotationRules.HoleEnd.Flat or DrawingAnnotationRules.HoleEnd.DrillPoint ? " · H52/CL04 请核对盲孔有效深度及 ⌀" : " · CL04 请核对 ⌀") + Millimetres(profile.Rim.Diameter) + " " +
                    profile.Termination + " 的孔口引用与通盲标注。");
            }
            if (profile.Diagonal ? !linked.Any(DrawingAnnotationRules.StatesDiagonalPair) :
                linked.Any(t => t.Contains("对角")))
                findings.Add(label + " · HS20 对角孔说明与实际孔对未能互证，请核对两孔的规格、孔深和面别。");
            ReuseThroughIndex(view,group,findings);
            CheckIndex(view,rims,linked,dimensions,label,findings);
        }
        foreach (var rims in CounterborePatterns(view))
        {
            var anchors=rims.Concat(view.ShoulderRims.Where(s=>rims.Any(r=>ReferenceEquals(s.Pilot.Entity,r.Entity)))
                .Select(s=>s.Rim)).ToArray();
            var linked = notes.Where(n => anchors.Any(r => n.Attached.Contains(r.Entity))).Select(n => n.Text)
                .Concat(sizes.Where(d => RefersToHole(d,anchors)).Select(DisplayText)).ToArray();
            CheckIndex(view,rims,linked,dimensions,label,findings);
        }
        if(auxiliary)
        {
            var anchors=holes.Where(h=>view.InternalCircle(h) && !view.InCheckedTable(h) && !view.Indexed.Any(r=>SameCenter(h,r))).ToArray();
            if(anchors.Length>0 && !AuxiliaryHoleLocated(view,anchors,dimensions))
                findings.Add(label+" · CL12 辅助视图可正对孔口，请核对真形孔位及定位基准。");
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
        // 不对整张视图逐个 GetDimension2。SW 2022 复开后可能仍有不可用的模型尺寸代理。
        PluginDiagnosticLog.Record("工程图节圆检查",label+" · 开始 · 孔数 "+rims.Length);
        bool distance=false;
        var hasPitch=dimensions.Any(d=>{
            var kind=audit.Kind(d);
            var diameterKind=kind==swDimensionType_e.swDiameterDimension;
            var linear=kind==swDimensionType_e.swLinearDimension;
            if((!diameterKind && !linear) ||
                diameterKind && d.DisplayAsLinear || audit.Annotation(d) is not IAnnotation a || audit.Dangling(a)) return false;
            if(audit.Callout(d) || audit.Overridden(d)) return false;
            var count=a.GetAttachedEntityCount3();
            if(!DrawingAnnotationRules.RingCandidate(diameterKind,linear,audit.Callout(d),audit.Overridden(d),
                d.ShowDimensionValue,count)) return false;
            if(diameterKind)
            {
                if(!string.IsNullOrWhiteSpace(audit.Suffix(d))) return false;
                // 连接圆可能只返回引用类型。先由组内全部孔心和箭尖验证，构造圆则核对真实半径及共面投影。
                return VerifiedRingDimension(d,view,rims,diameter,null) ||
                    audit.Attached(a) is {Length:1} refs && PitchReference(refs[0],rims,diameter);
            }
            if(!DrawingAnnotationRules.DiameterPrefix(audit.Prefix(d)) && RefersToHole(d,rims) &&
                DrawingAnnotationRules.ReliablePitch(true,audit.ProjectionSpan(d),diameter,false)) distance=true;
            return false;
        });
        if(!hasPitch && distance) findings.Add(label+" · D116 仅核实相对孔心实际间距，请复核节圆。");
        var descriptions=DrawingAnnotationRules.DistributionCount(linked);
        if(descriptions>1)
            findings.Add(label+" · D115 同组圆周均布说明重复，请仅保留孔标注处的说明。");
        var phase=Math.Abs(start*Math.PI/180)*diameter/2<=DrawingAnnotationRules.StationTolerance ||
            dimensions.Any(d=>audit.Kind(d)==swDimensionType_e.swAngularDimension &&
                !audit.Overridden(d) && d.ShowDimensionValue &&
                audit.Annotation(d) is IAnnotation note && !audit.Dangling(note) &&
                VerifiedRingDimension(d,view,rims,diameter,start*Math.PI/180));
        PluginDiagnosticLog.Record("工程图节圆检查",label+" · 完成 · 节圆 "+hasPitch+" · 方向 "+phase);
        if(linked.Any(t=>t.Contains("分度") || t.Contains("首孔自")))
            findings.Add(label+" · D117 请使用原生首孔角度尺寸，去掉重复的分度说明。");
        if (DrawingAnnotationRules.RingLocation(true,hasPitch,phase,FindMainCircle(view).HasValue))
        {
            if(descriptions==0) findings.Add(label+" · D115 孔组已定位，请核对孔标注中的圆周均布说明。");
            view.Indexed.AddRange(rims);
            var ends=rims.Select(r=>Profile(view,r)).ToArray();
            if (descriptions>0 && SharedThroughCandidate(ends) && view.View.ReferencedDocument is IModelDoc2 model)
                measuredRings.Add((model,view.View.ReferencedConfiguration,ends.Select(p=>p.OppositeRim??p.ExitCircle).ToArray()));
            return;
        }
        if (measuredRings.Count>0 && !linked.Any(t=>t.Contains("均布") || t.Contains("分度")) &&
            view.View.ReferencedDocument is IModelDoc2 referenced &&
            CoveredThrough(referenced,view.View.ReferencedConfiguration,rims.Select(r=>Profile(view,r)).ToArray()))
        {
            var openings=rims.Select(r=>r.Axis).ToArray();
            if (measuredRings.Any(g=>ReferenceEquals(g.Model,referenced) && g.Configuration==view.View.ReferencedConfiguration &&
                DrawingAnnotationRules.SameRingExits(g.Exits,openings)))
            {
                view.Indexed.AddRange(rims);
                return;
            }
        }
        if(descriptions==0) findings.Add(label+" · D115 请核对 "+rims.Length+" 孔的圆周均布说明。");
        if(!phase) findings.Add(label+" · D117 未核实首孔方向，请核对原生角度尺寸及孔位。");
        if(!hasPitch) findings.Add(label+" · D116 未核实关联节圆 Ø"+Millimetres(diameter)+"，请核对各孔实际定位。");
    }
}
