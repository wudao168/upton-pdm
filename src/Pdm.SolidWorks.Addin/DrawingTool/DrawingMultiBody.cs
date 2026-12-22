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
    // MB01～03 仅缓存本次生成或本次只读检查的实体身份，不切换配置，不改变隐藏状态。
    private sealed class BodySet
    {
        internal IBody2[] Visible,Hidden;
        internal bool Unknown;
        internal bool Separate => Unknown || Visible.Length>1 || Hidden.Length>0;
    }
    private readonly Dictionary<(IModelDoc2,string),BodySet> bodySets=new();
    private BodySet OrdinaryBodies(IView view,object[] visible=null)
    {
        if(view?.ReferencedDocument is not IModelDoc2 doc || doc is not IPartDoc part) return null;
        var cfg=view.ReferencedConfiguration;
        if(bodySets.TryGetValue((doc,cfg),out var cached)) return cached;
        BodySet Remember(BodySet value)=>bodySets[(doc,cfg)]=value;
        try
        {
            if(string.IsNullOrEmpty(cfg) || !string.Equals(cfg,doc.ConfigurationManager.ActiveConfiguration?.Name,StringComparison.OrdinalIgnoreCase))
                return Remember(new BodySet{Unknown=true});
            var solids=part.GetBodies2((int)swBodyType_e.swSolidBody,false) as object[];
            if(solids==null || solids.Length==0) return Remember(new BodySet{Unknown=true});
            if(solids.Length==1 || part.IsWeldment()) return Remember(null);
            var all=solids.OfType<IBody2>().ToArray();
            if(all.Length!=solids.Length) return Remember(new BodySet{Unknown=true});
            if(all.Any(b=>b.IsSheetMetal())) return Remember(null);
            visible??=part.GetBodies2((int)swBodyType_e.swSolidBody,true) as object[];
            var shown=visible?.OfType<IBody2>().ToArray();
            if(shown==null || shown.Length!=visible.Length ||
                shown.Distinct().Count()!=shown.Length || shown.Except(all).Any()) return Remember(new BodySet{Unknown=true});
            return Remember(new BodySet{Visible=shown,Hidden=all.Except(shown).ToArray()});
        }
        catch(COMException e) when(!Rules.IsDraftDisconnect(e.ErrorCode))
        {
            PluginDiagnosticLog.Record("多实体范围",e.ToString());
            return Remember(new BodySet{Unknown=true});
        }
    }

    private readonly Dictionary<IView,bool> separateViews=new();
    private bool SeparateBodies(IView view)
    {
        if(!separateViews.TryGetValue(view,out var separate))
            separateViews[view]=separate=OrdinaryBodies(view)?.Separate==true;
        return separate;
    }

    private static IBody2 SolidOwner(object entity)=>entity switch
    {
        IEdge e=>e.GetBody() as IBody2,
        IFace2 f=>f.GetBody() as IBody2,
        ISilhouetteEdge s when s.GetFace() is IFace2 wall=>wall.GetBody() as IBody2,
        _=>null
    };

    private sealed class BodySize
    {
        internal IBody2 Body;
        internal string Id;
        internal double[] Low=new double[3],High=new double[3];
        internal IFeature Seed;
        internal bool Box,Copy,Mirror,Inclined;
    }

    // 只有六个完整轴向平面的矩形体才可仅凭三向尺寸核实结构。阵列或镜像还须追溯到同一设计源。
    private BodySize ReadBodySize(IBody2 body,int number,IView view)
    {
        var size=new BodySize{Body=body,Id="实体 "+number+"「"+body.Name+"」"};
        for(int i=0;i<3;i++)
        foreach(var sign in new[]{-1,1})
        {
            if(!body.GetExtremePoint(i==0?sign:0,i==1?sign:0,i==2?sign:0,out var x,out var y,out var z)) return null;
            (sign<0?size.Low:size.High)[i]=i==0?x:i==1?y:z;
            if(sign>0 && !(size.High[i]-size.Low[i]>Rules.StationTolerance)) return null;
        }
        if(body.GetFaceCount()>EntityLimit || body.GetFaces() is not object[] faces) return size;
        var axes=new int[3];
        var features=new HashSet<IFeature>();
        int owned=0;
        foreach(var face in faces.OfType<IFace2>())
        {
            if(face.Normal is not double[] n || n.Length<3 || face.GetSurface() is not ISurface surface || !surface.IsPlane()) continue;
            var axis=Array.FindIndex(n,0,3,v=>Math.Abs(Math.Abs(v)-1)<1e-9);
            if(axis<0) size.Inclined=true;
            else axes[axis]++;
            if(faces.Length==6 && face.GetFeature() is IFeature feature) {features.Add(feature);owned++;}
        }
        size.Box=faces.Length==6 && axes.All(c=>c==2) && body.GetVertexCount()==8;
        if(!size.Box || features.Count!=1 || owned!=6) return size;
        var source=features.Single();
        // 显式公差、标记为工程图的控制尺寸均保留独立关联，不用数量前缀代替。
        bool Protected(IFeature feature)
        {
            if(!DrawingFeatureEvidence.Identify(view,feature,out var key)) return true;
            if(audit!=null && audit.Features.ProtectedFeatures.TryGetValue(key,out var saved)) return saved;
            if(audit?.IsReopenedDraft==true || view.ReferencedDocument is not IModelDoc2 model) return true;
            var left=EntityLimit;
            var protect=false;
            for(var d=feature.GetFirstDisplayDimension() as IDisplayDimension;d!=null;d=feature.GetNextDisplayDimension(d) as IDisplayDimension)
            {
                stop.ThrowIfCancellationRequested();
                if(--left<0 || d.MarkedForDrawing || DrawingFeatureEvidence.Parameter(model,feature,d)?.Tolerance?.Type!=0)
                { protect=true; break; }
            }
            if(audit!=null) audit.Features.ProtectedFeatures[key]=protect;
            return protect;
        }
        if(Protected(source)) return size;
        var type=source.GetTypeName2();
        size.Mirror=type.StartsWith("Mirror",StringComparison.Ordinal);
        if(size.Mirror || type.EndsWith("Pattern",StringComparison.Ordinal))
        {
            var parents=(source.GetParents() as object[]??Array.Empty<object>()).OfType<IFeature>()
                .Where(f=>f.GetTypeName2() is "Boss" or "BossThin" or "BaseBody" or "Extrusion").ToArray();
            if(parents.Length==1 && !Protected(parents[0])) {size.Seed=parents[0];size.Copy=true;}
        }
        else if(type is "Boss" or "BossThin" or "Extrusion") size.Seed=source;
        return size;
    }

    private sealed class BodyRail
    {
        internal ViewGeometry G;
        internal bool Horizontal;
        internal double Origin,Factor;
        internal double Model(double station)=>(station-Origin)/Factor;
        internal double Paper(double value)=>Origin+value*Factor;
        internal readonly Dictionary<(IBody2,long),IEdge> Lines=new();
    }

    // 每个站位同时保留实体身份和模型坐标。异体同站不同源，不能据此合并。
    private static long BodyStation(double value)=>(long)Math.Round(value/Rules.StationTolerance);
    private sealed class BodyLinks
    {
        private readonly Dictionary<(IBody2,long),(IBody2,long)> parent=new();
        private (IBody2,long) Root((IBody2,long) k)
        {
            while(parent.TryGetValue(k,out var p)) k=p;
            return k;
        }
        internal bool Joined(IBody2 a,double x,IBody2 b,double y)=>
            Root((a,BodyStation(x))).Equals(Root((b,BodyStation(y))));
        internal void Link(IBody2 a,double x,IBody2 b,double y)
        {
            var first=Root((a,BodyStation(x)));
            var last=Root((b,BodyStation(y)));
            if(!first.Equals(last)) parent[last]=first;
        }
    }

    private void BodyDimensions(BodySet set,ViewGeometry[] views,Dictionary<IView,LinearSpan[]> known,
        string label,List<string> findings,bool partial=false)
    {
        if(set==null) return;
        void Note(string key,bool? ok)
        {
            if(audit!=null) audit.Coverage.Set(label+key,ok);
            else if(ok!=true) findings.Add(label+key+"，请核对实体和加工基准。");
        }
        if(set.Unknown)
        {
            Note("MB02 当前配置的实体范围未核实",null);
            return;
        }
        try
        {
            foreach(var body in set.Hidden)
            {
                var warning="MB03 隐藏实体「"+body.Name+"」请确认隐藏原因及是否参与加工";
                Note(warning,null);
                if(audit!=null) findings.Add(label+warning+"。");
            }
            if(set.Visible.Length<2) return;
            var reference=views.FirstOrDefault()?.View;
            var sizes=set.Visible.Select((b,i)=>ReadBodySize(b,i+1,reference)).ToArray();
            if(sizes.Any(s=>s==null)) {Note("MB02 实体极点未能完整读取",null);return;}
            var rails=new List<BodyRail>[] {new(),new(),new()};
            var spans=known??new Dictionary<IView,LinearSpan[]>();
            var visible=new HashSet<IBody2>();
            var bodyIndex=sizes.ToDictionary(s=>s.Body);
            var uncertain=partial || set.Hidden.Length>0;
            var dimensionsByBody=new Dictionary<IView,Dictionary<object,IBody2>>();
            var angles=new HashSet<IBody2>();
            foreach(var g in views)
            {
                stop.ThrowIfCancellationRequested();
                if(g.View.IsCropped() || g.View.IsBroken() || g.View.GetDetail()!=null || g.View.GetSection()!=null ||
                    g.View.ModelToViewTransform?.ArrayData is not double[] m || m.Length<13 ||
                    !(m[12]>0) || Math.Abs(m[12]-g.Scale)>1e-8) continue;
                var dims=audit?.Dimensions(g.View)??Dimensions(g.View).ToArray();
                if(!spans.ContainsKey(g.View)) spans[g.View]=ReadLinearSpans(g.View,dims);
                if(dims.Length>=240 || dims.Any(IsOrdinate)) uncertain=true;
                var ownersByRef=dimensionsByBody[g.View]=new Dictionary<object,IBody2>();
                foreach(var d in dims.Where(d=>d.Type2==(int)swDimensionType_e.swAngularDimension))
                {
                    if(d.GetOverride() || !d.ShowDimensionValue || d.GetAnnotation() is not IAnnotation a ||
                        a.IsDangling() || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    var owners=(audit?.Attached(a)??a.GetAttachedEntities3() as object[]??Array.Empty<object>())
                        .Select(SolidOwner).Where(b=>b!=null).Distinct().ToArray();
                    if(owners.Length==2) angles.UnionWith(owners);
                }
                var edges=g.Lines.Where(e=>e.Entity is IEdge && e.Length>EntityTolerance)
                    .OrderByDescending(e=>e.Length).Select(e=>(Line:e,Owner:SolidOwner(e.Entity))).Where(p=>p.Owner!=null).ToArray();
                visible.UnionWith(edges.Select(e=>e.Owner));
                foreach(var e in edges) ownersByRef[e.Line.Entity]=e.Owner;
                // 原生总尺寸也可能关联顶点。仅对本视图确有顶点引用的情况取可见边的端点。
                if(spans[g.View].Any(s=>(audit?.Attached(s.Annotation)??s.Annotation.GetAttachedEntities3() as object[])?.Any(o=>o is IVertex)==true))
                    foreach(var entry in edges)
                    {
                        var edge=(IEdge)entry.Line.Entity;
                        if(edge.GetStartVertex() is IVertex start) ownersByRef[start]=entry.Owner;
                        if(edge.GetEndVertex() is IVertex end) ownersByRef[end]=entry.Owner;
                    }
                visible.UnionWith(g.Circles.Concat(g.Rims).Concat(g.EndArcs).Select(c=>SolidOwner(c.Entity)).Where(b=>b!=null));
                for(int i=0;i<2;i++)
                {
                    var code=Rules.ViewAxis(m,i);
                    if(code==0 || Math.Abs(Math.Abs(m[3*(Math.Abs(code)-1)+i])-1)>1e-9) continue;
                    var rail=new BodyRail{G=g,Horizontal=i==0,Origin=m[9+i],Factor=Math.Sign(code)*m[12]};
                    rails[Math.Abs(code)-1].Add(rail);
                    foreach(var item in edges)
                    {
                        var line=item.Line;
                        if(Math.Abs(line.Start[i]-line.End[i])>Rules.StationTolerance*g.Scale) continue;
                        var key=(item.Owner,BodyStation(rail.Model(line.Start[i])));
                        if(!rail.Lines.ContainsKey(key)) rail.Lines.Add(key,(IEdge)line.Entity);
                    }
                }
            }
            // 复用清晰的其他投影和剖视；不把隐藏实体、任意剖面或同名实体当成已覆盖。
            if(visible.Count<set.Visible.Length && views.Length>0)
            {
                var origin=views[0].View;
                var extra=audit?.Views??SheetModelViews((IDrawingDoc)document).ToArray();
                foreach(var v in extra.Where(v=>!DrawingSheetLayout.Isometric(v) &&
                    Equals(v.ReferencedDocument,origin.ReferencedDocument) && v.ReferencedConfiguration==origin.ReferencedConfiguration &&
                    !v.IsBroken() && !v.IsCropped() && !views.Any(g=>g.View==v && v.GetSection()==null)))
                {
                    var shape=ReadGeometry(v,true,tableOnly:true);
                    visible.UnionWith(shape.Lines.Select(l=>SolidOwner(l.Entity)).Concat(shape.Circles.Select(c=>SolidOwner(c.Entity)))
                        .Where(body=>body!=null));
                }
                if(audit==null && visible.Count<set.Visible.Length)
                foreach(var hidden in sizes.Where(s=>!visible.Contains(s.Body)))
                {
                    stop.ThrowIfCancellationRequested();
                    var used=false;
                    foreach(var g in SectionMothers(views.Where(g=>g.View.GetSection()==null && g.View.GetDetail()==null),g=>g.View))
                    {
                        var rim=g.Circles.FirstOrDefault(c=>c.Axis!=null && Enumerable.Range(0,3).All(i=>
                            Math.Abs(c.Axis[3+i])>.999999 || c.Axis[i]>hidden.Low[i] && c.Axis[i]<hidden.High[i]));
                        if(rim.Entity==null) continue;
                        if(TryPartialSection(g,rim,cut=>cut.Lines.Any(l=>Equals(SolidOwner(l.Entity),hidden.Body)) ||
                            cut.Circles.Any(c=>Equals(SolidOwner(c.Entity),hidden.Body))))
                        { visible.Add(hidden.Body);used=true;break; }
                    }
                    if(used) break;
                }
            }
            foreach(var s in sizes)
            {
                if(!visible.Contains(s.Body))
                {
                    var key="MB10 "+s.Id+" 未核实可见轮廓，请调整投影或增加剖视";
                    Note(key,null);
                    if(audit!=null) findings.Add(label+key+"。");
                }
                if(s.Inclined) Note("MB07 "+s.Id+" 与其他实体的相对角度及设计基准",angles.Contains(s.Body)?true:null);
            }
            if(audit!=null && spans.Values.All(items=>items.Length==0) && !uncertain)
                Note("MB12 未取得可验证的实体线性尺寸，需核对实体尺寸与相互定位",null);
            for(int axis=0;axis<3;axis++)
            {
                stop.ThrowIfCancellationRequested();
                var axisName="XYZ"[axis]+" 向";
                if(rails[axis].Count==0) {Note("MB05 "+axisName+"缺少可核实投影",null);continue;}
                var links=new BodyLinks();
                var tied=new HashSet<IBody2>();
                var direct=new Dictionary<IBody2,List<IDisplayDimension>>();
                var lo=sizes.Min(b=>b.Low[axis]);
                var hi=sizes.Max(b=>b.High[axis]);
                bool Same(double a,double b)=>Math.Abs(a-b)<=Rules.StationTolerance;
                bool total=false;
                bool incomplete=uncertain;
                foreach(var rail in rails[axis])
                foreach(var span in spans[rail.G.View].Where(s=>s.Horizontal==rail.Horizontal))
                {
                    if(span.Dimension.GetOverride() || !span.Dimension.ShowDimensionValue ||
                        ReferenceOnly(span.Dimension,audit)) continue;
                    var at=audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
                    if(at?.Length!=2) {incomplete=true;continue;}
                    IBody2 Owner(object entity)=>entity!=null && dimensionsByBody[rail.G.View].TryGetValue(entity,out var ownerBody)?
                        ownerBody:SolidOwner(entity);
                    var one=Owner(at[0]);
                    var two=Owner(at[1]);
                    if(one==null || two==null || !visible.Contains(one) || !visible.Contains(two)) {incomplete=true;continue;}
                    var x=rail.Model(span.Start);
                    var y=rail.Model(span.End);
                    if(x>y) (x,y)=(y,x);
                    if(!Same(y-x,span.CapturedSpan)) {incomplete=true;continue;}
                    bool Has(IBody2 b,double p)=>rail.Lines.ContainsKey((b,BodyStation(p)));
                    if(!Equals(one,two))
                    {
                        bool forward=Has(one,x)&&Has(two,y), reverse=Has(two,x)&&Has(one,y);
                        if(forward==reverse) {incomplete=true;continue;}
                        if(reverse) (one,two)=(two,one);
                        tied.Add(one);
                        tied.Add(two);
                    }
                    links.Link(one,x,two,y);
                    if(Same(lo,x) && Same(hi,y)) total=true;
                    if(!Equals(one,two)) continue;
                    if(!bodyIndex.TryGetValue(one,out var owner) || !Same(owner.Low[axis],x) || !Same(owner.High[axis],y)) continue;
                    if(!direct.TryGetValue(one,out var list)) direct.Add(one,list=new());
                    list.Add(span.Dimension);
                }
                bool Clear(BodySize s)=>rails[axis].Any(r=>r.Lines.ContainsKey((s.Body,BodyStation(s.Low[axis]))) &&
                    r.Lines.ContainsKey((s.Body,BodyStation(s.High[axis]))));
                bool Place(BodySize a,double x,BodySize b,double y,int count=1)
                {
                    if(audit!=null || Same(x,y) || links.Joined(a.Body,x,b.Body,y)) return false;
                    foreach(var r in rails[axis])
                    {
                        if(!r.Lines.TryGetValue((a.Body,BodyStation(x)),out var first) ||
                            !r.Lines.TryGetValue((b.Body,BodyStation(y)),out var second)) continue;
                        var px=r.Paper(x);
                        var py=r.Paper(y);
                        var inset=r.G.Bounds.Inset(r.G.Border);
                        var offset=r.Horizontal ? (r.G==layoutTop?-Offset:Offset) :
                            ((px+py)/2>inset.Y?-Offset:Offset);
                        if(!AddLinear(r.G,first,second,Math.Abs(y-x),r.Horizontal,offset,midpoint:(px+py)/2,
                            prepare:d=>{ if(count>1) d.SetText(TextPrefix,Rules.RepeatedSizePrefix(count)); },
                            verify:d=>d.ShowDimensionValue && !d.GetOverride() && Rules.FilletCountMatches(d.GetText(TextPrefix),count) &&
                                d.GetAnnotation() is IAnnotation note && note.GetAttachedEntities3() is object[] pair &&
                                pair.Length==2 && pair.Contains(first) && pair.Contains(second))) continue;
                        links.Link(a.Body,x,b.Body,y);
                        if(!Equals(a.Body,b.Body)) {tied.Add(a.Body);tied.Add(b.Body);}
                        return true;
                    }
                    return false;
                }
                var seq=sizes.OrderBy(b=>b.Low[axis]).ThenByDescending(b=>b.High[axis]).ToArray();
                var left=seq[0];
                var right=seq.OrderByDescending(s=>s.High[axis]).First();
                if(!total && !incomplete) total=Place(left,lo,right,hi);
                // MB05 全跨须有直接关联，已有坐标链则由 DC02 逐站判定，不用单体尺寸之和作总尺寸。
                if(!total && !links.Joined(left.Body,lo,right.Body,hi) && audit==null)
                    Note("MB05 "+axisName+"整体外形未确认",null);
                var grouped=new HashSet<BodySize>();
                var bySeed=seq.Where(s=>s.Seed!=null).ToLookup(s=>s.Seed);
                foreach(var item in seq)
                {
                    stop.ThrowIfCancellationRequested();
                    if(grouped.Contains(item)) continue;
                    bool Known(BodySize b)=>links.Joined(b.Body,b.Low[axis],b.Body,b.High[axis]);
                    bool SameBox(BodySize b)=>item.Box && item.Seed!=null && Equals(item.Seed,b.Seed) &&
                        Enumerable.Range(0,3).All(i=>Same(item.High[i]-item.Low[i],b.High[i]-b.Low[i]));
                    var copies=item.Seed==null?Array.Empty<BodySize>():bySeed[item.Seed].Where(SameBox).ToArray();
                    // 合注必须有实际复制特征，禁止仅凭相同长宽高合并独立拉伸或独立公差。
                    if(copies.Length>1 && copies.Count(c=>!c.Copy)==1 && copies.All(Clear) &&
                        copies.All(c=>!c.Mirror || copies.Any(seed=>!seed.Copy && Enumerable.Range(0,3).Count(i=>
                            !Same(c.Low[i],seed.Low[i]))==1)))
                    {
                        var existing=copies.Where(c=>direct.ContainsKey(c.Body)).SelectMany(c=>direct[c.Body]).ToArray();
                        var matched=existing.Length==1 && Rules.FilletCountMatches(audit?.Prefix(existing[0])??
                            existing[0].GetText(TextPrefix),copies.Length);
                        if(matched || existing.Length==0 && !incomplete && copies.All(c=>!Known(c)) &&
                            Place(item,item.Low[axis],item,item.High[axis],copies.Length))
                        {
                            foreach(var c in copies)
                            {
                                grouped.Add(c);
                                links.Link(c.Body,c.Low[axis],c.Body,c.High[axis]);
                                Note("MB08 "+c.Id+" "+axisName+"同源合注 "+copies.Length+" 处",true);
                            }
                            continue;
                        }
                    }
                    var ok=Known(item) || !incomplete && Clear(item) && Place(item,item.Low[axis],item,item.High[axis]);
                    Note("MB06 "+item.Id+" "+axisName+"尺寸 "+Millimetres(item.High[axis]-item.Low[axis]),
                        ok?true:!incomplete && item.Box && Clear(item)?false:null);
                }
                // 以真实相邻平面为优先。已由总长及实体宽度确定的间距不再增加闭合链。
                for(int j=1;j<seq.Length;j++)
                {
                    var a=seq[j-1];
                    var b=seq[j];
                    bool mirror=(a.Mirror || b.Mirror) && a.Seed!=null && Equals(a.Seed,b.Seed) &&
                        Same(a.Low[axis]+b.High[axis],lo+hi) && Same(a.High[axis]+b.Low[axis],lo+hi) &&
                        Enumerable.Range(0,3).Where(i=>i!=axis).All(i=>Same(a.Low[i],b.Low[i]) && Same(a.High[i],b.High[i]));
                    var id=(mirror?"MB09 ":"MB07 ")+a.Id+" 与 "+b.Id+" "+axisName;
                    var offset=b.Low[axis]-a.Low[axis];
                    if(Same(offset,0) && Same(a.High[axis],b.High[axis]))
                    {
                        Note(id+"共面关系及定位基准",null);
                        continue;
                    }
                    var x=a.High[axis];
                    var y=b.Low[axis];
                    if(mirror)
                    {
                        var center=(lo+hi)/2;
                        if(!rails[axis].Any(r=>HasFullAxis(r.G.View,!r.Horizontal,r.Paper(center))))
                        { Note(id+"镜像中心线及对称基准",null); continue; }
                        x=a.Low[axis];
                        y=b.High[axis];
                    }
                    else if(y-x<=Rules.StationTolerance)
                    {
                        if(!Same(offset,0)) x=a.Low[axis];
                        else y=b.High[axis];
                    }
                    var resolved=links.Joined(a.Body,x,b.Body,y);
                    if(!resolved && !incomplete && (!tied.Contains(a.Body) || !tied.Contains(b.Body))) resolved=Place(a,x,b,y);
                    Note(id+(mirror?"对称全距":"相对位置"),resolved?true:
                        !incomplete && (!tied.Contains(a.Body) || !tied.Contains(b.Body)) && a.Box && b.Box && Clear(a) && Clear(b)?false:null);
                }
            }
        }
        catch(COMException e) when(!Rules.IsDraftDisconnect(e.ErrorCode))
        {
            PluginDiagnosticLog.Record("多实体尺寸",e.ToString());
            Note("MB12 实体几何或尺寸引用读取不完整",null);
        }
    }
}
