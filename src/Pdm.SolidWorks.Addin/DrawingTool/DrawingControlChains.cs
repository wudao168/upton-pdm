using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // D256 RD 是图纸参数名，并不等于设计指定的参考标注。
    internal static bool ReferenceOnly(IDisplayDimension d,DrawingReadback saved=null) =>
        d.ShowParenthesis || Rules.ReferenceDesignation(saved?.SelectionName(d)??d.GetNameForSelection()) ||
        Rules.ReferenceText(saved?.Prefix(d)??d.GetText(TextPrefix),
            saved?.Suffix(d)??d.GetText((int)swDimensionTextParts_e.swDimensionTextSuffix));

    // 不把来自模型的控制尺寸当作本次生成的普通分段或坐标替换候选。
    private bool ModelControl(IView view,IDisplayDimension d)
    {
        if(generatedLinear.Contains(d)) return false;
        var name=audit?.SelectionName(d)??d.GetNameForSelection();
        return Rules.ReadbackKey(name,view.GetName2(),out var model)!=null && model;
    }

    private readonly HashSet<IDisplayDimension> generatedLinear=new();
    private readonly HashSet<(string View,string Name)> originalReferences=new();

    internal void VerifyReferenceMarks(DrawingReadback page,List<string> findings)
    {
        if(originalReferences.Count==0) return;
        var pending=new HashSet<(string View,string Name)>(originalReferences);
        foreach(var v in page.Views)
        {
            var name=v.GetName2();
            if(!pending.Any(x=>x.View==name)) continue;
            foreach(var d in page.Dimensions(v))
            {
                var key=(name,page.SelectionName(d));
                if(pending.Contains(key) && page.Annotation(d) is IAnnotation a && !page.Dangling(a) &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !page.Overridden(d) &&
                    d.ShowDimensionValue && ReferenceOnly(d,page)) pending.Remove(key);
            }
        }
        foreach(var k in pending)
        {
            var issue=k.View+" · D256 "+k.Name+" 的原参考标注未能核实，请核对可见性及模型关联。";
            if(!findings.Contains(issue)) findings.Add(issue);
        }
    }

    // 两端必须是本视图实际引用的同一对象。相同纸面坐标不建立连接。
    private sealed class ControlLink
    {
        internal LinearSpan Span;
        internal object Low,High;
        internal double Value;
        internal bool Total,Protected;
    }

    private static bool AlternateRoute(Dictionary<object,List<ControlLink>> paths,ControlLink test,
        out double value,out int count)
    {
        var queue=new Queue<(object Node,double Distance,int Depth)>();
        var seen=new HashSet<object>{test.Low};
        queue.Enqueue((test.Low,0,0));
        while(queue.Count>0)
        {
            var at=queue.Dequeue();
            if(!paths.TryGetValue(at.Node,out var edges)) continue;
            foreach(var edge in edges)
            {
                var forward=Equals(edge.Low,at.Node);
                var next=forward?edge.High:edge.Low;
                if(!seen.Add(next)) continue;
                var distance=at.Distance+(forward?edge.Value:-edge.Value);
                if(Equals(next,test.High))
                {
                    value=distance;
                    count=at.Depth+1;
                    return true;
                }
                queue.Enqueue((next,distance,at.Depth+1));
            }
        }
        value=0;
        count=0;
        return false;
    }

    // 以实体端面为节点，边和顶点只是找回端面的途径。各视图方向统一到模型轴的正向。
    private void ReviewProjectedSegments(ViewGeometry[] views,IView main,List<string> findings)
    {
        if(main?.ReferencedDocument is not IModelDoc2 model || model is not IPartDoc || SeparateBodies(main)) return;
        var links=new List<(ControlLink Link,IView View,string Name,int Axis)>();
        var faces=new Dictionary<(object Entity,int Axis),IFace2>();
        IFace2 PlaneOf(object entity,int axis)
        {
            if(faces.TryGetValue((entity,axis),out var cached)) return cached;
            if(entity is IFace2 plane && plane.Normal is double[] {Length:3} normal && Math.Abs(normal[axis])>.999999 &&
                plane.GetSurface() is ISurface surface && surface.IsPlane()) return faces[(entity,axis)]=plane;
            var boundary=entity is IEdge edge?new[]{edge}:
                entity is IVertex v && v.GetEdges() is object[] edges?edges.OfType<IEdge>().ToArray():Array.Empty<IEdge>();
            var ends=boundary.SelectMany(e=>AdjacentFaces(e)).Distinct().Where(f=>f.Normal is double[] {Length:3} n &&
                Math.Abs(n[axis])>.999999 && f.GetSurface() is ISurface s && s.IsPlane()).Take(2).ToArray();
            return faces[(entity,axis)]=ends.Length==1?ends[0]:null;
        }
        foreach(var g in views.Where(g=>g!=null && !g.LinkedLocations && !Auxiliary(g.View) && !g.View.IsBroken() && !g.View.IsCropped()))
        {
            var v=g.View;
            if(!Equals(v.ReferencedDocument,model) || v.ReferencedConfiguration!=main.ReferencedConfiguration ||
                v.ModelToViewTransform?.ArrayData is not double[] {Length:>=13} m || !(g.Scale>0)) continue;
            var box=g.Bounds.Inset(g.Border);
            var tol=Rules.StationTolerance*g.Scale;
            var name=v.GetName2();
            var located=new Dictionary<(bool Horizontal,object First,object Last),LinearSpan>();
            foreach(var s in ReadLinearSpans(v,audit?.Dimensions(v)??Dimensions(v).ToArray()))
            {
                var d=s.Dimension;
                if(s.ChainAnchor!=null || IsOrdinate(d) || s.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    !d.ShowDimensionValue || (audit?.Dangling(s.Annotation)??s.Annotation.IsDangling()) ||
                    (audit?.Overridden(d)??d.GetOverride()) || (audit?.Callout(d)??d.IsHoleCallout()) ||
                    ReferenceOnly(d,audit) || Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix)) ||
                    (audit?.Attached(s.Annotation)??s.Annotation.GetAttachedEntities3() as object[]) is not {Length:2} refs ||
                    refs.Any(e=>e is not (IEdge or IVertex or IFace2))) continue;
                int i=s.Horizontal?0:1, direction=Rules.ViewAxis(m,i),axis=Math.Abs(direction)-1;
                if(axis<0) continue;
                // 孔心至基准的定位未必有两个端面。共用实体、方向、界线及读数时才去掉同一视图内的普通副本。
                if(!Equals(refs[0],refs[1]) && refs.Any(e=>e is IEdge) && s.CapturedSpan>0)
                {
                    var first=(s.Horizontal,refs[0],refs[1]);
                    if(!located.TryGetValue(first,out var prior) &&
                        !located.TryGetValue((s.Horizontal,refs[1],refs[0]),out prior)) located[first]=s;
                    else if(!Equals(prior.Dimension,d) && Rules.SameLinearExtent(prior.Start,prior.End,s.Start,s.End,tol) &&
                        EquivalentValue(prior.CapturedSpan,s.CapturedSpan) &&
                        EquivalentValue(s.CapturedSpan,(s.End-s.Start)/g.Scale) &&
                        PlainLinearCandidate(prior.Dimension) && PlainLinearCandidate(d))
                    {
                        if(audit==null && !ModelControl(v,d) && !wallDimensions.Contains(d) && !toleranceLabels.Contains(d) &&
                            !retainedSpans.Any(r=>r.View==name && r.Dimension==d.GetNameForSelection()) &&
                            !movedShoulders.Any(t=>t.Target==d.GetNameForSelection()) &&
                            prior.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                        {
                            HideDimension(d);
                            if(s.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                        }
                        findings.Add(name+" · D259 同一对实体的定位尺寸 "+Millimetres(s.CapturedSpan)+" 重复，请核对设计要求。");
                    }
                }
                var p=PlaneOf(refs[0],axis); var q=PlaneOf(refs[1],axis);
                if(p==null || q==null || Equals(p,q) || !Equals(p.GetBody(),q.GetBody()) ||
                    (p.GetSurface() as ISurface)?.PlaneParams is not double[] {Length:>=6} a ||
                    (q.GetSurface() as ISurface)?.PlaneParams is not double[] {Length:>=6} b ||
                    Rules.ProjectPoint(a.Skip(3).Take(3).ToArray(),m) is not double[] u ||
                    Rules.ProjectPoint(b.Skip(3).Take(3).ToArray(),m) is not double[] w ||
                    !Rules.SameLinearExtent(Math.Min(u[i],w[i]),Math.Max(u[i],w[i]),s.Start,s.End,tol)) continue;
                var size=Math.Abs(a[axis+3]-b[axis+3]);
                if(!EquivalentValue(audit?.ProjectionSpan(d)??ReadValue(d),size)) continue;
                bool total=Rules.SameLinearExtent(s.Start,s.End,s.Horizontal?box.Left:box.Bottom,s.Horizontal?box.Right:box.Top,tol);
                var key=audit?.SelectionName(d)??d.GetNameForSelection();
                bool protect=ChainControl(s) || Rules.PreserveChainControl(key) || wallDimensions.Contains(d) || toleranceLabels.Contains(d) ||
                    repairedStations.Contains(key) ||
                    movedShoulders.Any(t=>t.Target==key) ||
                    retainedSpans.Any(r=>r.View==name && r.Dimension==key) ||
                    featureSpans.TryGetValue(v,out var required) && required.Any(r=>r.Horizontal==s.Horizontal &&
                        Rules.SameLinearExtent(r.Low,r.High,s.Start,s.End,tol));
                links.Add((new ControlLink{Span=s,Low=a[axis+3]<b[axis+3]?p:q,High=a[axis+3]<b[axis+3]?q:p,
                    Value=size,Total=total,Protected=protect},v,name,axis));
            }
        }
        foreach(var group in links.GroupBy(t=>t.Axis))
        {
            var paths=new Dictionary<object,List<ControlLink>>();
            // 独立控制先入图，再保总长、局部槽宽和长基准段。等端面等长度时优先主视。
            foreach(var t in group.OrderByDescending(t=>t.Link.Protected).ThenByDescending(t=>t.Link.Total)
                .ThenByDescending(t=>localShoulderLengths.Contains(t.Link.Span.Dimension))
                .ThenByDescending(t=>t.Link.Value).ThenByDescending(t=>t.View==main)
                .ThenByDescending(t=>audit==null && repairedStations.Contains(t.Link.Span.Dimension.GetNameForSelection())))
            {
                var link=t.Link;
                if(AlternateRoute(paths,link,out var sum,out var count))
                {
                    var issue=t.Name+" · D259 "+Millimetres(link.Value)+(count==1?" 与同端面尺寸重复。":" 可由同一实体的控制尺寸确定。");
                    if(audit!=null || link.Protected || !EquivalentValue(sum,link.Value)) findings.Add(issue+"请核对独立公差和设计控制。");
                    else
                    {
                        HideRedundantDimension(link.Span.Dimension);
                        if(link.Span.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden) findings.Add(issue);
                    }
                    continue;
                }
                foreach(var node in new[]{link.Low,link.High})
                {
                    if(!paths.TryGetValue(node,out var set)) paths[node]=set=new();
                    set.Add(link);
                }
            }
        }
    }

    // D257～D259 按同一正投影、同一实体、同一方向保留控制路径。
    // 已确认的坐标组由 D215～D227 逐站核对，不把坐标读数当普通分段。
    private void ReviewControlChain(IView view,bool horizontal,IEnumerable<LinearSpan> source,
        double low,double high,double[] matrix,List<string> findings)
    {
        var spans=source.Where(s=>s.Horizontal==horizontal).ToArray();
        if(spans.Length<2 || matrix==null || matrix.Length<13 || !(high>low)) return;
        var axis=horizontal?0:1;
        var name=view.GetName2();
        var label=name+" · D259 "+(horizontal?"水平":"竖直");
        if(!MayShareEndpoints(spans)) return;
        static bool MayShareEndpoints(LinearSpan[] group)
        {
            // 无公共站位就不读取模型边。按同轴两端排序，只把近邻当作初筛，仍须核实实体。
            var ends=group.SelectMany(s=>new[]{s.Start,s.End}).OrderBy(x=>x).ToArray();
            var gap=Rules.StationTolerance*group[0].CapturedScale;
            int shared=0;
            for(int i=1;i<ends.Length;i++)
                if(ends[i]-ends[i-1]<=gap && ++shared>=2) return true;
            return false;
        }
        var scale=spans[0].CapturedScale;
        var tol=Rules.StationTolerance*scale;
        var positions=new Dictionary<object,double>();
        var links=new List<ControlLink>();
        var inspect=audit!=null;
        var unresolved=false;
        var candidates=new List<(double Start,double End)>();
        double Station(object entity)
        {
            if(positions.TryGetValue(entity,out var position)) return position;
            position=double.NaN;
            if(entity is IVertex v && v.GetPoint() is double[] point &&
                Rules.ProjectPoint(point,matrix) is double[] p) position=p[axis];
            else if(entity is IEdge e && e.GetCurve() is ICurve curve && curve.IsLine() &&
                e.GetCurveParams3() is { } ends && ends.StartPoint is double[] start && ends.EndPoint is double[] end &&
                Rules.ProjectPoint(start,matrix) is double[] a && Rules.ProjectPoint(end,matrix) is double[] b &&
                Math.Abs(a[axis]-b[axis])<=tol) position=a[axis];
            return positions[entity]=position;
        }
        var origin=inspect?low:CommonStation(view,horizontal)??low;
        bool At(double a,double b)=>Math.Abs(a-b)<=tol;
        bool Protected(LinearSpan s)
        {
            var d=s.Dimension;
            if(inspect || Rules.PreserveChainControl(d.GetNameForSelection()) || wallDimensions.Contains(d) || toleranceLabels.Contains(d) ||
                s.ChainAnchor!=null || !CanReplacePlainDimension(d) || repairedStations.Contains(d.GetNameForSelection()) ||
                movedShoulders.Any(m=>m.Target==d.GetNameForSelection())) return true;
            if(At(s.Start,origin) || At(s.End,origin)) return true;
            if(featureSpans.TryGetValue(view,out var required) && required.Any(r=>r.Horizontal==horizontal &&
                Rules.SameLinearExtent(r.Low,r.High,s.Start,s.End,tol))) return true;
            return raisedWidths.TryGetValue(view,out var widths) && widths.Any(w=>w.Horizontal==horizontal &&
                Rules.SameLinearExtent(w.Low,w.End,s.Start,s.End,tol));
        }
        foreach(var span in spans)
        {
            var d=span.Dimension;
            if(span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (audit?.Dangling(span.Annotation)??span.Annotation.IsDangling()) || !d.ShowDimensionValue || (audit?.Callout(d)??d.IsHoleCallout()) ||
                (audit?.Overridden(d)??d.GetOverride()) || ReferenceOnly(d,audit) ||
                Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix))) continue;
            candidates.Add((span.Start,span.End));
            var refs=audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
            if(refs?.Length!=2 || refs.Any(e=>e is not (IVertex or IEdge)) || Equals(refs[0],refs[1]))
            { unresolved=true; continue; }
            var a=Station(refs[0]);
            var b=Station(refs[1]);
            if(!At(Math.Min(a,b),span.Start) || !At(Math.Max(a,b),span.End))
            { unresolved=true; continue; }
            var actual=audit?.Value(d)??span.CapturedSpan;
            if(!(actual>0) || double.IsInfinity(actual)) { unresolved=true; continue; }
            if(Math.Abs(actual-Math.Abs(a-b)/scale)>Rules.StationTolerance)
            {
                findings?.Add(label+"尺寸 "+(audit?.SelectionName(d)??d.GetNameForSelection())+
                    " 的原生读数与实体间距不一致，请核对投影及公差，保留原标。");
                return;
            }
            var total=At(span.Start,low) && At(span.End,high);
            links.Add(new ControlLink{Span=span,Low=refs[a<b?0:1],High=refs[a<b?1:0],
                Value=actual,Total=total,Protected=total || Protected(span)});
        }
        var paths=new Dictionary<object,List<ControlLink>>();
        var omit=new List<LinearSpan>();
        var conflict=false;
        var closed=false;
        foreach(var link in links.OrderByDescending(x=>x.Total).ThenByDescending(x=>x.Protected)
            .ThenByDescending(x=>x.Value))
        {
            if(AlternateRoute(paths,link,out var sum,out var count))
            {
                closed|=count>1;
                var size=Millimetres(link.Value);
                if(Math.Abs(sum-link.Value)>Rules.StationTolerance)
                {
                    conflict=true;
                    findings?.Add(label+"尺寸 "+size+" 与同一实体路径的合计 "+Millimetres(sum)+
                        " 不一致，请核对设计要求和独立公差。");
                }
                else if(count==1 && link.Protected)
                {
                    findings?.Add(label+"尺寸 "+size+" 引用相同端点，请核对重复项和独立公差。");
                }
                else if(!link.Protected)
                    omit.Add(link.Span);
                else findings?.Add(label+"尺寸 "+size+" 与其余 "+count+" 段形成闭环，保留原标，请核对基准及独立公差。");
                continue;
            }
            foreach(var end in new[]{link.Low,link.High})
            {
                if(!paths.TryGetValue(end,out var list)) paths[end]=list=new();
                list.Add(link);
            }
        }
        // 纸面首尾连续只能提示，不让缺乏实体依据的分段参与消环。
        if(inspect && unresolved && !closed && Rules.ClosedSegments(candidates.ToArray(),tol))
            findings?.Add(label+"分段在投影上首尾相接，实体端点或原生读数未核实，请核对是否闭环。");
        if(inspect || conflict) return;
        foreach(var span in omit)
        {
            HideRedundantDimension(span.Dimension);
            if(span.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                findings?.Add(label+"未能省略冗余分段，请核对。");
            else PluginDiagnosticLog.Record("D257 省略普通分段",name+" · "+span.Dimension.GetNameForSelection());
        }
    }
}
