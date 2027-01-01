using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // D226 只保护已核对的特征全距。仅凭数值或恰好居中不推断对称。
    private bool SymmetricSpan(ViewGeometry g,LinearSpan span)
    {
        var h=span.Horizontal;
        var b=g.Bounds.Inset(g.Border);
        var center=h?b.X:b.Y;
        var tol=Rules.StationTolerance*g.Scale;
        bool Extent(double a,double z)=>Rules.SameLinearExtent(span.Start,span.End,Math.Min(a,z),Math.Max(a,z),tol);
        if(Rules.KeepDirectSpan(span.Start,span.End,center,g.Scale,true,false) &&
            raisedWidths.TryGetValue(g.View,out var widths) &&
            widths.Any(w=>w.Horizontal==h && w.Shoulder && Extent(w.Low,w.End)) &&
            RaisedWidthEvidence(span.Annotation)) return true;
        if(featureSpans.TryGetValue(g.View,out var required) &&
            required.Any(r=>r.Horizontal==h && r.Direct && Extent(r.Low,r.High)) &&
            RaisedWidthEvidence(span.Annotation)) return true;
        if(!Rules.KeepDirectSpan(span.Start,span.End,center,g.Scale,true,false)) return false;
        if(g.Circles.Count<2) return false;
        foreach(var a in g.Circles.Where(p=>Rules.DatumStation(Coordinate(p,h),span.Start,g.Scale)))
        foreach(var z in g.Circles.Where(p=>Rules.DatumStation(Coordinate(p,h),span.End,g.Scale)))
            if(Rules.MirrorStations(Coordinate(a,h),Coordinate(z,h),Coordinate(a,!h),Coordinate(z,!h),
                a.Diameter,z.Diameter,center,g.Scale) && PairedSpan(g,span,h,a,z) && HasFullAxis(g.View,!h,center))
                return true;
        return false;
    }

    private readonly Dictionary<IView,List<(bool Horizontal,double Low,double High,bool Direct)>> featureSpans=new();

    private bool RequireProfileSpan(ViewGeometry g,bool h,double a,double b,bool checkSymmetry=false,bool preferDirect=false)
    {
        if(!(g.Scale>0) || Math.Abs(b-a)<=Rules.StationTolerance*g.Scale) return false;
        var body=g.Bounds.Inset(g.Border);
        var center=h?body.X:body.Y;
        var first=Math.Min(a,b);
        var last=Math.Max(a,b);
        var direct=preferDirect || Rules.KeepDirectSpan(first,last,center,g.Scale,checkSymmetry,false) &&
            HasFullAxis(g.View,!h,center);
        if(!featureSpans.TryGetValue(g.View,out var list)) featureSpans[g.View]=list=new();
        if(!list.Contains((h,first,last,direct))) list.Add((h,first,last,direct));
        return direct;
    }

    private readonly Dictionary<(IView,bool),(double Origin,double Target)[]> checkedProfileEvidence=new();
    private (double Origin,double Target)[] ProfileEvidence(ViewGeometry g,bool h)
    {
        var kind=(int)(h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
        if(audit!=null && checkedProfileEvidence.TryGetValue((g.View,h),out var saved)) return saved;
        if(audit!=null)
            return checkedProfileEvidence[(g.View,h)]=audit.Dimensions(g.View).Where(d=>audit.CheckedOrdinates.ContainsKey(d))
                .Select(d=>audit.CheckedOrdinates[d]).Where(p=>p.Direction==kind)
                .Select(p=>(p.Origin,p.Target)).ToArray();
        if(verifiedOrdinateAxes.Count==0) return Array.Empty<(double,double)>();
        var name=g.View.GetName2();
        return verifiedOrdinateAxes.Where(r=>r.View==name && r.Direction==kind)
            .SelectMany(r=>r.Stations.Select(x=>(r.Origin,x))).ToArray();
    }

    private bool ChainControl(LinearSpan s)=>!PlainLinearCandidate(s.Dimension) ||
        Rules.PreserveChainControl(s.Dimension.GetNameForSelection());

    // 孔口、螺纹及轮廓分阶段识别。只缓存实体计划，真正成功的站位由原生读回登记。
    private readonly Dictionary<(IView View,bool Horizontal),(Anchor Zero,List<Anchor> Holes)> locationPlans=new();

    private bool QueueLocations(ViewGeometry g,Anchor[] holes,Anchor zero,bool h,List<string> findings)
    {
        // 局部孔表只接管已选孔，其余站位必须和槽、台阶、外缘一起分排。
        if(!g.LinkedLocations) return false;
        var key=(g.View,h);
        if(!locationPlans.TryGetValue(key,out var plan))
            locationPlans[key]=plan=(zero,new List<Anchor>());
        if(!Rules.DatumStation(Coordinate(plan.Zero,h),Coordinate(zero,h),g.Scale))
        {
            if(DesignOrigin(g) is Anchor declared && (declared.Entity==null ||
                !Rules.DatumStation(Coordinate(plan.Zero,h),Coordinate(declared,h),g.Scale)))
            {
                findings.Add(g.View.GetName2()+" · D225 同向定位基准与指定设计基准不一致，请核对孔位。");
                return false;
            }
            PluginDiagnosticLog.Record("工程图共同零点",g.View.GetName2()+" · "+(h?"X":"Y")+" · 后续站位沿用已核实基准");
        }
        plan.Holes.AddRange(holes.Where(a=>!SkipAutomaticHoleLocation(g,a)));
        return true;
    }

    private void FlushLocationPlan(ViewGeometry g,List<string> findings)
    {
        if(!g.LinkedLocations) return;
        var body=g.Bounds.Inset(g.Border);
        var spans=ReadLinearSpans(g.View);
        var eligible=ViewChainSpans(g.View,body,spans,0);
        var required=RequiredStations(g.View,spans);
        var openings=InteriorCircles(g,FindMainCircle(g)).Where(c=>g.InternalCircle(c) || CounterboreCircle(g,c) ||
            g.OpeningFor(c).Wall!=null).ToArray();
        foreach(var h in new[]{true,false})
        {
            stop.ThrowIfCancellationRequested();
            if(!locationPlans.TryGetValue((g.View,h),out var plan))
            {
                if(LocationOrigin(g,h,FindMainCircle(g)??CornerDatum(g)) is not Anchor fallback) continue;
                plan=(fallback,new List<Anchor>());
            }
            locationPlans.Remove((g.View,h));
            var origin=Coordinate(plan.Zero,h);
            var low=h?body.Left:body.Bottom;
            var high=h?body.Right:body.Top;
            var circles=openings.Where(a=>!g.Indexed.Any(i=>SameCenter(i,a)) && !SkipAutomaticHoleLocation(g,a)).ToArray();
            var points=plan.Holes.Concat(PendingStations(g,circles,h,plan.Zero)).Where(a=>
                !g.Indexed.Any(i=>SameCenter(i,a)) && !SkipAutomaticHoleLocation(g,a)).ToList();
            var targets=eligible.Where(s=>s.Horizontal==h).SelectMany(s=>new[]{s.Start,s.End})
                .Concat(required.Where(s=>s.Horizontal==h).SelectMany(s=>new[]{s.Low,s.High})).Concat(new[]{low,high});
            foreach(var at in targets.Distinct())
            {
                if(Rules.DatumStation(at,origin,g.Scale) ||
                    points.Any(a=>Rules.DatumStation(Coordinate(a,h),at,g.Scale))) continue;
                foreach(var side in new[]{false,true})
                    if(ProfileStation(g,h,at,side) is Anchor point && point.Entity!=null && !SkipAutomaticHoleLocation(g,point) &&
                        Rules.DatumStation(Coordinate(point,h),at,g.Scale)) points.Add(point);
            }
            if(points.Count==0) continue;
            var direction=(int)(h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
            var name=g.View.GetName2();
            if(attemptedDenseLocationAxes.Contains((g.View,h)))
            {
                // 保留成功的原生组，只把后发现的缺站增补到同一原点的已核实分排。
                var rows=Enumerable.Range(0,verifiedOrdinateAxes.Count).Where(i=>
                    verifiedOrdinateAxes[i].View==name && verifiedOrdinateAxes[i].Direction==direction &&
                    Rules.DatumStation(verifiedOrdinateAxes[i].Origin,origin,g.Scale)).ToList();
                if(rows.Count==0) continue;
                var known=rows.SelectMany(i=>verifiedOrdinateAxes[i].Stations).Append(origin).Distinct().ToList();
                var confirmed=known.ToArray();
                var pending=points.Where(a=>!Rules.LocationCovered(Coordinate(a,h),confirmed,g.Scale))
                    .Select(a=>(Target:a,High:Coordinate(a,!h)>=(h?body.Y:body.X))).ToList();
                if(pending.Count>0)
                {
                    var obstacles=Dimensions(g.View).Where(d=>!IsOrdinate(d))
                        .Select(d=>DrawingDimensionLabel.Read(g.View,d,d.GetAnnotation() as IAnnotation))
                        .OfType<DrawingDimensionLabel>().ToArray();
                    ExtendViewRows(g,h,rows,pending,known,obstacles);
                }
            }
            else if(AddLocations(g,points.ToArray(),plan.Zero,h,findings:findings))
                RememberStation(g.View,h,origin);
            var actual=verifiedOrdinateAxes.Where(a=>a.View==name && a.Direction==direction &&
                Rules.DatumStation(a.Origin,origin,g.Scale)).SelectMany(a=>a.Stations).Append(origin).ToArray();
            foreach(var hole in plan.Holes.Where(a=>Rules.LocationCovered(Coordinate(a,h),actual,g.Scale)))
                g.Located.Add((h,StationKey(hole,h)));
        }
    }

    private (bool Horizontal,double Low,double High)[] RequiredStations(IView view,LinearSpan[] spans)
    {
        if(!featureSpans.TryGetValue(view,out var edges) || !witnessGeometry.TryGetValue(view,out var g))
            return Array.Empty<(bool,double,double)>();
        var tol=Rules.StationTolerance*g.Scale;
        return edges.Where(e=>!e.Direct && !spans.Any(s=>s.Horizontal==e.Horizontal &&
            Rules.SameLinearExtent(s.Start,s.End,e.Low,e.High,tol) && ChainControl(s)))
            .Select(e=>(e.Horizontal,e.Low,e.High)).ToArray();
    }

    private void ReviewProfileChain(ViewGeometry g,LinearSpan[] spans,bool linked,string label,List<string> findings)
    {
        var required=linked?RequiredStations(g.View,spans):Array.Empty<(bool Horizontal,double Low,double High)>();
        foreach(var h in new[]{true,false})
        {
            var evidence=ProfileEvidence(g,h);
            var origin=CommonStation(g.View,h);
            var prefix=label+(h?"X":"Y")+" · ";
            if(origin.HasValue && evidence.Any(p=>!Rules.DatumStation(p.Origin,origin.Value,g.Scale)))
                findings.Add(prefix+"D225 坐标零点偏离公共基准，请核对投影方向及独立设计要求。");
            foreach(var r in required.Where(s=>s.Horizontal==h))
            {
                if(Rules.SameDatumCoverage(r.Low,r.High,origin,evidence,g.Scale)) continue;
                findings.Add(prefix+"D227 请核对槽口或台阶两端是否已从同一基准入链，跨度 "+
                    Millimetres((r.High-r.Low)/g.Scale)+"。保留独立控制尺寸。");
            }
        }
    }

    // D41～D56 以当前视图的全部线性读数决策，不把外形、内嵌边界或单独一侧排除在转换之外。
    private LinearSpan[] ViewChainSpans(IView view,DrawingBounds body,LinearSpan[] spans,int readings)
    {
        if(SeparateBodies(view)) return Array.Empty<LinearSpan>(); // 不将异体同站合并入同一坐标组
        if(spans.Length==0) return Array.Empty<LinearSpan>();
        var linked=witnessGeometry.TryGetValue(view,out var g) && g.LinkedLocations;
        // 不把已有的待补孔定位转换为坐标链，其他实体即使同站仍参与轮廓分排。
        if(audit==null && manualTableLocations.TryGetValue(view,out var deferred))
            spans=spans.Where(s=>s.Annotation.GetAttachedEntities3() is not object[] refs ||
                !refs.Any(deferred.Contains)).ToArray();
        var scale=audit?.Scale(view) ?? view.ScaleDecimal;
        if(!(scale>0)) return Array.Empty<LinearSpan>();
        // 仅视图外的有效普通定位参与触发。启动后同图两轴的普通外形及局部定位一并核对。
        if(!linked && !Rules.LinkPerimeter(0,readings) &&
            !spans.Where(s=>s.Outside(body)).GroupBy(s=>(s.Horizontal,s.Side(body)))
                .Any(group=>Rules.PreferChain(Rules.CountLocations(
                    group.SelectMany(s=>new[]{s.Start,s.End}),Rules.StationTolerance*scale)))) return Array.Empty<LinearSpan>();
        var eligible=spans.Where(s=>!wallDimensions.Contains(s.Dimension) &&
            !ChainControl(s) && !ModelControl(view,s.Dimension) && (g==null || !SymmetricSpan(g,s)) &&
            !Rules.DiameterPrefix(audit?.Prefix(s.Dimension) ?? s.Dimension.GetText(TextPrefix))).ToArray();
        if(eligible.Length==0) return eligible;
        var tolerance=Rules.StationTolerance*scale;
        var plan=eligible.Where(s=>s.Outside(body)).GroupBy(s=>s.Horizontal).SelectMany(group=>
        {
            var low=group.Key?body.Left:body.Bottom;
            var high=group.Key?body.Right:body.Top;
            var origin=CommonStation(view,group.Key) ?? low;
            return group.Select(s=>(s.Horizontal,s.Side(body),s.Start,s.End,origin,
                Rules.SameLinearExtent(s.Start,s.End,low,high,tolerance)));
        });
        return Rules.ViewChainRequired(readings,linked,plan,tolerance)?eligible:Array.Empty<LinearSpan>();
    }

    private static Anchor? ProfileStation(ViewGeometry g,bool h,double at,bool high)
    {
        var edge=EdgeDatum(g,h,at,high);
        if(edge.HasValue) return edge;
        int i=h?0:1;
        bool At(double[] p)=>Math.Abs(p[i]-at)<=Rules.StationTolerance*g.Scale;
        // 可见直边、真实弧端或槽口圆弧中心，不采用草图虚交点或外接框。
        var ends=g.Lines.Where(l=>l.Entity is IEdge && l.Aligned(h))
            .Select(l=>(Edge:(IEdge)l.Entity,l.Start,l.End))
            .Concat(g.Arcs.Where(a=>a.TrueShape).Select(a=>(a.Edge,a.Start,a.End)))
            .Where(e=>At(e.Start) || At(e.End))
            .OrderBy(e=>(high?-1:1)*(At(e.Start)?e.Start:e.End)[1-i]);
        foreach(var e in ends)
        {
            var start=At(e.Start);
            var p=start?e.Start:e.End;
            if((start?e.Edge.GetStartVertex():e.Edge.GetEndVertex()) is IVertex vertex)
                return new Anchor(vertex,p[0],p[1]);
        }
        foreach(var arc in g.Arcs.Where(a=>a.TrueShape && At(a.Center) && Math.Abs(a.Sweep-Math.PI)<.001))
            return arc.Rim;
        return null;
    }

    private readonly List<string> unprojectedChainReferences=new();
    private bool UnprojectedSketchStation(ViewGeometry g,DrawingBounds body,LinearSpan span,double at)
    {
        var h=span.Horizontal;
        var i=h?0:1;
        if(!contourStations.TryGetValue(g.View,out var stations)) return false;
        // 原生坐标编辑后包装对象可能变化。仅在同一视图内匹配导入时的完整选择名及模型读数。
        var name=span.Dimension.GetNameForSelection();
        var imported=!string.IsNullOrEmpty(name) && g.Imported.Any(d=>EquivalentValue(d.Value,span.CapturedSpan) &&
            (ReferenceEquals(d.Dimension,span.Dimension) || d.Dimension.GetNameForSelection()==name));
        var feature=DisplayFeature(g.View,span.Dimension);
        var owner=feature?.GetTypeName2();
        if(owner=="ICE") owner=feature.GetTypeName();
        var attached=span.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
        var construction=attached.OfType<ISketchSegment>().Any(s=>s.ConstructionGeometry);
        var sketch=imported && (owner is "ProfileFeature" or "3DProfileFeature") &&
            attached.Length==2 && attached.Any(a=>a is ISketchPoint or ISketchSegment) &&
            attached.All(a=>a is ISketchPoint or ISketchSegment or IEdge or IVertex);
        // 图面留白容差不能用来认定两个接近的模型站位相同。
        var empty=Rules.UnprojectedStation(at,h?body.Left:body.Bottom,h?body.Right:body.Top,g.Scale,stations[i]) &&
            !HasFullAxis(g.View,!h,at) && !g.Lines.Any(l=>Math.Abs(l.Start[i]-at)<=Rules.StationTolerance*g.Scale ||
                Math.Abs(l.End[i]-at)<=Rules.StationTolerance*g.Scale);
        PluginDiagnosticLog.Record("工程图草图站位",name+" · 导入 "+imported+" · 来源 "+owner+
            " · 引用 "+string.Join("/",attached.Select(a=>a is ISketchPoint?"草图点":a is ISketchSegment?"草图片段":
                a is IEdge?"模型边":a is IVertex?"顶点":"未识别"))+" · 无实体 "+empty+" · 构造 "+construction+
            " · 未核曲线 "+g.HasUnverifiedCurves+" · 斜孔 "+g.ObliqueCircles);
        return Rules.SketchOnlyStation(sketch,true,empty,!partialContours.Contains(g.View),construction);
    }

    private void CompleteViewChains(IView view,DrawingBounds body,LinearSpan[] candidates,LinearSpan[] active)
    {
        if(!witnessGeometry.TryGetValue(view,out var g) || !(g.Scale>0) ||
            DesignOrigin(g) is Anchor invalid && invalid.Entity==null) return;
        var required=RequiredStations(view,active);
        var name=view.GetName2();
        var tolerance=Rules.StationTolerance*g.Scale;
        g.LinkedLocations=true;
        DrawingDimensionLabel[] obstacles=null;
        foreach(var h in candidates.Select(s=>s.Horizontal).Concat(required.Select(r=>r.Horizontal)).Distinct())
        {
            var group=candidates.Where(s=>s.Horizontal==h).ToArray();
            var kind=(int)(h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
            var low=h?body.Left:body.Bottom;
            var high=h?body.Right:body.Top;
            var rows=Enumerable.Range(0,verifiedOrdinateAxes.Count).Where(i=>
                verifiedOrdinateAxes[i].View==name && verifiedOrdinateAxes[i].Direction==kind).ToList();
            var zero=rows.Count==0?CommonStation(view,h):verifiedOrdinateAxes[rows[0]].Origin;
            Anchor? datum=DesignOrigin(g);
            if(!datum.HasValue && zero.HasValue && g.AxisStation[h?0:1] is double axis &&
                Rules.DatumStation(axis,zero.Value,g.Scale) && FullAxisEntity(view,!h,axis) is object line)
                datum=new Anchor(line,h?axis:body.X,h?body.Y:axis);
            datum??=zero.HasValue?EdgeDatum(g,h,zero):null;
            datum??=LocationOrigin(g,h,FindMainCircle(g) ?? CornerDatum(g));
            if(!datum.HasValue && zero.HasValue && FullAxisEntity(view,!h,zero.Value) is object center)
                datum=new Anchor(center,h?zero.Value:body.X,h?body.Y:zero.Value);
            if(!zero.HasValue && !datum.HasValue) continue;
            var origin=zero??Coordinate(datum.Value,h);
            if(rows.Any(i=>Math.Abs(verifiedOrdinateAxes[i].Origin-origin)>tolerance) ||
                CommonStation(view,h) is double shared && Math.Abs(shared-origin)>tolerance) continue;
            var known=rows.SelectMany(i=>verifiedOrdinateAxes[i].Stations).ToList();
            var pending=new List<(Anchor Target,bool High)>();
            bool Known(double at)=>Math.Abs(at-origin)<=tolerance || known.Any(x=>Math.Abs(x-at)<=tolerance);
            foreach(var span in group)
            {
                foreach(var at in new[]{span.Start,span.End})
                {
                    if(Known(at) || pending.Any(x=>Math.Abs(Coordinate(x.Target,h)-at)<=tolerance)) continue;
                    var side=span.Side(body);
                    var edge=ProfileStation(g,h,at,side);
                    var target=edge ?? g.Vertices.Where(p=>p.Entity is IVertex && Math.Abs(Coordinate(p,h)-at)<=tolerance)
                        .OrderBy(p=>Math.Abs(Coordinate(p,!h)-span.Position[h?1:0])).FirstOrDefault();
                    if(target.Entity==null)
                        target=g.Circles.FirstOrDefault(p=>Math.Abs(Coordinate(p,h)-at)<=tolerance &&
                            HasHoleReference(span.Dimension,p,g));
                    if(SkipAutomaticHoleLocation(g,target)) continue;
                    if(target.Entity!=null && Math.Abs(Coordinate(target,h)-at)<=tolerance) pending.Add((target,side));
                    else PluginDiagnosticLog.Record("工程图边界查证",name+" · "+(h?"X":"Y")+" · "+
                        Millimetres((at-origin)/g.Scale)+" · "+span.Dimension.GetNameForSelection()+
                        " · 附件 "+span.Annotation.GetAttachedEntityCount3()+" · 最近实体 "+
                        string.Join("/",g.Lines.SelectMany(l=>new[]{l.Start[h?0:1],l.End[h?0:1]})
                            .Distinct().OrderBy(v=>Math.Abs(at-v)).Take(3).Select(v=>Millimetres((v-origin)/g.Scale))));
                }
            }
            // 直接来自已识别的槽、缺口和台阶。即使普通宽度未能创建，也逐端尝试原生入链。
            foreach(var at in required.Where(r=>r.Horizontal==h).SelectMany(r=>new[]{r.Low,r.High}).Distinct())
            {
                if(Known(at) || pending.Any(x=>Rules.DatumStation(Coordinate(x.Target,h),at,g.Scale))) continue;
                var side=at>(low+high)/2;
                if(ProfileStation(g,h,at,side) is Anchor edge) pending.Add((edge,side));
            }
            var before=verifiedOrdinateAxes.Count;
            if(pending.Count>0 && rows.Count>0 && !(g.LinkedLocations && known.Count>=2*Rules.ChainPair))
            {
                obstacles??=Dimensions(g.View).Where(d=>d.Type2==(int)swDimensionType_e.swDiameterDimension ||
                    d.Type2==(int)swDimensionType_e.swRadialDimension)
                    .Select(d=>DrawingDimensionLabel.Read(g.View,d,d.GetAnnotation() as IAnnotation)).Where(l=>l!=null).ToArray();
                ExtendViewRows(g,h,rows,pending,known,obstacles);
            }
            var missing=pending.Where(p=>!Known(Coordinate(p.Target,h))).Select(p=>p.Target)
                .OrderBy(p=>Coordinate(p,h)).ToArray();
            if(missing.Length>0 && datum is Anchor anchor && Math.Abs(Coordinate(anchor,h)-origin)<=tolerance)
            {
                if(attemptedDenseLocationAxes.Contains((view,h)))
                {
                    // 孔位阶段已确定本轴的分排。轮廓阶段保留独立控制尺寸，不再重复建组。
                    PluginDiagnosticLog.Record("D208 保留关联轮廓尺寸",name+" · "+(h?"X":"Y")+" · 已完成本轴的坐标链创建尝试");
                }
                else if(rows.Count==0) AddOrdinateAxis(g,anchor,missing,h);
                else if (missing.Length==1 && known.Count>=Rules.ChainPair &&
                    Rules.OverallChainEnd(low,high,origin,tolerance) is double end &&
                    Math.Abs(Coordinate(missing[0],h)-end)<=tolerance)
                {
                    // 不把独立的零点和总尺寸当作已经入链。保留已有设计尺寸，D56 在复开时提示。
                    PluginDiagnosticLog.Record("D208 保留关联总尺寸",name+" · "+(h?"X":"Y")+" · 无可用同排末站");
                }
                else AddOuterProfileRail(g,anchor,missing,h,body,rows);
                foreach(var added in verifiedOrdinateAxes.Skip(before)) known.AddRange(added.Stations);
            }
            int converted=0;
            foreach(var span in group)
            {
                if(!Rules.ChainSpanCovered(span.Start,span.End,origin,known,tolerance))
                {
                    if(Known(span.Start)!=Known(span.End) &&
                        UnprojectedSketchStation(g,body,span,Known(span.Start)?span.End:span.Start))
                    {
                        unprojectedChainReferences.Add(name+" · D56 已隐藏未投到实体的普通草图尺寸 "+
                            Millimetres(span.Length/g.Scale)+"（"+span.Dimension.GetNameForSelection()+"），请复核原草图与加工要求。");
                        HideDimension(span.Dimension);
                    }
                    continue;
                }
                // 中心基准两侧站位不能代替整体全宽，尤其不能改写原标的参考属性。
                if(ModelControl(view,span.Dimension) || Rules.CenterWidthReference(span.Start,span.End,origin,
                    Rules.SameLinearExtent(span.Start,span.End,low,high,WitnessTolerance),tolerance)) continue;
                HideDimension(span.Dimension);
                converted++;
            }
            PluginDiagnosticLog.Record("工程图整视图坐标",name+" · "+(h?"X":"Y")+" · 已核实 "+converted+"/"+group.Length+
                " · 零点 "+origin+" · 待读 "+pending.Count+" · 实体读数 "+string.Join("/",known.Select(x=>Millimetres((x-origin)/g.Scale))));
        }
    }

    // 只扩充本轮已经核实的原生组。用名称区分同一零点两侧的坐标组，按净空选择相邻读数排。
    private void ExtendViewRows(ViewGeometry g,bool h,List<int> rows,List<(Anchor Target,bool High)> pending,List<double> known,
        DrawingDimensionLabel[] obstacles)
    {
        if(EndedWithoutOrdinate(g.View,h) || !document.Visible || document.ActiveView is not IModelView canvas) return;
        var current=Dimensions(g.View).Where(IsOrdinate).ToDictionary(d=>Rules.OrdinateKey(DimensionParameter(d)?.FullName));
        var plans=new List<(int Index,IAnnotation Label,bool High,double Rail,List<double> At,List<Anchor> Added)>();
        foreach(var i in rows)
        {
            var row=verifiedOrdinateAxes[i];
            var d=row.Names.Where(current.ContainsKey).Select(key=>current[key])
                .FirstOrDefault(x=>x.Type2!=(int)swDimensionType_e.swOrdinateDimension);
            if(d?.GetAnnotation() is not IAnnotation a || a.GetPosition() is not double[] p) continue;
            plans.Add((i,a,h?p[1]>g.Bounds.Y:p[0]>g.Bounds.X,p[h?1:0],row.Stations.Append(row.Origin).ToList(),new List<Anchor>()));
        }
        foreach(var item in pending)
        {
            var x=Coordinate(item.Target,h);
            if(plans.Count==0) break;
            var alternate=plans.Any(p=>p.High!=item.High)?ProfileStation(g,h,x,!item.High):null;
            Anchor Target(bool high)=>high!=item.High && alternate.HasValue &&
                Math.Abs(Coordinate(alternate.Value,h)-x)<=Rules.StationTolerance*g.Scale ? alternate.Value:item.Target;
            double Cost(bool high,double rail)
            {
                var point=Target(high);
                return obstacles.Sum(o=>o.CalloutPenalty(point.X,point.Y,h?x:rail,h?rail:x));
            }
            var plan=plans.OrderBy(p=>p.At.Any(v=>Math.Abs(v-x)<Rules.StationReadSpace))
                .ThenBy(p=>Cost(p.High,p.Rail)).ThenBy(p=>p.High!=item.High).ThenBy(p=>p.At.Count).First();
            plan.Added.Add(Target(plan.High));
            plan.At.Add(x);
        }
        foreach(var plan in plans.Where(p=>p.Added.Count>0))
        {
            var row=verifiedOrdinateAxes[plan.Index];
            stop.ThrowIfCancellationRequested();
            DrawingSheetLayout.FinishPlacement(document);
            var restoreGraphics=!canvas.EnableGraphicsUpdate;
            try
            {
                if(restoreGraphics) canvas.EnableGraphicsUpdate=true;
                var mgr=(ISelectionMgr)document.SelectionManager;
                var data=(SelectData)mgr.CreateSelectData();
                data.View=(View)g.View;
                if(!plan.Label.Select3(false,data) ||
                    plan.Added.Any(s=>s.Entity is not IEntity e || !e.Select4(true,data)) ||
                    mgr.GetSelectedObjectCount2(-1)!=plan.Added.Count+1) continue;
                if(!Equals(mgr.GetSelectedObjectsDrawingView2(1,-1),g.View) ||
                    !Enumerable.Range(0,plan.Added.Count).All(i=>
                        MatchesSelectedOrdinate(plan.Added[i],mgr.GetSelectedObject6(i+2,-1)) &&
                        Equals(mgr.GetSelectedObjectsDrawingView2(i+2,-1),g.View))) continue;
                DrawingSheetLayout.PlaceNativeAnnotation(document,document.EditOrdinate,
                    g.View.GetName2()+" · "+(h?"X":"Y")+" 向坐标补 "+plan.Added.Count+" 站");
            }
            finally
            {
                try { document.ClearSelection2(true); }
                finally { if(restoreGraphics) canvas.EnableGraphicsUpdate=false; }
            }
            var after=Dimensions(g.View).Where(IsOrdinate).ToDictionary(d=>Rules.OrdinateKey(DimensionParameter(d)?.FullName));
            var added=after.Keys.Except(current.Keys).ToArray();
            if(added.Length==0 && current.Keys.All(after.ContainsKey))
            {
                ordinateAxesWithoutNativeResult.Add((g.View,h));
                PluginDiagnosticLog.Record("工程图坐标待人工标注",g.View.GetName2()+" · "+(h?"X":"Y")+
                    " 向既有坐标组未返回新增项，保留原组并停止重试。");
                break;
            }
            var stations=plan.Added.Select(s=>Coordinate(s,h)).ToArray();
            var distances=row.Distances.Concat(stations.Select(x=>Math.Abs(x-row.Origin)/g.Scale)).ToArray();
            var names=new HashSet<string>(row.Names.Concat(added));
            var kind=(int)OrdinateKind((swDimensionType_e)row.Direction,g.SwapsOrdinateAxes);
            var allStations=row.Stations.Concat(stations).ToArray();
            if(added.Length==stations.Length && names.All(after.ContainsKey) &&
                OrdinateValuesMatch(names.Select(k=>after[k]).ToArray(),kind,distances) &&
                RememberStations(g,h,row.Origin,names.Select(k=>after[k]),allStations,row.Names))
            {
                verifiedOrdinateAxes[plan.Index]=(row.View,row.Direction,distances,allStations,names,row.Origin,g.Scale);
                known.AddRange(stations);
                foreach(var key in added) if(!after[key].Jogged) after[key].AutoJogOrdinate();
                current=after;
            }
            else if(added.Length>0)
            {
                // 不能删除已有坐标组或未知的零点。未核实的新项只撤除本次增加的从属读数。
                try
                {
                    if(!current.Keys.All(after.ContainsKey) || added.Any(k=>after[k].Type2!=kind ||
                        after[k].GetAnnotation() is not IAnnotation a || !a.Select3(true,null)) ||
                        !document.Extension.DeleteSelection2(0))
                        throw new DrawingToolException("原生坐标组发生变化，无法安全撤除新增读数，请核对草稿。");
                }
                finally { document.ClearSelection2(true); }
            }
        }
    }

    private void AddOuterProfileRail(ViewGeometry g,Anchor origin,Anchor[] missing,bool h,DrawingBounds body,List<int> rows)
    {
        var names=new HashSet<string>(rows.SelectMany(i=>verifiedOrdinateAxes[i].Names));
        var occupied=Dimensions(g.View).Where(IsOrdinate).Where(d=>names.Contains(Rules.OrdinateKey(DimensionParameter(d)?.FullName)))
            .Select(d=>(d.GetAnnotation() as IAnnotation)?.GetPosition() as double[]).Where(p=>p?.Length>=2)
            .Select(p=>p[h?1:0]).ToArray();
        var others=g.Neighbours??=SheetModelViews((IDrawingDoc)document).Where(v=>v.GetName2()!=g.View.GetName2())
            .Select(DrawingBounds.Read).Where(b=>b.Valid).ToArray();
        var rails=new Dictionary<int,double>();
        foreach(var sign in new[]{1,-1})
        {
            var edge=h?(sign>0?body.Top:body.Bottom):(sign>0?body.Right:body.Left);
            foreach(var rail in Rules.ChainRails(edge,sign,Offset))
            {
                if(occupied.Any(x=>Math.Abs(x-rail)<Rules.VisualRowStep-Rules.AlignmentTolerance)) continue;
                var slot=h?new DrawingBounds(body.Left-Offset,rail-Offset,body.Right+Offset,rail+Offset):
                    new DrawingBounds(rail-Offset,body.Bottom-Offset,rail+Offset,body.Top+Offset);
                if(!page.Contains(slot,0) || title.Valid && slot.Intersects(title,0) || others.Any(o=>o.Intersects(slot,0))) continue;
                rails[sign]=rail;
                break;
            }
        }
        IEnumerable<int> order=rails.Keys;
        if(rails.Count>1)
        {
            // 只读一次当前视图。两个候选使用相同的实体和零点，避免为比选反复试建和撤销原生组。
            var obstacles=Dimensions(g.View).Select(d=>DrawingDimensionLabel.Read(g.View,d,d.GetAnnotation() as IAnnotation))
                .Where(l=>l!=null).ToArray();
            var points=missing.Append(origin).ToArray();
            order=Rules.ProfileRailOrder(rails.Select(pair=>
            {
                int text=0,lines=0;
                double distance=0;
                foreach(var p in points)
                {
                    distance+=Math.Abs(Coordinate(p,!h)-pair.Value);
                    foreach(var label in obstacles)
                    {
                        var hit=label.ProfileInterference(p.X,p.Y,h?p.X:pair.Value,h?pair.Value:p.Y);
                        text+=hit.Text;
                        lines+=hit.Lines;
                    }
                }
                return (pair.Key,text,lines,distance);
            }).ToArray());
        }
        foreach(var side in order)
            if(WriteOrdinateRow(g,origin,missing,h,rails[side],retry:true)) return;
    }
}
