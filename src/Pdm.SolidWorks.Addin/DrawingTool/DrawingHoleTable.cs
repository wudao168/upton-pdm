using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private (double X,double Y)[] tableHoles;
    private IView tableParent;
    private bool localTablePlan;
    // 主图定位先保留。同页原生孔表逐孔核实后才允许撤掉对应的普通原生定位。
    private readonly HashSet<string> pendingTableLocations=new(StringComparer.Ordinal);
    private string tableSourceName;
    private readonly List<(string View,bool Horizontal,double Offset)> plannedMain=new();
    private string templateFile;
    private Lazy<string> holeTemplate;
    private DrawingBounds[] tableObstacles;
    private DrawingBounds tableFrame;
    private bool nativeTableAttempted;
    private static void TraceTable(string message) => PluginDiagnosticLog.Record("工程图孔表",message);

    internal void PrepareHoleTemplate(Func<string> resolve) => holeTemplate=new Lazy<string>(resolve);

    private bool PlanCoordinates(ViewGeometry geometry,Anchor[] holes,Anchor? datum,List<string> findings)
    {
        if(holeTemplate==null || tableHoles!=null || holes.Length<3) return false;
        var paper=holes.Select(h=>(h.X,h.Y)).ToArray();
        var selected=Rules.TableHoleIndices(paper,geometry.Scale);
        if(selected.Length==0) return false;
        var all=holes;
        holes=selected.Select(i=>all[i]).ToArray();
        var local=holes.Length<all.Length || Rules.TightHoleTable(paper,geometry.Scale);
        var box=geometry.Bounds.Inset(geometry.Border);
        var v=geometry.View;
        var available=page.Inset(Rules.CoordinateGap);
        var estimate=(holes.Length+1)*Rules.NativeRowBudget;
        // 单侧及上下均容不下时，直接走原生定位，避免建表后才发现没有空位而重做整张图。
        if(!File.Exists(holeTemplate.Value) || v.GetDatumOriginCount()!=0 ||
            estimate>available.Height || Rules.CompanyColumnPitch>available.Width ||
            Math.Max(box.Left-available.Left,available.Right-box.Right)<Rules.CompanyColumnPitch &&
            Math.Max(box.Bottom-available.Bottom,available.Top-box.Top)<estimate ||
            !(LocationOrigin(geometry,true,datum) is Anchor x) || !(LocationOrigin(geometry,false,datum) is Anchor y) ||
            Math.Abs(x.X-box.Left)>Rules.StationTolerance*geometry.Scale ||
            Math.Abs(y.Y-box.Bottom)>Rules.StationTolerance*geometry.Scale ||
            !geometry.Lines.Any(l=>l.Aligned(true) && Rules.DatumEdge(l.Start[1],l.End[1],box.Bottom,l.Length,geometry.Scale)) ||
            !geometry.Lines.Any(l=>l.Aligned(false) && Rules.DatumEdge(l.Start[0],l.End[0],box.Left,l.Length,geometry.Scale)))
        {
            findings.Add(v.GetName2()+" · PG03/09 同页孔表缺少可用模板、空间或左下实体基准，保留原定位方式，不自动加页，请核对孔位。");
            return false;
        }
        tableParent=v;
        localTablePlan=local;
        var designSpans=geometry.OriginalLocationSpans??=ReadLinearSpans(v,geometry.OriginalDimensions);
        tableHoles=holes.Select(h=>((h.X-x.X)/geometry.Scale,(h.Y-y.Y)/geometry.Scale)).ToArray();
        // SW33 由本次配套原生孔表的实际精度决定，无法逐孔表达时仍回退主图定位。
        templateFile=holeTemplate.Value;
        tableSourceName=v.GetName2();
        if(local)
        {
            TraceTable("D129 仅选密集孔 "+holes.Length+" / "+all.Length+"，其余孔继续按主图基准定位");
            var remaining=all.Where(h=>!TableContains(geometry,h)).ToArray();
            var tolerance=Rules.StationTolerance*geometry.Scale;
            foreach(var s in designSpans)
            {
                var origin=s.Horizontal?x.X:y.Y;
                var at=Math.Abs(s.Start-origin)<=tolerance?s.End:s.Start;
                if(remaining.Any(h=>Math.Abs(Coordinate(h,s.Horizontal)-at)<=tolerance) ||
                    s.ChainAnchor!=null || s.Annotation.GetAttachedEntityCount3()!=2 || s.Annotation.IsDangling() ||
                    !DatumHoleSpan(geometry,holes,s,s.Horizontal,origin) ||
                    !holes.Any(h=>Math.Abs(Coordinate(h,s.Horizontal)-at)<=tolerance &&
                        HasHoleReference(s.Dimension,h,geometry))) continue;
                var key=s.Dimension.GetNameForSelection();
                if(!string.IsNullOrWhiteSpace(key)) pendingTableLocations.Add(key);
            }
            return true;
        }
        if(!geometry.LinkedLocations) return true;
        foreach(bool horizontal in new[]{true,false})
        {
            var origin=horizontal?x:y;
            var pending=PendingStations(geometry,holes,horizontal,origin,known:designSpans);
            if (pending.Length>0 && !AddLocations(geometry,pending,origin,horizontal,tableOverview:true,findings:findings))
                findings.Add(v.GetName2()+" · "+Rules.MissingMainStations);
            // 表内孔只登记计划，重开后再核对孔号、坐标及主图，不得提前置为已定位。
            RememberStation(v,horizontal,horizontal?x.X:y.Y);
        }
        return true;
    }

    // 首先在现有投影、标注和图签外寻找空矩形。以障碍物右边界为候选列，逐列向下找空隙。
    private DrawingBounds FindTableSpace(double width,double height)
    {
        if(!(width>0 && height>0) || width>tableFrame.Width || height>tableFrame.Height) return default;
        foreach(var x in new[]{tableFrame.Left,tableFrame.Right-width}.Concat(tableObstacles.Select(o=>o.Right)).Distinct())
        {
            if(x<tableFrame.Left || x+width>tableFrame.Right) continue;
            var top=tableFrame.Top;
            foreach(var block in tableObstacles)
            {
                if(block.Left>=x+width || block.Right<=x || block.Bottom>=top) continue;
                if(block.Top<=top-height) break;
                top=block.Bottom;
            }
            if(top-height>=tableFrame.Bottom) return new DrawingBounds(x,top-height,x+width,top);
        }
        return default;
    }

    internal bool CreateSameSheetTable(IReadOnlyList<DrawingDimensionLabel> labels,
        DrawingBounds frame,DrawingBounds[] reserved,List<string> findings)
    {
        if(tableHoles==null) return true;
        var view=tableParent;
        var drawing=(IDrawingDoc)document;
        var views=SheetModelViews(drawing).ToArray();
        if(!frame.Valid || !views.Contains(view) || view.GetDatumOriginCount()!=0) return false;
        if(views.Prepend(drawing.GetFirstView() as IView).Any(v=>v!=null &&
            v.GetTableAnnotations() is object[] tables && tables.Length!=0)) return false;
        var gap=Rules.CoordinateGap;
        tableFrame=new DrawingBounds(Math.Max(frame.Left,page.Left),Math.Max(frame.Bottom,page.Bottom),
            Math.Min(frame.Right,page.Right),Math.Min(frame.Top,page.Top)).Inset(gap);
        tableObstacles=views.Select(DrawingBounds.Read).Concat(reserved).Concat(labels.Select(l=>l.Envelope))
            .Append(title).Where(r=>r.Valid).Select(r=>r.Inset(-gap)).OrderByDescending(r=>r.Top).ToArray();
        var space=FindTableSpace(Rules.CompanyColumnPitch,(tableHoles.Length+1)*Rules.NativeRowBudget);
        if(!space.Valid)
        {
            TraceTable("PG09 正式图框内没有满足文字和视图净空的孔表位置，尚未调用原生建表。");
            return false;
        }
        var timer=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var g=ReadGeometry(view,true,tableOnly:true);
            if(!g.Bounds.Valid || !(g.Scale>0)) return false;
            var holes=InteriorCircles(g,null);
            var b=g.Bounds.Inset(g.Border);
            var selected=Rules.MatchTableRows(holes.Select(c=>((c.X-b.Left)/g.Scale,(c.Y-b.Bottom)/g.Scale)).ToArray(),tableHoles);
            if(selected.Length!=tableHoles.Length) return false;
            var candidates=holes;
            holes=selected.Select(i=>candidates[i]).ToArray();
            var bottom=g.Lines.Where(l=>l.Aligned(true) && Rules.DatumEdge(l.Start[1],l.End[1],b.Bottom,l.Length,g.Scale)).OrderByDescending(l=>l.Length).FirstOrDefault();
            var left=g.Lines.Where(l=>l.Aligned(false) && Rules.DatumEdge(l.Start[0],l.End[0],b.Left,l.Length,g.Scale)).OrderByDescending(l=>l.Length).FirstOrDefault();
            if(bottom.Entity==null || left.Entity==null) return false;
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
            var vertex=CornerDatum(g);
            bool originPicked=vertex is Anchor point && point.Entity is IVertex && Pick(point.Entity,1);
            TraceTable(originPicked ? "左下顶点定位" : "左下两条外缘定位");
            if((!originPicked && (!Pick(bottom.Entity,4) || !Pick(left.Entity,8))) || !holes.All(c=>Pick(c.Entity,2)))
                throw new DrawingToolException("孔表基准或孔边未能完整关联，请核对原生视图。");
            // SW 即使未返回表对象也可能建立了孔号或原点，因此从调用前起按已修改草稿处理。
            nativeTableAttempted=true;
            var obj=DrawingSheetLayout.PlaceNativeAnnotation(document,()=>view.InsertHoleTable3(false,space.Left,space.Top,1,"1",templateFile,
                (int)swHoleTableTagOrder_e.swHoleTableTagOrder_XY,(int)swHoleTableTagStyle_e.swHoleTable_NumericTags,null));
            if(obj is not ITableAnnotation table || obj is not IHoleTableAnnotation ht)
                throw new DrawingToolException("无法建立原生孔表，请核对孔表模板。");
            var native=(IHoleTable)ht.HoleTable;
            // SW33 复开时逐孔核实，不改写模板精度或合号方式。
            bool combined=native.CombineTags;
            TraceTable($"新建孔位 {holes.Length} · 可见行/总行 {table.RowCount}/{table.TotalRowCount} · 模板合号 {combined}");
            if(native.DatumOrigin is IDatumOrigin axes && axes.GetAxisPoints2() is double[] tips &&
                Rules.PositiveTableAxes(tips) is double[] corrected)
            {
                bool applied=axes.SetAxisPoints(corrected);
                TraceTable("校准孔表箭头 "+applied+" · "+string.Join(",",tips)+" → "+string.Join(",",corrected));
            }
            if(table.ColumnCount<4 || table.Anchored || table.GetAnnotation() is not IAnnotation a ||
                native.GetHoleLocationPrecision()<Rules.RequiredTableDigits(tableHoles)) return false;
            var actual=FindTableSpace(TableWidth(table),Enumerable.Range(0,table.RowCount).Sum(r=>table.GetRowHeight(r)));
            if(!actual.Valid) return false;
            if(a.GetPosition() is not double[] pos || pos.Length<2 ||
                Math.Abs(pos[0]-actual.Left)>1e-7 || Math.Abs(pos[1]-actual.Top)>1e-7)
                if(!a.SetPosition2(actual.Left,actual.Top,0)) return false;
            ClearTagRims(g,holes,table,native);
            if(!ReviewTable(view,native,tableHoles,findings,geometry:g)) return false;
            TraceTable($"PG09 同页选孔、建表及核对 {timer.ElapsedMilliseconds} 毫秒");
        }
        catch(DrawingToolException error)
        {
            TraceTable("PG09 同页孔表未完成，回到主图实体定位。"+error.Message);
            return false;
        }
        finally { document.ClearSelection2(true); }
        if(pendingTableLocations.Count>0)
        {
            foreach(var d in Dimensions(tableParent).ToArray())
                if(pendingTableLocations.Contains(d.GetNameForSelection()) && PlainLinearCandidate(d) &&
                    d.GetAnnotation() is IAnnotation a && !a.IsDangling() && a.GetAttachedEntityCount3()==2)
                    HideDimension(d);
        }
        return true;
    }

    internal bool RecoverUninsertedHoleTable(List<string> findings)
    {
        if(nativeTableAttempted || tableHoles==null) return false;
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var stations=tableHoles;
        var view=tableParent;
        var name=tableSourceName;
        // 该计划未写入原生孔表，不能继续计入孔位覆盖，也不撤原草稿的任何有效定位。
        tableHoles=null;
        tableParent=null;
        localTablePlan=false;
        tableSourceName=null;
        templateFile=null;
        holeTemplate=null;
        pendingTableLocations.Clear();
        plannedMain.RemoveAll(p=>p.View==name);
        findings.Add(Rules.TableFallback);

        bool Complete()
        {
            if(!SheetModelViews((IDrawingDoc)document).Contains(view)) return false;
            var g=ReadGeometry(view,true);
            if(!g.Bounds.Valid || !(g.Scale>0) || view.ModelToViewTransform?.ArrayData is not double[] matrix ||
                matrix.Length<13) return false;
            var box=g.Bounds.Inset(g.Border);
            var candidates=InteriorCircles(g,null);
            var selected=Rules.MatchTableRows(candidates.Select(c=>((c.X-box.Left)/g.Scale,(c.Y-box.Bottom)/g.Scale)).ToArray(),stations);
            if(selected.Length!=stations.Length) return false;
            var holes=selected.Select(i=>candidates[i]).ToArray();
            var corner=CornerDatum(g);
            g.LinkedLocations=DenseLocationSide(g,candidates,corner) ||
                attemptedDenseLocationAxes.Any(a=>Equals(a.View,view)) || verifiedOrdinateAxes.Any(a=>a.View==name);
            bool Locate(bool horizontal)
            {
                stop.ThrowIfCancellationRequested();
                if(LocationOrigin(g,horizontal,corner) is not Anchor datum) return false;
                var zero=Coordinate(datum,horizontal);
                if(!Rules.DatumStation(zero,horizontal?box.Left:box.Bottom,g.Scale)) return false;
                var axis=horizontal?0:1;
                var kind=(int)(horizontal?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
                var nativeStations=verifiedOrdinateAxes.Where(r=>r.View==name && r.Direction==kind)
                    .SelectMany(r=>r.Names).Select(n=>ordinateProjection[(name,n)])
                    .Where(p=>Rules.DatumStation(p.Origin*g.Scale+matrix[9+axis],zero,g.Scale))
                    .Select(p=>p.Target*g.Scale+matrix[9+axis]).ToArray();
                var pending=PendingStations(g,holes,horizontal,datum).Where(h=>
                    !Rules.LocationCovered(Coordinate(h,horizontal),nativeStations,g.Scale)).ToArray();
                if(pending.Length==0) return true;
                if(g.LinkedLocations && OrdinateAxisRejected(view,horizontal))
                {
                    TraceTable("PG09 "+name+" · "+(horizontal?"X":"Y")+" 向坐标已尝试且未全部核实，保留已有定位，不重复进入放置。");
                    return false;
                }
                if(!AddLocations(g,pending,datum,horizontal,findings:findings,uninsertedTable:true)) return false;
                RememberStation(view,horizontal,zero);
                return true;
            }
            var x=Locate(true);
            var y=Locate(false);
            TraceTable($"PG09 原稿补定位 {name} · 孔 {holes.Length} · X {x} · Y {y}");
            return x && y;
        }

        var complete=Complete();
        if(!complete) findings.Add(name+" · PG09 孔表原计划仍有定位项需核对，已保留原稿和有效尺寸。");
        TraceTable($"PG09 未调用原生建表，沿用原稿 · 本轮补定位 {timer.ElapsedMilliseconds} 毫秒 · 完整 {complete}");
        return true;
    }

    // 原生孔表按最小孔径放孔号。沉孔和密集相邻孔还要给最外层孔口留空。
    private static void ClearTagRims(ViewGeometry view,Anchor[] holes,ITableAnnotation table,IHoleTable native)
    {
        var box=view.Bounds.Inset(view.Border);
        var rings=holes.Select(h=>(h.X,h.Y,R:view.Circles.Where(c=>SameCenter(c,h)).Max(c=>c.Diameter)*view.Scale*.5)).ToArray();
        var tags=new Dictionary<string,(double X,double Y,double R)>();
        int rows=table.RowCount;
        for(int row=1;row<rows;row++)
        {
            if(!ReadXY(table,row,out var x,out var y)) continue;
            var rim=rings.FirstOrDefault(c=>Math.Abs((c.X-box.Left)/view.Scale-x)<=Rules.StationTolerance &&
                Math.Abs((c.Y-box.Bottom)/view.Scale-y)<=Rules.StationTolerance);
            if(rim.R>0) tags[table.get_DisplayedText2(row,0,false)]=rim;
        }
        var items=new List<(IAnnotation Tag,DrawingBounds Text,double X,double Y,double R)>();
        foreach(var note in (view.View.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>())
        {
            var key=note.GetText().Trim();
            if(!tags.TryGetValue(key,out var h) || note.GetAnnotation() is not IAnnotation tag ||
                tag.GetPosition() is not double[] p) continue;
            items.Add((tag,new DrawingBounds(p[0],p[1]-.0035,p[0]+.0018*key.Length,p[1]),h.X,h.Y,h.R));
        }
        var areas=items.Select(i=>i.Text).ToArray();
        int moved=0,attempted=0;
        // 仅合并孔号调整触发的图形更新。原生调用仍在所属 STA 串行，异常时也恢复原状态。
        bool batch=false;
        try
        {
            for(int i=0;i<items.Count;i++) MoveTag(i);
        }
        finally { if(batch) native.EnableUpdate=true; }
        TraceTable($"孔号 {items.Count} · 避让孔边 {moved}/{attempted} · 合并更新 {batch}");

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

    private static bool ReadXY(ITableAnnotation table,int row,out double x,out double y)
    {
        bool Parse(int col,out double value) => double.TryParse(table.get_DisplayedText2(row,col,false)?.Replace(',','.'),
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
        if(parts.Length==0 || !native.HoleTagsVisible) return false;
        if(!view.GetVisible() || parts.Any(t=>t.GetAnnotation() is not IAnnotation item || !Printable(item)))
        {
            findings.Add(view.GetName2()+" · LY15 孔表或分栏未核实为可见且可打印，不能替代孔位尺寸。");
            return false;
        }
        var table=parts[0];
        var ranges=new List<(int,int)>();
        var boxes=new List<DrawingBounds>();
        var body=DrawingBounds.Projection(view,viewBorder);
        var rows=table.RowCount;
        var total=table.TotalRowCount;
        TraceTable($"复核孔位 {expected.Length} · 可见行/总行 {rows}/{total} · 分栏 {parts.Length} · 合号 {native.CombineTags}");
        if(rows<2 || rows>total || table.ColumnCount<4 || table.get_ColumnHidden(3)) return false;
        var combinedSize=native.CombineSameSize;
        var entries=new List<(string Tag,string Specification)>();
        string spec=null;
        if(total!=rows)
        {
            var hidden=Enumerable.Range(0,total).Where(i=>table.get_RowHidden(i));
            TraceTable("隐藏行 "+string.Join(",",hidden));
            return false;
        }
        // 各分栏共享同一逻辑表，只读取一次数据。逐段检查纸面范围。
        var heights=new double[rows+1];
        for(int i=0;i<rows;i++)
        {
            heights[i+1]=heights[i]+table.GetRowHeight(i);
            if(i==0) continue;
            var tag=table.get_DisplayedText2(i,0,false)?.Trim();
            if(string.IsNullOrWhiteSpace(tag) || !seen.Add(tag) ||
                !ReadXY(table,i,out var x,out var y) ||
                ((!combinedSize || i==1) && string.IsNullOrWhiteSpace(table.get_DisplayedText2(i,3,false)))) return false;
            var description=table.get_DisplayedText2(i,3,false)?.Trim();
            if(!string.IsNullOrEmpty(description)) spec=description.Replace(',','.');
            entries.Add((tag,spec));
            result.Add((x,y));
        }
        var matches=Rules.MatchTableRows(expected,result.ToArray());
        if(matches.Length!=result.Count || !allowSubset && matches.Length!=expected.Length) return false;
        if(allowSubset)
        {
            var available=expected;
            expected=matches.Select(i=>available[i]).ToArray();
        }
        if(native.GetHoleLocationPrecision()<Rules.RequiredTableDigits(expected)) return false;
        var byTag=(view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>()
            .Where(n=>n.GetAnnotation() is IAnnotation a && Printable(a) && !a.IsDangling())
            .ToLookup(n=>(n.GetText()??"").Trim(),StringComparer.Ordinal);
        var numbered=byTag.Where(group=>Rules.CoordinateTag(group.Key,seen))
            .SelectMany(group=>group.Select(_=>group.Key)).ToArray();
        var complete=Rules.CompleteCoordinateInventory(expected.Length,rows,total,seen,numbered);
        var verifiedRims=new HashSet<object>();
        if(complete && geometry!=null)
        {
            var bound=geometry.Bounds.Inset(geometry.Border);
            var openings=InteriorCircles(geometry,null);
            var order=Rules.MatchTableRows(openings.Select(h=>((h.X-bound.Left)/geometry.Scale,
                (h.Y-bound.Bottom)/geometry.Scale)).ToArray(),result.ToArray());
            if(order.Length!=entries.Count || !bound.Valid || native.DatumOrigin==null ||
                native.DatumOrigin.GetAxisPoints2() is not double[] axis || !Rules.VerifiedTableAxes(axis))
                return false;
            for(int i=0;i<entries.Count;i++)
            {
                stop.ThrowIfCancellationRequested();
                var row=entries[i];
                var hole=openings[order[i]];
                var annotation=byTag[row.Tag].SingleOrDefault()?.GetAnnotation() as IAnnotation;
                var refs=annotation==null?Array.Empty<object>():pageProof?.Attached(annotation)??
                    (annotation.GetAttachedEntities3() as object[]??Array.Empty<object>());
                var entityMatch=hole.Entity is IEdge && (refs.Contains(hole.Entity) ||
                    geometry.OpeningFor(hole).Wall is IFace2 wall && refs.Contains(wall));
                var profile=Profile(geometry,hole);
                var specMatch=profile!=null && !profile.Reverse.HasValue &&
                    Rules.MentionsDiameter(row.Specification,hole.Diameter) &&
                    Rules.MatchesScopedEnd(row.Specification,profile.End,profile.Depth,profile.Extent) &&
                    (!Rules.FitRequired(profile.Scope) || Rules.FitEvidence(row.Specification));
                if(!entityMatch || !specMatch || !verifiedRims.Add(hole.Entity))
                {
                    findings.Add(view.GetName2()+" · PG09 孔表第 "+(i+1)+" 行「"+row.Tag+
                        "」未能逐项核实孔口实体、规格、配合或深度，保留原生定位。");
                    return false;
                }
            }
        }
        else if(geometry==null) return false;
        if(!complete)
            TraceTable($"表内孔号 {seen.Count} · 可见孔号 {numbered.Length} · 仅视图 {string.Join(",",numbered.Except(seen))} · 仅表内 {string.Join(",",seen.Except(numbered))}");
        foreach(var t in parts)
        {
            int order=0,count=0,start=0,end=0;
            if(parts.Length>1) t.GetSplitInformation(ref order,ref count,ref start,ref end);
            else end=rows-1;
            if(start<0 || end<start || end>=rows || t.GetAnnotation() is not IAnnotation a ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || a.GetPosition() is not double[] pos ||
                t.get_ColumnHidden(0) || t.get_ColumnHidden(1) || t.get_ColumnHidden(2)) return false;
            var height=heights[end+1]-heights[Math.Max(start,1)]+heights[1];
            var width=TableWidth(t);
            var area=new DrawingBounds(pos[0],pos[1]-height,pos[0]+width,pos[1]);
            TraceTable($"行 {start}..{end} 范围 {area.Left:F4},{area.Bottom:F4},{area.Right:F4},{area.Top:F4}");
            if(!page.Contains(area,0) || body.Intersects(area,0) || title.Valid && title.Intersects(area,0) ||
                boxes.Any(box=>box.Intersects(area,0))) findings.Add("孔位坐标 · 表格与图框、视图或其他分栏冲突，请调整表格位置。");
            if(tableObstacles!=null && (body.Intersects(area,0) || !tableFrame.Contains(area,1e-7) ||
                tableObstacles.Any(o=>o.Intersects(area,1e-7)))) return false;
            boxes.Add(area);
            ranges.Add((start,end));
        }
        bool ok=complete && Rules.CoversRows(expected.Length,ranges.ToArray());
        if(ok && pageProof!=null) pageProof.VerifiedTableRims[view]=verifiedRims;
        if(ok && allowSubset && audit!=null && audit.LegacyCoordinatePage(view))
        {
            audit.VerifiedCoordinates=view;
            audit.CheckedPairs=expected;
        }
        if(ok && allowSubset && audit!=null) audit.LocalHoleTables[view]=expected;
        TraceTable($"坐标 {expected.Length}/{result.Count} 成对核对 {ok} 标签 {native.HoleTagsVisible} 分栏 {parts.Length} 比例 {view.ScaleDecimal}");
        if(!ok)
        {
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
            var box=main.Bounds.Inset(main.Border);
            var points=holes.Select(h=>((h.X-box.Left)/main.Scale,(h.Y-box.Bottom)/main.Scale)).ToArray();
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
        internal Anchor[] CheckedTableHoles=Array.Empty<Anchor>();
        internal bool InCheckedTable(Anchor p)=>p.Entity!=null && CheckedTableHoles.Any(h=>
            Equals(h.Entity,p.Entity) && EquivalentValue(h.Diameter,p.Diameter) &&
            Math.Abs(h.X-p.X)<=Rules.StationTolerance*Scale && Math.Abs(h.Y-p.Y)<=Rules.StationTolerance*Scale);
    }

    internal bool CheckTable(IView view,List<string> findings,(double X,double Y)[] expected=null,DrawingReadback output=null)
    {
        var origin=view.GetFirstDatumOrigin();
        if(origin?.Table is not IHoleTable table) return false;
        var g=ReadGeometry(view,true,tableOnly:true);
        if(!(g.Scale>0)) return false;
        var b=g.Bounds.Inset(g.Border);
        var available=InteriorCircles(g,null).Select(h=>((h.X-b.Left)/g.Scale,(h.Y-b.Bottom)/g.Scale)).ToArray();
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

    internal bool VerifySavedTable(DrawingReadback saved,List<string> findings)
    {
        if(tableHoles==null) return true;
        var matches=saved.Views.Where(v=>v.GetName2()==tableSourceName).Take(2).ToArray();
        if(matches.Length!=1 || matches[0].GetDatumOriginCount()!=1 ||
            !CheckTable(matches[0],findings,tableHoles,saved)) return false;
        saved.LocalHoleTables[matches[0]]=tableHoles;
        saved.MainPlan.AddRange(plannedMain);
        return true;
    }
}
