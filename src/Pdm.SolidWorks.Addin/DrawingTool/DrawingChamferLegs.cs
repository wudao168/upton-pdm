using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 只保留模型空间端圆、实际可见母线一侧和加工面归属。临时剪影句柄不能跨重建。
    private sealed class ConeSelection
    {
        internal ConeSelection(string feature,double[] small,double[] large,int side,bool inner,bool wholeFeature)
        {
            Feature=feature;
            Small=small;
            Large=large;
            Side=side;
            Inner=inner;
            WholeFeature=wholeFeature;
        }

        internal string Feature { get; }
        internal double[] Small { get; }
        internal double[] Large { get; }
        internal int Side { get; }
        internal bool Inner { get; }
        internal bool WholeFeature { get; }
    }

    private readonly Dictionary<(string View,string Selection),ConeSelection> generatedConeChamfers=new();
    private readonly Dictionary<(string View,string Selection),double> requiredConeChamfers=new();

    private static bool SameConeFace(IFace2 face,ConeSelection cone)
    {
        if(face?.GetFeature() is not IFeature feature || feature.Name!=cone.Feature) return false;
        var profile=ConeFaceRims(face);
        return profile.Inner==cone.Inner && Rules.SameOpening(profile.Small,cone.Small) &&
            Rules.SameOpening(profile.Large,cone.Large);
    }

    private static bool ConeFeature(IFace2 face) =>
        face?.GetFeature() is IFeature feature && feature.GetTypeName2()=="Chamfer" &&
        face.GetSurface() is ISurface surface && surface.IsCone();

    internal static IFace2 ChamferSilhouetteFace(object entity) =>
        entity is ISilhouetteEdge silhouette && silhouette.GetFace() is IFace2 face && ConeFeature(face) ? face : null;

    private static (double X,double Y) ConeNormal(bool inner,double[] start,double[] end,double[] axisStart,double[] axisEnd)
    {
        var sign=inner?-1:1;
        return Rules.ChamferNormal(end[0]-start[0],end[1]-start[1],
            sign*(start[0]+end[0]-axisStart[0]-axisEnd[0]),sign*(start[1]+end[1]-axisStart[1]-axisEnd[1]));
    }

    // 显示数据可能只有箭尖而无完整折线。落点检查独立于文字方向，不能用文字位置猜尖点。
    private static bool TipOnBevel(IDisplayDimension d,double[] route,ProjectedEdge edge,double scale)
    {
        if(route!=null) return Rules.ChamferTipOnEdge(route,edge.Start,edge.End,scale);
        return d.GetDisplayData() is IDisplayData data && data.GetArrowHeadCount()==1 &&
            data.GetArrowHeadAtIndex2(0) is double[] {Length:>=2} tip &&
            Rules.ChamferTipOnEdge(new[]{0d,0d,0d,tip[0],tip[1],0d},edge.Start,edge.End,scale);
    }

    private static bool ProjectedLeg(HashSet<object> boundary,double[] matrix,int axis,double start,double end,double tol)
    {
        if(matrix==null) return false;
        var points=boundary.OfType<IVertex>().Select(v=>Rules.ProjectPoint(v.GetPoint() as double[],matrix)).ToArray();
        return points.Length>=2 && points.All(p=>p!=null) &&
            Rules.SameLinearExtent(points.Min(p=>p[axis]),points.Max(p=>p[axis]),start,end,tol);
    }

    private static double? ChamferReferenceStation(object reference,double[] matrix,int axis,double tolerance)
    {
        if(reference is IVertex vertex && vertex.GetPoint() is double[] point)
            return Rules.ProjectPoint(point,matrix)?[axis];
        if(reference is IFace2 face && face.Normal is double[] {Length:>=3} normal &&
            Math.Abs(normal[0]*matrix[axis]+normal[1]*matrix[axis+3]+normal[2]*matrix[axis+6])>.9999999 &&
            face.GetSurface() is ISurface surface && surface.IsPlane() && surface.PlaneParams is double[] {Length:>=6} args)
            return Rules.ProjectPoint(new[]{args[3],args[4],args[5]},matrix)?[axis];
        if(reference is not IEdge edge || edge.GetCurve() is not ICurve curve) return null;
        // 沿真实回转轴测量时，圆边所在端面的站位取圆心在该轴上的投影。
        if(curve.IsCircle() && curve.CircleParams is double[] {Length:>=7} ring &&
            Math.Abs(ring[3]*matrix[axis]+ring[4]*matrix[axis+3]+ring[5]*matrix[axis+6])>.9999999)
            return Rules.ProjectPoint(ring,matrix)?[axis];
        if(!curve.IsLine() ||
            edge.GetCurveParams3() is not { } range ||
            Rules.ProjectPoint(range.StartPoint as double[],matrix) is not double[] first ||
            Rules.ProjectPoint(range.EndPoint as double[],matrix) is not double[] last ||
            Math.Abs(first[axis]-last[axis])>tolerance) return null;
        return (first[axis]+last[axis])/2;
    }

    private static HashSet<object> ChamferBoundary(IEnumerable<IEdge> edges)
    {
        var boundary=new HashSet<object>();
        foreach(var edge in edges)
        {
            boundary.Add(edge);
            if(edge.GetStartVertex() is IVertex a) boundary.Add(a);
            if(edge.GetEndVertex() is IVertex b) boundary.Add(b);
        }
        return boundary;
    }

    private static (IEdge Edge,double[] Circle)[] MeasuredChamferRims(IFace2 face)
    {
        var rims=CircleEdges(face,false).OrderBy(r=>r.Circle[6]).ToArray();
        if(rims.Length<2) return Array.Empty<(IEdge,double[])>();
        var first=rims[0].Circle;
        var last=rims[rims.Length-1].Circle;
        return SameAxis(first,last) && last[6]-first[6]>Rules.StationTolerance &&
            rims.All(r=>Rules.SameOpening(r.Circle,first) || Rules.SameOpening(r.Circle,last))
            ? rims : Array.Empty<(IEdge,double[])>();
    }

    private IEnumerable<(IFace2 Face,(IEdge Edge,double[] Circle)[] Rims,double[] Start,double[] End,(double X,double Y) Normal)>
        ConicalChamferProof(IView view,IDisplayDimension dimension,object[] refs,double[] route,double leg,double angle,
            bool useCreationEvidence=true)
    {
        if(view.ModelToViewTransform?.ArrayData is not double[] transform) yield break;
        var scale=view.ScaleDecimal;
        var direct=refs.Select(ChamferSilhouetteFace).OfType<IFace2>().Distinct().ToArray();
        // 新图创建 C 标注时已验证轮廓线与具体模型锥面。重建后即使只返回圆边，也可找回同一倒角特征。
        var pick=useCreationEvidence && audit==null && generatedConeChamfers.Count>0 &&
            generatedConeChamfers.TryGetValue((view.GetName2(),dimension.GetNameForSelection()),out var known) ? known : null;
        var selected=pick!=null && view.ReferencedDocument is IPartDoc part &&
            part.FeatureByName(pick.Feature) is IFeature owner && owner.GetFaces() is object[] faces
                ? faces.OfType<IFace2>().Where(ConeFeature) : Enumerable.Empty<IFace2>();
        var adjacent=refs.OfType<IEdge>().Where(e=>e.GetCurve() is ICurve curve && curve.IsCircle())
            .SelectMany(AdjacentFaces).Where(ConeFeature).Distinct().ToArray();
        foreach(var face in direct.Concat(selected).Concat(adjacent).Distinct())
        {
            var rings=MeasuredChamferRims(face);
            var estimated=rings.Length==0?ConeFaceRims(face):default;
            var small=rings.Length==0?estimated.Small:rings[0].Circle;
            var large=rings.Length==0?estimated.Large:rings[rings.Length-1].Circle;
            if(small==null || large==null) continue;
            var fromPick=pick!=null && face.GetFeature() is IFeature feature && feature.Name==pick.Feature &&
                Rules.SameOpening(small,pick.Small) && Rules.SameOpening(large,pick.Large);
            var isDirect=direct.Contains(face);
            if(!fromPick && !isDirect && !adjacent.Contains(face)) continue;
            if(!Rules.ConeLegMatches(large[6]-small[6],AxisDistance(small,large),angle,leg) ||
                !Rules.AxialProjection(small,transform,out _,out _) ||
                Rules.ProjectPoint(small,transform) is not double[] first ||
                Rules.ProjectPoint(large,transform) is not double[] last) continue;
            var found=false;
            var preferredSide=fromPick?pick.Side:-1;
            foreach(var sign in new[]{preferredSide,-preferredSide})
            {
                if(!Rules.ConeSideProjection(first,last,small[6],large[6],
                    scale,sign,EntityTolerance,out var start,out var end) ||
                    route==null || !Rules.CanMoveChamferText(route,route,start,end,scale)) continue;
                found=true;
                yield return (face,rings,start,end,ConeNormal(face.FaceInSurfaceSense(),start,end,first,last));
                break;
            }
            // 直接剪影或已验证的创建引用可确认同一加工面。缺少绘制箭尖时仅供覆盖核对。
            if(!found && (fromPick || isDirect)) yield return (face,rings,null,null,default);
        }
    }

    private bool HideCoveredConeParameters(IEnumerable<IDisplayDimension> dimensions,double leg)
    {
        var hidden=false;
        foreach(var dimension in dimensions)
        {
            if(dimension.GetAnnotation() is not IAnnotation note || note.IsDangling() ||
                note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                !CanReplacePlainDimension(dimension)) continue;
            var kind=(swDimensionType_e)dimension.Type2;
            var angular=kind==swDimensionType_e.swAngularDimension;
            var value=ReadValue(dimension);
            if(angular?!Is45Degrees(value):!LinearChamferType(kind) || !EquivalentValue(value,leg)) continue;
            HideRedundantDimension(dimension);
            if(note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            {
                hidden=true;
                PluginDiagnosticLog.Record("DC10 倒角去重","同一轴向倒角站位 · "+dimension.GetNameForSelection());
            }
        }
        return hidden;
    }

    private static bool SameChamferBoundaryEdge(object reference,HashSet<object> boundaries)
    {
        // 投影视图可能返回来源不同的边对象。只有模型空间中的完整棱边重合才接受。
        if(reference is not IEdge edge || edge.GetCurve() is not ICurve line || !line.IsLine() ||
            edge.GetCurveParams3() is not { } range || range.StartPoint is not double[] first ||
            range.EndPoint is not double[] last) return false;
        bool SamePoint(double[] a,double[] b) =>
            a.Length>=3 && b.Length>=3 && Math.Abs(a[0]-b[0])<=Rules.StationTolerance &&
            Math.Abs(a[1]-b[1])<=Rules.StationTolerance && Math.Abs(a[2]-b[2])<=Rules.StationTolerance;
        return boundaries.OfType<IEdge>().Any(side=>side.GetCurve() is ICurve curve && curve.IsLine() &&
            side.GetCurveParams3() is { } boundary && boundary.StartPoint is double[] a &&
            boundary.EndPoint is double[] b &&
            (SamePoint(first,a) && SamePoint(last,b) || SamePoint(first,b) && SamePoint(last,a)));
    }

    private static bool ChamferWallExtents(IFace2 wall,double[] matrix,int axis,double low,double high,double tolerance)
    {
        var direction=Rules.ViewAxis(matrix,axis);
        if(direction==0 || wall.GetSurface() is not ISurface surface || !surface.IsPlane() ||
            wall.GetBox() is not double[] {Length:>=6} box) return false;
        var coordinate=Math.Abs(direction)-1;
        var signedScale=Math.Sign(direction)*matrix[12];
        return Rules.SameLinearExtent(matrix[9+axis]+box[coordinate]*signedScale,
            matrix[9+axis]+box[coordinate+3]*signedScale,low,high,tolerance);
    }

    private static bool ReferencesProjectedChamferLeg(ViewGeometry g,object[] refs,HashSet<object> walls,
        double[] matrix,int axis,double low,double high,double tolerance)
    {
        if(!ProjectedLeg(walls,matrix,axis,low,high,tolerance)) return false;
        var across=1-axis;
        bool FollowsBoundary(object reference,double station)
        {
            // 辅视图中不同深度上的实线可能与同一倒角棱重投影。要求整段投影重合，
            // 或顶点恰好落在倒角棱端点。两条标注引用必须分别对应真实退距的内、外端。
            if(reference is IEdge && (walls.Contains(reference) || SameChamferBoundaryEdge(reference,walls)) &&
                ChamferReferenceStation(reference,matrix,axis,tolerance) is double bound &&
                Math.Abs(bound-station)<=tolerance) return true;
            var visible=g.Lines.Where(l=>Equals(l.Entity,reference) && l.Aligned(axis!=0) &&
                Math.Abs(l.Start[axis]-station)<=tolerance).ToArray();
            var vertex=reference is IVertex v?Rules.ProjectPoint(v.GetPoint() as double[],matrix):null;
            foreach(var edge in walls.OfType<IEdge>())
            {
                if(edge.GetCurveParams3() is not { } range ||
                    Rules.ProjectPoint(range.StartPoint as double[],matrix) is not double[] a ||
                    Rules.ProjectPoint(range.EndPoint as double[],matrix) is not double[] b ||
                    Math.Abs(a[axis]-station)>tolerance || Math.Abs(b[axis]-station)>tolerance ||
                    Math.Abs(a[across]-b[across])<=tolerance) continue;
                if(visible.Any(l=>Rules.SameLinearExtent(l.Start[across],l.End[across],a[across],b[across],tolerance)) ||
                    vertex!=null && Math.Abs(vertex[axis]-station)<=tolerance &&
                    (Math.Abs(vertex[across]-a[across])<=tolerance || Math.Abs(vertex[across]-b[across])<=tolerance))
                    return true;
            }
            return false;
        }
        return FollowsBoundary(refs[0],low) && FollowsBoundary(refs[1],high) ||
            FollowsBoundary(refs[1],low) && FollowsBoundary(refs[0],high);
    }

    // DC10 以同一加工面的边界作证，不凭尺寸值或相邻投影推断。
    private void ReviewChamferLegs(ViewGeometry[] shapes,List<string> findings)
    {
        try
        {
            var valid=shapes.Where(x=>x.Scale>0).Distinct().ToArray();
            var dimensions=valid.ToDictionary(g=>g,g=>audit?.Dimensions(g.View)??Dimensions(g.View).ToArray());
            var covered=new Dictionary<(IModelDoc2 Model,string Config,object Face),
                (double Leg,double Angle,HashSet<object> Boundaries,HashSet<string> References)>();
            var scopeByView=valid.ToDictionary(g=>g,g=>(Model:g.View.ReferencedDocument as IModelDoc2,Config:g.View.ReferencedConfiguration));
            var modelPaths=scopeByView.Values.Select(s=>s.Model).OfType<IModelDoc2>().Distinct()
                .ToDictionary(m=>m,m=>m.GetPathName());
            var faceIds=new Dictionary<(IModelDoc2 Model,IFace2 Face),object>();
            object FaceId(IModelDoc2 model,IFace2 face)
            {
                // 某些倒角面的持久引用在投影中相同。实际平面、包围盒及所属加工特征共同区分各壁。
                if(face.GetFeature() is IFeature owner && face.GetSurface() is ISurface surface)
                {
                    static string Stations(IEnumerable<double> values)=>string.Join("/",
                        values.Select(x=>(long)Math.Round(x/Rules.StationTolerance)));
                    if(surface.IsPlane() && face.GetBox() is double[] {Length:>=6} box &&
                        face.Normal is double[] {Length:3} normal)
                        return (owner.Name,Stations(box.Concat(normal)));
                    if(surface.IsCone())
                    {
                        var profile=ConeFaceRims(face);
                        if(profile.Small!=null)
                            return (owner.Name,Stations(new[]{profile.Small,profile.Large}
                                .SelectMany(r=>r.Take(3).Append(r[6]))));
                    }
                }
                return (object)AttachedId(model,face)??face;
            }
            (IModelDoc2 Model,string Config,object Face) Key(ViewGeometry g,IFace2 face)
            {
                var scope=scopeByView[g];
                var identityKey=(scope.Model,face);
                if(!faceIds.TryGetValue(identityKey,out var identity))
                    faceIds[identityKey]=identity=FaceId(scope.Model,face);
                return (scope.Model,scope.Config,identity);
            }
            bool Boundary(IModelDoc2 model,HashSet<object> entities,HashSet<string> ids,object e) =>
                entities.Contains(e) || AttachedId(model,e) is string id && ids.Contains(id);
            bool Usable(IDisplayDimension d,IAnnotation note)=>note!=null && d.ShowDimensionValue &&
                !(audit?.Overridden(d)??d.GetOverride()) && !(audit?.Dangling(note)??note.IsDangling()) &&
                note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
            foreach(var g in valid)
            foreach(var d in dimensions[g])
            {
                if((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swChamferDimension ||
                    (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation note || !Usable(d,note) ||
                    !ReadChamfer(d,out var leg,out var angle,audit)) continue;
                // C 样式和实体覆盖决定表达是否完整。模板字体和引线落点另行校正。
                if(Is45Degrees(angle) && d.ChamferTextStyle!=EqualChamferStyle &&
                    (audit!=null || !FormatChamfer(d,angle))) continue;
                var model=scopeByView[g].Model;
                if(model==null) continue;
                var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[]??Array.Empty<object>();
                var members=new Dictionary<(IModelDoc2 Model,string Config,object Face),
                    (double Leg,double Angle,HashSet<object> Boundaries,HashSet<string> References)>();
                var equal=Is45Degrees(angle);
                bool Diagonal(ProjectedEdge l)=>equal
                    ? Rules.SameChamfer(l.Dx/g.Scale,l.Dy/g.Scale,(l.Start[2]-l.End[2])/g.Scale,leg)
                    : g.Lines.Any(r=>refs.Contains(r.Entity) && !Equals(r.Entity,l.Entity) &&
                        (r.Aligned(true) || r.Aligned(false)) && SharedChamferEnd(l,r,g.Scale) &&
                        Rules.ChamferIncline(l.Dx/g.Scale,l.Dy/g.Scale,(l.Start[2]-l.End[2])/g.Scale,
                            leg,angle,r.Aligned(true)));
                var route=NativeChamferRoute(d,note);
                var prefixText=(audit?.Prefix(d)??d.GetText(TextPrefix)??"").Trim();
                // 整圈回转倒角在纵向只有轮廓母线，不会进入平面直边集合。
                if(equal && prefixText.Length==0)
                {
                    var cones=ConicalChamferProof(g.View,d,refs,route,leg,angle).Take(2).ToArray();
                    if(cones.Length==1)
                    {
                        var (face,rings,_,_,_)=cones[0];
                        var boundary=ChamferBoundary(rings.Select(r=>r.Edge));
                        members[Key(g,face)]=(leg,angle,boundary,
                            new HashSet<string>(boundary.Select(e=>AttachedId(model,e)).OfType<string>()));
                    }
                }
                var diagonals=g.Lines.Where(l=>refs.Contains(l.Entity) && Diagonal(l)).ToArray();
                foreach(var pick in diagonals)
                {
                    if(!TipOnBevel(d,route,pick,g.Scale))
                    {
                        findings.Add(g.View.GetName2()+" · C40 未核实倒角箭尖落在实际斜边上，请核对引线。");
                        // 唯一真实斜边的原生关联仍然有效。多个候选或非等边斜面需箭尖消歧。
                        if(!equal || diagonals.Length!=1) continue;
                    }
                    var scope=ChamferScope(pick.Entity);
                    if(scope.Feature==null || scope.Plane==null) continue;
                    var count=equal?ChamferPositions(g,g.Scale,leg,scope):1;
                    var prefix=(audit?.Prefix(d)??d.GetText(TextPrefix)??"").Trim();
                    if(count<1 || prefix!=Rules.ChamferPrefix(count)) continue;
                    var loop=OuterBevel(g,scope);
                    var matching=ChamferSectionEdges(g,scope.Plane).Where(l=>Equals(pick.Entity,l.Entity) ||
                        (count>1 || loop!=null) && Diagonal(l) && SameChamferFamily(g,scope,l.Entity));
                    foreach(var f in matching.SelectMany(l=>OuterBevel(g,ChamferScope(l.Entity))?.Walls ??
                        new[]{ChamferWall(l.Entity,ChamferScope(l.Entity).Feature)}).Distinct())
                    {
                        if(f==null || f.GetEdges() is not object[] edges) continue;
                        var entities=ChamferBoundary(edges.OfType<IEdge>());
                        var identities=new HashSet<string>(entities.Select(e=>AttachedId(model,e)).OfType<string>());
                        members[Key(g,f)]=(leg,angle,entities,identities);
                    }
                }
                if(members.Count>0 && members.Keys.All(k=>covered.TryGetValue(k,out var old) &&
                    Math.Abs(old.Leg-leg)<=Rules.StationTolerance && Math.Abs(old.Angle-angle)<=1e-5))
                {
                    var prefix=(audit?.Prefix(d)??d.GetText(TextPrefix)??"").Trim();
                    var plainPrefix=prefix.Length==0 || prefix==Rules.ChamferPrefix(members.Count);
                    if(audit==null && plainPrefix && !ProtectedDesignDimension(d) &&
                        DimensionParameter(d)?.Tolerance?.Type==(int)swTolType_e.swTolNONE &&
                        new[]{swDimensionTextParts_e.swDimensionTextSuffix,swDimensionTextParts_e.swDimensionTextCalloutAbove,
                            swDimensionTextParts_e.swDimensionTextCalloutBelow}.All(part=>string.IsNullOrWhiteSpace(d.GetText((int)part))))
                    {
                        HideRedundantDimension(d);
                        if(note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    }
                    findings.Add(g.View.GetName2()+" · DC10 同一倒角加工面存在重复原生标注，请核对公差和数量。");
                }
                foreach(var member in members)
                    if(!covered.ContainsKey(member.Key)) covered.Add(member.Key,member.Value);
            }
            foreach(var g in valid)
            {
                var model=scopeByView[g].Model;
                if(model==null) continue;
                foreach(var group in AttachedChamferLeaders(g.View,audit))
                foreach(var face in group.Faces)
                {
                    var key=Key(g,face);
                    if(covered.ContainsKey(key)) continue;
                    var edges=ChamferBoundary((face.GetEdges() as object[]??Array.Empty<object>()).OfType<IEdge>());
                    covered[key]=(group.Leg,Math.PI/4,edges,new HashSet<string>(edges.Select(e=>AttachedId(model,e)).OfType<string>()));
                }
            }
            foreach(var g in valid)
            {
                var model=scopeByView[g].Model;
                if(model==null) continue;
                var config=scopeByView[g].Config;
                var path=modelPaths[model];
                bool SameScope((IModelDoc2 Model,string Config,object Face) key)=>key.Config==config &&
                    (Equals(key.Model,model) || !string.IsNullOrWhiteSpace(path) &&
                        string.Equals(modelPaths[key.Model],path,StringComparison.OrdinalIgnoreCase));
                bool? singleBody=null;
                var tolerance=g.Scale*Rules.StationTolerance;
                LinearSpan[] linear=null;
                var projection=g.View.ModelToViewTransform?.ArrayData as double[];
                // 导入的特征参数可能只带一条界线。逐面核实整项倒角后才允许跨视图撤掉参数。
                foreach(var dim in dimensions[g])
                {
                    var type=audit?.Kind(dim)??g.SheetKind(dim);
                    var angular=type==swDimensionType_e.swAngularDimension;
                    // 复开后不可通过显示尺寸取 GetDimension2。先筛掉非倒角候选，再由快照核实读数。
                    if(!angular && (covered.Count==0 || !LinearChamferType(type)) ||
                        (audit?.Annotation(dim)??dim.GetAnnotation() as IAnnotation) is not IAnnotation a || !Usable(dim,a)) continue;
                    if(!angular && !covered.Values.Any(p=>Is45Degrees(p.Angle))) continue;
                    if(dim.ShowParenthesis || dim.IsLinked || (audit?.Callout(dim)??dim.IsHoleCallout())) continue;
                    var owner=audit==null?DimensionParameter(dim)?.GetFeatureOwner() as IFeature:audit.DisplayOwner(g.View,dim);
                    if(audit==null && owner?.GetTypeName2()!="Chamfer") owner=DisplayFeature(g.View,dim);
                    var value=audit==null?ReadValue(dim):audit.Value(dim);
                    if(!PlainLinearCandidate(dim)) continue;
                    // 复开时导入的倒角参数可能无读数。仅对已核实所属特征的普通参数检查全壁覆盖。
                    var unknown=audit!=null && !(value>0);
                    if(!unknown && (angular?!Is45Degrees(value):!(value>0) || !covered.Values.Any(p=>EquivalentValue(p.Leg,value)))) continue;
                    if(!angular && !unknown && projection!=null &&
                        (audit?.Attached(a)??a.GetAttachedEntities3() as object[]) is object[] {Length:2} ends &&
                        ends.All(e=>e is IVertex or IEdge))
                    {
                        // 外置箭头的短退距可无完整尺寸界线。按实际两端实体投影、已合注倒角面和方向核实。
                        var axes=type==swDimensionType_e.swHorLinearDimension?new[]{0}:
                            type==swDimensionType_e.swVertLinearDimension?new[]{1}:new[]{0,1};
                        IEnumerable<IFace2> ChamferFaces(object entity)
                        {
                            var faces=entity is IVertex vertex && vertex.GetEdges() is object[] edges
                                ? edges.OfType<IEdge>().SelectMany(AdjacentFaces).Distinct()
                                : AdjacentFaces(entity);
                            return faces.Where(w=>w.GetFeature() is IFeature f && f.GetTypeName2()=="Chamfer");
                        }
                        var sharedWalls=ChamferFaces(ends[0]).Select(w=>Key(g,w))
                            .Intersect(ChamferFaces(ends[1]).Select(w=>Key(g,w))).ToArray();
                        var mixedVertex=ends.OfType<IVertex>().FirstOrDefault();
                        var mixedEdge=ends.OfType<IEdge>().FirstOrDefault();
                        var edgeWalls=mixedVertex!=null && mixedEdge!=null &&
                            (singleBody??=(model is IPartDoc part &&
                                part.GetBodies2((int)swBodyType_e.swSolidBody,false) is object[] {Length:1}))
                            ? ChamferFaces(mixedEdge).Select(w=>(Face:w,Id:Key(g,w).Face)).ToArray()
                            : Array.Empty<(IFace2 Face,object Id)>();
                        bool Matches(int axis)
                        {
                            var first=ChamferReferenceStation(ends[0],projection,axis,tolerance);
                            var last=ChamferReferenceStation(ends[1],projection,axis,tolerance);
                            if(!first.HasValue || !last.HasValue || !EquivalentValue(Math.Abs(first.Value-last.Value)/g.Scale,value)) return false;
                            var low=Math.Min(first.Value,last.Value);
                            var high=Math.Max(first.Value,last.Value);
                            // 单实体的另一端顶点可位于同一端位的不同投影高度。比较已关联倒角壁的真实两端站位。
                            var commonEnds=edgeWalls.Where(w=>ChamferWallExtents(w.Face,projection,axis,low,high,tolerance))
                                .Select(w=>w.Id).ToArray();
                            // 两个不同实棱同属已合注的倒角壁，本视图从两棱直接量退距。
                            return covered.Any(entry=>SameScope(entry.Key) &&
                                Is45Degrees(entry.Value.Angle) && EquivalentValue(entry.Value.Leg,value) &&
                                (sharedWalls.Any(key=>Equals(key.Face,entry.Key.Face)) ||
                                 commonEnds.Contains(entry.Key.Face) ||
                                 ends.All(e=>Boundary(model,entry.Value.Boundaries,entry.Value.References,e) ||
                                    SameChamferBoundaryEdge(e,entry.Value.Boundaries)) &&
                                    ProjectedLeg(entry.Value.Boundaries,projection,axis,low,high,tolerance) ||
                                 ReferencesProjectedChamferLeg(g,ends,entry.Value.Boundaries,projection,axis,low,high,tolerance)));
                        }
                        var hits=axes.Count(Matches);
                        if(hits==1)
                        {
                            if(audit==null)
                            {
                                HideRedundantDimension(dim);
                                if(a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                                    PluginDiagnosticLog.Record("DC10 倒角去重",g.View.GetName2()+" · 两端实体退距 "+Millimetres(value));
                            }
                            else findings.Add(g.View.GetName2()+" · DC10 同一 C 倒角的两端退距重复。");
                            continue;
                        }
                    }
                    if(owner?.GetTypeName2()!="Chamfer" || Rules.PreserveChainControl(owner.Name)) continue;
                    if(owner.GetFaces() is not object[] faces || faces.Length==0) continue;
                    if(faces.All(f=>f is IFace2 wall && CoveredFeatureFace(Key(g,wall))))
                    {
                        if(audit==null)
                        {
                            HideRedundantDimension(dim);
                            if(a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                                findings.Add(g.View.GetName2()+" · DC10 未能隐藏同一倒角的重复参数。");
                            else PluginDiagnosticLog.Record("DC10 倒角去重",g.View.GetName2()+" · "+owner.Name+
                                (angular?" · 角度":" · 退距"));
                        }
                        else findings.Add(g.View.GetName2()+" · DC10 同一倒角已有完整 C 标注，仍有重复的角度或退距。");
                    }
                    else if(angular && !IsVisibleChamferAttachment(g,dim,owner.Name))
                    {
                        findings.Add(g.View.GetName2()+" · DC06 倒角「"+owner.Name+"」的角度未关联可见斜边，请在真形视图核对原生 C 标注。");
                        audit?.Coverage.Set(g.View.GetName2()+" · DC06 "+owner.Name+" · 缺少可见倒角实线",false);
                    }
                    bool CoveredFeatureFace((IModelDoc2 Model,string Config,object Face) key)
                    {
                        return covered.Any(entry=>SameScope(entry.Key) && Equals(entry.Key.Face,key.Face) &&
                            Is45Degrees(entry.Value.Angle) && (angular || unknown || EquivalentValue(value,entry.Value.Leg)));
                    }
                }
                foreach(var d in dimensions[g])
                {
                    if((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swAngularDimension ||
                        (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation note || !Usable(d,note)) continue;
                    var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[];
                    if(refs?.Length!=2 || refs.Any(e=>e is not IEdge)) continue;
                    var lines=g.Lines.Where(l=>refs.Contains(l.Entity)).ToArray();
                    if(lines.Length!=2 || !SharedChamferEnd(lines[0],lines[1],g.Scale)) continue;
                    var line=lines.FirstOrDefault(l=>l.Dx>tolerance && l.Dy>tolerance);
                    var basis=lines.FirstOrDefault(l=>l.Dx<=tolerance || l.Dy<=tolerance);
                    if(line.Entity==null || basis.Entity==null) continue;
                    var scope=ChamferScope(line.Entity);
                    if(scope.Feature==null || ChamferWall(line.Entity,scope.Feature) is not IFace2 wall) continue;
                    var value=audit?.Value(d)??ReadValue(d);
                    var key=Key(g,wall);
                    if(!covered.TryGetValue(key,out var p))
                    {
                        if(Is45Degrees(value) && audit!=null && Rules.SameChamfer(line.Dx/g.Scale,line.Dy/g.Scale,
                            (line.Start[2]-line.End[2])/g.Scale,line.Dx/g.Scale))
                        {
                            var feature=g.View.GetName2()+" · DC06 倒角「"+scope.Feature+"」";
                            audit.Coverage.Set(feature+"等边 45° 原生倒角 · "+note.GetName(),false);
                            findings.Add(feature+"已有普通角度，缺少关联斜边的原生 C 标注。");
                        }
                        else if(!Is45Degrees(value))
                        {
                            var h=basis.Aligned(true);
                            var i=h?0:1;
                            var height=(h?line.Dx:line.Dy)/g.Scale;
                            linear??=ReadLinearSpans(g.View,dimensions[g]);
                            var ok=Rules.ChamferIncline(line.Dx/g.Scale,line.Dy/g.Scale,
                                (line.Start[2]-line.End[2])/g.Scale,height,value,h) &&
                                linear.Any(s=>s.Horizontal==h && Usable(s.Dimension,s.Annotation) &&
                                    Rules.SameLinearExtent(s.Start,s.End,Math.Min(line.Start[i],line.End[i]),
                                        Math.Max(line.Start[i],line.End[i]),tolerance) &&
                                    BevelToOutline(g,line,i,s.Start,s.End,tolerance));
                            if(!ok) findings.Add(g.View.GetName2()+" · C41 请核对倒角「"+scope.Feature+
                                "」角度及同一真形视图的轴向高度。");
                        }
                        continue;
                    }
                    if(!Rules.ChamferRepeat(Boundary(model,p.Boundaries,p.References,line.Entity),true,
                        PlainLinearCandidate(d),value,p.Angle,true)) continue;
                    if(audit==null)
                    {
                        HideRedundantDimension(d);
                        if(note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    }
                    findings.Add(g.View.GetName2()+" · C42 请核对倒角「"+scope.Feature+"」是否重复标注普通角度。");
                }
                if(covered.Count==0) continue;
                foreach(var span in linear??ReadLinearSpans(g.View,dimensions[g]))
                {
                    var h=span.Horizontal;
                    var d=span.Dimension;
                    if(!covered.Values.Any(p=>Math.Abs(p.Leg-span.CapturedSpan)<=Rules.StationTolerance) ||
                        !PlainLinearCandidate(d) || d.ShowParenthesis || d.IsLinked ||
                        span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    var refs=audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
                    if(refs?.Length!=2 || Equals(refs[0],refs[1]) || refs.Any(x=>x is not (IEdge or IVertex))) continue;
                    foreach(var pair in covered)
                    {
                        var p=pair.Value;
                        if(!Equals(pair.Key.Model,model) || pair.Key.Config!=config || !Is45Degrees(p.Angle) ||
                            !EquivalentValue(span.CapturedSpan,p.Leg)) continue;
                        var axis=h?0:1;
                        var identical=refs.All(r=>Boundary(model,p.Boundaries,p.References,r)) &&
                            (ProjectedLeg(p.Boundaries,projection,axis,span.Start,span.End,tolerance) ||
                             g.Lines.Any(line=>Boundary(model,p.Boundaries,p.References,line.Entity) &&
                                 BevelToOutline(g,line,axis,span.Start,span.End,tolerance)));
                        if(!identical && !ReferencesProjectedChamferLeg(g,refs,p.Boundaries,projection,axis,
                            span.Start,span.End,tolerance)) continue;
                        if(audit==null)
                        {
                            HideRedundantDimension(d);
                            if(span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                            {
                                PluginDiagnosticLog.Record("DC10 倒角去重",g.View.GetName2()+" · 投影退距 "+Millimetres(p.Leg));
                                break;
                            }
                        }
                        findings.Add(g.View.GetName2()+" · DC10 请核对与已标倒角重复的线性尺寸 "+Millimetres(p.Leg)+"。");
                        break;
                    }
                }
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("倒角投影去重",ex.ToString());
            findings.Add("DC10 未能核实部分倒角的跨视图关联，已保留未确认的尺寸。");
        }
    }
}
