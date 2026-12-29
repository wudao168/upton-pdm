#nullable enable annotations

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal const string HoleTableSheetName="孔表";
    internal static bool CanAppendHoleSheet(string[] original,bool spaceShort,bool attempted) =>
        spaceShort && !attempted && original.Length>0 &&
        !original.Contains(HoleTableSheetName,StringComparer.OrdinalIgnoreCase);

    // 只允许本次生成器登记的一个尾页。旧图、既有模板页和同名自定义页均不能被替换或重排。
    internal static bool OutputSheetsMatch(string[] original,string[] current,bool appended) =>
        original.Length!=0 && (appended
            ? CanAppendHoleSheet(original,true,false) && original.Append(HoleTableSheetName).SequenceEqual(current)
            : original.SequenceEqual(current));

    // 行序可与模型边的遍历顺序不同。调用方先用 X/Y 成对匹配，之后才核对对应的模型圆口。
    internal static bool CorrespondingOpenings(double[][] first,double[][] second) =>
        first.Length>0 && first.Length==second.Length && first.Select((axis,i)=>SameOpening(axis,second[i])).All(same=>same);

    internal static string HolePageIndex(int number)=>$"孔位及规格见第 {number} 页孔表";
    internal static string SourcePageIndex(string view)=>$"对应第 1 页 {view}";

    // 同页孔表尺寸均用图纸米，不随主图比例换算。
    internal const double HoleTableMinimumText=.0025;
    internal const double HoleTablePadding=.0006;
    internal const double MinimumHoleTableWidth=4*(HoleTableMinimumText+2*HoleTablePadding);
    internal const double HoleTableSizeTolerance=1e-7;

    // 带一个表头的物理行转成连续数据行。分割区间为首尾均包含的整表行号。
    internal static int PhysicalHoleRow(int count,bool bottom,int logical) =>
        !bottom?logical:logical==0?count-1:logical-1;

    internal static (int Start,int End) HoleDataRange(int count,bool bottom,int first,int last)
    {
        if(count<2 || first<0 || last<first || last>=count) return (-1,-1);
        var start=bottom?first+1:Math.Max(first,1);
        var end=bottom?Math.Min(last+1,count-1):last;
        return start<=end?(start,end):(-1,-1);
    }

    internal static string HoleTagKey(string tag) => (tag??"").Trim().Trim('\u200B','\uFEFF').Trim();

    internal readonly struct TableColumn
    {
        internal TableColumn(double left,double top,double width,double height,int first,int last)
        { Left=left; Top=top; Width=width; Height=height; First=first; Last=last; }
        internal double Left {get;}
        internal double Top {get;}
        internal double Width {get;}
        internal double Height {get;}
        internal int First {get;}
        internal int Last {get;}
    }

    private sealed class TableRun
    {
        internal readonly TableColumn Column;
        internal readonly TableRun? Previous;
        internal TableRun(TableColumn column,TableRun? previous) { Column=column; Previous=previous; }
    }

    // D130c 按整表求解后才拆原生表。每个候选横坐标保留不同栏数可覆盖的最远连续行，
    // 下一个栏位只能接在净距足够的前一列之后。同列允许在固定障碍上下分段，段段计入表头。
    internal static TableColumn[] PlanTableColumns(
        (double L,double B,double R,double T) frame,(double L,double B,double R,double T)[] obstacles,
        double width,double[]? cumulative,int[]? fixedEnds=null,CancellationToken stop=default)
    {
        const double eps=1e-9;
        var empty=Array.Empty<TableColumn>();
        if(cumulative==null || cumulative.Length<3 || !Positive(width) ||
            frame.R-frame.L+eps<width || !(frame.T>frame.B) || cumulative[0]!=0) return empty;
        int count=cumulative.Length-2;
        double smallest=double.MaxValue;
        for(int i=1;i<cumulative.Length;i++)
        {
            var h=cumulative[i]-cumulative[i-1];
            if(!Positive(h)) return empty;
            if(i>1) smallest=Math.Min(smallest,h);
        }
        if(fixedEnds!=null && (fixedEnds.Length==0 || fixedEnds[fixedEnds.Length-1]!=count ||
            fixedEnds.Where((end,i)=>end<1 || i>0 && end<=fixedEnds[i-1]).Any())) return empty;
        var header=cumulative[1];
        double pitch=width+CoordinateGap;
        var blocks=obstacles.Where(b=>b.L<frame.R && b.R>frame.L && b.T>frame.B && b.B<frame.T &&
            b.R>b.L && b.T>b.B).OrderByDescending(b=>b.T).ToArray();
        var xValues=new SortedSet<double>();
        void Add(double left,int sign)
        {
            for(int k=0;k<count;k++)
            {
                var x=left+sign*k*pitch;
                if(x<frame.L-eps || x+width>frame.R+eps) break;
                xValues.Add(Math.Round(x,10));
            }
        }
        Add(frame.L,1); Add(frame.R-width,-1);
        foreach(var b in blocks) { Add(b.R,1); Add(b.L-width,-1); }
        // 固定栏优先复用原分割点；普通试排优先用最少的栏。所有比较只使用本次实测快照。
        var xs=xValues.ToArray();
        var capacity=Math.Floor((frame.R-frame.L+CoordinateGap+eps)/pitch)*
            Math.Floor((frame.T-frame.B+eps)/(header+smallest));
        int limit=(int)Math.Min(fixedEnds?.Length??count,capacity);
        if(limit<1) return empty;
        var best=new TableRun?[xs.Length+1][];
        best[0]=new TableRun?[limit+1];
        int prev=0;
        TableRun? result=null;
        for(int i=0;i<xs.Length && limit>0;i++)
        {
            stop.ThrowIfCancellationRequested();
            double x=xs[i];
            while(prev<i && xs[prev]+pitch<=x+eps) prev++;
            var lane=new TableRun?[limit+1];
            Array.Copy(best[prev],lane,limit+1);
            var top=frame.T;
            void Fit(double bottom)
            {
                var available=top-bottom;
                if(available+eps<header+smallest) return;
                for(int n=limit;n>0;n--)
                {
                    var prior=lane[n-1];
                    if(n>1 && prior==null) continue;
                    int first=(prior?.Column.Last??0)+1;
                    if(first>count) continue;
                    int last=fixedEnds==null?LastTableRow(cumulative,first,available):fixedEnds[n-1];
                    if(last<first || last<=(lane[n]?.Column.Last??0)) continue;
                    double height=header+cumulative[last+1]-cumulative[first];
                    if(height>available+eps) continue;
                    lane[n]=new TableRun(new TableColumn(x,top,width,height,first,last),prior);
                    // 栏数相同时优先靠右侧的完整方案，把连续空间留给主投影和引线。
                    if(last==count) { result=lane[n]; limit=n; }
                }
            }
            foreach(var b in blocks)
            {
                if(b.R<=x+eps || b.L>=x+width-eps) continue;
                Fit(b.T);
                top=Math.Min(top,b.B);
                if(top<=frame.B) break;
            }
            Fit(frame.B);
            for(int n=1;n<=limit;n++)
                if((best[i][n]?.Column.Last??0)>(lane[n]?.Column.Last??0)) lane[n]=best[i][n];
            best[i+1]=lane;
        }
        if(result==null) return empty;
        var columns=new Stack<TableColumn>();
        for(TableRun? node=result;node!=null;node=node.Previous) columns.Push(node.Column);
        return columns.ToArray();
    }
}
