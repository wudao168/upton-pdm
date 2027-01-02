using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using Pref=SolidWorks.Interop.swconst.swUserPreferenceIntegerValue_e;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // D245 孔、轴公差带区分大小写。空串表示已核实无单项公差，null 表示取证失败。
    internal static bool SameControl(string a,string b) =>
        a!=null && b!=null && string.Equals(a,b,StringComparison.Ordinal);

    internal static bool SuspectedFit(string designation) =>
        System.Text.RegularExpressions.Regex.IsMatch(designation??"",
            @"配合(?:孔|轴|面|段)|轴承(?:孔|位|座孔)|定位销孔|铰孔|压入孔|过盈|间隙配合|精镗|精铰");

    internal static bool ToleranceInk(string text) =>
        !string.IsNullOrEmpty(text) && System.Text.RegularExpressions.Regex.IsMatch(text,
            @"±|<MOD-PM>|[+−]\s*(?:\d|\.)|(?:\d|[Ø⌀])\s*(?:[A-HJ-KM-NP-Z]|[a-hj-km-np-z]|[Jj][Ss])(?:01|1[0-8]|\d)(?!\d)");
}

internal sealed partial class DrawingDimensioner
{
    private readonly HashSet<IDisplayDimension> toleranceLabels=new();
    private readonly Dictionary<(string View,string Name),string> toleranceProof=new();
    private readonly Dictionary<IView,Dictionary<object,string>> openingRequirements=new();

    private static bool HasFit(int type)=>(swTolType_e)type is swTolType_e.swTolFIT or
        swTolType_e.swTolFITWITHTOL or swTolType_e.swTolFITTOLONLY;

    // 只记录设计量和精度。字体、比例及字高由 SW25～SW35 单独核对。
    private static string ToleranceCode(IDisplayDimension d,bool hole,IDimension parameter,Func<Pref,int> setting=null)
    {
        try
        {
            string controls;
            if(hole)
            {
                if(d.GetHoleCalloutVariables() is not object[] variables) return null;
                var items=new List<string>();
                foreach(var v in variables.OfType<ICalloutVariable>())
                {
                    var type=v.ToleranceType;
                    if(type==(int)swTolType_e.swTolNONE) continue;
                    var item=$"{v.VariableName}/{type}/{ToleranceValue(v.ToleranceMin)}/{ToleranceValue(v.ToleranceMax)}";
                    if(HasFit(type)) item+=$"/{v.FitType}/{v.HoleFit}/{v.ShaftFit}/{v.FitDisplayStyle}";
                    items.Add(item);
                }
                if(items.Count==0) return "";
                controls=string.Join(";",items.OrderBy(x=>x,StringComparer.Ordinal));
            }
            else
            {
                if(parameter?.Tolerance is not IDimensionTolerance t) return null;
                var type=t.Type;
                if(type==(int)swTolType_e.swTolNONE) return "";
                controls=$"{type}/{ToleranceValue(t.GetMinValue())}/{ToleranceValue(t.GetMaxValue())}";
                if(HasFit(type)) controls+=$"/{t.FitType}/{t.GetHoleFitValue()}/{t.GetShaftFitValue()}/{t.FitDisplayStyle}";
            }
            var primary=d.GetPrimaryPrecision2();
            var precision=d.GetPrimaryTolPrecision2();
            var alternate=d.GetAlternatePrecision2();
            var alternateTolerance=d.GetAlternateTolPrecision2();
            if(setting!=null)
            {
                const int followsDocument=(int)swDimensionPrecisionSettings_e.swPrecisionFollowsDocumentSetting;
                const int followsNominal=(int)swDimensionPrecisionSettings_e.swTolerancePrecisionFollowsNominal;
                var angular=d.Type2==(int)swDimensionType_e.swAngularDimension;
                if(primary==followsDocument) primary=setting(angular?Pref.swDetailingAngularDimPrecision:Pref.swDetailingLinearDimPrecision);
                if(alternate==followsDocument) alternate=setting(angular?Pref.swDetailingAngularDimPrecision:Pref.swDetailingAltLinearDimPrecision);
                if(precision==followsDocument) precision=setting(angular?Pref.swDetailingAngularTolPrecision:Pref.swDetailingLinearTolPrecision);
                if(alternateTolerance==followsDocument) alternateTolerance=setting(angular?Pref.swDetailingAngularTolPrecision:Pref.swDetailingAltLinearTolPrecision);
                if(precision==followsNominal) precision=primary;
                if(alternateTolerance==followsNominal) alternateTolerance=alternate;
            }
            return controls+$"|{primary}/{precision}/{alternate}/{alternateTolerance}";
        }
        catch(COMException ex)
        {
            PluginDiagnosticLog.Record("公差及配合读取",ex.ToString());
            return null;
        }
    }

    // SOLIDWORKS 可在重建后重新计算公差。证据使用一致的精度口径，消除浮点末位和负零的差异。
    private static string ToleranceValue(double value)
    {
        var rounded=Math.Round(value,12);
        return rounded==0?"0":rounded.ToString("R",CultureInfo.InvariantCulture);
    }

    private readonly Dictionary<Pref,int> tolerancePrecisionSettings=new();
    private int TolerancePrecision(Pref key)
    {
        if(!tolerancePrecisionSettings.TryGetValue(key,out var result))
            tolerancePrecisionSettings[key]=result=document.Extension.GetUserPreferenceInteger((int)key,
                (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);
        return result;
    }

    private void CaptureTolerance(IView view,IDisplayDimension d,bool hole,IDimension parameter,List<string> findings)
    {
        var code=ToleranceCode(d,hole,parameter,TolerancePrecision);
        if(code=="") return;
        var selection=d.GetNameForSelection();
        if(code==null)
        {
            if(Rules.ToleranceInk(DisplayText(d)))
            {
                toleranceLabels.Add(d);
                var issue=view.GetName2()+" · D244 "+selection+" 未能读取完整公差及精度，请核对原标。";
                if(!findings.Contains(issue)) findings.Add(issue);
            }
            return;
        }
        toleranceLabels.Add(d);
        if(string.IsNullOrEmpty(selection)) return;
        var key=(view.GetName2(),selection);
        if(!toleranceProof.ContainsKey(key)) toleranceProof.Add(key,code);
    }

    // D246 只用模型命名识别需要人工确认的配合意图，不由公称值、材料或相似件指定等级。
    private void CheckFitIntent(IView view,IDisplayDimension d,bool call,IAnnotation note,List<string> findings)
    {
        try
        {
            var kind=audit?.Kind(d)??(swDimensionType_e)d.Type2;
            if(!call && kind!=swDimensionType_e.swDiameterDimension &&
                !Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix))) return;
            if(audit==null && toleranceLabels.Contains(d)) return;
            var selection=audit?.SelectionName(d)??d.GetNameForSelection();
            if(audit!=null && audit.FitHeights.ContainsKey(d))
            {
                CheckFitSurface(view,note,selection,findings);
                return;
            }
            if(audit!=null && audit.DeviationHeights.ContainsKey(d)) return;
            var requested=Rules.SuspectedFit(selection?.Split('@').FirstOrDefault()) ||
                Rules.SuspectedFit(selection?.Split('@').Skip(1).FirstOrDefault());
            if(!requested)
            {
                var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[];
                if(refs==null || !refs.OfType<IEdge>().SelectMany(AdjacentFaces).Any(face=>
                    face.GetFeature() is IFeature f && Rules.SuspectedFit(f.Name))) return;
            }
            if(audit!=null) CheckFitSurface(view,note,selection,findings);
            if(Rules.ToleranceInk(audit==null?DisplayText(d):CheckedText(d))) return;
            if(audit!=null && ToleranceCode(d,call,call?null:audit.Parameter(d))!="") return;
            var message=view.GetName2()+" · D246 "+selection+" 疑似配合尺寸，未见单项公差。沿用图纸未注公差要求，请核对设计意图。";
            if(!findings.Contains(message)) findings.Add(message);
        }
        catch(COMException ex) { RecordNativeAnnotation("识别配合要求",view,ex); }
    }

    // 仅对本次生成实际读取的控制项比对，复开后按视图和尺寸标识重新解析，不持有旧文档的 COM 对象作为凭据。
    internal void VerifyToleranceControls(DrawingReadback saved,string stage,List<string> findings)
    {
        if(toleranceProof.Count==0) return;
        var unresolved=new HashSet<(string View,string Name)>(toleranceProof.Keys);
        var views=new HashSet<string>(unresolved.Select(k=>k.View));
        foreach(var v in saved.Views)
        {
            var name=v.GetName2();
            if(!views.Contains(name)) continue;
            foreach(var d in saved.Dimensions(v))
            {
                var key=(name,saved.SelectionName(d));
                if(!unresolved.Contains(key)) continue;
                try
                {
                    if(saved.Annotation(d) is not IAnnotation a || saved.Dangling(a) ||
                        a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                        saved.Overridden(d) || !saved.Callout(d) && !d.ShowDimensionValue) continue;
                    var call=saved.Callout(d);
                    var actual=ToleranceCode(d,call,call?null:saved.Parameter(d),saved.NumberSetting);
                    if(actual==null) continue;
                    if(!Rules.SameControl(toleranceProof[key],actual))
                    {
                        PluginDiagnosticLog.Record("D244 公差读回",stage+" · "+name+" · "+key.Item2+
                            " · 原生类型 "+d.Type2+" · 孔标注 "+call+" · 原要求 "+toleranceProof[key]+
                            " · 当前 "+actual);
                        throw new DrawingToolException(stage+" · D244 "+name+" "+key.Item2+
                            " 的公差、配合或精度与排版前不一致，本件未提交，请核对原始标注。");
                    }
                    unresolved.Remove(key);
                }
                catch(COMException ex) { RecordNativeAnnotation("复核设计公差",v,ex); }
            }
        }
        foreach(var key in unresolved)
            findings.Add(stage+" · D244 "+key.View+" "+key.Name+" 未核实公差来源或可见性，请复核原生尺寸。");
    }

    // D245 一幅视图只读取一次孔径及孔标注的实际附着，槽位、普通定位尺寸不参与孔规格比较。
    private Dictionary<object,string> OpeningRequirements(ViewGeometry view)
    {
        if(openingRequirements.TryGetValue(view.View,out var existing)) return existing;
        var parts=new Dictionary<object,List<string>>();
        foreach(var d in view.OriginalDimensions)
        {
            var call=audit?.Callout(d)??d.IsHoleCallout();
            if(!call && (audit?.Kind(d)??(swDimensionType_e)d.Type2)!=swDimensionType_e.swDiameterDimension &&
                !Rules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix))) continue;
            var note=audit==null?d.GetAnnotation() as IAnnotation:audit.Annotation(d);
            if(note==null || note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (audit?.Dangling(note)??note.IsDangling())) continue;
            var refs=audit?.Attached(note)??note.GetAttachedEntities3() as object[];
            if(refs==null || refs.Length==0) continue;
            var text=audit==null?DisplayText(d):CheckedText(d);
            var special=Rules.IndependentHoleRequirement(text) || Rules.ToleranceInk(text) ||
                Rules.PreserveChainControl(audit?.SelectionName(d)??d.GetNameForSelection());
            var code=ToleranceCode(d,call,call?null:audit==null?DimensionParameter(d):audit.Parameter(d));
            if((audit?.Overridden(d)??d.GetOverride())) code=null;
            if(code=="" && !special) continue;
            IEnumerable<IEdge> recipients=refs.OfType<IEdge>();
            // 仅复用本轮按实际孔口确认的完整成员，历史图或独立公差不推及同径邻孔。
            if(audit!=null && call && code!=null && audit.HoleMembers.TryGetValue((view.View.GetName2(),NativeHoleIdentity(d,note)),out var group) &&
                group.Config==view.View.ReferencedConfiguration && DrawingEngine.SamePath(group.Model,view.View.GetReferencedModelName()) &&
                group.Spec.CreationConflict(text).Length==0 && group.Axes.Any(axis=>DetailRefersTo(note,axis)))
            {
                var matched=group.Axes.Select(axis=>view.Circles.Where(c=>c.Entity is IEdge &&
                    Rules.SameOpening(axis,c.Axis)).Select(c=>(IEdge)c.Entity).Distinct().Take(2).ToArray()).ToArray();
                if(matched.All(row=>row.Length==1) && matched.Select(row=>row[0]).Distinct().Count()==group.Spec.Count &&
                    recipients.All(edge=>matched.Any(row=>Equals(row[0],edge)))) recipients=matched.Select(row=>row[0]);
            }
            foreach(var edge in recipients)
            {
                if(!parts.TryGetValue(edge,out var items)) parts[edge]=items=new();
                items.Add(code==null?null:code+(special?"|"+text:""));
            }
        }
        return openingRequirements[view.View]=parts.ToDictionary(x=>x.Key,x=>x.Value.Contains(null)?null:
            string.Join(";",x.Value.Distinct().OrderBy(s=>s,StringComparer.Ordinal)));
    }

    private string OpeningControl(ViewGeometry view,object edge) =>
        edge!=null && OpeningRequirements(view).TryGetValue(edge,out var token)?token:"";

    private bool CompatibleOpeningControls(ViewGeometry view,Anchor[] holes)
    {
        if(holes.Length<2) return true;
        var first=OpeningControl(view,holes[0].Entity);
        return holes.Skip(1).All(h=>Rules.SameControl(first,OpeningControl(view,h.Entity)));
    }

    // 只比较多引线实际附着的等径孔口，防止将同轴沉孔的不同级别当成不同孔的公差。
    private void ReviewCombinedControls(ViewGeometry view,Anchor[] holes,IDisplayDimension[] dimensions,
        string label,List<string> findings)
    {
        if(holes.Length<2) return;
        foreach(var d in dimensions.Where(audit.Callout))
        {
            var refs=audit.Attached(audit.Annotation(d));
            if(refs.Length<2) continue;
            var rims=holes.Where(h=>refs.Contains(h.Entity)).ToArray();
            if(rims.Length<2 || rims.Any(h=>!EquivalentValue(h.Diameter,rims[0].Diameter)) ||
                !rims.Any(h=>!SameCenter(h,rims[0])) || CompatibleOpeningControls(view,rims)) continue;
            findings.Add(label+" · D245 "+audit.SelectionName(d)+" 合注孔口的公差、配合或精度不一致或未核实，请逐孔核对。");
        }
    }

    private bool SameRecessControl(ViewGeometry view,Counterbore a,Counterbore b)
    {
        if(Equals(a.Mouth.Entity,b.Mouth.Entity)) return true;
        return Rules.SameControl(OpeningControl(view,a.Mouth.Entity),OpeningControl(view,b.Mouth.Entity)) &&
            Rules.SameControl(OpeningControl(view,a.Bore.Entity),OpeningControl(view,b.Bore.Entity));
    }
}
