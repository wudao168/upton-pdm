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
    // 轮廓边属于当前视图。只在本次选择时解析，不能在重建或保存后重用原生轮廓句柄。
    private sealed class OutlinePick
    {
        internal ISilhouetteEdge Edge;
        internal double X,Y;
        internal ConeSelection Cone;
        internal bool NeedsBoundRim;
    }

    // 完整锥面直接核对两端圆。截断锥面只在本面参数范围内取样，
    // 不调用整幅视图的轮廓枚举。样点不能用作标注的几何引用。
    private static (double[] Small,double[] Large,bool Whole,bool Inner) ConeFaceRims(IFace2 face)
    {
        if(face?.GetSurface() is not ISurface surface || !surface.IsCone()) return default;
        var rims=CircleEdges(face,false).OrderBy(t=>t.Circle[6]).ToArray();
        var inner=face.FaceInSurfaceSense();
        if(rims.Length>=2 && SameAxis(rims[0].Circle,rims[rims.Length-1].Circle) &&
            rims[0].Circle[6]>0 && rims[rims.Length-1].Circle[6]-rims[0].Circle[6]>DrawingAnnotationRules.StationTolerance)
        {
            // The periodic seam can be a third edge even when both ends are full circles.
            var whole=rims.Length==2 && face.GetEdgeCount()<=3 &&
                rims.All(t=>t.Edge.GetCurveParams3() is ICurveParamData range &&
                    DrawingAnnotationRules.WholeConeRim(range.UMaxValue-range.UMinValue));
            return (rims[0].Circle,rims[rims.Length-1].Circle,whole,inner);
        }
        if(face.GetUVBounds() is not double[] uv || uv.Length<4 || surface.ConeParams2 is not double[] cone) return default;
        double[] Ring(double fraction)=>DrawingAnnotationRules.ConeProbeRing(cone,
            surface.Evaluate(uv[0]+fraction*(uv[1]-uv[0]),uv[2]+fraction*(uv[3]-uv[2]),0,0) as double[]);
        // 取整个轴向区间。两处内部样本只覆盖半条母线，不能与完整设计边长比较。
        var a=Ring(0);
        var b=Ring(1);
        if(a==null || b==null || Math.Abs(a[6]-b[6])<=DrawingAnnotationRules.StationTolerance) return default;
        return a[6]<b[6]?(a,b,false,inner):(b,a,false,inner);
    }

    // 可见剪影按零件面筛选。只解析已知所属面的有限线段，避免原生整幅图形数据重算。
    private static IEnumerable<ProjectedEdge> FaceSilhouettes(IView view,IFace2 face,double[] matrix)
    {
        if(face==null || matrix==null) yield break;
        foreach(var (edge,owner) in VisibleSilhouetteFaces(view))
        {
            if(!Equals(owner,face) || edge.GetCurve() is not ICurve curve || !curve.IsLine() ||
                edge.GetStartPoint()?.ArrayData is not double[] {Length:>=3} a ||
                edge.GetEndPoint()?.ArrayData is not double[] {Length:>=3} b ||
                Rules.ProjectPoint(a,matrix) is not double[] first ||
                Rules.ProjectPoint(b,matrix) is not double[] last) continue;
            yield return new ProjectedEdge(edge,first,last);
        }
    }

    private sealed class ConeTarget
    {
        internal IFace2 Face;
        internal ConeSelection Cone;
        internal double[] Start,End;
        internal double X,Y;
        internal ProjectedEdge Reference;
    }

    // 先从已核实的模型面和投影端点找第二引用。没有合法组合时无需激活图面或枚举临时剪影。
    // 同一锥面被分割时实际剪影可能属于另一片，保留按实际归属面复核的路径。
    private IEnumerable<ConeTarget> ConeTargets(ViewGeometry g,string feature,double[] m,
        (IFace2 Face,double[] Small,double[] Large,bool Whole,bool Inner)[] rims,bool completeStation,
        HashSet<(double X,double Y,object Reference)> attempted)
    {
        foreach(var (source,a,b,_,inner) in rims)
        {
            stop.ThrowIfCancellationRequested();
            var p=Rules.ProjectPoint(a,m);
            var q=Rules.ProjectPoint(b,m);
            if(p==null || q==null) continue;
            var split=rims.Any(r=>!Equals(r.Face,source) && r.Inner==inner &&
                Rules.SameOpening(r.Small,a) && Rules.SameOpening(r.Large,b));
            foreach(var sign in new[]{-1,1})
            {
                if(!Rules.ConeSideProjection(p,q,a[6],b[6],g.Scale,sign,EntityTolerance,
                    out var start,out var end)) continue;
                var x=(start[0]+end[0])/2;
                var y=(start[1]+end[1])/2;
                if(!g.Bounds.Contains(x,y)) continue;
                // 一次只创建一个原生标注。重试重新解析排除上次引用的首个组合。
                var reference=ConeReferences(g,new ProjectedEdge(null,start,end),source,m,a)
                    .FirstOrDefault(r=>!attempted.Contains((x,y,r.Entity)));
                if(reference.Entity==null && !split) continue;
                yield return new ConeTarget{Face=source,Cone=new ConeSelection(feature,a,b,sign,inner,completeStation),
                    X=x,Y=y,Start=start,End=end,Reference=reference};
            }
        }
    }

    private (bool Made,bool Attempted) PickCone(ViewGeometry g,string feature,double length,double angle,
        ConeTarget[] targets,double[] m,HashSet<(double X,double Y,object Reference)> attempted)
    {
        var v=g.View;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        var silhouettes=VisibleSilhouetteFaces(v).ToArray();
        var projected=clock.ElapsedMilliseconds;
        var plans=new List<(OutlinePick Pick,ProjectedEdge Slope,IFace2 ReferenceFace,bool Direct,
            (bool Valid,double X,double Y,double Score) Leader,ProjectedEdge Reference)>();
        stop.ThrowIfCancellationRequested();
        int matches=0,confirmed=0,references=0,selections=0;
        foreach(var target in targets)
        {
            var start=target.Start;
            var end=target.End;
            var source=target.Face;
            var slope=new ProjectedEdge(null,start,end);
            foreach(var (edge,face) in silhouettes)
            {
                stop.ThrowIfCancellationRequested();
                // 必须能核实剪影归属面、实体端点和可见斜边。无法绑定的剪影交给已有的其他投影或内部诊断。
                var same=Equals(face,source);
                if(!same && !SameConeFace(face,target.Cone)) continue;
                matches++;
                if(!SameNativeChamferSilhouette(edge,slope,m,g.Scale)) continue;
                confirmed++;
                var pick=new OutlinePick{Edge=edge,X=target.X,Y=target.Y,Cone=target.Cone,NeedsBoundRim=!same};
                var hit=new ProjectedEdge(pick,start,end);
                var available=same ? target.Reference :
                    ConeReferences(g,hit,face,m,target.Cone.Small).FirstOrDefault(r=>!attempted.Contains((pick.X,pick.Y,r.Entity)));
                if(available.Entity==null) continue;
                references++;
                var leader=ChamferLeader(g,hit);
                if(leader.Valid) plans.Add((pick,hit,face,same,leader,available));
            }
        }
        var planned=clock.ElapsedMilliseconds;
        string Timing()=>" · 轮廓读取 "+projected+" 毫秒 · 落位核实 "+(planned-projected)+
            " 毫秒 · 选取及创建 "+(clock.ElapsedMilliseconds-planned)+" 毫秒";
        if(document.SelectionManager is not ISelectionMgr selection) return default;
        foreach(var plan in plans.OrderByDescending(p=>p.Direct).ThenBy(p=>p.Leader.Score))
        {
            var pick=plan.Pick;
            var original=pick.Edge;
            try
            {
                document.ClearSelection2(true);
                if(!SelectInView(v,pick,false) ||
                    selection.GetSelectedObjectCount2(-1)!=1 ||
                    selection.GetSelectedObject6(1,-1) is not ISilhouetteEdge chosen ||
                    !Equals((selection.GetSelectedObjectsDrawingView2(1,-1) as IView)??chosen.GetView(),v) ||
                    !Equals(chosen,original) && (!Equals(chosen.GetFace(),plan.ReferenceFace) ||
                        !SameNativeChamferSilhouette(chosen,plan.Slope,m,g.Scale))) continue;
                var reference=plan.Reference;
                selections++;
                pick.Edge=chosen;
                stop.ThrowIfCancellationRequested();
                attempted.Add((pick.X,pick.Y,reference.Entity));
                var ok=MakeChamfer(g,plan.Slope,reference,length,leader:plan.Leader,selected:true,expectedAngle:angle);
                PluginDiagnosticLog.Record("C30 母线",feature+" · "+v.GetName2()+" · 原生倒角 "+ok+Timing());
                return (ok,true);
            }
            finally { document.ClearSelection2(true); }
        }
        PluginDiagnosticLog.Record("C30 母线",feature+" · 有归属面的剪影 "+silhouettes.Length+" · 同面 "+matches+
            " · 实体核实 "+confirmed+" · 可落位 "+plans.Count+" · 可用引用 "+references+" · 原生选取 "+selections+Timing());
        return default;
    }

    // 当前实例优先使用可选择的真实斜边，避免原生图形线程临时展开剪影。
    private (bool Made,bool Attempted) PickConeFromEdges(ViewGeometry g,double length,double angle,
        ConeTarget[] targets,HashSet<(double X,double Y,object Reference)> attempted)
    {
        var plans=from target in targets
            where target.Reference.Entity!=null
            from edge in g.Lines
            where edge.Entity is IEdge &&
                Rules.SameSegment(edge.Start,edge.End,target.Start,target.End,Rules.StationTolerance*g.Scale) &&
                AdjacentFaces(edge.Entity).Contains(target.Face)
            let leader=ChamferLeader(g,edge)
            where leader.Valid
            orderby leader.Score
            select (target,edge,leader);
        foreach(var (target,edge,leader) in plans)
        {
            stop.ThrowIfCancellationRequested();
            if(!attempted.Add((target.X,target.Y,target.Reference.Entity))) continue;
            var ok=MakeChamfer(g,edge,target.Reference,length,leader:leader,expectedAngle:angle,accepted:d=>
            {
                var id=d.GetNameForSelection();
                if(!string.IsNullOrEmpty(id)) generatedConeChamfers[(g.View.GetName2(),id)]=target.Cone;
            });
            return (ok,true);
        }
        return default;
    }

    private static IEnumerable<(ISilhouetteEdge Edge,IFace2 Face)> VisibleSilhouetteFaces(IView view)
    {
        var remaining=EntityLimit;
        var type=(int)swViewEntityType_e.swViewEntityType_SilhouetteEdge;
        foreach(var component in (view.GetVisibleComponents() as object[]??Array.Empty<object>()).OfType<Component2>())
        {
            var count=view.GetVisibleEntityCount2(component,type);
            if(count<=0) continue;
            if(count>remaining) yield break;
            if(view.GetVisibleEntities2(component,type) is not object[] edges || edges.Length!=count) continue;
            remaining-=edges.Length;
            foreach(var edge in edges.OfType<ISilhouetteEdge>())
                if(edge.GetFace() is IFace2 face) yield return (edge,face);
        }
    }

    private static bool SameNativeChamferSilhouette(ISilhouetteEdge edge,ProjectedEdge slope,double[] frame,double scale)
    {
        if(edge.GetCurve() is not ICurve curve || !curve.IsLine() ||
            edge.GetStartPoint()?.ArrayData is not double[] {Length:>=3} a ||
            edge.GetEndPoint()?.ArrayData is not double[] {Length:>=3} b) return false;
        var tolerance=Rules.StationTolerance*scale;
        return Rules.SameSegment(slope.Start,slope.End,a,b,tolerance) ||
            Rules.ProjectPoint(a,frame) is double[] p && Rules.ProjectPoint(b,frame) is double[] q &&
            Rules.SameSegment(slope.Start,slope.End,p,q,tolerance);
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
        catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
        {
            RecordNativeAnnotation("临时轮廓选取",view,error);
            return false;
        }
    }

    private IEnumerable<ProjectedEdge> ConeReferences(ViewGeometry g,ProjectedEdge edge,IFace2 face,double[] matrix,double[] axis)
    {
        HashSet<object> boundary=null;
        var seen=new HashSet<object>();
        bool OnFace(object entity)
        {
            boundary??=new HashSet<object>((face.GetEdges() as object[]??Array.Empty<object>()).OfType<IEdge>());
            return boundary.Contains(entity) || AdjacentFaces(entity).Contains(face);
        }
        // 核实同一锥面和母线端点。截断锥面也可用相接的真实垂直于轴的边作为第二引用。
        foreach(var rim in g.Rims.Concat(g.EndArcs).Concat(g.Arcs.Select(a=>a.Rim)))
        {
            if(!Rules.AxialProjection(rim.Axis,matrix,out var h,out var center)) continue;
            bool Joined(double[] p)=>Close(p[h?0:1],Coordinate(rim,h)) &&
                Close(Math.Abs(p[h?1:0]-center),rim.Diameter*g.Scale/2);
            if((Joined(edge.Start)||Joined(edge.End)) && !seen.Contains(rim.Entity) && OnFace(rim.Entity) && seen.Add(rim.Entity))
                yield return new ProjectedEdge(rim.Entity,edge.Start,edge.End);
        }
        if(!Rules.AxialProjection(axis,matrix,out var axial,out _)) yield break;
        foreach(var line in g.Lines)
            if(line.Aligned(!axial) && SharedChamferEnd(edge,line,g.Scale) &&
                !seen.Contains(line.Entity) && OnFace(line.Entity) && seen.Add(line.Entity)) yield return line;
        // An end circle can be drawn edge-on under another rim. Match its two actual projected extent points.
        foreach(var (ring,circle) in CircleEdges(face,false))
        {
            if(seen.Contains(ring) || !SameAxis(circle,axis) ||
                DrawingAnnotationRules.ProjectPoint(circle,matrix) is not double[] center) continue;
            var along=axial?0:1;
            var across=1-along;
            bool AtRim(double[] p)=>Close(p[along],center[along]) &&
                Close(Math.Abs(p[across]-center[across]),circle[6]*g.Scale);
            if(AtRim(edge.Start) || AtRim(edge.End)) yield return new ProjectedEdge(ring,edge.Start,edge.End);
        }
    }

    // 每个特征在一个投影仅尝试有限的真实参照组合。其他特征独立核对。
    private readonly HashSet<(string Feature,IView View)> triedCones=new();
    private const int ConeAttemptsPerView=2;
    private bool ConeLeader(ViewGeometry[] views,string feature,double length,double angle)
    {
        if(!DrawingAnnotationRules.AllowConePick(angle,audit!=null,false) ||
            document is not IDrawingDoc || views.Length==0 || length<=0 ||
            views.All(g=>triedCones.Contains((feature,g.View)))) return false;
        var part=views[0].View.ReferencedDocument as IPartDoc;
        var source=part?.FeatureByName(feature) as IFeature;
        (IFace2 Face,double[] Small,double[] Large,bool Whole,bool Inner)[] rims;
        object[] faces;
        try
        {
            faces=source?.GetFaces() as object[]??Array.Empty<object>();
            rims=faces.OfType<IFace2>().Select(face=>(face,Profile:ConeFaceRims(face)))
                .Where(r=>r.Profile.Small!=null)
                .Select(r=>(r.face,r.Profile.Small,r.Profile.Large,r.Profile.Whole,r.Profile.Inner)).ToArray();
        }
        catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
        {
            RecordNativeAnnotation("倒角圆边",views[0].View,ex);
            return false;
        }
        if(rims.Length==0) return false;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var first=rims[0];
            // 铣平把同一回转加工面截成几片时，只有全部面处于相同轴向站位和半径才合注。
            var completeStation=faces.Length==rims.Length &&
                rims.All(r=>r.Inner==first.Inner && DrawingAnnotationRules.SameOpening(r.Small,first.Small) &&
                    DrawingAnnotationRules.SameOpening(r.Large,first.Large));
            var candidates=views.Where(g=>!triedCones.Contains((feature,g.View)))
                .Select(g=>(View:g,Matrix:g.View.ModelToViewTransform?.ArrayData as double[]))
                .Select(c=>(c.View,Axial:rims.Where(r=>DrawingAnnotationRules.AxialProjection(r.Small,c.Matrix,out _,out _) &&
                    DrawingAnnotationRules.ConeLegMatches(r.Large[6]-r.Small[6],Math.Abs(AxisDistance(r.Small,r.Large)),angle,length)).ToArray()))
                .Where(c=>c.Axial.Length!=0)
                .OrderByDescending(c=>c.View==layoutSide && first.Whole && !first.Inner &&
                    AxialProjection(c.View.View,first.Small,out var horizontal,out _) &&
                    c.View.View.ModelToViewTransform?.ArrayData is double[] matrix &&
                    SolidExtent(c.View.View,matrix,horizontal?0:1,out var low,out var high) &&
                    Rules.ProjectPoint(first.Small,matrix) is double[] p &&
                    (Rules.DatumStation(p[horizontal?0:1],low,c.View.Scale) ||
                     Rules.DatumStation(p[horizontal?0:1],high,c.View.Scale)) &&
                    Math.Min(c.View.Bounds.Width,c.View.Bounds.Height)>first.Large[6]*2*c.View.Scale+Rules.ContactTolerance);
            foreach(var (g,axial) in candidates)
            {
                stop.ThrowIfCancellationRequested();
                var name=g.View.GetName2();
                ReportStage?.Invoke("正在核对倒角中点 · "+feature+" · "+name);
                stop.ThrowIfCancellationRequested();
                var started=clock.ElapsedMilliseconds;
                try
                {
                    triedCones.Add((feature,g.View));
                    var attempted=new HashSet<(double,double,object)>();
                    for(int attempt=0;attempt<ConeAttemptsPerView;attempt++)
                    {
                        stop.ThrowIfCancellationRequested();
                        if(!(g.Scale>0) || g.View.ModelToViewTransform?.ArrayData is not double[] m) break;
                        var targets=ConeTargets(g,feature,m,axial,completeStation,attempted).ToArray();
                        PluginDiagnosticLog.Record("C31 倒角",feature+" · "+name+" · 候选 "+targets.Length+
                            " · 累计 "+(clock.ElapsedMilliseconds-started)+" 毫秒");
                        if(targets.Length==0) break;
                        // SelectData.View 和第二实体的 SelectEntity 明确指定投影，实际选中视图仍逐项回读。
                        var result=PickConeFromEdges(g,length,angle,targets,attempted);
                        if(!result.Attempted && CanReadOutline)
                            result=PickCone(g,feature,length,angle,targets,m,attempted);
                        if(result.Made) return true;
                        if(!result.Attempted) break;
                    }
                }
                catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
                {
                    RecordNativeAnnotation("倒角轮廓核对",g.View,ex);
                }
                finally
                {
                    PluginDiagnosticLog.Record("C29 中点选取",feature+" · "+name+" · 用时 "+(clock.ElapsedMilliseconds-started));
                }
            }
            return false;
        }
        finally
        {
            PluginDiagnosticLog.Record("工程图轮廓定点",feature+" · 锥面 "+rims.Length+" · 用时 "+clock.ElapsedMilliseconds);
        }
    }

    private bool CanReadOutline=>audit==null && ChamferSession!=null;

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
                    throw new DrawingSessionException("轮廓选取期间工程图窗口发生变化，已停止本次草稿。");
                canvas.EnableGraphicsUpdate=false;
            }
            finally { scope.Dispose(); }
        }
    }

    private readonly Dictionary<(IView View,int Axis),(double Low,double High,string Name)> confirmedCrowns=new();

    // D190 由真实旋转体轮廓确定远端。只沿圆柱轴量取，不用中心到端面的距离替代总长。
    private bool CrownedOverall(ViewGeometry g,double[] matrix,int axis,double low,double high,double station,Anchor[] anchors)
    {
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
                    var native=DimensionParameter(d);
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
                    // 使用当前视图唯一的原生圆弧引用，反向试选端面边。
                    document.ClearSelection2(true);
                    var owner=edge.GetFace() as IFace2;
                    var current=VisibleSilhouetteFaces(g.View)
                        .Where(e=>owner!=null && Equals(e.Face,owner)).Select(e=>e.Edge)
                        .Where(e=>e.GetCurve() is ICurve other && other.IsCircle() &&
                            other.CircleParams is double[] round && DrawingAnnotationRules.SameOpening(round,c))
                        .Take(2).ToArray();
                    if(current.Length==1)
                        ok=Measure(new OutlinePick{Edge=current[0],X=pick.X,Y=pick.Y},endpoints[0].Entity);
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
