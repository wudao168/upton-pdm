#nullable enable

using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // V01～V10 统一按图纸米制坐标计算。仅调整显示位置，不覆盖设计值、孔口说明、公差和关联实体。
    internal static readonly string[] VisualRules =
    {
        "V01 同侧可共线的线性尺寸按层对齐，不让界线交叠",
        "V02 同向平行尺寸保持均匀层距。相邻尺寸共端点时，如箭头仍发生干涉，可尝试同侧的相邻层",
        "V03 短尺寸靠内，长尺寸靠外，外形总尺寸在最外层",
        "V04 水平直径、螺纹和贯穿孔说明优先对齐同侧文字和肩线",
        "V05 同侧引线优先平行、短且同向，保留原生箭尖引用",
        "V06 禁止引线穿字、尺寸文字相互遮挡。仅剩引线交叉时，优先试排不同侧并以原生回读核验",
        "V07 同等可读性优先使用视图四周空闲区域",
        "V08 同组坐标共享零点和基线，沿测量方向错开拥挤读数",
        "V09 保持投影对齐、视图间距，标题栏及图框内侧留白",
        "V10 复开后检查整页和各视图局部，文字与引线冲突单列待核"
    };
    internal const double VisualRowStep=.006;
    // 图号与修订栏保留区。冲突时先移短尺寸，不缩小主图或改变测量基准。
    // 比例分子和分母均未变时复用原生视图边界，避免重新写比例和重建图页。
    internal static bool SameSheetScale(double[]? sheet,double numerator,double denominator) =>
        sheet is { Length:>=4 } && Positive(numerator) && Positive(denominator) &&
        sheet[2]==numerator && sheet[3]==denominator;

    internal static double UpperRailLimit(double height) => height*.90-VisualRowStep/2;
    internal const double VisualGapTolerance=.001;
    internal const double MaxColumnShift=4*VisualRowStep;
    // V02 收紧间距时先腾出内层，扩展间距时先移外层，避免目标被还没移动的邻层占用。
    internal static int VisualMoveOrder(int layer,double current,double target) =>
        current < target ? -layer-1 : layer;
    // V09 投影方向不变。先尝试标准间距，空间受限时仍须保留一层标注净空。
    internal const double ViewOverlapTolerance=.001;
    internal static IEnumerable<double> ProjectionClearance(double overlap,double gap)
    {
        if(!(overlap>ViewOverlapTolerance) || double.IsInfinity(overlap)) yield break;
        yield return overlap+gap;
        if(gap>VisualRowStep*2) yield return overlap+VisualRowStep*2;
        if(gap>VisualRowStep) yield return overlap+VisualRowStep;
    }
    // V06/V09 文字越界时沿页内可用区搜索。只生成位置，不更改原尺寸引用或读数。
    internal static IEnumerable<(double X,double Y)> InsideFrame(double x,double y,double left,double bottom,double right,double top)
    {
        if(!(left<right && bottom<top) || x>=left && x<=right && y>=bottom && y<=top) yield break;
        double ClampTo(double value,double lo,double hi)=>Math.Min(hi,Math.Max(lo,value));
        var cx=ClampTo(x,left,right);
        var cy=ClampTo(y,bottom,top);
        yield return (cx,cy);
        var slideX=x<left || x>right;
        var slideY=y<bottom || y>top;
        for(var n=1;n<=8;n++)
        foreach(var distance in new[]{-n*VisualRowStep,n*VisualRowStep})
        {
            if(slideX && cy+distance>=bottom && cy+distance<=top) yield return (cx,cy+distance);
            if(slideY && cx+distance>=left && cx+distance<=right) yield return (cx+distance,cy);
        }
    }
    // 分层后的总尺寸保持在其所包围的短尺寸之外，不能靠减小间距造成顺序反转。
    internal static bool DimensionsKeepOrder(double start,double end,double otherStart,double otherEnd,double outward)
    {
        if(StrictlyContainsDimension(start,end,otherStart,otherEnd,ContactTolerance))
            return outward>=VisualRowStep-AlignmentTolerance;
        if(StrictlyContainsDimension(otherStart,otherEnd,start,end,ContactTolerance))
            return outward<=AlignmentTolerance-VisualRowStep;
        return true;
    }

    internal static bool IrregularGap(double distance) =>
        distance>AlignmentTolerance && Math.Abs(distance-VisualRowStep)>VisualGapTolerance;

    internal static bool ColumnCandidate(bool diameter,bool hole,bool ordinate,double angle,double width) =>
        !ordinate && (diameter || hole) && Math.Abs(Math.Sin(angle))<.05 && Positive(width) && width<=10*VisualRowStep;
    internal static bool ValidOutlineRange(bool bounded,bool closed,bool periodic,double first,double last) =>
        bounded && !closed && !periodic && !double.IsInfinity(first) && !double.IsInfinity(last) && last>first;

    // 对共享端点或彼此分离的尺寸分配同一层。嵌套或相交时，任何较长区间不得进入其内层。
    internal static int[] VisualLayers((double Start,double End)[] spans)
    {
        var result=new int[spans.Length];
        var order=Enumerable.Range(0,spans.Length).OrderBy(i=>spans[i].End-spans[i].Start)
            .ThenBy(i=>spans[i].Start).ToArray();
        for(int i=0;i<order.Length;i++)
        {
            var n=order[i];
            var a=spans[n];
            for(int k=0;k<i;k++)
            {
                var m=order[k];
                var b=spans[m];
                if(!ShareLinearRail(a.Start,a.End,b.Start,b.End))
                    result[n]=Math.Max(result[n],result[m]+1);
            }
        }
        return result;
    }

    // SW 2022 的孔向导在读取定义时会访问本地数据文件。仅复用本次 STA 操作中同一特征的有效定义。
    // 不跨重建、关闭或复开复用，对抑制状态未知、已抑制及失败读取不登记有效证据。
    internal static bool ReadActiveWizard(bool wizard,bool[]? suppressed) =>
        wizard && suppressed is { Length:1 } && !suppressed[0];

    internal sealed class DefinitionReads<TKey,TValue> where TKey:class where TValue:class
    {
        private readonly Dictionary<TKey,TValue> known=new();
        internal int Reads { get; private set; }
        internal int Reused { get; private set; }
        internal TValue? Get(TKey feature,Func<TKey,TValue?> read)
        {
            if(known.TryGetValue(feature,out var found)) { Reused++; return found; }
            Reads++;
            var value=read(feature);
            if(value!=null) known.Add(feature,value);
            return value;
        }
        internal void Clear()=>known.Clear();
    }

    // 主投影的实体左边和底边保留在模型坐标中，仅在缺少显式设计基准时供后续投影使用。
    // 反向投影在纸面上可能对应右边或顶边，仍须以目标视图的可见实体复核。
    internal static bool ProjectedBoundary(bool sameView,bool centered,
        double projected,double low,double high,double scale) =>
        !sameView && !centered && Positive(scale) && high>low &&
        Math.Min(Math.Abs(projected-low),Math.Abs(projected-high))<=StationTolerance*scale;

    // 顶点分段和重影不改变轮廓。任意一个内部台阶、间隙或非边界线均不得作为简单矩形省略。
    internal static bool RectanglePerimeter(IEnumerable<(double X,double Y,double U,double V)> segments,
        double left,double bottom,double right,double top,double tolerance)
    {
        if(!Positive(tolerance) || !(right-left>2*tolerance && top-bottom>2*tolerance)) return false;
        var sides=Enumerable.Range(0,4).Select(_=>new List<(double Min,double Max)>()).ToArray();
        foreach(var (x,y,u,v) in segments)
        {
            bool At(double a,double b,double at)=>Math.Abs(a-at)<=tolerance && Math.Abs(b-at)<=tolerance;
            int side=At(y,v,bottom)?0:At(y,v,top)?1:At(x,u,left)?2:At(x,u,right)?3:-1;
            if(side<0) return false;
            var a=side<2?x:y;
            var b=side<2?u:v;
            if(double.IsNaN(a) || double.IsNaN(b)) return false;
            sides[side].Add((Math.Min(a,b),Math.Max(a,b)));
        }
        for(var i=0;i<4;i++)
        {
            var low=i<2?left:bottom;
            var high=i<2?right:top;
            var end=low;
            foreach(var span in sides[i].OrderBy(p=>p.Min))
            {
                if(span.Min<low-tolerance || span.Max>high+tolerance || span.Min>end+tolerance) return false;
                end=Math.Max(end,span.Max);
            }
            if(end<high-tolerance) return false;
        }
        return true;
    }

    internal static bool RetryHoleEdge(bool placed,bool rowAvailable,bool vertex) =>
        !placed && rowAvailable && vertex;

    internal static int RouteCost(bool throughText,bool crossesLeader) =>
        (throughText?LeaderTextCost:0)+(crossesLeader?2:0);

    // L07～L11 六盛全量复验。公共基准、投影精简及来源约束同时用于生成和复核。
    internal static bool ReuseThroughLocation(bool bothLocated,bool through,bool singleWall,
        bool stepped,bool sameModelAndConfiguration,bool oppositeMatched) =>
        bothLocated && through && singleWall && !stepped && sameModelAndConfiguration && oppositeMatched;
    internal static bool RequireBoreSection(bool commonPilot,bool reverse,int cutTypes,bool blind) =>
        commonPilot || blind || reverse && cutTypes>1;
    internal static bool PlainPlateProjection(bool created,bool rectangle,bool independent,
        bool thicknessShown,bool widthShown,bool carriesDesignInfo) =>
        created && rectangle && independent && thicknessShown && widthShown && !carriesDesignInfo;
    internal static int ModelDimensionMask(int marked,int toleranced,bool automatic) =>
        automatic ? marked | toleranced : marked;
    internal static bool NeedsSlotLocation(bool aligned,bool firstLocated,bool secondLocated,bool pitchDefined) =>
        !(firstLocated && secondLocated) && (!aligned || !pitchDefined || !(firstLocated || secondLocated));
    // 同侧候选的引线方向往往相近。仅需避让引线时，先从不同侧尝试。
    internal static int LeaderSide(double x,double y,double left,double bottom,double right,double top)
    {
        var dx=(x-(left+right)/2)/Math.Max(StationTolerance,right-left);
        var dy=(y-(bottom+top)/2)/Math.Max(StationTolerance,top-bottom);
        return Math.Abs(dx)>=Math.Abs(dy) ? (dx<0 ? 0 : 1) : (dy<0 ? 2 : 3);
    }

    internal static bool RouteAgain(bool crossesText,bool routed,bool crossesLeader) =>
        crossesText || routed && crossesLeader;
    internal static bool ConfirmSlotDatum(bool visible,bool attached,double measured,double origin,double point,double scale) =>
        visible && attached && Positive(scale) && Positive(measured) &&
        Math.Abs(Math.Abs(point-origin)/scale-measured)<=StationTolerance;

    // H01～H06：按模型、配置、加工面、孔轴逐孔核对。位置与规格分开，
    // 同轴沉孔只占一个位置。孔表计划、已创建、保存后逐对读回是不同状态。
    // H01 普通孔、螺纹孔、沉孔及长圆孔分别建账。相同坐标可共用一条已核实的尺寸。
    // H02 对每个孔分别验证 X、Y 与实际基准。H03 阵列只豁免已确证的成员。
    internal static bool RingLocation(bool full,bool pitchCircle,bool orientation,bool center) =>
        full && pitchCircle && orientation && center;
    internal static bool ConfirmedPhase(string text,int count,double start,double diameter) =>
        Regex.IsMatch(text,@"分度\s*\d+(?:\.\d+)?\s*°") &&
        Regex.IsMatch(text,@"首孔自右向逆时针\s*\d+(?:\.\d+)?\s*°") && MatchesIndex(text,count,start,diameter);
    internal static bool RowLocation(bool verifiedPitch,bool locatedStart,bool transverse) =>
        verifiedPitch && locatedStart && transverse;
    internal static string MissingHole(string kind,int number,bool x,bool y) =>
        x && y ? "" : kind+" "+number+" 缺"+(x?" Y":y?" X":" X、Y")+" 定位";
    // H04 孔表给出全量坐标，主图代表位置必须按原计划独立验收。
    // H05 回读失败只补缺项，同零点分侧、分层，不能以首末孔成功替代整组成功。
    internal static int[] PendingLocations(double[] expected,double[] confirmed,double scale) =>
        Enumerable.Range(0,expected.Length).Where(i=>!LocationCovered(expected[i],confirmed,scale)).ToArray();
    // H05 原生整排失败而子排已核实，按站位差集在同侧另一排补齐。不得因孔表已有坐标就放弃主图未完成项。
    internal static int[] MissingRow(double[] planned,int[] written,double scale) =>
        PendingLocations(planned,written.Select(i=>planned[i]).ToArray(),scale);
    // 局部放大必须同时容纳原零点与当前孔，不能换用图框、裁剪边界或相邻孔作为新基准。
    internal static (double Radius,double Num,double Den) LocationDetail(double scale,double distance,double diameter)
    {
        if(!Positive(scale) || !Positive(distance) || !Positive(diameter)) return default;
        var next=PreferredScales.Reverse().FirstOrDefault(s=>s.Numerator/s.Denominator>scale &&
            diameter*s.Numerator/s.Denominator>=DetailCrowdingGap);
        return next.Denominator>0 ? (distance/2+diameter,next.Numerator,next.Denominator) : default;
    }
    // H06 重开后逐孔报告缺项，保留原图及其他零件的独立处理。
    internal const string HoleCoverageFinding="未核实同基准的尺寸或阵列引用，请核对孔心并补标。";
    internal const string MainPlanFinding="主图仍缺计划定位，请核对同基准尺寸链。";

    // 最少充分视图。只精简空模板新建的重复正投影。轮廓、加工标注、尺寸、依赖任一未核实均保留。
    internal static bool RedundantProjection(bool generated,bool rotational,bool sameProfile,bool covered,
        bool dependent,bool uniqueInfo) => generated && rotational && sameProfile && covered && !dependent && !uniqueInfo;
    internal const string RepeatedProjection="此投影未提供独立加工信息，且轴向尺寸已有标注，可合并视图。";
    // L02 同一视图可有多种独立沉孔。逐规格确认，正反面都先试原生合注，禁止跨共用底孔合并。
    internal static bool SimpleRecessGroup(bool sharedPilot,bool end,double mouth,double bore,double depth,int count) =>
        !sharedPilot && count>0 && end && HasCounterboreDimensions(mouth,bore,depth);
    // 已明确两侧加工方向、底孔终止、大小径及深度的沉孔优先在孔口合注。证据不足或关联失败时保留剖视。
    internal static bool PreferRecessNote(bool qualified,bool confirmedEnd,bool complete,bool associated) =>
        !qualified && confirmedEnd && complete && associated;
    internal static string DoubleRecess(double pilot,double front,double depth,double back,double reverseDepth)
    {
        if(!HasCounterboreDimensions(front,pilot,depth) || !HasCounterboreDimensions(back,pilot,reverseDepth)) return "";
        var first=CounterboreCallout(1,pilot,front,depth,"通",false,false);
        var second=CounterboreCallout(1,pilot,back,reverseDepth,"通",true,false);
        return first+" "+second.Substring(second.IndexOf("反面",StringComparison.Ordinal));
    }

    // 空白模板自动选向按三个标准正投影的外接长×宽比较，等面积先用原前视，正反同幅再看孔口。
    // 不比较不同缩放下的纸面面积，不旋转模型、改写模板或把轴测、剖面、局部图当作主视图。
    // L06 标准三视图失败，仅空白模板、投影法一致且无残留视图时才尝试前视加两个关联投影。
    internal static bool RetryProjection(bool blank,bool sameProjection,bool empty) => blank && sameProjection && empty;
    internal static int MainProjectionAxis(double[] span)
    {
        if(span.Length!=3 || !span.All(Positive)) return -1;
        return new[]{2,1,0}.OrderByDescending(i=>span[(i+1)%3]*span[(i+2)%3]).First();
    }
    internal static double ProjectionArea(double width,double height,double scale) =>
        Positive(width) && Positive(height) && Positive(scale) ? width*height/(scale*scale) : 0;
    internal const string MainAreaFinding="其他正投影视图的画幅大于主视图，请核对主视方向。";

    // 普通非对称件的孔、螺纹孔和沉孔共用真实边。X 从左起、Y 从底起。倒角切掉左下角时两轴分别取点。
    // 已核实的跨视图基准、显式设计基准及受保护公差优先。无法关联实体时保留原尺寸并提醒。
    internal static double LowerDatum(bool horizontal,double left,double bottom,double? common) =>
        common ?? (horizontal ? left : bottom);
    // 总宽已存在且可见对称轴经过中点时，省去同一端面至中心的普通半宽，保留独立特征和公差。
    internal static bool RedundantHalfWidth(double low,double high,double start,double end,double tolerance) =>
        high-low>4*tolerance && tolerance>0 &&
        (SameLinearExtent(low,(low+high)/2,start,end,tolerance) ||
         SameLinearExtent((low+high)/2,high,start,end,tolerance));
    internal const string LowerDatumFinding="非对称件孔位默认从左侧和底部定位，请核对起始实体及公共基准。";
    internal static bool LocationCovered(double target,double[] stations,double scale) =>
        Positive(scale) && stations.Any(s=>Math.Abs(target-s)<=StationTolerance*scale);
    internal const string UnlocatedHoleFinding="部分孔位未核实水平或竖直定位，请核对孔心、尺寸链或坐标表。";
    // 板件大面朝向仍优先核实端面面积和真实轮廓。
    internal const double PlateThicknessRatio = .25;
    internal const double PlateAreaFraction = .30;
    internal static int PlateAxis(double[] span)
    {
        if (span.Length!=3 || !span.All(Positive)) return -1;
        var axis=Array.IndexOf(span,span.Min());
        return span[axis]<=PlateThicknessRatio*Math.Min(span[(axis+1)%3],span[(axis+2)%3]) ? axis : -1;
    }

    internal static bool BroadFace(double area,double envelope,int straightEdges) =>
        Positive(area) && Positive(envelope) && area>=PlateAreaFraction*envelope && straightEdges>=2;

    // 剖切优先用主视图。仅当真实通孔、台肩和反面开口已按同一轴核实时，才可省略专用于剖切的反向投影。
    internal static bool SectionFromPilot(double[]? mouth,double[]? opening,double[]? normal,double[]? matrix) =>
        SameOpening(mouth,opening) && ProjectionCosine(normal,matrix)<0 && TrueShape(ProjectionCosine(normal,matrix));

    // 完整均布孔圈按实际相对孔心建立关联直径，保留孔数量与方向证据。缺位和分组孔圈沿用独立校验。
    // 同组通孔的反面只能按本次读取的每个孔壁另一端圆边一一核实，不能仅比较孔径、数量和节圆。
    internal static bool SameRingExits(double[][] exits,double[][] openings) =>
        exits.Length>=3 && SameThroughOpenings(exits,openings);

    // CL04 只认同页同源同配置的贯穿孔。正面已核实精确数量和通盲时，辅助反向投影不再重复要求标注。
    // 叉形双耳只在贯穿两侧同轴等径圆柱且中间无材料遮挡时，按实际另一外端圆边核对。
    internal static bool SameThroughOpenings(double[][] exits,double[][] openings) =>
        exits.Length>0 && exits.Length==openings.Length &&
        exits.All(exit=>openings.Count(o=>SameOpening(exit,o))==1) &&
        openings.All(o=>exits.Count(exit=>SameOpening(exit,o))==1);

    // 主尺寸优先放在主视图。外径取同轴外圆真实值，核实两侧轮廓和关联尺寸后才隐藏端面重复项。
    internal static bool MainProfileSpan(double projected,double scale,double outside) =>
        Positive(scale) && Positive(outside) && Math.Abs(projected/scale-outside)<=StationTolerance;
    internal const string MainProfileFinding="主体外径在主视图可见，请优先在主视图标注。";

    // 同圈孔的规格与“圆周均布”同一条，孔数不重复。节圆和首孔方向另作定位，不能以孔径代替节圆。
    internal const string PitchCircleSuffix = "圆周均布";
    internal static string WithDistribution(string text,bool uniform) =>
        uniform && !text.Contains(PitchCircleSuffix) ? (text+" "+PitchCircleSuffix).TrimStart() : text;
    // R02 孔口合注用穿过孔心的原生双箭头直径线，折线外端水平排字，毫米图不写单位。
    // 正面以大孔实圆为测量值。反面只见底孔时测量可见底孔，保留反面标识。双端保留两端深度。
    internal const string RecessStyleFinding="沉孔应采用穿心双箭头直径尺寸，文字水平，按底孔、沉孔、深度顺序合注，省略毫米单位。";
    internal static bool RecessUnits(string text)=>Regex.IsMatch(text,@"mm|毫米",RegexOptions.IgnoreCase);
    internal static (string Prefix,string Suffix) RecessParts(string text,double measured,bool reverse)
    {
        if(!Positive(measured) || !RecessSymbol(text) || RecessUnits(text) || text.Contains("待核对")) return ("","");
        var marker=text.IndexOf("⌴ ⌀",StringComparison.Ordinal);
        if(marker<0) return ("","");
        var offset=reverse?text.IndexOf('⌀')+1:marker+3;
        var value=(measured*1000).ToString("0.###",CultureInfo.InvariantCulture);
        if(offset<1 || offset+value.Length>=text.Length ||
            text.Substring(offset,value.Length)!=value || text[offset+value.Length]!=' ') return ("","");
        return (NativeNote(text.Substring(0,offset)),NativeNote(text.Substring(offset+value.Length)));
    }

    // 孔径和同值的轴向长度不能互相替代。剖面线性直径的两条尺寸界线必须与该孔轴两侧的真实壁线重合。
    internal const string IncompleteBoreFinding = "孔径未完整表达，请用可见孔口或过孔轴剖视标出两侧孔壁和台肩深度。";
    internal static bool AcrossBore(double start,double end,double center,double diameter,double scale,double tolerance)
    {
        if (!Positive(diameter) || !Positive(scale) || !(tolerance>=0)) return false;
        var radius=diameter*scale/2;
        return Math.Min(start,end)<center && Math.Max(start,end)>center &&
            SameLinearExtent(start,end,center-radius,center+radius,tolerance);
    }

    internal static bool SectionContacts(double[][] lines,bool horizontal,double first,double last,
        double contact,double gap,double tolerance)
    {
        var axis=horizontal?0:1;
        var cross=1-axis;
        bool Linked(double at) => lines.Any(line=>{
            var i=line.Length-6;
            return i>=0 && Math.Abs(at-line[i+axis])<=tolerance && Math.Abs(at-line[i+axis+3])<=tolerance &&
                Math.Abs(line[i+cross]-line[i+cross+3])>tolerance &&
                WitnessReachesEdge(at,at,line[i+cross],line[i+cross+3],contact,contact,gap);
        });
        return Math.Abs(first-last)>tolerance && Linked(first) && Linked(last);
    }

    // 只核尺寸界线的实体站位，不限制尺寸文字、尺寸线或外置箭头的位置。
    internal static bool OutsideProfile(double low,double high,double start,double end,double tolerance) =>
        low<high && tolerance>=0 && (Math.Min(start,end)<low-tolerance || Math.Max(start,end)>high+tolerance);

    internal static bool RecessArrows(double[]? a,double[]? b,double x,double y,double diameter,double scale)
    {
        if(a==null || b==null || a.Length<2 || b.Length<2 || !Positive(diameter) || !Positive(scale)) return false;
        var dx=a[0]-b[0];
        var dy=a[1]-b[1];
        return Math.Abs((a[0]+b[0])/2-x)<=StationTolerance && Math.Abs((a[1]+b[1])/2-y)<=StationTolerance &&
            Math.Abs(Math.Sqrt(dx*dx+dy*dy)/scale-diameter)<=StationTolerance;
    }
    // 柱形沉孔统一为 Ø小孔 ⌴ Ø大孔 ↧深度。已核实通底孔采用简写，盲孔保留底孔深度，反面须明示。
    internal static string CounterboreCallout(int count,double pilot,double mouth,double depth,string end,bool reverse,bool uniform)
    {
        if(count<1 || !Positive(pilot) || !(mouth>pilot) || !Positive(mouth) || !Positive(depth)) return "";
        string Mm(double metres)=>(metres*1000).ToString("0.###",CultureInfo.InvariantCulture);
        var termination=Regex.Replace(end.Trim(),@"\s*(?:mm|毫米)\s*$","",RegexOptions.IgnoreCase);
        var tail=termination is "通" or "贯穿" ? "" : termination.Length==0 ? "（通盲待核对）" :
            " "+Regex.Replace(termination,@"^深\s*","↧");
        return WithDistribution((count>1 ? count+"-" : "")+"⌀"+Mm(pilot)+tail+
            (reverse ? " 反面" : " ")+"⌴ ⌀"+Mm(mouth)+" ↧"+Mm(depth),uniform && count>=3);
    }
    internal static bool RecessSymbol(string text)=>text.Contains("⌴") || text.Contains("<HOLE-SPOT>");

    // R02 只接受同一孔的两级圆柱壁。两个可识别的向导来源不一致时，须继续核实。
    internal static int SectionQuantity(int previous,string prefix)
    {
        var separator=prefix.IndexOf('-');
        var count=separator>0 && int.TryParse(prefix.Substring(0,separator),NumberStyles.None,
            CultureInfo.InvariantCulture,out var parsed) && parsed>0 ? parsed : 1;
        return previous==0 || previous==count ? count : -1;
    }

    internal static string? RecessOwner(string? mouthOwner,string? pilotOwner) =>
        mouthOwner==null || pilotOwner==null || string.Equals(mouthOwner,pilotOwner,StringComparison.OrdinalIgnoreCase)
            ? mouthOwner ?? pilotOwner : null;
    // 尺寸文字与引线必须留有净空，优先消除穿字，再减少引线相交。生成、移动和自检采用同一避让边界。
    internal const int LeaderTextCost=12;
    internal const double LeaderTextClearance=.00035;
    internal static bool PitchCircleLabel(string? text) =>
        !string.IsNullOrEmpty(text) && (text!.Contains(PitchCircleSuffix) || Regex.IsMatch(text,@"PCD|节圆",RegexOptions.IgnoreCase));

    // L05 先完成主投影中心线，再读取对称基准。生成与复开自检使用同一组已落图的中心线。
    // L05 首个可靠实体会确定该模型方向的公共基准，生成和自检均按相同顺序核对。
    internal static int DatumViewOrder(bool front,bool side,bool top) => front ? 0 : side ? 1 : top ? 2 : 3;

    // 六盛 755 张零件图对照。L01～L03 的引用判定集中于本类，L04～L06 复用
    // SectionFromPilot、SectionDisplayMatches、MirrorStations、StartsViewChain 等现行规则。
    // 仅登记可通过模型验证的做法，不复刻原图中的局部零点、标注坐标及公差。
    internal static readonly (string Id, string Requirement)[] LiuShengDrawingStandards =
    {
        ("L01", "孔心草图基准线须在真形视图通过实孔中心且覆盖孔口，孔径不能代替两向定位"),
        ("L02", "同面分规格合注沉孔，区分反面和深度，共用底孔的双端台肩分别核对"),
        ("L03", "左下角缺角时分别用左、下外形实体定位，禁止以倒角内端作零点"),
        ("L04", "优先从主视图穿孔轴剖切，优先同向对齐、共剖多孔，完整合注能表达时少加剖视"),
        ("L05", "投影按模型和配置继承对应方向的基准，对称孔排用可见中心线和真实孔心距"),
        ("L06", "主辅投影优先等比，单侧超过八项才联动同图其他侧的可合并定位尺寸")
    };

    // 2026-12-13 范斯特、楚硕 SO31 确认项。生成和自检共用本类各分文件的几何及语义判定。
    // HS08 断裂画法、HS09 修订云线暂缓。图号及例图数据只可用于验收。
    internal static readonly (string Id, string Requirement)[] HuDrawingStandards =
    {
        ("HS01", "共同实体基准下按孔排就近分侧，保留零位"),
        ("HS02", "密集孔位与规格分区，优先避免文字与引线交叉"),
        ("HS03", "优先一条经过孔轴的剖切线表达多个孔型"),
        ("HS04", "双端同轴孔按本端孔口和台肩标注，贯通段不重复"),
        ("HS05", "按折弯加工面分别定位，真距与展开尺寸分离"),
        ("HS06", "相同加工面的等规格腰形孔只标一组槽宽和端圆心距，注明数量，逐孔保留定位和设计公差"),
        ("HS07", "仅放大拥挤的重复细节，核对母图、倍率、适用数量和重复尺寸"),
        ("HS10", "外肩和外径同图，内肩与内径优先同轴纵剖"),
        ("HS11", "互补剖视按实际旋转角核对标题与投影"),
        ("HS12", "有独立加工信息才补另一端视图"),
        ("HS13", "保护销孔专用定位的适用面和公差"),
        ("HS14", "单侧穿透与整件贯穿分组"),
        ("HS15", "区分配套螺母与板上攻牙"),
        ("HS16", "螺套孔按安装要求分组，螺套长度不可作底孔深度"),
        ("HS17", "孔类仅允许完整等分圆周，禁止拆组均布。槽与台阶另核对组间、组内与总数"),
        ("HS18", "沿周倒角保留连续范围，独立角点另行计数"),
        ("HS19", "跨页按模型、配置、实体和范围核查，仅提示不删除"),
        ("HS20", "对角孔按实际孔对保留规格、面别和深度")
    };

    private const double StraightSlotAngleTolerance = Math.PI / 180;
    private const double ChamferAngleTolerance = Math.PI / 3600;
    private const double DirectionAgreement = 0.999;

    // CL01 / CL13 坐标和节距均为模型米。逐站核对，不能将平均值作为设计节距。
    internal const double StationTolerance = 0.000001;
    private static bool Positive(double x) => x > 0 && !double.IsInfinity(x);
    internal static bool EqualStations(double[] stations, out double pitch)
    {
        pitch = 0;
        if (stations.Length < MinimumChainHoleCount) return false;
        var step = stations[1] - stations[0];
        if (!Positive(step) || step <= StationTolerance) return false;
        for (var index = 1; index < stations.Length; index++)
            if (!(Math.Abs(stations[index] - stations[index-1] - step) <= StationTolerance &&
                Math.Abs(stations[index] - stations[0] - step * index) <= StationTolerance)) return false;
        pitch = step;
        return true;
    }

    // CL01 / CL02 仅绕实测公共轴，核对半径、逐项分度、首孔角度及末孔至首孔的闭合。
    // 圆形特征先按真实轴心、孔口面及半径核对整圈，再决定是否采用直角坐标。
    // 同一沉孔的内外圆只计一个孔心。奇数孔无对径孔时保留节圆、分度和首孔说明。
    // 整组同规格孔必须一次通过，不能挑选子集、等分组中心或忽略缺孔。
    internal static bool EqualBoltCircle((double X, double Y)[] offsets, out double diameter, out double start)
    {
        diameter = start = 0;
        if (offsets.Length < 3) return false;
        var radii = offsets.Select(p => Math.Sqrt(p.X*p.X + p.Y*p.Y)).ToArray();
        var radius = radii[0];
        if (!Positive(radius) || radius <= StationTolerance ||
            radii.Any(r => !(Math.Abs(r - radius) <= StationTolerance))) return false;
        var angles = offsets.Select(p => (Math.Atan2(p.Y, p.X) + 2*Math.PI) % (2*Math.PI)).OrderBy(x => x).ToArray();
        var step = 2*Math.PI / angles.Length;
        for (var i = 0; i < angles.Length; i++)
        {
            var next = i+1 == angles.Length ? angles[0]+2*Math.PI : angles[i+1];
            if (!(Math.Abs(next - angles[i] - step)*radius <= StationTolerance)) return false;
        }
        diameter = radius*2;
        start = (step - angles[0])*radius <= StationTolerance ? 0 : angles[0]*180/Math.PI;
        return true;
    }

    internal static string PatternNumber(double number) => number.ToString("0.######", CultureInfo.InvariantCulture);
    internal static string PitchPrefix(int count, double pitch) =>
        (count-1).ToString(CultureInfo.InvariantCulture) + "×" + PatternNumber(pitch*1000) + "=";

    internal static readonly Regex PitchExpression = new Regex(
        @"(?<![\d.])(?<n>\d+)\s*[*xX×]\s*(?<p>\d+(?:\.\d+)?)\s*[=＝]\s*(?<s>\d+(?:\.\d+)?)", RegexOptions.Compiled);
    internal static bool MatchesPitch(Match expression, int count, double pitch, double span)
    {
        bool Number(string name, out double value) =>
            double.TryParse(expression.Groups[name].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
            Positive(value);
        return expression.Success && Number("n", out var n) && n >= 2 && Number("p", out var p) && Number("s", out var s) &&
            Math.Abs(n*p-s) <= StationTolerance*1000 && (count == 0 || count == n+1) &&
            (pitch == 0 || Math.Abs(p/1000-pitch) <= StationTolerance) &&
            (span == 0 || Math.Abs(s/1000-span) <= StationTolerance);
    }

    // 旧图偶有节距在前。只有实体证实孔数、节距和总跨时才认可该次序，新图始终输出间隔数在前。
    internal static bool MatchesExistingRow(Match expression, int count, double pitch, double span)
    {
        if (count < MinimumChainHoleCount || !Positive(pitch) || !Positive(span)) return false;
        if (MatchesPitch(expression,count,pitch,span)) return true;
        if (!MatchesPitch(expression,0,0,span)) return false;
        return double.TryParse(expression.Groups["p"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
            && n == count-1 && double.TryParse(expression.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mm)
            && Math.Abs(mm/1000-pitch) <= StationTolerance;
    }

    // CL13 缺少可安全补写的原生跨度时，用孔口关联的括号参考值，不改设计尺寸或原点。
    internal static string ReferencePitch(int count,double pitch) =>
        "均布 (" + PitchPrefix(count,pitch) + PatternNumber((count-1)*pitch*1000) + ")";

    // CL13 同面的直槽可沿法线成列，实距按槽轴正交方向求取，不用纸面水平投影。
    internal static bool SlotStation(double dx, double dy, double ux, double uy, out double offset)
    {
        offset = dx*uy-dy*ux;
        return Math.Abs(ux*ux+uy*uy-1) <= 1e-8 && Math.Abs(dx*ux+dy*uy) <= StationTolerance;
    }

    // CL03 面别和每面数量不能从投影重合推断。保留原文，不将两面数量相加。
    internal static bool SameRecessCallout(string actual,string expected)
    {
        // 去除符号周围空白，不把分开的数值合并成另一个数值。
        const string spaces=@"(?<!\d)\s+|\s+(?!\d)";
        return string.Equals(Regex.Replace(NoteText(actual),spaces,""),Regex.Replace(NoteText(expected),spaces,""),
            StringComparison.Ordinal);
    }

    internal static bool SameRecessWalls(double[]? mouth,double[]? shoulder,double[]? otherMouth,double[]? otherShoulder) =>
        SameOpening(mouth,otherMouth) && SameOpening(shoulder,otherShoulder);
    internal static bool HasFaceScope(string? text) =>
        Regex.IsMatch(text ?? "", "正反|两端|两侧|两面|双面|反面|背面|正面|每面|每侧|每端");
    internal static bool AmbiguousFaceCount(string text) =>
        Regex.IsMatch(text, @"正反|两端|两侧|两面|双面") && Regex.IsMatch(text, @"\d+\s*[-×xX*]\s*(?:[⌀ØΦφ∅]|M\d|<MOD-DIAM>)") &&
        !Regex.IsMatch(text, "各|每[面端侧]|共|合计|总计");

    // CL04 盲孔仅计完整圆柱段，钻尖不计。终止方式不明时不得自动填值。
    // 出图只显示完成后的标注。先按真实孔口、基准和可见弧段筛选，保留原生设计公差。
    // 剖视标题必须按更新后的原生文字范围避让，暂停刷新时不能依据过期范围判定移动失败。
    // 只在同一模型、配置和圆柱壁已确认的情况下复用另一视图的孔口证据。
    // 整件极值不能替代局部孔壁证据。仅在整个孔径内核实通路且存在真实出口时补贯穿说明。
    internal static bool DeferAnnotationDisplay(bool enabled, bool wasUpdating) => enabled && wasUpdating;
    internal static bool TipOnArc(double radius,double distance,double cosine,double sweep,double tolerance) =>
        radius>0 && distance>0 && sweep>0 && tolerance>=0 && Math.Abs(radius-distance)<=tolerance &&
        cosine>=Math.Cos(Math.Min(Math.PI,sweep/2+tolerance/radius));

    // HS14 对台阶或凸台仅检查孔口前与出口后的开敞段。沿同一孔径逐段核对，
    // 每个采样球覆盖整段圆柱，球与材料相交或无法取得精确距离时保留待核实。
    internal static bool ClearStation(double distanceSquared,double radius,double halfStep) =>
        Positive(radius) && Positive(halfStep) && Positive(distanceSquared) &&
        distanceSquared > radius*radius + halfStep*halfStep;

    internal static bool SameBoreStation(double[] mouth,double[] opposite,int axis) =>
        mouth.Length>=7 && opposite.Length>=7 && axis>=0 && axis<3 &&
        TrueShape(mouth[axis+3]) && TrueShape(opposite[axis+3]) &&
        Math.Abs(mouth[6]-opposite[6])<=StationTolerance &&
        Enumerable.Range(0,3).All(j=>j==axis || Math.Abs(mouth[j]-opposite[j])<=StationTolerance);

    // 同半径多圆角必须以实际引线的圆心端点和半径共同定位，不能按半径任选另一段弧。
    internal static bool RadiusCenterMatch(double[] line,double[] center,double radius,double tolerance)
    {
        if (line.Length<10 || center.Length<2 || !(radius>tolerance && tolerance>0)) return false;
        double Distance(int i) => Math.Sqrt(Math.Pow(line[i]-center[0],2)+Math.Pow(line[i+1]-center[1],2));
        var a=Distance(line.Length-6);
        var b=Distance(line.Length-3);
        return Math.Min(a,b)<=tolerance && Math.Abs(Math.Max(a,b)-radius)<=tolerance;
    }

    // 正对孔口的辅助视图，优先核对原生实体。复开后圆边代理不可比时，
    // 必须同时有两处附着、孔径或螺纹引用、实际孔心站位以及另一端的公共基准。
    internal static bool LocatedFromDatum(double start,double end,double center,double datum,int attached,double tolerance) =>
        attached==2 && end>start+tolerance && tolerance>=0 &&
        (Math.Abs(start-center)<=tolerance && Math.Abs(end-datum)<=tolerance ||
         Math.Abs(end-center)<=tolerance && Math.Abs(start-datum)<=tolerance);

    // 已核实的贯穿孔：孔径、上下偏差或配合代号和贯穿在同一个直径标注内，禁止单独拉出贯穿说明。
    internal static bool InlineThrough(string text) => text.TrimStart().StartsWith("贯穿",StringComparison.Ordinal) ||
        text.TrimStart().StartsWith("单侧贯穿",StringComparison.Ordinal);
    internal static bool SeparateThrough(string text) => Regex.IsMatch(text,@"^\s*(?:\d+\s*孔均\s*)?(?:单侧)?贯穿\s*$");
    internal static bool MayAppendEnd(string text,string suffix,string end) =>
        !string.IsNullOrWhiteSpace(end) && string.IsNullOrWhiteSpace(suffix) &&
        !HasFaceScope(text) && !HasSpecialHoleScope(text) &&
        !Regex.IsMatch(text,@"贯穿|通|盲|深|↧|<HOLE-DEPTH>|THRU|DEPTH",RegexOptions.IgnoreCase);

    internal enum HoleEnd { Unknown, Through, Flat, DrillPoint }
    internal static string EndText(HoleEnd end, double depth) =>
        !Positive(depth) ? "" : end == HoleEnd.Through ? "贯穿" :
        end == HoleEnd.Flat || end == HoleEnd.DrillPoint ? "深 " + PatternNumber(depth*1000) : "";

    internal static bool MatchesEnd(string text, HoleEnd end, double depth)
    {
        if (IsSingleWallText(text) || EndText(end,depth).Length == 0) return false;
        var through = Regex.IsMatch(text, @"贯穿|通孔|通透|完全穿透|\bTHRU\b|(?:^|\s)通(?:$|[\s，,])",RegexOptions.IgnoreCase);
        var match = Regex.Match(text, @"(?:深度?|DEP(?:TH)?|↧|<HOLE-DEPTH>)\s*(\d+(?:\.\d+)?)",RegexOptions.IgnoreCase);
        if (end == HoleEnd.Through) return through && !match.Success;
        return !through && match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var mm) && Math.Abs(mm/1000-depth) <= StationTolerance;
    }

    internal static bool MentionsDiameter(string text, double diameter)
    {
        foreach (Match match in Regex.Matches(text, @"(?:[⌀ØΦφ∅]|<MOD-DIAM>)\s*(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase))
            if (double.TryParse(match.Groups[1].Value,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var mm) &&
                Math.Abs(mm/1000-diameter) <= StationTolerance) return true;
        return false;
    }

    internal static bool MatchesIndex(string text, int count, double start, double diameter)
    {
        if (count < 3 || !Positive(diameter)) return false;
        bool Value(string pattern, double expected)
        {
            var match = Regex.Match(text,pattern,RegexOptions.IgnoreCase);
            return !match.Success || double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value) && Math.Abs(value-expected) <= 0.001;
        }
        return Value(@"(\d+)\s*孔均布", count) &&
            (!text.Contains(PitchCircleSuffix) || Value(@"^\s*(\d+)\s*[-×]\s*(?:[⌀ØΦφ∅M]|<MOD-DIAM>)",count)) && Value(@"分度\s*(\d+(?:\.\d+)?)\s*°",360d/count) &&
            Value(@"自右向逆时针\s*(\d+(?:\.\d+)?)\s*°",start) &&
            Value(@"(?:[⌀ØΦφ∅]|<MOD-DIAM>)\s*(\d+(?:\.\d+)?)\s*PCD",diameter*1000) &&
            Value(@"PCD\s*(?:[⌀ØΦφ∅]|<MOD-DIAM>)\s*(\d+(?:\.\d+)?)",diameter*1000);
    }

    // 同图、同特征、同一加工面、同规格且等边的倒角按实际斜边所在位置去重。
    // 同一实体重复返回、同位置的投影重合不得累加。已有独立公差和配合不可隐藏。
    internal static string ChamferPrefix(int count) => count <= 1 ? "" :
        count.ToString(CultureInfo.InvariantCulture)+"-";

    // SW 2022 部分原生倒角复开后，两个系统量的顺序和创建时相反。
    // 仅当已有实际等边斜边尺寸作证据时才允许交换，不能靠数值大小猜角度。
    internal static bool MatchesChamfer(double first,double second,double expected) =>
        Positive(expected) && (Math.Abs(first-expected)<=StationTolerance && IsFortyFiveDegreeChamfer(second) ||
            Math.Abs(second-expected)<=StationTolerance && IsFortyFiveDegreeChamfer(first));

    internal static bool SameChamfer(double width,double height,double depthChange,double size) =>
        Positive(size) && Math.Abs(width-size) <= StationTolerance && Math.Abs(height-size) <= StationTolerance &&
        Math.Abs(depthChange) <= StationTolerance;

    // 剖切线横向时沿纵向对齐母视图。其它补视图优先同列或同行，留白和图框约束始终先满足。
    internal static double AlignmentDistance(double dx,double dy,bool section) =>
        section ? Math.Abs(dx) : Math.Min(Math.Abs(dx),Math.Abs(dy));

    internal const int MaximumLocationRows = 6;

    // HS02 单视图密集时，同一零点的坐标链按纸面间距分到两侧。相近站位优先错开。
    // 直线引出的非零坐标也可能返回通用坐标类型，只核对本排新增的原生尺寸及唯一零位。
    internal static bool OrdinateRowMatches(double[] actual,double[] expected,Func<double,double,bool> equal)
    {
        if (actual.Length!=expected.Length+1 || actual.Count(v=>equal(v,0))!=1) return false;
        return actual.Select(Math.Abs).OrderBy(v=>v).Skip(1).Zip(expected.OrderBy(v=>v),equal).All(match=>match);
    }

    // 坐标身份限定在同一已核验视图。另存时仅图纸文件名改变，保留原生尺寸名与所属草图。
    internal static string OrdinateKey(string? fullName)
    {
        var key=fullName??"";
        var last=key.LastIndexOf('@');
        return last>key.IndexOf('@') && key.EndsWith(".Drawing",StringComparison.OrdinalIgnoreCase)
            ? key.Substring(0,last) : key;
    }

    internal const double StationReadSpace=.0035+2*TextClearance;
    // 仅对无法在两侧容纳的自动补标使用分区。已有设计尺寸、公差和明确指定的坐标零点不裁剪。
    internal const double ReadingPitch=.008;
    internal static bool OverfullStations(double[] offsets)
    {
        if (offsets.Length<=DenseStationThreshold) return false;
        var sorted=offsets.OrderBy(x=>x).ToArray();
        for(int i=2;i<sorted.Length;i++)
            if (sorted[i]-sorted[i-2]<StationReadSpace) return true;
        return false;
    }
    // 密集轴优先避开直径与圆角的文字及引线，再比较站位数与长度。尺寸值和零点始终取原生引用。
    internal const double DensePitch=StationReadSpace+2*TextClearance;
    internal static int[] AutomaticStations(double[] offsets,Func<int,double> penalty)
    {
        var order=Enumerable.Range(0,offsets.Length).OrderBy(i=>offsets[i]).ToArray();
        if (!OverfullStations(offsets)) return order;
        return ReadableStations(offsets,order,penalty,DensePitch,MaximumLocationRows);
    }

    private static int[] ReadableStations(double[] offsets,int[] order,Func<int,double> penalty,double pitch,int target)
    {
        // 先尝试完全不交叉的读数。若覆盖不足，按引线相交次数逐档放宽，仍禁止穿过直径、半径文字。
        var costs=Enumerable.Range(0,offsets.Length).Select(penalty).ToArray();
        var best=Array.Empty<int>();
        foreach(var limit in costs.Where(v=>!double.IsInfinity(v) && !double.IsNaN(v)).Select(Math.Floor).Distinct().OrderBy(v=>v))
        {
            best=FitStations(offsets,order,costs,limit,pitch);
            if(best.Length>=target) break;
        }
        return best;
    }

    private static int[] FitStations(double[] offsets,int[] order,double[] costs,double limit,double pitch=DensePitch)
    {
        var count=new int[order.Length+1];
        var cost=new double[count.Length];
        var from=new int[count.Length];
        for (int n=1;n<=order.Length;n++)
        {
            var i=order[n-1];
            var prior=n-1;
            while(prior>0 && offsets[i]-offsets[order[prior-1]]<pitch) prior--;
            count[n]=count[n-1];
            cost[n]=cost[n-1];
            from[n]=n-1;
            if (Math.Abs(offsets[i])<StationReadSpace) continue;
            var extra=costs[i];
            if (double.IsNaN(extra) || Math.Floor(extra)>limit) continue;
            if(count[prior]+1<count[n] || count[prior]+1==count[n] && cost[prior]+extra>=cost[n]) continue;
            count[n]=count[prior]+1;
            cost[n]=cost[prior]+extra;
            from[n]=prior;
        }
        var result=new List<int>();
        for(int n=order.Length;n>0;n=from[n])
            if(count[n]>count[from[n]]) result.Add(order[n-1]);
        result.Reverse();
        return result.ToArray();
    }
    // 坐标折弯不能挤到下一站文字。保留原生已分开的密集读数，禁止把约 4.4 mm 的均匀间距强拉到 8 mm。
    internal static bool RailClear(double target,double[] otherCenters,double source) =>
        otherCenters.All(stop=>stop<=source || stop-target>=StationReadSpace-ContactTolerance);
    internal static int[] SplitReadings((double Along,double Across)[] ordered,double middle)
    {
        var last=new[]{double.NegativeInfinity,double.NegativeInfinity};
        var sides=new int[ordered.Length];
        for (int i=0;i<ordered.Length;i++)
        {
            var p=ordered[i];
            var side=p.Across<middle ? 0 : 1;
            if (p.Along-last[side]<StationReadSpace && last[1-side]<last[side]) side=1-side;
            last[side]=p.Along;
            sides[i]=side==0 ? -1 : 1;
        }
        return sides;
    }

    // 原生坐标组回读失败后，备用线性标注保留真实站位，优先覆盖两端与最大空档，未覆盖项仍须提示。
    internal static int[] SpreadLocations(double[] offsets)
    {
        if (offsets.Length<=MaximumLocationRows) return Enumerable.Range(0,offsets.Length).ToArray();
        var keep=new List<int>{0};
        while (keep.Count<MaximumLocationRows)
        {
            var next=Enumerable.Range(0,offsets.Length)
                .Select(i=>(Index:i,Gap:keep.Min(j=>Math.Abs(offsets[i]-offsets[j]))))
                .OrderByDescending(p=>p.Gap).First();
            if (next.Gap<StationReadSpace) break;
            keep.Add(next.Index);
        }
        return keep.OrderBy(i=>i).ToArray();
    }

    // 同一视图轮廓同侧超过八条线性尺寸优先收拢相邻尺寸，孔位遵循下方专用规则。
    // 已有公差、功能尺寸、指定坐标零点、总尺寸和独立基准不改写。定位以模型实体为准，禁止相减造数。
    // 密集孔位一律按同一实体基准的 (X,Y) 成对核对。不以两轴分别覆盖或数量相等替代逐孔核对。
    internal const string HoleSheetName = "孔位坐标";
    // 坐标页只标孔号和 X、Y，孔径、螺纹、沉孔深度均由原图的特征尺寸表达。
    // 同一孔表拆栏后每栏都能返回全部数据。行区间必须连续、不重叠，标题不占孔位。
    // 优先利用纸宽按原生行高均分，避免逐行改格式。保留双侧基准和右下标题栏净空。
    internal const double CoordinateColumnPitch=.048;
    internal const double CoordinateRowHeight=.006;
    internal const double NativeRowBudget=.0115;
    internal static bool CoversRows(int rows,(int Start,int End)[] pieces)
    {
        var next=1;
        foreach(var p in pieces.OrderBy(r=>r.Start))
        {
            if(p.Start<0 || Math.Max(1,p.Start)!=next || p.End<next) return false;
            next=p.End+1;
        }
        return rows>0 && next==rows+1;
    }
    internal static (int Columns,int Rows,double Num,double Den) CoordinateLayout(
        int holes,double width,double height,double modelWidth,double modelHeight)
    {
        if(holes<1 || !Positive(modelWidth) || !Positive(modelHeight)) return default;
        var capacity=(int)Math.Floor((height-.060)/CoordinateRowHeight)-1;
        if(capacity<1) return default;
        int natural=Math.Max(1,(int)Math.Floor((height-.065)/NativeRowBudget));
        var cols=Math.Max((int)Math.Ceiling(holes/(double)capacity),
            Math.Min((int)Math.Floor(width*.46/CoordinateColumnPitch),(int)Math.Ceiling(holes/(double)natural)));
        var s=FitScale(Math.Min((width*.86-cols*CoordinateColumnPitch)/modelWidth,
            (height*.64)/modelHeight));
        // 最后一栏若进入图签所在列，优先分配到前面各栏。
        int perColumn=(int)Math.Ceiling(holes/(double)cols);
        if(cols*CoordinateColumnPitch>width*.41 && perColumn<natural)
            perColumn=Math.Min(natural,(holes-1)/Math.Max(1,cols-1));
        return (cols,perColumn,s.Numerator,s.Denominator);
    }
    // L03 孔表原生轴正向应与主投影一致。附页复开后逐孔核对，孔号、行数或有符号坐标
    // 不符时放弃该临时稿，仅重试一次同基准尺寸链。再次自检并保留待人工确认的提示。
    internal const string TableFallback="原生孔表的孔号或坐标未能完整核实，已改用同基准定位尺寸，请逐孔核对密集区域。";
    internal static double[]? PositiveTableAxes(double[]? tips)
    {
        if(tips==null || tips.Length!=8 || tips.Any(v=>double.IsNaN(v)||double.IsInfinity(v))) return null;
        var dx=tips[2]-tips[0];
        var dy=tips[7]-tips[5];
        if(Math.Abs(dx)<=StationTolerance || Math.Abs(dy)<=StationTolerance ||
            Math.Abs(tips[1]-tips[3])>StationTolerance || Math.Abs(tips[4]-tips[6])>StationTolerance ||
            (dx>0 && dy>0)) return null;
        return new[]{tips[4]+Math.Abs(tips[2]-tips[4]),tips[3],tips[6],tips[1]+Math.Abs(tips[7]-tips[1])};
    }
    internal const int CoordinateDigits=3;
    // 孔号以同心最大孔口为界，在图纸空间留出半毫米。仅移动原生编号，保留与表格的关联。
    internal static bool TagTouchesRim(double left,double bottom,double right,double top,double x,double y,double r)
    {
        var dx=Math.Max(0,Math.Max(left-x,x-right));
        var dy=Math.Max(0,Math.Max(bottom-y,y-top));
        return dx*dx+dy*dy<(r+.0005)*(r+.0005);
    }
    internal static bool NeedsHoleTable((double X,double Y)[] holes) =>
        (OverfullStations(holes.Select(p=>p.X).Select(v=>Math.Round(v/StationTolerance)*StationTolerance).Distinct().ToArray()) ||
            OverfullStations(holes.Select(p=>p.Y).Select(v=>Math.Round(v/StationTolerance)*StationTolerance).Distinct().ToArray()));
    internal static bool CompleteHolePairs((double X,double Y)[] expected,(double X,double Y)[] actual)
    {
        if(expected.Length==0 || expected.Length!=actual.Length) return false;
        var used=new HashSet<int>();
        foreach(var row in actual)
        {
            int index=-1;
            for(int i=0;i<expected.Length;i++)
            {
                if(!(Math.Abs(expected[i].X-row.X)<=StationTolerance && Math.Abs(expected[i].Y-row.Y)<=StationTolerance)) continue;
                if(index>=0) return false;
                index=i;
            }
            if(index<0 || !used.Add(index)) return false;
        }
        return true;
    }
    // HS06 只有共同入口和出口（或槽底）已核实的真形槽才可共用规格。定位不参与归并。
    internal static (long Width,long Pitch) SlotSize(double width,double pitch) =>
        ((long)Math.Round(width/StationTolerance),(long)Math.Round(pitch/StationTolerance));
    internal static string RepeatedSizePrefix(int count) => count>1 ? count.ToString(System.Globalization.CultureInfo.InvariantCulture)+"-" : "";
    internal const int ChainSideThreshold = 8;
    internal const int DenseStationThreshold = 20;
    internal static bool PreferChain(int sideCount) => sideCount > ChainSideThreshold;
    // 不按全视图数量触发。已标公差及独立基准不改写，等距孔必须实测节距。
    // 单侧第九个有效尺寸才启动自动尺寸链。既有坐标、共线或相邻两段不单独触发。
    // 按侧独立计数，不合并两侧或两轴。触发后才联动同一视图其他三侧。
    // 只共排相接尺寸或同基准孔位，独立尺寸、总尺寸和公差不强行拼接。
    internal const int ChainPair = 2;

    // CL13 同一视图只作一次决定。单侧超过阈值启动，已经存在的有效坐标排同步到另外三侧。
    // 可共用零点的孔位不在对侧另补普通线性尺寸。外形、独立设计尺寸、公差和不同基准保留。
    internal static bool LinkPerimeter(int singleSide,int existingStations) =>
        StartsViewChain(singleSide,0) || existingStations>=ChainPair;
    // 附页逐孔核对失败时整张临时稿作废，重新生成。不得仅凭数值相等消除尺寸。
    internal static bool RailCoversSpan(bool atDatum,bool firstHole,bool lastHole) =>
        lastHole && (atDatum || firstHole);
    internal static bool MixedPerimeter(int existingStations,bool plainDatumLocation) =>
        LinkPerimeter(0,existingStations) && plainDatumLocation;
    // CL13 同排至少两个站位时，整排失败先在远离原落点的位置重试，再分排。
    // 原生坐标命令没有任何新增读数时才重新框选当前视图。图纸比例、位置、基准均不变。
    internal const int ChainViewportRows=4;
    // 原生零读数时先移落笔点，再做重选、视口更新和补中心标记。
    internal static double[] AlternatePenPositions(double origin,double end) =>
        new[]{origin+(end-origin)/4,origin+(end-origin)*.75};
    internal const string MixedPerimeterFinding="CL13 同一视图四侧的孔位标注混用线性尺寸和坐标尺寸链，请按共同基准统一入链。";
    internal static bool StartsViewChain(int outside,int ordinateReadings) =>
        PreferChain(Math.Max(outside,ordinateReadings));
    internal static bool PreferSideChain(int outside,bool linked) =>
        PreferChain(outside) || linked && outside >= ChainPair;

    // 密集孔位按视图联动 X/Y，同一轴的两侧共享原点。能排开的站位全部优先上图，孔表仍须逐孔核对。
    internal const double MainStationPitch = DensePitch;
    internal const int RailMoveAttempts = 2;

    // 同一模型、配置中，只允许已核实贯通的另一端真实孔口沿用孔表定位。
    // 同轴盲孔、同名特征、相同屏幕坐标均不能代替孔壁和端面证据。
    internal static bool UniqueExit(IEnumerable<double[]> exits,double[]? opening) =>
        exits.Where(e=>SameOpening(e,opening)).Take(2).Count()==1;

    // 原生坐标读数与同排零点必须有界线证明，文字折弯后的坐标不能代替实体站位。
    internal static bool RailWitness(double[][] segments,bool horizontal,double station,double scale) =>
        Positive(scale) && segments.Any(s=>{
            if(s.Length<6) return false;
            var at=s.Length-6+(horizontal?0:1);
            var along=s.Length-6+(horizontal?1:0);
            return Math.Abs(s[at]-station)<=StationTolerance*scale && Math.Abs(s[at+3]-station)<=StationTolerance*scale &&
                Math.Abs(s[along]-s[along+3])>ContactTolerance;
        });
    // 只在有完整孔表的视图内按引线代价分侧。保留较短的引线，换侧不破坏任一侧的成链条件。
    internal static int[] RouteSides(int[] preferred,double[] negative,double[] positive)
    {
        if(preferred.Length!=negative.Length || preferred.Length!=positive.Length) throw new ArgumentException();
        var sides=(int[])preferred.Clone();
        int below=sides.Count(v=>v<0);
        double Saving(int i)=>sides[i]*(positive[i]-negative[i]);
        foreach(int i in Enumerable.Range(0,sides.Length).Where(i=>Saving(i)>0).OrderByDescending(Saving))
        {
            if((sides[i]<0?below:sides.Length-below)<=ChainPair) continue;
            below+=sides[i];
            sides[i]=-sides[i];
        }
        return sides;
    }
    // 完整孔表已安排时，整排被拒才分离相邻孔边；两组均须从同一零点出发。
    internal static IEnumerable<int[]> RetryRows(int count)
    {
        if(count<=ChainPair) yield break;
        var n=Math.Max(ChainPair,(count+1)/2);
        yield return Enumerable.Range(0,n).ToArray();
        yield return Enumerable.Range(count-n,n).ToArray();
    }
    internal static IEnumerable<double> ChainRails(double edge,int side,double offset)
    {
        if(Math.Abs(side)!=1 || !Positive(offset)) yield break;
        for(double level=3;level>=1.5;level-=.5) yield return edge+side*level*offset;
    }
    // 回读时必须同时核对原生零点、方向和目标读数。不得跨组借用另一侧的零点。
    internal static bool StationMatches(double position,double origin,double value,double scale) =>
        Positive(scale) && Math.Abs(Math.Abs(position-origin)-Math.Abs(value)*scale)<=StationTolerance*scale;
    // 草图引用重开后不一定能转换成模型圆边。只有同一投影已关联孔径、两条界线分别到达基准和孔心、
    // 两端原生引用及双箭头跨度同时成立，才允许用投影复核定位。禁止只凭相等的标注值推断。
    internal static bool HoleWitness(double[][] lines,bool x,double origin,double station,double cross,double scale,
        double radius,double gap,int attached)
    {
        if(attached!=2 || !Positive(scale) || !Positive(radius) || !(gap>=0) ||
            !RailWitness(lines,x,origin,scale) || Math.Abs(origin-station)<=StationTolerance*scale) return false;
        return StationTouches(lines,x,station,cross,scale,radius,gap);
    }

    // HS06 无图纸级附件的导入槽长只在两条界线都抵达同一真形槽且该规格已有数量标注时才可消重。
    internal static bool StationTouches(double[][] lines,bool x,double station,double cross,double scale,double radius,double gap)
    {
        return lines.Any(line=>{
            if(line.Length<6) return false;
            var i=line.Length-6+(x?0:1);
            var j=line.Length-6+(x?1:0);
            if(Math.Abs(line[i]-station)>StationTolerance*scale || Math.Abs(line[i+3]-station)>StationTolerance*scale ||
                Math.Abs(line[j]-line[j+3])<=ContactTolerance) return false;
            var distance=Math.Min(Math.Abs(line[j]-cross),Math.Abs(line[j+3]-cross));
            return distance<=radius+gap+ContactTolerance;
        });
    }
    // L01 模型孔心草图线可作为孔位尺寸引用。投影后必须沿坐标方向、以实孔为中点，
    // 两端覆盖孔口，且原生尺寸已从公共基准量至该站。不可用任意穿孔线或文字数值代替。
    // 同一对孔的每条线只投影一次，用同一对端点检验对应孔和另一孔，避免重复读取 COM 对象。
    // L01 对称孔距复开后可能关联到两条孔心草图线。仅在实孔、轴线、跨度均成立时逐端匹配。
    internal static bool TwoHoleAxes(bool firstA,bool firstB,bool secondA,bool secondB) =>
        firstA!=firstB && secondA!=secondB && firstA!=secondA;
    internal static bool HoleSketchAxis(double[]? a,double[]? b,bool horizontal,double x,double y,double diameter,double scale)
    {
        if(a==null || b==null || a.Length<2 || b.Length<2 || !Positive(scale) || !Positive(diameter)) return false;
        var i=horizontal?0:1;
        var target=horizontal?x:y;
        var tolerance=StationTolerance*scale;
        return Math.Abs(a[i]-target)<=tolerance && Math.Abs(b[i]-target)<=tolerance &&
            Math.Abs((a[1-i]+b[1-i])/2-(horizontal?y:x))<=tolerance &&
            Math.Abs(a[1-i]-b[1-i])+tolerance>=diameter*scale;
    }

    internal const string MissingLinkedAxis="同一视图应统一使用同基准坐标尺寸链，请核对未成链方向的孔位。";
    // 孔表附页承担全部孔位时，主图仍保留两轴四侧。密集排优先保留至少四分之三容量，避开反复横穿孔说明的界线。
    internal static int MainRailTarget(int capacity) => Math.Max(ChainPair,
        capacity>=2*ChainPair ? (int)Math.Ceiling(capacity*.75) : capacity-1);

    // 仅有引线间相交时，折动坐标文字不能改变贯穿视图的定位界线，改由相交的孔说明避让。
    internal static bool NeedsTextMove(bool ordinate,int conflicts,bool crossesText) =>
        !ordinate || conflicts>0 || crossesText;

    // 有附页时，优先使用主图上能安全排下的全部站位。仅将放不下的坐标留给孔表。
    internal static int[] MainStations(double[] offsets, Func<int,double> penalty,bool fillRail=false)
    {
        // 先按两侧真实容量求上限。孔表覆盖余项时，避免为最后一站引入多条穿字、跨图引线。
        var costs=Enumerable.Range(0,offsets.Length).Select(penalty).ToArray();
        var order=Enumerable.Range(0,offsets.Length).Where(i=>!double.IsNaN(costs[i]) && !double.IsInfinity(costs[i]))
            .OrderBy(i=>offsets[i]).ToArray();
        var capacity=FitStations(offsets,order,costs,double.MaxValue,MainStationPitch).Length;
        return ReadableStations(offsets,order,i=>costs[i],MainStationPitch,fillRail ? capacity : MainRailTarget(capacity));
    }
    // 密集板件在相对两侧分配不同站位。保留真实零点和附页全孔表，不能重标同一站来凑四侧。
    internal static int[] PerimeterSides((double Along,double Across)[] points,double middle)
    {
        var order=Enumerable.Range(0,points.Length).OrderBy(i=>points[i].Along).ToArray();
        var split=SplitReadings(order.Select(i=>points[i]).ToArray(),middle);
        var result=new int[points.Length];
        for(int i=0;i<order.Length;i++) result[order[i]]=split[i];
        if(points.Length>=2*ChainPair)
            foreach(var side in new[]{-1,1})
            {
                var need=ChainPair-result.Count(s=>s==side);
                foreach(var i in order.Where(i=>result[i]!=side)
                    .OrderBy(i=>Math.Abs(points[i].Across-middle)).Take(Math.Max(0,need)))
                    result[i]=side;
            }
        return result;
    }
    internal const string MissingPerimeter = "密集孔位未在相对两侧形成同基准定位，请核对可用空间和孔表。";
    internal const string MissingMainStations = "主视图孔位缺少同基准的代表坐标，请结合孔表核对水平和垂直定位。";

    // 标注前按可见边估计主视图复杂度。只试更大的既有标准档，底部投影须留在标题栏左侧。
    // 主视图和辅助视图优先同比例。冲突时先移动、再缩小、最后省略本次自动创建的无标注轴测图。
    // 轴测无可用位置时可省略。为孔口辅助图腾位时另须核实孔口。模板已有视图不参与。
    // 手动设定主比例时只锁定标注视图。轴测图先按现有比例换位，再依次试更小的标准档。
    internal static IEnumerable<double> LayoutScales(double current,double main,bool allowReduction)
    {
        if(!Positive(current) || !Positive(main)) yield break;
        yield return current;
        if(!allowReduction) yield break;
        foreach(var pair in PreferredScales)
        {
            var ratio=pair.Numerator/pair.Denominator;
            if(ratio<current-1e-9 && ratio>=main*.2-1e-9) yield return ratio;
        }
    }
    internal static bool OmitIsometric(bool generated,bool annotated,bool fitsTogether,double scale,double main) =>
        generated && !annotated && !fitsTogether && Positive(main) && Math.Abs(scale-main)<=1e-9;
    internal const double MinimumOpeningRatio = .5;
    // 自动排版先按必要正投影决定主比例。参考轴测图只用余量，长边不得挤占主视图。
    // 原生视图边框可能包含超出实体的构造几何。仅使用当前配置完整、被原框包住的可见实体投影。
    internal static bool ExcessOutline(double rawLow,double rawHigh,double low,double high,double scale) =>
        Positive(scale) && high>low && low>=rawLow-StationTolerance*scale && high<=rawHigh+StationTolerance*scale &&
        rawHigh-rawLow-(high-low)>ContactTolerance;
    internal const double ReferenceFraction = .70;
    internal const string OversizedReference = "轴测图过大，请优先保证主视图和孔位标注空间。";
    internal static bool OversizedIsometric(double mainLength,double referenceLength) =>
        Positive(mainLength) && referenceLength>mainLength*ReferenceFraction+StationTolerance;
    internal static double ReferenceScale(double mainScale,double mainLength,double width,double height,double roomWidth,double roomHeight)
    {
        if (!Positive(width) || !Positive(height) || !Positive(mainScale) || !Positive(mainLength)) return 0;
        var limit=Math.Min(Math.Min(roomWidth/width,roomHeight/height),
            Math.Min(mainScale,ReferenceFraction*mainLength/Math.Max(width,height)));
        var pair=FitScale(limit+1e-9);
        return pair.Denominator>0 ? pair.Numerator/pair.Denominator : 0;
    }
    internal static bool ReducedIsometric(bool isometric,double scale,double sheet) =>
        isometric && Positive(scale) && scale<sheet-1e-9;
    internal const string TinyOpening = "辅助视图比例偏小，请核对孔口标注的可读性。";
    // 第一角法下投影的右端须避开标题栏。只收回未使用的列宽，保留两幅正投影视图和尺寸区的实际净宽。
    internal static double ProjectionColumnRight(double left,double right,double required,double sideReserve,double titleLeft)
    {
        if(!Positive(required) || !Positive(sideReserve) || !(right>left)) return right;
        var limit=titleLeft+sideReserve-2*TextClearance;
        return limit-left>=required ? Math.Min(limit,right) : right;
    }
    internal const int DenseEdgeThreshold = 30;
    internal static bool DenseProjection(int edges,double current,double candidate,double projectedRight,double titleLeft) =>
        edges>=DenseEdgeThreshold && Positive(candidate) && candidate>current &&
        projectedRight+TextClearance<titleLeft;

    internal static IEnumerable<(int Start,int Count)> EqualRuns(double[] stations)
    {
        for (int i=0; i<=stations.Length-MinimumChainHoleCount; i++)
        {
            var step=stations[i+1]-stations[i];
            if (!(step>StationTolerance)) continue;
            var end=i+2;
            while(end<stations.Length && Math.Abs(stations[end]-stations[i]-step*(end-i))<=StationTolerance &&
                Math.Abs(stations[end]-stations[end-1]-step)<=StationTolerance) end++;
            if (end-i<MinimumChainHoleCount) continue;
            yield return (i,end-i);
            i=end-2;
        }
    }

    // 对原有相接尺寸仅给出目标排，沿测量方向保留原有的文字避让位置。
    // 所有共线候选都要经过同一套干涉检查，不能把包络尺寸或跨段长尺寸压到内排。
    internal static bool ChainNeighbors(double start, double end, double nextStart, double nextEnd, double tolerance) =>
        end-start > tolerance && nextEnd-nextStart > tolerance && Math.Abs(end-nextStart) <= tolerance;

    // 连续孔不逐孔串标。核实为同排等距时按首孔定位＋间隔数×节距＝总跨度；
    // 不等距或错列孔从同一可见实体零点取坐标，不能将两排孔交替串成相邻距离。
    internal static bool UseHoleCoordinates(int stationCount,bool realOrigin,bool hasOriginal,bool linked=false) =>
        realOrigin && !hasOriginal && PreferSideChain(stationCount,linked);

    // 后台打开时未必能解析到 IEdge。无直接附件证据时，至少三段界线相接，
    // 每个端点都要对应唯一的投影孔心，并排除由两侧向共用中心定位的情形。
    internal static bool ConsecutiveHoleStations(double[] stations,double[] centers,double tolerance) =>
        stations.Length>=4 && stations.All(s=>centers.Count(c=>Math.Abs(c-s)<=tolerance)==1) &&
        stations.Skip(1).Select((s,i)=>s-stations[i]).All(gap=>gap>tolerance);

    // 曲面非 45° 倒角沿实际可见边标出距离和角度；以配置中的特征尺寸复核，不能套用 C 值。
    internal static string CurvedChamfer(double distance, double angle) =>
        Positive(distance) && Positive(angle) && angle < Math.PI/2 && !IsFortyFiveDegreeChamfer(angle)
        ? PatternNumber(distance*1000)+"×"+PatternNumber(angle*180/Math.PI)+"°" : "";

    // R02 按孔向导的实际终止类型取底孔字段，孔数、底孔深度与锥口夹角不可混用。

    // R02 柱形沉头长圆槽有两级槽宽和端圆心距。孔向导原生标注须同时恢复组数、贯穿和深度。
    // 槽长字段可能是端圆心距，也可能含两端半径。确认真实端弧后才采用圆心距。
    internal static bool WizardSlotPitch(double modelLength,double width,double pitch) =>
        Positive(modelLength) && Positive(width) && Positive(pitch) &&
        (Math.Abs(modelLength-pitch)<=StationTolerance || Math.Abs(modelLength-width-pitch)<=StationTolerance);

    // 同一特征的沉头槽可能分到几个视图。若单视图只看见部分，须核实全部向导站位属于同一入口平面。
    // 孔向导返回的数量和规格仍须与同一特征的真实原生标注相符。
    internal static bool SlotGroupCanLabel(int visible,int total,bool sameOpeningPlane) =>
        visible>0 && (visible==total || visible<total && sameOpeningPlane);

    internal static bool SlotStationOnPlane(double[]? point,double[] origin,double[] normal) =>
        point is { Length:>=3 } && origin.Length>=3 && normal.Length>=3 &&
        Math.Abs((point[0]-origin[0])*normal[0]+(point[1]-origin[1])*normal[1]+
            (point[2]-origin[2])*normal[2])<=StationTolerance;

    internal static bool CompleteThroughSlotRecessForModel(string text,int count,double width,double length,double largeWidth,double depth) =>
        CompleteThroughSlotRecess(text,count,width,length,largeWidth,depth) ||
        CompleteThroughSlotRecess(text,count,width,length-width,largeWidth,depth);

    internal static bool CompleteThroughSlotRecess(string text,int count,double width,double pitch,double largeWidth,double depth)
    {
        if(count<1 || !Positive(width) || !Positive(pitch) || !Positive(largeWidth) || largeWidth<=width || !Positive(depth)) return false;
        var pattern=@"^\s*(?:(?<qty>\d+)\s*[-x×*]\s*)?(?:⌀\s*)?(?<width>\d+(?:[.,]\d+)?)\s*[x×]\s*" +
            @"(?<pitch>\d+(?:[.,]\d+)?)\s*(?:完全贯穿|贯穿|通|THRU|THROUGH)\s*⌴\s*(?:⌀\s*)?" +
            @"(?<mouth>\d+(?:[.,]\d+)?)\s*深(?:度)?\s*(?<depth>\d+(?:[.,]\d+)?)\s*$";
        var match=Regex.Match(NoteText(text),pattern,RegexOptions.IgnoreCase);
        if(!match.Success) return false;
        bool Close(string name,double expected) =>
            double.TryParse(match.Groups[name].Value.Replace(',','.'),NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,out var measured) && Math.Abs(measured/1000-expected)<=StationTolerance;
        int quantity=match.Groups["qty"].Success
            ? (int.TryParse(match.Groups["qty"].Value,NumberStyles.None,CultureInfo.InvariantCulture,out var n) ? n : 0) : 1;
        return quantity==count && Close("width",width) && Close("pitch",pitch) &&
            Close("mouth",largeWidth) && Close("depth",depth);
    }

    internal static bool CompleteRecess(string text, bool cone, bool? through, double pilot,
        double mouth, double detail, double pilotDepth)
    {
        if (!Positive(pilot) || !Positive(mouth) || mouth <= pilot || !Positive(detail)) return false;
        var parts = Regex.Split(text.Replace(',', '.'), cone ? @"<HOLE-SINK>|⌵|锥形沉孔" : @"<HOLE-SPOT>|⌴|柱形沉孔",
            RegexOptions.IgnoreCase);
        if (parts.Length != 2 || !MentionsDiameter(parts[0],pilot) || !MentionsDiameter(parts[1],mouth)) return false;
        bool Value(string area,string format,double expected)
        {
            var match = Regex.Match(area,format,RegexOptions.IgnoreCase);
            return Positive(expected) && match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,out var value) && Math.Abs(value-expected) <= .005;
        }
        const string depth = @"(?:深度?|DEP(?:TH)?|↧|<HOLE-DEPTH>)\s*(\d+(?:\.\d+)?)";
        var full = Regex.IsMatch(parts[0],@"通|贯穿|完全穿透|THR(U|OUGH)",RegexOptions.IgnoreCase);
        if (full && Regex.IsMatch(parts[0],depth,RegexOptions.IgnoreCase) ||
            through.HasValue && full != through.Value ||
            !full && !Value(parts[0],depth,pilotDepth*1000)) return false;
        return cone ? Value(parts[1],@"(?:[x×]|角度?)\s*(\d+(?:\.\d+)?)\s*°",detail*180/Math.PI)
                    : Value(parts[1],depth,detail*1000);
    }

    // 钣金、抽壳和薄壁件的壁厚优先标在能同时看到内外壁及真实截厚的视图。
    // 不能以斜投影、槽宽、板件折弯后的包络尺寸或两条无关的平行线代替实际壁厚。
    internal static bool WallSection(double actual,double projected,double depth,double scale) =>
        Positive(actual) && Positive(scale) && Positive(projected) &&
        Math.Abs(projected/scale-actual)<=StationTolerance && Math.Abs(depth/scale)<=StationTolerance;

    // 同模型同配置的相关定位尺寸按模型空间方向和实体基准统一。投影反向、旋转、比例及
    // 排版平移只改变纸面坐标，不改变实体基准。不同测量方向、局部特征大小和孔间距不互作基准。
    // 只记录有实际实体引用的起点。无法在其它视图复现时提醒，不从相反端另起一套定位尺寸。
    // 同一剖切上等规格孔只标一组并注明数量。分开的共面台阶须同向、同高，
    // 底孔、沉孔直径、深度、终止方式与公差一致。两孔仍各有中心线，深度只标一次。
    internal static bool SameSectionPlane(double[]? a,double[]? b,double dx,double dy,double scale)
    {
        if (a==null || b==null || a.Length<6 || b.Length<6 || !Positive(scale) ||
            !TrueShape(a[3]*b[3]+a[4]*b[4]+a[5]*b[5])) return false;
        var distance=(a[0]-b[0])*a[3]+(a[1]-b[1])*a[4]+(a[2]-b[2])*a[5];
        return Math.Abs(distance)<=StationTolerance && Math.Min(Math.Abs(dx),Math.Abs(dy))<=StationTolerance*scale;
    }

    internal static string SectionDiameterPrefix(int quantity) =>
        (quantity>1 ? quantity.ToString(CultureInfo.InvariantCulture)+"-" : "")+"<MOD-DIAM>";

    // 主视图由实底边到实台肩的高度确定公共底面。侧视图孔高沿同一模型方向投影，
    // 只在选中真实基准边和孔圆并取得关联实测值之后替换普通反向定位，不改孔径及其公差。
    internal static bool MainBottomDatum(double low,double high,double start,double end,double tolerance) =>
        tolerance>0 && Math.Abs(start-low)<=tolerance && end>low+tolerance && end<high-tolerance;

    // 主图已用实体底面定位时，先传播该模型基准，再读其他视图的普通上边距。
    // 限于同模型、同配置的平行投影方向。孔轴实测值、原基准及新基准都通过后才替换。
    internal static bool OppositeHoleDatum(double low,double high,double origin,double center,
        double start,double end,double scale,double measured,double tolerance)
    {
        if(!(low<center && center<high) || !(tolerance>0) || !Positive(scale)) return false;
        var opposite=Math.Abs(origin-low)<=tolerance?high:Math.Abs(origin-high)<=tolerance?low:double.NaN;
        return SameLinearExtent(opposite,center,start,end,tolerance) && LinkedHoleHeight(opposite,center,scale,measured);
    }
    internal const string OppositeDatumFinding="孔中心应从主视图已确认的同一实体基准起算，请核对反向定位。";
    internal static bool LinkedHoleHeight(double bottom,double center,double scale,double measured) =>
        Positive(scale) && Positive(measured) && Math.Abs(Math.Abs(center-bottom)/scale-measured)<=StationTolerance;

    // 主视图已确认的对称中心沿同模型、同配置的平行投影轴传递，换向和换比例按模型坐标换算。
    // 镜像孔从该中心对称定位，以两真实孔心间距及可见中心线表达，不再从外边建立零点。
    // 复开后须先按主、侧、俯顺序还原同一模型基准，含反向投影。只认真实边/点、孔心与两条界线一致的定位。
    internal static bool VerifiedDatumTarget(double origin,double start,double witness,double center,double target,double scale) =>
        Positive(scale) && Math.Abs(start-origin)<=StationTolerance*scale &&
        Math.Abs(start-witness)<=StationTolerance*scale && Math.Abs(center-target)<=StationTolerance*scale &&
        Math.Abs(witness-target)>StationTolerance*scale;
    // L05 复验要区分缺轴线、缺孔距和两端孔口引用不符，不能将同值的普通长度视作孔心距。
    internal const string CenterDatumFinding="孔位应沿用主视图的对称中心，核对中心线和对称孔心距，勿从外边重设零点。";
    internal static bool MirrorStations(double a,double b,double crossA,double crossB,
        double diameterA,double diameterB,double center,double scale) =>
        Positive(scale) && Positive(diameterA) && Positive(diameterB) &&
        Math.Abs(diameterA-diameterB)<=StationTolerance &&
        Math.Abs(crossA-crossB)<=StationTolerance*scale &&
        SymmetricFeatureWidth(a,b,center,StationTolerance*scale);

    internal sealed class DatumSet
    {
        private readonly List<(double X,double Y,double Z,double At,string View)> known = new();
        private static bool Direction(double[]? matrix,int i) =>
            matrix?.Length>=13 && Positive(matrix[12]) && !double.IsInfinity(matrix[9+i]) &&
            !double.IsNaN(matrix[9+i]) &&
            Math.Abs(matrix[i]*matrix[i]+matrix[i+3]*matrix[i+3]+matrix[i+6]*matrix[i+6]-1)<1e-8;

        internal bool TryProject(double[] matrix,bool horizontal,out double projected,out string view)
        {
            projected=0;
            view="";
            var i=horizontal ? 0 : 1;
            if (!Direction(matrix,i)) return false;
            foreach (var item in known)
            {
                var cosine=item.X*matrix[i]+item.Y*matrix[i+3]+item.Z*matrix[i+6];
                if (Math.Abs(Math.Abs(cosine)-1)>1e-10) continue;
                projected=matrix[9+i]+matrix[12]*Math.Sign(cosine)*item.At;
                view=item.View;
                return true;
            }
            return false;
        }

        internal bool Remember(double[] matrix,bool horizontal,double coordinate,string view)
        {
            var i=horizontal ? 0 : 1;
            if (!Direction(matrix,i) || double.IsNaN(coordinate) || double.IsInfinity(coordinate)) return false;
            if (TryProject(matrix,horizontal,out var actual,out _))
                return Math.Abs(actual-coordinate)<=StationTolerance*matrix[12];
            known.Add((matrix[i],matrix[i+3],matrix[i+6],(coordinate-matrix[9+i])/matrix[12],view));
            return true;
        }
    }

    // CL12 / CL13 公共基准优先采用实际回转中心或共同角点。仅有单向外形证据时，
    // 沿该方向引用外轮廓直边端点作普通线性尺寸，禁止拼接两个顶点作为坐标零点。
    // 同站位优先引用可见直边上的原生模型顶点。仅有纸面位置的视图顶点可能位于被倒角切掉的虚角，
    // 禁止将其作为孔位基准或草图界线证据。总尺寸仍须通过原生两端关联和实测跨度复核。
    // L03 孔位零点由实际投影确定，不使用标注线接触公差。倒角、圆角后的两个相邻端点
    // 不得冒充同一个左下角。无共同角点时分别沿左、下外形实体取基准。
    internal static bool DatumStation(double at,double target,double scale) =>
        Positive(scale) && Math.Abs(at-target)<=StationTolerance*Math.Max(1,scale);
    internal static bool DatumCorner(double x,double y,double left,double bottom,double scale) =>
        DatumStation(x,left,scale) && DatumStation(y,bottom,scale);
    // L03 原生孔表优先显式选择真实左下顶点。缺角时才以两条外缘定义零点，复开逐行核对有符号坐标。
    // L03 主投影和孔表附页共用同一外缘判定。缩小视图中的台阶内边即使很长也不应抢占零点。
    internal static bool DatumEdge(double first,double last,double limit,double length,double scale) =>
        Positive(scale) && Positive(length) && length > StationTolerance*scale &&
        Math.Abs(first-last) <= StationTolerance*scale && DatumStation(first,limit,scale) && DatumStation(last,limit,scale);

    // 同一孔列的真长沿孔心方向读取，斜向孔列禁止直接使用水平或垂直投影。
    internal static bool RowPitch((double X,double Y)[] row,out double pitch)
    {
        pitch = 0;
        if (row.Length < MinimumChainHoleCount) return false;
        var dx = row[row.Length-1].X-row[0].X;
        var dy = row[row.Length-1].Y-row[0].Y;
        var length = Math.Sqrt(dx*dx+dy*dy);
        if (!Positive(length) || row.Any(p => !(Math.Abs((p.X-row[0].X)*dy-(p.Y-row[0].Y)*dx) <= StationTolerance*length)))
            return false;
        return EqualStations(row.Select(p => ((p.X-row[0].X)*dx+(p.Y-row[0].Y)*dy)/length).ToArray(),out pitch);
    }

    // CL12 / CL04 / R03 扩展。三视图未见孔口时，按开口面有向法线补投影。
    // 仅在实际可见的同一孔口上标注。反面和斜面不可互代，不按钻径推算螺纹。
    // 先复用已有视图，再按同方向合并补视图。所有空间、孔位和引用均需重新确认。
    internal const string OpeningViewPrefix = "UPLM孔口";
    internal const double OpeningClearance = .009;
    internal const double TextClearance = .00055;
    // A-A 等原生标题优先居中排在剖视图最下方尺寸（文字、界线和引线）以外。
    // 下方先居中再左右避让，图框或其他视图阻挡时才允许安全的上方备选。
    // 全剖和部分剖面均保留剖切面后方的可见轮廓。“横截剖面”与剖切范围相互独立。
    internal const bool SectionSurfaceOnly = false;
    internal const string SectionSurfaceFinding = "请取消剖面视图中的“横截剖面”，保留剖切面后方的可见轮廓。";
    internal static bool SectionDisplayMatches(bool surfaceOnly) => surfaceOnly == SectionSurfaceOnly;

    internal const double SectionTitleGap = 2*TextClearance;
    internal const string SectionTitleFinding = "剖视标题优先放在剖视图最下方尺寸以下，请核对间距。";
    internal static bool SectionBelow(double titleTop,double lowest) =>
        titleTop<=lowest-SectionTitleGap+StationTolerance;
    internal static double SectionTitleY(bool below,double bottom,double top,double height,double extra) =>
        below ? bottom-2*SectionTitleGap-height/2-extra : top+SectionTitleGap+height/2+extra;
    // 母视图的两端字母在箭杆外侧。水平箭头沿上下分开，垂直箭头沿左右分开，保留原生剖切关联。
    internal const string SectionLetterFinding = "请将剖切字母移到箭头外侧，水平箭头上下分布，垂直箭头左右分布。";
    internal static bool SectionLettersOutside(double[] arrows,double[] origins,double height,int characters)
    {
        if(arrows.Length!=12 || origins.Length!=6 || !Positive(height) || characters<1 ||
            arrows.Concat(origins).Any(n=>double.IsInfinity(n)||double.IsNaN(n))) return false;
        // 文字原点顺序可能随剖切反向改变。按垂直于箭头的坐标配对，避免两个字母同时落在一侧。
        var horizontal=Math.Abs(arrows[3]-arrows[0])>=Math.Abs(arrows[4]-arrows[1]);
        int axis=horizontal ? 1 : 0;
        var same=(arrows[axis]-arrows[6+axis])*(origins[axis]-origins[3+axis])>0;
        for(int i=0;i<2;i++)
        {
            int j=6*i,k=same ? i*3 : (1-i)*3;
            var x=origins[k]; var y=origins[k+1];
            if(!SectionLetterOutside(arrows[j],arrows[j+1],arrows[j+3]-arrows[j],arrows[j+4]-arrows[j+1],
                arrows[6-j],arrows[7-j],x,y-height,x+height*characters,y)) return false;
        }
        return true;
    }
    internal static bool SectionLetterOutside(double x,double y,double dx,double dy,double otherX,double otherY,
        double left,double bottom,double right,double top)
    {
        if(right<=left || top<=bottom || Math.Max(Math.Abs(dx),Math.Abs(dy))<=StationTolerance) return false;
        return Math.Abs(dx)>=Math.Abs(dy) ? (y>otherY ? bottom>=y+TextClearance : top<=y-TextClearance)
            : (x>otherX ? left>=x+TextClearance : right<=x-TextClearance);
    }
    // 剖切字母两端均须位于箭头外侧，切换文档样式后刷新显示再读回验证。
    // 文字范围延迟刷新时，只接受原生锚点已实际移动至指定位置的平移。
    internal static bool SectionAnchorReached(double[]? point,double x,double y) =>
        point?.Length>=2 && Math.Abs(point[0]-x)<=StationTolerance && Math.Abs(point[1]-y)<=StationTolerance;
    internal const double ContactTolerance = .00035;
    internal const int PlacementAttempts = 6;
    // 视图真形中同一向导特征跨分割面，仅在加工面共面且同向时允许核对等距孔列。
    internal static bool SameMachiningPlane(double[]? a, double[]? b, double[]? normal, double[]? other) =>
        a?.Length >= 3 && b?.Length >= 3 && normal?.Length >= 3 && other?.Length >= 3 &&
        Math.Abs(normal[0]*other[0]+normal[1]*other[1]+normal[2]*other[2]-1) <= 1e-8 &&
        Math.Abs((a[0]-b[0])*normal[0]+(a[1]-b[1])*normal[1]+(a[2]-b[2])*normal[2]) <= StationTolerance;
    internal static double ProjectionCosine(double[]? normal, double[]? transform)
    {
        if (normal == null || normal.Length < 3 || transform == null || transform.Length < 9) return double.NaN;
        return normal[0]*transform[2] + normal[1]*transform[5] + normal[2]*transform[8];
    }

    internal static bool FacesOpening(double[]? normal, double[]? transform)
    {
        var cosine = ProjectionCosine(normal,transform);
        return cosine > 0 && TrueShape(cosine);
    }

    internal static bool SameOpening(double[]? a, double[]? b) =>
        a?.Length >= 7 && b?.Length >= 7 && Math.Abs(a[6]-b[6]) <= StationTolerance &&
        Math.Abs(a[0]-b[0]) <= StationTolerance && Math.Abs(a[1]-b[1]) <= StationTolerance &&
        Math.Abs(a[2]-b[2]) <= StationTolerance && TrueShape(a[3]*b[3]+a[4]*b[4]+a[5]*b[5]);

    // MathTransform 的旋转、平移及比例，只用于本次已读取的零件投影。
    internal static double[]? ProjectPoint(double[] source, double[]? matrix)
    {
        if (source.Length < 3 || matrix == null || matrix.Length < 13 || !Positive(matrix[12])) return null;
        var point = new double[3];
        for (var i=0; i<3; i++)
            point[i] = matrix[9+i] + matrix[12]*(source[0]*matrix[i] + source[1]*matrix[i+3] + source[2]*matrix[i+6]);
        return point;
    }

    // R02 底孔注解和沉孔剖视可以分开。须从真实孔边恢复同轴台阶和终止方式，
    // 再核实同一母视图的剖切线穿过孔轴、关联直径和深度。单独的底孔文字不能代替沉孔证据。
    internal static bool SplitPilot(string? text) => text != null && text.Contains("底孔") &&
        !text.Contains("沉孔") && !text.Contains("待核对");

    // CL02 每圈节圆按真实相对孔心独立量直径。首孔角和分度只说明一次，不能用文字清单代替实测尺寸。
    internal static bool OppositeHoles(double x1,double y1,double x2,double y2,double diameter) =>
        Positive(diameter) && Math.Abs(x1+x2)<=StationTolerance && Math.Abs(y1+y2)<=StationTolerance &&
        Math.Abs(Math.Sqrt((x1-x2)*(x1-x2)+(y1-y2)*(y1-y2))-diameter)<=StationTolerance;

    // 均布、节距及孔说明的实际文字框与引线也要参与尺寸避让。文字不得压住其它文字或穿过其它引线。
    // 同视图、同侧且测量范围不重叠的线性尺寸优先共线。总长、嵌套、共基准的不同跨度保留层次。
    // 直径、半径和倒角引出文字优先同列。只移动显示位置，实际字框或引线干涉时保留原位。
    internal const double AlignmentTolerance=.00025;
    internal static bool NearbyLabel(double dx,double dy,double step) =>
        Positive(step) && Math.Abs(dx)<=step*4 && Math.Abs(dy)>=step*.75 && Math.Abs(dy)<=step*3;
    // 同一视图中平行尺寸线不得共用一段实线。相邻尺寸链只共用端点时可共线。
    // 以纸面实际线段判断，不以文字框是否相交代替。优先总尺寸外移，其次短尺寸内移。
    internal const string RailConflictFinding="尺寸线重合，请将长尺寸移到外层、短尺寸移到内层。";
    internal static bool LinearRailOverlap(double rail,double start,double end,double otherRail,double a,double b) =>
        Math.Abs(rail-otherRail)<=AlignmentTolerance &&
        Math.Min(Math.Max(start,end),Math.Max(a,b))-Math.Max(Math.Min(start,end),Math.Min(a,b))>StationTolerance;

    // 实际箭尖相接但尺寸线压线时，短尺寸可单独错层。回读须保留两个原测量站位。
    internal static bool CommonLinearEnd(double start,double end,double otherStart,double otherEnd) =>
        end>start && otherEnd>otherStart && (Math.Abs(end-otherStart)<=StationTolerance ||
            Math.Abs(otherEnd-start)<=StationTolerance);

    // 已证实的共端点用原有试排。其余压线仅补救纸面跨度不足两个标注层的短尺寸，逐视图限制原生试移。
    internal const int ExtraShortRailTrials=6;
    internal static bool CanTrialShortRail(double length,int attempts) =>
        length>AlignmentTolerance && length<=2*VisualRowStep && attempts<ExtraShortRailTrials;

    // 整层放不下时允许短尺寸在同侧半层错开。相邻尺寸可试外侧，嵌套尺寸的短尺寸保持在内层。
    internal static IEnumerable<double> ShortRailOffsets(bool positiveSide,bool allowOutside,bool commonEnd=false)
    {
        var step=RailShift(positiveSide,false,VisualRowStep);
        yield return step;
        if(allowOutside && commonEnd) yield return -step;
        yield return step/2;
        if(allowOutside && !commonEnd) yield return -step;
        if(allowOutside) yield return -step/2;
    }

    internal static double RailShift(bool positiveSide,bool longer,double step) =>
        positiveSide==longer ? step : -step;

    internal static bool ShareLinearRail(double start,double end,double nextStart,double nextEnd) =>
        end>start && nextEnd>nextStart && (end<=nextStart+StationTolerance || nextEnd<=start+StationTolerance);
    // 若短尺寸原先就压在外层总尺寸线上，可向内分开一层。不能穿过已分开的总尺寸。
    internal static bool KeepDimensionLayer(double from,double to,double other,double step,bool separateInside=false) =>
        Positive(step) && (Math.Abs(from-other)<=AlignmentTolerance
            ? separateInside && Math.Abs(to-other)+AlignmentTolerance>=step
            : (from-other)*(to-other)>0 && Math.Abs(to-other)+AlignmentTolerance>=Math.Min(step,Math.Abs(from-other)));

    // 普通孔优先用带两支箭头的关联直径尺寸，密集坐标也不默认退化成单引线注解。
    // 原生孔标注需要保留特殊附文、螺纹或公差时，以不破坏加工要求为先。
    internal const bool TwoDiameterArrows = true;

    // 新草稿的普通尺寸、孔径、螺纹及附文统一用黑色。仅真正的直径与孔标注使用水平文字，线性表达沿尺寸线，
    // 尺寸线和引线沿用文档普通线性尺寸的线型、线宽。保留原生尺寸、孔数和公差。
    internal const int DimensionColor = 0;
    internal static bool HorizontalDiameter(bool diameter, bool hole, string? prefix, bool displayedAsLinear=false) =>
        !displayedAsLinear && (diameter || hole || (!string.IsNullOrEmpty(prefix) &&
        Regex.IsMatch(prefix, @"(?:^|[-×\s])M\s*(?:\d|<)", RegexOptions.IgnoreCase)));

    internal static bool DiameterPrefix(string? prefix) => !string.IsNullOrEmpty(prefix) &&
        Regex.IsMatch(prefix!, @"<MOD-DIAM>|[⌀ØΦ]", RegexOptions.IgnoreCase);

    // 拉伸切除的建模深度若只引用轴线或虚拟平面，不能充当该视图的实体尺寸。保留孔位、实体边与受保护尺寸。
    // 自检只用可见文字和显示标识筛选普通线性尺寸，不访问只读工程图的底层模型尺寸。
    // 此结果仅供检查，生成时的替换仍须逐项核对原生设计表、公差及特征保护。
    internal static bool PlainLinearForAudit(string? name, string? text) =>
        !string.IsNullOrWhiteSpace(name) && !ReferenceDesignation(name) &&
        !name!.StartsWith("功能_", StringComparison.Ordinal) && !HasSpecialHoleScope(name) &&
        Regex.IsMatch(text ?? "", @"^\s*\d+(?:[.,]\d+)?\s*$");

    internal static bool UnsupportedCut(bool plainCut, bool physicalReference, bool supportedStart, bool supportedEnd) =>
        plainCut && !physicalReference && !(supportedStart && supportedEnd);
    internal static bool IsHorizontalText(double radians) =>
        !double.IsInfinity(radians) && Math.Abs(Math.IEEERemainder(radians, 2*Math.PI)) <= 0.001;

    // 只对实体投影的实际边、端点和可见孔中心定位。侧向圆边沿轴向只投影为一个站位，
    // 禁止按半径向轴向两边增加虚构站位。普通草图尺寸无法对应实线时在新草稿中隐藏并提示。
    internal static bool RimSpansStation(double axisComponent) => Math.Abs(axisComponent) < .02;
    // 与尺寸平行的孤立边只证明其实际端点。仅有一个方向坐标相同，不足以支撑悬空的草图界线。
    internal static bool WitnessAtEndpoint(double axis,double cross,double endAxis,double endCross,double tolerance) =>
        tolerance>=0 && Math.Abs(axis-endAxis)<=tolerance && Math.Abs(cross-endCross)<=tolerance;

    // 尺寸界线必须接到本视图实际显示的实体实线或虚线，不能只核对投影站位或引用数量。
    // 保留模板规定的界线起始间隙。文字和尺寸线本身可以排在轮廓外；孔心定位另按孔轴规则核对。
    // 槽、平面或台阶的两壁之间，未画出实体边、孔心或真实轴线的中点不能充当界线落点。
    internal static bool UnsupportedMidpoint(double station,double a,double b,double tolerance,bool visibleReference) =>
        !visibleReference && tolerance>0 && Math.Abs(a-b)>4*tolerance &&
        Math.Abs(station-(a+b)/2)<=tolerance;

    internal const string DetachedWitness = "尺寸界线悬空，请将界线重新关联到视图中实际显示的实线或虚线。";
    // 外形尺寸的两端必须分别引自该极值处的可见实体实线。图框、包围盒、相邻尺寸界线或
    // 草图虚交点均不能补足缺失的轮廓。保留模板约定的起始间隙。孔心、轴线定位另按孔位规则核对。
    internal static bool SolidWitness(double marker,double a,double b,double start,double end,double gap)
    {
        if(!(gap>=0) || double.IsInfinity(gap) || Math.Abs(start-end)<=ContactTolerance ||
            Math.Abs(a-b)<=ContactTolerance) return false;
        var near=Math.Min(start,end);
        var far=Math.Max(start,end);
        var reach=gap+ContactTolerance;
        return marker>far && Math.Min(a,b)<=far+reach && Math.Max(a,b)>=near-ContactTolerance ||
            marker<near && Math.Max(a,b)>=near-reach && Math.Min(a,b)<=far+ContactTolerance;
    }
    internal const string OverallWitnessFinding="外形尺寸界线未接到对应的实体实线，请核对两端实际轮廓和引出位置。";
    internal const double DefaultWitnessGap = .002;
    internal static bool WitnessReachesEdge(double station, double edgeStation, double a, double b,
        double edgeStart, double edgeEnd, double gap) =>
        Math.Abs(station-edgeStation) <= ContactTolerance && gap >= 0 &&
        Math.Max(Math.Min(a,b),Math.Min(edgeStart,edgeEnd)) <=
            Math.Min(Math.Max(a,b),Math.Max(edgeStart,edgeEnd)) + gap + ContactTolerance;

    internal const string MissingWitness = "普通草图尺寸的界线未对应可见轮廓、孔心或中心线，请核对定位基准。";
    // 原生视图可能已给出纸面顶点。两个分量均须落在本视图内，位置有歧义时放弃该点。
    internal static double[]? VisibleVertex(double[]? raw,double[]? transformed,
        double left,double bottom,double right,double top)
    {
        bool Inside(double[]? p) => p != null && p.Length>=2 && p[0]>=left-ContactTolerance &&
            p[0]<=right+ContactTolerance && p[1]>=bottom-ContactTolerance && p[1]<=top+ContactTolerance;
        if (!Inside(raw)) return Inside(transformed) ? transformed : null;
        if (Inside(transformed) && (Math.Abs(raw![0]-transformed![0])>StationTolerance ||
            Math.Abs(raw[1]-transformed[1])>StationTolerance)) return null;
        return raw;
    }

    // 主视图总高优先按两端可见轮廓实测，候选包括轴向投影的端面圆边和端部直边。
    // 尺寸必须通过原生关联与长度复核，不能把分段值相加后写成文本。
    // 真实轮廓与实体基准。只匹配投影真长的同特征锥面母线，圆边及缩短的斜投影不能代替。
    internal static bool ConeGenerator(double dx,double dy,double dz,double angle) =>
        Positive(dx) && Positive(dy) && Positive(angle) && angle < Math.PI/2 &&
        Math.Abs(dz)<=StationTolerance &&
        Math.Min(Math.Abs(Math.Atan2(dx,dy)-angle),Math.Abs(Math.Atan2(dy,dx)-angle))<=1e-5;

    // 实际孔心在已核实的轴线上才免标该向零距离，偏心或已有不同公共基准时继续定位。
    internal static bool OnDatumAxis(double station,double center,double scale,double? datum) =>
        Positive(scale) && Math.Abs(station-center)<=StationTolerance*scale &&
        (!datum.HasValue || Math.Abs(datum.Value-center)<=StationTolerance*scale);

    // 削平外圆的直径只覆盖仍有两端真实极值的投影方向。另一个方向必须独立标出。
    internal static bool ContainsArcExtreme(double cosine,double sweep) =>
        Positive(sweep) && sweep<=2*Math.PI && Math.Abs(cosine)<=1+1e-8 &&
        cosine>=Math.Cos(sweep/2)-1e-8;

    internal static bool OverallCylinder(double center,double diameter,double scale,double low,double high) =>
        Positive(diameter) && Positive(scale) && MeasuredExtremes(center-diameter*scale/2,center+diameter*scale/2,low,high,scale);

    internal static bool OverallRange(double first, double last, double low, double high) =>
        Positive(last-first) && Math.Abs(first-low)<=ContactTolerance && Math.Abs(last-high)<=ContactTolerance;

    // 修剪圆弧可能使视图框大于实际外形。仅用同配置可见实体在投影方向的极点复核。
    internal static bool MeasuredExtremes(double first, double last, double low, double high, double scale) =>
        Positive(scale) && Positive(last-first) && Math.Abs(first-low)<=StationTolerance*scale &&
        Math.Abs(last-high)<=StationTolerance*scale;

    // 板厚优先取从两条内外壁直接伸出的、外侧空旷的自由端。法向俯视折边和局部槽宽不能代替。
    internal static bool FreeWallEnd(double station, double extreme, double scale) =>
        Positive(scale) && Math.Abs(station-extreme)<=StationTolerance*scale;

    // R02 在剖视图上直接量出大小两级孔径和沉孔深度。按孔口指向分别放在孔的两端。
    // 图面说明统一写成原生直径符号，避免字体缺字显示方框。只规范化读回文本，不改用户注解。
    // 工程图出图、复开和已有图检查均先建好显示上下文，再读取本轮原生视图和尺寸。
    // 先核对全部引用、尺寸、线段和剖切箭头，后恢复活动文档。窗口切换后不用此前取得的 COM 子对象。
    // 普通草图尺寸须由可见轮廓、孔心或真实基准支持；悬空半宽仅在核实整边后替换，否则只提示。
    // 只读排版按图纸上真实两箭尖投影和尺寸界线交叉核对，不用显示文本反算尺寸。
    // 仅用于图面距离，不能取代模型值、孔加工参数及覆盖值检查。
    internal static double ArrowSpan(double[]? first,double[]? last,double scale)
    {
        if (first?.Length<2 || last?.Length<2 || first==null || last==null || !Positive(scale)) return double.NaN;
        var x=Math.Abs(first[0]-last[0]);
        var y=Math.Abs(first[1]-last[1]);
        return Math.Min(x,y)<=StationTolerance && Positive(Math.Max(x,y)) ? Math.Max(x,y)/scale : double.NaN;
    }
    // 模型尺寸没有图纸级附着对象时，仅允许用相同投影起止、同实测长度的真实总尺寸或同轴两端面替代。
    // 共线范围相同的普通重复尺寸只标一次，明确区分实体/公差与不同加工位置。
    internal static bool SameLinearExtent(double a,double b,double c,double d,double tolerance) =>
        tolerance>=0 && Math.Abs(Math.Min(a,b)-Math.Min(c,d))<=tolerance &&
        Math.Abs(Math.Max(a,b)-Math.Max(c,d))<=tolerance;
    // 倒角退让后的剩余直段不得作为外形尺寸。每个内缩端都须由同一倒角面
    // 从该界线一直连到对应外缘。仅凭尺寸差、左右对称或名称不能判断。
    // 自动隐藏仅用于总尺寸已经核实的普通净宽。保留功能尺寸、独立台肩和公差。
    internal static bool ChamferNetSpan(double low,double high,double start,double end,double tolerance,
        bool leftBevel,bool rightBevel)
    {
        if (!(tolerance>0 && low<=start+tolerance && end<=high+tolerance && end-start>tolerance)) return false;
        var left=start-low>tolerance;
        var right=high-end>tolerance;
        return (left || right) && (!left || leftBevel) && (!right || rightBevel);
    }

    internal static bool SuppressChamferSpan(bool confirmedNet,bool hasOverall,bool plain,bool separateFeature) =>
        confirmedNet && hasOverall && plain && !separateFeature;
    internal const string ChamferNetFinding = "外形尺寸引用了倒角退让后的边，请核对实体总尺寸并单独标注倒角。";

    internal static bool CenteredFeatureSpan(double outerStart,double outerEnd,double innerStart,double innerEnd,double tolerance) =>
        tolerance>=0 && innerStart-outerStart>tolerance && innerEnd-innerStart>tolerance &&
        outerEnd-innerEnd>tolerance && Math.Abs((innerStart-outerStart)-(outerEnd-innerEnd))<=tolerance;

    // 倒角优先用斜边外法向引线，在同组真实边中优先选较空的一侧。圆角箭头必须落到真实圆弧。
    internal static (double X,double Y) ChamferNormal(double dx,double dy,double vx,double vy)
    {
        var length=Math.Sqrt(dx*dx+dy*dy);
        if (!Positive(length)) return (0,0);
        var sign=dx*vy-dy*vx>=0 ? 1d : -1d;
        return (-sign*dy/length,sign*dx/length);
    }

    // 箭尖贴在真实斜边。箭身从外侧接近，弯折点与整段文字均须避开零件内部。
    internal static bool ExternalChamferLeader(double nx,double ny,double dx,double dy) =>
        nx*dx+ny*dy>0 && nx*dx+ny*dy>=.5*Math.Sqrt(dx*dx+dy*dy);

    internal static bool ExternalChamferPath(double nx,double ny,double[]? path)
    {
        if (path==null || path.Length<6 || path.Length%3!=0) return false;
        var tip=path.Length-3;
        return ExternalChamferLeader(nx,ny,path[tip-3]-path[tip],path[tip-2]-path[tip+1]);
    }

    internal static double ChamferTextLeft(double x,double nx,double width) => nx<0 ? x-width : x;

    // 小件全剖按投影占用与间距核定，优先沿剖切箭头方向布置。局部剖允许移到空区，
    // 全剖超出实际可用区时，清理并核对本轮创建物后改试局部剖。大型板件不能因缩小比例被误作小件。
    // 标识和尺寸均需在图框内且互相避让。普通投影视图和全剖跟随图纸比例，局部放大和辅助视图除外。
    internal static bool PreferFullSection(double partWidth,double partHeight,double gap) =>
        Positive(partWidth) && Positive(partHeight) && Positive(gap) && Math.Max(partWidth,partHeight)<=gap*4;
    internal static double SectionDirectionPenalty(double dx,double dy,double arrowX,double arrowY) =>
        dx*arrowX+dy*arrowY>0 ? 0 : 1;
    // 视图位置和比例分开控制。局部剖视可移到任意安全留白，仍随图页缩放。
    // 仅独立放大的详图和辅助视图例外。自检核对原生关联标志，数字相等不代表存在关联。
    internal static bool NeedsScaleLink(bool detail,bool auxiliary) => !detail && !auxiliary;
    internal static bool ScaleLinked(bool linked,double actual,double expected) =>
        linked && Positive(expected) && Positive(actual) && Math.Abs(actual-expected)<=1e-8;
    internal const string ScaleLinkFinding = "视图未随图纸比例联动，请核对「使用图纸比例」或父视图比例。";
    internal static int ProjectionAlignments(double dx,double dy) =>
        (Math.Abs(dx)<=AlignmentTolerance ? 1 : 0)+(Math.Abs(dy)<=AlignmentTolerance ? 1 : 0);

    // 主体外径和台阶轴向尺寸优先在同一真形主视图表达，禁止用悬空点或短投影生成虚假尺寸。
    // 主体外形优先在主视图标注。菱形销的外径由主视图相对圆柱母线量取，
    // 对尖宽度在端面视图选择两个真实尖角。禁止用圆弧虚极值到单个尖角的偏移量代替。
    // 菱形销优先把相同零件、配置的原生模型外径复制到主视图。不得以同值或同名草图替代关联。
    // 复开只读时核对纸面两端实际箭头和模型投影极值，避免再次解引用已刷新过的模型尺寸。
    internal static bool FrontRimArrows(double[]? a,double[]? b,double left,double right,double scale,double size) =>
        a!=null && b!=null && Positive(size) && Math.Abs(ArrowSpan(a,b,scale)-size)<=StationTolerance &&
        MeasuredExtremes(Math.Min(a[0],b[0]),Math.Max(a[0],b[0]),left,right,scale);

    internal static bool SamePinDimension(string source,string target,string targetView)
    {
        var a=source?.Split('@');
        var b=target?.Split('@');
        if(a?.Length!=4 || b?.Length!=4 || string.IsNullOrWhiteSpace(targetView) ||
            a[3]==targetView || b[3]!=targetView || a[0].Length==0 || a[1].Length==0 ||
            a[0]!=b[0] || a[1]!=b[1]) return false;
        var i=a[2].LastIndexOf('-');
        var j=b[2].LastIndexOf('-');
        return i>0 && j>0 && a[2].Substring(0,i)==b[2].Substring(0,j) &&
            int.TryParse(a[2].Substring(i+1),out _) && int.TryParse(b[2].Substring(j+1),out _);
    }

    internal static bool OpposedTips(double low,double high,double center,double crossLow,double crossHigh,
        double crossCenter,double diameter,double scale) =>
        Positive(scale) && Positive(diameter) && high-low>StationTolerance &&
        high-low<diameter*scale-StationTolerance && Math.Abs((high+low)*.5-center)<=StationTolerance &&
        Math.Abs(crossLow-crossCenter)<=StationTolerance && Math.Abs(crossHigh-crossCenter)<=StationTolerance;
    internal static bool VirtualTipOffset(double start,double end,double low,double high,double center,
        double diameter,double scale,double tolerance) =>
        start<end && low<high && (Math.Abs(start-(center-diameter*scale/2))<=tolerance &&
            Math.Abs(end-low)<=tolerance && start<low-tolerance ||
            Math.Abs(end-(center+diameter*scale/2))<=tolerance && Math.Abs(start-high)<=tolerance && end>high+tolerance);
    // 主体外径须核实同轴圆柱面、真实可见圆边、有效范围和真实投影，退刀槽直径与槽宽分别标注。
    internal static bool CylinderSpan(double a,double b,double center,double diameter,double scale,double overlap) =>
        Positive(scale) && Positive(diameter) && overlap>StationTolerance &&
        Math.Abs((a+b)*.5-center)<=StationTolerance && Math.Abs(Math.Abs(a-b)/scale-diameter)<=StationTolerance;
    // 螺纹按实际加工面、螺距和深度归并，保留真实孔位。通孔不套用其他面的盲孔深度。
    // 生成的深度一律使用 SOLIDWORKS 符号库，读取时兼容原有文字和原生符号。
    internal static string NativeNote(string text) => Regex.Replace(text.Replace("⌀","<MOD-DIAM>").Replace("⌴","<HOLE-SPOT>"),
        @"(?:螺纹深度?|深度?|↧)\s*(?=\d)","<HOLE-DEPTH>");
    internal static string NoteText(string? text) => (text ?? "").Replace("\r","").Replace("<MOD-DIAM>","⌀").Replace("Ø","⌀").Replace("<HOLE-SPOT>","⌴").Replace("<HOLE-DEPTH>","深 ").Replace("↧","深 ");
    internal static bool RecessSides(double opening,double shoulder,double major,double pilot) =>
        opening > shoulder ? major > opening && pilot < shoulder :
        opening < shoulder && major < opening && pilot > shoulder;

    // R03 同面同规格的相邻螺纹孔按实际孔心合并，不按导入的装饰螺纹条数计孔。
    // 原始孔组经阵列复制时每组标一次规格并交代总数。不得再叠加整阵列的重复孔标注。
    // 只合并可核实的相同公制通螺纹。异面、深度或公差不一致、关联不明的规格保持独立。
    internal static bool SameThroughTap(string size,string otherSize,string grade,string otherGrade,
        double depth,double otherDepth,double bore,double otherBore) =>
        !string.IsNullOrEmpty(size) && size==otherSize && grade==otherGrade && Positive(depth) &&
        Positive(bore) && Math.Abs(depth-otherDepth)<=StationTolerance && Math.Abs(bore-otherBore)<=StationTolerance;

    // 单个向导螺纹孔的两条引线若确实指向同一底孔，可合为关联标注。孔径仍取原生测量值。
    // 多孔、带公差或附文、不确定孔口的尺寸继续独立保留。
    internal static bool CombineThreadPilot(int holeCount,int matchingPilotCount) =>
        holeCount==1 && matchingPilotCount==1;

    internal static string ThreadQuantity(int perGroup, int total, string size) =>
        perGroup>1 && total>=perGroup && total%perGroup==0 && !string.IsNullOrWhiteSpace(size)
        ? perGroup.ToString(CultureInfo.InvariantCulture)+"-"+size+
            (total==perGroup ? "" : "（共"+(total/perGroup).ToString(CultureInfo.InvariantCulture)+"组，合计"+
                total.ToString(CultureInfo.InvariantCulture)+"孔）") : "";

    // R03 保留有公差的底孔直径，同时核实关联的螺纹规格，不允许二者互相代替。
    // 同一向导特征在分割面上可能返回整组数量。只有数量和规格均吻合才复用。
    internal static bool CoversThreadGroup(string? text,string? size,int count) =>
        count > 1 && HasThreadSize(text,size) && Regex.IsMatch(text ?? "",
            @"^\s*" + count.ToString(CultureInfo.InvariantCulture) + @"\s*[-×xX]\s*(?:M|<MOD-DIAM>|[⌀ØΦφ∅])",
            RegexOptions.IgnoreCase);

    // SW 的单行读数常以空格补边。保留原点到文字的前导间隔，末尾填充不是可见字形。
    // 坐标共线时，不能把下一个尺寸到共用基线的连接段误判成穿过文字。
    internal static double InkWidth(string run,double height) =>
        run.TrimEnd().Sum(c => c > 255 ? 1d : char.IsWhiteSpace(c) || c == '.' || c == ',' ? .32 : .64) * height;

    // 排版和自检用同一纸面字框和接触公差。不得通过隐藏尺寸或改变显示值消除冲突。
    internal static bool AcceptPlacement(int oldOverlaps, int oldCrossings, int overlaps, int crossings) =>
        overlaps < oldOverlaps || overlaps == oldOverlaps && crossings < oldCrossings;

    // CL12 正对加工面才使用辅助视图。法向余弦绝对值，拒绝斜投影距离。
    internal static bool TrueShape(double normalCosine) => Math.Abs(Math.Abs(normalCosine) - 1) <= 1e-8;

    // R04 按纸面实际线段判定内部交点。共用孔心、端点接触及平行线无需折弯。
    // 同等文字净空下先选不与孔径、圆角和其他孔说明相交的路线。回读无冲突才提前结束试排。
    // 长孔说明可能跨越整个邻近投影。除了当前位置，按孔口重新搜索视图四侧的净空，允许跨侧移动。
    internal static IEnumerable<(double X,double Y)> NoteOffsets(double px,double py,double x,double y,
        double left,double bottom,double right,double top,double width,double step)
    {
        for(int i=-18;i<=18;i++)
            for(int j=-12;j<=12;j++) yield return (i*step,j*step);
        for(int row=1;row<=6;row++)
        for(int col=-10;col<=10;col++)
        {
            var dx=x-px+col*step;
            var dy=y-py+col*step;
            yield return (dx,top-py+(row+1)*step);
            yield return (dx,bottom-py-row*step);
            yield return (left-px-width-row*step,dy);
            yield return (right-px+row*step,dy);
        }
    }

    // 孔说明也属于引线。只比较同视图，正交坐标轴的尺寸界线互交不作引线冲突。
    // 引线净空先用纸面包围范围排除远处线段。水平与垂直线的零面积范围也要参与判断。
    internal static bool LineBoundsMeet(double left,double bottom,double right,double top,
        double otherLeft,double otherBottom,double otherRight,double otherTop) =>
        left<=otherRight && otherLeft<=right && bottom<=otherTop && otherBottom<=top;

    // 移动一处文字后，实际回读的引线交叉数量不能上升。
    internal static bool RoutePreservesCrossings(int before,int after) => after<=before;

    // 原生箭尖可核实时，允许预测持平且文字净空的方案参加有限试排。最终只接受实际改善的方案。
    internal static bool TrialLeaderRoute(int oldScore,int placement,int prediction,bool realAnchor) =>
        prediction<oldScore || realAnchor && placement==0 && prediction==oldScore;

    internal static bool CompareLeaders(bool sameView,bool firstRouted,bool secondRouted,bool orthogonalOrdinates) =>
        sameView && firstRouted && secondRouted && !orthogonalOrdinates;

    internal static bool LeadersCross(double ax, double ay, double bx, double by,
        double cx, double cy, double dx, double dy)
    {
        const double endpointClearance = 0.00015;
        if (Math.Max(ax,bx) < Math.Min(cx,dx) || Math.Min(ax,bx) > Math.Max(cx,dx) ||
            Math.Max(ay,by) < Math.Min(cy,dy) || Math.Min(ay,by) > Math.Max(cy,dy)) return false;
        var ux = bx - ax; var uy = by - ay;
        var vx = dx - cx; var vy = dy - cy;
        var divisor = ux * vy - uy * vx;
        if (Math.Abs(divisor) < 1e-12) return false;
        var t = ((cx-ax)*vy - (cy-ay)*vx) / divisor;
        var u = ((cx-ax)*uy - (cy-ay)*ux) / divisor;
        return Math.Min(t, 1-t) * Math.Sqrt(ux*ux + uy*uy) > endpointClearance &&
            Math.Min(u, 1-u) * Math.Sqrt(vx*vx + vy*vy) > endpointClearance;
    }

    // R10 图形数据使用图页坐标的米。一对箭头必须可辨、具有长度；普通剖视还须同向。
    internal static string? SectionArrowIssue(double[]? arrows, double[]? segments, bool aligned)
    {
        if (arrows == null || arrows.Length != 12 || segments == null || segments.Length < 6 ||
            segments.Length % 6 != 0 || Array.Exists(arrows, x => double.IsNaN(x) || double.IsInfinity(x)) ||
            Array.Exists(segments, x => double.IsNaN(x) || double.IsInfinity(x))) return "未能读取完整的剖切线和两端箭头。";
        const double tolerance = 1e-6;
        bool Distinct(double[] p, int i, int j) => Math.Abs(p[i]-p[j]) > tolerance || Math.Abs(p[i+1]-p[j+1]) > tolerance;
        var cut = false;
        for (var i = 0; i < segments.Length; i += 6) cut |= Distinct(segments, i, i+3);
        if (!cut) return "剖切线没有可核实的长度。";
        if (!Distinct(arrows, 0, 3) || !Distinct(arrows, 6, 9)) return "剖切箭头长度为零。";
        if (!Distinct(arrows, 3, 9)) return "两端剖切箭头重合。";
        var ax = arrows[3]-arrows[0]; var ay = arrows[4]-arrows[1];
        var bx = arrows[9]-arrows[6]; var by = arrows[10]-arrows[7];
        if (!aligned && ax*bx + ay*by < DirectionAgreement * Math.Sqrt((ax*ax+ay*ay)*(bx*bx+by*by)))
            return "普通剖视的两端箭头方向不一致。";
        return null;
    }

    internal static bool? ArrowsFaceSection(double[]? arrows, double[]? parent, double[]? section)
    {
        if (arrows?.Length != 12 || parent == null || section == null || parent.Length < 9 || section.Length < 9) return null;
        // 将子视图朝观察者的法向投到母视图纸面，剖切观察方向与之相反。
        var nx = parent[0]*section[2] + parent[3]*section[5] + parent[6]*section[8];
        var ny = parent[1]*section[2] + parent[4]*section[5] + parent[7]*section[8];
        var dx = arrows[3]-arrows[0]; var dy = arrows[4]-arrows[1];
        var norm = Math.Sqrt((nx*nx+ny*ny)*(dx*dx+dy*dy));
        if (double.IsNaN(norm) || double.IsInfinity(norm) || norm < 1e-9) return null;
        return dx*nx + dy*ny <= -DirectionAgreement*norm;
    }

    // UPLM 工程图标注标准。每次修订同步维护生成、自检和回归用例。
    // 更多设置的“启用标注”和“生成后自检”相互独立。关闭标注同时停用模型尺寸导入和补标。
    // 关闭自检跳过生成后的质量核对，不取消文件、源模型与配置的保存校验。手动检查图纸始终独立。
    // GB/T 4458.4—2003 规定尺寸界线、圆弧半径及 45° 倒角注法。
    // GB/T 4457.4—2002 为中心线及其他图线的依据，GB/T 4458.6—2002 为剖视表达的依据。
    // UPLM 按以下规则选择视图、基准和可核实的实体引用。
    // 外形总宽、总高优先主视图。主视图标注较少时，能可靠表达的其他尺寸也优先放主视图。
    // 总长、总宽、总高和外径均需完整标出。已有总尺寸后，保留有实际用途的局部尺寸。
    // 同侧嵌套尺寸从内到外排序，同一视图中基准和测量范围一致的重复普通尺寸只保留一次。
    // 定位从同一实体基准起算。凸台标两侧全宽，孔中心高度优先实体底面。
    // 对称中心线贯穿该视图内的整个轮廓。圆柱、台阶轴、缩颈等沿真实回转轴贯穿整个轴向视图。
    // 局部孔轴线、短轴线、端面十字中心标记不能代替完整轴线。圆孔和腰形孔分别核对。
    // 过孔轴的剖视图也必须显示贯穿中心线，包含沉孔口、台阶和底孔。单段短轴或端面十字不能替代。
    // 多边形、削边或锥形端头可能遮挡整圆。端面同心轮廓与实体外圆柱同轴时，
    // 沿所证实的回转轴向每个对应正投影视图补贯穿轴线，不能用端面十字或局部短轴代替。
    // 该证据仅用于中心线，不把非圆形端头改作外径。沿用主体外圆最小占比，排除偏心孔及小凸点。
    internal const double MainCylinderRatio = .30;
    internal static bool CenteredBossProfile(double width, double height, double diameter, double dx, double dy) =>
        Positive(width) && Positive(height) && Positive(diameter) &&
        diameter >= MainCylinderRatio * Math.Max(width,height) && diameter <= Math.Min(width,height) + ContactTolerance &&
        Math.Abs(dx) <= ContactTolerance && Math.Abs(dy) <= ContactTolerance;

    internal static double AxisExtension(double length) => Math.Min(.002,length/10);
    internal static bool FullCylinderAxis(double from,double to,double first,double last,double crossFirst,double crossLast,
        double center,double tolerance) => Positive(to-from) && Positive(tolerance) &&
        Math.Abs(crossFirst-center)<=tolerance && Math.Abs(crossLast-center)<=tolerance &&
        Math.Min(first,last)<=from+tolerance && Math.Max(first,last)>=to-tolerance;
    // 同视图同加工面的相同普通孔或螺纹孔可合并数量，例如 6-⌀8 或 6-M10。
    // 比较孔型、尺寸、深度、螺距和公差。孔位密集时优先按实际节距表达，禁止逐孔串标。
    // R 值的引线指向真实可见圆弧。C 值放在能看到实际斜边的视图，包含符合条件的俯视图。
    // 沉孔同时标直径和轴向深度。优先在能切到孔轴并关联台阶的局部剖视图标注。
    // A：内孔倒角斜边在正投影视图不可见时，剖切面须经过已核实的孔轴，标注关联真实斜边。
    // B：沉孔无法可靠剖切时，允许在孔口关联引线标出已核实的孔径与深度，并提醒核对剖视。
    // C：固定比例空间不足时保留所选比例并提示。自动比例用留足标注空间的标准比例。
    // D：新建草稿默认采用 SOLIDWORKS 文档级 GB 基础制图标准，然后按方案执行 UPLM 标注。
    // 默认 GB 且启用标注时，倒角从沿边改为带箭头的水平引线。切换标准时保留模板去尾零意图，
    // 旧版智能模式按去尾零显示，不改标注精度、模型数值或公差值。未开启标注时只设置基础标准。
    // 手选 .sldstd 优先，不用 GB 覆盖其样式。检查已有图纸只提示与默认规则的差异，不回写。
    // 每批生成前重读当前系统模板。指定文件不可用时允许重选，不自动换成其他同名模板或标准。
    // 检查既有图纸不依赖上述外部文件。
    // 几何证据不足时提示复核。标注引线只能关联实际轮廓。
    // R02 沉孔按同一孔组核对底孔径及通盲、沉孔径与深度。锥形埋头孔核对口径和夹角。孔口与剖视可以互补。
    // R03 按设计保留螺纹制式、细牙螺距、分数规格及已有等级。禁止按孔径推定螺纹。
    // R04 有明确公共定位基准时允许自动生成关联坐标尺寸。同轴向已有坐标或设计定位尺寸时保留。缺少公共基准时只标已核实的孔距并提示。
    // R10 按母视图核对剖切线、方向、字母、局部放大范围及独立比例。
    // R14 仅审核装配图。按引用配置、实际组件及明细表核对已有序号与数量。
    // R15 仅审核焊接图。按接头、侧别和部位核对图内焊缝符号及说明，歧义交设计复核。
    // G01 标注模型实际最终尺寸。毫米可省略单位，其他单位须明示。中间工序或毛坯尺寸须注明适用阶段。
    // G02 明确作为参考保留的尺寸以圆括号表达，保留独立公差及功能尺寸。
    // G03 同一组重复要素仅给出一次数量。现有手写前缀与阵列数量并存时核对分组和实例。
    // 可直接命名模型顶点，也可在零件配置/文件属性「孔位公共基准」指定已有的命名顶点。
    internal const string HoleDatumProperty = "孔位公共基准";

    internal const string DefaultStandardHint = "留空使用 GB";
    internal static bool UseDefaultGb(string? standardFile) => string.IsNullOrWhiteSpace(standardFile);

    internal static bool ApplyGbAnnotationStyle(string? standardFile, bool annotationsEnabled) =>
        annotationsEnabled && UseDefaultGb(standardFile);

    // 可见名称来自 SOLIDWORKS 的总体制图标准。外部文件的主体与格式由用户指定，不能按文件名推断。
    internal static string? StandardFinding(string? actual, string? standardFile)
    {
        if (!UseDefaultGb(standardFile) || actual == "GB") return null;
        return string.IsNullOrWhiteSpace(actual)
            ? "未能读取总体制图标准，请在文档属性中核对。"
            : "总体制图标准为 " + actual + "，与 UPLM 默认 GB 不同，请核对图纸要求。";
    }
    internal static bool HasNestedQuantity(string? text) => Regex.IsMatch(text ?? "",
        @"(?:^|[\s(（])\d+\s*[-×xX]\s*\d+\s*[-×xX]\s*(?:[⌀ØΦφ∅]|M\s*\d|<MOD-DIAM>|沉孔|螺纹)", RegexOptions.IgnoreCase);

    // 只读复核按显示引用检查箭尖与实际可见圆弧。装饰螺纹按所属特征分组，
    // 缺少引用时仅对当前配置唯一匹配的规格提醒，不能据此消重或确认孔数。
    internal static string? UniqueTapForReview(string text,Dictionary<string,(string Rule,string Size)> features)
    {
        string? match = null;
        foreach (var pair in features)
        {
            if (pair.Value.Rule != "R03" || !HasThreadSize(text,pair.Value.Size)) continue;
            if (match != null) return null;
            match = pair.Key;
        }
        return match;
    }

    internal static bool HasThreadSize(string? text, string? design)
    {
        if (string.IsNullOrWhiteSpace(design)) return false;
        string Normalize(string value) => Regex.Replace(value.ToUpperInvariant(), @"\s+", "")
            .Replace("×", "X").Replace(',', '.');
        return Regex.IsMatch(Normalize(ThreadDesignationText(text ?? "")), @"(?:(?<![A-Z])|(?<=\dX))" +
            Regex.Escape(Normalize(design!)) + @"(?![\d./X])");
    }

    internal static bool ShowsViewScale(string? text, double expected)
    {
        foreach (Match ratio in Regex.Matches(text ?? "", @"(?<a>\d+(?:[.,]\d+)?)\s*[:∶]\s*(?<b>\d+(?:[.,]\d+)?)"))
        {
            if (double.TryParse(ratio.Groups["a"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var a) &&
                double.TryParse(ratio.Groups["b"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var b) &&
                b > 0 && Math.Abs(a / b - expected) < 1e-8) return true;
        }
        return false;
    }

    internal static bool ReferenceDesignation(string? name) => Regex.IsMatch(name ?? "",
        @"^(?:REF|参考)(?:$|[_\s@-])", RegexOptions.IgnoreCase);
    internal static bool ReferenceText(string? prefix, string? suffix) =>
        Regex.IsMatch((prefix ?? "") + " " + (suffix ?? ""),
            @"(?:^|[\s（(])(?:REF\.?|REFERENCE|参考(?:尺寸)?|仅供参考)(?:$|[\s）)])", RegexOptions.IgnoreCase);

    internal static bool StageNeedsQualification(string? name, string? text) =>
        Regex.IsMatch(name ?? "", @"毛坯|粗加工|中间工序|STOCK_|ROUGH_", RegexOptions.IgnoreCase)
        && !Regex.IsMatch(text ?? "", @"毛坯|粗加工|工序|加工前|加工后|STOCK|ROUGH|OP\s*\d", RegexOptions.IgnoreCase);

    internal const string ChamferStyleFinding = "45°倒角应采用 C 值或距离×角度的组合标注。";
    internal const string ChamferAttachmentFinding = "倒角尺寸缺少当前视图中的实际可见斜边，请核对标注引用。";
    internal const string CounterboreFinding = "沉孔应同时核对孔径与深度，优先使用穿过孔轴的局部剖视图。";
    internal const string CounterboreFallbackFinding = "已在孔口关联标注沉孔直径及深度，请核对局部剖视表达。";
    internal const string HiddenChamferFinding = "未能核实穿过孔轴并显示倒角斜边的局部剖视，请核对剖视及倒角。";
    internal const int PreferredFrontDimensionCount = 8;
    internal const int MinimumChainHoleCount = 3;
    internal const string FixedScaleFinding = "已保留所选比例，图纸的标注空间不足，请核对幅面。";
    internal const string AutomaticScaleFinding = "当前图框无法容纳带标注留白的标准比例，请核对幅面。";

    // UPLM 已确认的比例档。图纸、轴测和辅助视图按从大到小的顺序适配，
    // 1:2 空间不足时优先试 1:3。手选沿用原顺序，1:20 以下的小比例仅供自动适配。
    internal static readonly (double Numerator,double Denominator)[] PreferredScales =
        { (5,1), (2,1), (1,1), (1,2), (1,3), (1,5), (1,10), (1,20), (1,50), (1,100) };

    internal static (double Numerator,double Denominator) FitScale(double limit) =>
        PreferredScales.FirstOrDefault(s=>s.Numerator/s.Denominator<=limit);

    internal static string[] ScaleOptions() => new[] { "自动适配","按模板" }.Concat(
        PreferredScales.Where(s=>s.Denominator<=10).OrderBy(s=>s.Numerator).ThenBy(s=>s.Denominator)
            .Select(s=>s.Numerator.ToString(CultureInfo.InvariantCulture)+":"+s.Denominator.ToString(CultureInfo.InvariantCulture))).ToArray();

    internal static bool IsAutomaticScale(string? scale) =>
        string.IsNullOrWhiteSpace(scale) || scale == "模板" || scale == "按模板" || scale == "自动适配";

    // GB/T 4458.4—2003 §5.9 reserves the C notation for verified 45° chamfers.
    internal static bool IsFortyFiveDegreeChamfer(double radians)
    {
        var acute = Math.Abs(radians) % Math.PI;
        return Math.Abs(Math.Min(acute, Math.PI - acute) - Math.PI / 4) <= ChamferAngleTolerance;
    }

    internal static bool IsSemicircle(double sweep) => Math.Abs(sweep - Math.PI) <= StraightSlotAngleTolerance;

    // Straight slots have two equal semicircles facing outwards, not any pair of round features.
    internal static bool FormsStraightSlot(double x1, double y1, double mx1, double my1,
        double x2, double y2, double mx2, double my2)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        if (distance <= 0.0001) return false;
        var ax = mx1 - x1;
        var ay = my1 - y1;
        var bx = mx2 - x2;
        var by = my2 - y2;
        var da = Math.Sqrt(ax * ax + ay * ay);
        var db = Math.Sqrt(bx * bx + by * by);
        return da > 0 && db > 0 && (ax * dx + ay * dy) / (da * distance) < -DirectionAgreement
            && (bx * dx + by * dy) / (db * distance) > DirectionAgreement;
    }

    internal static bool SymmetricFeatureWidth(double left, double right, double center, double tolerance) =>
        left < center && center < right && Math.Abs((left + right) / 2 - center) <= tolerance;

    internal static bool StrictlyContainsDimension(double outerStart, double outerEnd, double innerStart,
        double innerEnd, double tolerance) => outerStart <= innerStart + tolerance && outerEnd >= innerEnd - tolerance &&
            outerEnd - outerStart > innerEnd - innerStart + tolerance;

    internal static double DistanceFromBottom(double bottom, double center) => center - bottom;

    internal static bool HasCounterboreDimensions(double mouthDiameter, double boreDiameter, double depth) =>
        mouthDiameter > boreDiameter && boreDiameter > 0 && depth > 0 && !double.IsInfinity(mouthDiameter) &&
        !double.IsInfinity(depth);
}
