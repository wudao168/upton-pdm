using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 生成、复开和检查现有图纸均从当前文档的快照开始。只有完整证明通过才把表内孔映射到首页。
    internal void ReviewHoleSheet(IDrawingDoc drawing,DrawingReadback snapshot,List<string> findings)
    {
        if(snapshot.SheetOrder.Length<2 || snapshot.SheetOrder.Last()!=Rules.HoleTableSheetName) return;
        if(!ReadHoleSheet(drawing,snapshot,null,findings))
            findings.Add("D130f 孔表页的原生关联、双向索引或逐孔信息不完整，请核对首页和孔表页。");
    }

    private bool ReadHoleSheet(IDrawingDoc drawing,DrawingReadback snapshot,FaceTable plan,List<string> findings)
    {
        try
        {
            using var definitions=new HoleDefinitions();
            var order=snapshot.SheetOrder;
            if(order.Length<2 || order.Length!=snapshot.Pages.Length || order.Last()!=Rules.HoleTableSheetName) return false;
            object[] At(string name)=>snapshot.Pages.FirstOrDefault(group=>group.FirstOrDefault() is IView head && head.GetName2()==name);
            var first=At(order[0]);
            var last=At(order.Last());
            if(first==null || last?.Length!=2 || last[1] is not IView detail || detail.GetDatumOriginCount()!=1 ||
                !detail.GetVisible() || !snapshot.ViewOnPaper(detail) || !DrawingSheetLayout.HasLinkedScale(detail)) return false;
            bool HasIndex(object[] group,string text) => group.OfType<IView>()
                .SelectMany(snapshot.Notes).Count(n=>(n.GetText()??"").Trim()==text && n.GetAnnotation() is IAnnotation a &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && snapshot.OnPaper(a))==1;
            if(!HasIndex(first,Rules.HolePageIndex(order.Length))) return RejectTable("首页至孔表页的索引未核实");
            var candidates=first.Skip(1).OfType<IView>().Where(v=>v.GetVisible() && snapshot.ViewOnPaper(v) &&
                SameTableSource(v,detail) && HasIndex(last,Rules.SourcePageIndex(v.GetName2()))).Take(2).ToArray();
            if(candidates.Length!=1) return RejectTable("孔表页至首页的视图索引或方向未核实");
            var source=candidates[0];
            if(plan!=null && (plan.AppendixView!=detail.GetName2() || plan.Name!=source.GetName2() ||
                !string.Equals(plan.Model,source.GetReferencedModelName(),StringComparison.OrdinalIgnoreCase) ||
                plan.Configuration!=source.ReferencedConfiguration ||
                !Rules.SameDrawingOrientation(plan.Matrix,source.ModelToViewTransform?.ArrayData as double[]))) return false;
            if(drawing.Sheet[order.Last()] is not ISheet sheet || drawing.Sheet[order[0]] is not ISheet main ||
                main.GetProperties2() is not double[] p || p.Length<8 || sheet.GetProperties2() is not double[] q || q.Length<8 ||
                q[4]!=p[4] || Math.Abs(q[5]-p[5])>Rules.HoleTableSizeTolerance ||
                Math.Abs(q[6]-p[6])>Rules.HoleTableSizeTolerance) return RejectTable("附页图幅、投影法与首页不同");
            var header=(IView)last[0];
            var notes=snapshot.Notes(header);
            double w=0,h=0;
            sheet.GetSize(ref w,ref h);
            var titleBox=DrawingSheetLayout.ReadTitleBlock(sheet,notes,w,h);
            var frame=DrawingSheetLayout.Frame(sheet,notes,w,h,header,out var reserved,findings,detail);
            var reader=new DrawingDimensioner((IModelDoc2)drawing,math,w,h,titleBox,snapshot,stop);
            if(resizedTables.TryGetValue(detail.GetName2(),out var resized)) reader.resizedTables[detail.GetName2()]=resized;
            var pg=reader.ReadGeometry(detail,true,tableOnly:true);
            if(!reader.CheckTableGeometry(pg,findings,plan?.Points,snapshot) ||
                !snapshot.VerifiedTableSpecs.TryGetValue(detail,out var specs)) return false;
            var body=DrawingBounds.Projection(detail,reader.viewBorder);
            if(!body.Valid || !frame.Contains(body,Rules.HoleTableSizeTolerance) ||
                !CheckTableClearance(snapshot,new[]{detail},frame.Inset(Rules.CoordinateGap),
                    reserved.Append(titleBox).Append(body),findings)) return false;
            var points=plan?.Points;
            if(points==null && !snapshot.LocalHoleTables.TryGetValue(detail,out points)) return false;
            var home=reader.ReadGeometry(source,true,tableOnly:true);
            var original=reader.SelectTablePoints(home,points);
            var projected=reader.SelectTablePoints(pg,points);
            if(!reader.LinkTableRows(home,original,projected,specs) ||
                plan!=null && original.Any(r=>!plan.Rims.Any(axis=>Rules.SameOpening(axis,r.Axis))))
                return RejectTable("复核孔表页与源投影时，入口圆、坐标、方向或规格不一致");
            snapshot.LocalHoleTables[source]=points;
            snapshot.VerifiedTableSpecs[source]=home.TableSpecs;
            snapshot.VerifiedTableRims[source]=new HashSet<object>(home.TableSpecs.Keys);
            snapshot.VerifiedCoordinates=detail;
            snapshot.VerifiedHoleSheet=detail;
            TraceTable($"D130f 已核实第 1 页 {source.GetName2()} ↔ 第 {order.Length} 页 {detail.GetName2()}，共 {points.Length} 孔");
            return true;
        }
        catch(Exception error) when(SheetReadError(error))
        {
            TraceTable("D130f 逐页核对未完成 "+error);
            return false;
        }
    }
}
