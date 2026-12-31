using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

// 已调用原生建表且不能证明草稿恢复原状时，立即退出当前标注流程。
internal sealed class DrawingHoleTableFallback : Exception
{
    internal DrawingHoleTableFallback(string message) : base(message) { }
}

internal sealed partial class DrawingDimensioner
{
    private Lazy<string> holeTemplate;
    private DrawingBounds[] tableObstacles;
    private DrawingBounds tableFrame;
    private static void TraceTable(string message) => PluginDiagnosticLog.Record("工程图孔表",message);

    internal void PrepareHoleTemplate(Func<string> resolve,DrawingBounds frame,DrawingBounds[] reserved)
    {
        holeTemplate=new Lazy<string>(resolve);
        sheetTableFrame=frame;
        sheetTableReserved=reserved;
    }

    // 原图只读时仅列出可核实的重复项。生成时也只处理该视图、同一真实孔口的普通标注。
    private IEnumerable<IDisplayDimension> RedundantTableDimensions(ViewGeometry g,Anchor[] holes,Anchor[] all,
        IEnumerable<LinearSpan> spans,IDisplayDimension[] dimensions,double x,double y)
    {
        if(holes.Length==0 || !(g.Scale>0)) yield break;
        var remaining=all.Where(h=>!TableContains(g,h)).ToArray();
        var body=g.Bounds.Inset(g.Border);
        var tolerance=Rules.StationTolerance*g.Scale;
        bool Shared(bool horizontal,double at)
        {
            if(Rules.DatumStation(at,horizontal?body.Left:body.Bottom,g.Scale) ||
                Rules.DatumStation(at,horizontal?body.Right:body.Top,g.Scale) ||
                remaining.Any(h=>Rules.DatumStation(Coordinate(h,horizontal),at,g.Scale))) return true;
            if(featureSpans.TryGetValue(g.View,out var features) && features.Any(r=>r.Horizontal==horizontal &&
                (Rules.DatumStation(r.Low,at,g.Scale) || Rules.DatumStation(r.High,at,g.Scale)))) return true;
            return g.MeasuredSlots!=null && g.MeasuredSlots.Any(slot=>
                Rules.DatumStation(Coordinate(SlotAnchor(slot.First),horizontal),at,g.Scale) ||
                Rules.DatumStation(Coordinate(SlotAnchor(slot.Second),horizontal),at,g.Scale));
        }
        foreach(var s in spans)
        {
            var origin=s.Horizontal?x:y;
            var at=Math.Abs(s.Start-origin)<=tolerance?s.End:s.Start;
            if(s.ChainAnchor!=null || s.Annotation.GetAttachedEntityCount3()!=2 || s.Annotation.IsDangling() ||
                !DatumHoleSpan(g,holes,s,s.Horizontal,origin)) continue;
            if(Shared(s.Horizontal,at)) continue;
            // DatumHoleSpan 已核对普通尺寸及独立控制。先按坐标缩小范围，避免逐孔重复读取同一原生尺寸。
            if(holes.Any(h=>Math.Abs(Coordinate(h,s.Horizontal)-at)<=tolerance &&
                Rules.TableReplacesStation(s.Start,s.End,origin,Coordinate(h,s.Horizontal),g.Scale,
                    HasHoleReference(s.Dimension,h,g),shared:false,controlled:false)))
                yield return s.Dimension;
        }

        var indexed=holes.Where(h=>h.Entity!=null).ToLookup(h=>h.Entity);
        foreach(var d in dimensions)
        {
            var kind=audit?.Kind(d)??g.SheetKind(d);
            var ordinate=kind is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension;
            var callout=audit?.Callout(d)??d.IsHoleCallout();
            if(!ordinate && !callout && kind!=swDimensionType_e.swDiameterDimension) continue;
            var a=audit==null?d.GetAnnotation() as IAnnotation:audit.Annotation(d);
            if(a==null || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (audit?.Dangling(a)??a.IsDangling()) || (audit?.Overridden(d)??d.GetOverride()) ||
                d.ShowParenthesis || d.IsLinked || !d.ShowDimensionValue) continue;
            var refs=audit?.Attached(a)??(a.GetAttachedEntities3() as object[]??Array.Empty<object>());
            var linked=refs.SelectMany(r=>indexed[r]).Take(2).ToArray();
            if(linked.Length!=1) continue;
            var h=linked[0];
            if(ordinate)
            {
                var horizontal=kind==swDimensionType_e.swHorOrdinateDimension;
                var zero=horizontal?x:y;
                var at=Coordinate(h,horizontal);
                if(!PlainLinearCandidate(d) || Shared(horizontal,at)) continue;
                var value=audit?.Value(d)??ReadValue(d);
                if(!Rules.StationMatches(at,zero,value,g.Scale) || Math.Abs(value)<=Rules.StationTolerance) continue;
                // 只有原点与真实站位都可确认时才撤非零成员，不能凭坐标值删共用零点或其他站位。
                if(audit!=null && audit.CheckedOrdinates.TryGetValue(d,out var proof))
                {
                    if(proof.Direction!=(int)kind || !Rules.TableReplacesStation(proof.Origin,proof.Target,
                        zero,at,g.Scale,true,false,false)) continue;
                }
                else
                {
                    if(refs.Length!=2 || g.View.ModelToViewTransform?.ArrayData is not double[] matrix ||
                        !refs.Any(r=>!Equals(r,h.Entity) && AttachedStation(r,matrix,horizontal?0:1,tolerance,g.Bounds)
                            is double origin && Rules.DatumStation(origin,zero,g.Scale))) continue;
                }
                yield return d;
                continue;
            }
            if(refs.Length!=1) continue;
            if(audit==null)
            {
                if(ProtectedDesignDimension(d) || d.GetDimension2(0)?.Tolerance?.Type!=(int)swTolType_e.swTolNONE) continue;
            }
            else if(audit.HasDisplayControl(d) || Rules.PreserveChainControl(audit.SelectionName(d))) continue;
            if(callout)
            {
                var text=Rules.NoteText(CheckedText(d));
                if(!g.TableSpecs.TryGetValue(h.Entity,out var spec) || string.IsNullOrWhiteSpace(text) ||
                    text!=Rules.NoteText(spec) || !Rules.HoleCountMatches(text,1) ||
                    Rules.FitEvidence(text) || Rules.IndependentHoleRequirement(text)) continue;
            }
            else if(!EquivalentValue(audit?.Value(d)??ReadValue(d),h.Diameter) ||
                (audit==null ? !PlainDiameter(d) : !Rules.PlainLinearForAudit(audit.SelectionName(d),
                    Rules.NoteText(CheckedText(d)).TrimStart('⌀','Φ','φ','∅').Trim()))) continue;
            yield return d;
        }
    }

    internal bool ArrangeSameSheetTables(IReadOnlyList<DrawingDimensionLabel> labels,
        DrawingBounds frame,DrawingBounds[] reserved,List<string> findings)
    {
        if(!HasFaceTables) return true;
        try { return PositionSheetTables(labels,frame,reserved,findings); }
        catch(Exception ex) when(ex is DrawingToolException ||
            ex is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode))
        {
            return RejectTable("孔表定排未能完成原生回读。"+ex.Message);
        }
    }

    private bool PositionSheetTables(IReadOnlyList<DrawingDimensionLabel> labels,
        DrawingBounds frame,DrawingBounds[] reserved,List<string> findings)
    {
        if(!frame.Valid) return RejectTable("定排时图框范围不可用");
        var views=SheetModelViews((IDrawingDoc)document).ToArray();
        SetTableSpace(views,frame,reserved,labels);
        // 先排占用行数最多的表，后续每表均保留上一表实际范围。
        foreach(var source in faceTables.OrderByDescending(p=>p.Value.Points.Length).Select(p=>p.Key))
        {
            stop.ThrowIfCancellationRequested();
            if(!views.Contains(source)) return RejectTable("孔表源视图丢失");
            var plan=faceTables[source];
            if(plan.AppendixView!=null) continue;
            if(source.GetDatumOriginCount()!=1 ||
                source.GetFirstDatumOrigin()?.Table is not IHoleTable current)
                return RejectTable("定排时原视图、孔表或原点失联");
            if(!PlaceColumns(current,source) && (!CanUseHoleSheet(insufficientTableSpace) ||
                !MoveToHoleSheet(source,current,plan,findings))) return false;
        }
        return !HasHoleSheet || PlaceHomeIndex();
    }

    private static bool RejectTable(string reason)
    {
        TraceTable("PG09 "+reason);
        return false;
    }

    // 仅在没有旧孔表原点的本次新视图中，用原生对象核实清理前后的一致性。
    private static HashSet<object> ExistingTableItems(IView view)
    {
        var items=new HashSet<object>((view.GetNotes() as object[] ?? Array.Empty<object>()));
        items.UnionWith(view.GetTableAnnotations() as object[] ?? Array.Empty<object>());
        items.UnionWith(Dimensions(view).Cast<object>());
        return items;
    }

    private bool DiscardNewTable(IView view,IHoleTable created,HashSet<object> before)
    {
        try
        {
            document.ClearSelection2(true);
            if(view.GetDatumOriginCount()==0) return created==null && before.SetEquals(ExistingTableItems(view));
            if(created==null || view.GetDatumOriginCount()!=1 ||
                !Equals(view.GetFirstDatumOrigin()?.Table,created)) return false;
            var pieces=Pieces(created);
            if(pieces.Length==0 || pieces.Any(t=>before.Contains(t) || t is not IHoleTableAnnotation a ||
                !Equals(a.HoleTable,created))) return false;
            var selection=(ISelectionMgr)document.SelectionManager;
            if(pieces[0].GetAnnotation() is not IAnnotation table || !table.Select3(false,null) ||
                selection.GetSelectedObjectCount2(-1)!=1) return false;
            var selected=selection.GetSelectedObject6(1,-1);
            if(!Equals(selected,table) && !Equals(selected,created) &&
                !pieces.Any(t=>Equals(t,selected))) return false;
            // 不连带删除子特征，不对用户原图使用撤销。拆栏未全撤或遗留孔号即放弃该稿。
            if(!document.Extension.DeleteSelection2(0)) return false;
            document.ClearSelection2(true);
            return view.GetDatumOriginCount()==0 && before.SetEquals(ExistingTableItems(view));
        }
        catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
        {
            TraceTable("PG09 清理新建孔表异常 "+error.Message);
            return false;
        }
        finally { document.ClearSelection2(true); }
    }

    private bool InsertVerifiedTable(ViewGeometry g,Anchor[] holes,(double X,double Y)[] tableHoles,
        DrawingBounds space,string templateFile,List<string> findings,FaceTable plan=null,bool onNewHoleSheet=false)
    {
        var b=g.Bounds.Inset(g.Border);
        var view=g.View;
        var bottom=g.Lines.Where(l=>l.Aligned(true) && Rules.DatumEdge(l.Start[1],l.End[1],b.Bottom,l.Length,g.Scale)).OrderByDescending(l=>l.Length).FirstOrDefault();
        var left=g.Lines.Where(l=>l.Aligned(false) && Rules.DatumEdge(l.Start[0],l.End[0],b.Left,l.Length,g.Scale)).OrderByDescending(l=>l.Length).FirstOrDefault();
        if((bottom.Entity==null || left.Entity==null) && DesignOrigin(g)?.Entity is not IVertex) return RejectTable("缺少孔表实体原点或两条基准边");
        var mgr=(ISelectionMgr)document.SelectionManager;
        document.ClearSelection2(true);
        var data=(SelectData)mgr.CreateSelectData();
        data.View=(View)view;
        bool Pick(object entity,int mark)
        {
            data.Mark=mark;
            return ((IEntity)entity).Select4(true,data);
        }
        // 仅选两条有向边时 SOLIDWORKS 可能将正轴指向板外，导致孔表坐标反号。
        var vertex=DesignOrigin(g)??CornerDatum(g);
        bool originPicked=vertex is Anchor point && point.Entity is IVertex && Pick(point.Entity,1);
        TraceTable(originPicked ? "实体顶点定位" : "左下两条外缘定位");
        var recesses=VerifiedCounterbores(g);
        if((!originPicked && (DesignOrigin(g).HasValue || !Pick(bottom.Entity,4) || !Pick(left.Entity,8))) ||
            !holes.All(c=>Pick(EntryRecess(recesses,c)?.Mouth.Entity??c.Entity,2)) ||
            mgr.GetSelectedObjectCount2(2)!=holes.Length)
            throw new DrawingToolException("孔表基准或孔边未能完整关联，请核对原生视图。");
        if(view.GetDatumOriginCount()!=0) return RejectTable("该视图已存在原点，保留原表");
        var before=ExistingTableItems(view);
        var firstColumn=placedColumns.Count;
        IHoleTable created=null;
        try
        {
            if(CreateAndRead())
            {
                if(plan!=null)
                    plan.GeneratedNotes=new HashSet<object>((view.GetNotes() as object[]??Array.Empty<object>()).Except(before));
                return true;
            }
        }
        catch(Exception error) when(error is DrawingToolException ||
            error is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode))
        {
            TraceTable("PG09 原生建表或读取异常 "+error.Message);
        }
        stop.ThrowIfCancellationRequested();
        // 附页尚未交付给首页，优先按页身份整体撤回，不在分栏上反复执行删除。
        if(onNewHoleSheet) return RejectTable("新增孔表页未通过核实，转入附页撤回");
        bool restored;
        try { restored=DiscardNewTable(view,created,before); }
        catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
        {
            TraceTable("PG09 撤回后未能核实原对象 "+error.Message);
            restored=false;
        }
        if(!restored) throw new DrawingHoleTableFallback("未能证明本次表格、原点和孔号已安全撤回");
        resizedTables.Remove(view.GetName2());
        placedColumns.RemoveRange(firstColumn,placedColumns.Count-firstColumn);
        TraceTable("PG09 已核实原视图的孔表、孔号及尺寸恢复。");
        return false;

        bool CreateAndRead()
        {
            NativeHoleTableStarted?.Invoke();
            TraceTable($"D130 开始原生建表 · {view.GetName2()} · {holes.Length} 孔");
            var obj=DrawingSheetLayout.PlaceNativeAnnotation(document,()=>view.InsertHoleTable3(false,space.Left,space.Top,1,"1",templateFile,
                (int)swHoleTableTagOrder_e.swHoleTableTagOrder_XY,(int)swHoleTableTagStyle_e.swHoleTable_NumericTags,null));
            if(obj is not ITableAnnotation table || obj is not IHoleTableAnnotation ht)
                throw new DrawingToolException("无法建立原生孔表，请核对孔表模板。");
            var native=created=(IHoleTable)ht.HoleTable;
            // SW33 只在 InsertHoleTable3 返回的新表上调整 X、Y，不改文档、模板或合号方式。
            bool combined=native.CombineTags;
            TraceTable($"新建孔位 {holes.Length} · 可见行/总行 {table.RowCount}/{table.TotalRowCount} · 模板合号 {combined}");
            bool refresh=false;
            if(native.DatumOrigin is not IDatumOrigin axes || axes.GetAxisPoints2() is not double[] tips)
                return RejectTable("新建孔表原点或坐标轴不可读");
            if(!Rules.VerifiedTableAxes(tips))
            {
                if(Rules.PositiveTableAxes(tips) is not double[] corrected || !axes.SetAxisPoints(corrected))
                    return RejectTable("新建孔表坐标轴校准失败");
                refresh=true;
                TraceTable("校准孔表箭头 · "+string.Join(",",tips)+" → "+string.Join(",",corrected));
            }
            if(table.ColumnCount<4 || table.Anchored || table.GetAnnotation() is not IAnnotation)
                return RejectTable($"原生孔表列数 {table.ColumnCount}，锚定 {table.Anchored}，请核实表格与定位");
            var digits=native.GetHoleLocationPrecision();
            var target=Rules.NewTableDigits(digits,tableHoles);
            if(digits<target)
            {
                stop.ThrowIfCancellationRequested();
                var applied=native.SetHoleLocationPrecision(false,target);
                var actual=native.GetHoleLocationPrecision();
                TraceTable($"NU09 新建孔表坐标精度 {digits} 位，申请 {target} 位，回读 {actual} 位，设置成功 {applied}");
                if(!applied || actual<target || native.GetHoleLocationUseDocPrecision())
                    return RejectTable("新建孔表独立坐标精度未能生效");
                refresh=true;
            }
            // 先确定精度再按实绘列宽、行高分栏。复开和历史图只执行后面的只读检查。
            bool RefreshCoordinates(bool full)
            {
                stop.ThrowIfCancellationRequested();
                requireActiveDraft?.Invoke();
                TraceTable("D130g 开始刷新新孔表原点和坐标");
                using(DrawingBatchObservation.Measure("刷新新孔表原点和坐标"))
                {
                    if(full) document.ForceRebuild3(false);
                    else document.EditRebuild3();
                }
                requireActiveDraft?.Invoke();
                if(view.GetDatumOriginCount()!=1 || view.GetFirstDatumOrigin() is not IDatumOrigin refreshed ||
                    refreshed.Table is not IHoleTable current)
                    return RejectTable("刷新后孔表原点、坐标轴或原生表未核实");
                // 只接受本次创建的表。若原生对象被换掉，由清理路径核实归属。
                if(!Equals(created,current)) return RejectTable("刷新后不能确认仍为本次新建的孔表");
                native=current;
                return true;
            }
            if(refresh && !RefreshCoordinates(false)) return false;
            var initial=CaptureHoleRows(native,new HoleRows(Pieces(native)),"分栏前");
            bool CoordinatesAgree(Dictionary<string,(double X,double Y)> captured)
            {
                var rows=captured.Values.ToArray();
                var matches=Rules.MatchTableRows(tableHoles,rows);
                var readingDigits=native.GetHoleLocationPrecision();
                return matches.Length==tableHoles.Length && readingDigits>=target &&
                    Rules.VerifiedTableAxes(native.DatumOrigin?.GetAxisPoints2() as double[]) &&
                    rows.Select((xy,i)=>(Shown:xy,Expected:tableHoles[matches[i]])).All(pair=>
                        Rules.TableCoordinateMatches(pair.Expected.X,pair.Shown.X,readingDigits) &&
                        Rules.TableCoordinateMatches(pair.Expected.Y,pair.Shown.Y,readingDigits));
            }
            if(!CoordinatesAgree(initial))
            {
                if(!refresh || !RefreshCoordinates(true))
                    return RejectTable("排版前实际坐标与模型孔位不符，已跳过行列调整");
                initial=CaptureHoleRows(native,new HoleRows(Pieces(native)),"重建后分栏前");
                if(!CoordinatesAgree(initial)) return RejectTable("重建后实际坐标仍与模型孔位不符");
            }
            if(!PlaceColumns(native,view)) return false;
            var layout=new HoleRows(Pieces(native));
            var printed=CaptureHoleRows(native,layout,"分栏后");
            foreach(var key in initial.Keys.Union(printed.Keys))
            {
                if(!initial.TryGetValue(key,out var oldPoint)) TraceTable($"D130g 分栏后新增孔号「{key}」");
                else if(!printed.TryGetValue(key,out var now)) TraceTable($"D130g 分栏后未匹配孔号「{key}」 原坐标 {AtHole(oldPoint.X,oldPoint.Y)}");
                else if(oldPoint!=now) TraceTable($"D130g 孔号「{key}」坐标 {AtHole(oldPoint.X,oldPoint.Y)} → {AtHole(now.X,now.Y)}");
            }
            ClearTagRims(g,holes,printed,native,before);
            return ReviewTable(view,native,tableHoles,findings,geometry:g);
        }
    }

    // 原生孔表按最小孔径放孔号。沉孔和密集相邻孔还要给最外层孔口留空。
    private void ClearTagRims(ViewGeometry view,Anchor[] holes,Dictionary<string,(double X,double Y)> printed,
        IHoleTable native,HashSet<object> before)
    {
        var box=view.Bounds.Inset(view.Border);
        var zero=TableZero(view);
        var rings=holes.Select(h=>(h.X,h.Y,R:view.Circles.Where(c=>SameCenter(c,h)).Max(c=>c.Diameter)*view.Scale*.5)).ToArray();
        var tags=new Dictionary<string,(double X,double Y,double R)>();
        var positions=rings.Select(r=>((r.X-zero.X)/view.Scale,(r.Y-zero.Y)/view.Scale)).ToArray();
        foreach(var entry in printed)
        {
            var index=Rules.MatchTableRows(positions,new[]{entry.Value});
            if(index.Length==1 && rings[index[0]].R>0) tags.Add(entry.Key,rings[index[0]]);
            else TraceTable($"D130g 孔号「{entry.Key}」坐标 {AtHole(entry.Value.X,entry.Value.Y)} 未能唯一对应可见孔口");
        }
        var items=new List<(IAnnotation Tag,DrawingBounds Text,double X,double Y,double R)>();
        var notes=(view.View.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>()
            .Where(n=>!before.Contains(n)).ToLookup(n=>TagKey(n.GetText()),StringComparer.Ordinal);
        foreach(var entry in tags)
        {
            var key=entry.Key;
            var h=entry.Value;
            var found=notes[key].ToArray();
            string reason;
            if(found.Length!=1) reason=$"本次新建的同号标记有 {found.Length} 个";
            else if(found[0].GetAnnotation() is not IAnnotation tag || tag.IsDangling()) reason="标记未关联";
            else if(tag.GetPosition() is not double[] p || p.Length<2 || !FinitePoint(p)) reason="位置不可读";
            else
            {
                items.Add((tag,new DrawingBounds(p[0],p[1]-.0035,p[0]+.0018*key.Length,p[1]),h.X,h.Y,h.R));
                continue;
            }
            TraceTable($"D130g 孔号「{key}」{AtHole(printed[key].X,printed[key].Y)} 不参与避让，{reason}");
        }
        static bool FinitePoint(double[] p)=>!double.IsNaN(p[0]) && !double.IsNaN(p[1]) &&
            !double.IsInfinity(p[0]) && !double.IsInfinity(p[1]);
        var areas=items.Select(i=>i.Text).ToArray();
        int moved=0,attempted=0;
        // 仅合并孔号调整触发的图形更新。原生调用仍在所属 STA 串行，异常时也恢复原状态。
        bool batch=false;
        try
        {
            for(int i=0;i<items.Count;i++) MoveTag(i);
        }
        finally { if(batch) native.EnableUpdate=true; }
        TraceTable($"D130g 表内唯一孔号 {printed.Count} · 已匹配孔口 {tags.Count} · 可定位标记 {items.Count} · 避让孔边 {moved}/{attempted} · 合并更新 {batch}");

        void MoveTag(int i)
        {
            var item=items[i];
            bool Free(DrawingBounds zone) => box.Contains(zone,0) &&
                !areas.Where((_,j)=>j!=i).Any(z=>z.Intersects(zone,0)) &&
                !rings.Any(r=>Rules.TagTouchesRim(zone.Left,zone.Bottom,zone.Right,zone.Top,r.X,r.Y,r.R));
            if(Free(item.Text)) return;
            var w=item.Text.Width;
            var h=item.Text.Height;
            var space=item.R+.001;
            var options=new[]{(item.X+space,item.Y+h*.5),(item.X-space-w,item.Y+h*.5),
                (item.X-w*.5,item.Y+space+h),(item.X-w*.5,item.Y-space)};
            foreach(var (x,y) in options)
            {
                var area=new DrawingBounds(x,y-h,x+w,y);
                if(!Free(area)) continue;
                if(attempted++==0 && native.EnableUpdate)
                {
                    batch=true;
                    native.EnableUpdate=false;
                }
                if(item.Tag.SetPosition2(x,y,0)) { areas[i]=area; moved++; }
                break;
            }
        }
    }

    private static bool ReadXY(ITableAnnotation table,int row,out double x,out double y,string[,] checkedText=null)
    {
        bool Parse(int col,out double value) => double.TryParse((checkedText?[row,col]??table.get_DisplayedText2(row,col,false))?.Replace(',','.'),
            NumberStyles.Float,CultureInfo.InvariantCulture,out value);
        var valid=Parse(1,out x) & Parse(2,out y);
        x*=.001;
        y*=.001;
        return valid;
    }

    private static double TableWidth(ITableAnnotation t) => Enumerable.Range(0,t.ColumnCount)
        .Where(c=>!t.get_ColumnHidden(c)).Sum(c=>t.GetColumnWidth(c));

    private static ITableAnnotation[] Pieces(IHoleTable native) =>
        (native.GetTableAnnotations() as object[] ?? Array.Empty<object>()).OfType<ITableAnnotation>().ToArray();

    private bool ReviewTable(IView view,IHoleTable native,(double X,double Y)[] expected,List<string> findings,
        bool allowSubset=false,DrawingReadback output=null,ViewGeometry geometry=null)
    {
        var pageProof=output??audit;
        var layers=pageProof?.Layers??new DrawingPrintLayers(document);
        bool Printable(IAnnotation a)=>a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
            (pageProof?.OnPaper(a)??layers.Read(a.Layer).Usable);
        var result=new List<(double X,double Y)>();
        var seen=new HashSet<string>();
        var parts=Pieces(native);
        if(parts.Length==0 || !native.HoleTagsVisible) return RejectTable("没有可读取的表格分栏或孔号不可见");
        if(!view.GetVisible() || parts.Any(t=>t.GetAnnotation() is not IAnnotation item || !Printable(item)))
        {
            findings.Add(view.GetName2()+" · LY15 孔表或分栏未核实为可见且可打印，不能替代孔位尺寸。");
            return RejectTable(view.GetName2()+" · LY15 视图或孔表分栏不满足可打印条件");
        }
        HoleRows layout;
        try { layout=new HoleRows(parts); }
        catch(DrawingToolException ex) { return RejectTable(view.GetName2()+" · "+ex.Message); }
        var ranges=new List<(int,int)>();
        var boxes=new List<DrawingBounds>();
        var body=DrawingBounds.Projection(view,viewBorder);
        var rows=layout.Count;
        var total=parts[0].TotalRowCount;
        TraceTable($"复核孔位 {expected.Length} · 可见行/总行 {rows}/{total} · 分栏 {parts.Length} · 合号 {native.CombineTags}");
        var combinedSize=native.CombineSameSize;
        if(!TablePrintValid(view,layout,combinedSize,findings,out var checkedText)) return false;
        var entries=new List<(string Tag,string Specification)>();
        string spec=null;
        var heights=new double[rows+1];
        bool FailRow(int i,string detail)=>RejectTable($"{view.GetName2()} · {detail} · "+RowEvidence(native,layout,i,checkedText));
        for(int i=0;i<rows;i++)
        {
            stop.ThrowIfCancellationRequested();
            var physical=layout.Physical(i);
            var height=layout.Owners[i].GetRowHeight(physical);
            if(!Rules.Positive(height)) return RejectTable($"数据行 {i} 原生行高无效");
            heights[i+1]=heights[i]+height;
            if(i==0) continue;
            var tag=TagKey(layout.Cell(i,layout.Tag,checkedText));
            var description=layout.Cell(i,layout.Size,checkedText);
            if(string.IsNullOrWhiteSpace(tag)) return FailRow(i,"孔号为空");
            if(!seen.Add(tag)) return FailRow(i,"表内孔号重复");
            if(!ParseCoordinate(layout.Cell(i,layout.X,checkedText),out var x)) return FailRow(i,"X 坐标不可读");
            if(!ParseCoordinate(layout.Cell(i,layout.Y,checkedText),out var y)) return FailRow(i,"Y 坐标不可读");
            if((!combinedSize || i==1) && string.IsNullOrWhiteSpace(description)) return FailRow(i,"规格为空");
            if(!string.IsNullOrEmpty(description)) spec=description.Replace(',','.');
            entries.Add((tag,spec));
            result.Add((x,y));
        }
        var matches=Rules.MatchTableRows(expected,result.ToArray());
        if(matches.Length!=result.Count || !allowSubset && matches.Length!=expected.Length)
        {
            var used=new HashSet<int>();
            for(int i=0;i<result.Count;i++)
            {
                var single=Rules.MatchTableRows(expected,new[]{result[i]});
                if(single.Length!=1) return FailRow(i+1,"坐标没有唯一对应的模型孔位");
                if(!used.Add(single[0])) return FailRow(i+1,"同一孔位被重复占用");
            }
            var missing=expected.Where((_,i)=>!used.Contains(i)).Select(p=>AtHole(p.X,p.Y));
            return RejectTable($"坐标对不完整，候选 {expected.Length}，实绘 {result.Count}，缺 {string.Join("、",missing)}");
        }
        if(allowSubset)
        {
            var available=expected;
            expected=matches.Select(i=>available[i]).ToArray();
        }
        var digits=native.GetHoleLocationPrecision();
        var required=Rules.RequiredTableDigits(expected);
        if(digits<required) return RejectTable($"孔表回读精度 {digits} 位，实际孔位要求至少 {required} 位");
        // 对照表格顺序而非选孔顺序，排除精度设置已生效但单元格仍显示旧值的情况。
        for(int i=0;i<result.Count;i++)
        {
            var model=expected[allowSubset?i:matches[i]];
            if(!Rules.TableCoordinateMatches(model.X,result[i].X,digits) ||
                !Rules.TableCoordinateMatches(model.Y,result[i].Y,digits))
                return FailRow(i+1,$"实显坐标与模型 {AtHole(model.X,model.Y)} 不符，精度 {digits} 位");
        }
        var notes=(view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>()
            .Select(n=>(Note:n,Key:TagKey(n.GetText()))).Where(n=>Rules.CoordinateTag(n.Key,seen)).ToArray();
        var byTag=notes.Where(n=>n.Note.GetAnnotation() is IAnnotation a && Printable(a) && !a.IsDangling())
            .ToLookup(n=>n.Key,n=>n.Note,StringComparer.Ordinal);
        var numbered=byTag.Where(group=>Rules.CoordinateTag(group.Key,seen))
            .SelectMany(group=>group.Select(_=>group.Key)).ToArray();
        var complete=Rules.CompleteCoordinateInventory(expected.Length,rows,total,seen,numbered);
        TraceTable($"D130g {view.GetName2()} · 表内 {seen.Count} · 视图候选 {notes.Length} · 可打印且关联 {numbered.Length} · 唯一 {byTag.Count}");
        if(!complete)
        {
            for(int i=0;i<entries.Count;i++)
            {
                var tag=entries[i].Tag;
                var count=byTag[tag].Count();
                if(count==1) continue;
                var raw=notes.Where(n=>n.Key==tag).ToArray();
                var reasons=raw.Select(n=>n.Note.GetAnnotation() is not IAnnotation a?"无注解":
                    a.IsDangling()?"失联":!Printable(a)?"隐藏或不可打印":"有效");
                TraceTable($"PG09 视图同号 {raw.Length} · 可打印且关联 {count} · {string.Join("、",reasons)} · "+RowEvidence(native,layout,i+1,checkedText));
            }
            return RejectTable($"孔号清单不一致，表内 {seen.Count}，可用 {numbered.Length}，仅视图「{string.Join(",",numbered.Except(seen))}」");
        }
        var verifiedRims=new HashSet<object>();
        var specs=new Dictionary<object,string>();
        if(complete && geometry!=null)
        {
            var bound=geometry.Bounds.Inset(geometry.Border);
            var openings=InteriorCircles(geometry,null);
            var zero=TableZero(geometry);
            var order=Rules.MatchTableRows(openings.Select(h=>((h.X-zero.X)/geometry.Scale,
                (h.Y-zero.Y)/geometry.Scale)).ToArray(),result.ToArray());
            if(order.Length!=entries.Count) return RejectTable($"可见孔口与表内行未能一一对应，孔口 {openings.Length}，表内 {entries.Count}");
            if(!bound.Valid) return RejectTable("投影边界不可核实");
            if(native.DatumOrigin==null || native.DatumOrigin.GetAxisPoints2() is not double[] axis || !Rules.VerifiedTableAxes(axis))
                return RejectTable("孔表原点或两轴正方向未核实");
            var cuts=VerifiedCounterbores(geometry);
            var probes=new Dictionary<IFace2,WallProbe>();
            var projection=view.ModelToViewTransform?.ArrayData as double[];
            for(int i=0;i<entries.Count;i++)
            {
                stop.ThrowIfCancellationRequested();
                var row=entries[i];
                var hole=openings[order[i]];
                var annotation=byTag[row.Tag].SingleOrDefault()?.GetAnnotation() as IAnnotation;
                var refs=annotation==null?Array.Empty<object>():pageProof?.Attached(annotation)??
                    (annotation.GetAttachedEntities3() as object[]??Array.Empty<object>());
                var cut=EntryRecess(cuts,hole);
                var entityMatch=hole.Entity is IEdge && (refs.Contains(hole.Entity) ||
                    geometry.OpeningFor(hole).Wall is IFace2 wall && refs.Contains(wall) ||
                    cut is Counterbore recess && (refs.Contains(recess.Mouth.Entity) ||
                    recess.MouthWall!=null && refs.Contains(recess.MouthWall)));
                var specMatch=EntryFace(geometry,hole,cut,projection)!=null &&
                    !string.IsNullOrWhiteSpace(row.Specification) && TableSpec(geometry,hole,cut,row.Specification,probes);
                if(!entityMatch || !specMatch || !verifiedRims.Add(hole.Entity))
                {
                    TraceTable($"PG09 实体关联 {entityMatch}，规格与终止 {specMatch}，附件数 {refs.Length}，孔口已占用 {verifiedRims.Contains(hole.Entity)} · "+RowEvidence(native,layout,i+1,checkedText));
                    findings.Add(view.GetName2()+" · PG09 孔表第 "+(i+1)+" 行「"+row.Tag+
                        "」未能逐项核实孔口实体、规格、配合或深度，保留原生定位。");
                    return false;
                }
                specs[hole.Entity]=row.Specification;
            }
        }
        else if(geometry==null) return RejectTable("未取得孔表实体几何");
        foreach(var t in parts)
        {
            var (start,end)=layout.Range(t,parts.Length);
            if(start<1 || end<start || end>=rows || t.GetAnnotation() is not IAnnotation a ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || a.GetPosition() is not double[] pos ||
                pos.Length<2) return RejectTable($"分栏 {start}..{end} 的行段、可见性或锚点未核实");
            var height=heights[end+1]-heights[Math.Max(start,1)]+heights[1];
            var width=TableWidth(t);
            var area=ColumnBounds(t,a,width,height);
            TraceTable($"行 {start}..{end} 范围 {area.Left:F4},{area.Bottom:F4},{area.Right:F4},{area.Top:F4}");
            if(!area.Valid || !page.Contains(area,0) || body.Intersects(area,0) || title.Valid && title.Intersects(area,0) ||
                boxes.Any(box=>box.Inset(-Rules.CoordinateGap).Intersects(area,Rules.HoleTableSizeTolerance)))
            {
                findings.Add("孔位坐标 · 表格与图框、视图或其他分栏冲突，请调整表格位置。");
                return RejectTable($"行 {start}..{end} 与图框、视图或其他分栏冲突");
            }
            if(tableObstacles!=null && (body.Intersects(area,0) || !tableFrame.Contains(area,1e-7) ||
                tableObstacles.Any(o=>o.Intersects(area,1e-7)))) return RejectTable($"行 {start}..{end} 超出排版范围或净空不足");
            boxes.Add(area);
            ranges.Add((start,end));
        }
        bool ok=complete && Rules.CoversRows(expected.Length,ranges.ToArray());
        if(ok && geometry!=null) geometry.TableSpecs=specs;
        if(ok && pageProof!=null)
        {
            pageProof.VerifiedTableRims[view]=verifiedRims;
            pageProof.VerifiedTableSpecs[view]=specs;
            pageProof.HoleTableAreas[view]=boxes.ToArray();
        }
        if(ok && allowSubset && audit!=null && audit.LegacyCoordinatePage(view))
        {
            audit.VerifiedCoordinates=view;
            audit.CheckedPairs=expected;
        }
        if(ok && allowSubset && audit!=null) audit.LocalHoleTables[view]=expected;
        TraceTable($"坐标 {expected.Length}/{result.Count} 成对核对 {ok} 标签 {native.HoleTagsVisible} 分栏 {parts.Length} 比例 {view.ScaleDecimal}");
        if(!ok)
        {
            TraceTable($"PG09 实绘孔号匹配 {complete}，行段完整 {Rules.CoversRows(expected.Length,ranges.ToArray())}");
            // 只用本次读取的坐标定位偏差，严禁放宽验证或自动平移表格数据。
            string FormatRows(IEnumerable<(double X,double Y)> points) =>
                string.Join(" | ",points.OrderBy(p=>p.X).ThenBy(p=>p.Y)
                    .Select(p=>FormattableString.Invariant($"{p.X*1000:F5},{p.Y*1000:F5}")));
            TraceTable("主图坐标 "+FormatRows(expected));
            TraceTable("回读坐标 "+FormatRows(result));
        }
        return ok;
    }

    // 同批只读核对只复用相同模型、配置、方向的主图投影。未能核实则回到附页独立读取。
    private bool VerifiedTableFor(ViewGeometry main,Anchor[] holes,List<string> findings)
    {
        if(holes.Length==0 || main.Scale<=0 || audit==null) return false;
        if(audit.LocalHoleTables.TryGetValue(main.View,out var local) || main.View.GetDatumOriginCount()>0)
        {
            var zero=TableZero(main);
            var points=holes.Select(h=>((h.X-zero.X)/main.Scale,(h.Y-zero.Y)/main.Scale)).ToArray();
            if(local==null)
            {
                if(main.View.GetDatumOriginCount()!=1 || main.View.GetFirstDatumOrigin()?.Table is not IHoleTable table ||
                    !ReviewTable(main.View,table,points,findings,true,geometry:main))
                {
                    findings.Add(main.View.GetName2()+" · PG09 未能核实同页孔表、孔号和实际孔口，请检查定位。");
                    return false;
                }
                local=audit.LocalHoleTables[main.View];
            }
            var indices=Rules.MatchTableRows(points,local);
            if(indices.Length!=local.Length) return false;
            if(!audit.VerifiedTableRims.TryGetValue(main.View,out var boundRims) ||
                indices.Any(i=>!boundRims.Contains(holes[i].Entity))) return false;
            main.CheckedTableHoles=indices.Select(i=>holes[i]).ToArray();
            if(audit.VerifiedTableSpecs.TryGetValue(main.View,out var descriptions)) main.TableSpecs=descriptions;
            return indices.Length==holes.Length;
        }
        if(audit.Pages.Length<2) return false;
        var pageViews=audit.Pages.FirstOrDefault(p=>p.Length==2 && (p[0] as IView)?.GetName2()==Rules.HoleSheetName);
        if(pageViews?[1] is not IView v || v==main.View || main.Scale<=0 ||
            string.IsNullOrWhiteSpace(main.View.GetReferencedModelName()) ||
            !string.Equals(v.GetReferencedModelName(),main.View.GetReferencedModelName(),StringComparison.OrdinalIgnoreCase) ||
            v.ReferencedConfiguration!=main.View.ReferencedConfiguration ||
            string.IsNullOrEmpty(v.GetOrientationName()) || v.GetOrientationName()!=main.View.GetOrientationName() ||
            !Rules.SameDrawingOrientation(v.ModelToViewTransform?.ArrayData as double[],
                main.View.ModelToViewTransform?.ArrayData as double[])) return false;
        var b=main.Bounds.Inset(main.Border);
        var pairs=holes.Select(h=>((h.X-b.Left)/main.Scale,(h.Y-b.Bottom)/main.Scale)).ToArray();
        if(audit.VerifiedCoordinates!=v || audit.CheckedPairs==null)
        {
            if(v.GetDatumOriginCount()>0)
            {
                if(!CheckTable(v,findings)) return false;
            }
            else
            {
                if(!CheckOrdinatePage(v,audit,pairs)) return false;
                audit.VerifiedCoordinates=v;
                audit.CheckedPairs=pairs;
            }
        }
        if(audit.CheckedPairs==null) return false;
        var covered=Rules.MatchTableRows(pairs,audit.CheckedPairs);
        if(covered.Length==0 || !audit.VerifiedTableRims.TryGetValue(v,out var pageRims) ||
            covered.Any(i=>!pageRims.Contains(holes[i].Entity))) return false;
        main.CheckedTableHoles=covered.Select(i=>holes[i]).ToArray();
        // 旧有整表逻辑只允许用于真正的全覆盖。局部表逐孔计入，表外继续独立审查。
        return covered.Length==holes.Length;
    }

    private sealed partial class ViewGeometry
    {
        internal Dictionary<object,string> TableSpecs=new();
        internal Anchor[] CheckedTableHoles=Array.Empty<Anchor>();
        internal bool InCheckedTable(Anchor p)=>p.Entity!=null && CheckedTableHoles.Any(h=>
            Equals(h.Entity,p.Entity) && EquivalentValue(h.Diameter,p.Diameter) &&
            Math.Abs(h.X-p.X)<=Rules.StationTolerance*Scale && Math.Abs(h.Y-p.Y)<=Rules.StationTolerance*Scale);
    }

    internal bool CheckTable(IView view,List<string> findings,(double X,double Y)[] expected=null,DrawingReadback output=null)
    {
        using var reads=new HoleDefinitions();
        return CheckTableGeometry(ReadGeometry(view,true,tableOnly:true),findings,expected,output);
    }

    private bool CheckTableGeometry(ViewGeometry g,List<string> findings,(double X,double Y)[] expected,DrawingReadback output)
    {
        var view=g.View;
        if(!(g.Scale>0) || view.GetFirstDatumOrigin()?.Table is not IHoleTable table) return false;
        designatedOrigins.Remove(view);
        var zero=TableZero(g);
        var available=InteriorCircles(g,null).Select(h=>((h.X-zero.X)/g.Scale,(h.Y-zero.Y)/g.Scale)).ToArray();
        if(expected!=null && Rules.MatchTableRows(available,expected).Length!=expected.Length) return false;
        return ReviewTable(view,table,expected??available,findings,allowSubset:expected==null,output:output,geometry:g);
    }

    private bool CheckOrdinatePage(IView view,DrawingReadback snapshot,(double X,double Y)[] expected)
    {
        var g=ReadGeometry(view,true,tableOnly:true);
        var bounds=g.Bounds.Inset(g.Border);
        if(!bounds.Valid || !(g.Scale>0)) return false;
        var rims=InteriorCircles(g,null);
        var pairs=rims.Select(h=>((h.X-bounds.Left)/g.Scale,(h.Y-bounds.Bottom)/g.Scale)).ToArray();
        if(!Rules.CompleteHolePairs(expected,pairs)) return false;
        var ordinates=snapshot.Dimensions(view).Where(d=>IsOrdinateType(snapshot.Kind(d))).ToArray();
        var zero=0;
        foreach(var dim in ordinates)
        {
            if(snapshot.Annotation(dim) is not IAnnotation a || snapshot.Dangling(a) || snapshot.Overridden(dim) ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || double.IsNaN(snapshot.Value(dim))) return false;
            if(Math.Abs(snapshot.Value(dim))<=Rules.StationTolerance) zero++;
        }
        if(zero<2) return false;
        var planned=verifiedOrdinateAxes.Where(row=>row.View==view.GetName2()).ToArray();
        if(planned.Length>0)
        {
            if(planned.Length!=zero) return false;
            foreach(var axis in planned)
            {
                var members=ordinates.Where(d=>axis.Names.Contains(Rules.OrdinateKey(snapshot.SelectionName(d)))).ToArray();
                var native=OrdinateKind((swDimensionType_e)axis.Direction,snapshot.SwapsOrdinateAxes(view));
                if(!OrdinateValuesMatch(members,(int)native,axis.Distances,snapshot)) return false;
            }
        }
        foreach(var horizontal in new[]{true,false})
        {
            var kind=horizontal?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension;
            var values=ordinates.Where(d=>snapshot.Kind(d)==kind).Select(snapshot.Value).ToArray();
            var targets=expected.Select(p=>horizontal?p.X:p.Y).ToArray();
            var missing=Rules.PendingLocations(targets,values,1);
            TraceTable($"D195 复开 {kind} · 孔位 {targets.Length} · 读数 {values.Length} · 缺失 {missing.Length}");
            if(missing.Length!=0 || !Rules.CompleteOrdinateAxis(targets,values)) return false;
            // 旧坐标页必须逐向核实基准和站位。仅有相等的两组读数不能证明站位与本孔对应。
            var origin=horizontal?bounds.Left:bounds.Bottom;
            var tol=Rules.StationTolerance*g.Scale;
            var stations=ordinates.Where(d=>snapshot.Kind(d)==kind && snapshot.CheckedOrdinates.ContainsKey(d))
                .Select(d=>snapshot.CheckedOrdinates[d]).Where(s=>Math.Abs(s.Origin-origin)<=tol).ToArray();
            if(stations.Length!=values.Length || !stations.Any(s=>Math.Abs(s.Target-origin)<=tol) ||
                rims.Any(r=>!stations.Any(s=>Math.Abs(s.Target-Coordinate(r,horizontal))<=tol))) return false;
        }
        snapshot.VerifiedTableRims[view]=new HashSet<object>(rims.Select(r=>r.Entity));
        return true;
    }

    internal static bool CheckTableClearance(DrawingReadback snapshot,IView[] views,DrawingBounds frame,
        IEnumerable<DrawingBounds> occupied,List<string> findings)
    {
        var columns=views.Where(snapshot.HoleTableAreas.ContainsKey)
            .SelectMany(v=>snapshot.HoleTableAreas[v]).ToArray();
        if(columns.Length==0) return true;
        const double eps=Rules.HoleTableSizeTolerance;
        var blocks=occupied.Where(b=>b.Valid).Select(b=>b.Inset(-Rules.CoordinateGap)).ToList();
        foreach(var column in columns)
        {
            if(!column.Valid || !frame.Valid || !frame.Contains(column,eps) || blocks.Any(b=>b.Intersects(column,eps)))
            {
                const string issue="D130d 孔表与图框、加工视图、轴测图、标注或相邻分栏净空不足，请核对同页排版。";
                findings.Add(issue);
                TraceTable(issue);
                return false;
            }
            blocks.Add(column.Inset(-Rules.CoordinateGap));
        }
        return true;
    }

    internal bool VerifySavedTable(IDrawingDoc drawing,DrawingReadback saved,List<string> findings)
    {
        if(!HasFaceTables) return true;
        foreach(var plan in TablePlans)
        {
            if(plan.AppendixView!=null)
            {
                if(!ReadHoleSheet(drawing,saved,plan,findings)) return RejectTable("孔表附页未能核实，保留首页补标");
                continue;
            }
            var targets=saved.Views.Where(v=>v.GetName2()==plan.Name).Take(2).ToArray();
            if(targets.Length!=1 || targets[0].GetDatumOriginCount()!=1 ||
                !string.Equals(targets[0].GetReferencedModelName(),plan.Model,StringComparison.OrdinalIgnoreCase) ||
                targets[0].ReferencedConfiguration!=plan.Configuration ||
                !Rules.SameDrawingOrientation(targets[0].ModelToViewTransform?.ArrayData as double[],plan.Matrix) ||
                !CheckTable(targets[0],findings,plan.Points,saved)) return false;
            saved.LocalHoleTables[targets[0]]=plan.Points;
        }
        // 不能沿用建表时的轴测、剖视或分栏外框。每次重建、保存或复开都查看同页实际范围。
        foreach(var group in saved.Pages)
        {
            var views=group.Skip(1).OfType<IView>().ToArray();
            if(views.Any(v=>v==saved.VerifiedHoleSheet) || !views.Any(saved.HoleTableAreas.ContainsKey)) continue;
            var bodies=views.Select(v=>DrawingSheetLayout.Isometric(v)?
                DrawingSheetLayout.ReferenceBounds(v,viewBorder):DrawingBounds.Projection(v,viewBorder));
            if(!CheckTableClearance(saved,views,tableFrame,bodies,findings)) return false;
        }
        return true;
    }
}
