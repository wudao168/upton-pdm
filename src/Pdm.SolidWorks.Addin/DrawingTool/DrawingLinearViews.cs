using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private readonly List<(string View,string Dimension,double Length)> retainedSpans=new();

    // D133～140 仅处理同一零件单实体的正投影总跨度。独立台阶、等值孔距、断裂视图均不能据此删减。
    // 拉伸深度等导入驱动尺寸可能没有绘图附着对象。只在前面已核实完整实体跨度时取模型特征作为关联证据。
    private static bool ModelSpanOwner(IDisplayDimension dim,IAnnotation note,DrawingReadback saved)
    {
        if(saved!=null) return saved.IsDrivingModelParameter(dim);
        if(note.IsDangling()) return false;
        var native=DimensionParameter(dim);
        return native!=null && !native.IsReference() && native.GetFeatureOwner() is IFeature owner &&
            !string.IsNullOrEmpty(owner.Name) && !string.IsNullOrEmpty(native.FullName);
    }

    // D135 / DC02 同一组证据。无绘图附件的拉伸驱动尺寸仍须在本投影显示完整的两条界线。
    private bool? FullProjectionSpan(ViewGeometry g,bool horizontal,double lo,double hi,
        IEnumerable<IDisplayDimension> candidates,out IDisplayDimension match)
    {
        match=null;
        var axis=horizontal?0:1;
        var tol=Rules.StationTolerance*g.Scale;
        bool At(double x)=>g.Lines.Any(edge=>edge.Aligned(!horizontal) &&
            Math.Abs(edge.Start[axis]-x)<=tol && Math.Abs(edge.End[axis]-x)<=tol);
        if(!(hi>lo && g.Scale>0) || !At(lo) || !At(hi)) return false;
        var expected=(hi-lo)/g.Scale;
        var pending=false;
        foreach(var d in candidates)
        {
            var kind=audit?.Kind(d)??g.SheetKind(d);
            if(kind!=swDimensionType_e.swLinearDimension && kind!=(horizontal?
                swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension)) continue;
            var a=audit?.Annotation(d)??d.GetAnnotation() as IAnnotation;
            if(a==null || (audit?.Dangling(a)??a.IsDangling()) || !d.ShowDimensionValue ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (audit?.Overridden(d)??d.GetOverride()) ||
                (audit?.Callout(d)??d.IsHoleCallout()) || ReferenceOnly(d,audit) ||
                string.IsNullOrEmpty(audit?.SelectionName(d)??d.GetNameForSelection()) ||
                audit!=null && (!audit.OnPaper(a) || audit.StockDimension(g.View,d) || ModelSketchSource(g.View,d,a,audit) ||
                    CheckedText(d)?.Any(char.IsDigit)!=true)) continue;
            var lines=audit!=null && audit.Witnesses.TryGetValue(d,out var ink)?ink.Item2:
                d.GetDisplayData() is IDisplayData data?DisplaySegments(data):Array.Empty<double[]>();
            bool Witness(double x)=>lines.Any(line=>line.Length>=10 &&
                Math.Abs(line[line.Length-6+axis]-x)<=tol && Math.Abs(line[line.Length-3+axis]-x)<=tol &&
                Math.Abs(line[line.Length-6+1-axis]-line[line.Length-3+1-axis])>tol);
            if(!Witness(lo) || !Witness(hi)) continue;
            var refs=audit?.Attached(a)??a.GetAttachedEntities3() as object[]??Array.Empty<object>();
            var attached=refs.Length==2 && !Equals(refs[0],refs[1]) &&
                refs.All(r=>r is IEdge or IVertex or IFace2 or ISilhouetteEdge);
            var value=audit?.Value(d)??ReadValue(d);
            if(double.IsNaN(value) || (!attached && !ModelSpanOwner(d,a,audit))) { pending=true; continue; }
            if(Math.Abs(value-expected)>Rules.StationTolerance) continue;
            match=d;
            return true;
        }
        return pending?null:false;
    }

    // 先核对已有俯视图的模型厚度，避免再创建侧向参考尺寸。仅对同一实体的两个完整实线外轮廓生效。
    private bool HasProjectedThickness(ViewGeometry side,ViewGeometry top)
    {
        if(top.Imported.Length==0 || top.Scale<=0 || side.Scale<=0 ||
            top.View.ReferencedConfiguration!=side.View.ReferencedConfiguration ||
            !ReferenceEquals(top.View.ReferencedDocument,side.View.ReferencedDocument) ||
            top.View.ReferencedDocument is not IPartDoc part ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] bodies || bodies.Length!=1) return false;
        var a=top.Bounds.Inset(viewBorder);
        var b=side.Bounds.Inset(viewBorder);
        bool At(ViewGeometry g,int axis,double at)=>g.Lines.Any(l=>l.Aligned(axis==1) &&
            Math.Abs(l.Start[axis]-at)<=Rules.StationTolerance*g.Scale &&
            Math.Abs(l.End[axis]-at)<=Rules.StationTolerance*g.Scale);
        if(!a.Valid || !b.Valid || !At(top,1,a.Bottom) || !At(top,1,a.Top) || !At(side,0,b.Left) || !At(side,0,b.Right) ||
            !Rules.MatchingOverall(top.View.ModelToViewTransform?.ArrayData as double[],
                side.View.ModelToViewTransform?.ArrayData as double[],false,true,
                a.Bottom,a.Top,b.Left,b.Right,Rules.StationTolerance*side.Scale)) return false;
        if(FullProjectionSpan(top,false,a.Bottom,a.Top,top.Imported.Select(entry=>entry.Dimension),out var dim)==true)
        {
            retainedSpans.Add((top.View.GetName2(),dim.GetNameForSelection(),a.Height/top.Scale));
            PluginDiagnosticLog.Record("跨视图去重","D135 已核实俯视图完整厚度，不新增重复尺寸。");
            return true;
        }
        return false;
    }

    private List<string> overallReview;

    private void ReviewOverallPairs(ViewGeometry front,IView side,IView top,List<string> findings,IView[] active=null)
    {
        if(front.View.ReferencedDocument is not IPartDoc part ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] bodies || bodies.Length!=1) return;
        var cache=new Dictionary<IView,(LinearSpan[] Spans,double[] Matrix,int Detail)>();
        var repairs=new Dictionary<IAnnotation,object[]>();
        var clarity=new Dictionary<IAnnotation,int>();
        var localRefs=new HashSet<IAnnotation>();
        var selected=new HashSet<IAnnotation>();
        // D104 仅当两条真实引用在另一投影中仍分别可见时，才把局部跨度纳入去重。
        bool Local(LinearSpan span,ViewGeometry g,double[] transform)
        {
            if(span.ChainAnchor!=null || wallDimensions.Contains(span.Dimension) ||
                span.Annotation.GetAttachedEntityCount3()!=2 || !PlainLinearCandidate(span.Dimension)) return false;
            var refs=audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
            if(refs?.Length!=2 || refs[0]==null || refs[1]==null || Equals(refs[0],refs[1])) return false;
            bool Visible(object r)=>r is IVertex vertex && vertex.GetPoint() is double[] point &&
                Rules.ProjectPoint(point,transform) is double[] projected &&
                g.Lines.Any(l=>l.Entity is IEdge && (ProjectedEdge.SamePoint(projected,l.Start) ||
                    ProjectedEdge.SamePoint(projected,l.End))) ||
                r is IEdge && g.Lines.Any(l=>Equals(l.Entity,r) && l.Aligned(!span.Horizontal));
            if(!refs.All(Visible)) return false;
            localRefs.Add(span.Annotation);
            repairs[span.Annotation]=refs;
            return true;
        }
        // 原生对象在不同视图可能是不同的 COM 包装。仅用同一单实体上重新读回的两端模型证据。
        static double[] EndReference(object entity) => entity switch {
            IVertex vertex=>vertex.GetPoint() as double[],
            IEdge edge when edge.GetCurve() is ICurve curve && curve.IsCircle()=>curve.CircleParams as double[],
            _=>null
        };
        bool Repaired(LinearSpan span)
        {
            if(audit==null)
            {
                if(repairedStations.Count<2 || !repairedStations.Contains(span.Dimension.GetNameForSelection())) return false;
            }
            else if(audit.SelectionName(span.Dimension)?.StartsWith("RD",StringComparison.OrdinalIgnoreCase)!=true) return false;
            if(span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (audit?.Attached(span.Annotation) ?? span.Annotation.GetAttachedEntities3() as object[]) is not object[] refs ||
                refs.Length!=2 || refs.Any(r=>r is not (IEdge or IVertex)) || Equals(refs[0],refs[1]) ||
                !PlainLinearCandidate(span.Dimension)) return false;
            repairs[span.Annotation]=refs;
            return true;
        }
        foreach(var v in new[]{front.View,side,top})
        {
            if(v==null || active!=null && !active.Contains(v) || !Equals(v.ReferencedDocument,front.View.ReferencedDocument) ||
                string.IsNullOrWhiteSpace(v.ReferencedConfiguration) || v.ReferencedConfiguration!=front.View.ReferencedConfiguration ||
                v.IsBroken() || v.IsCropped()) continue;
            var g=v==front.View?front:v==side?layoutSide:layoutTop;
            if(g==null && !witnessGeometry.TryGetValue(v,out g)) continue;
            var box=DrawingBounds.Read(v).Inset(viewBorder);
            if(!box.Valid || g.Scale<=0 || g.Lines.Count<2 || v.GetSection()!=null || v.GetDetail()!=null ||
                v.ModelToViewTransform?.ArrayData is not double[] matrix) continue;
            var dims=audit?.Dimensions(v) ?? Dimensions(v).ToArray();
            var tol=Rules.StationTolerance*g.Scale;
            bool Full(LinearSpan s)
            {
                var i=s.Horizontal?0:1;
                var lo=s.Horizontal?box.Left:box.Bottom;
                var hi=s.Horizontal?box.Right:box.Top;
                // 分开投影时视图可能已整体平移。缓存实体边与原边框比较，界线用当前边框。
                var original=g.Bounds.Inset(g.Border);
                if(!original.Valid || Math.Abs((s.Horizontal?original.Width:original.Height)-(hi-lo))>tol) return false;
                var shift=lo-(s.Horizontal?original.Left:original.Bottom);
                bool EdgeAt(double point)=>g.Lines.Any(e=>e.Aligned(!s.Horizontal) &&
                    Math.Abs(e.Start[i]+shift-point)<=tol && Math.Abs(e.End[i]+shift-point)<=tol);
                if(!Rules.SameLinearExtent(lo,hi,s.Start,s.End,tol) ||
                    Math.Abs(s.CapturedSpan*g.Scale-(hi-lo))>tol || !EdgeAt(lo) || !EdgeAt(hi) ||
                    !s.Dimension.ShowDimensionValue || s.Dimension.GetOverride() || s.Dimension.IsHoleCallout()) return false;
                var count=s.Annotation.GetAttachedEntityCount3();
                if(count!=2) return count==0 && ModelSpanOwner(s.Dimension,s.Annotation,audit);
                var refs=audit?.Attached(s.Annotation) ?? s.Annotation.GetAttachedEntities3() as object[];
                if(refs?.Length==2 && refs.All(r=>r is IVertex || r is IEdge e && e.GetCurve() is ICurve c && c.IsLine())) return true;
                // 导入草图尺寸的附着对象可能是草图点或草图线。仅接受有原生驱动特征、实线两端且全跨的尺寸。
                return ModelSpanOwner(s.Dimension,s.Annotation,audit);
            }
            var spans=ReadLinearSpans(v,dims);
            var eligible=spans.Where(s=>s.ChainAnchor==null && (Full(s) || Repaired(s) || Local(s,g,matrix))).ToArray();
            foreach(var item in eligible) clarity[item.Annotation]=item.Annotation.GetAttachedEntityCount3()==2?2:1;
            cache[v]=(eligible,matrix,g.Lines.Count+g.Circles.Count+g.Arcs.Count);
            if(audit==null) PluginDiagnosticLog.Record("跨视图核对",v.GetName2()+
                " · 尺寸/线性/全跨 "+dims.Length+"/"+spans.Length+"/"+cache[v].Spans.Length);
        }
        void Compare(IView a,IView b)
        {
            if(a==null || b==null || !cache.TryGetValue(a,out var first) || !cache.TryGetValue(b,out var second)) return;
            foreach(var s in first.Spans)
            foreach(var t in second.Spans)
            {
                if(selected.Contains(s.Annotation) || selected.Contains(t.Annotation) ||
                    !Rules.MatchingOverall(first.Matrix,second.Matrix,s.Horizontal,t.Horizontal,
                    s.Start,s.End,t.Start,t.End,Rules.StationTolerance*t.CapturedScale)) continue;
                var repair=repairs.TryGetValue(s.Annotation,out var firstRefs);
                if(repair!=repairs.TryGetValue(t.Annotation,out var secondRefs)) continue;
                if(repair && (!ReferenceEquals(a.ReferencedDocument,b.ReferencedDocument) ||
                    a.ReferencedConfiguration!=b.ReferencedConfiguration ||
                    !(firstRefs.All(secondRefs.Contains) && !Equals(firstRefs[0],firstRefs[1])) &&
                    (localRefs.Contains(s.Annotation) || localRefs.Contains(t.Annotation) ||
                     !Rules.SameStationReferences(EndReference(firstRefs[0]),EndReference(firstRefs[1]),
                        EndReference(secondRefs[0]),EndReference(secondRefs[1]))))) continue;
                if(ReferenceOnly(s.Dimension,audit) || ReferenceOnly(t.Dimension,audit)) continue;
                var left=!ModelControl(a,s.Dimension) && PlainLinearCandidate(s.Dimension);
                var right=!ModelControl(b,t.Dimension) && PlainLinearCandidate(t.Dimension);
                if(!left && !right) continue;
                var keepFirst=!left || right && Rules.PreferFirstProjection(clarity[s.Annotation],clarity[t.Annotation],
                    a==front.View,b==front.View,first.Detail,second.Detail,a==top);
                var keep=keepFirst?s:t;
                var drop=keepFirst?t:s;
                // 没有两条附着对象时，须已由模型特征证实。保留项有悬空风险时不调整任一项。
                if(keep.Annotation.IsDangling() || drop.Annotation.IsDangling()) continue;
                var keptView=(keepFirst?a:b).GetName2();
                var key=keep.Dimension.GetNameForSelection();
                if(string.IsNullOrEmpty(key)) continue;
                var label=(keepFirst?b:a).GetName2()+(repair?" · D193 同段长度 ":" · D135 总跨度 ")+Millimetres(drop.CapturedSpan)+" 已在"+keptView+"标注。";
                if(audit!=null){selected.Add(drop.Annotation);findings.Add(label);continue;}
                if(keep.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    drop.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                HideDimension(drop.Dimension);
                if(drop.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    keep.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || keep.Annotation.IsDangling())
                {
                    drop.Annotation.Visible=(int)swAnnotationVisibilityState_e.swAnnotationVisible;
                    findings.Add(label);
                    continue;
                }
                selected.Add(drop.Annotation);
                retainedSpans.RemoveAll(entry=>entry.View==(keepFirst?b:a).GetName2() &&
                    entry.Dimension==drop.Dimension.GetNameForSelection());
                retainedSpans.Add((keptView,key,keep.CapturedSpan));
                PluginDiagnosticLog.Record("跨视图去重",label);
            }
        }
        Compare(front.View,side);
        Compare(front.View,top);
        Compare(top,side); // F04 仅在同等证据、同等细节且无独立公差时优先俯视。
    }

    internal void VerifyOverallPairs(DrawingReadback saved,List<string> findings)
    {
        foreach(var entry in retainedSpans)
        {
            var v=saved.Views.FirstOrDefault(t=>t.GetName2()==entry.View);
            if(v==null || !saved.Dimensions(v).Any(d=>d.GetNameForSelection()==entry.Dimension &&
                !saved.Overridden(d) && d.ShowDimensionValue && !saved.Callout(d) && Math.Abs(saved.ProjectionSpan(d)-entry.Length)<=Rules.StationTolerance &&
                saved.Annotation(d) is IAnnotation a && !saved.Dangling(a) &&
                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && (a.GetAttachedEntityCount3()==2 || ModelSpanOwner(d,a,saved))))
                findings.Add(entry.View+" · D140 复开后未核实保留的尺寸跨度 "+Millimetres(entry.Length)+" 及其引用，请复核。");
        }
    }

    // D104～D111。只在同零件、同配置的正投影之间试排，剖视、局部视图中的原表达保留。
    // D175～176 从两条对称铣平线追到同一台肩，端面取实体极值，跳过铣平线上的倒角分段。
    private IEnumerable<(IEdge End,object Shoulder,double Start,double At,double Gap,double Diameter)> FlatSteps(ViewGeometry g)
    {
        var b=g.Bounds.Inset(g.Border);
        if(!b.Valid || !(g.Scale>0) || g.View.GetSection()!=null || g.View.GetDetail()!=null) yield break;
        var tol=Rules.StationTolerance*g.Scale;
        var horizontal=g.Lines.Where(e=>e.Entity is IEdge && e.Aligned(true) && e.Length>EntityTolerance).ToArray();
        var round=g.Rims.Concat(g.EndArcs).Where(r=>Close(r.Y,b.Y) &&
            EquivalentValue(r.Diameter,b.Height/g.Scale) && ExteriorCylinderRim(r)).ToArray();
        if(round.Length==0) yield break;
        var vertical=g.Lines.Where(e=>e.Entity is IEdge && e.Aligned(false) && e.Length>EntityTolerance).ToArray();
        foreach(var upper in horizontal.Where(e=>e.Start[1]>b.Y+tol && e.Start[1]<b.Top-tol))
        {
            var low=Math.Min(upper.Start[0],upper.End[0]);
            var high=Math.Max(upper.Start[0],upper.End[0]);
            var level=upper.Start[1];
            var lower=horizontal.FirstOrDefault(e=>Close(e.Start[1],2*b.Y-level) &&
                Rules.SameLinearExtent(Math.Min(e.Start[0],e.End[0]),Math.Max(e.Start[0],e.End[0]),low,high,tol));
            if(lower.Entity==null) continue;
            foreach(var left in new[]{true,false})
            {
                var start=left?b.Left:b.Right;
                var at=left?high:low;
                var outer=left?low:high;
                if(!Rules.SolidShoulder(start,at,b.Left,b.Right,b.Y,level,lower.Start[1],tol)) continue;
                var end=vertical.Where(e=>Close(e.Start[0],start) &&
                    Math.Min(e.Start[1],e.End[1])<b.Y && Math.Max(e.Start[1],e.End[1])>b.Y)
                    .OrderByDescending(e=>e.Length).FirstOrDefault();
                var endEdge=end.Entity as IEdge ?? g.EndArcs.Concat(g.Rims).FirstOrDefault(r=>
                    Close(r.X,start) && Close(r.Y,b.Y) && r.Diameter*g.Scale/2>=level-b.Y-tol &&
                    (ExteriorCylinderRim(r) || AdjacentFaces(r.Entity).Any(f=>f.GetSurface() is ISurface s && s.IsPlane() &&
                        f.Normal is double[] n && n.Length>=3 && r.Axis?.Length>=6 &&
                        Math.Abs(n[0]*r.Axis[3]+n[1]*r.Axis[4]+n[2]*r.Axis[5])>.999999))).Entity as IEdge;
                if(endEdge==null) continue;
                // D191 两端被倒角截短时，确认过渡圆弧或直边和铣平交线同站。
                if(!Close(start,outer) && !vertical.Any(e=>Close(e.Start[0],outer) && e.Touches(upper)) &&
                    !g.EndArcs.Concat(g.Rims).Any(r=>Close(r.X,outer) && Close(r.Y,b.Y) &&
                        r.Diameter*g.Scale/2>=level-b.Y-tol) &&
                    !g.Lines.Any(e=>e.Touches(upper) && (Close(e.Start[0],start)||Close(e.End[0],start)))) continue;
                // 台肩须伸至更大外圆。平面投影里的内矩形、槽底、孔边不能充当台肩。
                var rim=round.FirstOrDefault(r=>Close(r.X,at));
                var shoulder=vertical.FirstOrDefault(e=>Close(e.Start[0],at) && e.Touches(upper) &&
                    Close(Math.Max(e.Start[1],e.End[1]),b.Top));
                if(rim.Entity==null && shoulder.Entity==null) continue;
                if(!vertical.Any(e=>Close(e.Start[0],at) && Math.Min(e.Start[1],e.End[1])<b.Y-tol) &&
                    rim.Entity==null) continue;
                yield return (endEdge,shoulder.Entity??rim.Entity,start,at,2*(level-b.Y)/g.Scale,b.Height/g.Scale);
            }
        }
    }

    private readonly Dictionary<IView,(double Gap,double Diameter)> dimensionedFlats=new();

    private void ReviewFlatSteps(ViewGeometry front,ViewGeometry top,List<string> findings)
    {
        if(top==null || front==null || !Equals(front.View.ReferencedDocument,top.View.ReferencedDocument) ||
            front.View.ReferencedConfiguration!=top.View.ReferencedConfiguration) return;
        if(top.View.IsBroken() || top.View.IsCropped() || top.View.IsFlatPatternView()) return;
        var steps=FlatSteps(top).GroupBy(t=>(t.Start,t.At,t.Gap)).Select(group=>group.First()).ToArray();
        if(steps.Length==0)
        {
            if(audit==null && top.EndArcs.Count>0 && top.Lines.Count>0)
            {
                var box=top.Bounds.Inset(top.Border);
                string X(double x)=>Millimetres((x-box.Left)/top.Scale);
                string Y(double y)=>Millimetres((y-box.Y)/top.Scale);
                PluginDiagnosticLog.Record("D191 轮廓",top.View.GetName2()+" · 端弧 "+
                    string.Join(" ",top.EndArcs.Take(12).Select(r=>X(r.X)+"/"+Millimetres(r.Diameter)))+" · 实线 "+
                    string.Join(" ",top.Lines.Take(12).Select(e=>X(e.Start[0])+","+Y(e.Start[1])+"-"+X(e.End[0])+","+Y(e.End[1]))));
            }
            return;
        }
        PluginDiagnosticLog.Record("D191 台肩",top.View.GetName2()+" · 已核实 "+steps.Length+" 处端面和台肩");
        var dims=audit?.Dimensions(top.View) ?? Dimensions(top.View).ToArray();
        var native=new List<LinearSpan>();
        var spans=ReadLinearSpans(top.View,dims,out _,native);
        var mainDims=audit?.Dimensions(front.View) ?? Dimensions(front.View).ToArray();
        var frontSpans=ReadLinearSpans(front.View,mainDims);
        var b=top.Bounds.Inset(top.Border);
        var tol=Rules.StationTolerance*top.Scale;
        bool Valid(LinearSpan s)=>s.Dimension.ShowDimensionValue && !(audit?.Overridden(s.Dimension) ?? s.Dimension.GetOverride()) &&
            s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
        var stepEvidence=ProfileEvidence(top,true);
        foreach(var step in steps)
        {
            var lo=Math.Min(step.Start,step.At);
            var hi=Math.Max(step.Start,step.At);
            bool Supported(ViewGeometry g,LinearSpan s)=>Valid(s) &&
                !ModelSketchSource(g.View,s.Dimension,s.Annotation,audit) &&
                (audit!=null || !UnresolvedSpan(g,s));
            RequireProfileSpan(top,true,lo,hi);
            var known=Rules.SameDatumCoverage(lo,hi,CommonStation(top.View,true),stepEvidence,top.Scale) ||
                spans.Any(s=>s.Horizontal && Rules.SameLinearExtent(s.Start,s.End,lo,hi,tol) && Supported(top,s)) ||
                frontSpans.Any(s=>Rules.MatchingOverall(Frame(top.View).Matrix,Frame(front.View).Matrix,
                    true,s.Horizontal,lo,hi,s.Start,s.End,tol) && Supported(front,s));
            if(!known && audit==null && !dims.Any(d=>IsOrdinate(d) &&
                d.GetAnnotation() is IAnnotation note && note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden))
            {
                // 端面与台肩即使都是圆边，实际所量仍是两平面间距。先取两处可见实线的同侧顶点。
                bool Measure(object end,object shoulder)
                {
                    if(end==null || shoulder==null || Equals(end,shoulder)) return false;
                    return AddLinear(top,end,shoulder,(hi-lo)/top.Scale,true,pitch.First,midpoint:(lo+hi)/2,
                        verify:d=>!d.GetOverride() && d.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                            a.GetAttachedEntities3() is object[] refs && refs.Length==2 &&
                            ((refs.Contains(end) && refs.Contains(shoulder)) ||
                            refs.All(r=>r is IVertex || r is IEdge) && ReadLinearSpans(top.View,new[]{d}).Any(s=>
                                s.Horizontal && Rules.SameLinearExtent(s.Start,s.End,lo,hi,tol))));
                }
                var end=ProfileStation(top,true,step.Start,true)?.Entity;
                var shoulder=ProfileStation(top,true,step.At,true)?.Entity;
                known=Measure(end,shoulder) || Measure(step.End,shoulder) || Measure(step.End,step.Shoulder);
                if(known)
                {
                    // 只替换相同基准站位、两端无法核实的普通尺寸，保留独立公差和控制要求。
                    foreach(var old in frontSpans.Where(s=>Rules.MatchingOverall(Frame(top.View).Matrix,Frame(front.View).Matrix,
                        true,s.Horizontal,lo,hi,s.Start,s.End,tol) && Valid(s) && PlainLinearCandidate(s.Dimension) &&
                        UnresolvedSpan(front,s))) HideDimension(old.Dimension);
                }
                PluginDiagnosticLog.Record("D191 台肩",top.View.GetName2()+" · 顶点 "+(end is IVertex)+"/"+
                    (shoulder is IVertex)+" · 原生定位 "+known);
            }
            audit?.Coverage.Set(top.View.GetName2()+" · DC05 铣平台肩轴向长度 "+Millimetres((hi-lo)/top.Scale),
                known?true:dims.Concat(mainDims).Any(IsOrdinate)?null:false);
            if(!known)
                findings.Add(top.View.GetName2()+" · D175 请核对端面至铣平台肩的轴向长度 "+Millimetres((hi-lo)/top.Scale)+"。");
            if(!known || steps.Length!=1) continue;
            // F30 孔口须在保留的纵向视图中有可核实的规格和轴向站位。
            var frontBox=front.Bounds.Inset(front.Border);
            if(front.Circles.Where(front.InternalCircle).Any(c=>
                !mainDims.Any(d=>((audit?.Callout(d) ?? d.IsHoleCallout()) ||
                    (audit?.Kind(d) ?? (swDimensionType_e)d.Type2)==swDimensionType_e.swDiameterDimension) &&
                    (audit?.Annotation(d) ?? d.GetAnnotation() as IAnnotation) is IAnnotation ann &&
                    ann.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !(audit?.Dangling(ann) ?? ann.IsDangling()) &&
                    RefersToHole(d,new[]{c})) ||
                !frontSpans.Any(s=>s.Horizontal && Valid(s) && (Close(s.Start,c.X) || Close(s.End,c.X)) &&
                    HasHoleReference(s.Dimension,c,front)) ||
                !Close(c.Y,frontBox.Y) && !frontSpans.Any(s=>!s.Horizontal && Valid(s) &&
                    (Close(s.Start,c.Y) || Close(s.End,c.Y)) && HasHoleReference(s.Dimension,c,front)))) continue;
            var gap=step.Gap*top.Scale/2;
            var walls=top.Lines.Where(e=>e.Aligned(true) && e.Entity is IEdge &&
                Math.Abs(Math.Max(Math.Abs(e.Start[0]-step.Start),Math.Abs(e.End[0]-step.Start))-(hi-lo))<=tol).ToArray();
            var lower=walls.FirstOrDefault(e=>Math.Abs(e.Start[1]-b.Y+gap)<=tol);
            var upper=walls.FirstOrDefault(e=>Math.Abs(e.Start[1]-b.Y-gap)<=tol);
            var below=AdjacentFaces(lower.Entity).ToArray();
            var above=AdjacentFaces(upper.Entity).ToArray();
            var elsewhere=sizedFlatProfiles.Any(p=>!Equals(p.View,top.View) &&
                (below.Contains(p.First) && above.Contains(p.Last) || below.Contains(p.Last) && above.Contains(p.First)));
            bool across=elsewhere || spans.Any(s=>!s.Horizontal && Valid(s) &&
                Rules.SameLinearExtent(s.Start,s.End,b.Y-gap,b.Y+gap,tol));
            if(!across && audit==null && !top.LinkedLocations)
            {
                // 真实铣平面在纵向投影上各有一条平行直边。禁止用外径或铣平段长度抵扣。
                if(lower.Entity!=null && upper.Entity!=null)
                    across=AddLinear(top,lower.Entity,upper.Entity,step.Gap,false,step.Start<step.At?-Offset:Offset,
                        midpoint:b.Y,verify:d=>d.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                        a.GetAttachedEntities3() is object[] refs && refs.Contains(lower.Entity) && refs.Contains(upper.Entity) &&
                        ReadLinearSpans(top.View,new[]{d}).Any(s=>!s.Horizontal &&
                            Rules.SameLinearExtent(s.Start,s.End,b.Y-gap,b.Y+gap,tol)));
            }
            audit?.Coverage.Set(top.View.GetName2()+" · D234 铣扁对边距 "+Millimetres(step.Gap),across?true:null);
            if(!across) findings.Add(top.View.GetName2()+" · D234 未核实双侧铣平面的对边距。");
            bool diameter=native.Concat(spans).Any(s=>!s.Horizontal && Valid(s) && Rules.SameLinearExtent(s.Start,s.End,b.Bottom,b.Top,tol) &&
                (native.Contains(s) || Rules.DiameterPrefix(audit?.Prefix(s.Dimension) ?? s.Dimension.GetText(TextPrefix)))) ||
                mainDims.Any(d=>(d.Type2==(int)swDimensionType_e.swDiameterDimension ||
                    Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix))) && d.ShowDimensionValue &&
                    !(audit?.Overridden(d)??d.GetOverride()) && (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation an &&
                    an.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !(audit?.Dangling(an)??an.IsDangling()) &&
                    EquivalentValue(audit?.Value(d)??ReadValue(d),step.Diameter) &&
                    (audit?.Attached(an)??an.GetAttachedEntities3() as object[])?.Any(r=>front.Rims.Concat(front.EndArcs)
                        .Any(c=>Equals(c.Entity,r) && EquivalentValue(c.Diameter,step.Diameter)))==true);
            if(across && diameter) dimensionedFlats[top.View]=(step.Gap,step.Diameter);
        }
    }

    private void ReviewLinearViews(ViewGeometry[] views,IView main,List<string> findings)
    {
        var front=views.FirstOrDefault(g=>g.View==main);
        if(front==null || main.ReferencedDocument is not IPartDoc || front.Lines.Count==0) return;
        var target=main.ModelToViewTransform?.ArrayData as double[];
        foreach(var source in views.Where(g=>g!=front && !Auxiliary(g.View)))
        {
            try
            {
                if(!Equals(main.ReferencedDocument,source.View.ReferencedDocument) ||
                    main.ReferencedConfiguration!=source.View.ReferencedConfiguration) continue;
                var matrix=source.View.ModelToViewTransform?.ArrayData as double[];
                var spans=source.OriginalLocationSpans??=ReadLinearSpans(source.View,source.OriginalDimensions);
                if(source.LinkedLocations || source.OriginalDimensions.Any(IsOrdinate) || front.OriginalDimensions.Any(IsOrdinate)) continue;
                var sourceBody=source.Bounds.Inset(source.Border);
                var targetBody=front.Bounds.Inset(front.Border);
                foreach(var span in spans)
                {
                    var d=span.Dimension;
                    if(span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                        !Rules.ProjectLinearStations(matrix,target,span.Horizontal?0:1,span.Start,span.End,
                            out var axis,out var lo,out var hi)) continue;
                    var horizontal=axis==0;
                    if(sourceBody.Valid && targetBody.Valid && Rules.SameLinearExtent(span.Start,span.End,
                        span.Horizontal?sourceBody.Left:sourceBody.Bottom,span.Horizontal?sourceBody.Right:sourceBody.Top,
                        Rules.StationTolerance*source.Scale) && Rules.SameLinearExtent(lo,hi,
                        horizontal?targetBody.Left:targetBody.Bottom,horizontal?targetBody.Right:targetBody.Top,
                        Rules.StationTolerance*front.Scale) && PlainLinearCandidate(d) &&
                        front.Lines.Any(e=>e.Aligned(!horizontal) && Close(e.Start[axis],lo)) &&
                        front.Lines.Any(e=>e.Aligned(!horizontal) && Close(e.Start[axis],hi)))
                    {
                        if(audit!=null && !ReadLinearSpans(main,audit.Dimensions(main)).Any(s=>s.Horizontal==horizontal &&
                            Rules.SameLinearExtent(s.Start,s.End,lo,hi,Rules.StationTolerance*front.Scale)))
                            findings.Add(source.View.GetName2()+" · D171 主体总"+(horizontal?"宽":"高")+"宜集中在主视图。");
                        // 已导入的模型总尺寸先移到主图。非驱动尺寸由后续 AddOverall 和跨图核对处理。
                        if(audit==null && DisplayFeature(source.View,d)!=null &&
                            !MatchingLinearDimensions(front,horizontal,lo,hi).Any())
                            CopyShoulder(front,source.View,span,horizontal,lo,hi,horizontal?1:-1);
                        continue;
                    }
                    var tol=Rules.StationTolerance*front.Scale;
                    // 自动补出的投影尺寸没有模型参数可拖动。主视图已证实真实双侧台肩的同一全宽时，
                    // 用该处实线创建或复用原生尺寸，再隐藏从视图的普通重复尺寸。
                    if(raisedWidths.TryGetValue(main,out var profiles) &&
                        profiles.FirstOrDefault(w=>w.Horizontal==horizontal && w.Shoulder &&
                            Rules.SameLinearExtent(w.Low,w.End,lo,hi,tol)) is var profile && profile.Edge!=null &&
                        PlainLinearCandidate(d) && ProjectionProfileSpan(source,span))
                    {
                        bool present=MatchingLinearDimensions(front,horizontal,lo,hi,tol).Any(existing=>
                            !existing.GetOverride() && existing.ShowDimensionValue &&
                            RaisedWidthEvidence((audit?.Annotation(existing)??existing.GetAnnotation() as IAnnotation)));
                        if(audit!=null)
                            findings.Add(source.View.GetName2()+" · D103 对称凸台全宽可在主视图直接表达，请核对重复。");
                        else if(present || AddRaisedProfileWidth(front,profile.Edge,horizontal,profile.High,lo,hi))
                        {
                            HideRedundantDimension(d);
                            PluginDiagnosticLog.Record("D103 凸台全宽选图",source.View.GetName2()+" → "+main.GetName2()+
                                " · "+Millimetres((hi-lo)/front.Scale));
                        }
                        continue;
                    }
                    bool Wall(double at)=>front.Lines.Any(e=>e.Entity is IEdge && e.Aligned(!horizontal) &&
                        Math.Abs(e.Start[axis]-at)<=tol && e.Length>tol);
                    var centered=Rules.CenteredFeatureSpan(horizontal?targetBody.Left:targetBody.Bottom,
                        horizontal?targetBody.Right:targetBody.Top,lo,hi,tol) && MirrorProfile(front,targetBody,!horizontal);
                    if((centered || OuterDatum(front,horizontal,lo,hi)) && Wall(lo) && Wall(hi) &&
                        !ChainControl(span) && !d.ShowParenthesis && !d.IsLinked &&
                        (audit==null?DisplayFeature(source.View,d):audit.DisplayOwner(source.View,d)) is IFeature owner &&
                        owner.GetTypeName2()!="Chamfer" && !MatchingLinearDimensions(front,horizontal,lo,hi).Any())
                    {
                        if(audit!=null || !CopyShoulder(front,source.View,span,horizontal,lo,hi,horizontal?1:-1))
                            findings.Add(source.View.GetName2()+" · D111 主视图可见两端实线，请核对 "+Millimetres((hi-lo)/front.Scale)+" 的投影及引用。");
                        continue;
                    }
                    if(!OuterDatum(source,span.Horizontal,span.Start,span.End) ||
                        !OuterDatum(front,horizontal,lo,hi)) continue;
                    var shoulder=ExposedShoulder(front,axis==0,lo,hi);
                    if(shoulder==0 || !PlainLinearCandidate(d) || d.IsLinked || d.ShowParenthesis) continue;
                    if(DisplayFeature(source.View,d)==null && !ModelSpanOwner(d,span.Annotation,audit)) continue;
                    var exposed=ExposedShoulder(source,span.Horizontal,span.Start,span.End)!=0;
                    if(!Rules.PreferLinearProjection(true,true,true,true,exposed,true,false,false)) continue;
                    var name=d.GetNameForSelection();
                    var message=source.View.GetName2()+" · D111/D172 "+Millimetres(span.Length/source.Scale)+
                        " 请核对台肩与底面，主视图可更清楚地表达该尺寸。";
                    if(audit!=null) { findings.Add(message); continue; }
                    if(!CopyShoulder(front,source.View,span,axis==0,lo,hi,shoulder)) findings.Add(message);
                    else PluginDiagnosticLog.Record("台肩选图",name+" → "+main.GetName2()+" · "+shoulder);
                }
            }
            catch(COMException ex)
            {
                RecordNativeAnnotation("线性尺寸选图",source.View,ex);
                findings.Add(source.View.GetName2()+" · D111 未能核实台肩关联，请核对原标注。");
            }
        }
    }

    private bool ProjectionProfileSpan(ViewGeometry source,LinearSpan span)
    {
        if(!RaisedWidthEvidence(span.Annotation) || !EquivalentValue(span.CapturedSpan,(span.End-span.Start)/source.Scale))
            return false;
        var refs=audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
        var tolerance=Rules.StationTolerance*source.Scale;
        // 引用必须落在从视图两条不同的正交轮廓边上，不能用圆心、槽口或草图同值尺寸替代。
        var axis=span.Horizontal?0:1;
        var matrix=Frame(source.View).Matrix;
        bool At(object reference,double station)=>source.Lines.Any(l=>l.Entity is IEdge edge && l.Aligned(!span.Horizontal) &&
            Math.Abs(l.Start[axis]-station)<=tolerance && (Equals(reference,edge) ||
            reference is IVertex vertex && (Equals(vertex,edge.GetStartVertex()) || Equals(vertex,edge.GetEndVertex())) &&
            Rules.ProjectPoint(vertex.GetPoint() as double[],matrix) is double[] point && Math.Abs(point[axis]-station)<=tolerance));
        return refs?.Length==2 && (At(refs[0],span.Start) && At(refs[1],span.End) ||
            At(refs[1],span.Start) && At(refs[0],span.End));
    }

    // 只取同一实体的底面及凸台外侧实肩。倒角端点、槽底或视图外框不能代替这两个加工面。
    private (ProjectedEdge Bottom,ProjectedEdge Shoulder)? BaseThicknessEdges(ViewGeometry g)
    {
        if(!raisedProfiles.TryGetValue(g.View,out var p) || SeparateBodies(g.View)) return null;
        var box=StraightProfileBounds(g);
        var matrix=Frame(g.View).Matrix;
        if(!box.Valid || matrix==null) return null;
        var tol=Rules.StationTolerance*g.Scale;
        bool OnFace(ProjectedEdge edge,double y)=>edge.Entity is IEdge && edge.Aligned(true) &&
            Math.Abs(edge.Start[1]-y)<=tol && Math.Abs(edge.End[1]-y)<=tol &&
            AdjacentFaces(edge.Entity).Any(f=>ChamferReferenceStation(f,matrix,1,tol) is double at && Math.Abs(at-y)<=tol);
        var bottoms=g.Lines.Where(e=>OnFace(e,box.Bottom)).OrderByDescending(e=>e.Length).ToArray();
        foreach(var shoulder in g.Lines.Where(e=>OnFace(e,p.Shoulder) &&
            (Math.Max(e.Start[0],e.End[0])<=p.Left+tol || Math.Min(e.Start[0],e.End[0])>=p.Right-tol))
            .OrderByDescending(e=>e.Length))
        foreach(var bottom in bottoms)
        {
            var overlap=Math.Min(Math.Max(bottom.Start[0],bottom.End[0]),Math.Max(shoulder.Start[0],shoulder.End[0]))-
                Math.Max(Math.Min(bottom.Start[0],bottom.End[0]),Math.Min(shoulder.Start[0],shoulder.End[0]));
            if(overlap>tol) return (bottom,shoulder);
        }
        return null;
    }

    private void PreferMainBaseThickness(ViewGeometry[] views,ViewGeometry front,List<string> findings)
    {
        if(!raisedProfiles.TryGetValue(front.View,out var profile) || BaseThicknessEdges(front) is not { } edges)
        {
            if(front.View.GetName2()==plannedBaseView) findings.Add(plannedBaseView+" · 预排的底面与台肩面在当前投影待核实。");
            return;
        }
        var body=StraightProfileBounds(front);
        var matrix=Frame(front.View).Matrix;
        var tol=Rules.StationTolerance*front.Scale;
        IFace2[] Planes(double station,bool shoulder)=>front.Lines.Where(e=>e.Aligned(true) &&
            Math.Abs(e.Start[1]-station)<=tol && Math.Abs(e.End[1]-station)<=tol &&
            (!shoulder || Math.Max(e.Start[0],e.End[0])<=profile.Left+tol || Math.Min(e.Start[0],e.End[0])>=profile.Right-tol))
            .SelectMany(e=>AdjacentFaces(e.Entity)).Where(f=>ChamferReferenceStation(f,matrix,1,tol) is double at &&
                Math.Abs(at-station)<=tol).Distinct().ToArray();
        var bottomFaces=Planes(body.Bottom,false);
        var shoulderFaces=Planes(profile.Shoulder,true);
        bool SameFaces(IView view,LinearSpan span)
        {
            if(!RaisedWidthEvidence(span.Annotation) ||
                (audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[]) is not {Length:2} refs) return false;
            bool On(object reference,IFace2[] faces)
            {
                var entity=ModelEntity(view,reference);
                var attached=entity is IFace2 face ? new[]{face} :
                    entity is IVertex vertex && vertex.GetEdges() is object[] incident ?
                        incident.SelectMany(AdjacentFaces) : AdjacentFaces(entity);
                return attached.Any(f=>faces.Any(candidate=>SameViewEntity(view,f,candidate)));
            }
            return On(refs[0],bottomFaces) && On(refs[1],shoulderFaces) ||
                On(refs[1],bottomFaces) && On(refs[0],shoulderFaces);
        }
        bool Bound(LinearSpan s)=>!s.Horizontal && s.Dimension.ShowDimensionValue && !s.Dimension.GetOverride() &&
            Rules.SameLinearExtent(s.Start,s.End,body.Bottom,profile.Shoulder,tol) &&
            EquivalentValue(s.CapturedSpan,(profile.Shoulder-body.Bottom)/front.Scale) && SameFaces(front.View,s);
        RequireProfileSpan(front,false,body.Bottom,profile.Shoulder,preferDirect:true);
        var main=ReadLinearSpans(front.View).FirstOrDefault(Bound);
        if(main==null && audit==null)
        {
            AddLinear(front,edges.Bottom.Entity,edges.Shoulder.Entity,(profile.Shoulder-body.Bottom)/front.Scale,
                false,pitch.First,fromDatum:true,midpoint:(profile.Shoulder+body.Bottom)/2,
                verify:d=>(main=ReadLinearSpans(front.View,new[]{d}).FirstOrDefault(Bound))!=null);
        }
        if(main==null)
        {
            findings.Add(front.View.GetName2()+" · D103 主视底座上下加工面之间的厚度待补标。");
            return;
        }
        var viewName=front.View.GetName2();
        var dimName=main.Dimension.GetNameForSelection();
        if(audit==null && !retainedSpans.Any(r=>r.View==viewName && r.Dimension==dimName))
            retainedSpans.Add((viewName,dimName,main.CapturedSpan));
        foreach(var source in views.Where(g=>g.View!=front.View && !Auxiliary(g.View) &&
            Equals(g.View.ReferencedDocument,front.View.ReferencedDocument) &&
            g.View.ReferencedConfiguration==front.View.ReferencedConfiguration))
        foreach(var span in ReadLinearSpans(source.View))
        {
            if(!PlainLinearCandidate(span.Dimension) || ModelControl(source.View,span.Dimension) ||
                !Rules.ProjectLinearStations(Frame(source.View).Matrix,matrix,span.Horizontal?0:1,span.Start,span.End,
                    out var axis,out var lo,out var hi) || axis!=1 ||
                !Rules.SameLinearExtent(lo,hi,main.Start,main.End,tol) || !SameFaces(source.View,span)) continue;
            var issue=source.View.GetName2()+" · D103 基座厚度 "+Millimetres((hi-lo)/front.Scale)+" 已在主视图完整标注。";
            if(audit!=null) findings.Add(issue);
            else
            {
                HideRedundantDimension(span.Dimension);
                PluginDiagnosticLog.Record("跨视图去重",issue);
            }
        }
    }

    private static bool OuterDatum(ViewGeometry g,bool horizontal,double a,double b)
    {
        var box=g.Bounds.Inset(g.Border);
        return Close(a,horizontal?box.Left:box.Bottom) != Close(b,horizontal?box.Right:box.Top);
    }

    // 必须能沿外侧实线从基面追到台肩，再沿同高实线追到朝外凸出的立壁。
    // 两侧均可时先试左侧或下侧，跨缺口、圆角切线及整幅投影横线均不算台肩。
    private static int ExposedShoulder(ViewGeometry g,bool horizontal,double low,double high)
    {
        var box=g.Bounds.Inset(g.Border);
        int i=horizontal?0:1,j=1-i;
        var positive=Close(low,horizontal?box.Left:box.Bottom);
        var level=positive?high:low;
        var min=horizontal?box.Bottom:box.Left;
        var max=horizontal?box.Top:box.Right;
        var tolerance=Rules.StationTolerance*g.Scale;
        var seats=g.Lines.Where(e=>e.Aligned(!horizontal) && Math.Abs(e.Start[i]-level)<=tolerance &&
            Math.Abs(e.End[i]-level)<=tolerance).Select(e=>(e.Start[j],e.End[j])).ToArray();
        // D172 轮廓也可能通过斜边过渡到台阶，台阶处不一定有沿整个台面的直线。
        foreach(var side in new[]{-1,1})
        {
            var limit=side<0?min:max;
            foreach(var flank in g.Lines.Where(e=>e.Entity is IEdge && e.Aligned(horizontal) && Close(e.Start[j],limit) &&
                (Close(e.Start[i],level) || Close(e.End[i],level))))
            {
                var corner=Close(flank.Start[i],level)?flank.Start:flank.End;
                var far=ReferenceEquals(corner,flank.Start)?flank.End:flank.Start;
                if((positive?far[i]-level:level-far[i])<=tolerance) continue;
                if(g.Lines.Any(e=>e.Entity is IEdge && !e.Aligned(horizontal) && !e.Aligned(!horizontal) &&
                    (ProjectedEdge.SamePoint(corner,e.Start) && Close(e.End[i],positive?low:high) ||
                     ProjectedEdge.SamePoint(corner,e.End) && Close(e.Start[i],positive?low:high)))) return side;
            }
        }
        if(seats.Length==0 || Rules.ContinuousShoulder(min,max,tolerance,seats)) return 0;
        foreach(var side in new[]{-1,1})
        {
            var limit=side<0?min:max;
            if(!g.Lines.Any(e=>e.Aligned(horizontal) && Close(e.Start[j],limit) &&
                Rules.SameLinearExtent(Math.Min(e.Start[i],e.End[i]),Math.Max(e.Start[i],e.End[i]),low,high,tolerance))) continue;
            foreach(var wall in g.Lines.Where(e=>e.Aligned(horizontal) &&
                e.Start[j]>min+tolerance && e.Start[j]<max-tolerance))
            {
                var bottom=Math.Min(wall.Start[i],wall.End[i]);
                var top=Math.Max(wall.Start[i],wall.End[i]);
                if(Math.Abs((positive?bottom:top)-level)>tolerance || top-bottom<=EntityTolerance) continue;
                if(Rules.ContinuousShoulder(limit,wall.Start[j],tolerance,seats)) return side;
            }
        }
        return 0;
    }

    private bool CopyShoulder(ViewGeometry g,IView sourceView,LinearSpan span,bool horizontal,double lo,double hi,int side)
    {
        var source=span.Dimension;
        if(DimensionParameter(source) is not IDimension model || string.IsNullOrEmpty(model.FullName) ||
            !EquivalentValue(ReadValue(source),(hi-lo)/g.Scale)) return false;
        var name=model.FullName;
        var box=g.Bounds.Inset(g.Border);
        var rail=horizontal?(side<0?box.Bottom:box.Top):(side<0?box.Left:box.Right);
        var x=horizontal?(lo+hi)/2:rail+side*pitch.First;
        var y=horizontal?rail+side*pitch.First:(lo+hi)/2;
        if(!CanPlace(x,y)) return false;
        bool Same(IDisplayDimension other)=>DimensionParameter(other)?.FullName==name;
        if(Dimensions(g.View).Any(Same)) return false;
        document.ClearSelection2(true);
        try
        {
            if(!span.Annotation.Select3(false,null)) return false;
            DrawingSheetLayout.PlaceNativeAnnotation(document,
                ()=>((IDrawingDoc)document).DragModelDimension(g.View.GetName2(),1,x,y,0));
            var copy=Dimensions(g.View).FirstOrDefault(Same);
            if(copy==null) return false;
            bool accepted=false;
            try
            {
                if(copy.GetAnnotation() is not IAnnotation a ||
                    a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || !CanReplacePlainDimension(copy) ||
                    !EquivalentValue(ReadValue(copy),(hi-lo)/g.Scale) || DisplayText(copy)!=DisplayText(source)) return false;
                var endpoints=ReadLinearSpans(g.View,new[]{copy}).Any(s=>s.Horizontal==horizontal &&
                    Rules.SameLinearExtent(s.Start,s.End,lo,hi,Rules.StationTolerance*g.Scale));
                if(!Rules.VerifiedShoulderReference(name,DimensionParameter(copy)?.FullName,a.IsDangling(),
                    DisplayFeature(g.View,copy)!=null,endpoints)) return false;
                var copyKey=copy.GetNameForSelection();
                var oldKey=source.GetNameForSelection();
                if(string.IsNullOrEmpty(copyKey) || string.IsNullOrEmpty(oldKey) || copyKey==oldKey ||
                    g.View.ReferencedDocument is not IModelDoc2 referenced) return false;
                var modelPath=referenced.GetPathName();
                var config=g.View.ReferencedConfiguration;
                if(string.IsNullOrEmpty(modelPath) || string.IsNullOrEmpty(config)) return false;
                span.Annotation.Visible=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                accepted=span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                if(accepted) movedShoulders.Add((copyKey,oldKey,g.View.GetName2(),sourceView.GetName2(),modelPath,config,horizontal,(hi-lo)/g.Scale,lo,hi,
                    g.View.ModelToViewTransform.ArrayData as double[]));
                return accepted;
            }
            finally { if(!accepted) HideDimension(copy); }
        }
        finally { document.ClearSelection2(true); }
    }

    private readonly List<(string Target,string Source,string TargetView,string SourceView,string Model,string Config,
        bool Horizontal,double Size,double Low,double High,double[] Matrix)> movedShoulders=new();

    internal void VerifyLinearTransfers(DrawingReadback saved,List<string> findings)
    {
        VerifyFlatWidths(saved,findings);
        if(movedShoulders.Count==0) return;
        var keys=new HashSet<string>(movedShoulders.SelectMany(m=>new[]{m.Target,m.Source}));
        var viewNames=new HashSet<string>(movedShoulders.SelectMany(m=>new[]{m.TargetView,m.SourceView}));
        var visible=saved.Views.Where(view=>viewNames.Contains(saved.ViewName(view))).SelectMany(view=>saved.Dimensions(view)
                .Where(d=>saved.Annotation(d) is IAnnotation a && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                .Select(d=>(Dim:d,Name:saved.SelectionName(d),View:view))).Where(e=>keys.Contains(e.Name))
            .ToLookup(e=>e.Name);
        foreach(var item in movedShoulders)
        {
            var shown=visible[item.Target].ToArray();
            if(shown.Length==1 && !visible[item.Source].Any())
            {
                var d=shown[0].Dim;
                var a=saved.Annotation(d);
                var i=item.Horizontal?0:1;
                if(saved.Dangling(a))
                    throw new DrawingToolException("D111 迁移后的台肩尺寸已失联，本件未提交。");
                var view=shown[0].View;
                // 复开只核对本次原生迁移时记录的完整选择名、源模型与配置。只读草稿不再访问模型参数对象。
                if(view.ReferencedDocument is not IModelDoc2 owner || !DrawingEngine.SamePath(owner.GetPathName(),item.Model) ||
                    !string.Equals(view.ReferencedConfiguration,item.Config,StringComparison.OrdinalIgnoreCase))
                    throw new DrawingToolException("D111 迁移后的台肩尺寸指向其他模型参数，本件未提交。");
                if(Rules.ProjectLinearStations(item.Matrix,view.ModelToViewTransform?.ArrayData as double[],
                    i,item.Low,item.High,out var axis,out var lo,out var hi) && axis==i && !saved.Overridden(d) &&
                    EquivalentValue(saved.ProjectionSpan(d),item.Size) && saved.ArrowPairs.TryGetValue(d,out var pair) &&
                    Close(pair.First[1-i],pair.Last[1-i]) &&
                    Rules.SameLinearExtent(Math.Min(pair.First[i],pair.Last[i]),
                        Math.Max(pair.First[i],pair.Last[i]),lo,hi,EntityTolerance)) continue;
            }
            findings.Add("D111 复开未能确认台肩尺寸 "+Millimetres(item.Size)+" 的唯一显示、方向及关联，请复核。");
        }
    }
}
