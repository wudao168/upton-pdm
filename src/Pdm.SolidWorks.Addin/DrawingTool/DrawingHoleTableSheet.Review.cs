using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 生成、复开和检查现有图纸均使用当前页的原生读数。仅把逐孔核实通过的行映射到首页。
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
            INote Index(object[] group,string text)
            {
                var hits=group.OfType<IView>().SelectMany(snapshot.Notes)
                    .Where(n=>(n.GetText()??"").Trim()==text && n.GetAnnotation() is IAnnotation a &&
                        a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && snapshot.OnPaper(a))
                    .Distinct().Take(2).ToArray();
                return hits.Length==1?hits[0]:null;
            }
            if(Index(first,Rules.HolePageIndex(order.Length))==null)
                findings.Add("D130f 首页至孔表页的索引未核实，请核对索引文字和位置。");
            var candidates=first.Skip(1).OfType<IView>().Where(v=>snapshot.ViewOnPaper(v) && SameTableSource(v,detail) &&
                (plan==null || plan.Name==v.GetName2())).Select(v=>(View:v,Index:Index(last,Rules.SourcePageIndex(v.GetName2())))).ToArray();
            var indexed=candidates.Where(pair=>pair.Index!=null).ToArray();
            if(indexed.Length==1) candidates=indexed;
            if(candidates.Length!=1) return RejectTable("无法唯一确定孔表对应的首页模型、配置和加工方向");
            var (source,index)=candidates[0];
            if(index==null) findings.Add("D130f 孔表页至首页的索引未核实，请核对索引文字和位置。");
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
            // 仅用模板及固定资料识别图框。已核实的索引单独按实际文字范围避让。
            var frame=DrawingSheetLayout.Frame(sheet,notes.Where(n=>!Equals(n,index)).ToArray(),w,h,header,
                out var reserved,findings,detail);
            var reader=new DrawingDimensioner((IModelDoc2)drawing,math,w,h,titleBox,snapshot,stop);
            if(resizedTables.TryGetValue(detail.GetName2(),out var resized)) reader.resizedTables[detail.GetName2()]=resized;
            var pg=reader.ReadGeometry(detail,true,tableOnly:true);
            if(!reader.CheckTableGeometry(pg,findings,plan?.Points,snapshot) ||
                !snapshot.VerifiedTableSpecs.TryGetValue(detail,out var specs)) return false;
            var body=DrawingBounds.Projection(detail,reader.viewBorder);
            var indexBox=index==null?default:SectionLabelBox(index);
            if(!body.Valid || !frame.Contains(body,Rules.HoleTableSizeTolerance) ||
                index!=null && (!indexBox.Valid || !frame.Contains(indexBox,Rules.HoleTableSizeTolerance) ||
                    body.Intersects(indexBox,Rules.HoleTableSizeTolerance)))
                findings.Add("D130d 孔表附页的投影或索引净空不足，请核对附页排版。");
            CheckTableClearance(snapshot,new[]{detail},frame.Inset(Rules.CoordinateGap),
                reserved.Append(titleBox).Append(body).Append(indexBox),findings);
            if(!snapshot.LocalHoleTables.TryGetValue(detail,out var points)) return false;
            var home=reader.ReadGeometry(source,true,tableOnly:true);
            if(points.Length!=0)
            {
                var original=reader.ResolveTablePoints(home,points);
                var projected=reader.ResolveTablePoints(pg,points);
                var indices=Enumerable.Range(0,points.Length).Where(i=>original[i].HasValue && projected[i].HasValue &&
                    (plan==null || plan.Rims.Any(axis=>Rules.SameOpening(axis,original[i].Value.Axis)))).ToArray();
                if(indices.Length>0)
                {
                    var sourceRows=indices.Select(i=>original[i].Value).ToArray();
                    var detailRows=indices.Select(i=>projected[i].Value).ToArray();
                    if(!reader.LinkTableRows(home,sourceRows,TableRowProof(detailRows,specs),partial:true))
                        return RejectTable("首页孔口的模型投影未核实");
                }
                var missing=Enumerable.Range(0,points.Length).Where(i=>original[i]?.Entity==null ||
                    !home.TableSpecs.ContainsKey(original[i].Value.Entity)).ToArray();
                if(missing.Length!=0)
                {
                    findings.Add($"D130f 有 {missing.Length} 行未核实至首页孔口，坐标 "+
                        string.Join("、",missing.Select(i=>AtHole(points[i].X,points[i].Y)))+"，请核对。");
                    points=indices.Where(i=>home.TableSpecs.ContainsKey(original[i].Value.Entity)).Select(i=>points[i]).ToArray();
                }
            }
            snapshot.LocalHoleTables[source]=points;
            snapshot.VerifiedTableSpecs[source]=home.TableSpecs;
            snapshot.VerifiedTableRims[source]=new HashSet<object>(home.TableSpecs.Keys);
            snapshot.VerifiedCoordinates=detail;
            snapshot.VerifiedHoleSheet=detail;
            TraceTable($"D130f 已核实第 1 页 {source.GetName2()} ↔ 第 {order.Length} 页 {detail.GetName2()}，可承接 {points.Length} 孔的定位与规格");
            return true;
        }
        catch(Exception error) when(SheetReadError(error))
        {
            TraceTable("D130f 逐页核对未完成 "+error);
            return false;
        }
    }
}
