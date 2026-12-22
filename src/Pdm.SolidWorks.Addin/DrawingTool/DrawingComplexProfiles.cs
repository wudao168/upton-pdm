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
    // PF01～14。只在本次、同模型配置内按实体去重。读图与出图共用选图和关联判定。
    private void ReviewComplexProfiles(IEnumerable<ViewGeometry> views,List<string> findings)
    {
        foreach(var scope in views.Where(g=>g.CurvedEdges.Count>0 || g.Arcs.Count>0)
            .Where(g=>g.Scale>0 && g.View.ReferencedDocument is IPartDoc && !g.View.IsFlatPatternView() &&
                !g.View.IsBroken() && !g.View.IsCropped() && g.View.GetSection()==null &&
                g.View.GetDetail()==null && !DrawingSheetLayout.Isometric(g.View))
            .GroupBy(g=>(g.View.ReferencedDocument,g.View.ReferencedConfiguration)))
        {
            ReviewCurvedSteps(scope,findings);
            var seen=new HashSet<IEdge>();
            var walls=new HashSet<IFace2>();
            var pending=new Dictionary<IEdge,string>();
            foreach(var g in scope)
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    if(g.View.ModelToViewTransform?.ArrayData is not double[] m || m.Length<13) continue;
                    var label=g.View.GetName2()+" · ";
                    ReviewCompoundArcs(g,walls,findings);
                    if(g.CurvedEdges.Count==0) continue;
                    var visible=new HashSet<object>(g.CurvedEdges);
                    visible.UnionWith(g.Lines.Select(l=>l.Entity));
                    visible.UnionWith(g.Arcs.Where(a=>a.TrueShape).Select(a=>a.Edge));
                    var complete=new Dictionary<IFace2,HashSet<object>>();
                    bool TrueLoop(IFace2 f,IEdge edge)
                    {
                        if(!complete.TryGetValue(f,out var set))
                        {
                            complete[f]=set=new();
                            if(f.Normal is double[] n && n.Length>=3 &&
                                Rules.TrueShape(n[0]*m[2]+n[1]*m[5]+n[2]*m[8]) &&
                                f.GetSurface() is ISurface plane && plane.IsPlane() && f.GetLoops() is object[] loops)
                                foreach(var loop in loops.OfType<ILoop2>())
                                    if(loop.GetEdges() is object[] ring && ring.Length<=EntityLimit && ring.All(visible.Contains))
                                        set.UnionWith(ring);
                        }
                        return set.Contains(edge);
                    }
                    var curves=new List<(IEdge Edge,ICurve Curve,bool Ellipse)>();
                    foreach(var edge in g.CurvedEdges.OfType<IEdge>())
                    {
                        stop.ThrowIfCancellationRequested();
                        if(seen.Contains(edge) || edge.GetCurve() is not ICurve curve) continue;
                        var ellipse=curve.IsEllipse();
                        if(!ellipse && !curve.IsBcurve()) continue;
                        var faces=AdjacentFaces(edge).ToArray();
                        // 斜孔或相交孔口交给 H84～87，不能由一条椭圆边推断椭圆槽。
                        if(faces.Any(f=>f.FaceInSurfaceSense() && f.GetSurface() is ISurface s &&
                            (s.IsCylinder() || s.IsCone()))) continue;
                        if(!faces.Any(f=>TrueLoop(f,edge)))
                        {
                            pending[edge]=label+(ellipse?"椭圆":"样条");
                            continue;
                        }
                        pending.Remove(edge);
                        seen.Add(edge);
                        curves.Add((edge,curve,ellipse));
                    }
                    if(curves.Count>0) ReviewCurveStations(g,m,curves,findings);
                }
                catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
                {
                    RecordNativeAnnotation("异形轮廓",g.View,ex);
                    var issue=g.View.GetName2()+" · PF14 曲线或实体关联读取不完整";
                    audit?.Coverage.Set(issue,null);
                    findings.Add(issue+"，请核实真形投影和控制尺寸。");
                }
            }
            foreach(var group in pending.Values.GroupBy(s=>s))
            {
                var issue=group.Key+" "+group.Count()+" 条 · PF01/10 未核实完整真形";
                audit?.Coverage.Set(issue,null);
                findings.Add(issue+"，请核对辅助视图或形状变化处的剖面。");
            }
        }
    }

    // PF04～05 仅用真实共顶点判相接。共圆分段、相切过渡和折角分别处理。
    private void ReviewCompoundArcs(ViewGeometry g,HashSet<IFace2> walls,List<string> findings)
    {
        var arcs=g.Arcs.Where(a=>a.TrueShape && a.FaceOn && a.Radius>Rules.StationTolerance).ToArray();
        if(arcs.Length<2 || arcs.Length>EntityLimit) return;
        // 普通孔、孤立圆角和槽端不查原生顶点。纸面相邻只用于筛选，随后仍要求同一个实体顶点。
        var near=arcs.SelectMany(a=>new[]{a.Start,a.End}.Select(p=>(Point:p,Arc:a)))
            .OrderBy(x=>x.Point[0]).ToArray();
        var tol=Rules.StationTolerance*g.Scale;
        var candidates=new HashSet<IEdge>();
        for(int i=0;i<near.Length;i++)
            for(int j=i+1;j<near.Length && near[j].Point[0]-near[i].Point[0]<=tol;j++)
                if(Math.Abs(near[j].Point[1]-near[i].Point[1])<=tol && Math.Abs(near[j].Point[2]-near[i].Point[2])<=tol)
                { candidates.Add(near[i].Arc.Edge); candidates.Add(near[j].Arc.Edge); }
        if(candidates.Count<2) return;
        var ends=new Dictionary<IVertex,List<ProjectedArc>>();
        foreach(var arc in arcs.Where(a=>candidates.Contains(a.Edge)))
        {
            foreach(var v in new[]{arc.Edge.GetStartVertex(),arc.Edge.GetEndVertex()}.OfType<IVertex>())
            {
                if(!ends.TryGetValue(v,out var list)) ends[v]=list=new();
                list.Add(arc);
            }
        }
        foreach(var joint in ends.Where(x=>x.Value.Count==2))
        {
            var a=joint.Value[0];
            var b=joint.Value[1];
            if(Equals(a.Edge,b.Edge)) continue;
            var dx=(a.Center[0]-b.Center[0])/g.Scale;
            var dy=(a.Center[1]-b.Center[1])/g.Scale;
            var distance=Math.Sqrt(dx*dx+dy*dy);
            if(distance<=Rules.StationTolerance) continue;
            var common=AdjacentFaces(a.Edge).Intersect(AdjacentFaces(b.Edge))
                .FirstOrDefault(f=>IsPerpendicularPlane(f,a.Rim.Axis));
            if(common==null) continue;
            // 圆心距接近半径和或差还不够，实际连接点处的两条半径也须共线。
            var jointPoint=new[]{a.Start,a.End}.FirstOrDefault(p=>new[]{b.Start,b.End}.Any(q=>
                Math.Abs(p[0]-q[0])<=tol && Math.Abs(p[1]-q[1])<=tol && Math.Abs(p[2]-q[2])<=tol));
            if(jointPoint==null) continue;
            var cross=(jointPoint[0]-a.Center[0])*(jointPoint[1]-b.Center[1])-
                (jointPoint[1]-a.Center[1])*(jointPoint[0]-b.Center[0]);
            var tangent=Math.Abs(cross)<=1e-8*a.Radius*b.Radius*g.Scale*g.Scale &&
                Math.Min(Math.Abs(distance-a.Radius-b.Radius),
                Math.Abs(distance-Math.Abs(a.Radius-b.Radius)))<=Rules.StationTolerance;
            foreach(var arc in joint.Value)
            {
                var wall=AdjacentFaces(arc.Edge).FirstOrDefault(f=>!Equals(f,common) &&
                    f.GetSurface() is ISurface s && s.IsCylinder() && s.CylinderParams is double[] p &&
                    p.Length>=7 && SameAxis(p,arc.Rim.Axis) && EquivalentValue(p[6],arc.Radius));
                if(wall!=null && walls.Add(wall))
                    CheckProfileRound(g,arc,tangent?"PF05 相切圆弧":"PF04 连续圆弧",findings);
                else if(wall==null)
                {
                    var issue=g.View.GetName2()+" · PF04 请核对连续圆弧 R"+Millimetres(arc.Radius)+" 的实际支承面及关联";
                    audit?.Coverage.Set(issue,null);
                    findings.Add(issue+"。");
                }
            }
            if(tangent) continue;
            if(audit==null) continue;
            var vertex=g.Vertices.FirstOrDefault(v=>Equals(v.Entity,joint.Key));
            var key=g.View.GetName2()+" · PF04 非相切圆弧交点 "+Millimetres(a.Radius)+" / "+Millimetres(b.Radius);
            if(vertex.Entity!=null) key+="（"+Millimetres((vertex.X-g.Bounds.Left)/g.Scale)+"，"+
                Millimetres((vertex.Y-g.Bounds.Bottom)/g.Scale)+"）";
            var linked=vertex.Entity!=null && new[]{true,false}.All(h=>audit.Dimensions(g.View).Any(d=>
                audit.Kind(d)==(h?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension)
                && Qualified(g.View,d) && audit.Attached(audit.Annotation(d)).Contains(joint.Key)));
            audit?.Coverage.Set(key,linked?true:null);
            if(!linked) findings.Add(key+" 请核对交点的两向定位。");
        }
    }

    private void ReviewCurveStations(ViewGeometry g,double[] matrix,
        List<(IEdge Edge,ICurve Curve,bool Ellipse)> curves,List<string> findings)
    {
        var box=g.Bounds.Inset(g.Border);
        var name=g.View.GetName2()+" · ";
        var dims=(audit?.Dimensions(g.View)??Dimensions(g.View).ToArray()).Where(d=>audit!=null?
            Qualified(g.View,d):d.GetAnnotation() is IAnnotation a && !a.IsDangling() && d.ShowDimensionValue &&
            !d.GetOverride() && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
            !ModelSketchSource(g.View,d,a,audit)).ToArray();
        var spans=ReadLinearSpans(g.View,dims);
        var links=spans.Select(s=>(H:s.Horizontal,A:s.Start,B:s.End)).ToList();
        var datum=new[]{LocationOrigin(g,true,null),LocationOrigin(g,false,null)};
        var tol=Rules.StationTolerance*g.Scale;
        var vertices=g.Vertices.Where(v=>v.Entity is IVertex).ToLookup(v=>v.Entity);
        var stations=new HashSet<(object Vertex,int Axis)>();
        var refs=new Dictionary<IDisplayDimension,object[]>();
        object[] Attached(IDisplayDimension d)
        {
            if(!refs.TryGetValue(d,out var entities))
                refs[d]=entities=audit!=null?audit.Attached(audit.Annotation(d)):
                    (d.GetAnnotation() as IAnnotation)?.GetAttachedEntities3() as object[]??Array.Empty<object>();
            return entities;
        }
        void Check(string label,bool verified)
        {
            audit?.Coverage.Set(name+label,verified?true:null);
            if(!verified) findings.Add(name+label+"，请核对原生尺寸及设计依据。");
        }
        for(int i=0;i<2;i++)
            if(datum[i] is Anchor origin)
                links.AddRange(ProfileEvidence(g,i==0).Where(p=>Rules.DatumStation(p.Origin,Coordinate(origin,i==0),g.Scale))
                    .Select(p=>(i==0,p.Origin,p.Target)));
        bool Located(int i,double point)=>datum[i] is Anchor basis &&
            Rules.ProfilePath(Coordinate(basis,i==0),point,g.Scale,links.Where(p=>p.H==(i==0)).Select(p=>(p.A,p.B)));
        var index=0;
        var hasChain=dims.Any(IsOrdinate) || g.OriginalDimensions.Any(IsOrdinate);
        var endpoints=curves.Where(c=>!c.Ellipse).ToDictionary(c=>c.Edge,
            c=>(Start:c.Edge.GetStartVertex() as IVertex,End:c.Edge.GetEndVertex() as IVertex));
        var visible=endpoints.Values.Where(p=>p.Start!=null && p.End!=null && !Equals(p.Start,p.End))
            .SelectMany(p=>new[]{p.Start,p.End}).Distinct().SelectMany(v=>vertices[v]).ToArray();
        // 只计同侧同向非零站，不能按曲线段数直接决定是否密集。
        bool Crowded(bool h)
        {
            if(datum[h?0:1] is not Anchor origin) return false;
            foreach(var side in visible.GroupBy(v=>h?v.Y>=box.Y:v.X<=box.X))
            {
                double last=double.NegativeInfinity;
                int count=0;
                foreach(var value in side.Select(v=>Coordinate(v,h)).OrderBy(x=>x))
                {
                    if(Math.Abs(value-Coordinate(origin,h))<=tol || value-last<=tol) continue;
                    if(Rules.PreferChain(++count) || value-last<Rules.StationReadSpace) return true;
                    last=value;
                }
            }
            return false;
        }
        var sparse=!Crowded(true) && !Crowded(false);
        // 孤立文字表不能抵扣逐点关联。表中行次序必须来自设计点号，并由独立原生定位交叉证明。
        var indexed=new HashSet<object>();
        string Specification(string field)
        {
            if(g.View.ReferencedDocument is not IModelDoc2 model || string.IsNullOrWhiteSpace(g.View.ReferencedConfiguration)) return "";
            foreach(var cfg in new[]{g.View.ReferencedConfiguration,""})
            {
                var properties=model.Extension.CustomPropertyManager[cfg];
                if(properties==null) continue;
                properties.Get4(field,true,out var raw,out var resolved);
                var text=(string.IsNullOrWhiteSpace(resolved)?raw:resolved)?.Trim();
                if(!string.IsNullOrEmpty(text) && text.IndexOfAny(new[]{'$','='})<0) return text;
            }
            return "";
        }
        var order=System.Text.RegularExpressions.Regex.Split(Specification("轮廓点序"),@"[\s,，、;；→]+")
            .Where(x=>x.Length>0).ToArray();
        var request=Specification("轮廓坐标表");
        var discrete=order.Length>0 || (request!="" && request!="否" && request!="无" && request!="0");
        if(discrete && (visible.Length==0 || datum.Any(x=>!x.HasValue)))
            Check("PF09 已指定离散加工，未取得可核实的实体端点或两向基准",false);
        if((discrete || !sparse) && visible.Length>0 && datum[0] is Anchor dx && datum[1] is Anchor dy && g.Scale>0)
        {
            var tags=(g.View.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>()
                .ToLookup(n=>n.GetText()?.Trim()??"",StringComparer.Ordinal);
            bool Bound(Anchor point,bool horizontal,Anchor origin)
            {
                var at=Coordinate(point,horizontal);
                var zero=Coordinate(origin,horizontal);
                if(Rules.DatumStation(at,zero,g.Scale)) return Equals(origin.Entity,point.Entity) ||
                    origin.Entity is IEdge edge && (Equals(edge.GetStartVertex(),point.Entity) || Equals(edge.GetEndVertex(),point.Entity));
                if(!Located(horizontal?0:1,at)) return false;
                return spans.Any(s=>s.Horizontal==horizontal && Attached(s.Dimension).Contains(point.Entity) &&
                    (Math.Abs(s.Start-at)<=tol || Math.Abs(s.End-at)<=tol)) || audit!=null && dims.Any(d=>
                    Attached(d).Contains(point.Entity) && audit.CheckedOrdinates.TryGetValue(d,out var proof) &&
                    proof.Direction==(int)(horizontal?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension) &&
                    Math.Abs(proof.Origin-zero)<=tol && Math.Abs(proof.Target-at)<=tol);
            }
            foreach(var t in (g.View.GetTableAnnotations() as object[]??Array.Empty<object>()).OfType<ITableAnnotation>())
            {
                if(t is IHoleTableAnnotation or IBomTableAnnotation || t.RowCount!=visible.Length+1 || t.ColumnCount<3 ||
                    t.GetAnnotation() is not IAnnotation note || note.IsDangling() ||
                    note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    audit!=null && !audit.OnPaper(note) || Enumerable.Range(0,3).Any(c=>t.get_ColumnHidden(c)) ||
                    !string.Equals(t.get_DisplayedText2(0,1,false)?.Trim(),"X",StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(t.get_DisplayedText2(0,2,false)?.Trim(),"Y",StringComparison.OrdinalIgnoreCase)) continue;
                var rowKeys=new HashSet<string>();
                var matched=new HashSet<object>();
                for(int j=1;j<t.RowCount;j++)
                {
                    var id=t.get_DisplayedText2(j,0,false)?.Trim();
                    if(string.IsNullOrEmpty(id) || t.get_RowHidden(j) || !rowKeys.Add(id) || !ReadXY(t,j,out var x,out var y)) break;
                    var hit=visible.Where(p=>Math.Abs(p.X-dx.X-x*g.Scale)<=tol && Math.Abs(p.Y-dy.Y-y*g.Scale)<=tol).Take(2).ToArray();
                    if(order.Length>0 && (order.Length!=visible.Length || order[j-1]!=id)) break;
                    if(hit.Length!=1 || !Bound(hit[0],true,dx) || !Bound(hit[0],false,dy)) break;
                    var labels=tags[id].Take(2).ToArray();
                    if(labels.Length!=1 || labels[0].GetAnnotation() is not IAnnotation tag || tag.IsDangling() ||
                        tag.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || audit!=null && !audit.OnPaper(tag) ||
                        !(tag.GetAttachedEntities3() is object[] tagRefs) || !tagRefs.Contains(hit[0].Entity) ||
                        !matched.Add(hit[0].Entity)) break;
                }
                if(matched.Count==visible.Length) { indexed=matched;break; }
            }
            Check("PF09 轮廓表的实体、方向、基准及逐点坐标",indexed.Count==visible.Length);
            if(discrete) Check("PF09 设计点序",order.Length==visible.Length && indexed.Count==visible.Length);
        }
        foreach(var item in curves)
        {
            stop.ThrowIfCancellationRequested();
            ++index;
            var edge=item.Edge;
            if(item.Ellipse)
            {
                var key="PF06 椭圆 "+index+" · ";
                if(!Equals(edge.GetStartVertex(),edge.GetEndVertex()))
                { Check(key+"截取弧段的起止和母椭圆参数",false); continue; }
                if(item.Curve.GetEllipseParams() is not double[] data ||
                    !Rules.ProfileEllipse(data,matrix,out var center,out var horizontal,out var degrees))
                { Check(key+"中心及轴向无法核实",false); continue; }
                var bound=dims.Where(d=>Attached(d).Contains(edge)).ToArray();
                var tilted=degrees>1e-6 && Math.Abs(degrees-90)>1e-6;
                bool Axis(double length,bool h)=>bound.Any(d=>
                {
                    var type=audit?.Kind(d)??g.SheetKind(d);
                    if(!EquivalentValue(audit?.Value(d)??ReadValue(d),length)) return false;
                    if(tilted) return type==swDimensionType_e.swLinearDimension && !EquivalentValue(2*data[3],2*data[7]);
                    var c=center[h?0:1];
                    var r=length*g.Scale/2;
                    return spans.Any(s=>Equals(s.Dimension,d) && s.Horizontal==h &&
                        Rules.SameLinearExtent(s.Start,s.End,c-r,c+r,tol));
                });
                Check(key+"长轴 "+Millimetres(2*data[3]),Axis(2*data[3],horizontal));
                Check(key+"短轴 "+Millimetres(2*data[7]),Axis(2*data[7],!horizontal));
                Check(key+"中心定位",Located(0,center[0]) && Located(1,center[1]) &&
                    new[]{true,false}.All(h=>spans.Any(s=>s.Horizontal==h && bound.Contains(s.Dimension) &&
                        (Math.Abs(s.Start-center[h?0:1])<=tol || Math.Abs(s.End-center[h?0:1])<=tol))));
                if(tilted) Check(key+"长轴方向",bound.Any(d=>(audit?.Kind(d)??g.SheetKind(d))==
                    swDimensionType_e.swAngularDimension && Rules.ProfileDirection(audit?.Value(d)??ReadValue(d),degrees)));
                continue;
            }
            var title="PF07/08 样条 "+index+" · ";
            if(dims.Any(d=>(audit?.Kind(d)??g.SheetKind(d)) is
                (swDimensionType_e.swRadialDimension or swDimensionType_e.swDiameterDimension) &&
                Attached(d).Contains(edge)))
                Check(title+"发现指向样条的半径或直径，不能作为曲线尺寸",false);
            var (start,end)=endpoints[edge];
            if(start==null || end==null || Equals(start,end))
            { Check(title+"闭合或端点不明，核对极值和设计控制点",false); continue; }
            foreach(var v in new[]{start,end})
            {
                var vertex=vertices[v].FirstOrDefault();
                if(vertex.Entity==null) { Check(title+"端点在当前投影的可见性",false);continue; }
                for(int i=0;i<2;i++)
                {
                    if(!stations.Add((v,i))) continue;
                    var h=i==0;
                    var at=Coordinate(vertex,h);
                    var key=title+(Equals(v,start)?"起点":"终点")+(h?" X":" Y");
                    if(datum[i] is not Anchor origin || origin.Entity==null) { Check(key+" 基准",false);continue; }
                    var zero=Coordinate(origin,h);
                    var ok=indexed.Contains(v) || Located(i,at);
                    // 不将同站的其他轮廓误认成已关联，也不在已有链之外封闭尺寸。
                    if(ok && !indexed.Contains(v) && !Rules.DatumStation(at,zero,g.Scale))
                        ok=spans.Any(s=>s.Horizontal==h && Attached(s.Dimension).Contains(v) &&
                            (Math.Abs(s.Start-at)<=tol || Math.Abs(s.End-at)<=tol)) ||
                            ProfileEvidence(g,h).Any(p=>Math.Abs(p.Origin-zero)<=tol && Math.Abs(p.Target-at)<=tol);
                    else if(!ok && audit==null && (origin.Entity is IEdge or IVertex) && box.Valid &&
                        !SeparateBodies(g.View) && !Equals(origin.Entity,v) && sparse && !hasChain && !dims.Any(d=>Attached(d).Contains(v) &&
                            (g.SheetKind(d)==swDimensionType_e.swLinearDimension ||
                            g.SheetKind(d)==(h?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension))))
                    {
                        var side=(h?vertex.Y>=box.Y:vertex.X<=box.X)?1:-1;
                        ok=AddLinear(g,origin.Entity,v,Math.Abs(at-zero)/g.Scale,h,side*pitch.First,
                            midpoint:(at+zero)/2,verify:d=>d.ShowDimensionValue && !d.GetOverride() &&
                            d.GetAnnotation() is IAnnotation note && !note.IsDangling() &&
                            note.GetAttachedEntities3() is object[] r && r.Contains(origin.Entity) && r.Contains(v));
                        if(ok) { links.Add((h,zero,at)); RequireProfileSpan(g,h,zero,at); }
                    }
                    Check(key,ok);
                }
            }
            Check(title+"核对极值、设计控制点和曲线定义",false);
        }
    }
}
