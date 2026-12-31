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
        internal int AppendixDimensions;
        internal HashSet<object> GeneratedNotes;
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
            plan.GeneratedNotes=null;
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
        var b=g.Bounds.Inset(g.Border);
        var declared=DesignOrigin(g);
        if(declared is not Anchor origin) return (b.Left,b.Bottom);
        return origin.Entity is IVertex ? (origin.X,origin.Y) : (double.NaN,double.NaN);
    }

    private int[] FaceCandidates(ViewGeometry g,Anchor[] holes,double[] matrix,out Counterbore?[] recesses)
    {
        var cuts=VerifiedCounterbores(g);
        var entries=holes.Select(h=>EntryRecess(cuts,h)).ToArray();
        recesses=entries;
        return Rules.WholeFaceRows(holes.Select((h,i)=>EntryFace(g,h,entries[i],matrix)).ToArray());
    }

    private void AuditFaceTable(ViewGeometry g,Anchor[] holes,string label,List<string> findings)
    {
        if(holes.Length<Rules.FaceHoleTableThreshold || holes.All(g.InCheckedTable) ||
            g.View.ModelToViewTransform?.ArrayData is not double[] matrix) return;
        var rows=FaceCandidates(g,holes,matrix,out var cuts);
        var probes=new Dictionary<IFace2,WallProbe>();
        var pending=rows.Count(i=>!g.InCheckedTable(holes[i]) && !PinCenterHole(g,holes[i]) &&
            TableSpec(g,holes[i],cuts[i],null,probes));
        if(pending>0)
        {
            TraceTable(label+" · D130 同面达到门槛，未入表 "+pending+" 孔，逐孔检查原定位和规格。");
            findings.Add(label+" · D130 有 "+pending+" 个符合整面孔表条件的孔位未入表，请核对定位和规格，缺项需人工补标。");
        }
    }

    private static bool TableSpec(ViewGeometry g,Anchor rim,Counterbore? recess,string text,
        Dictionary<IFace2,WallProbe> probes)
    {
        if(recess is Counterbore cut)
            return !cut.SteppedBlind && cut.Deeper.Length==0 && SharedPilotWall(cut)==null &&
                !string.IsNullOrWhiteSpace(cut.PilotEnd) && (text==null ||
                new Rules.NativeHole(1,cut.Bore.Diameter,cut.PilotEnd,mouth:cut.Mouth.Diameter,
                    recessDepth:cut.Depth).Conflict(text).Length==0);
        var owner=g.Owner(g.OpeningFor(rim).Wall);
        var kind=g.WizardKind(owner);
        if(kind!=null && IsThreadOrCountersink(kind))
        {
            if(HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 w ||
                (swWzdHoleTypes_e)w.Type is not (swWzdHoleTypes_e.swTapBlindCosmeticThread or
                    swWzdHoleTypes_e.swTapThruThreadThru or swWzdHoleTypes_e.swTapThruCosmeticThread) ||
                string.IsNullOrWhiteSpace(w.FastenerSize)) return false;
            var end=TapWall(g,rim,w);
            return end is Rules.TapExtent.Depth or Rules.TapExtent.Through &&
                (text==null || Rules.VerifiedThreadLabel(text,w.FastenerSize,w.ThreadDepth,end,w.ThreadClass));
        }
        var p=Profile(g,rim);
        if(p==null || p.Reverse.HasValue) return false;
        if(p.Extent==Rules.WallExtent.Unverified) InspectWall(g,p,probes);
        return p.Termination.Length!=0 && (text==null ||
            Rules.PlainHoleEvidence(text,1,rim.Diameter,p.End,p.Depth,p.Extent) &&
            (!Rules.FitRequired(p.Scope) || Rules.FitEvidence(text) && Rules.PreservesFit(p.Scope,text)));
    }

    // 同一投影只建一次表。整面按实际加工面计数，局部密集按纸面站位选取，两者先验表再分配尺寸。
    private (int[] Rows,bool Whole,Counterbore?[] Entries) TableSelection(ViewGeometry g,Anchor[] holes,
        double[] matrix,bool allowLocal)
    {
        var view=g.View;
        var none=(Array.Empty<int>(),false,Array.Empty<Counterbore?>());
        if(holes.Length<3) return none;
        Counterbore?[] entries=null;
        var all=holes.Length>=Rules.FaceHoleTableThreshold
            ?FaceCandidates(g,holes,matrix,out entries):Array.Empty<int>();
        bool whole=all.Length!=0;
        if(!whole)
        {
            if(!allowLocal || !sheetTableFrame.Valid || view.GetDatumOriginCount()!=0) return none;
            var visible=Enumerable.Range(0,holes.Length)
                .Where(i=>!g.Indexed.Any(r=>SameCenter(holes[i],r)) && !PinCenterHole(g,holes[i])).ToArray();
            var dense=Rules.TableHoleIndices(visible.Select(i=>(holes[i].X,holes[i].Y)).ToArray(),g.Scale);
            if(dense.Length==0) return none;
            if(entries==null)
            {
                var cuts=VerifiedCounterbores(g);
                entries=holes.Select(h=>EntryRecess(cuts,h)).ToArray();
            }
            all=dense.Select(n=>visible[n]).Where(i=>EntryFace(g,holes[i],entries[i],matrix)!=null).ToArray();
            if(all.Length==0) return none;
        }
        return (all,whole,entries);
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
        if(holes.Length<3 || faceAttempts.Contains(view) ||
            holeTemplate==null && holes.Length<Rules.FaceHoleTableThreshold ||
            view.ModelToViewTransform?.ArrayData is not double[] matrix || !(g.Scale>0)) return;
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var selectionStarted=false;
        var manualCount=0;
        string name=null;
        try
        {
            var (all,whole,entries)=prepared??TableSelection(g,holes,matrix,holeTemplate!=null);
            if(all.Length==0) return;
            faceAttempts.Add(view);
            var probes=new Dictionary<IFace2,WallProbe>();
            var indices=all.Where(i=>!PinCenterHole(g,holes[i]) && TableSpec(g,holes[i],entries[i],null,probes)).ToArray();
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
            var space=InitialTableSpace();
            var anchorUsable=space.Valid && space.Height+Rules.HoleTableSizeTolerance>=2*Rules.CoordinateMinHeight;
            var points=chosen.Select(h=>((h.X-x.X)/g.Scale,(h.Y-y.Y)/g.Scale)).ToArray();
            TraceTable($"{label} {name} 候选 {all.Length} · 原生选孔 {indices.Length} · 表外 {holes.Length-indices.Length}");
            var plan=new FaceTable{Name=name,Model=view.GetReferencedModelName(),
                Configuration=view.ReferencedConfiguration,Matrix=matrix,Points=points,
                Rims=rims.Select(r=>r.Axis).ToArray(),Edges=edges};
            stop.ThrowIfCancellationRequested();
            insufficientTableSpace=!anchorUsable || HomeCapacityShort(points.Length);
            if(insufficientTableSpace)
                TraceTable($"D130f {name} 首页预留空间不足，跳过首页建表 · 数据 {points.Length} 行");
            bool accepted=false;
            if(!insufficientTableSpace)
            {
                selectionStarted=true;
                accepted=InsertVerifiedTable(g,chosen,points,space,holeTemplate.Value,findings,plan);
            }
            if(!accepted && CanUseHoleSheet(insufficientTableSpace))
            {
                // 已定姿态和比例的投影先核实附页。导入仅选首页目标，孔位投影不接收普通尺寸。
                TraceTable($"D130f {name} 首页无法整表排入，{(prepared.HasValue?"导入前":"补标时")}核实附页。");
                accepted=CreateHoleSheet(g,plan,chosen,findings);
            }
            if(!accepted)
            {
                if(!whole) findings.Add(name+" · D129 局部孔表未通过核实，按原基准定位。");
                TraceTable($"PG09 {name} {label}孔表未通过 · 建表核实及清理 {timer.ElapsedMilliseconds} 毫秒");
                return;
            }
            faceTables.Add(view,plan);
            manualTableLocations.Remove(view);
            manualCount=0;
            if(g.OriginalDimensions.Length!=0) RemoveTableCopies(g,chosen,holes,x.X,y.Y);
            RememberStation(view,true,x.X);
            RememberStation(view,false,y.Y);
            TraceTable($"{label} {name} 已核实 {points.Length} 孔，选孔、建表、分栏及核实 {timer.ElapsedMilliseconds} 毫秒");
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
                var detail=$"{name} · D132 整面孔表未能保留，{manualCount} 个拟入表孔不自动恢复孔位链，"+
                    $"表外 {holes.Length-manualCount} 孔独立处理。请按逐孔核对结果人工补齐缺项。";
                findings.Add(detail);
                TraceTable(detail);
            }
        }
    }

    private void RemoveTableCopies(ViewGeometry g,Anchor[] chosen,Anchor[] holes,double x,double y)
    {
        var spans=g.OriginalLocationSpans??=ReadLinearSpans(g.View,g.OriginalDimensions);
        var duplicate=RedundantTableDimensions(g,chosen,holes,spans,g.OriginalDimensions,x,y).Distinct().ToArray();
        foreach(var d in duplicate) HideDimension(d);
        if(duplicate.Length!=0) TraceTable($"{g.View.GetName2()} 已核实重复孔标注 {duplicate.Length} 项");
    }
}
