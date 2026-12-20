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

    // 完整锥面直接核对两端圆。截断锥面只在本面参数范围内取样，
    // 不调用整幅视图的轮廓枚举。样点不能用作标注的几何引用。
    private static List<(double[] Small,double[] Large,bool Whole)> ConeRims(IFeature source)
    {
        var result=new List<(double[],double[],bool)>();
        if(source?.GetFaces() is not object[] faces) return result;
        foreach(var obj in faces)
        {
            if(obj is not IFace2 face || face.GetSurface() is not ISurface surface || !surface.IsCone()) continue;
            var rims=CircleEdges(face,false).OrderBy(t=>t.Circle[6]).ToArray();
            if(rims.Length>=2 && SameAxis(rims[0].Circle,rims[rims.Length-1].Circle) &&
               rims[0].Circle[6]>0 && rims[rims.Length-1].Circle[6]-rims[0].Circle[6]>DrawingAnnotationRules.StationTolerance)
            {
                var whole=rims.Length==2 && face.GetEdgeCount()==2 &&
                    rims.All(t=>t.Edge.GetCurveParams3() is ICurveParamData range &&
                        DrawingAnnotationRules.WholeConeRim(range.UMaxValue-range.UMinValue));
                result.Add((rims[0].Circle,rims[rims.Length-1].Circle,whole));
                continue;
            }
            if(face.GetUVBounds() is not double[] uv || uv.Length<4 || surface.ConeParams2 is not double[] cone) continue;
            double[] Ring(double fraction)=>DrawingAnnotationRules.ConeProbeRing(cone,
                surface.Evaluate(uv[0]+fraction*(uv[1]-uv[0]),uv[2]+fraction*(uv[3]-uv[2]),0,0) as double[]);
            // 取整个轴向区间。两处内部样本只覆盖半条母线，不能与完整设计边长比较。
            var a=Ring(0);
            var b=Ring(1);
            if(a==null || b==null || Math.Abs(a[6]-b[6])<=DrawingAnnotationRules.StationTolerance) continue;
            result.Add(a[6]<b[6]?(a,b,false):(b,a,false));
        }
        return result;
    }

    // SW 返回视图局部未缩放的点。通过数组筛选，避免逐条跨进程求临时剪影的无界曲线。
    private static List<ProjectedEdge> ViewSegments(IView view,double scale)
    {
        var result=new List<ProjectedEdge>();
        if(!(scale>0) || view.Position is not double[] center || center.Length<2 ||
            view.GetPolylines7(1,out var poly) is not object[] entities || entities.Length>EntityLimit ||
            poly is not double[] data || DrawingAnnotationRules.StraightSegments(data,entities.Length) is not int[] indices)
            return result;
        double[] Point(int at)=>new[]{center[0]+scale*data[at],center[1]+scale*data[at+1],scale*data[at+2]};
        for(int i=0;i<indices.Length;i++)
        {
            var at=indices[i];
            if(at<0 || entities[i] is not ISilhouetteEdge edge) continue;
            result.Add(new ProjectedEdge(edge,Point(at),Point(at+3)));
        }
        return result;
    }

    private bool PickCone(ViewGeometry g,string feature,double length,double angle,
        List<(double[] Small,double[] Large,bool Whole)> rims)
    {
        var v=g.View;
        if(v.ModelToViewTransform?.ArrayData is not double[] m || !(g.Scale>0)) return false;
        var segments=ViewSegments(v,g.Scale);
        stop.ThrowIfCancellationRequested();
        int matches=0;
        foreach(var (a,b,whole) in rims)
        {
            var p=DrawingAnnotationRules.ProjectPoint(a,m);
            var q=DrawingAnnotationRules.ProjectPoint(b,m);
            if(p==null || q==null) continue;
            foreach(var sign in new[]{-1,1})
            {
                if(!DrawingAnnotationRules.ConeSideProjection(p,q,a[6],b[6],g.Scale,sign,EntityTolerance,
                    out var start,out var end)) continue;
                var x=(start[0]+end[0])/2;
                var y=(start[1]+end[1])/2;
                if(!g.Bounds.Contains(x,y)) continue;
                foreach(var line in segments)
                {
                    if(!DrawingAnnotationRules.SameSegment(start,end,line.Start,line.End,
                        DrawingAnnotationRules.StationTolerance*g.Scale)) continue;
                    matches++;
                    stop.ThrowIfCancellationRequested();
                    var edge=(ISilhouetteEdge)line.Entity;
                    if(edge.GetFace() is not IFace2 face || face.GetSurface() is not ISurface surface ||
                        !surface.IsCone() || face.GetFeature() is not IFeature f || f.Name!=feature ||
                        f.GetTypeName2()!="Chamfer" || !whole && !OnTrimmedFace(face,m,start,end)) continue;
                    var pick=new OutlinePick{Edge=edge,Owner=feature,X=x,Y=y};
                    var hit=new ProjectedEdge(pick,start,end);
                    if(!ChamferLeader(g,hit).Valid) continue;
                    document.ClearSelection2(true);
                    try
                    {
                        if(!SelectInView(v,pick,false)) continue;
                        stop.ThrowIfCancellationRequested();
                        failedContourPick=true;
                        var ok=TryConeLeader(g,hit,feature,length,angle);
                        failedContourPick=!ok;
                        PluginDiagnosticLog.Record("C30 母线",feature+" · 模型与可见边匹配 · 原生倒角 "+ok);
                        return ok;
                    }
                    finally { document.ClearSelection2(true); }
                }
            }
        }
        PluginDiagnosticLog.Record("C30 母线",feature+" · 可见直线 "+segments.Count+" · 端点符合 "+matches+" · 未选取");
        return false;
    }

    private static bool OnTrimmedFace(IFace2 face,double[] m,double[] p,double[] q)
    {
        // 轮廓直线可能无界。两端及中间均需回落到本片修剪后的实体面。
        if(m.Length<13 || !(m[12]>0)) return false;
        foreach(var t in new[]{0d,.5,1d})
        {
            double Coord(int i)=>(p[i]+(q[i]-p[i])*t-m[9+i])/m[12];
            double Model(int j)=>m[j]*Coord(0)+m[j+1]*Coord(1)+m[j+2]*Coord(2);
            var x=Model(0); var y=Model(3); var z=Model(6);
            if(face.GetClosestPointOn(x,y,z) is not double[] {Length:>=3} hit ||
                !(Math.Abs(hit[0]-x)<=DrawingAnnotationRules.StationTolerance &&
                  Math.Abs(hit[1]-y)<=DrawingAnnotationRules.StationTolerance &&
                  Math.Abs(hit[2]-z)<=DrawingAnnotationRules.StationTolerance)) return false;
        }
        return true;
    }

    private ISilhouetteEdge PickSilhouette(IView v,double x,double y)
    {
        // 避免按屏幕射线拾取。只接受本视图的真实轮廓对象。
        if (!document.Extension.SelectByID2("","SILHOUETTE",x,y,0,false,0,null,0)) return null;
        if (document.SelectionManager is not ISelectionMgr sel ||
            sel.GetSelectedObject6(1,-1) is not ISilhouetteEdge edge ||
            edge.GetView()?.GetName2()!=v.GetName2()) return null;
        return edge;
    }

    private bool SelectInView(IView view,object obj,bool append)
    {
        if(obj is ICenterLine rowLine) return rowLine.GetAnnotation() is IAnnotation a && a.Select3(append,null);
        if(obj is MarkPick markPick) return SelectMark(markPick,append);
        if(obj is PitchPick ring)
        {
            var select=(SelectData)((ISelectionMgr)document.SelectionManager).CreateSelectData();
            select.View=(View)view;
            return ring.Segment.Select4(append,select);
        }
        if (obj is not OutlinePick pick) return view.SelectEntity(obj,append);
        var data=(SelectData)((ISelectionMgr)document.SelectionManager).CreateSelectData();
        data.View=(View)view;
        data.X=pick.X;
        data.Y=pick.Y;
        try { return pick.Edge.Select2(append,data); }
        catch(COMException error)
        {
            RecordNativeAnnotation("临时轮廓选取",view,error);
            return false;
        }
    }

    private bool TryConeLeader(ViewGeometry g,ProjectedEdge edge,string feature,double length,double angle)
    {
        if(((OutlinePick)edge.Entity).Owner!=feature ||
            !DrawingAnnotationRules.ConeGenerator(edge.Dx/g.Scale,edge.Dy/g.Scale,(edge.End[2]-edge.Start[2])/g.Scale,angle) ||
            Is45Degrees(angle) && !EquivalentValue(edge.Dx/g.Scale,length)) return false;
        if(document.SelectionManager is not ISelectionMgr selected || selected.GetSelectedObjectCount2(-1)!=1 ||
            selected.GetSelectedObject6(1,-1) is not ISilhouetteEdge chosen ||
            !Equals(chosen.GetFace(),((OutlinePick)edge.Entity).Edge.GetFace())) return false;
        var leader=ChamferLeader(g,edge);
        if(!leader.Valid) return false;
        // 圆边在纵向投影为直线。核实所属锥面和母线端点，再作为第二条原生参照边。
        var known=new HashSet<string>(StringComparer.OrdinalIgnoreCase){feature};
        foreach(var rim in g.Rims.Concat(g.EndArcs))
        {
            if(!AxialProjection(g.View,rim.Axis,out var h,out var center)) continue;
            bool Joined(double[] p)=>Close(p[h?0:1],Coordinate(rim,h)) &&
                Close(Math.Abs(p[h?1:0]-center),rim.Diameter*g.Scale/2);
            if(!(Joined(edge.Start)||Joined(edge.End)) || ChamferOwner(rim.Entity,known)==null) continue;
            var reference=new ProjectedEdge(rim.Entity,edge.Start,edge.End);
            return MakeChamfer(g,edge,reference,length,leader:leader,selected:true,expectedAngle:angle);
        }
        return false;
    }

    // 每个投影的同一倒角只尝试一次。只在重新选取时检查原生对象，
    // 不读取不稳定的轮廓端点，不跨尺寸插入持有句柄。
    private readonly HashSet<string> triedCones=new(StringComparer.OrdinalIgnoreCase);
    private bool failedContourPick;
    private bool ConeLeader(ViewGeometry[] views,string feature,double length,double angle)
    {
        if(ChamferSession==null || document is not IDrawingDoc drawing || views.Length==0 || length<=0) return false;
        if(!DrawingAnnotationRules.AllowConePick(angle,failedContourPick,triedCones.Contains(feature))) return false;
        var part=views[0].View.ReferencedDocument as IPartDoc;
        var source=part?.FeatureByName(feature) as IFeature;
        List<(double[] Small,double[] Large,bool Whole)> rims;
        try { rims=ConeRims(source); }
        catch(COMException ex)
        {
            RecordNativeAnnotation("倒角圆边",views[0].View,ex);
            return false;
        }
        if(rims.Count==0) return false;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var owners=new HashSet<string>(StringComparer.OrdinalIgnoreCase){feature};
            var candidates=views.Select(g=>(View:g,Matrix:g.View.ModelToViewTransform?.ArrayData as double[]))
                .Select(c=>(c.View,Axial:rims.Where(r=>DrawingAnnotationRules.AxialProjection(r.Small,c.Matrix,out _,out _) &&
                    DrawingAnnotationRules.ConeLegMatches(r.Large[6]-r.Small[6],Math.Abs(AxisDistance(r.Small,r.Large)),angle,length)).ToList()))
                .Where(c=>c.Axial.Count!=0 && c.View.Rims.Concat(c.View.EndArcs).Any(r=>ChamferOwner(r.Entity,owners)!=null));
            foreach(var (g,axial) in candidates)
            {
                stop.ThrowIfCancellationRequested();
                var name=g.View.GetName2();
                using var ready=OpenOutlineCanvas();
                if(ready==null) return false;
                var previous=(drawing.ActiveDrawingView as IView)?.GetName2() ??
                    (drawing.GetCurrentSheet() as ISheet)?.GetName();
                if(string.IsNullOrEmpty(previous)) continue;
                ReportStage?.Invoke("正在核对倒角中点 · "+feature+" · "+name);
                stop.ThrowIfCancellationRequested();
                var started=clock.ElapsedMilliseconds;
                try
                {
                    if(previous!=name && !drawing.ActivateView(name)) continue;
                    stop.ThrowIfCancellationRequested();
                    // 不跨视图重试。上一次试建失败后，其他视图的临时轮廓也可能已经失效。
                    triedCones.Add(feature);
                    PluginDiagnosticLog.Record("C31 倒角",feature+" · "+name+" · 单投影核对");
                    return PickCone(g,feature,length,angle,axial);
                }
                finally
                {
                    if(previous!=name) drawing.ActivateView(previous);
                    PluginDiagnosticLog.Record("C29 中点选取",feature+" · "+name+" · 用时 "+(clock.ElapsedMilliseconds-started));
                }
            }
            return false;
        }
        finally
        {
            PluginDiagnosticLog.Record("工程图轮廓定点",feature+" · 锥面 "+rims.Count+" · 用时 "+clock.ElapsedMilliseconds);
        }
    }

    private IDisposable OpenOutlineCanvas()
    {
        var session=ChamferSession;
        if(session==null || document.ActiveView is not IModelView canvas) return null;
        var scope=session.BeginPick(document,nonInteractive:true);
        if(scope==null) return null;
        try
        {
            if(canvas.EnableGraphicsUpdate) return scope;
            canvas.EnableGraphicsUpdate=true;
            try { document.GraphicsRedraw2(); }
            catch { canvas.EnableGraphicsUpdate=false; throw; }
            return new OutlineCanvas(session,document,canvas,scope);
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    private sealed class OutlineCanvas : IDisposable
    {
        private readonly DrawingIndependentSession session;
        private readonly IModelDoc2 draft;
        private readonly IModelView canvas;
        private readonly IDisposable scope;
        internal OutlineCanvas(DrawingIndependentSession session,IModelDoc2 draft,IModelView canvas,IDisposable scope)
        {
            this.session=session; this.draft=draft; this.canvas=canvas; this.scope=scope;
        }
        public void Dispose()
        {
            try
            {
                if(!ReferenceEquals(session.Application.IActiveDoc2,draft) || !ReferenceEquals(draft.ActiveView,canvas))
                    throw new DrawingToolException("轮廓选取期间工程图窗口发生变化，已停止本次草稿。");
                canvas.EnableGraphicsUpdate=false;
            }
            finally { scope.Dispose(); }
        }
    }

    private readonly Dictionary<(IView View,int Axis),(double Low,double High,string Name)> confirmedCrowns=new();

    // D190 由真实旋转体轮廓确定远端。只沿圆柱轴量取，不用中心到端面的距离替代总长。
    private bool CrownedOverall(ViewGeometry g,double[] matrix,int axis,double low,double high,double station,Anchor[] anchors)
    {
        if(failedContourPick) return false;
        var key=(g.View,axis);
        if(confirmedCrowns.TryGetValue(key,out var proof) && !string.IsNullOrEmpty(proof.Name) &&
            DrawingAnnotationRules.SameLinearExtent(proof.Low,proof.High,low,high,DrawingAnnotationRules.StationTolerance*g.Scale))
        {
            if(Dimensions(g.View).Any(d=>d.GetNameForSelection()==proof.Name && !d.GetOverride() &&
                Math.Abs(ReadValue(d)-(high-low)/g.Scale)<=DrawingAnnotationRules.StationTolerance &&
                d.GetAnnotation() is IAnnotation note && !note.IsDangling() && note.GetAttachedEntityCount3()==2 &&
                note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)) return true;
            confirmedCrowns.Remove(key);
        }
        if(g.ProbedEnds.Contains((axis,station))) return false;
        var horizontal=axis==0;
        var sign=station==high?1:-1;
        var opposite=sign==1?low:high;
        var tol=DrawingAnnotationRules.StationTolerance*g.Scale;
        var endpoints=anchors.Where(p=>Math.Abs(Coordinate(p,horizontal)-opposite)<=tol &&
            (p.Entity is IVertex || p.Entity is IEdge)).OrderBy(p=>p.Axis==null?0:1)
            .GroupBy(p=>p.Entity is IVertex).Select(t=>t.First()).ToArray();
        if(endpoints.Length==0) return false;
        var x=horizontal ? g.Bounds.X : g.Bounds.Left-Offset;
        var y=horizontal ? g.Bounds.Top+Offset : g.Bounds.Y;
        if(!CanPlace(x,y)) return false;
        using var ready=OpenOutlineCanvas();
        if(ChamferSession!=null && ready==null) return false;
        PluginDiagnosticLog.Record("D190 圆顶选取",g.View.GetName2());
        var kind=horizontal?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension;
        var length=(high-low)/g.Scale;
        foreach(var component in (g.View.GetVisibleComponents() as object[] ?? Array.Empty<object>()).OfType<Component2>())
        {
            stop.ThrowIfCancellationRequested();
            if(g.View.GetVisibleEntities2(component,(int)swViewEntityType_e.swViewEntityType_SilhouetteEdge) is not object[] list ||
                list.Length>EntityLimit) continue;
            foreach(var edge in list.OfType<ISilhouetteEdge>())
            {
                if(edge.GetCurve() is not ICurve curve || !curve.IsCircle() ||
                    curve.CircleParams is not double[] c || c.Length<7 ||
                    !DrawingAnnotationRules.TrueShape(Math.Abs(c[3]*matrix[2]+c[4]*matrix[5]+c[5]*matrix[8])) ||
                    DrawingAnnotationRules.ProjectPoint(c,matrix) is not double[] center ||
                    !DrawingAnnotationRules.CrownContact(center[axis],c[6]*g.Scale,station,sign,tol) ||
                    !g.Rims.Concat(g.EndArcs).Any(r=>Close(Coordinate(r,!horizontal),center[1-axis]) &&
                        AxialProjection(g.View,r.Axis,out var h,out _) && horizontal==h)) continue;
                var pick=new OutlinePick{Edge=edge,X=horizontal?station:center[0],Y=horizontal?center[1]:station};
                // 平面先选。SW 的内部端点顺序可能与选取顺序相反，圆心也可能越过基准端面。
                var endpoint=endpoints[0].Entity;
                if(endpoint is IEdge e && e.GetStartVertex() is IVertex vertex &&
                    vertex.GetPoint() is double[] xyz && DrawingAnnotationRules.ProjectPoint(xyz,matrix) is double[] projected &&
                    Math.Abs(projected[axis]-opposite)<=tol) endpoint=vertex;
                void SetTangent(IDisplayDimension d)
                {
                    var native=d.GetDimension2(0);
                    if(native==null) return;
                    PluginDiagnosticLog.Record("D190 初值","原生 "+Millimetres(native.SystemValue)+" · 端点 "+
                        native.GetArcEndCondition(1)+"/"+native.GetArcEndCondition(2));
                    if(Math.Abs(native.SystemValue-length)<=DrawingAnnotationRules.StationTolerance) return;
                    var far=(int)swArcEndCondition_e.swArcEndConditionMax;
                    var near=(int)swArcEndCondition_e.swArcEndConditionMin;
                    var order=DrawingAnnotationRules.CrownBeyondCenter(center[axis],opposite,station)
                        ? new[]{far,near} : new[]{near,far};
                    for(var n=1;n<=2;n++)
                    {
                        var original=native.GetArcEndCondition(n);
                        if(original<=(int)swArcEndCondition_e.swArcEndConditionNone) continue;
                        foreach(var condition in order)
                        {
                            if(native.SetArcEndCondition(n,condition)!=0) continue;
                            var value=native.SystemValue;
                            PluginDiagnosticLog.Record("D190 切点","端 "+n+" · 条件 "+condition+" · 实测 "+Millimetres(value));
                            if(Math.Abs(value-length)<=DrawingAnnotationRules.StationTolerance) return;
                        }
                        native.SetArcEndCondition(n,original);
                    }
                }
                bool Measure(object start,object end)=>TryCreate(g,start,end,length,kind,
                    ()=> (horizontal ? document.AddHorizontalDimension2(x,y,0) : document.AddVerticalDimension2(x,y,0)) as IDisplayDimension,
                    accepted:d=>confirmedCrowns[key]=(low,high,d.GetNameForSelection()),prepare:SetTangent,verify:d=>!d.GetOverride() && d.GetAnnotation() is IAnnotation a && a.GetAttachedEntityCount3()==2 &&
                        Math.Abs(ReadValue(d)-length)<=DrawingAnnotationRules.StationTolerance);
                var ok=Measure(endpoint,pick);
                if(!ok)
                {
                    // 丢弃旧轮廓，在真实切点重新拾取并确认同一圆弧，反向试选端面边。
                    document.ClearSelection2(true);
                    var fresh=PickSilhouette(g.View,pick.X,pick.Y);
                    if(fresh?.GetCurve() is ICurve other && other.IsCircle() &&
                        other.CircleParams is double[] round && DrawingAnnotationRules.SameOpening(round,c))
                        ok=Measure(new OutlinePick{Edge=fresh,X=pick.X,Y=pick.Y},endpoints[0].Entity);
                    document.ClearSelection2(true);
                }
                PluginDiagnosticLog.Record("D190 圆顶",g.View.GetName2()+" · 远端总长 "+Millimetres(length)+" · 关联 "+ok);
                return ok;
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
                    prepare:FurthestEnds,verify:d=>d.GetAnnotation() is IAnnotation a && a.GetAttachedEntityCount3()==2 &&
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
        var circles=g.Circles.Concat(g.Arcs.Where(a=>a.FaceOn && !RoundedEnd(g,a)).Select(a=>a.Rim)).Where(a=>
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
