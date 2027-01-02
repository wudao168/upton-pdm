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
            // 螺纹表项不能用来删除独立底孔直径，简称与装饰大径交由同孔引线判据。
            if(g.TableSpecs.TryGetValue(h.Entity,out var rowText) &&
                System.Text.RegularExpressions.Regex.IsMatch(rowText??"", @"[Mm]\s*\d") &&
                (!callout || Rules.BareMetricThread(CheckedText(d)))) continue;
            if(audit==null)
            {
                if(ProtectedDesignDimension(d) || DimensionParameter(d)?.Tolerance?.Type!=(int)swTolType_e.swTolNONE) continue;
            }
            else if(audit.HasDisplayControl(d) || Rules.PreserveChainControl(audit.SelectionName(d))) continue;
            if(callout)
            {
                var text=Rules.HoleTableSpecText(CheckedText(d));
                if(!g.TableSpecs.TryGetValue(h.Entity,out var spec) || string.IsNullOrWhiteSpace(text) ||
                    text!=Rules.HoleTableSpecText(spec) || !Rules.HoleCountMatches(text,1) ||
                    Rules.FitEvidence(text) || Rules.IndependentHoleRequirement(text)) continue;
            }
            else if(!EquivalentValue(audit?.Value(d)??ReadValue(d),h.Diameter) ||
                (audit==null ? !PlainDiameter(d) : !Rules.PlainLinearForAudit(audit.SelectionName(d),
                    Rules.NoteText(CheckedText(d)).TrimStart('⌀','Φ','φ','∅').Trim()))) continue;
            yield return d;
        }
    }

    internal void ArrangeSameSheetTables(IReadOnlyList<DrawingDimensionLabel> labels,
        DrawingBounds frame,DrawingBounds[] reserved,List<string> findings)
    {
        if(!HasFaceTables) return;
        if(!frame.Valid)
        {
            foreach(var pair in faceTables)
                RecordTableReview(pair.Value,findings,"定排时图框范围不可用，请核对分栏净空");
            return;
        }
        SetTableSpace(SheetModelViews((IDrawingDoc)document).ToArray(),frame,reserved,labels);
        foreach(var pair in faceTables.OrderByDescending(p=>p.Value.Points.Length))
        {
            stop.ThrowIfCancellationRequested();
            var (source,plan)=(pair.Key,pair.Value);
            var firstColumn=placedColumns.Count;
            try
            {
                if(plan.AppendixView!=null)
                {
                    if(!PlaceHomeIndex()) RecordTableReview(plan,findings,"首页孔表索引未通过定排");
                    continue;
                }
                if(source.GetDatumOriginCount()==1 && source.GetFirstDatumOrigin()?.Table is IHoleTable current &&
                    Equals(current,plan.Native) && PlaceColumns(current,source)) continue;
            }
            catch(Exception error) when(SheetReadError(error))
            { TraceTable("PG09 孔表定排异常 "+error.Message); }
            placedColumns.RemoveRange(firstColumn,placedColumns.Count-firstColumn);
            RecordTableReview(plan,findings,"定排时孔表净空或归属待核对");
        }
    }

    private static void RecordTableReview(FaceTable plan,List<string> findings,string reason)
    {
        var message=$"PG09 {plan.Name} · {reason}。已保留原生孔表及所在页。";
        findings.Add(message);
        TraceTable(message);
    }
    private bool KeepUnverifiedTable(IView source,FaceTable plan,List<string> findings,string reason,HashSet<object> retained=null)
    {
        requireActiveDraft?.Invoke();
        stop.ThrowIfCancellationRequested();
        RecordTableReview(plan,findings,reason);
        var restored=false;
        if(plan.HiddenCopies.Count!=0)
        {
            var current=new HashSet<IAnnotation>(Dimensions(source).Select(d=>d.GetAnnotation()).OfType<IAnnotation>());
            current.UnionWith((source.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>()
                .Select(n=>n.GetAnnotation()).OfType<IAnnotation>());
            foreach(var item in plan.HiddenCopies.ToArray())
            {
                if(retained!=null && item.Rims.Length>0 && item.Rims.All(retained.Contains)) continue;
                var note=item.Annotation;
                if(!current.Contains(note) || note.IsDangling()) continue;
                if(note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                {
                    note.Visible=item.OriginalVisibility;
                    restored|=note.Visible==item.OriginalVisibility;
                }
                if(note.Visible!=item.OriginalVisibility)
                    findings.Add($"D132 {plan.Name} 有一处原孔标注未能恢复，请核对。");
                else plan.HiddenCopies.Remove(item);
            }
        }
        var lost=plan.Edges.Where(edge=>retained==null || !retained.Contains(edge)).ToArray();
        if(plan.Whole && lost.Length!=0)
        {
            if(manualTableLocations.TryGetValue(source,out var deferred)) deferred.UnionWith(lost);
            else manualTableLocations[source]=new HashSet<object>(lost);
        }
        plan.Edges.ExceptWith(lost);
        plan.CoveredCount=retained?.Count??0;
        return restored;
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

    private bool InsertVerifiedTable(ViewGeometry g,Anchor[] holes,(double X,double Y)[] tableHoles,
        DrawingBounds space,string templateFile,List<string> findings,FaceTable plan)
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
        try
        {
            if(CreateAndRead()) return true;
        }
        catch(Exception error) when(error is DrawingToolException ||
            error is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode))
        {
            TraceTable("PG09 原生建表或读取异常 "+error.Message);
        }
        stop.ThrowIfCancellationRequested();
        if(!plan.Created && view.GetDatumOriginCount()==1 && view.GetFirstDatumOrigin()?.Table is IHoleTable retained)
        {
            plan.Native=retained;
            MarkCreated();
        }
        if(!plan.Created) return RejectTable("没有生成可识别的原生孔表");
        RecordTableReview(plan,findings,"原生建表后未通过精度、关联或排版复核");
        return true;

        void MarkCreated()
        {
            plan.Created=true;
            NativeHoleTableStarted?.Invoke();
        }

        bool CreateAndRead()
        {
            TraceTable($"D130 开始原生建表 · {view.GetName2()} · {holes.Length} 孔");
            var obj=DrawingSheetLayout.PlaceNativeAnnotation(document,()=>view.InsertHoleTable3(false,space.Left,space.Top,1,"1",templateFile,
                (int)swHoleTableTagOrder_e.swHoleTableTagOrder_XY,(int)swHoleTableTagStyle_e.swHoleTable_NumericTags,null));
            if(obj is ITableAnnotation) MarkCreated();
            if(obj is not ITableAnnotation table || obj is not IHoleTableAnnotation ht)
                throw new DrawingToolException("无法建立原生孔表，请核对孔表模板。");
            var native=plan.Native=(IHoleTable)ht.HoleTable;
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
            int refreshCount=0;
            bool RefreshCoordinates(bool full)
            {
                stop.ThrowIfCancellationRequested();
                requireActiveDraft?.Invoke();
                TraceTable($"D130g 原点和坐标第 {++refreshCount} 次刷新 · 完整重建 {full}");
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
                if(!Equals(plan.Native,current)) return RejectTable("刷新后不能确认仍为本次新建的孔表");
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
        using var reviewTiming=DrawingBatchObservation.Measure("逐孔核对孔号、位置、规格及版面");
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
        if(!TablePrintValid(view,layout,findings,out var checkedText)) return false;
        var entries=new List<(string Tag,string Specification)>();
        string spec=null;
        var heights=new double[rows+1];
        var repeatedTags=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<rows;i++)
        {
            stop.ThrowIfCancellationRequested();
            var physical=layout.Physical(i);
            var height=layout.Owners[i].GetRowHeight(physical);
            if(!Rules.Positive(height)) return RejectTable($"数据行 {i} 原生行高无效");
            heights[i+1]=heights[i]+height;
            if(i==0) continue;
            var tag=TagKey(layout.Cell(i,layout.Tag,checkedText));
            var description=Rules.HoleTableSpecText(layout.Cell(i,layout.Size,checkedText));
            if(!string.IsNullOrEmpty(tag) && !seen.Add(tag)) repeatedTags.Add(tag);
            if(!ParseCoordinate(layout.Cell(i,layout.X,checkedText),out var x)) x=double.NaN;
            if(!ParseCoordinate(layout.Cell(i,layout.Y,checkedText),out var y)) y=double.NaN;
            if(!string.IsNullOrEmpty(description)) spec=description;
            entries.Add((tag,combinedSize?spec:description));
            result.Add((x,y));
        }
        var matches=Rules.UniqueTableRowIndices(expected,result.ToArray());
        var digits=native.GetHoleLocationPrecision();
        if(!allowSubset && matches.Count(i=>i>=0)!=expected.Length)
            findings.Add($"{view.GetName2()} · PG09 预期 {expected.Length} 孔，实显坐标唯一匹配 {matches.Count(i=>i>=0)} 孔，请核对差异。");
        var notes=(view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>()
            .Select(n=>(Note:n,Key:TagKey(n.GetText()))).Where(n=>Rules.CoordinateTag(n.Key,seen)).ToArray();
        var byTag=notes.Where(n=>n.Note.GetAnnotation() is IAnnotation a && Printable(a) && !a.IsDangling())
            .ToLookup(n=>n.Key,n=>n.Note,StringComparer.Ordinal);
        var numbered=byTag.Where(group=>Rules.CoordinateTag(group.Key,seen))
            .SelectMany(group=>group.Select(_=>group.Key)).ToArray();
        var complete=total==rows && rows==result.Count+1 && result.Count>0;
        if(!complete) return RejectTable("孔表原生物理行数与实显分栏不一致");
        var tagInventory=Rules.CompleteCoordinateInventory(result.Count,rows,total,seen,numbered);
        TraceTable($"D130g {view.GetName2()} · 表内 {seen.Count} · 视图候选 {notes.Length} · 可打印且关联 {numbered.Length} · 唯一 {byTag.Count}");
        if(!tagInventory)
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
            findings.Add($"{view.GetName2()} · PG09 表内孔号 {seen.Count}，视图可用孔号 {numbered.Length}，已逐行核实关联。");
        }
        var verifiedRims=new HashSet<object>();
        var specs=new Dictionary<object,string>();
        var verifiedPoints=new List<(double X,double Y)>();
        var rowEntities=new Dictionary<int,object>();
        if(complete && geometry!=null)
        {
            var bound=geometry.Bounds.Inset(geometry.Border);
            var openings=InteriorCircles(geometry,null);
            var zero=TableZero(geometry);
            var order=Rules.UniqueTableRowIndices(openings.Select(h=>((h.X-zero.X)/geometry.Scale,
                (h.Y-zero.Y)/geometry.Scale)).ToArray(),result.ToArray());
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
                var modelIndex=matches[i];
                if(string.IsNullOrWhiteSpace(row.Tag) || repeatedTags.Contains(row.Tag) || byTag[row.Tag].Count()!=1 ||
                    modelIndex<0 || order[i]<0 || digits<Rules.RequiredTableDigits(new[]{expected[modelIndex]}) ||
                    !Rules.TableCoordinateMatches(expected[modelIndex].X,result[i].X,digits) ||
                    !Rules.TableCoordinateMatches(expected[modelIndex].Y,result[i].Y,digits))
                {
                    findings.Add($"{view.GetName2()} · PG09 第 {i+1} 行「{row.Tag}」孔号、实显坐标、精度或模型孔口未唯一核实。");
                    continue;
                }
                var hole=openings[order[i]];
                var annotation=byTag[row.Tag].SingleOrDefault()?.GetAnnotation() as IAnnotation;
                var refs=annotation==null?Array.Empty<object>():pageProof?.Attached(annotation)??
                    (annotation.GetAttachedEntities3() as object[]??Array.Empty<object>());
                var cut=EntryRecess(cuts,hole);
                var entityMatch=hole.Entity is IEdge && (refs.Contains(hole.Entity) ||
                    geometry.OpeningFor(hole).Wall is IFace2 wall && refs.Contains(wall) ||
                    cut is Counterbore recess && (refs.Contains(recess.Mouth.Entity) ||
                    recess.MouthWall!=null && refs.Contains(recess.MouthWall)));
                var specMatch=TableSpec(geometry,hole,cut,row.Specification,probes,out var expectation);
                var controlsMatch=ReadSpecControls(view.GetName2(),result[i],row.Specification,out var prior);
                specMatch=specMatch && controlsMatch && EntryFace(geometry,hole,cut,projection)!=null &&
                    !string.IsNullOrWhiteSpace(row.Specification);
                if(!entityMatch || !specMatch || !verifiedRims.Add(hole.Entity))
                {
                    TraceTable($"PG09 孔口关联 {entityMatch}，加工规格 {specMatch}，独立控制 {controlsMatch} · 模型「{expectation}」· 排版前「{prior}」· 本行有效实显「{row.Specification}」· "+RowEvidence(native,layout,i+1,checkedText));
                    findings.Add(view.GetName2()+" · PG09 孔号「"+row.Tag+"」"+AtHole(result[i].X,result[i].Y)+
                        " 的孔口、规格或独立控制待人工核对，保留其已有标注。");
                    continue;
                }
                rowEntities.Add(i,hole.Entity);
                specs[hole.Entity]=row.Specification;
                verifiedPoints.Add(expected[modelIndex]);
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
            if(!area.Valid || !page.Contains(area,Rules.HoleTableSizeTolerance))
            {
                // 纸外分栏的文本虽能读回，却无法由打印件承接。只保留其他可打印分栏的覆盖。
                foreach(var i in Enumerable.Range(start-1,end-start+1))
                    if(rowEntities.TryGetValue(i,out var entity))
                    {
                        verifiedRims.Remove(entity);
                        specs.Remove(entity);
                        verifiedPoints.Remove(expected[matches[i]]);
                    }
                findings.Add($"{view.GetName2()} · D130d 行 {start}..{end} 的分栏超出纸张或范围不可读，请核对这栏的打印结果。");
            }
            else if(body.Intersects(area,0) || title.Valid && title.Intersects(area,0) ||
                boxes.Any(box=>box.Inset(-Rules.CoordinateGap).Intersects(area,Rules.HoleTableSizeTolerance)) ||
                tableObstacles!=null && (!tableFrame.Contains(area,Rules.HoleTableSizeTolerance) ||
                    tableObstacles.Any(o=>o.Intersects(area,Rules.HoleTableSizeTolerance))))
            {
                var issue=$"{view.GetName2()} · D130d 行 {start}..{end} 与图框、视图或相邻分栏净空不足，请调整位置。";
                findings.Add(issue);
                TraceTable(issue);
            }
            boxes.Add(area);
            ranges.Add((start,end));
        }
        bool ok=complete && Rules.CoversRows(result.Count,ranges.ToArray());
        if(ok && geometry!=null) geometry.TableSpecs=specs;
        if(ok && pageProof!=null)
        {
            pageProof.VerifiedTableRims[view]=verifiedRims;
            pageProof.VerifiedTableSpecs[view]=specs;
            pageProof.HoleTableAreas[view]=boxes.ToArray();
            pageProof.LocalHoleTables[view]=verifiedPoints.ToArray();
        }
        if(ok && allowSubset && pageProof!=null && pageProof.LegacyCoordinatePage(view))
        {
            pageProof.VerifiedCoordinates=view;
            pageProof.CheckedPairs=verifiedPoints.ToArray();
        }
        TraceTable($"坐标 {expected.Length}/{result.Count} 成对核对 {ok} · 规格核实 {verifiedPoints.Count}/{result.Count} · 标签 {native.HoleTagsVisible} 分栏 {parts.Length} 比例 {view.ScaleDecimal}");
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
                var members=ordinates.Where(d=>axis.Names.Contains(OrdinateIdentity(d,snapshot))).ToArray();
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

    internal void ReviewSavedTables(IDrawingDoc drawing,DrawingReadback saved,List<string> findings)
    {
        foreach(var plan in FindInvalidTables(drawing,saved,findings))
            RecordTableReview(plan,findings,"原生图纸读回后的孔位、图页对应或实体关联待核对");
    }

    internal bool ReviewDraftTables(IDrawingDoc drawing,DrawingReadback read,List<string> findings)
    {
        var failed=new HashSet<FaceTable>(FindInvalidTables(drawing,read,findings));
        var restored=false;
        foreach(var pair in faceTables)
        {
            var (source,plan)=(pair.Key,pair.Value);
            var covered=read.LocalHoleTables.TryGetValue(source,out var points)?points.Length:0;
            if(!failed.Contains(plan) && read.VerifiedTableSpecs.TryGetValue(source,out var specs) &&
                specs.Values.Any(s=>s?.IndexOf("M",StringComparison.OrdinalIgnoreCase)>=0))
            {
                try
                {
                    var reader=new DrawingDimensioner(document,math,sheetWidth,sheetHeight,title,read,stop);
                    var geometry=reader.ReadGeometry(source,true,tableOnly:true);
                    geometry.TableSpecs=specs;
                    var all=InteriorCircles(geometry,null);
                    var chosen=all.Where(h=>h.Entity!=null && specs.ContainsKey(h.Entity)).ToArray();
                    var count=0;
                    foreach(var item in reader.TableThreadCopies(geometry,chosen,all,read.Dimensions(source)).ToArray())
                        if(HideVerifiedCopy(plan,item.Annotation,new[]{item.Rim})) { count++; restored=true; }
                    if(count!=0) TraceTable($"D131 保存前已隐藏同孔同要求的螺纹标注 {count} 项");
                }
                catch(Exception error) when(SheetReadError(error))
                {
                    TraceTable("D131 保存前核对重复孔注时原生引用不可用："+error);
                    findings.Add(source.GetName2()+" · D131 部分螺纹引线未核实，请按孔号核对。");
                }
            }
            if(failed.Contains(plan) || covered<plan.CoveredCount)
            {
                var retained=!failed.Contains(plan) && read.VerifiedTableRims.TryGetValue(source,out var rims)?rims:null;
                restored|=KeepUnverifiedTable(source,plan,findings,"保存前部分孔位、规格或实体关联待核对",retained);
            }
        }
        return restored;
    }

    private FaceTable[] FindInvalidTables(IDrawingDoc drawing,DrawingReadback saved,List<string> findings)
    {
        if(!HasFaceTables) return Array.Empty<FaceTable>();
        var invalid=new List<FaceTable>();
        var verified=new Dictionary<IView,FaceTable>();
        foreach(var plan in TablePlans)
        {
            if(plan.AppendixView!=null)
            {
                if(!ReadHoleSheet(drawing,saved,plan,findings)) invalid.Add(plan);
                continue;
            }
            var targets=saved.Views.Where(v=>v.GetName2()==plan.Name).Take(2).ToArray();
            if(targets.Length!=1 || targets[0].GetDatumOriginCount()!=1 ||
                !string.Equals(targets[0].GetReferencedModelName(),plan.Model,StringComparison.OrdinalIgnoreCase) ||
                targets[0].ReferencedConfiguration!=plan.Configuration ||
                !Rules.SameDrawingOrientation(targets[0].ModelToViewTransform?.ArrayData as double[],plan.Matrix) ||
                !CheckTable(targets[0],findings,plan.Points,saved))
            {
                invalid.Add(plan);
                continue;
            }
            verified.Add(targets[0],plan);
        }
        // 不能沿用建表时的轴测、剖视或分栏外框。每次重建、保存或复开都查看同页实际范围。
        foreach(var group in saved.Pages)
        {
            var views=group.Skip(1).OfType<IView>().ToArray();
            var plans=views.Where(verified.ContainsKey).ToArray();
            if(plans.Length==0) continue;
            var occupied=views.Select(v=>DrawingSheetLayout.Isometric(v)?
                DrawingSheetLayout.ReferenceBounds(v,viewBorder):DrawingBounds.Projection(v,viewBorder)).ToList();
            foreach(var view in plans)
            {
                CheckTableClearance(saved,new[]{view},tableFrame,occupied,findings);
                if(saved.HoleTableAreas.TryGetValue(view,out var areas)) occupied.AddRange(areas);
            }
        }
        return invalid.ToArray();
    }
}
