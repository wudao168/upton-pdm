#nullable enable annotations

using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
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

    // 每个实显坐标只可对应一个模型孔口。重复占用时两行都待核，其余行可独立承接。
    internal static int[] UniqueTableRowIndices((double X,double Y)[] available,(double X,double Y)[] rows)
    {
        var indices=MatchTableRows(available,rows);
        if(indices.Length==rows.Length) return indices;
        indices=rows.Select(row=>MatchTableRows(available,new[]{row}).DefaultIfEmpty(-1).Single()).ToArray();
        var repeated=new HashSet<int>(indices.Where(i=>i>=0).GroupBy(i=>i).Where(g=>g.Count()>1).Select(g=>g.Key));
        for(int i=0;i<indices.Length;i++) if(repeated.Contains(indices[i])) indices[i]=-1;
        return indices;
    }

    internal static string HolePageIndex(int number)=>$"孔位及规格见第 {number} 页孔表";
    internal static string SourcePageIndex(string view)=>$"对应第 1 页 {view}";

    // 同页孔表尺寸均用图纸米，不随主图比例换算。
    internal const double HoleTableMinimumText=.0025;
    internal const double HoleTablePadding=.0006;
    internal const double MinimumHoleTableWidth=4*(HoleTableMinimumText+2*HoleTablePadding);
    internal const double HoleTableSizeTolerance=1e-7;

    internal static string HoleTableSpecText(string? text) =>
        Regex.Replace(NoteText(text).Replace('−','-').Replace('∅','⌀').Replace('Φ','⌀').Replace('φ','⌀'),
            @"\s+", " ").Trim();

    // 表格行已按实际孔口、模型规格及终止验证。这里只接受能完整解析的单孔螺纹文字。
    private static readonly Regex TableThreadLabel=new(
        @"^M\s*(?<major>\d+(?:[.,]\d+)?)(?:\s*[xX×]\s*(?<pitch>\d+(?:[.,]\d+)?))?(?:\s*-\s*(?<grade>\d+[A-Za-z]))?(?:\s*(?:(?<through>通孔?|完全贯穿|贯穿|THRU)|(?:深度?|↧|DEPTH)\s*(?<depth>\d+(?:[.,]\d+)?)))?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    internal static bool IsSingleThreadText(string text)=>!string.IsNullOrWhiteSpace(text) && TableThreadLabel.IsMatch(HoleTableSpecText(text));
    internal static bool BareMetricThread(string text)=>Regex.IsMatch(HoleTableSpecText(text),
        @"^M\s*\d+([.,]\d+)?$",RegexOptions.IgnoreCase);
    // 公制螺纹大径为毫米。只解析不带节距、深度、等级及公差的单孔简称。
    internal static double BareThreadMajor(string text)
    {
        var match=TableThreadLabel.Match(HoleTableSpecText(text));
        return match.Success && BareMetricThread(text) && double.TryParse(match.Groups["major"].Value.Replace(',','.'),
            NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var size)?size*.001:0;
    }
    internal static string? CosmeticNominal(string text)
    {
        var match=Regex.Match(HoleTableSpecText(text),@"^(?:[⌀Ø]|<MOD-DIAM>)\s*(\d+(?:[.,]\d+)?)$");
        return match.Success?"M"+match.Groups[1].Value:null;
    }

    internal static bool TableThreadCopy(string original,string verifiedRow)
    {
        var match=TableThreadLabel.Match(HoleTableSpecText(original));
        if(!match.Success) return false;
        var size="M"+match.Groups["major"].Value;
        if(match.Groups["pitch"].Success) size+="X"+match.Groups["pitch"].Value;
        var row=HoleTableSpecText(verifiedRow);
        if(!HasThreadSize(row,size)) return false;
        var grade=match.Groups["grade"].Value;
        if(grade.Length!=0 && !Regex.IsMatch(ThreadPortion(row),@"-\s*"+Regex.Escape(grade)+@"(?![a-zA-Z0-9])")) return false;
        if(match.Groups["through"].Success) return VerifiedThreadLabel(row,size,0,TapExtent.Through,grade);
        if(!match.Groups["depth"].Success) return true;
        return double.TryParse(match.Groups["depth"].Value.Replace(',','.'),NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,out var depth) && VerifiedThreadLabel(row,size,depth*.001,TapExtent.Depth,grade);
    }

    // 当前孔与模型核完规格后，另核对新表排版前带出的独立上下偏差、配合和螺纹等级。
    // 页内重排、等价字形、空白和数值末尾零不改变控制量。同一控制项仍须保留方向和大小写。
    internal static string HoleTableSpecControls(string? text)
    {
        var shown=HoleTableSpecText(text);
        const string number=@"\d+(?:[.,]\d+)?";
        string Normalize(Match m)
        {
            var value=Regex.Replace(m.Value,@"\s","").Replace(',','.');
            return Regex.Replace(value,number,n=>
                decimal.TryParse(n.Value,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var d)
                    ? d.ToString("0.############################",CultureInfo.InvariantCulture):n.Value);
        }
        // 匹配有符号的偏差以及独立配合代号，排除规格前的数量横线。
        var values=Regex.Matches(shown,$@"[+±]\s*{number}|(?<![\p{{L}}\p{{N}}])-\s*{number}(?![\d.,]|\s*[⌀A-Za-z])").Cast<Match>()
            .Concat(Regex.Matches(shown,@"(?i:(?<![A-Z])(?:JS|[A-LN-Z])\s*(?:0[1-9]|1[0-8]|[1-9])(?![A-Z0-9.])|(?<![.\d])\d{1,2}[A-Z](?=\s|$))").Cast<Match>())
            .Select(Normalize).OrderBy(value=>value,StringComparer.Ordinal);
        return string.Join("|",values);
    }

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
