using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 分栏共用原生总行号。布局统一用 0 表示表头，1..N 表示数据，读写时再换回原生下标。
    private sealed class HoleRows
    {
        internal readonly int Count,Tag,X,Y,Size;
        internal readonly bool Bottom;
        internal readonly ITableAnnotation[] Owners;
        internal readonly int[] Columns;
        internal int Physical(int logical) => Rules.PhysicalHoleRow(Count,Bottom,logical);
        internal (int Start,int End) Range(ITableAnnotation piece,int pieces)
        {
            var (first,last)=PieceRange(piece,pieces,Count);
            return Rules.HoleDataRange(Count,Bottom,first,last);
        }
        internal string Cell(int logical,int col,string[,] read=null)
        {
            var row=Physical(logical);
            return (read?[row,col]??Owners[logical].get_DisplayedText2(row,col,false)??"").Trim();
        }

        internal HoleRows(ITableAnnotation[] pieces)
        {
            if(pieces.Length==0) throw new DrawingToolException("无法读取原生分栏对象");
            var t=pieces[0];
            Count=t.RowCount;
            var width=t.ColumnCount;
            if(Count<2 || width<4 || Count!=t.TotalRowCount || t.GetHeaderCount()>1)
                throw new DrawingToolException($"原生孔表行列或表头不支持，行 {Count}/{t.TotalRowCount}，列 {width}，表头 {t.GetHeaderCount()}");
            var types=Enumerable.Range(0,width).Select(i=>(swTableColumnTypes_e)t.GetColumnType2(i,false)).ToArray();
            int Find(swTableColumnTypes_e type)=>types.Count(v=>v==type)>1?-2:Array.IndexOf(types,type);
            Tag=Find(swTableColumnTypes_e.swHoleTableColumnType_Tag);
            X=Find(swTableColumnTypes_e.swHoleTableColumnType_XLocation);
            Y=Find(swTableColumnTypes_e.swHoleTableColumnType_YLocation);
            Size=Find(swTableColumnTypes_e.swHoleTableColumnType_Size);
            // 部分旧模板没有列类型元数据，仅沿用原四列顺序，并继续核对实显和实体。
            if(Tag==-1 && X==-1 && Y==-1 && Size==-1 && width==4) (Tag,X,Y,Size)=(0,1,2,3);
            var fields=new[]{Tag,X,Y,Size};
            if(fields.Any(c=>c<0) || fields.Distinct().Count()!=4 ||
                pieces.Any(p=>p.RowCount!=Count || p.TotalRowCount!=Count || p.ColumnCount!=width ||
                    fields.Any(c=>p.get_ColumnHidden(c))))
                throw new DrawingToolException($"孔号、X、Y、规格列不可见或不唯一，列号 {string.Join(",",fields)}");
            var sorted=pieces.OrderBy(p=>PieceRange(p,pieces.Length,Count).Start).ToArray();
            bool Data(ITableAnnotation piece,int row) => ParseCoordinate(piece.get_DisplayedText2(row,X,false),out _) &&
                ParseCoordinate(piece.get_DisplayedText2(row,Y,false),out _);
            var first=Data(sorted[0],0);
            var last=Data(sorted[sorted.Length-1],Count-1);
            var style=t.GetHeaderStyle();
            if(first && last) throw new DrawingToolException("首尾都是孔位数据，不能跳过任意一行作为表头");
            Bottom=first || !last && style==(int)swTableHeaderPosition_e.swTableHeader_Bottom;
            Owners=new ITableAnnotation[Count];
            Columns=new int[Count];
            Owners[0]=Bottom?sorted[sorted.Length-1]:sorted[0];
            var next=1;
            for(int i=0;i<sorted.Length;i++)
            {
                var (start,end)=Range(sorted[i],pieces.Length);
                if(start!=next || end<start || end>=Count)
                    throw new DrawingToolException($"分栏 {i+1} 行段 {start}..{end}，预期从第 {next} 个孔开始");
                for(;next<=end;next++) { Owners[next]=sorted[i]; Columns[next]=i+1; }
            }
            if(next!=Count) throw new DrawingToolException($"分栏漏行，从第 {next} 个孔开始");
        }
    }

    private static bool ParseCoordinate(string text,out double value)
    {
        var ok=double.TryParse(text?.Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out value);
        value*=.001;
        return ok && !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private static string TagKey(string tag) => Rules.HoleTagKey(tag);
    private static string AtHole(double x,double y)=>FormattableString.Invariant($"({x*1000:0.#####},{y*1000:0.#####})");
    private static string RowEvidence(IHoleTable native,HoleRows rows,int index,string[,] text=null)
    {
        int actual=rows.Physical(index);
        string tag;
        try { tag=native.CombineTags?"合号":native.get_HoleTag(actual); }
        catch(Exception ex) when(SheetReadError(ex) || ex is ArgumentException) { tag="不可读"; }
        string Cell(int c)=>rows.Cell(index,c,text).Replace('\r',' ').Replace('\n',' ');
        return $"第 {rows.Columns[index]} 栏 · 数据行 {index} · 原生行 {actual} · 孔号「{Cell(rows.Tag)}」原生「{tag}」"+
            $" · X「{Cell(rows.X)}」Y「{Cell(rows.Y)}」· 规格「{Cell(rows.Size)}」";
    }

    // 建表后保留轻量值快照，分栏后仍须读真实单元格，不能用快照替代缺行。
    private Dictionary<string,(double X,double Y)> CaptureHoleRows(IHoleTable native,HoleRows rows,string stage)
    {
        var pairs=new Dictionary<string,(double X,double Y)>(StringComparer.Ordinal);
        for(int i=1;i<rows.Count;i++)
        {
            stop.ThrowIfCancellationRequested();
            var tag=TagKey(rows.Cell(i,rows.Tag));
            var validX=ParseCoordinate(rows.Cell(i,rows.X),out var x);
            var validY=ParseCoordinate(rows.Cell(i,rows.Y),out var y);
            string issue=tag.Length==0?"孔号空白":pairs.ContainsKey(tag)?"同号重复":
                !validX?"X 坐标不可读":!validY?"Y 坐标不可读":null;
            if(issue!=null)
            {
                TraceTable($"D130g {stage} {issue} · "+RowEvidence(native,rows,i));
                continue;
            }
            pairs.Add(tag,(x,y));
        }
        TraceTable($"D130g {stage} · 表头{(rows.Bottom?"在下":"在上")} · 数据 {rows.Count-1} · 唯一孔号及坐标 {pairs.Count}");
        return pairs;
    }
}
