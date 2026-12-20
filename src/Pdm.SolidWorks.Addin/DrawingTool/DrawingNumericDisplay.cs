using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Pref=SolidWorks.Interop.swconst.swUserPreferenceIntegerValue_e;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // NU01～NU22 只核对原生文档，不设置单位、位数、零值样式或尺寸覆盖。
    internal static readonly Pref[] NumericStylePreferences =
    {
        Pref.swUnitsLinear, Pref.swUnitsAngular, Pref.swUnitsDualLinear, Pref.swUnitsDecimalRounding,
        Pref.swDetailingLeadingZero, Pref.swDetailingDimTrailingZero, Pref.swDetailingTrailingZeroTolerance,
        Pref.swDetailingAngleTrailingZero, Pref.swDetailingAngleTrailingZeroTolerance,
        Pref.swDetailingLinearDimPrecision, Pref.swDetailingLinearTolPrecision,
        Pref.swDetailingAltLinearDimPrecision, Pref.swDetailingAltLinearTolPrecision,
        Pref.swDetailingAngularDimPrecision, Pref.swDetailingAngularTolPrecision
    };

    internal static double MetresPerUnit(int unit) => (swLengthUnit_e)unit switch
    {
        swLengthUnit_e.swMM=>.001, swLengthUnit_e.swCM=>.01, swLengthUnit_e.swMETER=>1,
        swLengthUnit_e.swINCHES=>.0254, swLengthUnit_e.swFEET=>.3048,
        swLengthUnit_e.swMICRON=>1e-6, swLengthUnit_e.swNANOMETER=>1e-9,
        swLengthUnit_e.swANGSTROM=>1e-10, swLengthUnit_e.swMIL=>.0000254, swLengthUnit_e.swUIN=>.0000000254,
        _=>double.NaN
    };

    // 严格区分单值、偏差、极限、双单位和孔注。不能拼接分开的数字来构造一个读数。
    internal const string DisplayDecimal=@"[+-]?(?:[0-9]+(?:[.,][0-9]+)?|[.,][0-9]+)";
    internal static readonly Regex SimpleReading=new Regex(
        @"^\s*(?:[（(]\s*)?(?<symbol>Ø|⌀|Φ|φ|∅|R|<MOD-DIAM>)?\s*(?<main>"+DisplayDecimal+
        @")\s*(?<unit>mm|cm|m|in|ft|″|""|毫米|英寸|°|rad)?\s*(?:\[\s*(?<alt>"+DisplayDecimal+
        @")\s*(?<other>mm|cm|m|in|ft|″|""|毫米|英寸)?\s*\])?\s*[)）]?\s*$",RegexOptions.CultureInvariant);
    internal static readonly Regex Sexagesimal=new Regex(@"^\s*(?<deg>\d+)\s*°\s*(?<min>\d+(?:[.,]\d+)?)\s*['′]\s*(?:(?<sec>\d+(?:[.,]\d+)?)\s*[""″])?\s*$");
    internal static readonly Regex ToleranceReading=new Regex(
        @"^\s*(?:Ø|⌀|Φ|φ|∅|R|<MOD-DIAM>)?\s*(?<main>"+DisplayDecimal+
        @")\s*(?<fit>(?:[A-HJ-KM-NP-Z]|[a-hj-km-np-z]|[Jj][Ss])(?:01|1[0-8]|\d))?\s*(?:(?<pm>±|<MOD-PM>)\s*(?<sym>"+
        DisplayDecimal+@")|(?<a>[+-]\s*\d+(?:[.,]\d+)?|0(?:[.,]0+)?)\s*(?<b>[+-]\s*\d+(?:[.,]\d+)?|0(?:[.,]0+)?))\s*$");

    internal static double ReadingNumber(string token) => double.TryParse(token.Replace(',','.').Replace(" ",""),
        NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value) &&
        !double.IsInfinity(value)?value:double.NaN;
    internal static int FractionDigits(string token)
    {
        int dot=Math.Max(token.IndexOf('.'),token.IndexOf(','));
        return dot<0?0:token.Length-dot-1;
    }

    internal static double PrintedUnit(string unit,double fallback)=>unit switch
    {
        "mm" or "毫米"=>.001, "cm"=>.01, "m"=>1, "in" or "英寸" or "″" or "\""=>.0254,
        "ft"=>.3048, "°"=>Math.PI/180, "rad"=>1, _=>fallback
    };
}

internal sealed partial class DrawingReadback
{
    private readonly Dictionary<Pref,int> numberSettings=new();
    internal int NumberSetting(Pref key)
    {
        if(!numberSettings.TryGetValue(key,out var value))
            numberSettings[key]=value=key is Pref.swUnitsLinear or Pref.swUnitsAngular or Pref.swUnitsDualLinear ?
                sheetDocument.GetUserPreferenceIntegerValue((int)key) :
                sheetDocument.Extension.GetUserPreferenceInteger((int)key,(int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);
        return value;
    }

    internal bool ConflictingOrdinate(IDisplayDimension dimension,double expected,double reading)
    {
        if(LengthUnit(dimension)!=(int)swLengthUnit_e.swMM) return false;
        var precision=dimension.GetPrimaryPrecision2();
        if(precision==(int)swDimensionPrecisionSettings_e.swPrecisionFollowsDocumentSetting)
            precision=NumberSetting(Pref.swDetailingLinearDimPrecision);
        return Rules.RejectStation(expected,reading,precision,Truncated);
    }

    private bool Truncated=>NumberSetting(Pref.swUnitsDecimalRounding)==(int)swUnitsDecimalRounding_e.swUnitsDecimalRounding_Truncate;
    private bool? dual;
    private bool DocumentDual=>dual??=sheetDocument.Extension.GetUserPreferenceToggle(
        (int)swUserPreferenceToggle_e.swDetailingDualDimensions,(int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);

    private readonly Dictionary<IDisplayDimension,bool> docUnits=new();
    internal bool DocumentUnits(IDisplayDimension d)=>docUnits.TryGetValue(d,out var doc)?doc:docUnits[d]=d.GetUseDocUnits();
    private readonly Dictionary<IDisplayDimension,int> lengthUnits=new();
    internal int LengthUnit(IDisplayDimension d)
    {
        if(!lengthUnits.TryGetValue(d,out var value))
            lengthUnits[d]=value=DocumentUnits(d)?NumberSetting(Pref.swUnitsLinear):d.GetUnits();
        return value;
    }

    private readonly Dictionary<(IView View,bool Angle,double Unit,double Printed),(double Native,string Id)> rounded=new();
    // NU12～15 以纸面文字自身的纵向为准。分段顺序、旋转角、零偏差都不能由数组序号推断。
    private bool? UpperReadingAboveLower(IDisplayDimension d,double lower,double upper,double factor)
    {
        if(!(upper>lower) || !(factor>0) || double.IsInfinity(factor)) return null;
        if(!locatedRuns.TryGetValue(d,out var runs))
        {
            if(d.GetDisplayData() is not IDisplayData display) return null;
            var count=display.GetTextCount();
            var positions=new List<(string,double,double)>();
            for(int i=0;i<count;i++)
            {
                if(display.GetTextPositionAtIndex(i) is not double[] xy || xy.Length<2) continue;
                var a=display.GetTextAngleAtIndex(i);
                positions.Add((display.GetTextAtIndex(i),xy[1]*Math.Cos(a)-xy[0]*Math.Sin(a),a));
            }
            runs=positions.ToArray();
        }
        var values=runs.Select(r=>(r.Level,r.Angle,Reading:Rules.SimpleReading.Match((r.Text??"").Replace('−','-').Replace('－','-').Trim())))
            .Where(r=>r.Reading.Success && !r.Reading.Groups["alt"].Success)
            .Select(r=>(r.Level,r.Angle,Value:Rules.ReadingNumber(r.Reading.Groups["main"].Value)*factor)).ToArray();
        var lo=values.Where(r=>Math.Abs(r.Value-lower)<=1e-10).ToArray();
        var hi=values.Where(r=>Math.Abs(r.Value-upper)<=1e-10).ToArray();
        if(lo.Length!=1 || hi.Length!=1 || !(Math.Abs(lo[0].Angle-hi[0].Angle)<1e-7) ||
            !(Math.Abs(lo[0].Level-hi[0].Level)>1e-5)) return null;
        return hi[0].Level>lo[0].Level;
    }

    private void CheckNumericDisplay(IView view,IDisplayDimension d,string raw,string id,
        swDimensionType_e kind,List<string> findings,bool generating)
    {
        var label=ViewName(view)+" · "+id+" · ";
        void Review(string reason)=>findings.Add(label+reason);
        void Wrong(string reason)
        {
            var message=label+"NU20 明确错值 · "+reason;
            if(generating) throw new DrawingToolException(message+"本件未提交。");
            findings.Add(message);
        }

        if(Overridden(d) || string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            var text=raw.Trim().Replace('−','-').Replace('－','-');
            var call=Callout(d);
            bool angle=kind==swDimensionType_e.swAngularDimension;
            bool diameter=kind==swDimensionType_e.swDiameterDimension;
            bool radius=kind==swDimensionType_e.swRadialDimension;
            if(text.IndexOf('\uFFFD')>=0 || text.IndexOf('□')>=0)
                Review("NU19 待核实 · 显示文字存在替代字符，请核对数字、符号和模板字体。");
            if(call || kind==swDimensionType_e.swChamferDimension)
            {
                var format=Prefix(d)+" "+Suffix(d);
                if(call)
                {
                    if(!Regex.IsMatch(text,@"[⌀ØΦφ∅]|<MOD-DIAM>|[MmGgRr]\s*[\d.]|UN[CF]|NPT|攻丝|螺纹|槽") ||
                        Regex.IsMatch(format,@"<HOLE-DEPTH>|<hw-(?:thread|hole)depth>",RegexOptions.IgnoreCase) &&
                        !Regex.IsMatch(text,@"深|↧|<HOLE-DEPTH>|DEPTH",RegexOptions.IgnoreCase) ||
                        Regex.IsMatch(format,@"M\s*\d") && !Regex.IsMatch(text,@"M\s*\d"))
                        Review("NU16/NU19 待核实 · 请核对孔径、螺纹规格、螺距、深度符号和原始单位。");
                }
                else if(!Regex.IsMatch(text,@"[Cc]\s*[\d.,]|°|<MOD-DEG>|[xX×]"))
                    Review("NU19 待核实 · 请核对倒角的 C、角度或双距离表达与模板是否一致。");
                return; // 数量、孔径、螺距、深度由孔组及倒角专用规则逐项核对。
            }
            if(kind is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension)
            {
                if(LengthUnit(d)!=(int)swLengthUnit_e.swMM || double.IsNaN(Rules.OrdinateDisplay(text)))
                    Review("NU08 待核实 · 无法按毫米单值确认坐标，请核对实际单位、站位与基准。");
                return; // 坐标组按 D215～D222 单独核实，禁止用显示本身作为模型证据。
            }
            if(!angle && !diameter && !radius && kind is not (swDimensionType_e.swLinearDimension or
                swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension)) return;
            if(diameter && !Regex.IsMatch(text,@"[⌀ØΦφ∅]|<MOD-DIAM>") || radius && !Regex.IsMatch(text,@"R\s*[\d.,]"))
                Review("NU19 待核实 · 请核对直径或半径符号以及当前模板的显示方式。");
            var reading=Rules.SimpleReading.Match(text);
            if(!angle && DocumentDual && d.GetUseDocDual() && !reading.Groups["alt"].Success)
                Review("NU17 待核实 · 文档启用双单位，未能分离主副读数，请核对换算与显示。");
            var native=Math.Abs(Value(d));
            if(double.IsNaN(native) || double.IsInfinity(native))
            {
                Review("NU21 待核实 · 缺少可靠原生读数，请核对实体、配置与显示内容。");
                return;
            }
            var unit=angle?NumberSetting(Pref.swUnitsAngular):LengthUnit(d);
            var factor=angle?(unit==(int)swAngleUnit_e.swRADIANS?1:Math.PI/180):Rules.MetresPerUnit(unit);
            if(angle && !reading.Success && Rules.Sexagesimal.Match(text) is {Success:true} dms)
            {
                var minutes=Rules.ReadingNumber(dms.Groups["min"].Value);
                var seconds=dms.Groups["sec"].Success?Rules.ReadingNumber(dms.Groups["sec"].Value):0;
                var degrees=Rules.ReadingNumber(dms.Groups["deg"].Value)+minutes/60+seconds/3600;
                var step=dms.Groups["sec"].Success?1d/3600:1d/60;
                step*=Math.Pow(10,-Rules.FractionDigits(dms.Groups[dms.Groups["sec"].Success?"sec":"min"].Value));
                if(degrees==0 && native>1e-10 && !d.SupplementaryAngle()) Wrong("非零角度显示为零，请核对角度精度。");
                else if(minutes>=60 || seconds>=60 || Math.Abs(native*180/Math.PI-degrees)>step+1e-8)
                    Review("NU10 待核实 · 请核对角度、度分秒进位和补角方向。");
                return;
            }
            var tol=Parameter(d)?.Tolerance as IDimensionTolerance;
            var type=tol==null?swTolType_e.swTolNONE:(swTolType_e)tol.Type;
            if(type==swTolType_e.swTolLIMIT)
            {
                var limits=Regex.Matches(text,Rules.DisplayDecimal).Cast<Match>().Select(m=>Rules.ReadingNumber(m.Value)*factor).OrderBy(v=>v).ToArray();
                if(limits.Length!=2 || double.IsNaN(factor) || Math.Abs(limits[0]-native-tol.GetMinValue())>1e-10 ||
                    Math.Abs(limits[1]-native-tol.GetMaxValue())>1e-10)
                    Review("NU15 待核实 · 请核对上下极限、偏差及显示精度，保留原始极限表达。");
                else if(UpperReadingAboveLower(d,limits[0],limits[1],factor)!=true)
                    Review("NU15 待核实 · 上下极限的纸面位置无法确认或次序异常，请核对。");
                return;
            }
            var fit=type is swTolType_e.swTolFIT or swTolType_e.swTolFITWITHTOL;
            if(fit)
            {
                var required=new[]{tol.GetHoleFitValue(),tol.GetShaftFitValue()}.Where(f=>!string.IsNullOrWhiteSpace(f)).ToArray();
                if(required.Length==0 || required.Any(f=>!Regex.IsMatch(text,Regex.Escape(f)+@"(?!\d)")))
                    Review("NU14 待核实 · 请核对孔轴公差带、大小写和配合显示。");
            }
            if(type is swTolType_e.swTolBILAT or swTolType_e.swTolSYMMETRIC or swTolType_e.swTolFITWITHTOL or swTolType_e.swTolFITTOLONLY)
            {
                var deviations=Rules.ToleranceReading.Match(text);
                bool symmetric=type==swTolType_e.swTolSYMMETRIC;
                bool complete=deviations.Success && !double.IsNaN(factor) && symmetric==deviations.Groups["pm"].Success;
                if(complete)
                {
                    var a=Rules.ReadingNumber(deviations.Groups[symmetric?"sym":"a"].Value)*factor;
                    var b=symmetric?-a:Rules.ReadingNumber(deviations.Groups["b"].Value)*factor;
                    // 原生文字段的枚举顺序不保证等于纸面上下顺序。
                    complete=symmetric ? a>=0 && Math.Abs(a-Math.Max(Math.Abs(tol.GetMinValue()),Math.Abs(tol.GetMaxValue())))<=1e-10 :
                        Math.Abs(Math.Min(a,b)-tol.GetMinValue())<=1e-10 && Math.Abs(Math.Max(a,b)-tol.GetMaxValue())<=1e-10;
                }
                if(complete && !symmetric && UpperReadingAboveLower(d,tol.GetMinValue(),tol.GetMaxValue(),factor)!=true)
                    Review("NU13 待核实 · 请核对偏差在纸面上的上下位置及零值，保留原始公差。");
                if(!complete) Review("NU12/NU13 待核实 · 请核对偏差位数、正负号、零值和公差表达，保留设计公差。");
                if(deviations.Success) reading=deviations;
            }
            if(!reading.Success && type==swTolType_e.swTolFIT)
            {
                // 仅剥离原生参数明确提供的完整配合代号，不从数字串猜基本值。
                var basic=text;
                foreach(var token in new[]{tol.GetHoleFitValue(),tol.GetShaftFitValue()})
                    if(!string.IsNullOrWhiteSpace(token)) basic=Regex.Replace(basic,Regex.Escape(token)+@"(?!\d)","");
                reading=Rules.SimpleReading.Match(basic.Trim().TrimEnd('/'));
                if(!reading.Success) Review("NU14 待核实 · 未能分离原生配合代号与基本尺寸，请核对原文。");
            }
            if(!reading.Success)
            {
                if(!fit && type is not (swTolType_e.swTolBILAT or swTolType_e.swTolSYMMETRIC or swTolType_e.swTolFITTOLONLY))
                    Review("NU21 待核实 · 复合读数不能作为单一基本尺寸解析，请核对符号、单位和原始标注。");
                return;
            }
            var main=reading.Groups["main"].Value;
            var suffix=reading.Groups["unit"].Value;
            var printed=Rules.PrintedUnit(suffix,factor);
            if(double.IsNaN(factor) || printed!=factor || angle && suffix!="°" && suffix!="rad")
            {
                Review("NU01/NU10 待核实 · 请核对原生单位、角度符号及模板显示。");
                return;
            }
            if((diameter && reading.Groups["symbol"].Value=="R") ||
                (radius && Rules.DiameterPrefix(reading.Groups["symbol"].Value)))
            {
                Review("NU19 待核实 · 径向尺寸的原生类型与符号不同，请核对直径和半径转换。");
                return;
            }
            var number=Rules.ReadingNumber(main);
            if(double.IsNaN(number) || number<0)
            {
                Review("NU21 待核实 · 请核对显示数值、符号和测量方向。");
                return;
            }
            if(number<1 && (main.StartsWith(".") || main.StartsWith(",")) &&
                NumberSetting(Pref.swDetailingLeadingZero)==(int)swDetailingLeadingZero_e.swLeadingZero_Show)
                Review("NU04 模板差异 · 当前文档要求显示前导零，请核对小数点前的零值。");

            const double epsilon=1e-10;
            int digits=Rules.FractionDigits(main);
            var layoutDigits=NumberSetting(angle?Pref.swDetailingAngularDimPrecision:Pref.swDetailingLinearDimPrecision);
            var zeros=(swDetailingDimTrailingZero_e)NumberSetting(angle?Pref.swDetailingAngleTrailingZero:Pref.swDetailingDimTrailingZero);
            if(layoutDigits>=0 && layoutDigits<=12 && digits!=layoutDigits &&
                (digits>layoutDigits || zeros==swDetailingDimTrailingZero_e.swDimShowTrailingZeroes))
            {
                var local=d.GetPrimaryPrecision2();
                if(local==(int)swDimensionPrecisionSettings_e.swPrecisionFollowsDocumentSetting)
                    Review("NU02/NU03 模板差异 · 显示小数位或尾随零与文档要求不一致，请核对同类尺寸设置。");
                else if(local!=layoutDigits)
                    Review("NU22 模板差异 · 保留单项精度，请核对模型设计位数与文档精度。");
            }
            var key=(view,angle,factor,number);
            if(rounded.TryGetValue(key,out var prior) && Math.Abs(prior.Native-native)>epsilon)
                Review("NU07 显示精度不足 · 与「"+prior.Id+"」的原生值不同，均显示为 "+main+"，保留独立尺寸，请核对精度。");
            else rounded[key]=(native,id);

            // 非零被舍成零不能以“在半个显示单位内”放行。引用和类型不明时仅报告。
            var delta=Math.Abs(native-number*factor);
            if(delta>epsilon)
            {
                var step=factor*Math.Pow(10,-digits);
                var beyond=delta>(Truncated?step:step*.5)+epsilon;
                var zero=number==0 && native>epsilon;
                var switched=angle && Math.Abs(Math.PI-native-number*factor)<=step+epsilon ||
                    (diameter || radius) && Math.Min(Math.Abs(native*2-number*factor),Math.Abs(native*.5-number*factor))<=epsilon;
                var attached=Annotation(d) is IAnnotation a && Attached(a).Any(e=>e is IEdge or IFace2 or IVertex or ISilhouetteEdge);
                if((zero || beyond) && attached && !switched &&
                    (zero || tol!=null && (type is swTolType_e.swTolNONE or swTolType_e.swTolBASIC)) &&
                    (!angle || !d.SupplementaryAngle()) && (zero || angle || !d.GetRoundToFraction()))
                    Wrong(zero?"NU06 非零原生值显示为零，请核对模板精度。":
                        "显示「"+text+"」与原生值 "+(native/factor).ToString("G12",CultureInfo.InvariantCulture)+" 不符，请核对单位和符号。");
                else
                {
                    var precision=d.GetPrimaryPrecision2();
                    if(precision==(int)swDimensionPrecisionSettings_e.swPrecisionFollowsDocumentSetting)
                        precision=layoutDigits;
                    if(zero || beyond || precision>digits && delta>factor*Math.Pow(10,-precision)+epsilon ||
                        type!=swTolType_e.swTolNONE || angle || Rules.ReadbackKey(SelectionName(d),ViewName(view),out var bound)!=null && bound)
                        Review((angle?"NU11":"NU05")+" 待核实 · 显示「"+text+"」有舍入或读数差异，请核对设计精度、单位与模板。");
                }
            }
            if(reading.Groups["alt"].Success)
            {
                var token=reading.Groups["alt"].Value;
                var alt=Rules.MetresPerUnit(NumberSetting(Pref.swUnitsDualLinear));
                var converted=Rules.ReadingNumber(token)*alt;
                var limit=alt*Math.Pow(10,-Rules.FractionDigits(token))*(Truncated?1:.5);
                if(angle || double.IsNaN(converted) || Rules.PrintedUnit(reading.Groups["other"].Value,alt)!=alt || !d.GetUseDocDual())
                    Review("NU17 待核实 · 请核对主副单位、换算结果和各自显示精度。");
                else if(converted==0 && native>epsilon || Math.Abs(converted-native)>limit+epsilon)
                {
                    if(DocumentDual && delta<=epsilon && Annotation(d) is IAnnotation anchor &&
                        Attached(anchor).Any(e=>e is IEdge or IFace2 or IVertex))
                        Wrong("NU17 副单位「"+token+"」与主值及原生尺寸不符，请核对换算和精度。");
                    else Review("NU17 待核实 · 副单位读数与原生尺寸存在换算差异。");
                }
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("工程图数值显示核对",label+ex.ToString());
            Review("NU21 待核实 · 未完整取得单位、原生参数或显示精度，请核对图面。");
        }
    }
}
