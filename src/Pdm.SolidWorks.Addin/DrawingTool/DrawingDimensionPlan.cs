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
    private IView plannedSource;
    private Dictionary<object,string> plannedSpecs;
    private double[] plannedTransform;
    private readonly Dictionary<object,double> plannedDiameters=new();

    // 初排前尚未确定比例的局部密集组、反面、节圆和辅助视图只做预判。
    // 已经确定的正投影主图才允许先创建原生表。其他投影在实际分组后仍走同一建表入口。
    internal void PlanAutomaticDimensions(IView[] views,IView stableFront,bool allowTable,List<string> findings)
    {
        if(math==null || !page.Valid) return;
        using var definitions=new HoleDefinitions();
        foreach(var view in views.OrderByDescending(v=>v==stableFront))
        {
            stop.ThrowIfCancellationRequested();
            bool commit=false;
            try
            {
                if(view.IsFlatPatternView() || view.IsBroken() || view.IsCropped() ||
                    view.GetDetail()!=null || view.GetSection()!=null) continue;
                bool primary=stableFront!=null && view==stableFront && allowTable && holeTemplate!=null &&
                    view.GetDatumOriginCount()==0 && view.GetDisplayDimensionCount()==0;
                var g=ReadGeometry(view,true,tableOnly:!primary);
                var axis=FindMainCircle(g);
                var interior=InteriorCircles(g,axis);
                if(!(g.Scale>0) || view.ModelToViewTransform?.ArrayData is not double[] matrix) continue;
                var choice=TableSelection(g,interior,matrix,allowTable);
                var selected=new HashSet<int>(choice.Rows);
                var remainder=interior.Where((_,i)=>!selected.Contains(i)).ToArray();
                var chain=Rules.PreferChain(remainder.Length) && DenseLocationSide(g,remainder,axis??CornerDatum(g));
                var method=choice.Whole?(allowTable?"整面孔表":"整面缺项人工补标"):
                    choice.Rows.Length!=0?"局部孔表":"";
                var other=chain?"坐标链":"普通标注";
                TraceTable($"D130e {view.GetName2()} · {method}{(method.Length>0 && remainder.Length>0?" + ":"")}{(method.Length==0 || remainder.Length>0?other:"")} · 孔位 {interior.Length} · 候选 {selected.Count}");
                if(!primary || axis.HasValue || choice.Rows.Length==0) continue;
                commit=true;
                RegisterBoundary(g,true,findings);
                TryFaceTable(g,interior,axis,findings,choice);
                if(!faceTables.ContainsKey(view)) continue;
                plannedSource=view;
                plannedSpecs=g.TableSpecs;
                plannedTransform=matrix;
                // 只将已通过逐孔实体、实显坐标和规格核实的孔口登记为可去重对象。
                foreach(var hole in interior.Where(h=>h.Entity!=null && g.TableSpecs.ContainsKey(h.Entity)))
                {
                    if(g.OpeningFor(hole).Wall is not IFace2 wall) continue;
                    plannedDiameters[hole.Entity]=hole.Diameter;
                    plannedDiameters[wall]=hole.Diameter;
                }
            }
            catch(Exception ex) when(!commit && (ex is DrawingToolException or InvalidComObjectException ||
                ex is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode)))
            {
                TraceTable("D130e 预读证据不足，保留必要模型标注并在补标前重新核对。"+ex.Message);
            }
            finally
            {
                // 预测用的图纸坐标不跨原生导入及后续重新排版。
                layoutGeometry.Remove(view);
                if(plannedSource!=view)
                {
                    designatedOrigins.Remove(view);
                    frames.Remove(view);
                }
            }
        }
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

    internal void CompletePlannedImport()
    {
        plannedDiameters.Clear();
        var view=plannedSource;
        if(view==null) return;
        if(view.ModelToViewTransform?.ArrayData is not double[] current ||
            !Rules.SameDrawingOrientation(plannedTransform,current) || current.Length<13 || plannedTransform.Length<13 ||
            Enumerable.Range(9,4).Any(i=>Math.Abs(current[i]-plannedTransform[i])>Rules.HoleTableSizeTolerance) ||
            !faceTables.TryGetValue(view,out var plan))
            throw new DrawingHoleTableFallback("模型导入后原投影位置、比例或原生孔表发生变化");
        if(plan.AppendixView==null)
        {
            if(view.GetDatumOriginCount()!=1 || view.GetFirstDatumOrigin()?.Table is not IHoleTable)
                throw new DrawingHoleTableFallback("导入后首页原生孔表失联");
        }
        else
        {
            var drawing=(IDrawingDoc)document;
            var groups=(drawing.GetViews() as object[]??Array.Empty<object>()).OfType<object[]>()
                .Where(group=>(group.FirstOrDefault() as IView)?.GetName2()==Rules.HoleTableSheetName).ToArray();
            if(!Rules.OutputSheetsMatch(originalSheets,SheetSequence(drawing),true) || groups.Length!=1 ||
                groups[0].Length!=2 || groups[0][1] is not IView detail || detail.GetName2()!=plan.AppendixView ||
                !SameTableSource(view,detail) || detail.GetDatumOriginCount()!=1 ||
                detail.GetFirstDatumOrigin()?.Table is not IHoleTable || detail.GetDisplayDimensionCount()!=plan.AppendixDimensions)
                throw new DrawingHoleTableFallback("模型导入后附页孔表、视图来源或尺寸数量变化");
            TraceTable($"D130f 导入后已核实附页投影 {plan.AppendixView} 原生孔表及尺寸数量未变");
        }
        plannedTransform=null;
    }

    // 节圆、槽和轮廓站位在补标时才齐备；先核对受保护对象，再处理混合导入中的普通重复项。
    private void ReconcilePlannedTable(ViewGeometry g,Anchor[] holes)
    {
        if(plannedSource!=g.View) return;
        plannedSource=null;
        g.TableSpecs=plannedSpecs;
        plannedSpecs=null;
        var zero=TableZero(g);
        var selected=holes.Where(h=>h.Entity!=null && g.TableSpecs.ContainsKey(h.Entity)).ToArray();
        if(selected.Length!=faceTables[g.View].Points.Length)
        {
            TraceTable("D130e 孔口分组变化，保留导入尺寸，按保存前实显孔表复核。");
            return;
        }
        if(g.OriginalDimensions.Length!=0) RemoveTableCopies(g,selected,holes,zero.X,zero.Y);
    }
}
