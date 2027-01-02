using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 每个投影有自己的原生零点。复开只用模型、配置、方向和模型坐标重新查证，不复用旧实体。
    private sealed class FaceTable
    {
        internal string Name,Model,Configuration,AppendixView;
        internal int AppendixDimensions,CoveredCount;
        internal bool Whole,Created;
        internal IHoleTable Native;
        internal readonly List<(IAnnotation Annotation,object[] Rims,int OriginalVisibility)> HiddenCopies=new();
        internal double[] Matrix;
        internal (double X,double Y)[] Points;
        internal double[][] Rims;
        internal HashSet<object> Edges;
    }

    private readonly Dictionary<IView,FaceTable> faceTables=new();
    private FaceTable[] savedTablePlans;
    private IEnumerable<FaceTable> TablePlans => (IEnumerable<FaceTable>)savedTablePlans ?? faceTables.Values;
    private readonly HashSet<IView> faceAttempts=new();
    // 整面表失败时只暂缓这些真实孔口的普通定位。它们仍须标规格、保留原标并逐孔自检。
    private readonly Dictionary<IView,HashSet<object>> manualTableLocations=new();
    internal bool HasFaceTables => savedTablePlans?.Length>0 || faceTables.Count!=0;

    private void FinishHoleTablePlacement()
    {
        savedTablePlans=faceTables.Values.ToArray();
        foreach(var plan in savedTablePlans)
        {
            plan.Edges=null;
            plan.Native=null;
            plan.HiddenCopies.Clear();
        }
        faceTables.Clear();
        faceAttempts.Clear();
        manualTableLocations.Clear();
        homeIndex=null;
        NativeHoleTableStarted=null;
        requireActiveDraft=null;
    }

    private bool FaceTableCovers(ViewGeometry view,Anchor hole) =>
        hole.Entity!=null && faceTables.TryGetValue(view.View,out var plan) && plan.Edges.Contains(hole.Entity);

    private bool TableContains(ViewGeometry g,Anchor hole) =>
        audit==null ? FaceTableCovers(g,hole) : g.InCheckedTable(hole);

    private bool SkipAutomaticHoleLocation(ViewGeometry g,Anchor hole) =>
        TableContains(g,hole) || audit==null && hole.Entity!=null &&
        manualTableLocations.TryGetValue(g.View,out var rims) && rims.Contains(hole.Entity);

    // InteriorCircles 已按孔心去重，沉孔选中的是底孔。计数与选面必须回到实际入口，不能按底孔肩面分组。
    private static Counterbore? EntryRecess(Counterbore[] cuts,Anchor rim)
    {
        foreach(var cut in cuts)
            if(Equals(cut.Bore.Entity,rim.Entity) || Equals(cut.Mouth.Entity,rim.Entity)) return cut;
        return null;
    }

    private static IFace2 EntryFace(ViewGeometry g,Anchor rim,Counterbore? cut,double[] matrix)
    {
        var entry=cut?.Mouth??rim;
        var (face,wall)=g.OpeningFor(entry);
        return entry.Entity is IEdge && wall!=null && face?.Normal is double[] normal &&
            Rules.FacesOpening(normal,matrix) ? face : null;
    }

    private (double X,double Y) TableZero(ViewGeometry g)
    {
        var b=g.SolidBounds.Valid?g.SolidBounds:g.Bounds.Inset(g.Border);
        var declared=DesignOrigin(g);
        if(declared is not Anchor origin) return (b.Left,b.Bottom);
        return origin.Entity is IVertex ? (origin.X,origin.Y) : (double.NaN,double.NaN);
    }

    private int[] FaceCandidates(ViewGeometry g,Anchor[] holes,double[] matrix,out Counterbore?[] recesses)
    {
        var cuts=VerifiedCounterbores(g);
        var entries=holes.Select(h=>EntryRecess(cuts,h)).ToArray();
        recesses=entries;
        var faces=holes.Select((h,i)=>EntryFace(g,h,entries[i],matrix)).ToArray();
        return Rules.WholeFaceRows(faces,HoleAnnotationMode,members=>
        {
            var peak=MaximumHoleRail(g,members.Select(i=>holes[i]).ToArray());
            TraceTable($"{g.View.GetName2()} · 同面 {members.Length} 个孔位，单侧最多 {peak} 个孔位尺寸。");
            return peak;
        });
    }

    private void AuditFaceTable(ViewGeometry g,Anchor[] holes,string label,List<string> findings)
    {
        if(!CanPlanFaceTable(holes.Length) || holes.All(g.InCheckedTable) ||
            g.View.ModelToViewTransform?.ArrayData is not double[] matrix) return;
        var rows=FaceCandidates(g,holes,matrix,out var cuts);
        var probes=new Dictionary<IFace2,WallProbe>();
        var pending=rows.Count(i=>!g.InCheckedTable(holes[i]) && !PinCenterHole(g,holes[i]) &&
            TableSpec(g,holes[i],cuts[i],null,probes));
        if(pending>0)
        {
            TraceTable(label+" · D130 有 "+pending+" 孔尚未取得逐孔覆盖证据，核对孔号、坐标、规格与实体。");
            findings.Add(label+" · D130 有 "+pending+" 个孔位的表内定位或规格尚未核实，请按孔号逐项核对。");
        }
    }

    private static bool TableSpec(ViewGeometry g,Anchor rim,Counterbore? recess,string text,
        Dictionary<IFace2,WallProbe> probes) => TableSpec(g,rim,recess,text,probes,out _);

    private static bool TableSpec(ViewGeometry g,Anchor rim,Counterbore? recess,string text,
        Dictionary<IFace2,WallProbe> probes,out string expected)
    {
        expected=null;
        if(text!=null && Rules.ZeroDepth(text)) return false;
        if(recess is Counterbore cut)
        {
            expected=$"⌀{Millimetres(cut.Bore.Diameter)} {cut.PilotEnd}\n⌴ ⌀{Millimetres(cut.Mouth.Diameter)} 深 {Millimetres(cut.Depth)}";
            return Rules.Positive(cut.Depth) && !cut.SteppedBlind && cut.Deeper.Length==0 && SharedPilotWall(cut)==null &&
                !string.IsNullOrWhiteSpace(cut.PilotEnd) && (text==null ||
                new Rules.NativeHole(1,cut.Bore.Diameter,cut.PilotEnd,mouth:cut.Mouth.Diameter,
                    recessDepth:cut.Depth).Conflict(text).Length==0);
        }
        var owner=g.Owner(g.OpeningFor(rim).Wall);
        var kind=g.WizardKind(owner);
        if(kind!=null && IsThreadOrCountersink(kind))
        {
            if(HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 w ||
                (swWzdHoleTypes_e)w.Type is not (swWzdHoleTypes_e.swTapBlindCosmeticThread or
                    swWzdHoleTypes_e.swTapThruThreadThru or swWzdHoleTypes_e.swTapThruCosmeticThread) ||
                string.IsNullOrWhiteSpace(w.FastenerSize)) return false;
            var end=TapWall(g,rim,w);
            var terminal=end==Rules.TapExtent.Through?"通孔":"深 "+Millimetres(w.ThreadDepth);
            expected=string.Join(" ",new[]{w.FastenerSize,w.ThreadClass,terminal}.Where(s=>!string.IsNullOrWhiteSpace(s)));
            return end is Rules.TapExtent.Depth or Rules.TapExtent.Through &&
                (text==null || Rules.VerifiedThreadLabel(text,w.FastenerSize,w.ThreadDepth,end,w.ThreadClass));
        }
        var p=Profile(g,rim);
        if(p==null || p.Reverse.HasValue) return false;
        if(p.Extent==Rules.WallExtent.Unverified) InspectWall(g,p,probes);
        expected=$"⌀{Millimetres(rim.Diameter)} {p.Termination} {p.Scope}".TrimEnd();
        return p.Termination.Length!=0 && (text==null ||
            Rules.PlainHoleEvidence(text,1,rim.Diameter,p.End,p.Depth,p.Extent) &&
            (!Rules.FitRequired(p.Scope) || Rules.FitEvidence(text) && Rules.PreservesFit(p.Scope,text)));
    }

    // 整面和局部逐加工面统一规划，一处近邻孔不能单独触发建表。
    private (int[] Rows,bool Whole,Counterbore?[] Entries) TableSelection(ViewGeometry g,Anchor[] holes,double[] matrix)
    {
        if(!CanPlanFaceTable(holes.Length)) return (Array.Empty<int>(),false,Array.Empty<Counterbore?>());
        var rows=FaceCandidates(g,holes,matrix,out var entries);
        return (rows,rows.Length>0,entries);
    }

    private bool CanPlanFaceTable(int holes) => Rules.FaceTableCandidate(HoleAnnotationMode,holes);

    private int MaximumHoleRail(ViewGeometry g,Anchor[] holes,Anchor? fallback=null,bool linear=false)
    {
        var peak=0;
        fallback??=FindMainCircle(g)??CornerDatum(g);
        DrawingDimensionLabel[] obstacles=null;
        foreach(var h in new[]{true,false})
        {
            var basis=LocationOrigin(g,h,fallback,ordinary:true);
            if(!basis.HasValue) continue;
            var origin=Coordinate(basis.Value,h);
            var pending=holes.Where(p=>!g.Indexed.Any(i=>SameCenter(p,i)) && !PinCenterHole(g,p) &&
                !Rules.DatumStation(Coordinate(p,h),origin,g.Scale)).ToArray();
            if(g.OriginalDimensions.Length!=0)
            {
                var spans=g.OriginalLocationSpans??=ReadLinearSpans(g.View,g.OriginalDimensions);
                var fixedStations=new HashSet<(object Face,long At)>();
                ConfirmedStations(g,pending,h,origin,Array.Empty<IDisplayDimension>(),
                    spans.Where(s=>s.Horizontal==h && !PlainLinearCandidate(s.Dimension)).ToArray(),
                    p=>fixedStations.Add(StationKey(g,p,h)));
                pending=pending.Where(p=>!fixedStations.Contains(StationKey(g,p,h))).ToArray();
            }
            // 在核实整排实体与等距关系后才折算节距。表外、通盲混排、独立控制等不得由数量推断。
            if(linear && HoleAnnotationMode=="自动" && Rules.PreferChain(pending.Length))
                pending=EffectiveArrayStations(g,holes,pending,h,basis.Value);
            var stations=Rules.StationRuns(pending.Select(p=>Coordinate(p,h)).ToArray(),g.Scale)
                .SelectMany(run=>run.GroupBy(i=>linear?StationOwner(g,pending[i]):null))
                .Select(run=>pending[run.First()]).OrderBy(p=>Math.Abs(Coordinate(p,h)-origin)).ToArray();
            if(stations.Length==0) continue;
            var from=Math.Min(origin,stations.Min(p=>Coordinate(p,h)));
            var to=Math.Max(origin,stations.Max(p=>Coordinate(p,h)));
            var low=AvailableRails(g,h,from,to,-1).Length>0;
            var high=AvailableRails(g,h,from,to,1).Length>0;
            var count=stations.Length;
            if(low==high && stations.Length>=2*Rules.ChainPair)
            {
                obstacles??=LocationObstacles(g);
                var sides=PlanStationSides(g,pending,stations,h,obstacles);
                count=sides.GroupBy(side=>side).Max(group=>group.Count());
            }
            peak=Math.Max(peak,count);
        }
        return peak;
    }

    private void TryFaceTable(ViewGeometry g,Anchor[] holes,Anchor? axis,List<string> findings,
        (int[] Rows,bool Whole,Counterbore?[] Entries)? prepared=null)
    {
        var view=g.View;
        if(plannedSource==view)
        {
            try { ReconcilePlannedTable(g,holes); }
            catch(Exception ex) when(ex is DrawingToolException ||
                ex is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode))
            {
                TraceTable("D130e 原生导入后未能完全核对同一孔位的重复标注。"+ex.Message);
                findings.Add("D130e 请核对孔表与导入尺寸的关联及重复项。");
            }
            return;
        }
        if(!CanPlanFaceTable(holes.Length) || faceAttempts.Contains(view) ||
            view.ModelToViewTransform?.ArrayData is not double[] matrix || !(g.Scale>0)) return;
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var selectionStarted=false;
        var manualCount=0;
        string name=null;
        try
        {
            var (all,whole,entries)=prepared??TableSelection(g,holes,matrix);
            if(all.Length==0) return;
            faceAttempts.Add(view);
            var probes=new Dictionary<IFace2,WallProbe>();
            var modelText=new Dictionary<int,string>();
            var indices=all.Where(i=>
            {
                if(PinCenterHole(g,holes[i]) || !TableSpec(g,holes[i],entries[i],null,probes,out var spec)) return false;
                modelText.Add(i,spec);
                return true;
            }).ToArray();
            var chosen=indices.Select(i=>holes[i]).ToArray();
            name=view.GetName2();
            var label=whole?"D130 整面":"D129 局部";
            if(chosen.Length==0 || !whole && chosen.Length<3)
            {
                findings.Add(name+" · "+label+"孔表可核实的加工规格不足，保留表外孔原定位。");
                return;
            }
            var rims=indices.SelectMany(i=>entries[i] is Counterbore cut
                ? new[]{cut.Mouth,cut.Bore} : new[]{holes[i]}).ToArray();
            var edges=new HashSet<object>(rims.Select(r=>r.Entity).Where(e=>e!=null));
            // 即便 PG09 重做稿已禁用建表，也须按当前图档实体重新识别整面表范围，不能复用上一稿的 COM 引用。
            if(whole)
            {
                manualCount=chosen.Length;
                manualTableLocations[view]=edges;
                if(holeTemplate==null) return;
                if(!sheetTableFrame.Valid || view.GetDatumOriginCount()!=0)
                {
                    findings.Add(name+" · D130 图框范围不可核实或已有孔表原点，保留已有标注。");
                    return;
                }
            }
            var zero=TableZero(g);
            var datum=axis??CornerDatum(g);
            if(!File.Exists(holeTemplate.Value) ||
                LocationOrigin(g,true,datum) is not Anchor x || LocationOrigin(g,false,datum) is not Anchor y ||
                !Rules.DatumStation(x.X,zero.X,g.Scale) || !Rules.DatumStation(y.Y,zero.Y,g.Scale))
            {
                findings.Add(name+" · "+label+"孔表模板或实体零点未核实。");
                return;
            }
            var views=SheetModelViews((IDrawingDoc)document).ToArray();
            if(!views.Contains(view)) return;
            var existing=placedColumns.ToArray();
            SetTableSpace(views,sheetTableFrame,sheetTableReserved,Array.Empty<DrawingDimensionLabel>(),view);
            placedColumns.AddRange(existing);
            var points=chosen.Select(h=>((h.X-x.X)/g.Scale,(h.Y-y.Y)/g.Scale)).ToArray();
            TraceTable($"{label} {name} 候选 {all.Length} · 原生选孔 {indices.Length} · 表外 {holes.Length-indices.Length}");
            var plan=new FaceTable{Name=name,Model=view.GetReferencedModelName(),
                Configuration=view.ReferencedConfiguration,Matrix=matrix,Points=points,
                Rims=rims.Select(r=>r.Axis).ToArray(),Whole=whole};
            stop.ThrowIfCancellationRequested();
            var (sameSheet,space)=PlanHoleTablePage(points,indices.Select(i=>modelText[i]).ToArray());
            bool accepted;
            if(sameSheet)
            {
                selectionStarted=true;
                accepted=InsertVerifiedTable(g,chosen,points,space,holeTemplate.Value,findings,plan);
            }
            else
            {
                TraceTable($"D130f {name} 首页无可用孔表净空，直接规划附页 · 数据 {points.Length} 行");
                accepted=CanUseHoleSheet(true) && CreateHoleSheet(g,plan,chosen,findings);
            }
            if(!accepted)
            {
                if(!whole) findings.Add(name+" · D129 局部孔表未通过核实，按原基准定位。");
                TraceTable($"PG09 {name} {label}孔表未通过 · 建表核实及清理 {timer.ElapsedMilliseconds} 毫秒");
                return;
            }
            var verified=chosen.Where(h=>h.Entity!=null && g.TableSpecs.ContainsKey(h.Entity)).ToArray();
            var verifiedEntities=new HashSet<object>(verified.Select(h=>h.Entity));
            plan.CoveredCount=verified.Length;
            plan.Edges=new HashSet<object>(indices.Where(i=>verifiedEntities.Contains(holes[i].Entity))
                .SelectMany(i=>entries[i] is Counterbore cut
                    ?new[]{cut.Mouth.Entity,cut.Bore.Entity}:new[]{holes[i].Entity}).Where(e=>e!=null));
            faceTables.Add(view,plan);
            if(whole)
            {
                var deferred=manualTableLocations[view];
                deferred.ExceptWith(plan.Edges);
                if(deferred.Count==0) manualTableLocations.Remove(view);
            }
            manualCount=0;
            if(verified.Length<points.Length)
                RecordTableReview(plan,findings,$"本次拟入表 {points.Length} 孔中有 {points.Length-verified.Length} 孔待核实");
            if(verified.Length!=0) RemoveTableCopies(g,verified,holes,x.X,y.Y);
            RememberStation(view,true,x.X);
            RememberStation(view,false,y.Y);
            TraceTable($"{label} {name} 保留原生孔表 · 已核实 {verified.Length}/{points.Length} 孔 · 建表与检查 {timer.ElapsedMilliseconds} 毫秒");
        }
        catch(Exception ex) when(ex is DrawingToolException ||
            ex is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode))
        {
            TraceTable("D130 孔表或重复项核对未完成，保留可核实定位。"+ex.Message);
            findings.Add(view.GetName2()+" · D130 未能完成关联孔表，请核对孔位与规格。");
        }
        finally
        {
            if(selectionStarted) document.ClearSelection2(true);
            if(manualCount!=0 && !stop.IsCancellationRequested)
            {
                var detail=$"{name} · D132 尚未建成原生孔表，{manualCount} 个拟入表孔不自动恢复孔位链，"+
                    $"表外 {holes.Length-manualCount} 孔独立处理。请按逐孔核对结果人工补齐缺项。";
                findings.Add(detail);
                TraceTable(detail);
            }
        }
    }

    // H72 以完整孔注或已核实的孔表成员为范围。几何证据和加工证据必须指向同一个孔口。
    private IEnumerable<(IAnnotation Annotation,object Rim)> BareThreadCopies(ViewGeometry g,Anchor[] openings,
        IDisplayDimension[] dimensions,IReadOnlyDictionary<object,string> specs,ISet<IAnnotation> keep,
        Dictionary<INote,object[]> notes)
    {
        if(!(g.Scale>0) || g.View.ReferencedDocument is not IPartDoc part) yield break;
        var view=g.View.GetName2();
        var rims=openings.Where(h=>h.Entity is IEdge && h.Axis is {Length:>=7} && h.Diameter>0)
            .GroupBy(h=>h.Entity).Select(x=>x.First()).Select(h=>(Hole:h,Opening:g.OpeningFor(h)))
            .Where(x=>x.Opening.Wall!=null && x.Opening.Face!=null).ToArray();
        var owners=new Dictionary<IFeature,IFeature[]>();
        IFeature[] Decorations(IFeature parent)
        {
            if(owners.TryGetValue(parent,out var children)) return children;
            var set=new HashSet<IFeature>();
            for(var child=parent.GetFirstSubFeature() as IFeature;child!=null && set.Add(child);
                child=child.GetNextSubFeature() as IFeature) { }
            return owners[parent]=set.Where(f=>f.GetTypeName2()=="CosmeticThread").ToArray();
        }
        var reasons=new Dictionary<string,List<string>>();
        void Report(string reason,string name)
        {
            if(!reasons.TryGetValue(reason,out var list)) reasons[reason]=list=new();
            list.Add(name);
        }

        object Check(IDisplayDimension dim,IAnnotation annotation,string text,string selection,string nominal,object[] parent=null)
        {
            object Reject(string why) { Report(why,text+" "+selection); return null; }
            if(dim!=null && (dim.ShowParenthesis || dim.IsLinked || (audit?.Overridden(dim)??dim.GetOverride()) ||
                (audit?.HasDisplayControl(dim)??DrawingInspection.Protected(dim)) ||
                Rules.PreserveChainControl(selection) || !dim.ShowDimensionValue && !dim.IsHoleCallout()))
                return Reject("受控或引用尺寸");
            var feature=dim==null?null:audit?.DisplayOwner(g.View,dim)??DisplayFeature(g.View,dim);
            var parameter=dim==null?null:audit==null?DimensionParameter(dim):audit.Parameter(dim);
            if(parameter==null && feature!=null && part is IModelDoc2 model)
                parameter=DrawingFeatureEvidence.Parameter(model,feature,dim);
            if(parameter?.IsDesignTableDimension()==true || Rules.PreserveChainControl(parameter?.Name) ||
                parameter?.Tolerance is IDimensionTolerance t && t.Type!=(int)swTolType_e.swTolNONE)
                return Reject("独立公差或参数控制");
            var designation=nominal??text;
            var diameter=Rules.BareThreadMajor(designation);
            if(!(diameter>0) || nominal!=null && dim?.IsHoleCallout()==true) return Reject("非单独螺纹简称");
            (double X,double Y,double Radius)? Arrow()
            {
                if(dim!=null) return DrawingDimensionLabel.ReadLeaderAnchor(dim);
                if(annotation.GetLeaderPointsAtIndex(0) is not double[] line || line.Length<6 || line.Length%3!=0 ||
                    annotation.GetPosition() is not double[] {Length:>=2} pos) return null;
                var end=line.Length-3;
                double Gap(int i)=>Math.Abs(line[i]-pos[0])+Math.Abs(line[i+1]-pos[1]);
                var i=Gap(0)>Gap(end)?0:end;
                return (line[i],line[i+1],0);
            }
            if(Arrow() is not { } arrow) return Reject("未读到独立箭尖");
            // 两箭尖要求中心与跨距同时吻合；单箭尖必须在本孔实圆或装饰大径上。
            bool LandsOn(Anchor h)
            {
                var radial=Math.Sqrt(Math.Pow(arrow.X-h.X,2)+Math.Pow(arrow.Y-h.Y,2));
                if(arrow.Radius>0 && radial>EntityTolerance) return false;
                var radius=arrow.Radius>0?arrow.Radius:radial;
                bool Touch(double size)=>Math.Abs(radius-size*g.Scale/2)<=
                    Math.Min(EntityTolerance,Math.Abs(size)*g.Scale*.01);
                return EquivalentValue(2*radius/g.Scale,diameter) || EquivalentValue(2*radius/g.Scale,h.Diameter) ||
                    Touch(diameter) || Touch(h.Diameter);
            }
            var refs=audit?.Attached(annotation)??(annotation.GetAttachedEntities3() as object[]??Array.Empty<object>());
            var threadRef=parent!=null || refs.Any(e=>e is ICThread);
            if(parent is {Length:>0} && refs.All(e=>e==null || e is ICThread)) refs=parent;
            if(threadRef)
                refs=refs.SelectMany(e=>e is ICThread c && c.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                    a.GetAttachedEntities3() is object[] {Length:>0} roots?roots:new[]{e}).ToArray();
            var source=parameter?.GetFeatureOwner() as IFeature;
            var tokens=(selection??"").Split('@');
            var hits=rims.Where(r=>LandsOn(r.Hole)).ToArray();
            if(hits.Length==0) return Reject("箭尖未落在成品孔口或螺纹大径");
            var verified=new List<object>();
            var refusal="没有对应的完整孔组";
            foreach(var r in hits)
            {
                var hole=r.Hole;
                var wall=r.Opening.Wall;
                if(!specs.TryGetValue(hole.Entity,out var full) || !Rules.TableThreadCopy(designation,full)) continue;
                var owner=g.Owner(wall);
                if(owner==null || Rules.HasSpecialHoleScope(owner.Name) ||
                    g.WizardKind(owner)?.StartsWith("swTap",StringComparison.Ordinal)!=true ||
                    HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 wizard ||
                    !Rules.HasThreadSize(full,wizard.FastenerSize))
                { refusal="实际孔壁与螺纹向导不一致"; continue; }
                var extent=TapWall(g,hole,wizard);
                if(!Rules.VerifiedThreadLabel(full,wizard.FastenerSize,wizard.ThreadDepth,extent,wizard.ThreadClass))
                { refusal="合注未完整表达当前孔的终止、牙深或等级"; continue; }
                var children=Decorations(owner);
                bool Direct(object obj)
                {
                    if(obj is IFace2 face) return SameNativeEntity(face,wall) || SameViewEntity(g.View,face,wall);
                    if(obj is not IEdge edge) return false;
                    if(SameNativeEntity(edge,hole.Entity) || SameViewEntity(g.View,edge,hole.Entity)) return true;
                    return edge.GetCurve() is ICurve curve && curve.IsCircle() &&
                        Rules.SameOpening(curve.CircleParams as double[],hole.Axis) &&
                        AdjacentFaces(edge).Any(f=>SameNativeEntity(f,wall));
                }
                // 导入的装饰尺寸可能是同一模型中的独立装饰特征，未挂在孔向导的直接子节点。
                // 以实际起始边或父特征关系补证，不能仅用选择名或公称直径认定。
                var ancestry=new Dictionary<IFeature,bool>();
                bool Child(IFeature f)
                {
                    if(f==null) return false;
                    if(ancestry.TryGetValue(f,out var result)) return result;
                    bool cosmeticType=f.GetTypeName2()=="CosmeticThread";
                    if(cosmeticType && (children.Any(child=>SameNativeEntity(child,f)) ||
                        SameNativeEntity(f.GetOwnerFeature(),owner))) return ancestry[f]=true;
                    var qualified=tokens.Length>=3 && f.Name==tokens[1];
                    if(!cosmeticType && !qualified) return ancestry[f]=false;
                    var def=f.GetDefinition() as ICosmeticThreadFeatureData;
                    if(!cosmeticType && def==null) return ancestry[f]=false;
                    if(def?.Edge is IEdge start) return ancestry[f]=Direct(start);
                    var parents=(f.GetParents() as object[]??Array.Empty<object>()).OfType<IFeature>().ToArray();
                    if(parents.Any(p=>p.GetTypeName2()=="HoleWzd" && !SameNativeEntity(p,owner))) return ancestry[f]=false;
                    // 无起始边的装饰特征仍须由唯一实际孔壁附件和实绘落点共同证明。
                    return ancestry[f]=parents.Any(p=>SameNativeEntity(p,owner)) ||
                        qualified && hits.Length==1 && refs.Any(Direct);
                }
                bool Related(IFeature f)=>f==null || SameNativeEntity(f,owner) || Child(f);
                if(!Related(source) || !Related(feature)) { refusal="未核实装饰起始边或孔壁所属特征"; continue; }
                var childByName=tokens.Length>=3 && children.Count(c=>c.Name==tokens[1])==1;
                var decoration=Child(feature) || Child(source) || childByName || refs.OfType<IFeature>().Any(Child);
                bool Endpoint(object obj)=>obj is ICenterMark mark && mark.GetPosition(0) is double[] {Length:>=2} pt &&
                    Close(pt[0],hole.X) && Close(pt[1],hole.Y);
                if(refs.Any(e=>e is IFeature f?!Related(f):!Direct(e) && !Endpoint(e) &&
                    !(e is IFace2 flat && SameNativeEntity(flat,r.Opening.Face) && decoration)))
                { refusal="附件与实际孔壁不一致"; continue; }
                var direct=refs.Any(Direct);
                decoration|=threadRef && direct;
                // 部分导入尺寸归属父向导。仅在装饰特征本身的起始边、螺纹规格和本孔均吻合时承接。
                if(!decoration && (direct || feature!=null || source!=null) && arrow.Radius>0 &&
                    EquivalentValue(2*arrow.Radius/g.Scale,diameter) && !EquivalentValue(hole.Diameter,diameter))
                    decoration=children.Any(child=>child.GetDefinition() is ICosmeticThreadFeatureData cosmetic &&
                        cosmetic.Edge is IEdge start && Direct(start) &&
                        Rules.HasThreadSize(cosmetic.ThreadCallout,wizard.FastenerSize));
                // 螺纹公称值与真实孔径相等时不推断装饰性，独立直径、设计表和附文始终保留。
                if(nominal!=null && (!decoration || EquivalentValue(hole.Diameter,diameter) ||
                    g.Circles.Any(c=>SameCenter(c,hole) && EquivalentValue(c.Diameter,diameter) &&
                        c.Entity is IEdge && g.OpeningFor(c).Wall!=null)))
                { refusal="真实直径或装饰来源未核实"; continue; }
                if(!decoration && !direct && feature==null && source==null && !refs.OfType<IFeature>().Any())
                { refusal="没有可核实的孔壁或特征引用"; continue; }
                if(dim!=null && !decoration && parameter?.Tolerance==null && !dim.IsHoleCallout())
                { refusal="无法排除独立公差"; continue; }
                if(hits.Length>1 && !direct) { refusal="落点存在同轴歧义"; continue; }
                verified.Add(hole.Entity);
            }
            return verified.Count==1?verified[0]:Reject(verified.Count>1?"孔壁不唯一":refusal);
        }

        foreach(var dim in dimensions)
        {
            IAnnotation mark=null;
            object matched=null;
            try
            {
                var kind=audit?.Kind(dim)??g.SheetKind(dim);
                if(kind!=swDimensionType_e.swDiameterDimension && !(audit?.Callout(dim)??dim.IsHoleCallout())) continue;
                mark=audit?.Annotation(dim)??dim.GetAnnotation() as IAnnotation;
                if(mark==null || keep?.Contains(mark)==true || mark.IsDangling() ||
                    mark.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                var text=audit==null?DisplayText(dim):CheckedText(dim);
                var nominal=Rules.CosmeticNominal(text);
                if(nominal==null && !Rules.BareMetricThread(text)) continue;
                var selection=audit?.SelectionName(dim)??dim.GetNameForSelection();
                matched=Check(dim,mark,text,selection,nominal);
            }
            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
            { RecordNativeAnnotation("孔组简称引用",g.View,ex); }
            if(matched!=null) yield return (mark,matched);
        }
        foreach(var entry in notes)
        {
            IAnnotation mark=null;
            object matched=null;
            try
            {
                var note=entry.Key;
                var text=note.GetText();
                var nominal=entry.Value==null?null:Rules.CosmeticNominal(text);
                if(nominal==null && !Rules.BareMetricThread(text) || note.IsBomBalloon() ||
                    !string.IsNullOrEmpty(note.PropertyLinkedText) && note.PropertyLinkedText!=text && entry.Value==null) continue;
                mark=note.GetAnnotation() as IAnnotation;
                if(mark==null || mark.IsDangling() || keep?.Contains(mark)==true || mark.GetLeaderCount()!=1 ||
                    mark.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                matched=Check(null,mark,text,mark.GetName(),nominal,entry.Value);
            }
            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
            { RecordNativeAnnotation("孔组文字引线",g.View,ex); }
            if(matched!=null) yield return (mark,matched);
        }
        foreach(var item in reasons)
            PluginDiagnosticLog.Record("同孔引线保留",view+" · "+item.Key+" · "+item.Value.Count+
                " 项 · "+string.Join("、",item.Value.Take(4)));
    }

    // 限于当前视图有效表格行。同一向导特征可能包含多个孔，不能仅凭特征名或 M6 字样消重。
    private IEnumerable<(IAnnotation Annotation,object Rim)> TableThreadCopies(ViewGeometry g,Anchor[] chosen,
        Anchor[] all,IDisplayDimension[] dimensions)
        => ThreadCopies(g,chosen,all,dimensions,g.TableSpecs,null);

    private IEnumerable<(IAnnotation Annotation,object Rim)> ThreadCopies(ViewGeometry g,Anchor[] chosen,
        Anchor[] all,IDisplayDimension[] dimensions,IReadOnlyDictionary<object,string> specs,ISet<IAnnotation> exclude)
    {
        var rows=chosen.Where(h=>h.Entity!=null && specs.TryGetValue(h.Entity,out var spec) &&
            spec.IndexOf("M",StringComparison.OrdinalIgnoreCase)>=0).ToArray();
        if(rows.Length==0) yield break;
        var bodies=rows.Select(h=>(Hole:h,Wall:g.OpeningFor(h).Wall)).ToArray();
        bool Eligible(string text)=>exclude==null?Rules.IsSingleThreadText(text):Rules.BareMetricThread(text);
        object Match(IAnnotation a,string text,IDisplayDimension dim,object[] parentReferences=null)
        {
            if(a==null || a.IsDangling() || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                !Eligible(text)) return null;
            var references=audit?.Attached(a)??(a.GetAttachedEntities3() as object[]??Array.Empty<object>());
            if(parentReferences is {Length:>0} && references.All(e=>e==null || e is ICThread))
                references=parentReferences;
            if(references.Any(e=>e is ICThread))
                references=references.SelectMany(e=>e is ICThread t && t.GetAnnotation() is IAnnotation parent &&
                    !parent.IsDangling() && parent.GetAttachedEntities3() is object[] {Length:>0} links?links:new[]{e}).ToArray();
            var direct=bodies.Where(r=>references.Length>0 && references.All(e=>e!=null &&
                (Equals(e,r.Hole.Entity) || Equals(e,r.Wall) ||
                 e is IEdge edge && edge.GetCurve() is ICurve curve && curve.IsCircle() &&
                    Rules.SameOpening(curve.CircleParams as double[],r.Hole.Axis)))).Select(r=>r.Hole).ToArray();
            if(direct.Length==1)
                return Rules.TableThreadCopy(text,specs[direct[0].Entity])?direct[0].Entity:null;
            if(direct.Length!=0 || !(g.Scale>0)) return null;
            var data=dim?.GetDisplayData() as IDisplayData;
            var owner=dim==null?null:audit?.DisplayOwner(g.View,dim) ?? DisplayFeature(g.View,dim) ?? CosmeticTap(dim);
            IFeature HoleFeature(IFeature feature)=>feature?.GetTypeName2()=="CosmeticThread"
                ?feature.GetOwnerFeature() as IFeature:feature;
            owner=HoleFeature(owner);
            if(dim==null || data?.GetArrowHeadCount()==1)
            {
                if(references.Any(e=>e is not IFeature)) return null;
                var owners=references.OfType<IFeature>().Select(HoleFeature).Where(f=>f!=null).ToList();
                if(owner!=null) owners.Add(owner);
                if(owners.Distinct().Count()!=1) return null;
                double[] tip=null;
                if(dim!=null) tip=data.GetArrowHeadAtIndex2(0) as double[];
                else if(a.GetLeaderPointsAtIndex(0) is double[] path && path.Length>=6 && path.Length%3==0 &&
                    a.GetPosition() is double[] pos && pos.Length>=2)
                {
                    int end=path.Length-3;
                    double Distance(int i)=>Math.Abs(path[i]-pos[0])+Math.Abs(path[i+1]-pos[1]);
                    int i=Distance(0)>Distance(end)?0:end;
                    tip=new[]{path[i],path[i+1]};
                }
                if(tip==null || tip.Length<2) return null;
                var contacts=all.Where(h=>h.Entity!=null && Equals(g.Owner(g.OpeningFor(h).Wall),owners[0]) &&
                    g.Circles.Any(r=>SameCenter(h,r) && Close(Math.Sqrt(Math.Pow(tip[0]-h.X,2)+
                        Math.Pow(tip[1]-h.Y,2)),r.Diameter*g.Scale/2))).Take(2).ToArray();
                return contacts.Length==1 && specs.TryGetValue(contacts[0].Entity,out var spec) &&
                    Rules.TableThreadCopy(text,spec)?contacts[0].Entity:null;
            }
            if(data==null || data.GetArrowHeadCount()!=2 || data.GetArrowHeadAtIndex2(0) is not double[] a1 || a1.Length<2 ||
                data.GetArrowHeadAtIndex2(1) is not double[] a2 || a2.Length<2 || !(g.Scale>0)) return null;
            var x=(a1[0]+a2[0])/2;
            var y=(a1[1]+a2[1])/2;
            var hits=all.Where(h=>Close(h.X,x) && Close(h.Y,y)).Take(2).ToArray();
            if(hits.Length!=1 || hits[0].Entity==null || !specs.TryGetValue(hits[0].Entity,out var rowText) ||
                !Rules.TableThreadCopy(text,rowText)) return null;
            var hole=hits[0];
            if(references.Any(e=>e is not IFeature f || !Equals(HoleFeature(f),g.Owner(g.OpeningFor(hole).Wall))) ||
                owner!=null && !Equals(owner,g.Owner(g.OpeningFor(hole).Wall))) return null;
            var diameter=Math.Sqrt(Math.Pow(a1[0]-a2[0],2)+Math.Pow(a1[1]-a2[1],2))/g.Scale;
            return EquivalentValue(diameter,hole.Diameter) || EquivalentValue(diameter,audit?.Value(dim)??ReadValue(dim))
                ? hole.Entity:null;
        }
        var chosenEntities=new HashSet<object>(rows.Select(r=>r.Entity));
        var notes=(audit?.Notes(g.View)??(g.View.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>().ToArray())
            .Distinct().ToDictionary(n=>n,n=>(object[])null);
        // 装饰螺纹有自己的 ThreadCallout。其文字引线可与孔的实体引用分别存放。
        foreach(var thread in (g.View.GetCThreads() as object[]??Array.Empty<object>()).OfType<ICThread>())
            if(thread.ThreadCallout is INote call && thread.GetAnnotation() is IAnnotation parent && !parent.IsDangling())
                notes[call]=parent.GetAttachedEntities3() as object[];
        foreach(var copy in BareThreadCopies(g,all,dimensions,specs,exclude,notes))
            if(chosenEntities.Contains(copy.Rim)) yield return copy;
        // 已核实孔表另可承接内容完整的非简称孔注。合注只处理无独立控制的单孔简称。
        if(exclude==null)
        foreach(var dim in dimensions)
        {
            var kind=audit?.Kind(dim)??g.SheetKind(dim);
            if(kind!=swDimensionType_e.swDiameterDimension && !(audit?.Callout(dim)??dim.IsHoleCallout())) continue;
            var text=audit==null?DisplayText(dim):CheckedText(dim);
            if(dim.ShowParenthesis || dim.IsLinked || (audit?.Overridden(dim)??dim.GetOverride())) continue;
            if(!Eligible(text) || Rules.BareMetricThread(text)) continue;
            var parameter=audit==null?DimensionParameter(dim):audit.Parameter(dim);
            if((audit?.HasDisplayControl(dim)??DrawingInspection.Protected(dim)) ||
                Rules.PreserveChainControl(audit?.SelectionName(dim)??dim.GetNameForSelection()) ||
                parameter?.IsDesignTableDimension()==true ||
                parameter?.Tolerance is IDimensionTolerance tolerance && tolerance.Type!=(int)swTolType_e.swTolNONE ||
                audit==null && (parameter?.Tolerance==null ||
                    Rules.PreserveChainControl(parameter?.Name))) continue;
            var annotation=audit?.Annotation(dim)??dim.GetAnnotation() as IAnnotation;
            var rim=Match(annotation,text,dim);
            if(rim!=null) yield return (annotation,rim);
        }
        foreach(var p in notes)
        {
            var note=p.Key;
            var text=note.GetText();
            if(!Rules.IsSingleThreadText(text) || Rules.BareMetricThread(text) || note.IsBomBalloon() ||
                !string.IsNullOrEmpty(note.PropertyLinkedText) && note.PropertyLinkedText!=text && p.Value==null ||
                note.GetAnnotation() is not IAnnotation annotation || annotation.GetLeaderCount()!=1 || exclude?.Contains(annotation)==true) continue;
            var rim=Match(annotation,text,null,p.Value);
            if(rim!=null) yield return (annotation,rim);
        }
    }

    private static bool HideVerifiedCopy(FaceTable plan,IAnnotation annotation,object[] rims)
    {
        var visibility=annotation.Visible;
        if(visibility==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return false;
        annotation.Visible=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
        if(annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden) return false;
        plan.HiddenCopies.Add((annotation,rims,visibility));
        return true;
    }

    private void RemoveTableCopies(ViewGeometry g,Anchor[] chosen,Anchor[] holes,double x,double y)
    {
        if(!faceTables.TryGetValue(g.View,out var plan)) return;
        var spans=g.OriginalLocationSpans??=ReadLinearSpans(g.View,g.OriginalDimensions);
        var ordinary=RedundantTableDimensions(g,chosen,holes,spans,g.OriginalDimensions,x,y).Distinct().ToArray();
        var threaded=TableThreadCopies(g,chosen,holes,g.OriginalDimensions).ToArray();
        var before=plan.HiddenCopies.Count;
        foreach(var item in threaded) HideVerifiedCopy(plan,item.Annotation,new[]{item.Rim});
        foreach(var dim in ordinary)
        {
            if(dim.GetAnnotation() is not IAnnotation a || DrawingInspection.Protected(dim)) continue;
            var rims=chosen.Where(h=>HasHoleReference(dim,h,g)).Select(h=>h.Entity).ToArray();
            HideVerifiedCopy(plan,a,rims);
        }
        TraceTable($"{g.View.GetName2()} · D131 已隐藏同孔重复标注 {plan.HiddenCopies.Count-before} 项，匹配螺纹简称或孔注 {threaded.Length} 项");
    }
}
