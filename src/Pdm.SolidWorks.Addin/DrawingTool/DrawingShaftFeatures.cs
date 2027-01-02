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
    private readonly HashSet<IDisplayDimension> localShoulderLengths=new();
    private readonly Dictionary<IView,List<(double[] First,double[] Last)>> mainFlatLengths=new();
    private readonly List<(IView View,IFace2 First,IFace2 Last,double[] Axis)> sizedFlatProfiles=new();
    // 只保存可跨复开的标识，避免复用旧图上的 COM 引用。
    private readonly HashSet<(string View,string Model,string Config,string First,string Last,double Width)> flatWidthProofs=new();

    private void VerifyFlatWidths(DrawingReadback saved,List<string> findings) =>
        ReviewFlatWidths(saved.Views,saved,findings);

    private void ReviewFlatWidths(IEnumerable<IView> views,DrawingReadback snapshot,List<string> findings)
    {
        if(flatWidthProofs.Count==0) return;
        foreach(var item in flatWidthProofs)
        {
            var scope=views.Where(v=>v.ReferencedConfiguration==item.Config &&
                DrawingEngine.SamePath(v.GetReferencedModelName(),item.Model)).ToArray();
            var target=scope.FirstOrDefault(v=>v.GetName2()==item.View);
            if(target?.ReferencedDocument is not IModelDoc2 model) continue;
            try
            {
                IFace2 Resolve(string id)
                {
                    var entity=model.Extension.GetObjectByPersistReference3(Convert.FromBase64String(id),out var status);
                    return status==0?entity as IFace2:null;
                }
                var first=Resolve(item.First);
                var last=Resolve(item.Last);
                if(first==null || last==null) { findings.Add(item.View+" · 两削平面持久引用待核对。"); continue; }
                bool On(object e,IFace2 face,IView v)
                {
                    if(e is not (IEdge or IVertex or IFace2)) return false;
                    var entity=ModelEntity(v,e);
                    if(entity is IFace2 f) return SameViewEntity(v,f,face);
                    return (entity is IVertex vertex && vertex.GetEdges() is object[] edges?
                        edges.OfType<IEdge>().SelectMany(AdjacentFaces):AdjacentFaces(entity)).Any(f2=>SameViewEntity(v,f2,face));
                }
                bool Matches(IDisplayDimension d,IView v)
                {
                    if(!LinearChamferType(snapshot?.Kind(d)??(swDimensionType_e)d.Type2) ||
                        !d.ShowDimensionValue || d.GetOverride() || d.IsHoleCallout() ||
                        d.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                        a.IsDangling() || snapshot!=null && !snapshot.OnPaper(a) ||
                        !EquivalentValue(snapshot?.ProjectionSpan(d)??ReadValue(d),item.Width) ||
                        a.GetAttachedEntities3() is not object[] {Length:2} ends) return false;
                    var onFirst=On(ends[0],first,v); var b=On(ends[0],last,v);
                    var c=On(ends[1],first,v); var onLast=On(ends[1],last,v);
                    if(onFirst && !b && !c && onLast || !onFirst && b && c && !onLast) return true;
                    // 导入草图的两根界线必须对应模型上两条真实削平边，并在当前视图准确重合。
                    if(ends.Any(e=>e is not ISketchLine) || v.ModelToViewTransform?.ArrayData is not double[] m) return false;
                    var g=ReadGeometry(v,false);
                    bool SameSide(ISketchLine sketch,IFace2 side)
                    {
                        var p=ProjectHoleAxis(g,sketch);
                        if(p.Start==null || p.End==null) return false;
                        return g.Lines.Any(l=>On(l.Entity,side,v) &&
                            (ProjectedEdge.SamePoint(p.Start,l.Start) && ProjectedEdge.SamePoint(p.End,l.End) ||
                             ProjectedEdge.SamePoint(p.Start,l.End) && ProjectedEdge.SamePoint(p.End,l.Start)));
                    }
                    return SameSide((ISketchLine)ends[0],first) && SameSide((ISketchLine)ends[1],last) ||
                        SameSide((ISketchLine)ends[0],last) && SameSide((ISketchLine)ends[1],first);
                }
                if(!(snapshot?.Dimensions(target)??Dimensions(target)).Any(d=>Matches(d,target)))
                { findings.Add(item.View+" · 两削平面间距的读数或两面关联待核对。"); continue; }
                foreach(var peer in scope.Where(v=>!Equals(v,target)))
                foreach(var dim in snapshot?.Dimensions(peer)??Dimensions(peer))
                {
                    if(!Matches(dim,peer) || !PlainLinearCandidate(dim)) continue;
                    if(snapshot!=null) findings.Add(peer.GetName2()+" · 两削平面间距与 "+item.View+" 重复。");
                    else
                    {
                        HideRedundantDimension(dim);
                        PluginDiagnosticLog.Record("两削平面去重",peer.GetName2()+" · "+Millimetres(item.Width));
                    }
                }
            }
            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode)) { RecordNativeAnnotation("两削平面去重",target,ex); }
        }
    }

    // D232～D236 同一零件配置的一次快照。所有长度先投影实体端站，再检查原生关联。
    private void ReviewShaftCuts(ViewGeometry[] scope, double[] axis,
        List<(ViewGeometry G,bool H,double Center,Anchor[] Ends)> profiles,
        Dictionary<ViewGeometry,LinearSpan[]> spans, Dictionary<ViewGeometry,IDisplayDimension[]> dimensions,
        Dictionary<IFace2,Anchor[]> walls, HashSet<IFace2> sized,
        List<(Anchor A,Anchor B,bool Depth)> grooves,List<string> findings)
    {
        var tol=Rules.StationTolerance;
        var matrices=scope.ToDictionary(g=>g,g=>Frame(g.View).Matrix??g.View.ModelToViewTransform?.ArrayData as double[]);
        var valid=new Dictionary<ViewGeometry,LinearSpan[]>();
        var additions=new List<(ViewGeometry G,bool H,double A,double B)>();
        var origins=new Dictionary<ViewGeometry,Anchor?>();
        var serial=0;
        var linksByAxis=new Dictionary<(ViewGeometry G,bool H),(double From,double To)[]>();
        ViewGeometry[] crossSections=null;
        ViewGeometry[] CrossSections()
        {
            if(crossSections!=null) return crossSections;
            var extra=new List<ViewGeometry>();
            foreach(var view in SheetModelViews((IDrawingDoc)document))
            {
                if(view.Type!=(int)swDrawingViewTypes_e.swDrawingSectionView || scope.Any(g=>Equals(g.View,view)) ||
                   !Equals(view.ReferencedDocument,scope[0].View.ReferencedDocument) ||
                   view.ReferencedConfiguration!=scope[0].View.ReferencedConfiguration ||
                   view.ModelToViewTransform?.ArrayData is not double[] m || m.Length<13 ||
                   !Rules.TrueShape(m[2]*axis[3]+m[5]*axis[4]+m[8]*axis[5])) continue;
                var g=ReadGeometry(view,true);
                if(!(g.Scale>0)) continue;
                matrices[g]=m;
                dimensions[g]=g.OriginalDimensions;
                extra.Add(g);
            }
            return crossSections=extra.ToArray();
        }
        void Check(string key,bool ok,bool certain=false)
        {
            audit?.Coverage.Set(key,ok?true:certain?false:null);
            if(!ok) findings.Add(key+" 未核实，请检查实体引用和原生标注。");
        }
        LinearSpan[] Verified(ViewGeometry g)
        {
            if(valid.TryGetValue(g,out var items)) return items;
            if(!spans.TryGetValue(g,out var raw)) raw=ReadLinearSpans(g.View,dimensions[g]);
            return valid[g]=raw.Where(s=>s.Dimension.ShowDimensionValue &&
                (audit!=null ? Qualified(g.View,s.Dimension) :
                 !s.Dimension.GetOverride() && !s.Annotation.IsDangling() &&
                 s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                 !ModelSketchSource(g.View,s.Dimension,s.Annotation,audit)) &&
                (audit?.Attached(s.Annotation)??s.Annotation.GetAttachedEntities3() as object[]) is { Length:2 } refs &&
                refs.All(x=>x is IVertex or IEdge or ISilhouetteEdge or IFace2)).ToArray();
        }
        bool Has(ViewGeometry g,bool h,double a,double b)
        {
            // 已知终点需要实际实体或同基准的坐标证据。不得把同值异站当成定位。
            if(Rules.DatumStation(a,b,g.Scale)) return true;
            if(!linksByAxis.TryGetValue((g,h),out var links))
            {
                var datum=CommonStation(g.View,h);
                links=Verified(g).Where(s=>s.Horizontal==h).Select(s=>(s.Start,s.End))
                    .Concat(ProfileEvidence(g,h).Where(x=>!datum.HasValue || Rules.DatumStation(x.Origin,datum.Value,g.Scale)))
                    .ToArray();
                linksByAxis[(g,h)]=links;
            }
            return Rules.ProfilePath(a,b,g.Scale,links.Concat(additions.Where(x=>x.G==g && x.H==h).Select(x=>(x.A,x.B))));
        }
        bool Measure(ViewGeometry g,bool h,double a,double b,object first,object second,bool tangent=false,
            IFace2 outlineFace=null,bool local=false,bool highSide=false)
        {
            if(audit!=null || first==null || second==null || Equals(first,second) || Rules.DatumStation(a,b,g.Scale)) return false;
            var expected=Math.Abs(a-b)/g.Scale;
            void Prepare(IDisplayDimension display)
            {
                if(!tangent) return;
                var native=DimensionParameter(display);
                if(native==null) return;
                for(int i=1;i<=2 && !EquivalentValue(native.SystemValue,expected);i++)
                    native.SetArcEndCondition(i,(int)swArcEndCondition_e.swArcEndConditionMax);
            }
            return AddLinear(g,first,second,expected,h,highSide?Offset:-Offset,true,midpoint:(a+b)/2,prepare:Prepare,
                verify:d=>!d.GetOverride() && d.ShowDimensionValue && d.GetAnnotation() is IAnnotation note &&
                    !note.IsDangling() && note.GetAttachedEntities3() is object[] refs &&
                    refs.Contains(first) && (second is OutlinePick ?
                        refs.OfType<ISilhouetteEdge>().Any(e=>outlineFace!=null && Equals(e.GetFace(),outlineFace)) :
                        refs.Contains(second)) && ReadLinearSpans(g.View,new[]{d}).Any(s=>
                    s.Horizontal==h && Rules.MeasuredExtremes(s.Start,s.End,Math.Min(a,b),Math.Max(a,b),g.Scale)),
                accepted:d=>{ additions.Add((g,h,a,b)); if(local) localShoulderLengths.Add(d); });
        }
        void Axial(string key,double[] first,double[] last,HashSet<object> edges,bool locate=true,bool pinLand=false,
            bool seal=false,bool local=false)
        {
            var length=false;
            var located=!locate;
            var candidates=new List<(ViewGeometry G,bool H,double A,double B,Anchor? Datum)>();
            var views=profiles.Select(p=>(p.G,p.H,p.Ends));
            if(seal)
            {
                // 过轴且确实显示该槽实体的既有剖视排在纵投影前。仍以相同的实体、测量轴和实测站位补标。
                var sections=CrossSections().Where(g=>g.View.GetSection() is IDrSection cut &&
                    cut.GetView() is IView parent && DrawingDerivedViews.SameSource(g.View,parent) && CutPasses(parent,cut,first))
                    .Select(g=>(G:g,H:Math.Abs(matrices[g][0]*axis[3]+matrices[g][3]*axis[4]+matrices[g][6]*axis[5])>=
                        Math.Abs(matrices[g][1]*axis[3]+matrices[g][4]*axis[4]+matrices[g][7]*axis[5]),
                        Ends:g.Rims.Concat(g.EndArcs).ToArray()));
                views=sections.Concat(views);
            }
            foreach(var p in views)
            {
                var g=p.G;
                var h=p.H;
                if(matrices[g] is not double[] m || Rules.ProjectPoint(first,m) is not double[] one ||
                    Rules.ProjectPoint(last,m) is not double[] two) continue;
                var a=one[h?0:1];
                var b=two[h?0:1];
                if(Rules.DatumStation(a,b,g.Scale)) continue;
                if(!p.Ends.Any(r=>edges.Contains(r.Entity)) && !g.Lines.Any(l=>edges.Contains(l.Entity)) &&
                    !g.Arcs.Any(r=>edges.Contains(r.Edge))) continue;
                if(!origins.TryGetValue(g,out var datum)) origins[g]=datum=LocationOrigin(g,h,null);
                var direct=Verified(g).FirstOrDefault(s=>s.Horizontal==h &&
                    Rules.SameLinearExtent(s.Start,s.End,Math.Min(a,b),Math.Max(a,b),g.Scale*tol));
                if(local && direct!=null) localShoulderLengths.Add(direct.Dimension);
                length|=local && !g.LinkedLocations ? direct!=null : Has(g,h,a,b);
                if(datum.HasValue)
                {
                    var zero=Coordinate(datum.Value,h);
                    located|=Has(g,h,zero,a) || Has(g,h,zero,b);
                    if(Math.Abs(zero-b)<Math.Abs(zero-a)) (a,b)=(b,a);
                }
                candidates.Add((g,h,a,b,datum));
            }
            if(audit==null)
            foreach(var (g,h,a,b,datum) in candidates)
            {
                if(length && located) break;
                object Pick(double at)
                {
                    var rim=g.Rims.Concat(g.EndArcs).FirstOrDefault(r=>edges.Contains(r.Entity) &&
                        Rules.DatumStation(Coordinate(r,h),at,g.Scale));
                    if(rim.Entity!=null) return rim.Entity;
                    var edge=g.Lines.FirstOrDefault(l=>edges.Contains(l.Entity) && l.Aligned(!h) &&
                        Rules.DatumStation(l.Start[h?0:1],at,g.Scale));
                    if(edge.Entity!=null) return edge.Entity;
                    foreach(var l in g.Lines.Where(l=>edges.Contains(l.Entity) && l.Entity is IEdge))
                    {
                        var e=(IEdge)l.Entity;
                        if(matrices[g] is not double[] m) continue;
                        foreach(var candidate in new[]{l.Start,l.End})
                            if(Rules.DatumStation(candidate[h?0:1],at,g.Scale) &&
                                PocketVertex(l,candidate,m,tol*g.Scale) is IVertex vertex) return vertex;
                    }
                    // 半圆槽端取弧的外切点，最终仍检查显示值和两条尺寸界线。
                    foreach(var arc in g.Arcs.Where(r=>r.TrueShape && edges.Contains(r.Edge)))
                        if(Math.Abs(arc.Sweep-Math.PI)<.001 &&
                           Rules.DatumStation(arc.Midpoint[h?0:1],at,g.Scale)) return arc.Edge;
                    return null;
                }
                bool Round(object e)=>g.Arcs.Any(r=>r.TrueShape && Equals(r.Edge,e));
                var left=Pick(a);
                var right=Pick(b);
                if(!length) length=Measure(g,h,a,b,left,right,Round(left)||Round(right),local:local);
                if(!located && datum.HasValue && length)
                {
                    var zero=Coordinate(datum.Value,h);
                    located=Measure(g,h,zero,a,datum.Value.Entity,left,Round(left)) ||
                        Measure(g,h,zero,b,datum.Value.Entity,right,Round(right));
                }
            }
            // 只在两端真实可见、直线投影完整且没有替代引用时确认缺项。
            var certain=audit!=null && candidates.Any(p=>p.G.Scale>0 && !p.G.HasUnverifiedCurves &&
                !p.G.View.IsBroken() && !p.G.View.IsCropped() && p.G.View.GetDetail()==null &&
                new[]{p.A,p.B}.All(at=>p.G.Rims.Concat(p.G.EndArcs).Any(r=>edges.Contains(r.Entity) &&
                    Rules.DatumStation(Coordinate(r,p.H),at,p.G.Scale)))) &&
                !scope.Any(g=>audit.Dimensions(g.View).Any(d=>RelatedAttachment(d,edges.ToArray()) &&
                    (IsOrdinate(d) && !audit.CheckedOrdinates.ContainsKey(d) || !Qualified(g.View,d)))) &&
                !OtherEvidence(candidates[0].G.View,null,edges.ToArray());
            Check(key+(locate?"轴向尺寸":pinLand?"有效定位长度":"有效螺纹长度"),length,certain);
            if(locate) Check(key+"轴向位置",located,certain && candidates.Any(p=>p.Datum.HasValue));
        }
        string Label(string name)=>profiles[0].G.View.GetName2()+" · "+name+" "+(++serial)+" · ";
        // TR23～24 同一阵列且各槽截面、节距及数量吻合才复用种子槽。已有独立尺寸和公差不撤。
        bool GroupWheelGrooves()
        {
            if(Transmission?.Certain!=true || Transmission.Kind!="V带轮" || grooves.Count<2 ||
                Transmission.Instances!=grooves.Count || Transmission.RepeatFeatures.Count!=1 ||
                !Transmission.Data.TryGetValue("槽数",out var count) || !int.TryParse(count.Value,out var n) || n!=grooves.Count ||
                !Transmission.Data.TryGetValue("槽距",out var pitchProperty) ||
                DrawingTransmission.Numeric(pitchProperty.Value) is not double mm || !(mm>0) ||
                !Transmission.Data.TryGetValue("槽型",out var shape) || !DrawingTransmission.Valid("槽型",shape.Value)) return false;
            double Position(Anchor a)=>a.Axis[0]*axis[3]+a.Axis[1]*axis[4]+a.Axis[2]*axis[5];
            var slots=grooves.Select(s=>Position(s.A)<Position(s.B)?(L:s.A,R:s.B):(L:s.B,R:s.A)).OrderBy(s=>Position(s.L)).ToArray();
            var first=slots[0];
            var width=Position(first.R)-Position(first.L);
            if(width<=tol || width>=mm/1000 || slots.Where((s,i)=>
                !SameAxis(s.L.Axis,axis) || !SameAxis(s.R.Axis,axis) ||
                !EquivalentValue(s.L.Diameter,first.L.Diameter) || !EquivalentValue(s.R.Diameter,first.R.Diameter) ||
                Math.Abs(Position(s.R)-Position(s.L)-width)>tol ||
                Math.Abs(Position(s.L)-Position(first.L)-i*mm/1000)>tol ||
                i>0 && (!IsTransmissionRepeat(s.L.Entity) || !IsTransmissionRepeat(s.R.Entity))).Any()) return false;
            foreach(var p in profiles)
            {
                if(matrices[p.G] is not double[] matrix || Rules.ProjectPoint(first.L.Axis,matrix) is not double[] one ||
                    Rules.ProjectPoint(slots[1].L.Axis,matrix) is not double[] two) continue;
                int direction=p.H?0:1;
                var a=one[direction];var b=two[direction];
                if(Math.Abs(Math.Abs(b-a)/p.G.Scale-mm/1000)>tol || !p.Ends.Any(e=>Equals(e.Entity,first.L.Entity)) ||
                    !p.Ends.Any(e=>Equals(e.Entity,slots[1].L.Entity))) continue;
                if(!Has(p.G,p.H,a,b) && !Measure(p.G,p.H,a,b,first.L.Entity,slots[1].L.Entity)) continue;
                Check(Label("TR24 相同轮槽槽距"),true);
                Axial(Label("TR24 首槽"),first.L.Axis,first.R.Axis,new HashSet<object>{first.L.Entity,first.R.Entity});
                Check(Label("TR24 槽底直径与槽深"),grooves.Any(s=>s.Depth));
                return true;
            }
            return false;
        }
        if(!GroupWheelGrooves())
        foreach(var item in grooves)
        {
            var seal=IsNamedSealGroove(item.A.Entity,item.B.Entity);
            var key=Label((seal?"SL02 径向密封槽 Ø":"D232 环槽或退刀槽 Ø")+Millimetres(item.A.Diameter));
            Axial(key,item.A.Axis,item.B.Axis,new HashSet<object>{item.A.Entity,item.B.Entity},seal:seal,local:true);
            Check(key+"槽底直径与槽深",item.Depth);
        }

        // X24 在补台肩之前检查定位圆柱段，只用同一面上的真实端圆，不能拿相邻锥面、退刀槽或总长替代。
        if(PinAxis(axis) && PinPlan.WorkingDiameter>0 && PinPlan.Configuration==profiles[0].G.View.ReferencedConfiguration)
        {
            int k=PinPlan.Shaft-1;
            foreach(var pair in walls)
            {
                var rims=pair.Value;
                if(rims.Length==0 || !EquivalentValue(rims[0].Diameter,PinPlan.WorkingDiameter) ||
                   grooves.Any(g=>rims.Any(r=>Equals(r.Entity,g.A.Entity) || Equals(r.Entity,g.B.Entity)))) continue;
                var landEnds=CircleEdges(pair.Key,false).Where(e=>SameAxis(e.Circle,axis) &&
                    EquivalentValue(2*e.Circle[6],PinPlan.WorkingDiameter)).OrderBy(e=>e.Circle[k]).ToArray();
                var key=Label("X24 工作段 Ø"+Millimetres(PinPlan.WorkingDiameter));
                if(landEnds.Length<2)
                {
                    Check(key+"有效定位长度的两端实体",false);
                    continue;
                }
                var from=landEnds[0].Circle;
                var to=landEnds[landEnds.Length-1].Circle;
                if(to[k]-from[k]<PinPlan.AxialLength*Rules.MinimumPinLandFraction) continue;
                if(landEnds.Any(s=>s.Circle[k]>from[k]+tol && s.Circle[k]<to[k]-tol))
                {
                    Check(key+"分段定位面起止",false);
                    continue;
                }
                var entities=new HashSet<object>(landEnds.Select(s=>(object)s.Edge));
                Axial(key,from,to,entities,locate:false,pinLand:true);
                if(audit==null) continue;
                var front=profiles[0];
                var h=front.H;
                var b=front.G.Bounds.Inset(front.G.Border);
                var endPoints=front.Ends.Where(r=>entities.Contains(r.Entity)).Select(r=>Coordinate(r,h)).ToArray();
                if(endPoints.Length<2) continue;
                foreach(var d in dimensions[front.G].Where(d=>audit.Kind(d)==swDimensionType_e.swDiameterDimension &&
                    d.DisplayAsLinear && Qualified(front.G.View,d) && RefersToHole(d,rims)))
                {
                    var position=audit.Position(d);
                    if(position==null || position.Length<2) continue;
                    var at=position[h?0:1];
                    var start=h?b.Left:b.Bottom;
                    var end=h?b.Right:b.Top;
                    if(at>start && at<end) continue;
                    if(Rules.PinLowSide(endPoints,(start+end)/2,at<=start)!=(at<=start))
                        findings.Add(front.G.View.GetName2()+" · "+(h?"X22":"X21")+" 工作段直径位于远端，请核对就近分侧与净空。");
                }
            }
        }

        // D236 先计入槽宽和局部控制长度。对同一真实肩面只补一个尚未连到基准的站位。
        var shoulderRims=walls.Values.SelectMany(group=>group).ToArray();
        var shoulderEdges=new HashSet<object>(shoulderRims.Select(r=>r.Entity));
        var limits=profiles.ToDictionary(p=>p.G,p=>{
            var values=p.Ends.Where(r=>shoulderEdges.Contains(r.Entity)).Select(r=>Coordinate(r,p.H)).ToArray();
            return values.Length==0?(double.MaxValue,double.MinValue):(values.Min(),values.Max());
        });
        // 纵向投影中同一基准可能左右翻转。把已核实的尺寸关系映射回同一模型轴再判断闭环。
        var shaftLinks=new List<(double From,double To)>();
        var axialFrames=new Dictionary<ViewGeometry,(double Start,double Scale)>();
        foreach(var v in profiles)
        {
            if(matrices[v.G] is not double[] m || Rules.ProjectPoint(axis,m) is not double[] o) continue;
            var i=v.H?0:1;
            var scale=v.G.Scale*(m[i]*axis[3]+m[i+3]*axis[4]+m[i+6]*axis[5]);
            if(Math.Abs(Math.Abs(scale)-v.G.Scale)>tol) continue;
            axialFrames[v.G]=(o[i],scale);
            var zero=CommonStation(v.G.View,v.H);
            var links=Verified(v.G).Where(s=>s.Horizontal==v.H).Select(s=>(s.Start,s.End))
                .Concat(ProfileEvidence(v.G,v.H).Where(e=>!zero.HasValue || Rules.DatumStation(e.Origin,zero.Value,v.G.Scale)))
                .Concat(additions.Where(e=>e.G==v.G && e.H==v.H).Select(e=>(e.A,e.B)));
            foreach(var (a,b) in links) shaftLinks.Add(((a-o[i])/scale,(b-o[i])/scale));
        }
        var stations=new HashSet<IFace2>();
        foreach(var rim in shoulderRims)
        foreach(var plane in AdjacentFaces(rim.Entity).Where(f=>IsPerpendicularPlane(f,axis)))
        {
            if(!stations.Add(plane)) continue;
            var roots=CircleEdges(plane,false).Where(e=>shoulderEdges.Contains(e.Edge) && SameAxis(axis,e.Circle)).ToArray();
            if(!roots.Any(e=>Math.Abs(2*e.Circle[6]-rim.Diameter)>tol))
            {
                // 另一侧可能被退刀圆角或倒角截断。保留位于主体两端之间的真实外肩。
                if(!profiles.Any(p=>p.Ends.Any(r=>Equals(r.Entity,rim.Entity) &&
                    Coordinate(r,p.H)>limits[p.G].Item1+tol*p.G.Scale &&
                    Coordinate(r,p.H)<limits[p.G].Item2-tol*p.G.Scale))) continue;
            }
            var candidates=new List<(ViewGeometry G,bool H,Anchor Datum,Anchor End)>();
            stop.ThrowIfCancellationRequested();
            var positioned=false;
            foreach(var p in profiles)
            {
                var end=p.Ends.FirstOrDefault(e=>roots.Any(r=>Equals(r.Edge,e.Entity)));
                if(end.Entity==null) continue;
                if(!origins.TryGetValue(p.G,out var origin)) origins[p.G]=origin=LocationOrigin(p.G,p.H,null);
                if(origin is not Anchor start || start.Entity==null) continue;
                var zero=Coordinate(start,p.H);
                var at=Coordinate(end,p.H);
                if(Has(p.G,p.H,zero,at) || axialFrames.TryGetValue(p.G,out var frame) &&
                    Rules.ProfilePath((zero-frame.Start)/frame.Scale,(at-frame.Start)/frame.Scale,1,shaftLinks))
                { positioned=true; break; }
                candidates.Add((p.G,p.H,start,end));
            }
            if(!positioned && audit==null)
                foreach(var x in candidates)
                {
                    var a=Coordinate(x.Datum,x.H);
                    var b=Coordinate(x.End,x.H);
                    if(!Measure(x.G,x.H,a,b,x.Datum.Entity,x.End.Entity)) continue;
                    if(axialFrames.TryGetValue(x.G,out var frame))
                        shaftLinks.Add(((a-frame.Start)/frame.Scale,(b-frame.Start)/frame.Scale));
                    positioned=true;
                    break;
                }
            Check(Label("D236 轴肩")+"加工基准定位",positioned);
        }

        double Dot(double[] a,double[] b)=>a[0]*b[0]+a[1]*b[1]+a[2]*b[2];
        double OffsetOn(double[] p,double[] n)=>(p[0]-axis[0])*n[0]+(p[1]-axis[1])*n[1]+(p[2]-axis[2])*n[2];
        var dir=new[]{axis[3],axis[4],axis[5]};
        double Station(double[] p)=>OffsetOn(p,dir);
        var edgeCache=new Dictionary<IFace2,IEdge[]>();
        IEdge[] Edges(IFace2 f)
        {
            if(edgeCache.TryGetValue(f,out var list)) return list;
            return edgeCache[f]=(f.GetEdges() as object[]??Array.Empty<object>()).OfType<IEdge>().ToArray();
        }
        // 轴向切面必须与该外圆柱壁共享真实直母线。
        IEnumerable<(IEdge Edge,IFace2 Face,double[] Normal,double[] A,double[] B)> Sides(IFace2 wall)
        {
            foreach(var e in Edges(wall))
            {
                if(e.GetCurve() is not ICurve c || !c.IsLine() ||
                   e.GetStartVertex() is not IVertex first || e.GetEndVertex() is not IVertex last ||
                   first.GetPoint() is not double[] a || last.GetPoint() is not double[] b) continue;
                var length=Station(b)-Station(a);
                if(Math.Abs(length)<=tol || Enumerable.Range(0,3).Any(i=>Math.Abs(b[i]-a[i]-length*dir[i])>tol)) continue;
                foreach(var f in AdjacentFaces(e))
                    if(!Equals(f,wall) && f.GetSurface() is ISurface surf && surf.IsPlane() &&
                        f.Normal is double[] n && Math.Abs(Dot(n,dir))<1e-6)
                        yield return (e,f,n,length>0?a:b,length>0?b:a);
            }
        }
        // 只选投影为真距的平行面。单面到对侧母线用真实圆弧的最大切点。
        var flatSpans=new Dictionary<ViewGeometry,LinearSpan[]>();
        LinearSpan[] FlatSpans(ViewGeometry g)
        {
            if(flatSpans.TryGetValue(g,out var known)) return known;
            // 导入的普通线性尺寸也按两侧真实实体和界线复核。工程图线性直径不在该集合内。
            return flatSpans[g]=(spans.TryGetValue(g,out var knownSpans)?knownSpans:ReadLinearSpans(g.View,dimensions[g])).Where(s=>s.Dimension.ShowDimensionValue &&
                !(audit?.Overridden(s.Dimension)??s.Dimension.GetOverride()) &&
                s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                (audit==null || audit.ViewOnPaper(g.View) && audit.OnPaper(s.Annotation))).ToArray();
        }
        bool Across(IFace2 plane,IFace2 opposite,IFace2 cylinder,double radius,double[] n,
            double one,double two,bool endFirst,ViewGeometry preferred=null,bool highSide=false)
        {
            var aEdges=new HashSet<object>(Edges(plane)){plane};
            var bEdges=new HashSet<object>(Edges(opposite??cylinder)){opposite??cylinder};
            bool OnFace(HashSet<object> set,object entity)=>set.Contains(entity) ||
                entity is IVertex vertex && set.OfType<IEdge>().Any(e=>
                    Equals(e.GetStartVertex(),vertex) || Equals(e.GetEndVertex(),vertex));
            IEnumerable<LinearSpan> Matching(ViewGeometry g,int i,double a,double b)=>(preferred!=null && opposite!=null?FlatSpans(g):Verified(g)).Where(s=>
                s.Horizontal==(i==0) && s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                Rules.MeasuredExtremes(s.Start,s.End,Math.Min(a,b),Math.Max(a,b),g.Scale) &&
                (audit?.Attached(s.Annotation)??s.Annotation.GetAttachedEntities3() as object[]) is object[] refs &&
                refs.Length==2 && refs.Any(r=>OnFace(aEdges,r) && (preferred==null || !OnFace(bEdges,r))) && refs.Any(r=>OnFace(bEdges,r) && !OnFace(aEdges,r) ||
                    opposite==null && r is ISilhouetteEdge se && Equals(se.GetFace(),cylinder)));
            bool Keep(ViewGeometry owner)
            {
                if(preferred==null || opposite==null) return true;
                foreach(var peer in scope.Concat(CrossSections()).Distinct().Where(g=>g!=owner))
                {
                    if(matrices[peer] is not double[] m || Rules.ProjectPoint(axis,m) is not double[] center) continue;
                    for(int i=0;i<2;i++)
                    {
                        var sign=FacetComponent(n,m,i);
                        if(!Rules.TrueShape(sign)) continue;
                        foreach(var duplicate in Matching(peer,i,center[i]+one*sign*peer.Scale,center[i]+two*sign*peer.Scale))
                        {
                            if(!PlainLinearCandidate(duplicate.Dimension)) continue;
                            if(audit!=null)
                                findings.Add(peer.View.GetName2()+" · D234 相同两铣平面的对边距已在左视图表达。");
                            else
                            {
                                HideRedundantDimension(duplicate.Dimension);
                                linksByAxis.Remove((peer,i==0));
                            }
                        }
                    }
                }
                return true;
            }
            var candidates=new List<(ViewGeometry G,bool H,double A,double B,object First,object Last,bool Arc)>();
            var views=preferred!=null?new[]{preferred}:endFirst?scope.Concat(CrossSections()):scope;
            foreach(var g in views.OrderByDescending(g=>endFirst && profiles.All(p=>p.G!=g)))
            {
                if(matrices[g] is not double[] m || Rules.ProjectPoint(axis,m) is not double[] center) continue;
                for(int i=0;i<2;i++)
                {
                    var sign=m[i]*n[0]+m[i+3]*n[1]+m[i+6]*n[2];
                    if(Math.Abs(Math.Abs(sign)-1)>1e-6) continue;
                    var a=center[i]+one*sign*g.Scale;
                    var b=center[i]+two*sign*g.Scale;
                    if(Matching(g,i,a,b).Any()) return Keep(g);
                    object At(HashSet<object> set,double at)
                    {
                        var line=g.Lines.FirstOrDefault(l=>set.Contains(l.Entity) && l.Aligned(i!=0) &&
                            Rules.DatumStation(l.Start[i],at,g.Scale)).Entity;
                        if(line!=null || preferred==null || opposite==null) return line;
                        return g.Vertices.Concat(g.OutlineVertices).FirstOrDefault(p=>
                            p.Entity is IVertex && Rules.DatumStation(Coordinate(p,i==0),at,g.Scale) &&
                            OnFace(set,p.Entity)).Entity;
                    }
                    var first=At(aEdges,a);
                    var last=At(bEdges,b);
                    if(first==null) continue;
                    var arc=last==null && opposite==null;
                    if(arc)
                    {
                        var target=g.Arcs.FirstOrDefault(r=>r.TrueShape && bEdges.Contains(r.Edge) &&
                            SameAxis(r.Rim.Axis,axis) && EquivalentValue(r.Rim.Diameter,2*radius));
                        last=target.Edge;
                    }
                    if(last==null && opposite==null && CanReadOutline && profiles.Any(p=>p.G==g))
                    {
                        // 临时剪影仅用纸面直线筛选。待选中具体候选后重新取得，避免跨标注持有剪影。
                        last=cylinder;
                        arc=false;
                    }
                    if(last==null) continue;
                    candidates.Add((g,i==0,a,b,first,last,arc));
                }
            }
            foreach(var x in candidates)
            {
                if(audit!=null) break;
                if(x.Last is IFace2 face)
                {
                    if(!CanReadOutline) continue;
                    var frame=x.G.View.ModelToViewTransform?.ArrayData as double[];
                    foreach(var l in FaceSilhouettes(x.G.View,face,frame))
                    {
                        if(!l.Aligned(!x.H) || !Rules.DatumStation(l.Start[x.H?0:1],x.B,x.G.Scale) ||
                           l.Entity is not ISilhouetteEdge e || !Equals(e.GetFace(),face)) continue;
                        var pick=new OutlinePick{Edge=e,X=(l.Start[0]+l.End[0])/2,Y=(l.Start[1]+l.End[1])/2};
                        if(Measure(x.G,x.H,x.A,x.B,x.First,pick,outlineFace:face)) return true;
                        break;
                    }
                }
                else if(Measure(x.G,x.H,x.A,x.B,x.First,x.Last,x.Arc,highSide:highSide)) return Keep(x.G);
            }
            return false;
        }
        bool LocateFlat(IFace2 face,double[] n,double height)
        {
            var faceEdges=new HashSet<object>(Edges(face));
            foreach(var g in scope.Concat(CrossSections()).Distinct())
            {
                if(!matrices.TryGetValue(g,out var m) || m==null || m.Length<13 ||
                    !Rules.TrueShape(FacetComponent(dir,m,2))) continue;
                var circle=g.Circles.FirstOrDefault(c=>SameAxis(c.Axis,axis) && ShaftRim(c));
                if(circle.Entity==null) continue;
                for(int i=0;i<2;i++)
                {
                    var sign=FacetComponent(n,m,i);
                    if(!Rules.TrueShape(sign)) continue;
                    bool h=i==0;
                    var origin=Coordinate(circle,h);
                    var station=origin+sign*height*g.Scale;
                    var side=g.Lines.FirstOrDefault(l=>faceEdges.Contains(l.Entity) && l.Aligned(!h) &&
                        Rules.DatumStation(l.Start[i],station,g.Scale));
                    if(side.Entity==null) continue;
                    bool Fit(IDisplayDimension d)=>SheetRefs(d) is {Length:2} refs &&
                        refs.Contains(side.Entity) && refs.Contains(circle.Entity);
                    if(Verified(g).Any(x=>x.Horizontal==h && Fit(x.Dimension) &&
                        Rules.MeasuredExtremes(x.Start,x.End,Math.Min(origin,station),Math.Max(origin,station),g.Scale))) return true;
                    if(audit==null && !dimensions[g].Any(Fit) && AddLinear(g,side.Entity,circle.Entity,height,h,pitch.First,
                        midpoint:(origin+station)/2,prepare:UseArcCenters,verify:Fit,
                        accepted:d=>additions.Add((g,h,origin,station)))) return true;
                }
            }
            return false;
        }
        bool MarkPairedFlatWidth(IFace2 first,IFace2 second,double[] normal)
        {
            var firstEdges=new HashSet<object>(Edges(first));
            var secondEdges=new HashSet<object>(Edges(second));
            var rangeA=FlatRange(first);
            var rangeB=FlatRange(second);
            if(rangeA.Start==null || rangeB.Start==null) return false;
            var distanceA=OffsetOn(rangeA.Start,normal);
            var distanceB=OffsetOn(rangeB.Start,normal);
            var width=Math.Abs(distanceA-distanceB);
            bool Belongs(object entity,HashSet<object> edges,IFace2 face)=>Equals(entity,face) || edges.Contains(entity) ||
                entity is IVertex vertex && vertex.GetEdges() is object[] incident && incident.Any(edges.Contains);
            bool SamePair(LinearSpan s,ViewGeometry g)
            {
                var m=matrices[g];
                if(m==null || !Rules.TrueShape(FacetComponent(normal,m,s.Horizontal?0:1)) ||
                    !EquivalentValue(s.Length/g.Scale,width) || SheetRefs(s.Dimension) is not {Length:2} r) return false;
                return r.Any(e=>Belongs(e,firstEdges,first)) && r.Any(e=>Belongs(e,secondEdges,second));
            }
            var controls=scope.SelectMany(g=>FlatSpans(g).Where(s=>SamePair(s,g)).Select(s=>(G:g,Span:s))).ToArray();
            // 横孔贯穿两铣平面，或已有图明确控制两面间距时，保留这个控制量。
            // 另一类双削边以同一加工面的弦宽控制，沿用真形宽度规则。
            var pierced=firstEdges.SelectMany(AdjacentFaces).Where(f=>f.FaceInSurfaceSense() &&
                f.GetSurface() is ISurface surf && surf.IsCylinder() && surf.CylinderParams is double[] hole &&
                Rules.TrueShape(hole[3]*normal[0]+hole[4]*normal[1]+hole[5]*normal[2])).ToArray();
            if(controls.Length>0 || pierced.Length>0 && secondEdges.SelectMany(AdjacentFaces).Any(pierced.Contains))
            {
                var shouldersA=firstEdges.SelectMany(AdjacentFaces).Where(f=>IsPerpendicularPlane(f,axis)).Distinct().ToArray();
                var shouldersB=secondEdges.SelectMany(AdjacentFaces).Where(f=>IsPerpendicularPlane(f,axis)).Distinct().ToArray();
                // 只认能看清两侧实线和同站外伸台肩的纵向视图。端视图不能通过这项判定。
                foreach(var g in scope.OrderByDescending(v=>v==layoutSide))
                {
                    var m=matrices[g];
                    if(!Rules.AxialProjection(axis,m,out var h,out _) ||
                        !Rules.TrueShape(FacetComponent(normal,m,h?1:0))) continue;
                    bool VisibleSide(HashSet<object> edges,IFace2 face)
                    {
                        if(g.Lines.Any(l=>l.Aligned(h) && l.Length>tol*g.Scale && edges.Contains(l.Entity))) return true;
                        var ends=g.Vertices.Concat(g.OutlineVertices).Where(p=>p.Entity is IVertex &&
                            Belongs(p.Entity,edges,face)).Select(p=>Coordinate(p,h)).ToArray();
                        return ends.Length>=2 && ends.Max()-ends.Min()>tol*g.Scale;
                    }
                    if(!VisibleSide(firstEdges,first) || !VisibleSide(secondEdges,second)) continue;
                    double[] ShoulderStations(IFace2[] planes,double side)
                    {
                        var result=new List<double>();
                        foreach(var shoulder in planes)
                        {
                            var edges=new HashSet<object>(Edges(shoulder));
                            var projected=g.Rims.Concat(g.EndArcs).Where(r=>edges.Contains(r.Entity) &&
                                SameAxis(r.Axis,axis) && r.Diameter/2>Math.Abs(side)+tol);
                            result.AddRange(projected.Select(r=>Coordinate(r,h)));
                            var center=Rules.ProjectPoint(axis,m)[h?1:0];
                            var sign=FacetComponent(normal,m,h?1:0)*Math.Sign(side);
                            var sideAt=center+sign*Math.Abs(side)*g.Scale;
                            foreach(var l in g.Lines.Where(l=>edges.Contains(l.Entity) && l.Aligned(!h)))
                                if(Math.Max(sign*(l.Start[h?1:0]-sideAt),sign*(l.End[h?1:0]-sideAt))>tol*g.Scale)
                                    result.Add(l.Start[h?0:1]);
                        }
                        return result.ToArray();
                    }
                    var left=ShoulderStations(shouldersA,distanceA);
                    var right=ShoulderStations(shouldersB,distanceB);
                    if(!left.Any(a=>right.Any(b=>Rules.DatumStation(a,b,g.Scale)))) continue;
                    if(controls.Any(c=>c.G!=g && !PlainLinearCandidate(c.Span.Dimension)))
                    {
                        findings.Add(g.View.GetName2()+" · 两铣平面间距已有独立控制，保留原尺寸及公差。");
                        return true;
                    }
                    var ok=Across(first,second,null,0,normal,distanceA,distanceB,false,g,highSide:true);
                    if(!ok) findings.Add(g.View.GetName2()+" · 未核实显示两侧面和台肩的视图上的两铣平面间距。");
                    else if(audit==null && g.View.ReferencedDocument is IModelDoc2 model)
                    {
                        var idA=AttachedId(model,first);
                        var idB=AttachedId(model,second);
                        if(!string.IsNullOrEmpty(idA) && !string.IsNullOrEmpty(idB) && idA!=idB)
                            flatWidthProofs.Add((g.View.GetName2(),model.GetPathName(),g.View.ReferencedConfiguration,idA,idB,width));
                        else findings.Add(g.View.GetName2()+" · 两削平面缺少可区分的持久引用，复开需核对。");
                        PluginDiagnosticLog.Record("两铣平面间距",g.View.GetName2()+" · "+Millimetres(width)+" mm · 两侧面及同站台肩");
                    }
                    return ok;
                }
                if(controls.Length>0)
                {
                    findings.Add("两削平面间距已有尺寸，纵向视图的两侧面与同站台肩未核实，保留原标注。");
                    return true;
                }
            }
            foreach(var (g,h,_,_) in profiles.OrderByDescending(p=>p.G==layoutFront))
            {
                if(matrices[g] is not double[] m || !Rules.TrueShape(FacetComponent(normal,m,2))) continue;
                var j=h?1:0;
                var modelEdges=g.Lines.Where(l=>l.Aligned(h) && firstEdges.Contains(l.Entity))
                    .OrderByDescending(l=>l.Length).ToArray();
                foreach(var a in modelEdges)
                foreach(var b in modelEdges.Where(b=>!Equals(a.Entity,b.Entity) &&
                    Rules.MeasuredExtremes(Math.Min(b.Start[1-j],b.End[1-j]),Math.Max(b.Start[1-j],b.End[1-j]),
                        Math.Min(a.Start[1-j],a.End[1-j]),Math.Max(a.Start[1-j],a.End[1-j]),g.Scale) &&
                    !Rules.DatumStation(a.Start[j],b.Start[j],g.Scale)))
                {
                    var lo=Math.Min(a.Start[j],b.Start[j]);
                    var hi=Math.Max(a.Start[j],b.Start[j]);
                    bool Attached(LinearSpan d)=>d.Horizontal!=h &&
                        Rules.MeasuredExtremes(d.Start,d.End,lo,hi,g.Scale) &&
                        SheetRefs(d.Dimension) is {Length:2} refs && refs.Contains(a.Entity) && refs.Contains(b.Entity);
                    if(!Verified(g).Any(Attached) && !Measure(g,!h,lo,hi,a.Entity,b.Entity)) continue;
                    if(!sizedFlatProfiles.Any(p=>p.View==g.View &&
                        (Equals(p.First,first) && Equals(p.Last,second) || Equals(p.First,second) && Equals(p.Last,first))))
                        sizedFlatProfiles.Add((g.View,first,second,axis));
                    foreach(var peer in scope)
                    foreach(var span in Verified(peer))
                    {
                        var refs=SheetRefs(span.Dimension);
                        if(refs.Length!=2 || !PlainLinearCandidate(span.Dimension) ||
                            !refs.Any(e=>firstEdges.Contains(e) && !secondEdges.Contains(e)) ||
                            !refs.Any(e=>secondEdges.Contains(e) && !firstEdges.Contains(e)) ||
                            !matrices.TryGetValue(peer,out var target) || target==null ||
                            !Rules.TrueShape(FacetComponent(normal,target,span.Horizontal?0:1))) continue;
                        if(audit==null) HideRedundantDimension(span.Dimension);
                        else findings.Add(peer.View.GetName2()+" · 同一双削边已按真形宽度表达，重复对边距可省略。");
                    }
                    return true;
                }
            }
            return false;
        }
        (double[] Start,double[] End) FlatRange(IFace2 face)
        {
            var points=Edges(face).SelectMany(e=>new[]{e.GetStartVertex() as IVertex,e.GetEndVertex() as IVertex})
                .OfType<IVertex>().Select(v=>v.GetPoint() as double[]).OfType<double[]>()
                .OrderBy(Station).ToArray();
            return points.Length<2?default:(points[0],points[points.Length-1]);
        }
        var endFlats=new HashSet<IFace2>();
        var frontProfile=layoutFront??profiles[0].G;
        {
            foreach(var group in walls.Keys.GroupBy(f=>f.GetBody()))
            {
                if(group.Key is not IBody2 body || body.GetFaceCount()>EntityLimit || body.GetFaces() is not object[] bodyFaces) continue;
                var wall=group.OrderByDescending(f=>walls[f][0].Diameter).First();
                var radius=walls[wall][0].Diameter/2;
                var flats=(from face in bodyFaces.OfType<IFace2>()
                           where face.GetSurface() is ISurface surface && surface.IsPlane() &&
                               face.Normal is double[] normal && Math.Abs(Dot(normal,dir))<1e-6 &&
                               scope.Any(g=>matrices[g] is double[] m && Rules.AxialProjection(axis,m,out var h,out _) &&
                                   Rules.TrueShape(FacetComponent(normal,m,h?1:0)))
                           let range=FlatRange(face)
                           where range.Start!=null
                           let n=face.Normal as double[]
                           let distance=OffsetOn(range.Start,n)
                           where distance>tol && distance<radius-tol
                           select (Face:face,Normal:n,Range:range,Distance:distance)).ToArray();
                foreach(var a in flats)
                {
                    if(endFlats.Contains(a.Face)) continue;
                    var matches=flats.Where(b=>!Equals(a.Face,b.Face) && !endFlats.Contains(b.Face) &&
                        Rules.PairedShaftFlats(Dot(a.Normal,b.Normal),a.Distance,b.Distance,
                            Station(a.Range.Start),Station(a.Range.End),Station(b.Range.Start),Station(b.Range.End)))
                        .Take(2).ToArray();
                    if(matches.Length!=1) continue;
                    var b=matches[0];
                    if(!mainFlatLengths.TryGetValue(frontProfile.View,out var lengths))
                        mainFlatLengths[frontProfile.View]=lengths=new();
                    if(!lengths.Contains(a.Range)) lengths.Add(a.Range);
                    var expressed=MarkPairedFlatWidth(a.Face,b.Face,a.Normal);
                    endFlats.Add(a.Face);
                    endFlats.Add(b.Face);
                    Check("D234 成对削平面的宽度控制",expressed);
                }
            }
        }
        // 在端视图直接识别同一轴段的相对铣平面。铣平切断外圆壁时不能要求两面都与同一片圆柱共边。
        foreach(var end in scope.Where(g=>profiles.All(p=>p.G!=g)))
        {
            if(matrices[end] is not double[] m || !Rules.TrueShape(FacetComponent(dir,m,2))) continue;
            var chords=(from edge in end.Lines
                        where edge.Entity is IEdge && (edge.Aligned(true) || edge.Aligned(false))
                        from face in AdjacentFaces(edge.Entity)
                        where face.GetSurface() is ISurface surface && surface.IsPlane() &&
                            face.Normal is double[] normal && Math.Abs(Dot(normal,dir))<1e-6
                        select (Face:face,Normal:face.Normal as double[])).Distinct().GroupBy(x=>x.Face)
                .Select(g=>g.First()).ToArray();
            var flats=chords.Select(chord=>(chord.Face,chord.Normal,Range:FlatRange(chord.Face),
                Cylinder:Edges(chord.Face).SelectMany(AdjacentFaces).FirstOrDefault(walls.ContainsKey)))
                .Where(chord=>chord.Range.Start!=null && chord.Cylinder!=null).ToArray();
            foreach(var a in flats)
            {
                if(endFlats.Contains(a.Face)) continue;
                var height=OffsetOn(a.Range.Start,a.Normal);
                var radius=walls[a.Cylinder][0].Diameter/2;
                if(height<=tol || height>=radius-tol) continue;
                var mates=flats.Where(b=>!Equals(a.Face,b.Face) && !endFlats.Contains(b.Face) &&
                    Equals(a.Face.GetBody(),b.Face.GetBody()) && EquivalentValue(radius,walls[b.Cylinder][0].Diameter/2) &&
                    Rules.PairedShaftFlats(Dot(a.Normal,b.Normal),height,OffsetOn(b.Range.Start,b.Normal),
                        Station(a.Range.Start),Station(a.Range.End),Station(b.Range.Start),Station(b.Range.End))).Take(2).ToArray();
                if(mates.Length!=1) continue;
                var opposite=mates[0];
                if(Rules.ProjectPoint(axis,m) is double[] center)
                {
                    var along=Rules.TrueShape(FacetComponent(a.Normal,m,1));
                    var station=center[along?1:0];
                    var shown=HasFullAxis(end.View,along,station) ||
                        audit==null && InsertFullViewCenterline(end,along,station) && HasFullAxis(end.View,along,station);
                    Check(end.View.GetName2()+" · 对称削边中心线",shown);
                }
                if(audit==null && layoutFront!=null && profiles.Any(p=>p.G==layoutFront && !p.H))
                {
                    if(!mainFlatLengths.TryGetValue(layoutFront.View,out var lengths))
                        mainFlatLengths[layoutFront.View]=lengths=new();
                    lengths.Add(a.Range);
                }
                if(endFlats.Contains(a.Face) && endFlats.Contains(opposite.Face) ||
                    !MarkPairedFlatWidth(a.Face,opposite.Face,a.Normal)) continue;
                endFlats.Add(a.Face);
                endFlats.Add(opposite.Face);
                Check("D234 对称双削边真形宽度",true);
            }
        }
        var flatFaces=new HashSet<IFace2>();
        HashSet<IFace2> linkedRimChamfers=null;
        var flatDirections=new List<(IFace2 Face,double[] Normal,double Start)>();
        var keyedDirections=new List<(IFace2 Face,double[] Normal,double Start)>();
        var transitions=new HashSet<IFace2>();
        void CheckFlatTransition(string key,IFace2 face,IFace2 skin)
        {
            foreach(var other in Edges(face).SelectMany(AdjacentFaces).Distinct().Where(f=>!Equals(f,face) && !Equals(f,skin)))
            {
                if(!transitions.Add(other) || other.GetFeature() is not IFeature owner) continue;
                string type=owner.GetTypeName2();
                if(type!="Chamfer" && type!="Fillet") continue;
                var relevant=scope.Where(g=>g.Lines.Any(l=>l.Entity is IEdge e && Edges(other).Contains(e)) ||
                    g.Arcs.Any(a=>Edges(other).Contains(a.Edge))).ToArray();
                var refs=new HashSet<object>(Edges(other)){other};
                bool covered=relevant.Any(g=>(audit?.Dimensions(g.View)??Dimensions(g.View).ToArray()).Any(d=>
                    (d.Type2==(int)swDimensionType_e.swChamferDimension || d.Type2==(int)swDimensionType_e.swRadialDimension) &&
                    (audit==null || Qualified(g.View,d)) && SheetRefs(d).Any(refs.Contains))) ||
                    groupedFilletWalls.ContainsKey(other) || type=="Chamfer" &&
                    (linkedRimChamfers??=new HashSet<IFace2>(scope.SelectMany(g=>AttachedChamferLeaders(g.View,audit))
                        .SelectMany(c=>c.Faces))).Contains(other);
                Check(key+"端部"+(type=="Chamfer"?"倒角":"圆角")+"关联",covered);
            }
        }

        foreach(var entry in walls)
        {
            stop.ThrowIfCancellationRequested();
            var wall=entry.Key;
            var radius=entry.Value[0].Diameter/2;
            if(Edges(wall).Length>EntityLimit) { Check(Label("D233/D234")+"复杂轴段切面",false); continue; }
            var sides=Sides(wall).GroupBy(x=>x.Face).ToArray();
            if(sides.Length==0) continue;
            var flats=sides.Where(group=>group.Count()==2).Select(group=>group.ToArray())
                .Where(pair=>Math.Abs(Station(pair[0].A)-Station(pair[1].A))<=tol &&
                    Math.Abs(Station(pair[0].B)-Station(pair[1].B))<=tol &&
                    OffsetOn(pair[0].A,pair[0].Normal)>tol && OffsetOn(pair[0].A,pair[0].Normal)<radius-tol)
                .Select(pair=>pair[0]).ToList();
            // 圆柱上的局部平面与闭合多边形分开。先按真实轴向范围识别对侧，再判断是否对称。
            if(flats.Count<=2)
            while(flats.Count>0)
            {
                var a=flats[0];
                flats.RemoveAt(0);
                if(!flatFaces.Add(a.Face)) continue;
                var height=OffsetOn(a.A,a.Normal);
                var start=Station(a.A);
                var finish=Station(a.B);
                int mate=flats.FindIndex(b=>Math.Abs(Dot(a.Normal,b.Normal)+1)<1e-6 &&
                    Math.Abs(start-Station(b.A))<=tol && Math.Abs(finish-Station(b.B))<=tol);
                var key=Label("D234 铣平");
                var refs=new HashSet<object>(Edges(a.Face));
                flatDirections.Add((a.Face,a.Normal,start));
                if(mate<0)
                {
                    if(!endFlats.Contains(a.Face))
                    {
                        var located=LocateFlat(a.Face,a.Normal,height);
                        Check(key+"削边平面至轴线",located);
                        if(located)
                            foreach(var peer in scope)
                            foreach(var span in Verified(peer))
                            {
                                if(!matrices.TryGetValue(peer,out var pose) || pose==null ||
                                    !Rules.TrueShape(FacetComponent(a.Normal,pose,span.Horizontal?0:1)) ||
                                    !EquivalentValue(span.Length/peer.Scale,height+radius) || !PlainLinearCandidate(span.Dimension) ||
                                    SheetRefs(span.Dimension) is not {Length:2} pair ||
                                    !pair.Any(refs.Contains) || !pair.Any(e=>!refs.Contains(e) &&
                                        (Edges(wall).Contains(e) || e is ISilhouetteEdge edge && Equals(edge.GetFace(),wall)))) continue;
                                if(audit==null) HideRedundantDimension(span.Dimension);
                                else findings.Add(peer.View.GetName2()+" · 同一单侧削边已按轴线定位，重复的对侧距离可省略。");
                            }
                    }
                }
                else
                {
                    var b=flats[mate];
                    flats.RemoveAt(mate);
                    flatFaces.Add(b.Face);
                    refs.UnionWith(Edges(b.Face));
                    flatDirections.Add((b.Face,b.Normal,Station(b.A)));
                    var oppositeHeight=OffsetOn(b.A,b.Normal);
                    if(Rules.PairedShaftFlats(Dot(a.Normal,b.Normal),height,oppositeHeight,start,finish,Station(b.A),Station(b.B)))
                    {
                        Check(key+"真形宽度",endFlats.Contains(a.Face) && endFlats.Contains(b.Face) ||
                            MarkPairedFlatWidth(a.Face,b.Face,a.Normal));
                        Check(key+"对称轴",profiles.Any(p=>HasFullAxis(p.G.View,p.H,p.Center)));
                    }
                    else
                    {
                        Check(key+"第一侧轴线基准定位",LocateFlat(a.Face,a.Normal,height));
                        Check(key+"第二侧轴线基准定位",LocateFlat(b.Face,b.Normal,oppositeHeight));
                    }
                    CheckFlatTransition(key,b.Face,wall);
                }
                Axial(key,a.A,a.B,refs,locate:false,local:true);
                Check(key+"原始外径",sized.Contains(wall));
                CheckFlatTransition(key,a.Face,wall);
            }

            // 槽两侧外法线相向，且各自与同一个槽底平面相交。
            var lips=sides.Where(group=>group.Count()==1).Select(group=>group.First()).ToArray();
            if(lips.Length<2) continue;
            var neighbors=lips.ToDictionary(x=>x.Face,x=>Sides(x.Face).ToArray());
            var bottoms=new HashSet<IFace2>();
            for(int i=0;i<lips.Length;i++)
            for(int j=i+1;j<lips.Length;j++)
            {
                var a=lips[i];
                var b=lips[j];
                var u=OffsetOn(a.A,a.Normal);
                var v=OffsetOn(b.A,a.Normal);
                if(Math.Abs(Dot(a.Normal,b.Normal)+1)>1e-6 || v-u<=tol ||
                    Math.Abs(Station(a.A)-Station(b.A))>tol || Math.Abs(Station(a.B)-Station(b.B))>tol) continue;
                var face=neighbors[a.Face].FirstOrDefault(x=>Math.Abs(Dot(x.Normal,a.Normal))<1e-6 &&
                    neighbors[b.Face].Any(y=>Equals(x.Face,y.Face)));
                if(face.Face==null || !bottoms.Add(face.Face)) continue;
                var depthBase=OffsetOn(face.A,face.Normal);
                if(depthBase<=tol || OffsetOn(a.A,face.Normal)<=depthBase+tol ||
                   OffsetOn(b.A,face.Normal)<=depthBase+tol) continue;
                var key=Label("D233 键槽");
                keyedDirections.Add((face.Face,face.Normal,Station(face.A)));
                var edges=Edges(face.Face);
                var ends=new List<double[]>{face.A,face.B};
                var uncertain=false;
                foreach(var edge in edges)
                {
                    if(edge.GetCurve() is not ICurve c) { uncertain=true; continue; }
                    if(c.IsLine()) continue;
                    if(!c.IsCircle() || c.CircleParams is not double[] circle || circle.Length<7 ||
                        Math.Abs(Math.Abs(circle[3]*face.Normal[0]+circle[4]*face.Normal[1]+circle[5]*face.Normal[2])-1)>1e-6 ||
                        Math.Abs(circle[6]*2-(v-u))>tol) { uncertain=true; continue; }
                    var sign=Math.Abs(Station(circle)-Station(face.A))<=tol?-1:1;
                    if(sign>0 && Math.Abs(Station(circle)-Station(face.B))>tol) { uncertain=true; continue; }
                    ends.Add(Enumerable.Range(0,3).Select(k=>circle[k]+sign*circle[6]*dir[k]).ToArray());
                }
                if(uncertain) Check(key+"槽端及轴向范围",false);
                else Axial(key,ends.OrderBy(Station).First(),ends.OrderByDescending(Station).First(),
                    new HashSet<object>(edges.Concat(Edges(a.Face)).Concat(Edges(b.Face))));
                Check(key+"宽度",Across(a.Face,b.Face,wall,radius,a.Normal,u,v,true));
                Check(key+"槽底至对侧母线",Across(face.Face,null,wall,radius,face.Normal,depthBase,-radius,true));
            }
        }

        if(flatDirections.Count>0 && keyedDirections.Count>0)
        {
            var endViews=scope.Concat(CrossSections()).Distinct().ToArray();
            var angles=endViews.SelectMany(g=>(audit?.Dimensions(g.View)??Dimensions(g.View).ToArray())
                .Where(d=>d.Type2==(int)swDimensionType_e.swAngularDimension).Select(d=>(g,d))).ToArray();
            foreach(var slot in keyedDirections)
            foreach(var flat in flatDirections)
            {
                var cosine=Math.Abs(Dot(flat.Normal,slot.Normal));
                var angle=Math.Acos(Math.Min(1,cosine));
                bool FaceVisible(ViewGeometry g,IFace2 face)=>g.Lines.Any(l=>l.Entity is IEdge e && Edges(face).Contains(e));
                var orthogonal=Rules.TrueShape(cosine) || cosine<1e-6;
                var visible=orthogonal && endViews.Any(g=>matrices.TryGetValue(g,out var m) && m?.Length>=13 &&
                    Rules.TrueShape(FacetComponent(dir,m,2)) && FaceVisible(g,flat.Face) && FaceVisible(g,slot.Face));
                Check(Label("防转")+"铣平站 "+Millimetres(flat.Start)+" 与键槽站 "+Millimetres(slot.Start)+" 的周向关系",
                    visible || FacetHasAngle(angles,flat.Face,slot.Face,angle));
            }
        }

        // 使用图纸引用的活动配置，避免为读取特征切换用户配置或回退模型。
        if(scope[0].View.ReferencedDocument is not IModelDoc2 model) return;
        var config=scope[0].View.ReferencedConfiguration;
        var threads=(model.FeatureManager.GetFeatures(false) as object[]??Array.Empty<object>()).OfType<IFeature>()
            .Where(f=>f.GetTypeName2() is "CosmeticThread" or "Thread" or "ThreadFeature").ToArray();
        if(threads.Length==0 && scope.All(g=>g.View.GetCThreadCount()==0)) return;
        if(!string.Equals(model.ConfigurationManager.ActiveConfiguration.Name,config,StringComparison.OrdinalIgnoreCase))
        {
            Check(Label("D235")+"引用配置的外螺纹信息",false);
            return;
        }
        var notes=new List<(ViewGeometry G,ICThread Thread,IAnnotation Annotation,object[] Refs)>();
        foreach(var g in scope)
        {
            if(g.View.GetCThreads() is not object[] list) continue;
            foreach(var t in list.OfType<ICThread>())
                if(t.GetAnnotation() is IAnnotation ann && !ann.IsDangling() &&
                    ann.GetAttachedEntities3() is object[] entities) notes.Add((g,t,ann,entities));
        }
        var matched=new HashSet<ICThread>();
        foreach(var feature in threads)
        {
            stop.ThrowIfCancellationRequested();
            if(feature.IsSuppressed2((int)swInConfigurationOpts_e.swSpecifyConfiguration,new[]{config}) is not bool[] {Length:>0} state || state[0]) continue;
            var definition=feature.GetDefinition();
            var cosmetic=definition as ICosmeticThreadFeatureData;
            var solid=definition as IThreadFeatureData;
            if(cosmetic!=null && cosmetic.DiameterType!=(int)swCosmeticThreadDiameterType_e.swCosmeticThread_MinorDiameter) continue;
            var edge=cosmetic?.Edge??solid?.Edge;
            if(solid!=null && edge!=null && AdjacentFaces(edge).Any(f=>f.FaceInSurfaceSense() &&
                f.GetSurface() is ISurface surf && surf.IsCylinder())) continue;
            var pair=walls.FirstOrDefault(x=>x.Value.Any(r=>Equals(r.Entity,edge)));
            if(pair.Key==null)
            {
                if(cosmetic!=null || solid!=null) Check(Label("D235")+"螺纹起始圆与轴段",false);
                continue;
            }
            var key=Label("D235 外螺纹");
            var spec=cosmetic?.ThreadCallout??solid?.Size;
            var calls=notes.Where(x=>x.Refs.Contains(edge)).OrderByDescending(x=>x.G==profiles[0].G).ToArray();
            bool Visible(ICThread t)=>t.ThreadCallout is INote note && note.GetAnnotation() is IAnnotation ann &&
                ann.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !ann.IsDangling() &&
                Rules.ShaftThreadText(spec,note.GetText()) &&
                Rules.ThreadHandMatches(spec,note.GetText(),solid?.RightHanded);
            if(audit==null && calls.Length>0 && calls.All(x=>x.Thread.ThreadCallout==null) &&
                cosmetic!=null && Rules.ShaftThreadText(spec,spec) && document is IDrawingDoc drawing)
            {
                var target=calls.FirstOrDefault(x=>profiles.Any(p=>p.G==x.G) &&
                    x.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden);
                if(target.Annotation!=null)
                {
                    document.ClearSelection2(true);
                    try { if(target.Annotation.Select3(false,null)) drawing.InsertThreadCallout(); }
                    finally { document.ClearSelection2(true); }
                }
            }
            foreach(var call in calls) matched.Add(call.Thread);
            var complete=calls.Any(x=>Visible(x.Thread));
            Check(key+"模型规格及公差等级",complete);
            var start=pair.Value.First(r=>Equals(r.Entity,edge));
            var ends=pair.Value.Where(r=>AxisDistance(r.Axis,start.Axis)>tol).ToArray();
            var length=cosmetic!=null && cosmetic.StartFromFacePlane==null &&
                cosmetic.ApplyThread==(int)swCosmeticThreadType_e.swApplyCosmeticThread_Blind &&
                cosmetic.EndCondition==(int)swCosmeticEndConditions_e.swEndConditionBlind ? cosmetic.BlindDepth :
                solid!=null && !solid.Offset && solid.EndCondition==(int)swThreadEndCondition_e.swThreadEndCondition_Blind ?
                solid.BlindDepth : 0;
            if(ends.Length==1 && length>tol && Math.Abs(AxisDistance(start.Axis,ends[0].Axis)-length)<=tol)
                Axial(key,start.Axis,ends[0].Axis,new HashSet<object>{edge,ends[0].Entity},false);
            else Check(key+"有效长度与终止面",false);
            if(!complete || cosmetic==null || !(cosmetic.Diameter>tol)) continue;
            foreach(var g in scope)
            foreach(var d in dimensions[g])
            {
                if((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swDiameterDimension ||
                   (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation ann ||
                   ann.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                   !Equals(DisplayFeature(g.View,d),feature) ||
                   !EquivalentValue(audit?.Value(d)??ReadValue(d),cosmetic.Diameter)) continue;
                if(audit==null && PlainDiameter(d) && !Rules.PreserveChainControl(d.GetNameForSelection())) HideDimension(d);
                else findings.Add(key+"请区分同一外螺纹的辅助小径与独立控制尺寸。");
            }
        }
        if(notes.Any(n=>!matched.Contains(n.Thread) && walls.Any(x=>n.Refs.Contains(x.Key) ||
            x.Value.Any(r=>n.Refs.Contains(r.Entity)))))
            Check(Label("D235")+"外螺纹规格、等级和有效长度",false);
    }
}
