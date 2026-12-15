using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 轮廓边属于当前视图。只在本次选择时解析，不能在重建或保存后重用原生轮廓句柄。
    private sealed class OutlinePick
    {
        internal ISilhouetteEdge Edge;
        internal double X,Y;
        internal string Owner;
    }

    // 由圆锥两端真实模型圆边计算候选点。坐标只负责拾取，必须在本视图重新读到属于同一特征的母线。
    private ProjectedEdge? PickCone(ViewGeometry g,string feature,double angle)
    {
        var v=g.View;
        if (v.ReferencedDocument is not IPartDoc part || part.FeatureByName(feature) is not IFeature owner ||
            owner.GetFaces() is not object[] faces || v.ModelToViewTransform?.ArrayData is not double[] m) return null;
        foreach (var face in faces.OfType<IFace2>())
        {
            if (face.GetSurface() is not ISurface surface || !surface.IsCone()) continue;
            var rims=CircleEdges(face,requireWhole:false).Select(t=>t.Circle).ToArray();
            if (rims.Length<2) continue;
            var a=rims.OrderBy(r=>r[6]).First();
            var b=rims.OrderByDescending(r=>r[6]).First();
            if (!SameAxis(a,b) || b[6]-a[6]<=DrawingAnnotationRules.StationTolerance) continue;
            var p=DrawingAnnotationRules.ProjectPoint(a,m);
            var q=DrawingAnnotationRules.ProjectPoint(b,m);
            if (p==null || q==null || Math.Abs(p[2]-q[2])>g.Scale*DrawingAnnotationRules.StationTolerance) continue;
            var dx=q[0]-p[0];
            var dy=q[1]-p[1];
            var span=Math.Sqrt(dx*dx+dy*dy);
            if (span<EntityTolerance) continue;
            var radius=(a[6]+b[6])*g.Scale/2;
            foreach (var sign in new[]{-1,1})
            {
                var x=(p[0]+q[0])/2-sign*dy*radius/span;
                var y=(p[1]+q[1])/2+sign*dx*radius/span;
                if (!g.Bounds.Contains(x,y)) continue;
                document.ClearSelection2(true);
                try
                {
                    if(PickSilhouette(v,x,y) is not ISilhouetteEdge edge) continue;
                    if (ConeEdge(edge,m,g.Scale) is ProjectedEdge hit && ((OutlinePick)hit.Entity).Owner==feature &&
                        DrawingAnnotationRules.ConeGenerator(hit.Dx/g.Scale,hit.Dy/g.Scale,(hit.End[2]-hit.Start[2])/g.Scale,angle))
                        return hit;
                }
                catch(COMException ex) { RecordNativeAnnotation("轮廓候选",v,ex); }
                finally { document.ClearSelection2(true); }
            }
        }
        return null;
    }

    private ISilhouetteEdge PickSilhouette(IView v,double x,double y)
    {
        // 避免按屏幕射线拾取。仅当可见轮廓未覆盖时定点查询，并且只接受本视图的真实轮廓对象。
        if (!document.Extension.SelectByID2("","SILHOUETTE",x,y,0,false,0,null,0)) return null;
        if (document.SelectionManager is not ISelectionMgr sel ||
            sel.GetSelectedObject6(1,-1) is not ISilhouetteEdge edge ||
            edge.GetView()?.GetName2()!=v.GetName2()) return null;
        return edge;
    }

    // SW 2022 SP5 枚举所得的轮廓端点可能在更新选择集后失效。只取当前真实曲线的有效区间。
    private static bool OutlineSegment(ISilhouetteEdge edge,out double[] a,out double[] b)
    {
        a=b=null;
        if(edge?.GetCurve() is not ICurve c || !c.IsLine()) return false;
        var bounded=c.GetEndParams(out var first,out var last,out var closed,out var periodic);
        if(!DrawingAnnotationRules.ValidOutlineRange(bounded,closed,periodic,first,last)) return false;
        a=c.Evaluate2(first,0) as double[];
        b=c.Evaluate2(last,0) as double[];
        return a?.Length>=3 && b?.Length>=3;
    }

    private static ProjectedEdge? ConeEdge(ISilhouetteEdge edge,double[] matrix,double scale)
    {
        var face=edge.GetFace();
        if(face?.GetSurface() is not ISurface surface || !surface.IsCone() ||
            face.GetFeature() is not IFeature f || f.GetTypeName2()!="Chamfer" ||
            !OutlineSegment(edge,out var a,out var b)) return null;
        var p=DrawingAnnotationRules.ProjectPoint(a,matrix);
        var q=DrawingAnnotationRules.ProjectPoint(b,matrix);
        if (p==null || q==null || Math.Abs(p[2]-q[2])>scale*DrawingAnnotationRules.StationTolerance) return null;
        var pick=new OutlinePick{Edge=edge,X=(p[0]+q[0])/2,Y=(p[1]+q[1])/2};
        var line=new ProjectedEdge(pick,p,q);
        if (line.Dx<=EntityTolerance || line.Dy<=EntityTolerance) return null;
        pick.Owner=f.Name;
        return line;
    }

    private readonly Dictionary<ViewGeometry,List<ProjectedEdge>> coneOutlines=new();
    private List<ProjectedEdge> StraightOutlines(ViewGeometry g)
    {
        if (coneOutlines.TryGetValue(g,out var cached)) return cached;
        var output=new List<ProjectedEdge>();
        var v=g.View;
        var m=v.ModelToViewTransform?.ArrayData as double[];
        if (m==null || v.ReferencedDocument is not IPartDoc) return output;
        try
        {
            var clock=System.Diagnostics.Stopwatch.StartNew();
            foreach (var part in (v.GetVisibleComponents() as object[] ?? Array.Empty<object>()).OfType<Component2>())
            {
                if (v.GetVisibleEntities2(part,(int)swViewEntityType_e.swViewEntityType_SilhouetteEdge) is not object[] edges ||
                    edges.Length>EntityLimit) continue;
                var scan=clock.ElapsedMilliseconds;
                foreach (var edge in edges.OfType<ISilhouetteEdge>())
                {
                    if (ConeEdge(edge,m,g.Scale) is ProjectedEdge line &&
                        g.Bounds.Contains(line.Start[0],line.Start[1]) && g.Bounds.Contains(line.End[0],line.End[1])) output.Add(line);
                }
                PluginDiagnosticLog.Record("工程图轮廓扫描",v.GetName2()+" · 读取 "+scan+" · 总计 "+clock.ElapsedMilliseconds+" · 条数 "+edges.Length);
            }
        }
        catch(COMException ex) { RecordNativeAnnotation("可见轮廓",v,ex); output.Clear(); }
        return coneOutlines[g]=output;
    }

    private bool SelectInView(IView view,object obj,bool append)
    {
        if (obj is not OutlinePick pick) return view.SelectEntity(obj,append);
        var data=(SelectData)((ISelectionMgr)document.SelectionManager).CreateSelectData();
        data.View=(View)view;
        data.X=pick.X;
        data.Y=pick.Y;
        return pick.Edge.Select2(append,data);
    }

    private bool ConeLeader(ViewGeometry[] views,string feature,double length,double angle,string link)
    {
        if (length<=0 || string.IsNullOrEmpty(link)) return false;
        // 按已选的投影视图优先级检查，主视图命中时无需再枚举侧视图的全部轮廓。
        var profiles=views;
        // 已完整核实为非锥面的特征不用扫描投影母线。证据不全按原路径读取。
        if(views.Length>0 && views[0].View.ReferencedDocument is IPartDoc part &&
            part.FeatureByName(feature) is IFeature source && source.GetFaces() is object[] faces && faces.Length>0 &&
            faces.All(obj=>obj is IFace2 face && face.GetSurface() is ISurface surface && !surface.IsCone()))
            return false;
        // 每个投影只读一次可见轮廓。仅缺失对应特征时补查实际锥面的理论母线位置。
        for (var pass=0;pass<2;pass++)
        foreach (var g in profiles)
        {
            var visible=StraightOutlines(g);
            if (pass==1 && visible.Any(e=>((OutlinePick)e.Entity).Owner==feature)) continue;
            var hit=pass==1 ? PickCone(g,feature,angle) : null;
            if (pass==1 && !hit.HasValue) continue;
            foreach (var edge in hit.HasValue ? new[]{hit.Value}.AsEnumerable() : visible)
            {
                if (((OutlinePick)edge.Entity).Owner!=feature ||
                    !DrawingAnnotationRules.ConeGenerator(edge.Dx/g.Scale,edge.Dy/g.Scale,(edge.End[2]-edge.Start[2])/g.Scale,angle) ||
                    Is45Degrees(angle) && !EquivalentValue(edge.Dx/g.Scale,length)) continue;
                var leader=ChamferLeader(g,edge);
                if (leader.Valid && InsertLinkedChamferNote(g,edge,link,leader.X,leader.Y))
                {
                    PluginDiagnosticLog.Record("工程图轮廓引线",g.View.GetName2()+" · "+feature+" · "+(hit.HasValue ? "定点核实" : "扫描核实")+" · "+link);
                    return true;
                }
            }
        }
        return false;
    }

    // 削平外圆用可见弧的远端到平面量总长。圆弧必须覆盖所选切点，测量结果须与模型两个极点一致。
    private bool ClippedDiameterSpan(ViewGeometry g,bool horizontal,double low,double high,Anchor[] candidates)
    {
        var index=horizontal ? 0 : 1;
        var scale=g.Scale;
        foreach (var arc in g.Arcs.Where(a=>a.FaceOn && a.Radius>0))
        {
            var center=arc.Center[index];
            var radius=arc.Radius*scale;
            var sign=Math.Abs(center-radius-low)<=DrawingAnnotationRules.StationTolerance*scale ? -1 :
                Math.Abs(center+radius-high)<=DrawingAnnotationRules.StationTolerance*scale ? 1 : 0;
            if (sign==0 || !DrawingAnnotationRules.ContainsArcExtreme(
                sign*(arc.Midpoint[index]-center)/radius,arc.Sweep)) continue;
            var opposite=sign<0 ? high : low;
            var other=candidates.Where(c=>Math.Abs(Coordinate(c,horizontal)-opposite)<=DrawingAnnotationRules.StationTolerance*scale &&
                (c.Entity is IVertex || c.Entity is IEdge && c.Axis==null)).GroupBy(a=>a.Entity is IVertex).Select(t=>t.First()).ToArray();
            if (other.Length==0 || !VerifiedPartExtremes(g,g.View.ModelToViewTransform?.ArrayData as double[],index,low,high)) continue;
            var x=horizontal ? g.Bounds.X : g.Bounds.Left-Offset;
            var y=horizontal ? g.Bounds.Bottom-Offset : g.Bounds.Y;
            if (horizontal && !CanPlace(x,y)) y=g.Bounds.Top+Offset;
            if (!CanPlace(x,y)) continue;
            foreach (var endpoint in other)
            {
                var kind=horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
                if (TryCreate(g,arc.Edge,endpoint.Entity,(high-low)/scale,kind,
                    ()=> (horizontal ? document.AddHorizontalDimension2(x,y,0) : document.AddVerticalDimension2(x,y,0)) as IDisplayDimension,
                    prepare:d=>{
                        var native=d.GetDimension2(0);
                        for(var n=1;n<=2;n++)
                            if (native?.GetArcEndCondition(n)>(int)swArcEndCondition_e.swArcEndConditionNone)
                                native.SetArcEndCondition(n,(int)swArcEndCondition_e.swArcEndConditionMax);
                    },verify:d=>d.GetAnnotation() is IAnnotation a && a.GetAttachedEntityCount3()==2 &&
                        Math.Abs(ReadValue(d)-(high-low)/scale)<=DrawingAnnotationRules.StationTolerance))
                {
                    PluginDiagnosticLog.Record("工程图外形",g.View.GetName2()+" · 外弧远端至实体平面 "+Millimetres((high-low)/scale));
                    return true;
                }
            }
        }
        return false;
    }

    // 总尺寸和直径必须对应同一投影范围，并有同一视图内的实际直径标注。
    private bool DiameterCovers(ViewGeometry g,bool horizontal,double low,double high)
    {
        var circles=g.Circles.Concat(g.Arcs.Where(a=>a.FaceOn).Select(a=>new Anchor(a.Edge,a.Center[0],a.Center[1],2*a.Radius,(a.Edge.GetCurve() as ICurve)?.CircleParams as double[]))).Where(a=>
            DrawingAnnotationRules.OverallCylinder(Coordinate(a,horizontal),a.Diameter,g.Scale,low,high)).ToArray();
        if (circles.Length==0) return false;
        foreach (var d in Dimensions(g.View))
        {
            if (d.Type2!=(int)swDimensionType_e.swDiameterDimension || d.GetOverride() ||
                d.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            var size=ReadValue(d);
            if (!circles.Any(c=>EquivalentValue(c.Diameter,size))) continue;
            // 允许建模草图与圆弧相隔一个拉伸深度。限单个同轴同半径草图圆，且须核实外形投影。
            var verified=RefersToHole(d,circles);
            if (!verified && a.GetAttachedEntities3() is object[] refs && refs.Length==1 &&
                refs[0] is ISketchArc arc && refs[0] is ISketchSegment segment && arc.GetCenterPoint2() is ISketchPoint p &&
                (segment.GetSketch() as ISketch)?.ModelToSketchTransform?.Inverse() is MathTransform t)
            {
                var start=Project(new[]{p.X,p.Y,p.Z},null,t);
                var end=Project(new[]{p.X,p.Y,p.Z+1},null,t);
                if (start!=null && end!=null && Math.Abs(2*arc.GetRadius()-size)<=DrawingAnnotationRules.StationTolerance)
                {
                    var axis=new[]{start[0],start[1],start[2],end[0]-start[0],end[1]-start[1],end[2]-start[2],size/2};
                    verified=circles.Any(c=>c.Axis!=null && SameAxis(c.Axis,axis) &&
                        Math.Abs(c.Diameter-size)<=DrawingAnnotationRules.StationTolerance);
                }
            }
            PluginDiagnosticLog.Record("工程图外径",g.View.GetName2()+" · "+Millimetres(size)+" · 同轴 "+verified);
            if (verified && VerifiedPartExtremes(g,g.View.ModelToViewTransform?.ArrayData as double[],horizontal?0:1,low,high)) return true;
        }
        return false;
    }
}
