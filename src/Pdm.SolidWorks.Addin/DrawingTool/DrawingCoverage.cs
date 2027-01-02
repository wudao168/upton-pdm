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
    // 关联失效不能被另一零件、配置、孔组、方向或无关剖面抵扣。
    private bool RelatedAttachment(IDisplayDimension d,object[] targets)
    {
        if(audit.Annotation(d) is not IAnnotation a || audit.Dangling(a) || !audit.OnPaper(a)) return false;
        foreach(var e in audit.Attached(a))
        {
            if(e==null) continue;
            if(targets.Contains(e)) return true;
            if(e is IEdge && AdjacentFaces(e).Any(f=>f!=null && targets.Contains(f))) return true;
            if(e is IFace2 face && targets.OfType<IEdge>().Any(edge=>AdjacentFaces(edge).Contains(face))) return true;
        }
        return false;
    }

    // 同一轮只索引一次附件。缓存只属于当前读回快照，重建、换页集合或复开后重新获取。
    private readonly Dictionary<IView,Dictionary<object,List<IDisplayDimension>>> byAttachment=new();
    private Dictionary<object,List<IDisplayDimension>> AttachmentIndex(IView view)
    {
        if(byAttachment.TryGetValue(view,out var known)) return known;
        var map=new Dictionary<object,List<IDisplayDimension>>();
        void Add(object target,IDisplayDimension d)
        {
            if(target==null) return;
            if(!map.TryGetValue(target,out var ds)) map[target]=ds=new();
            ds.Add(d);
        }
        foreach(var d in audit.Dimensions(view))
        {
            if(audit.Annotation(d) is not IAnnotation a || audit.Dangling(a) || !audit.OnPaper(a) ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || audit.Overridden(d) ||
                !d.ShowDimensionValue && !audit.Callout(d) || ModelSketchSource(view,d,a,audit)) continue;
            foreach(var e in audit.Attached(a))
            {
                Add(e,d);
                if(e is IEdge) foreach(var face in AdjacentFaces(e)) Add(face,d);
            }
        }
        return byAttachment[view]=map;
    }

    private bool OtherEvidence(IView owner,bool? horizontal,params object[] targets)
    {
        var keys=new HashSet<object>(targets.Where(t=>t!=null));
        if(keys.Count==0) return false;
        foreach(var edge in targets.OfType<IEdge>())
            foreach(var face in AdjacentFaces(edge)) if(face!=null) keys.Add(face);
        foreach(var v in audit.Views)
        {
            var local=Equals(owner,v);
            if(!local && (!Equals(v.ReferencedDocument,owner.ReferencedDocument) ||
                v.ReferencedConfiguration!=owner.ReferencedConfiguration || audit.UnverifiedDerived.Contains(v))) continue;
            var map=AttachmentIndex(v);
            foreach(var d in keys.Where(map.ContainsKey).SelectMany(key=>map[key]).Distinct())
            {
                if(local && (!IsOrdinate(d) || audit.CheckedOrdinates.ContainsKey(d))) continue;
                if(local && horizontal.HasValue && (audit.Kind(d)==swDimensionType_e.swHorOrdinateDimension && !horizontal.Value ||
                    audit.Kind(d)==swDimensionType_e.swVertOrdinateDimension && horizontal.Value)) continue;
                // 不能用同一大平面上的另一个孔口冒充目标实体。
                if(RelatedAttachment(d,targets)) return true;
            }
        }
        return false;
    }

    private bool Qualified(IView view,IDisplayDimension d)
    {
        if(!audit.ViewOnPaper(view) || audit.Annotation(d) is not IAnnotation note || audit.Dangling(note) || !audit.OnPaper(note) ||
            note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            audit.Overridden(d) || !(d.ShowDimensionValue || audit.Callout(d)) || !audit.Callout(d) && ReferenceOnly(d,audit) ||
            !audit.Attached(note).Any(x=>x is IEdge or IFace2 or IVertex or ISilhouetteEdge) ||
            audit.StockDimension(view,d) || ModelSketchSource(view,d,note,audit)) return false;
        return CheckedText(d)?.Any(char.IsDigit)==true;
    }

    // 只从当前图页的有效尺寸建立索引，按模型空间方向合并各个正投影，防止同值异向抵扣。
    private sealed class RangeProof
    {
        internal ViewGeometry G;
        internal bool H,Found,Pending;
        internal double Low,High;
        internal double[] Direction;
        internal bool Parallel(RangeProof other)=>Math.Abs(Direction.Zip(other.Direction,(a,b)=>a*b).Sum())>0.999999;
    }

    internal void CheckDocumentCoverage(IView main,List<string> findings)
    {
        // 旧图的独立坐标页只提供核实过的孔位证据。普通图页上的同页孔表不排除所在视图。
        var views=audit.Views.Where(v=>!audit.LegacyCoordinatePage(v)).ToArray();
        if(views.Length==0 && audit.Views.Length>0)
            audit.Coverage.Set("PG04 未核实主体视图，坐标附页不能代替完整的加工表达",null);
        if(views.Length>0) CheckRequired(views,main,findings);
    }

    internal void CheckRequired(IView[] views,IView main,List<string> findings)
    {
        if(audit==null) return;
        var report=audit.Coverage;
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            try { ReviewBrokenViews(views,findings); }
            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
            {
                PluginDiagnosticLog.Record("断裂视图复核",ex.ToString());
                findings.Add("BR19 断裂信息未能完整读取，请复核断裂视图和真实尺寸。");
            }
            var assemblies=views.Where(v=>v.ReferencedDocument is IAssemblyDoc && !audit.UnverifiedDerived.Contains(v)).ToArray();
            if(assemblies.Length>0)
            {
                ReviewAssemblies(assemblies,findings);
                if(!views.Any(v=>v.ReferencedDocument is IPartDoc)) return;
            }
            var partViews=views.Where(v=>!audit.UnverifiedDerived.Contains(v) && !DrawingSheetLayout.Isometric(v) && v.ReferencedDocument is IPartDoc).ToArray();
            var parts=partViews.Where(v=>!v.IsFlatPatternView()).ToArray();
            foreach(var flat in partViews.Except(parts)) ReviewExistingFlat(flat,parts,findings);
            if(partViews.Length==0 && views.Length>0) report.Set("DC01 当前图页缺少可核对的零件模型",null);
            foreach(var group in parts.GroupBy(v=>(v.ReferencedDocument,v.ReferencedConfiguration)))
            {
                stop.ThrowIfCancellationRequested();
                var model=(IModelDoc2)group.Key.ReferencedDocument;
                var cfg=group.Key.ReferencedConfiguration;
                var label=model.GetTitle()+" ["+cfg+"] · ";
                Spring=audit.Spring(model,cfg,stop,findings);
                if(string.IsNullOrEmpty(cfg) || !string.Equals(cfg,model.ConfigurationManager.ActiveConfiguration?.Name,StringComparison.OrdinalIgnoreCase) ||
                    ((IPartDoc)model).GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] bodies || bodies.Length==0)
                {
                    if(Spring!=null) ReviewSpring(group.ToArray(),new List<IDisplayDimension>(),new List<ViewGeometry>(),main,label,findings);
                    report.Set(label+"DC01 配置或实体读取不完整",null);
                    // 可见实体为空不证明没有需要加工的隐藏实体，不切换配置或自动显示。
                    if(!string.IsNullOrEmpty(cfg) && string.Equals(cfg,model.ConfigurationManager.ActiveConfiguration?.Name,StringComparison.OrdinalIgnoreCase) &&
                        ((IPartDoc)model).GetBodies2((int)swBodyType_e.swSolidBody,false) is object[] {Length:>1} hidden &&
                        !((IPartDoc)model).IsWeldment() && hidden.OfType<IBody2>().All(b=>!b.IsSheetMetal()))
                        foreach(var body in hidden.OfType<IBody2>())
                            report.Set(label+"MB03 实体「"+body.Name+"」可见性与加工范围",null);
                    continue;
                }
                var solids=OrdinaryBodies(group.First(),bodies);
                Transmission=Spring?.Certain==true?null:audit.Drive(model,cfg,stop,findings);
                var shapes=new List<ViewGeometry>();
                var ranges=new List<RangeProof>();
                var byView=new Dictionary<IView,LinearSpan[]>();
                var onFace=new Dictionary<IFace2,List<IDisplayDimension>>();
                var diameterSources=new Dictionary<IView,List<IDisplayDimension>>();
                var all=new List<IDisplayDimension>();
                var evidence=new CoverageIndex(audit);
                bool partial=false;
                foreach(var view in group.OrderByDescending(v=>ReferenceEquals(v,main)))
                {
                    var displayed=audit.Dimensions(view).Where(d=>audit.Annotation(d) is IAnnotation a &&
                        a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
                    var valid=displayed.Where(d=>Qualified(view,d)).ToArray();
                    var ordinals=displayed.Where(d=>IsOrdinate(d) && !audit.StockDimension(view,d)).ToArray();
                    var unresolved=ordinals.Count(d=>!audit.CheckedOrdinates.ContainsKey(d));
                    if(unresolved>0) report.Set(label+view.GetName2()+" · DC08 "+unresolved+" 个坐标站的实体引用",null);
                    if(valid.Length==0 && displayed.Length>0)
                        report.Set(label+view.GetName2()+" · DC07 未取得可核实的实体尺寸引用",null);
                    foreach(var d in valid)
                    {
                        var kind=audit.Kind(d);
                        if(audit.DeviationHeights.ContainsKey(d) || audit.FitHeights.ContainsKey(d))
                        {
                            var runs=(audit.DeviationHeights.TryGetValue(d,out var heights)?heights:Array.Empty<double>())
                            .Concat(audit.FitHeights.TryGetValue(d,out var fits)?fits:Array.Empty<double>()).ToArray();
                            report.Set(label+view.GetName2()+" · DC03 "+audit.SelectionName(d)+" 公差或配合显示",
                                runs.Length>0 && runs.All(x=>x>0)?true:null);
                        }
                        if(kind is swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension)
                            audit.ProjectionSpan(d);
                        var nativeDiameter=!audit.Callout(d) && (kind==swDimensionType_e.swDiameterDimension ||
                            LinearOrOrdinate(d) && Rules.DiameterPrefix(audit.Prefix(d))) && !IsThreadOrPitch(d);
                        if(nativeDiameter || audit.Callout(d))
                        {
                            if(!diameterSources.TryGetValue(view,out var list)) diameterSources[view]=list=new();
                            list.Add(d);
                        }
                        foreach(var entity in audit.Attached(audit.Annotation(d)))
                        {
                            IEnumerable<IFace2> faces=entity is IFace2 f ? new[]{f} :
                                entity is ISilhouetteEdge se && se.GetFace() is IFace2 wall ? new[]{wall} :
                                entity is IEdge ? AdjacentFaces(entity) :
                                nativeDiameter && entity is IVertex vertex && vertex.GetEdges() is object[] incident
                                    ? incident.SelectMany(AdjacentFaces).Distinct() : Array.Empty<IFace2>();
                            foreach(var face in faces)
                            {
                                if(!onFace.TryGetValue(face,out var recorded)) onFace[face]=recorded=new();
                                recorded.Add(d);
                            }
                        }
                    }
                    all.AddRange(valid);
                    var spans=byView[view]=ReadLinearSpans(view,valid);
                    evidence.Add(view,valid,spans);
                    if(view.GetSection()!=null || view.GetDetail()!=null || Auxiliary(view) || view.IsCropped() || view.IsBroken())
                        continue;
                    if(!layoutGeometry.TryGetValue(view,out var g))
                    {
                        RegisterDimensions(view,valid);
                        g=ReadGeometry(view,true);
                    }
                    var matrix=view.ModelToViewTransform?.ArrayData as double[];
                    if(!(g.Scale>0) || matrix==null || matrix.Length<13) { partial=true; continue; }
                    shapes.Add(g);
                    ReviewCoincidentEdges(g,findings);
                    for(int i=0;i<2;i++)
                    {
                        bool h=i==0;
                        if(!SolidExtent(view,matrix,i,out var lo,out var hi)) { partial=true; continue; }
                        if(bodies.Length==1) ReviewControlChain(view,h,spans,lo,hi,matrix,findings);
                        var kind=h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension;
                        var rail=ordinals.Where(d=>audit.CheckedOrdinates.ContainsKey(d)).Select(d=>audit.CheckedOrdinates[d])
                            .Where(p=>p.Direction==(int)kind).ToArray();
                        bool Station(double x,double origin)=>rail.Any(p=>Math.Abs(p.Origin-origin)<=Rules.StationTolerance*g.Scale &&
                            Math.Abs(p.Target-x)<=Rules.StationTolerance*g.Scale);
                        var found=spans.Any(s=>s.Horizontal==h && Rules.MeasuredExtremes(s.Start,s.End,lo,hi,g.Scale)) ||
                            Station(lo,lo) && Station(hi,lo) || Station(hi,hi) && Station(lo,hi);
                        bool? complete=false;
                        if(!found && bodies.Length==1 && audit.ViewOnPaper(view))
                            complete=FullProjectionSpan(g,h,lo,hi,displayed,out _);
                        ranges.Add(new RangeProof{G=g,H=h,Low=lo,High=hi,Found=found || complete==true,Pending=complete==null,
                            Direction=new[]{matrix[i],matrix[i+3],matrix[i+6]}});
                    }
                }
                if(Spring!=null) ReviewSpring(group.ToArray(),all,shapes,main,label,findings);
                ReviewTransmission(Transmission,label,group.ToArray(),shapes,all,findings);
                BodyDimensions(solids,shapes.ToArray(),byView,label,findings,partial);
                if(shapes.Count==0) { report.Set(label+"DC01 无完整正投影",null); continue; }
                // 保存前、完整自检和仅核对必标清单均从同一组当前投影核实圆角数量。
                ReviewFilletQuantity(shapes.ToArray(),findings);
                var axes=new List<RangeProof>();
                var rotation=solids?.Separate==true?null:shapes.Select(g=>FindMainCircle(g) is Anchor rim && CircleFillsBody(g,rim) &&
                    ExteriorCylinderRim(rim)?rim.Axis:null).FirstOrDefault(x=>x!=null);
                if(rotation!=null)
                    ranges.RemoveAll(r=>Math.Abs(Enumerable.Range(0,3).Sum(i=>r.Direction[i]*rotation[i+3]))<1e-6);

                foreach(var r in ranges)
                {
                    var same=ranges.Where(r.Parallel).ToArray();
                    bool? overall=same.Any(a=>a.Found)?true:evidence.Overall(r.G,r.H,r.Low,r.High);
                    if(overall==false && same.Any(a=>a.Pending)) overall=null;
                    if(overall==false && bodies.Length!=1 && (solids==null || solids.Unknown || solids.Hidden.Length!=0)) overall=null;
                    if(!axes.Any(r.Parallel))
                    {
                        axes.Add(r);
                        var axis=rotation!=null?"轴向总长":axes.Count==1?"横向总宽":axes.Count==2?"纵向总高":"厚度";
                        report.Set(label+"DC02 "+axis+" "+Millimetres((r.High-r.Low)/r.G.Scale),overall);
                        if(overall==true && audit.Pages.Length>1 &&
                            same.Any(s=>audit.PageNumbers.TryGetValue(s.G.View,out var number) && number==1) &&
                            !same.Any(s=>s.Found && audit.PageNumbers.TryGetValue(s.G.View,out var n) && n==1))
                            findings.Add(label+"PG04 "+axis+"仅在续页核实，请优先集中在首页。");
                    }
                    var g=r.G;
                    if(RoundLink(g,r.H) is not LinkEnds link) continue;
                    var id=label+"DC04 "+g.View.GetName2()+" · ";
                    var pitchOk=byView[g.View].Any(s=>PairedSpan(g,s,r.H,link.A,link.B));
                    var distance=(Coordinate(link.B,r.H)-Coordinate(link.A,r.H))/g.Scale;
                    report.Set(id+"双孔中心距 "+Millimetres(distance),pitchOk?true:evidence.Span(g,r.H,Coordinate(link.A,r.H),Coordinate(link.B,r.H),link.A.Entity,link.B.Entity));
                    report.Set(id+"两端外弧极点总宽",overall);
                    var cross=ranges.FirstOrDefault(a=>a.G==g && a.H!=r.H);
                    var center=Coordinate(link.A,!r.H);
                    bool symmetric=cross!=null && Math.Abs(center-(cross.Low+cross.High)/2)<=Rules.StationTolerance*g.Scale;
                    report.Set(id+"对称定位",symmetric && byView[g.View].Any(s=>s.Horizontal!=r.H &&
                        (Math.Abs(s.Start-center)<=Rules.StationTolerance*g.Scale || Math.Abs(s.End-center)<=Rules.StationTolerance*g.Scale) &&
                        (HasHoleReference(s.Dimension,link.A,g) || HasHoleReference(s.Dimension,link.B,g)))?true:null);
                }
                if(axes.Count<(rotation==null?3:1)) report.Set(label+"DC02 未显示的外形方向",null);
                if(evidence.StationCount>0)
                    report.Set(label+"DC08 已核实坐标站 "+evidence.StationCount+" 个",true);
                var pin=PinPlan?.PinProfile==true && DrawingEngine.SamePath(model.GetPathName(),PinPlan.SourcePath) &&
                    cfg==PinPlan.Configuration;
                PreferWallThickness(shapes.ToArray(),findings,inspect:true);
                StructuralCoverage(model,cfg,group.ToArray(),shapes,main,all,onFace,findings,label);
                InspectFaces(label,bodies,onFace,all,pin,findings,group.ToArray(),diameterSources);
                ReviewChamferLegs(shapes.ToArray(),findings);
                foreach(var g in shapes) ReviewNotches(g,findings,byView[g.View],evidence);
                ReviewPockets(shapes.ToArray(),findings,group.ToArray());
                ReviewFacetedProfiles(shapes.ToArray(),findings);
                ReviewComplexProfiles(shapes.Concat(group.Where(v=>Auxiliary(v) && layoutGeometry.ContainsKey(v))
                    .Select(v=>layoutGeometry[v])),findings);
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            report.Set("DC01 部分模型或尺寸关联读取不完整",null);
            PluginDiagnosticLog.Record("工程图必标清单",ex.ToString());
        }
        finally
        {
            PluginDiagnosticLog.Record("工程图必标清单耗时",views.Length+" 个视图 · "+elapsed.ElapsedMilliseconds+" 毫秒");
        }
    }

    // 核对当前图档中的实体及其绘图对应对象。端面直径与纵向直径按各自的读回方式证明。
    private bool CylinderDiameterEvidence(IFace2 wall,double[] axis,double diameter,
        (IEdge Edge,double[] Circle)[] rims,Dictionary<IView,List<IDisplayDimension>> candidates,
        Dictionary<IFace2,List<IDisplayDimension>> onFace,Func<IDisplayDimension,bool> nominal)
    {
        foreach(var entry in candidates)
        {
            var view=entry.Key;
            if(view.IsBroken() || view.IsCropped()) continue;
            var possible=entry.Value.Where(nominal).ToArray();
            if(possible.Length==0 || Frame(view).Matrix is not double[] matrix || matrix.Length<13) continue;
            var scale=audit.Scale(view);
            var end=Rules.TrueShape(matrix[2]*axis[3]+matrix[5]*axis[4]+matrix[8]*axis[5]);
            var along=AxialProjection(view,axis,out var horizontal,out var center);
            if(!(scale>0) || !end && !along) continue;
            var refs=new HashSet<object>(rims.Select(r=>(object)r.Edge)){wall};
            if(view.GetCorrespondingEntity(wall) is IFace2 projected)
            {
                if(onFace.TryGetValue(projected,out var attached) &&
                    possible.Any(d=>attached.Contains(d) && (end || Across(d)))) return true;
                refs.Add(projected);
            }
            foreach(var rim in rims)
                if(view.GetCorrespondingEntity(rim.Edge) is IEdge edge) refs.Add(edge);
            foreach(var d in possible)
            {
                if(!end && !Across(d)) continue;
                var attached=audit.Attached(audit.Annotation(d));
                if(attached.Any(refs.Contains) ||
                    attached.OfType<ISilhouetteEdge>().Any(e=>refs.Contains(e.GetFace())) ||
                    attached.OfType<IEdge>().Any(e=>AdjacentFaces(e).Any(refs.Contains))) return true;
            }
            bool Across(IDisplayDimension d)
            {
                if(audit.Callout(d) || !EquivalentValue(audit.ProjectionSpan(d),diameter) ||
                    !audit.ArrowPairs.TryGetValue(d,out var arrows)) return false;
                var i=horizontal?1:0;
                var w=diameter*scale/2;
                return Rules.SameLinearExtent(center-w,center+w,arrows.First[i],arrows.Last[i],Rules.ContactTolerance);
            }
        }
        return false;
    }

    private void InspectFaces(string label,object[] bodies,Dictionary<IFace2,List<IDisplayDimension>> onFace,
        List<IDisplayDimension> all,bool pin,List<string> findings,IView[] partViews,
        Dictionary<IView,List<IDisplayDimension>> diameterSources)
    {
        var report=audit.Coverage;
        // 合注只能使同一加工特征的其他孔待核实。异孔同径或其他螺纹文字不能放宽整图。
        var reference=partViews[0].ReferencedDocument as IModelDoc2;
        var config=partViews[0].ReferencedConfiguration;
        var referencePath=reference?.GetPathName();
        var rimChamfers=new HashSet<IFace2>(partViews.SelectMany(v=>AttachedChamferLeaders(v,audit)).SelectMany(g=>g.Faces));
        var groupOwners=new HashSet<(IBody2 Body,IFeature Feature)>();
        var machining=new HashSet<IDisplayDimension>(all.Where(d=>audit.Callout(d) ||
            System.Text.RegularExpressions.Regex.IsMatch(CheckedText(d)??string.Empty,@"(?i)(?<![A-Z])M\s*\d")));
        foreach(var pair in onFace)
            if(pair.Value.Any(machining.Contains) && pair.Key.GetFeature() is IFeature source &&
                !Rules.ImportedFaceSource(source.GetTypeName2()) &&
                pair.Key.GetBody() is IBody2 ownerBody) groupOwners.Add((ownerBody,source));
        // PF10～11 必须是同一配置且有本面实体引用的加工视图。其他孔的剖视不作证明。
        HashSet<IDisplayDimension> sectionDims=null;
        var bodyIndex=0;
        foreach(var body in bodies.OfType<IBody2>())
        {
            var id=label+"实体 "+(++bodyIndex)+" · ";
            if(body.GetFaces() is not object[] faces || faces.Length>EntityLimit)
            { report.Set(id+"DC01 加工面需逐项复核",null); continue; }
            var index=0;
            HashSet<IEdge> checkedImportEdges=null;
            bool boreNotice=false;
            foreach(var f in faces.OfType<IFace2>())
            {
                stop.ThrowIfCancellationRequested();
                ++index;
                if(f.GetSurface() is not ISurface surface)
                { report.Set(id+"面 "+index+" 未识别曲面",null); continue; }
                var owner=f.GetFeature() as IFeature;
                var type=owner?.GetTypeName2();
                var name=id+owner?.Name+" 面 "+index+" · ";
                var imported=Rules.ImportedFaceSource(type);
                if(imported) InspectImportedFace(f,surface,name,checkedImportEdges??=new HashSet<IEdge>(),findings);
                var dims=onFace.TryGetValue(f,out var attached)?attached.Distinct().ToArray():Array.Empty<IDisplayDimension>();
                bool Has(swDimensionType_e k)=>dims.Any(d=>audit.Kind(d)==k);
                if(pin && !f.FaceInSurfaceSense() && surface.IsSphere() &&
                    surface.SphereParams is double[] sphere && sphere.Length>=4 && sphere[3]>0)
                {
                    // X29 几何值与单独的 R 字样均不能证明已表达球面，禁止自行拼接 SR 或 SØ。
                    bool Spherical(IDisplayDimension d)
                    {
                        var kind=audit.Kind(d);
                        if(kind!=swDimensionType_e.swRadialDimension && kind!=swDimensionType_e.swDiameterDimension)
                            return false;
                        var text=((audit.Prefix(d)??"")+" "+CheckedText(d)).Replace(" ","").ToUpperInvariant();
                        bool radial=kind==swDimensionType_e.swRadialDimension;
                        return (radial ? text.Contains("SR") || text.Contains("<MOD-SRAD>") :
                            text.Contains("SØ") || text.Contains("S⌀") || text.Contains("S<MOD-DIAM>") || text.Contains("<MOD-SDIAM>")) &&
                            EquivalentValue(audit.Value(d),sphere[3]*(radial?1:2));
                    }
                    var radius=dims.Any(Spherical);
                    var position=dims.Any(d=>audit.Kind(d) is swDimensionType_e.swLinearDimension or
                        swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension);
                    report.Set(name+"X29 球面半径或球径",radius?true:null);
                    report.Set(name+"X29 球头位置",position?true:null);
                    if(!radius || !position) findings.Add(name+"X29 请核对球头的原生球面标注、实体关联及轴向位置。");
                }
                else if(type=="Chamfer")
                {
                    var chamfer=rimChamfers.Contains(f) || dims.Any(d=>audit.Kind(d)==swDimensionType_e.swChamferDimension &&
                        ReadChamfer(d,out var size,out var angle,audit) && size>0 &&
                        (!Is45Degrees(angle) || !NeedsChamferStyle(d)));
                    report.Set(name+"DC06 倒角规格",chamfer?true:null);
                }
                else if(type is "Fillet" or "Round fillet corner" || surface.IsTorus())
                    report.Set(name+"DC06 圆角半径",Has(swDimensionType_e.swRadialDimension) ||
                        groupedFilletWalls.TryGetValue(f,out var keeper) && all.Contains(keeper)?true:null);
                else if(surface.IsCylinder() && surface.CylinderParams is double[] axis && axis.Length>=7)
                {
                    var size=axis[6]*2;
                    var rims=CircleEdges(f).ToArray();
                    if(rims.Length==0)
                    {
                        report.Set(name+"DC06 局部圆弧或槽端",verifiedBendWalls.Contains(f) || Has(swDimensionType_e.swRadialDimension)?true:null);
                        continue;
                    }
                    var hole=f.FaceInSurfaceSense();
                    var uncertainWall=imported && hole && !SimpleImportedWall(f);
                    if(uncertainWall)
                    {
                        var uncertain=name+"IG06 孔壁分段、相交或终止面待核实";
                        report.Set(uncertain,null);
                        findings.Add(uncertain+"，请核对实际开口与有效孔底。");
                    }
                    if(imported && hole && !boreNotice)
                    {
                        boreNotice=true;
                        var question=id+"IG08/14 导入孔壁只能证明几何尺寸，请核对原设计的螺纹、配合和公差要求";
                        report.Set(question,null);
                        findings.Add(question+"。");
                    }
                    if(pin && !hole && PinAxis(axis) && EquivalentValue(size,PinPlan.WorkingDiameter) &&
                        f.GetBox() is double[] range && range.Length>=6 &&
                        range[PinPlan.Shaft+2]-range[PinPlan.Shaft-1]>=PinPlan.AxialLength*Rules.MinimumPinLandFraction)
                    {
                        // 仅匹配该工作面的有效直径标注。其他等径轴段的公差不能代替本段。
                        var tolerance=dims.Any(d=>audit.Kind(d)==swDimensionType_e.swDiameterDimension &&
                            !audit.Callout(d) && (Rules.ToleranceInk(CheckedText(d)) ||
                            !string.IsNullOrEmpty(ToleranceCode(d,false,audit.Parameter(d)))));
                        report.Set(name+"X39 定位配合公差",tolerance?true:null);
                        if(!tolerance) findings.Add(name+"X39 工作直径未核实单项公差，请确认定位配合要求。未自动指定等级。");
                    }
                    var boreId=(reference,config,f);
                    var checkedBore=hole && audit.VerifiedBores.Contains(boreId);
                    bool HasDiameter(IDisplayDimension d)=> (audit.Kind(d)==swDimensionType_e.swDiameterDimension ||
                        Rules.DiameterPrefix(audit.Prefix(d)) || hole && audit.Callout(d)) &&
                        (Rules.MentionsDiameter(CheckedText(d),size) || !audit.Callout(d) &&
                            EquivalentValue(audit.Value(d),size));
                    var diameter=checkedBore || dims.Any(d=>HasDiameter(d) &&
                        (hole || !IsThreadOrPitch(d)));
                    if(!diameter)
                        diameter=CylinderDiameterEvidence(f,axis,size,rims,diameterSources,onFace,
                            d=>HasDiameter(d) && (hole || !audit.Callout(d) && !IsThreadOrPitch(d)));
                    // 内螺纹底孔、同组阶梯孔可由上级孔注覆盖，不能把底孔直径另列为漏标。
                    var staged=hole && audit.SectionBoreWalls.Any(w=>w.Config==config &&
                        (Equals(w.Mouth,f) || Equals(w.Pilot,f)) && DrawingEngine.SamePath(w.Model,referencePath));
                    var alternative=dims.Any(d=>audit.Kind(d)==swDimensionType_e.swDiameterDimension ||
                        Rules.DiameterPrefix(audit.Prefix(d))) || hole && (owner!=null && groupOwners.Contains((body,owner)) ||
                        audit.PossibleBores.Contains(boreId) || dims.Any(d=>audit.Callout(d)) || staged);
                    if(imported && hole)
                    {
                        report.Set(name+"IG05～07 实体孔口、直径与有效终止",checkedBore?true:null);
                        if(!checkedBore && !staged && !alternative && !diameter)
                            findings.Add(name+"IG05～08 未取得本孔的原生规格，请核对实际入口、孔底、分级台肩和设计螺纹。");
                        // 导入多级孔需先核实完整加工范围，不能依据缺少历史推断底孔必须另标。
                        if(!checkedBore && uncertainWall) alternative=true;
                    }
                    if(hole && !diameter && audit.HoleOwner(f) is IFeature wizard &&
                        HoleDefinitions.Get(wizard) is IWizardHoleFeatureData2 definition &&
                        ((swWzdHoleTypes_e)definition.Type).ToString().StartsWith("swTap",StringComparison.Ordinal))
                    {
                        // 螺纹规格和有效深度由孔组规则负责。只有独立底孔要求才单列直径。
                        if(!Rules.IndependentHoleRequirement(wizard.Name)) continue;
                    }
                    report.Set(name+(hole?"DC03 孔壁规格 ":"DC02 外圆柱段直径 ")+Millimetres(size),
                        diameter?true:alternative?null:false);
                }
                else if(surface.IsCone())
                {
                    // C41 只取同一外锥面的两条完整实圆边。钻尖、内沉头和局部截断不能按外锥计算。
                    var rings=f.FaceInSurfaceSense()?Array.Empty<(IEdge Edge,double[] Circle)>():CircleEdges(f).ToArray();
                    var angle=Has(swDimensionType_e.swAngularDimension);
                    report.Set(name+"DC06 锥面角度",angle?true:null);
                    if(rings.Length==2 && SameAxis(rings[0].Circle,rings[1].Circle))
                    {
                        var length=AxisDistance(rings[0].Circle,rings[1].Circle);
                        var rise=Math.Abs(rings[0].Circle[6]-rings[1].Circle[6]);
                        if(length>Rules.StationTolerance && rise>Rules.StationTolerance)
                        {
                            bool Height(IDisplayDimension d)=>LinearOrOrdinate(d) &&
                                EquivalentValue(Math.Abs(audit.Value(d)),length) &&
                                rings.All(r=>audit.Attached(audit.Annotation(d)).Contains(r.Edge));
                            var paired=partViews.Any(v=>AxialProjection(v,rings[0].Circle,out _,out _) &&
                                audit.Dimensions(v).Any(d=>dims.Contains(d) && Height(d)) &&
                                audit.Dimensions(v).Any(d=>dims.Contains(d) && audit.Kind(d)==swDimensionType_e.swAngularDimension));
                            var combined=dims.Any(d=>audit.Kind(d)==swDimensionType_e.swChamferDimension &&
                                ReadChamfer(d,out var leg,out var a,audit) && leg>0 && a>0);
                            bool? status=combined || dims.Any(Height)?true:
                                !dims.Any(LinearOrOrdinate) && !all.Any(LinearOrOrdinate)?false:null;
                            report.Set(name+"C41 锥面轴向高度 "+Millimetres(length),status);
                            if(!paired && !combined) findings.Add(name+"C41 请核对同一真形视图的角度和轴向高度 "+Millimetres(length)+"，保留独立控制尺寸。");
                        }
                    }
                }
                else if(!surface.IsPlane() && !surface.IsSphere() && surface.IsParametric())
                {
                    sectionDims??=new HashSet<IDisplayDimension>(partViews.Where(v=>!v.IsCropped() && !v.IsBroken() &&
                        (Auxiliary(v) || v.GetSection()!=null || v.GetBreakOutSectionCount()>0))
                        .SelectMany(v=>audit.Dimensions(v)));
                    var linked=dims.Any(sectionDims.Contains);
                    report.Set(name+"PF10 关联辅助视图或剖面尺寸",linked?true:null);
                    var cuts=partViews.Where(v=>v.GetSection() is IDrSection &&
                        !v.IsCropped() && !v.IsBroken() && !audit.UnverifiedDerived.Contains(v)).ToArray();
                    var required=System.Text.RegularExpressions.Regex.Matches(owner?.Name??"",
                        @"(?:截面|剖面|剖视)\s*([A-Za-z])(?:[-－]\1)?").Cast<System.Text.RegularExpressions.Match>()
                        .Select(m=>m.Groups[1].Value.ToUpperInvariant()).Distinct().ToArray();
                    foreach(var idSection in required.DefaultIfEmpty(""))
                    {
                        var sections=cuts.Where(v=>v.GetSection() is IDrSection s && s.GetView() is IView parent &&
                            DrawingDerivedViews.SameSource(v,parent) && s.GetLineInfo() is double[] raw && raw.Length>=4 &&
                            (idSection.Length==0 || string.Equals(s.GetLabel(),idSection,StringComparison.OrdinalIgnoreCase)) &&
                            v.ModelToViewTransform?.ArrayData is double[] axis && axis.Length>=13 &&
                            audit.Dimensions(v).Any(d=>dims.Contains(d) && Qualified(v,d) && !double.IsNaN(audit.Value(d)))).ToArray();
                        var key=name+"PF11/14 "+(idSection.Length==0?"形状变化截面和极值":idSection+" 截面方向与实体控制尺寸");
                        var ok=sections.Length==1 && idSection.Length>0;
                        report.Set(key,ok?true:null);
                        if(!ok) findings.Add(key+" 未能核实指定剖切位置、方向及全部控制点，请对照设计截面。");
                    }
                }
                else if(type is ("Cut" or "CutExtrude" or "CutSweep" or "CutRevolve") && surface.IsPlane())
                    report.Set(name+"DC05 切除面实体引用",dims.Length>0?true:null);
                else if(!surface.IsPlane()) report.Set(name+"DC01 曲面轮廓",null);
            }
        }
    }
}
