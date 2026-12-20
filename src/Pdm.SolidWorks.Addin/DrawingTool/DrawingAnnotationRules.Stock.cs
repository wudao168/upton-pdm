using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    [Flags]
    internal enum StockTopic
    {
        None=0, Origin=1, Surface=2, Allowance=4, Datum=8, Draft=16, Radius=32,
        Parting=64, Profile=128, Tolerance=256, Acceptance=512
    }

    internal static readonly string[] StockFields={
        "毛坯来源","毛坯模型","毛坯配置","毛坯图号","毛坯图版次","毛坯工艺文件","铸锻工艺文件","毛坯制造方式",
        "毛坯保留面","毛坯加工面","加工面范围","毛坯加工余量","机加工余量","毛坯定位基准","成品加工基准","毛坯基准转换",
        "毛坯拔模方向","毛坯拔模斜度","铸造圆角","锻造圆角","毛坯圆角","毛坯分型线","分型线","飞边处理",
        "毛坯壁厚","毛坯加强筋","毛坯凸台","毛坯公差","铸造公差","锻造公差","毛坯检验要求","铸锻检验要求"
    };

    private static readonly Regex StockContext=new(@"毛坯|铸件|锻件|铸造|锻造|铸态|锻态|铸锻|铸面|锻面",
        RegexOptions.CultureInvariant);
    private static readonly Regex StockPhase=new(@"毛坯|铸态|锻态|铸造(?:后|态)|锻造(?:后|态)|粗加工|中间工序|(?<![A-Z])(?:AS[-_\s]?(?:CAST|FORGED)|STOCK|ROUGH)(?![A-Z])",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex FinishedPhase=new(@"成品|精加工|最终加工|完成加工|(?<!粗)(?:机)?加工后|(?<![A-Z])FINISHED(?![A-Z])",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

    internal static bool StockStage(string text)=>!string.IsNullOrEmpty(text) && StockPhase.IsMatch(text);
    internal static bool FinishedStockStage(string text)=>!string.IsNullOrEmpty(text) && FinishedPhase.IsMatch(text);
    internal static bool StockStageDeclared(string name,string visible)=>StockStage(visible) || StockStage(name);

    internal static StockTopic StockTopics(string text,bool knownStock=false)
    {
        if(string.IsNullOrWhiteSpace(text)) return StockTopic.None;
        var stock=StockContext.IsMatch(text);
        if(!stock && (!knownStock || !Regex.IsMatch(text,@"余量|保留面|加工面范围|加工分界|成品加工基准|拔模|出模|分型|飞边|合模线")))
            return StockTopic.None;
        var result=StockTopic.None;
        if(stock && Regex.IsMatch(text,@"来源|模型|图号|图样|版次|配置|制造方式|工艺文件") ||
            text=="铸件" || text=="锻件")
            result|=StockTopic.Origin;
        if(stock || knownStock)
        {
            if(Regex.IsMatch(text,@"保留面|保留区|铸面|锻面|不加工面|(?:机)?加工面|清根|加工分界")) result|=StockTopic.Surface;
            if(text.Contains("余量")) result|=StockTopic.Allowance;
            if(text.Contains("基准")) result|=StockTopic.Datum;
            if(Regex.IsMatch(text,@"拔模|出模|脱模方向")) result|=StockTopic.Draft;
            if(text.Contains("圆角")) result|=StockTopic.Radius;
            if(Regex.IsMatch(text,@"分型|飞边|合模线")) result|=StockTopic.Parting;
            if(Regex.IsMatch(text,@"壁厚|加强筋|凸台")) result|=StockTopic.Profile;
            if(Regex.IsMatch(text,@"公差|允许偏差")) result|=StockTopic.Tolerance;
            if(Regex.IsMatch(text,@"检验|验收|检测|局部处理|去氧化皮|喷丸")) result|=StockTopic.Acceptance;
            if(stock && result==StockTopic.None) result|=StockTopic.Origin;
        }
        return result;
    }

    internal static bool NeedsStockFace(StockTopic topics)=>
        (topics&(StockTopic.Surface|StockTopic.Allowance|StockTopic.Draft|StockTopic.Radius|
            StockTopic.Parting|StockTopic.Profile))!=0;

    internal static double? DeclaredStockAngle(string text)
    {
        var number=Regex.Match(text,@"(?:拔模(?:斜度|角(?:度)?)?|出模角)\s*[:：=]?\s*(?<angle>\d+(?:[.,]\d+)?)\s*(?:°|度)");
        return number.Success && double.TryParse(number.Groups["angle"].Value.Replace(',','.'),
            NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var angle) && angle>0 && angle<180
            ? angle*Math.PI/180 : null;
    }

    internal static bool StockGeneralRequirement(string text)=>Regex.IsMatch(text,@"(?:未注|其余|全部|所有|通用)(?:的)?(?:毛坯|铸造|锻造)?(?:圆角|公差|表面)");
    internal static bool AllowanceSides(string text)=>Regex.IsMatch(text,@"单边|双边|每侧|每边|径向(?:单边|每边)|总余量|总量|两侧合计");
    internal static bool StockSourceField(string field)=>field is "毛坯来源" or "毛坯模型" or "毛坯图号" or "毛坯工艺文件" or "铸锻工艺文件";
    internal static bool StockSourceMention(string text)=>Regex.IsMatch(text,
        @"(?:毛坯模型|毛坯图(?:号|样)?|毛坯工艺文件|铸锻工艺文件)\s*(?:[:：=]|见)\s*\S|(?:见|按|参照)\s*\S+(?:毛坯图|毛坯工艺)");
}
