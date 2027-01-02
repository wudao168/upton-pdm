using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private DrawingBounds sheetTableFrame;
    private DrawingBounds[] sheetTableReserved;
    private readonly List<DrawingBounds> placedColumns=new();
    internal IEnumerable<DrawingBounds> TableFootprints => homeIndexBounds.Valid?placedColumns.Append(homeIndexBounds):placedColumns;
    internal DrawingBounds[] TableClearance => TableFootprints.Select(b=>b.Inset(-Rules.CoordinateGap)).ToArray();
    private DrawingBounds[] fixedTableObstacles;
    // 固定图页表格已经由 Frame 预留。投影附带的表格在视图移位后按实际锚点重新取范围。
    private IEnumerable<DrawingBounds> OtherTableFootprints(IView[] views)
    {
        foreach(var view in views)
        {
            stop.ThrowIfCancellationRequested();
            if(view.GetTableAnnotations() is not object[] items) continue;
            foreach(var t in items.OfType<ITableAnnotation>())
            {
                if(t is IHoleTableAnnotation && faceTables.ContainsKey(view)) continue;
                if(t.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                var size=DrawingAssemblyAudit.VisibleTableSize(t);
                yield return DrawingAssemblyAudit.BalloonTableBounds(t,a,size.Width,size.Height);
            }
        }
    }

    private void SetTableSpace(IView[] views,DrawingBounds frame,DrawingBounds[] reserved,
        IReadOnlyList<DrawingDimensionLabel> labels,IView initialSource=null)
    {
        var gap=Rules.CoordinateGap;
        tableFrame=new DrawingBounds(Math.Max(frame.Left,page.Left),Math.Max(frame.Bottom,page.Bottom),
            Math.Min(frame.Right,page.Right),Math.Min(frame.Top,page.Top)).Inset(gap);
        var bodies=views.Select(v=>(View:v,Box:DrawingBounds.Projection(v,viewBorder))).ToArray();
        var pinned=reserved.Concat(OtherTableFootprints(views)).Concat(labels.Select(l=>l.Envelope))
            .Append(title).Where(r=>r.Valid).Select(r=>r.Inset(-gap)).ToArray();
        DrawingBounds[] WithBodies(Func<IView,bool> include)=>pinned.Concat(bodies
            .Where(p=>p.Box.Valid && include(p.View)).Select(p=>p.Box.Inset(-gap))).ToArray();
        tableObstacles=WithBodies(_=>true);
        fixedTableObstacles=null;
        // 只有本次空模板自动创建且可沿标准投影方向移动的子图允许参与联合试排。
        // 母图、剖切依赖、原图及其他固定内容始终占位。定排和复开必须核实全部实际外框。
        if(initialSource!=null && AllowSectionSubstitution && views.Length<=3 &&
            views.All(v=>v==initialSource || v.GetBaseView() as IView==initialSource &&
                DrawingSheetLayout.ParentAligned(v) && DrawingSheetLayout.HasLinkedScale(v) &&
                v.GetSection()==null && v.GetDetail()==null && !v.IsBroken() && !v.IsCropped() &&
                !DrawingSheetLayout.Isometric(v) && v.GetDatumOriginCount()==0))
            fixedTableObstacles=WithBodies(v=>v==initialSource);
        placedColumns.Clear();
    }

    private Rules.TableColumn[] PlanColumns(double width,double[] heights,int[] ends=null,DrawingBounds[] blocks=null)
    {
        var a=tableFrame;
        return Rules.PlanTableColumns((a.Left,a.Bottom,a.Right,a.Top),
            (blocks??tableObstacles).Concat(TableClearance).Select(b=>(b.Left,b.Bottom,b.Right,b.Top)).ToArray(),
            width,heights,ends,stop);
    }

    // 下界试排允许移动所有符合既有条件的子投影。即使这样也放不下，才确认首页容量不足。
    private bool FitsOptimisticColumns(double width,double[] heights) =>
        PlanColumns(width,heights,blocks:fixedTableObstacles??tableObstacles).Length!=0;

    // 用模型规格和同一图纸的字体试排，按公司标准孔表列组占位预留。此时没有原生孔表。
    private (bool Home,DrawingBounds Anchor) PlanHoleTablePage((double X,double Y)[] points,string[] specs)
    {
        if(!tableFrame.Valid || points.Length==0 || specs.Length!=points.Length) return (false,default);
        var font=document.Extension.GetUserPreferenceTextFormat(
            (int)swUserPreferenceTextFormat_e.swDetailingDimensionTextFormat,
            (int)swUserPreferenceOption_e.swDetailingHoleDimension) as ITextFormat;
        var heights=new double[points.Length+2];
        var columns=new[]{"孔号","X 位置","Y 位置","规格"};
        var widths=new double[columns.Length];
        const double line=Rules.HoleTableMinimumText*1.35,padding=2*Rules.HoleTablePadding;
        heights[1]=Math.Max(Rules.CoordinateMinHeight,line+padding);
        double width=Rules.CompanyColumnPitch;
        try
        {
            using var measure=font!=null && Rules.Positive(font.CharHeight)?new TableFontMeasure():null;
            var ratio=measure==null?0:Rules.HoleTableMinimumText/font.CharHeight;
            void Measure(int index,string value)
            {
                if(measure!=null) widths[index]=Math.Max(widths[index],measure.Line(value,font)*ratio+padding);
            }
            for(int c=0;c<columns.Length;c++) Measure(c,columns[c]);
            var digits="F"+Rules.RequiredTableDigits(points);
            for(int i=0;i<points.Length;i++)
            {
                stop.ThrowIfCancellationRequested();
                var cell=specs[i].Split('\n');
                heights[i+2]=heights[i+1]+Math.Max(Rules.CoordinateMinHeight,line*cell.Length+padding);
                Measure(0,(i+1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                Measure(1,(points[i].X*1000).ToString(digits,System.Globalization.CultureInfo.InvariantCulture));
                Measure(2,(points[i].Y*1000).ToString(digits,System.Globalization.CultureInfo.InvariantCulture));
                foreach(var text in cell) Measure(3,text);
            }
            width=Math.Max(width,widths.Sum());
        }
        catch(Exception ex) when(ex is ArgumentException or System.Runtime.InteropServices.ExternalException
            and not System.Runtime.InteropServices.COMException)
        {
            for(int i=0;i<specs.Length;i++)
                heights[i+2]=heights[i+1]+Math.Max(Rules.CoordinateMinHeight,line*specs[i].Split('\n').Length+padding);
            TraceTable("D130c 模型规格字形度量不可用，按标准列组和规格行高预留。");
        }
        var layout=PlanColumns(width,heights);
        if(layout.Length==0 && fixedTableObstacles!=null) layout=PlanColumns(width,heights,blocks:fixedTableObstacles);
        TraceTable($"D130c 建表前首页净空 · 候选 {points.Length} · 预留 {width*1000:F2}×{heights.Last()*1000:F2} 毫米 · 分栏 {layout.Length}");
        if(layout.Length==0) return (false,default);
        var first=layout[0];
        return (true,new DrawingBounds(first.Left,first.Top-first.Height,first.Left+first.Width,first.Top));
    }

    // 同一次未变更的原生表只读一次行列与锁。所有试排在内存按逻辑行处理，写回用原生行号。
    private sealed class PrintSizes
    {
        internal double[] Width,Height;
        internal bool[] ColumnLock,RowLock;
        internal HoleRows Rows;
        internal double[] Cumulative(double[] values)
        {
            var result=new double[values.Length+1];
            for(int i=0;i<values.Length;i++)
                result[i+1]=result[i]+values[Rows.Physical(i)];
            return result;
        }
    }

    private PrintSizes ReadPrintSizes(ITableAnnotation table,TablePrint p)
    {
        var clock=System.Diagnostics.Stopwatch.StartNew();
        int w=p.Widths.Length,h=p.Heights.Length;
        var sizes=new PrintSizes{Rows=new HoleRows(new[]{table}),Width=new double[w],Height=new double[h],
            ColumnLock=new bool[w],RowLock=new bool[h]};
        for(int c=0;c<w;c++)
        {
            if(table.get_ColumnHidden(c)) { sizes.ColumnLock[c]=true; continue; }
            sizes.Width[c]=table.GetColumnWidth(c);
            sizes.ColumnLock[c]=table.GetLockColumnWidth(c);
        }
        for(int r=0;r<h;r++)
        {
            stop.ThrowIfCancellationRequested();
            sizes.Height[r]=table.GetRowHeight(r);
            sizes.RowLock[r]=table.GetLockRowHeight(r);
        }
        TraceTable($"D130c 读行列和锁 {h} 行 {w} 列 · {clock.ElapsedMilliseconds} 毫秒");
        return sizes;
    }

    private bool PrintedCapacityShort(PrintSizes sizes,TablePrint p)
    {
        if(!Rules.Positive(p.Smallest)) return false;
        double Lower(double current,double requested,bool locked) =>
            locked || requested<=0 ? current:Math.Min(current,requested);
        double width=sizes.Width.Select((w,c)=>Lower(w,p.MinWidths[c],sizes.ColumnLock[c])).Sum();
        var h=sizes.Height.Select((v,r)=>Lower(v,Math.Max(Rules.CoordinateMinHeight,p.MinHeights[r]),
            sizes.RowLock[r] || p.MinHeights[r]<=0)).ToArray();
        if(!Rules.Positive(width) || !h.All(Rules.Positive)) return false;
        bool fits=FitsOptimisticColumns(width,sizes.Cumulative(h));
        TraceTable($"D130c 收紧前容量核对 · 最小试排宽高 {width*1000:F2}×{h.Sum()*1000:F2} 毫米 · 可排 {fits}");
        return !fits;
    }

    // 先验证整表可排，再按每栏实际短缺选择改动；只采用再次试排通过的子集。
    private bool LimitTableWrites(PrintSizes s,double[] widths,double[] heights)
    {
        var compact=PlanColumns(widths.Sum(),s.Cumulative(heights));
        if(compact.Length==0) return false;
        var trial=(double[])s.Height.Clone();
        var header=s.Rows.Physical(0);
        trial[header]=heights[header];
        foreach(var col in compact)
        {
            var indices=Enumerable.Range(col.First,col.Last-col.First+1).Select(s.Rows.Physical).ToArray();
            // 原栏的 Height 是已用高度。另求同一水平区间内，到下一栏、障碍或图框的可用垂直距离。
            var bottom=tableFrame.Bottom;
            foreach(var block in tableObstacles.Concat(TableClearance))
                if(block.Left<col.Left+col.Width && block.Right>col.Left && block.Top<=col.Top-col.Height+1e-9)
                    bottom=Math.Max(bottom,block.Top);
            foreach(var other in compact)
                if(other.Left<col.Left+col.Width && other.Left+other.Width>col.Left &&
                    other.Top<=col.Top-col.Height+1e-9) bottom=Math.Max(bottom,other.Top+Rules.CoordinateGap);
            var need=trial[header]+indices.Sum(r=>trial[r])-(col.Top-bottom);
            foreach(var r in indices.OrderByDescending(r=>trial[r]-heights[r]))
            {
                if(need<=0) break;
                need-=trial[r]-heights[r];
                trial[r]=heights[r];
            }
        }
        var cuts=compact.Select(c=>c.Last).ToArray();
        if(PlanColumns(widths.Sum(),s.Cumulative(trial),cuts).Length==0) return false;
        // 在同样的图框、表头、文字和净空约束下逐列恢复可保留的原宽。
        var original=(double[])widths.Clone();
        foreach(var c in Enumerable.Range(0,widths.Length).Where(c=>widths[c]<s.Width[c])
            .OrderBy(c=>s.Width[c]-widths[c]))
        {
            widths[c]=s.Width[c];
            if(PlanColumns(widths.Sum(),s.Cumulative(trial),cuts).Length==0) widths[c]=original[c];
        }
        if(trial[header]<s.Height[header])
        {
            trial[header]=s.Height[header];
            if(PlanColumns(widths.Sum(),s.Cumulative(trial),cuts).Length==0) trial[header]=heights[header];
        }
        bool reduced=!widths.SequenceEqual(original) || !trial.SequenceEqual(heights);
        trial.CopyTo(heights,0);
        return reduced;
    }

    // 仅用于 InsertHoleTable3 的初始锚点；正式表的行高和列宽插入后才可读取。
    private DrawingBounds InitialTableSpace()
    {
        var h=Rules.CoordinateMinHeight;
        var rows=new[]{0d,h,h*2};
        var plan=PlanColumns(Rules.CoordinateColumnPitch,rows);
        // 模板实际宽度可收紧，不能仅因初始占位宽度不足而拒绝试排。
        var anchorWidth=Rules.MinimumHoleTableWidth;
        if(plan.Length==0) plan=PlanColumns(anchorWidth,rows);
        if(plan.Length==0 && fixedTableObstacles!=null)
            plan=PlanColumns(anchorWidth,rows,blocks:fixedTableObstacles);
        if(plan.Length==0) return default;
        var c=plan[0];
        return new DrawingBounds(c.Left,c.Top-c.Height,c.Left+c.Width,c.Top);
    }

    private static (int Start,int End) PieceRange(ITableAnnotation t,int pieces,int rows)
    {
        if(pieces==1) return (0,rows-1);
        int index=0,count=0,start=0,end=0;
        var split=t.GetSplitInformation(ref index,ref count,ref start,ref end);
        return split==(int)swTableSplitDirection_e.swTableSplit_Horizontal ? (start,end) : (-1,-1);
    }

    private static DrawingBounds ColumnBounds(ITableAnnotation table,IAnnotation annotation,double width,double height) =>
        DrawingAssemblyAudit.BalloonTableBounds(table,annotation,width,height);

    // 先读完整逻辑表并在内存中确定所有分割点。已有分栏放得下时只定位，不合并重拆。
    private bool PlaceColumns(IHoleTable native,IView view)
    {
        var clock=System.Diagnostics.Stopwatch.StartNew();
        var name=view.GetName2();
        var pieces=Pieces(native);
        if(pieces.Length==0) return RejectTable("原生孔表没有可用分栏");
        var rows=pieces[0].RowCount;
        if(rows<2 || rows!=pieces[0].TotalRowCount || pieces.Any(t=>t.Anchored))
            return RejectTable("孔表行数、可见性或锚点不可用");
        // 正式孔表首行占表头高度。以完整行段及逐孔实显回读为准，兼容未返回表头样式的原生表。
        var originalDigits=native.GetHoleLocationPrecision();
        var layout=new HoleRows(pieces);
        var ends=pieces.Select(t=>layout.Range(t,pieces.Length)).OrderBy(r=>r.Start).ToArray();
        if(!Rules.CoversRows(rows-1,ends)) return RejectTable("原始分栏缺行或重叠");
        int[] cuts=ends.Select(e=>e.End).ToArray();
        bool Merge()
        {
            if(pieces.Length==1) return true;
            stop.ThrowIfCancellationRequested();
            if(!pieces[0].Merge((int)swTableMergeLocations_e.swTableMerge_All)) return false;
            pieces=Pieces(native);
            if(pieces.Length==1) layout=new HoleRows(pieces);
            cuts=new[]{rows-1};
            return pieces.Length==1 && pieces[0].RowCount==rows && !pieces[0].Anchored;
        }
        var plan=Array.Empty<Rules.TableColumn>();
        bool provisional=false;
        bool nativeSizeOnly=false;
        bool limited=false;
        // 原生行高可能被钳制。仅在实测仍不合格时补剩余行列，不提前缩小文字。
        for(int pass=0;pass<4;pass++)
        {
            stop.ThrowIfCancellationRequested();
            if(pass!=0)
            {
                if(!Merge()) return RejectTable("未能合并本次新建的孔表分栏");
                try
                {
                    if(!CompactTable(native,pieces[0],name,pass==3,pass==1,out limited)) return false;
                }
                catch(FontMeasureFailure)
                {
                    // 首次测量在所有写操作之前。变更后的内容若无法复核，不能误判为单纯布局问题。
                    if(pass!=1 || resizedTables.ContainsKey(name)) return RejectTable("调整过的孔表无法复核文字");
                    nativeSizeOnly=true;
                }
                pieces=Pieces(native);
                if(pieces.Length!=1) return RejectTable("收紧行列后原生表自动拆分，需核对行号");
            }
            var root=pieces[0];
            if(root.RowCount!=rows || root.TotalRowCount!=rows || native.GetHoleLocationPrecision()<originalDigits)
                return RejectTable("孔表排版后行数或精度变化");
            double width=pieces.Max(TableWidth);
            var heights=new double[rows+1];
            for(int row=0;row<rows;row++)
            {
                var h=root.GetRowHeight(layout.Physical(row));
                if(!Rules.Positive(h)) return RejectTable("孔表行高无效");
                heights[row+1]=heights[row]+h;
            }
            var font=root.GetTextFormat();
            if(font==null || !Rules.Positive(font.CharHeight)) return RejectTable("无法核实孔表字高");
            TraceTable($"D130c {name} · 试排 {pass+1} · 数据 {rows-1} 行 · 原生宽高 {width*1000:F2}×{heights[rows]*1000:F2} · 表头 {heights[1]*1000:F2} · 字高 {font.CharHeight*1000:F3} 毫米");
            if(font.CharHeight<Rules.HoleTableMinimumText-Rules.HoleTableSizeTolerance)
            {
                if(pass>0) return RejectTable("原生孔表字高不足 2.5 毫米");
                continue;
            }
            if(cuts.Length>1) plan=PlanColumns(width,heights,cuts);
            if(plan.Length==0) plan=PlanColumns(width,heights);
            if(plan.Length!=0) break;
            if(pass>=1 && fixedTableObstacles!=null)
            {
                plan=PlanColumns(width,heights,blocks:fixedTableObstacles);
                if(plan.Length!=0) { provisional=true; break; }
            }
            if(pass==1 && !limited) pass=2;
            if(nativeSizeOnly || pass==2 && font.CharHeight<=Rules.HoleTableMinimumText+Rules.HoleTableSizeTolerance) break;
        }
        if(plan.Length==0) return RejectTable(nativeSizeOnly?"按原生行列实测尺寸，同页无完整分栏方案":"按实显内容收紧行列和字高后，同页无完整分栏方案");
        var splitAt=clock.ElapsedMilliseconds;
        if(!cuts.SequenceEqual(plan.Select(c=>c.Last)) && !Merge()) return RejectTable("原生孔表无法重新分配行段");
        if(pieces.Length==1)
        {
            for(int i=0;i<plan.Length-1;i++)
            {
                stop.ThrowIfCancellationRequested();
                var tail=pieces.SingleOrDefault(t=>layout.Range(t,pieces.Length).End==rows-1);
                if(tail==null || tail.Split((int)swTableSplitLocations_e.swTableSplit_AfterRow,layout.Physical(plan[i].Last))==null)
                    return RejectTable($"第 {i+1} 栏原生按行拆分未成功");
                pieces=Pieces(native);
                if(pieces.Length!=i+2) return RejectTable("原生分栏数量不符");
            }
        }
        TraceTable($"D130c {name} · 分栏 {pieces.Length} 栏 · 拆分与重读 {clock.ElapsedMilliseconds-splitAt} 毫秒");
        var parts=pieces.Select(t=>(Table:t,Range:layout.Range(t,pieces.Length))).OrderBy(p=>p.Range.Start).ToArray();
        if(!Rules.CoversRows(rows-1,parts.Select(p=>p.Range).ToArray()) ||
            !parts.Select(p=>p.Range.End).SequenceEqual(plan.Select(c=>c.Last)))
            return RejectTable("实际分割点与整表试排不一致");
        for(int i=0;i<parts.Length;i++)
        {
            stop.ThrowIfCancellationRequested();
            var column=parts[i].Table;
            var slot=plan[i];
            if(column.Anchored || column.GetAnnotation() is not IAnnotation a ||
                a.GetPosition() is not double[] pos || pos.Length<2) return RejectTable("无法读取分栏锚点");
            var width=TableWidth(column);
            var height=column.GetRowHeight(layout.Physical(0));
            for(int r=slot.First;r<=slot.Last;r++) height+=column.GetRowHeight(layout.Physical(r));
            var actual=ColumnBounds(column,a,width,height);
            const double eps=Rules.HoleTableSizeTolerance;
            if(!actual.Valid || width>slot.Width+eps || height>slot.Height+eps)
                return RejectTable($"第 {i+1} 栏尺寸变化，实显 {width*1000:F3}×{height*1000:F3} 毫米");
            var dx=slot.Left-actual.Left;
            var dy=slot.Top-actual.Top;
            if(Math.Abs(dx)>eps || Math.Abs(dy)>eps)
            {
                if(!a.SetPosition2(pos[0]+dx,pos[1]+dy,0)) return RejectTable("无法定位孔表分栏");
                actual=ColumnBounds(column,a,width,height);
            }
            if(!actual.Valid || Math.Abs(slot.Left-actual.Left)>eps || Math.Abs(slot.Top-actual.Top)>eps ||
                TableClearance.Any(r=>r.Intersects(actual,eps))) return RejectTable("孔表分栏位置或净空回读不符");
            placedColumns.Add(actual);
        }
        if(provisional) tableObstacles=fixedTableObstacles;
        TraceTable($"D130c {name} · 分栏末行 {string.Join(",",plan.Select(c=>c.Last))} · 联动调整投影 {provisional} · 排版 {clock.ElapsedMilliseconds} 毫秒");
        return true;
    }
}
