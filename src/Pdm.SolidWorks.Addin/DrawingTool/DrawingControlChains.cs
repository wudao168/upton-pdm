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
            if(inspect || !generatedLinear.Contains(d) || wallDimensions.Contains(d) || toleranceLabels.Contains(d) ||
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
                !d.ShowDimensionValue || (audit?.Callout(d)??d.IsHoleCallout()) ||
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
            .ThenBy(x=>x.Value))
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
                else if(count==1)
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
            HideDimension(span.Dimension);
            if(span.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                findings?.Add(label+"未能省略冗余分段，请核对。");
            else PluginDiagnosticLog.Record("D257 省略普通分段",name+" · "+span.Dimension.GetNameForSelection());
        }
    }
}
