using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 每个新表在一次草稿内保留排版前的实显文字。原生更改行列后不得丢掉公差行或改写坐标。
    private sealed class TablePrint
    {
        internal string[,] Text;
        internal double[] Widths,Heights,MinWidths,MinHeights;
        internal double Smallest=double.MaxValue;
        internal Dictionary<(double X,double Y),int> RowsByPosition;
        internal string[] Specifications;
        internal int HeaderRow;
    }

    private readonly Dictionary<string,TablePrint> resizedTables=new(StringComparer.Ordinal);

    // 用实际字体测量单行宽度。按字高归一化，不使用屏幕缩放或当前窗口缩放。
    private sealed class TableFontMeasure : IDisposable
    {
        private readonly Bitmap bitmap=new(1,1);
        private readonly Graphics canvas;
        private readonly StringFormat type=StringFormat.GenericTypographic;
        private readonly Dictionary<(string,FontStyle),(Font Font,double Ascent)> fonts=new();
        private readonly Dictionary<(Font,string),double> lengths=new();
        internal TableFontMeasure() { canvas=Graphics.FromImage(bitmap); canvas.PageUnit=GraphicsUnit.Pixel; }
        internal double Line(string text,ITextFormat format)
        {
            var style=(format.Bold?FontStyle.Bold:FontStyle.Regular)|(format.Italic?FontStyle.Italic:FontStyle.Regular);
            var key=(format.TypeFaceName,style);
            if(!fonts.TryGetValue(key,out var metrics))
            {
                // FontFamily 由缓存的 Font 持有，不能逐个字符串先行释放。每种字形仅取一次基线。
                var created=new Font(key.Item1,100,style,GraphicsUnit.Pixel);
                try
                {
                    var family=created.FontFamily;
                    var ascent=created.Size*family.GetCellAscent(style)/family.GetEmHeight(style);
                    if(!Rules.Positive(ascent)) throw new ArgumentException("孔表字体度量不可用。");
                    fonts.Add(key,metrics=(created,ascent));
                }
                catch { created.Dispose(); throw; }
            }
            var font=metrics.Font;
            if(!lengths.TryGetValue((font,text),out var width))
            {
                var size=canvas.MeasureString(text,font,PointF.Empty,type);
                lengths.Add((font,text),width=size.Width/metrics.Ascent);
            }
            return width*(format.WidthFactor>0?format.WidthFactor:1)*format.CharHeight;
        }
        public void Dispose()
        {
            foreach(var pair in fonts.Values) pair.Font.Dispose();
            type.Dispose(); canvas.Dispose(); bitmap.Dispose();
        }
    }

    // 只在尚未修改原表时允许放弃字形估算。内容、原生格式与实测行列回读失败仍走关联保护。
    private sealed class FontMeasureFailure : Exception
    {
        internal FontMeasureFailure(Exception cause) : base("孔表字形度量不可用",cause) { }
    }

    private TablePrint ReadTablePrint(ITableAnnotation table,bool combinedSize,TablePrint before=null)
    {
        var rows=table.RowCount;
        var columns=table.ColumnCount;
        var basis=table.GetTextFormat();
        var print=new TablePrint{Text=new string[rows,columns],Widths=new double[columns],Heights=new double[rows],
            MinWidths=new double[columns],MinHeights=new double[rows]};
        if(before!=null && (before.Heights.Length!=rows || before.Widths.Length!=columns)) return null;
        TableFontMeasure OpenMeasure()
        {
            try { return new TableFontMeasure(); }
            catch(Exception e) when(e is ArgumentException or System.Runtime.InteropServices.ExternalException)
            {
                TraceTable("D130c 无法初始化字体度量，使用原生行列尺寸。"+e);
                throw new FontMeasureFailure(e);
            }
        }
        using var measure=OpenMeasure();
        for(int col=0;col<columns;col++)
        {
            if(table.get_ColumnHidden(col)) continue;
            for(int row=0;row<rows;row++)
            {
                stop.ThrowIfCancellationRequested();
                var text=print.Text[row,col]=(table.get_DisplayedText2(row,col,false)??"").Replace("\r\n","\n").Replace('\r','\n');
                if(text.Length==0) continue;
                var font=table.GetCellTextFormat(row,col)??basis;
                if(font==null || !Rules.Positive(font.CharHeight)) return null;
                print.Smallest=Math.Min(print.Smallest,font.CharHeight);
                var lines=text.Split('\n');
                // 显式换行、上下偏差与螺纹规格均须占位。最终仍以原生允许的实际尺寸为准。
                double w;
                try { w=lines.Max(line=>measure.Line(line,font))+2*Rules.HoleTablePadding; }
                catch(Exception ex) when(ex is ArgumentException ||
                    ex is System.Runtime.InteropServices.ExternalException and not System.Runtime.InteropServices.COMException)
                {
                    TraceTable($"D130c 第 {row+1} 行第 {col+1} 列字形度量失败，保留原生行列。"+ex);
                    throw new FontMeasureFailure(ex);
                }
                var h=font.CharHeight*1.35*lines.Length+2*Rules.HoleTablePadding;
                var ratio=Math.Min(1,Rules.HoleTableMinimumText/font.CharHeight);
                var padding=2*Rules.HoleTablePadding;
                print.MinWidths[col]=Math.Max(print.MinWidths[col],(w-padding)*ratio+padding);
                print.MinHeights[row]=Math.Max(print.MinHeights[row],Math.Max(Rules.CoordinateMinHeight,(h-padding)*ratio+padding));
                print.Widths[col]=Math.Max(print.Widths[col],w);
                print.Heights[row]=Math.Max(print.Heights[row],Math.Max(Rules.CoordinateMinHeight,h));
            }
        }
        var layout=new HoleRows(new[]{table});
        print.HeaderRow=layout.Physical(0);
        print.RowsByPosition=new Dictionary<(double X,double Y),int>();
        print.Specifications=new string[rows];
        string previousSpec=null;
        for(int i=1;i<rows;i++)
        {
            var row=layout.Physical(i);
            if(!ParseCoordinate(print.Text[row,layout.X],out var x) ||
                !ParseCoordinate(print.Text[row,layout.Y],out var y)) return null;
            var key=(x,y);
            if(print.RowsByPosition.ContainsKey(key)) return null;
            print.RowsByPosition.Add(key,row);
            print.Specifications[row]=EffectiveSpec(print.Text[row,layout.Size],combinedSize,ref previousSpec);
        }
        if(before!=null)
            for(int i=0;i<rows;i++)
            {
                var row=layout.Physical(i);
                if(!OriginalPrintRow(layout,before,i,print.Text[row,layout.X],print.Text[row,layout.Y],out var original))
                    return null;
                for(int c=0;c<columns;c++)
                    if((i==0 || c!=layout.Tag && c!=layout.Size && c!=layout.X && c!=layout.Y) &&
                        print.Text[row,c]!=before.Text[original,c]) return null;
                // 版面采用本次实显文字，独立加工控制仍与首次排版前的同一孔位比较。
                if(i>0) print.Specifications[row]=before.Specifications[original];
            }
        return print.Smallest<double.MaxValue?print:null;
    }

    private static bool OriginalPrintRow(HoleRows layout,TablePrint print,int logical,string x,string y,out int row)
    {
        row=logical==0?print.HeaderRow:layout.Physical(logical);
        return logical==0 || ParseCoordinate(x,out var xx) && ParseCoordinate(y,out var yy) &&
            print.RowsByPosition.TryGetValue((xx,yy),out row);
    }

    private static string PrintedCell(ITableAnnotation table,int row,int column) =>
        (table.get_DisplayedText2(row,column,false)??"").Replace("\r\n","\n").Replace('\r','\n');

    private static string EffectiveSpec(string text,bool combinedSize,ref string last) =>
        combinedSize && string.IsNullOrWhiteSpace(text)?last:(last=text);

    // 历史图仅报告。新表压缩后，比较原生实显内容、纸面字高和允许收紧的下限。
    private bool TablePrintValid(IView view,HoleRows layout,List<string> findings,out string[,] checkedText)
    {
        const double eps=Rules.HoleTableSizeTolerance;
        var name=view.GetName2();
        var table=layout.Owners[0];
        checkedText=null;
        var font=table.GetTextFormat();
        bool Fail(string detail)
        {
            findings.Add(name+" · D130c "+detail+"，请核对孔表可读性。");
            TraceTable($"D130c {name} · {detail}");
            return audit?.Historical==true;
        }
        if(font==null || !(font.CharHeight>=Rules.HoleTableMinimumText-eps))
            return Fail("孔表字高低于 2.5 毫米或不可核实");
        resizedTables.TryGetValue(name,out var required);
        int rows=table.RowCount,columns=table.ColumnCount;
        if(required!=null)
        {
            if(required.Heights.Length<rows || required.Widths.Length!=columns)
                return Fail("调整后孔表行列数发生变化");
            checkedText=new string[rows,columns];
            for(int c=0;c<columns;c++)
                if(required.Widths[c]>0 && (table.get_ColumnHidden(c) || table.GetColumnWidth(c)+eps<required.Widths[c]))
                    return Fail($"孔表第 {c+1} 列实宽不足");
        }
        var matched=new HashSet<int>();
        for(int logical=0;logical<rows;logical++)
        {
            stop.ThrowIfCancellationRequested();
            var r=layout.Physical(logical);
            table=layout.Owners[logical];
            var original=r;
            if(required!=null)
            {
                if(!OriginalPrintRow(layout,required,logical,
                    checkedText[r,layout.X]=PrintedCell(table,r,layout.X),
                    checkedText[r,layout.Y]=PrintedCell(table,r,layout.Y),out original) || !matched.Add(original))
                    return Fail($"第 {layout.Columns[logical]} 栏原生行 {r} 无法唯一对应排版前的坐标");
            }
            double minimumHeight=0;
            for(int c=0;c<columns;c++)
            {
                var cell=table.GetCellTextFormat(r,c)??font;
                if(!(cell.CharHeight>=Rules.HoleTableMinimumText-eps))
                    return Fail($"孔表第 {r+1} 行第 {c+1} 列字高不足 2.5 毫米");
                if(required!=null && required.Text[original,c]!=null)
                {
                    var cellText=checkedText[r,c]??=PrintedCell(table,r,c);
                    if((logical==0 || c!=layout.Tag && c!=layout.Size && c!=layout.X && c!=layout.Y) &&
                        cellText!=required.Text[original,c])
                        return Fail($"第 {layout.Columns[logical]} 栏原生行 {r} 第 {c+1} 列实显文字有变，原「{required.Text[original,c]}」现「{cellText}」");
                    if(cellText.Length>0)
                        minimumHeight=Math.Max(minimumHeight,cell.CharHeight*1.35*cellText.Split('\n').Length+2*Rules.HoleTablePadding);
                }
            }
            if(required!=null && table.GetRowHeight(r)+eps<Math.Min(required.Heights[original],minimumHeight))
                return Fail($"孔表第 {r+1} 行实显文字净空不足");
        }
        return true;
    }

    private bool ReadSpecControls(string view,(double X,double Y) point,string actual,out string previous)
    {
        previous=null;
        if(!resizedTables.TryGetValue(view,out var print) || !print.RowsByPosition.TryGetValue(point,out var row)) return true;
        previous=print.Specifications[row];
        return Rules.HoleTableSpecControls(previous)==Rules.HoleTableSpecControls(actual);
    }

    // 只由 InsertHoleTable3 创建的新表进入本函数。模板文件、全局文字和尺寸格式均不写入。
    private bool CompactTable(IHoleTable native,ITableAnnotation table,string name,bool smaller,bool allowLimit,out bool limited)
    {
        limited=false;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        const int option=(int)swTableRowColSizeChangeBehavior_e.swTableRowColChange_TableSizeCanChange;
        const double min=Rules.HoleTableMinimumText,eps=Rules.HoleTableSizeTolerance;
        resizedTables.TryGetValue(name,out var prior);
        var combinedSize=native.CombineSameSize;
        var print=ReadTablePrint(table,combinedSize,prior);
        if(print==null) return RejectTable("孔表文字或行列变化，无法核实可压缩范围");
        TraceTable($"D130c {name} · 量字 {print.Text.Length} 格 · {clock.ElapsedMilliseconds} 毫秒");
        var sizes=ReadPrintSizes(table,print);
        if(!smaller && prior==null && PrintedCapacityShort(sizes,print))
            return RejectTable("按实显内容和最低允许字高试排仍放不下，跳过不必要的行列写入");
        var format=table.GetTextFormat();
        if(format==null || !Rules.Positive(format.CharHeight)) return RejectTable("未能读取孔表原生字高");
        if((smaller && format.CharHeight>min+eps) || format.CharHeight<min-eps)
        {
            var original=format.CharHeight;
            format.CharHeight=min;
            if(!table.SetTextFormat(false,format)) return RejectTable("仅调整本次孔表文字未被接受");
            var updated=ReadTablePrint(table,combinedSize,print);
            if(updated==null) return RejectTable("调整孔表字高后实显文字与原表不一致");
            print=updated;
            sizes=ReadPrintSizes(table,print);
            TraceTable($"D130c 仅新表字高 {original*1000:F3} → 最小实显 {print.Smallest*1000:F3} 毫米");
        }
        if(print.Smallest<min-eps) return RejectTable("孔表存在低于纸面最小字高的单元格");
        // 不解锁模板指定的行列，不让相邻列吸收变化。原生下限可能高于请求值。
        double[] Targets(double[] current,double[] target,bool[] locks,double[] previous)
        {
            var result=(double[])current.Clone();
            for(int i=0;i<result.Length;i++)
            {
                target[i]=Math.Min(current[i],target[i]);
                if(locks[i] || target[i]<=0 || current[i]-target[i]<=eps ||
                    previous!=null && target[i]>=previous[i]-eps) continue;
                result[i]=target[i];
            }
            return result;
        }
        var widths=Targets(sizes.Width,print.Widths,sizes.ColumnLock,prior?.Widths);
        var heights=Targets(sizes.Height,print.Heights,sizes.RowLock,prior?.Heights);
        var planAt=clock.ElapsedMilliseconds;
        limited=allowLimit && LimitTableWrites(sizes,widths,heights);
        TraceTable($"D130c {name} · 行列内存试排 {clock.ElapsedMilliseconds-planAt} 毫秒 · 减少写入 {limited}");
        // 保存真正请求的下限。未写行在原生钳制导致的第二次收紧时仍可参与，已写行不重复请求。
        if(limited)
        {
            for(int i=0;i<heights.Length;i++)
                if(heights[i]==sizes.Height[i] && print.Heights[i]>0) print.Heights[i]=sizes.Height[i];
            for(int i=0;i<widths.Length;i++)
                if(widths[i]==sizes.Width[i] && print.Widths[i]>0) print.Widths[i]=sizes.Width[i];
        }
        int writes=0,columns=0;
        bool updates=native.EnableUpdate;
        var writeAt=clock.ElapsedMilliseconds;
        void Batch()
        {
            if(writes++==0 && updates) native.EnableUpdate=false;
        }
        try
        {
            for(int c=0;c<widths.Length;c++)
            {
                stop.ThrowIfCancellationRequested();
                if(!(widths[c]<sizes.Width[c]-eps)) continue;
                Batch();
                columns++;
                table.SetColumnWidth(c,widths[c],option);
            }
            for(int r=0;r<heights.Length;r++)
            {
                stop.ThrowIfCancellationRequested();
                if(!(heights[r]<sizes.Height[r]-eps)) continue;
                Batch();
                table.SetRowHeight(r,heights[r],option);
            }
        }
        finally
        {
            var updateAt=clock.ElapsedMilliseconds;
            if(writes!=0 && updates) native.EnableUpdate=true;
            TraceTable($"D130c {name} · 写 {columns} 列 {writes-columns} 行 {updateAt-writeAt} 毫秒 · 恢复更新 {(writes!=0 && updates?1:0)} 次 {clock.ElapsedMilliseconds-updateAt} 毫秒");
        }
        resizedTables[name]=print;
        TraceTable($"D130c {name} · 收紧行列 {writes} 项 · 最小字高 {print.Smallest*1000:F3} 毫米");
        return true;
    }
}
