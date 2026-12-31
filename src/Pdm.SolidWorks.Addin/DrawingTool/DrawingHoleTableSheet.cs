using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private string[] originalSheets;
    private string sheetFormatCopy,sheetFormatPath;
    private Action requireActiveDraft;
    private bool holeSheetAttempted;
    private INote homeIndex;
    private DrawingBounds homeIndexBounds;
    internal Action NativeHoleTableStarted { get; set; }
    internal bool HasHoleSheet => TablePlans.Any(p=>p.AppendixView!=null);

    internal void PrepareHoleSheet(string[] sheets,string copy,string path,Action protect)
    {
        originalSheets=sheets;
        sheetFormatCopy=copy;
        sheetFormatPath=path;
        requireActiveDraft=protect;
    }

    private bool CanUseHoleSheet(bool spaceShort) =>
        audit==null && originalSheets!=null && sheetTableFrame.Valid && requireActiveDraft!=null &&
        Rules.CanAppendHoleSheet(originalSheets,spaceShort,holeSheetAttempted) && File.Exists(sheetFormatCopy);

    private static string[] SheetSequence(IDrawingDoc drawing) =>
        (drawing.GetSheetNames() as Array)?.OfType<string>().ToArray()??Array.Empty<string>();

    private static bool SheetReadError(Exception e)=> e is DrawingToolException ||
        e is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode);

    // 定排比预排多出尺寸、剖视等障碍。只允许撤本次所建表及其孔号，保留后来新增的所有其他标注。
    private bool MoveToHoleSheet(IView view,IHoleTable current,FaceTable plan,List<string> findings)
    {
        if(plan.GeneratedNotes==null) return false;
        var required=ExistingTableItems(view);
        required.ExceptWith(Pieces(current));
        required.ExceptWith(plan.GeneratedNotes);
        if(!DiscardNewTable(view,current,required)) return RejectTable("定排转附页前无法证明原表已安全撤回");
        resizedTables.Remove(plan.Name);
        using var reads=new HoleDefinitions();
        var g=ReadGeometry(view,true,tableOnly:true);
        var selected=SelectTablePoints(g,plan.Points);
        if(selected==null || selected.Any(h=>!plan.Edges.Contains(h.Entity))) return RejectTable("定排后孔口或基准变化");
        return CreateHoleSheet(g,plan,selected,findings);
    }

    private Anchor[] SelectTablePoints(ViewGeometry g,(double X,double Y)[] expected)
    {
        if(!(g.Scale>0) || expected.Length==0) return null;
        var zero=TableZero(g);
        var holes=InteriorCircles(g,null);
        var indices=Rules.MatchTableRows(holes.Select(h=>((h.X-zero.X)/g.Scale,(h.Y-zero.Y)/g.Scale)).ToArray(),expected);
        return indices.Length==expected.Length?indices.Select(i=>holes[i]).ToArray():null;
    }

    // 附页只取同一模型、配置和方向的真实孔口。不同投影中的 COM 边可能不是同一对象，
    // 以成对坐标、模型空间圆边、孔口方向、规格及终止共同核实，不按相同孔径猜测。
    private static bool SameTableSource(IView source,IView tableView) =>
        source!=tableView && !string.IsNullOrWhiteSpace(source.GetReferencedModelName()) &&
        string.Equals(source.GetReferencedModelName(),tableView.GetReferencedModelName(),StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrEmpty(source.ReferencedConfiguration) && source.ReferencedConfiguration==tableView.ReferencedConfiguration &&
        Rules.SameDrawingOrientation(source.ModelToViewTransform?.ArrayData as double[],tableView.ModelToViewTransform?.ArrayData as double[]);

    private static bool MatchesTableSource(FaceTable plan,IView view) =>
        !string.IsNullOrWhiteSpace(plan.Model) && string.Equals(plan.Model,view.GetReferencedModelName(),StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(plan.Configuration) && plan.Configuration==view.ReferencedConfiguration &&
        Rules.SameDrawingOrientation(plan.Matrix,view.ModelToViewTransform?.ArrayData as double[]);

    private static (double[] Axis,string Spec)[] TableRowProof(Anchor[] holes,Dictionary<object,string> specs) =>
        holes?.Select(h=>(h.Axis,h.Entity!=null && specs!=null && specs.TryGetValue(h.Entity,out var spec)?spec:null)).ToArray();

    private bool LinkTableRows(ViewGeometry home,Anchor[] primary,(double[] Axis,string Spec)[] copy)
    {
        if(copy==null || primary==null || primary.Length==0 || primary.Length!=copy.Length ||
            home.View.ModelToViewTransform?.ArrayData is not double[] matrix) return false;
        var cuts=VerifiedCounterbores(home);
        var probes=new Dictionary<IFace2,WallProbe>();
        var mapped=new Dictionary<object,string>();
        for(int i=0;i<primary.Length;i++)
        {
            stop.ThrowIfCancellationRequested();
            var h=primary[i];
            var (axis,text)=copy[i];
            var recess=EntryRecess(cuts,h);
            if(h.Entity==null || !Rules.SameOpening(h.Axis,axis) || EntryFace(home,h,recess,matrix)==null ||
                string.IsNullOrWhiteSpace(text) || !TableSpec(home,h,recess,text,probes) || mapped.ContainsKey(h.Entity))
                return false;
            mapped.Add(h.Entity,text);
        }
        home.TableSpecs=mapped;
        return true;
    }

    private bool CreateHoleSheet(ViewGeometry home,FaceTable plan,Anchor[] chosen,List<string> findings)
    {
        var drawing=(IDrawingDoc)document;
        if(!CanUseHoleSheet(true) || drawing.GetCurrentSheet() is not ISheet first ||
            first.GetName()!=originalSheets[0] || !Rules.OutputSheetsMatch(originalSheets,SheetSequence(drawing),false) ||
            first.GetProperties2() is not double[] p || p.Length<8 || !(p[2]>0 && p[3]>0)) return false;
        var source=home.View;
        var orientation=source.GetOrientationName();
        var rotation=source.Angle;
        if(string.IsNullOrWhiteSpace(orientation) && source.ReferencedDocument is IModelDoc2 model &&
            model.GetModelViewNames() is string[] names && plan.Matrix.Length>=9)
        {
            int index=StandardDirection(new[]{plan.Matrix[2],plan.Matrix[5],plan.Matrix[8]});
            if(index>=1 && index<names.Length) orientation=names[index];
        }
        if(string.IsNullOrWhiteSpace(orientation) || !File.Exists(plan.Model)) return RejectTable("附页模型或投影方向未核实");
        // 只保护原图页和源视图，不以名称决定删除对象。建页前后都要确认图纸仍是当前草稿。
        var originals=originalSheets.Select(n=>drawing.Sheet[n] as ISheet).ToArray();
        if(originals.Any(item=>item==null)) return RejectTable("未能保留原图页身份");
        var homeViews=SheetModelViews(drawing).ToArray();
        if(!homeViews.Contains(source)) return RejectTable("首页缺少原投影");
        var homeItems=ExistingTableItems(source);
        var sourceAxes=chosen.Select(h=>h.Axis).ToArray();
        var priorSpecs=home.TableSpecs;
        ISheet owned=null;
        holeSheetAttempted=true;
        var clock=Stopwatch.StartNew();
        double w=0,h=0;
        int size=first.GetSize(ref w,ref h);
        stop.ThrowIfCancellationRequested();
        requireActiveDraft();
        document.ClearSelection2(true);
        try
        {
            // 使用本批锁定的嵌入式图框副本，不能从磁盘取可能已被替换的同名图框。
            if(originalSheets.Length>1 && (!drawing.ActivateSheet(originalSheets.Last()) ||
                (drawing.GetCurrentSheet() as ISheet)?.GetName()!=originalSheets.Last()))
                throw new DrawingHoleTableFallback("无法核实原模板末页，取消追加");
            NativeHoleTableStarted?.Invoke();
            if(!drawing.NewSheet3(Rules.HoleTableSheetName,size,(int)swDwgTemplates_e.swDwgTemplateCustom,
                p[2],p[3],p[4]!=0,sheetFormatCopy,w,h,"") ||
                !Rules.OutputSheetsMatch(originalSheets,SheetSequence(drawing),true) ||
                drawing.GetCurrentSheet() is not ISheet sheet || sheet.GetName()!=Rules.HoleTableSheetName)
                throw new DrawingHoleTableFallback("无法核实新增的唯一孔表尾页");
            requireActiveDraft();
            owned=sheet;
            TraceTable($"D130f 已新增第 {originalSheets.Length+1} 页，开始核实孔位投影");
            sheet.SetTemplateName(sheetFormatPath);
            var header=(IView)drawing.GetFirstView();
            var notes=(header.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>().ToArray();
            var sheetTitle=DrawingSheetLayout.ReadTitleBlock(sheet,notes,w,h);
            var frame=DrawingSheetLayout.Frame(sheet,notes,w,h,header,out var reserved,findings);
            if(!frame.Valid) throw new DrawingHoleTableFallback("附页图框净空未核实");
            stop.ThrowIfCancellationRequested();
            if(DrawingSheetLayout.PlaceNativeView(document,()=>drawing.CreateDrawViewFromModelView3(
                plan.Model,orientation,frame.X,frame.Y,0)) is not IView view)
                throw new DrawingHoleTableFallback("附页的孔位投影创建失败");
            if(view.ReferencedConfiguration!=plan.Configuration) view.ReferencedConfiguration=plan.Configuration;
            if(Math.Abs(view.Angle-rotation)>1e-7) view.Angle=rotation;
            if(!Rules.SameSheetScale(sheet.GetProperties2() as double[],p[2],p[3])) sheet.SetScale(p[2],p[3],false,false);
            DrawingSheetLayout.LinkScale(view);
            DrawingEngine.ShowTangentEdges(view);
            sheet.CustomPropertyView=view.GetName2();
            document.EditRebuild3();
            if(!MatchesTableSource(plan,view) || !DrawingSheetLayout.HasLinkedScale(view) ||
                !Rules.SameSheetScale(sheet.GetProperties2() as double[],p[2],p[3]))
                throw new DrawingHoleTableFallback("附页投影与首页的模型、配置、方向或比例不符");
            var peer=new DrawingDimensioner(document,math,w,h,sheetTitle,stop:stop) { requireActiveDraft=requireActiveDraft };
            var area=frame.Inset(2*Rules.CoordinateGap);
            INote appendixIndex=null;
            peer.SetTableSpace(Array.Empty<IView>(),frame,reserved,Array.Empty<DrawingDimensionLabel>());
            if(!peer.PlaceSheetIndex(Rules.SourcePageIndex(plan.Name),ref appendixIndex,out var appendixIndexBounds))
                throw new DrawingHoleTableFallback("孔表页未能放置对应首页的索引");
            var blocks=reserved.Append(sheetTitle).Append(appendixIndexBounds).Where(b=>b.Valid).ToArray();
            var body=DrawingBounds.Projection(view,peer.viewBorder);
            if(!body.Valid || view.Position is not double[] center || center.Length<2 ||
                !FindSheetSlot(area,blocks,body.Width,body.Height,out var slot))
                throw new DrawingHoleTableFallback("附页没有可用的孔位视图位置");
            view.Position=new[]{center[0]+slot.Left-body.Left,center[1]+slot.Top-body.Top};
            document.EditRebuild3();
            requireActiveDraft();
            body=DrawingBounds.Projection(view,peer.viewBorder);
            if(!body.Valid || !area.Contains(body,Rules.HoleTableSizeTolerance) ||
                blocks.Any(b=>b.Intersects(body,0)) || !MatchesTableSource(plan,view))
                throw new DrawingHoleTableFallback("附页孔位视图净空或投影方向未核实");
            var pg=peer.ReadGeometry(view,true,tableOnly:true);
            var holes=peer.SelectTablePoints(pg,plan.Points);
            if(holes==null || !Rules.CorrespondingOpenings(sourceAxes,holes.Select(h=>h.Axis).ToArray()))
                throw new DrawingHoleTableFallback("附页逐孔坐标、入口圆或零点与原视图不一致");
            peer.SetTableSpace(new[]{view},frame,reserved.Append(appendixIndexBounds).ToArray(),Array.Empty<DrawingDimensionLabel>());
            var space=peer.InitialTableSpace();
            if(!space.Valid || !peer.InsertVerifiedTable(pg,holes,plan.Points,space,holeTemplate.Value,findings,onNewHoleSheet:true))
                throw new DrawingHoleTableFallback("附页孔表仍无法完整排入或逐孔核实，按 D132 处理");
            var proof=TableRowProof(holes,pg.TableSpecs);
            plan.AppendixDimensions=view.GetDisplayDimensionCount();
            plan.AppendixView=view.GetName2();
            if(peer.resizedTables.TryGetValue(plan.AppendixView,out var print)) resizedTables[plan.AppendixView]=print;
            ReturnToHomeSheet(drawing);
            var current=SheetModelViews(drawing).SingleOrDefault(v=>v.GetName2()==plan.Name);
            if(current==null || !Equals(current,source) || !MatchesTableSource(plan,current))
                throw new DrawingHoleTableFallback("切回首页后未核实孔表源投影");
            using(var definitions=new HoleDefinitions())
            {
                var currentHome=ReadGeometry(current,true,tableOnly:true);
                var currentHoles=SelectTablePoints(currentHome,plan.Points);
                if(!LinkTableRows(currentHome,currentHoles,proof) ||
                    !new HashSet<object>(chosen.Select(h=>h.Entity)).SetEquals(currentHome.TableSpecs.Keys))
                    throw new DrawingHoleTableFallback("切回首页后未核实原孔口、关联及规格");
                home.TableSpecs=currentHome.TableSpecs;
            }
            if(!PlaceHomeIndex())
                throw new DrawingHoleTableFallback("首页孔表索引未能安全落位");
            TraceTable($"D130f {plan.Name} → {plan.AppendixView} · 附页 {originalSheets.Length+1} · 核实 {holes.Length} 孔 · {clock.ElapsedMilliseconds} 毫秒");
            return true;
        }
        catch(Exception error) when(error is DrawingHoleTableFallback || SheetReadError(error))
        {
            TraceTable("D130f 附页未通过 · "+error.Message);
            requireActiveDraft();
            try
            {
                if(RemoveHomeIndex(drawing) && WithdrawHoleSheet(drawing,owned,originals,homeViews,source,homeItems))
                {
                    home.TableSpecs=priorSpecs;
                    if(plan.AppendixView!=null) resizedTables.Remove(plan.AppendixView);
                    plan.AppendixView=null;
                    plan.AppendixDimensions=0;
                    TraceTable($"D130f 已核实仅撤本次附页，首页保持原状 · {clock.ElapsedMilliseconds} 毫秒");
                    findings.Add("D130f 附页未通过核对，已保留首页，请复核孔位及规格。");
                    return false;
                }
            }
            catch(Exception ex) when(SheetReadError(ex))
            {
                TraceTable("D130f 附页撤回核实异常 "+ex.Message);
            }
            throw new DrawingHoleTableFallback("无法确认仅撤回本次新增的孔表页并保留原投影");
        }
    }

    private void ReturnToHomeSheet(IDrawingDoc drawing)
    {
        requireActiveDraft();
        document.ClearSelection2(true);
        if((drawing.GetCurrentSheet() as ISheet)?.GetName()!=originalSheets[0] &&
            (!drawing.ActivateSheet(originalSheets[0]) || (drawing.GetCurrentSheet() as ISheet)?.GetName()!=originalSheets[0]))
            throw new DrawingHoleTableFallback("新增孔表页后未能回到首页");
    }

    // 只在刚创建的草稿中回收尚未登记为有效表的尾页。绝不撤销命令、删除同名模板页或连带删除其他图页。
    private bool WithdrawHoleSheet(IDrawingDoc drawing,ISheet owned,ISheet[] originals,IView[] homeViews,
        IView source,HashSet<object> homeItems)
    {
        bool OriginalPages(bool appended)=>Rules.OutputSheetsMatch(originalSheets,SheetSequence(drawing),appended) &&
            originalSheets.Select((name,i)=>Equals(drawing.Sheet[name],originals[i])).All(ok=>ok);
        bool Home()=>Equals(drawing.GetCurrentSheet(),originals[0]) &&
            SheetModelViews(drawing).SequenceEqual(homeViews) && homeItems.SetEquals(ExistingTableItems(source));
        bool OwnPage()=>owned!=null && owned.GetName()==Rules.HoleTableSheetName &&
            Equals(drawing.Sheet[Rules.HoleTableSheetName],owned);
        requireActiveDraft();
        document.ClearSelection2(true);
        if(owned==null) return OriginalPages(false) && Home();
        if(!OriginalPages(true) || !OwnPage() || !drawing.ActivateSheet(originalSheets[0]) || !Home())
            return RejectTable("撤回前原页身份、顺序或源投影不一致");
        requireActiveDraft();
        document.ClearSelection2(true);
        try
        {
            var mgr=(ISelectionMgr)document.SelectionManager;
            bool OwnedSelection()
            {
                if(mgr.GetSelectedObjectCount2(-1)!=1 ||
                    mgr.GetSelectedObjectType3(1,-1)!=(int)swSelectType_e.swSelSHEETS) return false;
                var item=mgr.GetSelectedObject6(1,-1);
                if(item is IFeature f) item=f.GetSpecificFeature2();
                return Equals(item,owned);
            }
            if(!document.Extension.SelectByID2(Rules.HoleTableSheetName,"SHEET",0,0,0,false,0,null,0) ||
                !OwnedSelection()) return RejectTable("新增尾页未能唯一选中");
            requireActiveDraft();
            if(!OriginalPages(true) || !OwnPage() || !OwnedSelection())
                return RejectTable("所选对象与本次新增尾页不一致");
            if(!document.Extension.DeleteSelection2(0)) return RejectTable("原生撤回新增尾页未成功");
        }
        finally { document.ClearSelection2(true); }
        requireActiveDraft();
        if(!OriginalPages(false)) return RejectTable("撤回后原图页的数量、顺序或身份变化");
        if(!Equals(drawing.GetCurrentSheet(),originals[0]) && !drawing.ActivateSheet(originalSheets[0])) return false;
        return Home();
    }

    private static bool FindSheetSlot(DrawingBounds frame,DrawingBounds[] blocks,double width,double height,out DrawingBounds slot)
    {
        slot=FindSheetSlots(frame,blocks,width,height).FirstOrDefault();
        return slot.Valid;
    }

    private static IEnumerable<DrawingBounds> FindSheetSlots(DrawingBounds frame,DrawingBounds[] blocks,double width,
        double height,bool preferBottom=false)
    {
        const double eps=Rules.HoleTableSizeTolerance;
        var occupied=blocks.Where(b=>b.Valid).Select(b=>b.Inset(-Rules.CoordinateGap)).ToArray();
        var lefts=occupied.Select(b=>b.Right).Append(frame.Left).Append(frame.Right-width)
            .Where(x=>x>=frame.Left-eps && x+width<=frame.Right+eps)
            .Distinct().OrderBy(x=>x).ToArray();
        var tops=occupied.Select(b=>b.Bottom).Append(frame.Top).Append(frame.Bottom+height)
            .Where(y=>y<=frame.Top+eps && y-height>=frame.Bottom-eps).Distinct();
        foreach(var y in preferBottom?tops.OrderBy(y=>y):tops.OrderByDescending(y=>y))
        foreach(var x in lefts)
        {
            var box=new DrawingBounds(x,y-height,x+width,y);
            if(!box.Valid || occupied.Any(b=>b.Intersects(box,eps))) continue;
            yield return box;
        }
    }

    private bool PlaceHomeIndex()
    {
        requireActiveDraft();
        return PlaceSheetIndex(Rules.HolePageIndex(originalSheets.Length+1),ref homeIndex,out homeIndexBounds);
    }

    private static bool SheetOwnsNote(IDrawingDoc drawing,INote note) =>
        drawing.GetFirstView() is IView sheetView && sheetView.GetNotes() is object[] notes && notes.Contains(note);

    private bool RemoveHomeIndex(IDrawingDoc drawing)
    {
        if(homeIndex==null) return true;
        ReturnToHomeSheet(drawing);
        if(!SheetOwnsNote(drawing,homeIndex) || homeIndex.GetAnnotation() is not IAnnotation annotation)
            return RejectTable("首页索引归属未核实，不能撤回");
        try
        {
            var selection=(ISelectionMgr)document.SelectionManager;
            if(!annotation.Select3(false,null) || selection.GetSelectedObjectCount2(-1)!=1)
                return RejectTable("未能唯一选中新建的首页索引");
            var selected=selection.GetSelectedObject6(1,-1);
            if(!Equals(selected,annotation) && !Equals(selected,homeIndex)) return false;
            if(!document.Extension.DeleteSelection2(0) || SheetOwnsNote(drawing,homeIndex)) return false;
            homeIndex=null;
            homeIndexBounds=default;
            return true;
        }
        finally { document.ClearSelection2(true); }
    }

    // 页码索引是本次新图的原生图页注释，不写入模板。用实际文字范围求空位并回读。
    private bool PlaceSheetIndex(string text,ref INote note,out DrawingBounds extent)
    {
        stop.ThrowIfCancellationRequested();
        extent=default;
        var drawing=(IDrawingDoc)document;
        var canvas=document.ActiveView as IModelView;
        var resumeGraphics=canvas?.EnableGraphicsUpdate==false;
        document.ClearSelection2(true);
        try
        {
            if(resumeGraphics) canvas.EnableGraphicsUpdate=true;
            using var measure=DrawingBatchObservation.Measure("放置孔表图页索引");
            TraceTable("D130f 核对图页索引「"+text+"」");
            if(note==null)
            {
                if(drawing.IActiveDrawingView!=null)
                {
                    drawing.ActivateView("");
                    if(drawing.IActiveDrawingView!=null) return RejectTable("无法切到图页级注释「"+text+"」");
                }
                note=DrawingSheetLayout.PlaceNativeAnnotation(document,()=>document.InsertNote(text)) as INote;
            }
            if(note==null || note.GetAnnotation() is not IAnnotation a || note.GetText()!=text || !SheetOwnsNote(drawing,note))
                return RejectTable("未能核实图页索引文字或归属「"+text+"」");
            var bounds=SectionLabelBox(note);
            if(!bounds.Valid) { document.GraphicsRedraw2(); bounds=SectionLabelBox(note); }
            var blocks=tableObstacles.Concat(placedColumns).ToArray();
            bool Fits(DrawingBounds box)=>box.Valid && tableFrame.Contains(box,Rules.HoleTableSizeTolerance) &&
                !blocks.Any(b=>b.Intersects(box,Rules.HoleTableSizeTolerance));
            if(!bounds.Valid) return RejectTable("图页索引文字范围不可读「"+text+"」");
            if(Fits(bounds))
            {
                extent=bounds;
                return true;
            }
            foreach(var slot in FindSheetSlots(tableFrame,blocks,bounds.Width,bounds.Height,preferBottom:true).Take(4))
            {
                stop.ThrowIfCancellationRequested();
                if(a.GetPosition() is not double[] pos || pos.Length<2)
                    return RejectTable("图页索引原生锚点不可读「"+text+"」");
                if(!a.SetPosition2(pos[0]+slot.Left-bounds.Left,pos[1]+slot.Top-bounds.Top,0)) continue;
                var moved=SectionLabelBox(note);
                if(!Fits(moved))
                {
                    document.GraphicsRedraw2();
                    moved=SectionLabelBox(note);
                }
                if(!moved.Valid) return RejectTable("移动后图页索引范围不可读「"+text+"」");
                if(Fits(moved))
                {
                    extent=moved;
                    return true;
                }
                bounds=moved;
            }
            return RejectTable("没有可验证净空的图页索引位置「"+text+"」");
        }
        finally
        {
            document.ClearSelection2(true);
            if(resumeGraphics) canvas.EnableGraphicsUpdate=false;
        }
    }
}
