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
    // 仅在当前草稿的预排与首次导入之间持有。禁止跨重建、换配置或复开复用引用。
    internal string HoleAnnotationMode { get; set; } = "自动";
    private IView plannedSource;
    private Dictionary<object,string> plannedSpecs;
    private (double[] Axis,string Spec)[] plannedRows;
    private readonly Dictionary<object,double> plannedDiameters=new();
    private string plannedBaseView;

    // 先完成整组投影视图的方案读取。复杂衍生视图在其加工方向确定后走同一建表入口。
    internal void PlanAutomaticDimensions(IView[] views,IView stableFront,bool allowTable,List<string> findings)
    {
        if(math==null || !page.Valid) return;
        using var definitions=new HoleDefinitions();
        Action buildPrimaryTable=null;
        foreach(var view in views)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                if(view.IsFlatPatternView() || view.IsBroken() || view.IsCropped() ||
                    view.GetDetail()!=null || view.GetSection()!=null) continue;
                bool primary=stableFront!=null && view==stableFront && allowTable && holeTemplate!=null &&
                    view.GetDatumOriginCount()==0 && view.GetDisplayDimensionCount()==0;
                var g=ReadGeometry(view,true,tableOnly:!primary);
                if(view==stableFront && g.Lines.Count>0 && g.Lines.Count<=150)
                {
                    var body=StraightProfileBounds(g);
                    if(body.Valid && FindRaisedEdge(g,body,true,true) is { Shoulder:true } &&
                        BaseThicknessEdges(g) is { } baseEdges)
                    {
                        plannedBaseView=view.GetName2();
                        PluginDiagnosticLog.Record("工程图标注方案",plannedBaseView+" · 主视底座厚度 "+
                            Millimetres((baseEdges.Shoulder.Start[1]-baseEdges.Bottom.Start[1])/g.Scale));
                    }
                }
                var axis=FindMainCircle(g);
                var interior=InteriorCircles(g,axis);
                if(!(g.Scale>0) || view.ModelToViewTransform?.ArrayData is not double[] matrix) continue;
                var choice=TableSelection(g,interior,matrix);
                var selected=new HashSet<int>(choice.Rows);
                var remainder=interior.Where((_,i)=>!selected.Contains(i)).ToArray();
                var chain=DenseLocationSide(g,remainder,axis??CornerDatum(g));
                var method=choice.Whole?(allowTable?"整面孔表":"整面缺项人工补标"):
                    choice.Rows.Length!=0?"局部孔表":"";
                var other=chain?"坐标链":"普通标注";
                TraceTable($"D130e {view.GetName2()} · {method}{(method.Length>0 && remainder.Length>0?" + ":"")}{(method.Length==0 || remainder.Length>0?other:"")} · 孔位 {interior.Length} · 候选 {selected.Count}");
                if(!primary || axis.HasValue || choice.Rows.Length==0) continue;
                buildPrimaryTable=()=>
                {
                    RegisterBoundary(g,true,findings);
                    TryFaceTable(g,interior,axis,findings,choice);
                    if(!faceTables.ContainsKey(view)) return;
                    plannedSource=view;
                    plannedSpecs=g.TableSpecs;
                    plannedRows=TableRowProof(interior,plannedSpecs).Where(row=>row.Axis?.Length>=7 &&
                        !string.IsNullOrWhiteSpace(row.Spec)).ToArray();
                    // 只将已通过逐孔实体、实显坐标和规格核实的孔口登记为可去重对象。
                    foreach(var hole in interior.Where(h=>h.Entity!=null && g.TableSpecs.ContainsKey(h.Entity)))
                    {
                        if(g.OpeningFor(hole).Wall is not IFace2 wall) continue;
                        plannedDiameters[hole.Entity]=hole.Diameter;
                        plannedDiameters[wall]=hole.Diameter;
                    }
                };
            }
            catch(Exception ex) when(ex is DrawingToolException ||
                ex is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode))
            {
                TraceTable("D130e 预读证据不足，保留必要模型标注并在补标前重新核对。"+ex.Message);
            }
            finally
            {
                // 预测用的图纸坐标不跨原生导入及后续重新排版。
                layoutGeometry.Remove(view);
                designatedOrigins.Remove(view);
                frames.Remove(view);
                raisedProfiles.Remove(view);
            }
        }
        buildPrimaryTable?.Invoke();
    }

    // 模型标记为整体掩码。只要有一项不能证明由已核实孔表覆盖，保留一次必要导入。
    // 从模型参数读取公差和数值，不在模型特征显示尺寸上调用 GetDimension2。
    internal bool CoveredModelMark(IModelDoc2 model,string config,IFeature feature,IDisplayDimension mark)
    {
        if(plannedDiameters.Count==0 || mark.Type2!=(int)swDimensionType_e.swDiameterDimension ||
            mark.ShowParenthesis || mark.IsLinked || mark.GetOverride() || !mark.ShowDimensionValue ||
            mark.IsHoleCallout() || DrawingInspection.Protected(mark) ||
            !PlainDiameterText(mark) || mark.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
            a.GetAttachedEntities3() is not object[] {Length:1} refs || refs[0]==null ||
            !plannedDiameters.TryGetValue(refs[0],out var diameter)) return false;
        var param=DrawingFeatureEvidence.Parameter(model,feature,mark);
        return param!=null && param.Tolerance?.Type==(int)swTolType_e.swTolNONE &&
            !param.IsDesignTableDimension() && !Rules.PreserveChainControl(param.Name) &&
            EquivalentValue(DrawingFeatureEvidence.Value(param,config),diameter);
    }

    internal void CompletePlannedImport(List<string> findings)
    {
        plannedDiameters.Clear();
        var view=plannedSource;
        if(view==null) return;
        if(!faceTables.TryGetValue(view,out var plan)) return;
        bool linked;
        if(plan.AppendixView==null)
        {
            linked=view.GetDatumOriginCount()==1 && Equals(view.GetFirstDatumOrigin()?.Table,plan.Native);
        }
        else
        {
            var drawing=(IDrawingDoc)document;
            var groups=(drawing.GetViews() as object[]??Array.Empty<object>()).OfType<object[]>()
                .Where(group=>(group.FirstOrDefault() as IView)?.GetName2()==Rules.HoleTableSheetName).ToArray();
            linked=Rules.OutputSheetsMatch(originalSheets,SheetSequence(drawing),true) && groups.Length==1 &&
                groups[0].Length==2 && groups[0][1] is IView detail && detail.GetName2()==plan.AppendixView &&
                SameTableSource(view,detail) && detail.GetDatumOriginCount()==1 &&
                Equals(detail.GetFirstDatumOrigin()?.Table,plan.Native) && detail.GetDisplayDimensionCount()==plan.AppendixDimensions;
            if(linked) TraceTable($"D130f 导入后已核实附页投影 {plan.AppendixView} 原生孔表及尺寸数量");
        }
        if(linked && MatchesTableSource(plan,view)) return;
        KeepUnverifiedTable(view,plan,findings,"导入后孔表、视图来源或尺寸数量待核对");
        plannedSource=null;
        plannedSpecs=null;
        plannedRows=null;
    }

    // 节圆、槽和轮廓站位在补标时才齐备；先核对受保护对象，再处理混合导入中的普通重复项。
    private void ReconcilePlannedTable(ViewGeometry g,Anchor[] holes)
    {
        if(plannedSource!=g.View) return;
        plannedSource=null;
        var plan=faceTables[g.View];
        var rows=plannedRows;
        var previous=plannedSpecs;
        plannedRows=null;
        plannedSpecs=null;
        g.TableSpecs=new Dictionary<object,string>();
        var matrix=g.View.ModelToViewTransform?.ArrayData as double[];
        var cuts=VerifiedCounterbores(g);
        var probes=new Dictionary<IFace2,WallProbe>();
        foreach(var hole in holes.Where(h=>h.Entity!=null))
        {
            if(previous.TryGetValue(hole.Entity,out var text)) g.TableSpecs[hole.Entity]=text;
            else if(matrix!=null && rows!=null)
            {
                var matches=rows.Where(row=>Rules.SameOpening(row.Axis,hole.Axis)).Take(2).ToArray();
                var cut=EntryRecess(cuts,hole);
                if(matches.Length!=1 || EntryFace(g,hole,cut,matrix)==null ||
                    !TableSpec(g,hole,cut,matches[0].Spec,probes)) continue;
                g.TableSpecs[hole.Entity]=matches[0].Spec;
                plan.Edges.Add(hole.Entity);
                if(cut is Counterbore pair)
                    foreach(var rim in new[]{pair.Mouth.Entity,pair.Bore.Entity}.Where(entity=>entity!=null))
                        plan.Edges.Add(rim);
            }
        }
        var selected=holes.Where(h=>h.Entity!=null && g.TableSpecs.ContainsKey(h.Entity)).ToArray();
        if(selected.Length!=plan.CoveredCount)
            TraceTable($"D130e 导入后已核实 {selected.Length}/{plan.CoveredCount} 个孔口，仅处理对应行的重复标注。");
        if(selected.Length==0) return;
        var zero=TableZero(g);
        RemoveTableCopies(g,selected,holes,zero.X,zero.Y);
    }
}
