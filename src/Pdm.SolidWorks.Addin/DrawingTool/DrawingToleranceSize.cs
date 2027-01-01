using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using SizeRule=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules.ToleranceSize;
using Category=SolidWorks.Interop.swconst.swUserPreferenceOption_e;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 仅在一次生成或只读复核内按原生类别缓存标量。比例和宽度系数互相独立。
    private readonly Dictionary<(Category Category,bool Fit),(SizeRule Rule,double Main)> toleranceSizes=new();

    internal static Category DimensionCategory(swDimensionType_e kind,bool hole) => hole?Category.swDetailingHoleDimension:kind switch
        {
            swDimensionType_e.swDiameterDimension or swDimensionType_e.swDiametricLinearDimension=>Category.swDetailingDiameterDimension,
            swDimensionType_e.swRadialDimension or swDimensionType_e.swRadialLinearDimension=>Category.swDetailingRadiusDimension,
            swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension=>Category.swDetailingLinearDimension,
            swDimensionType_e.swAngularDimension=>Category.swDetailingAngleDimension,
            swDimensionType_e.swArcLengthDimension=>Category.swDetailingArcLengthDimension,
            swDimensionType_e.swChamferDimension=>Category.swDetailingChamferDimension,
            swDimensionType_e.swOrdinateDimension or swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension=>Category.swDetailingOrdinateDimension,
            _=>Category.swDetailingDimension
        };

    private (SizeRule Rule,double Main) ToleranceStyle(swDimensionType_e kind,bool hole,bool fit=false)
    {
        var category=DimensionCategory(kind,hole);
        if(toleranceSizes.TryGetValue((category,fit),out var found)) return found;
        int option=(int)category;
        var e=document.Extension;
        var font=e.GetUserPreferenceTextFormat((int)swUserPreferenceTextFormat_e.swDetailingDimensionTextFormat,option) as ITextFormat;
        var same=e.GetUserPreferenceToggle((int)(fit?swUserPreferenceToggle_e.swDetailingDimensionsToleranceFitTolUseDimensionFont:swUserPreferenceToggle_e.swDetailingDimensionsToleranceUseDimensionFont),option);
        var sizing=(swDetailingToleranceTextSizing_e)e.GetUserPreferenceInteger((int)(fit?swUserPreferenceIntegerValue_e.swDetailingToleranceFitTolTextSizing:swUserPreferenceIntegerValue_e.swDetailingToleranceTextSizing),option);
        var scale=sizing==swDetailingToleranceTextSizing_e.swToleranceTextSizeUsingScaleValue;
        if(!same && !scale && sizing!=swDetailingToleranceTextSizing_e.swToleranceTextSizeUsingHeightValue)
            return default;
        var scaleKey=fit?swUserPreferenceDoubleValue_e.swDetailingToleranceFitTolTextScale:swUserPreferenceDoubleValue_e.swDetailingToleranceTextScale;
        var heightKey=fit?swUserPreferenceDoubleValue_e.swDetailingToleranceFitTolTextHeight:swUserPreferenceDoubleValue_e.swDetailingToleranceTextHeight;
        var value=same?1:e.GetUserPreferenceDouble((int)(scale?scaleKey:heightKey),option);
        var rule=new SizeRule(same,scale,value);
        if(font==null || !(font.CharHeight>0) || !rule.Valid) return default;
        return toleranceSizes[(category,fit)]=(rule,font.CharHeight);
    }

    private static bool HasDeviation(int type) => (swTolType_e)type is swTolType_e.swTolBILAT or
        swTolType_e.swTolSYMMETRIC or swTolType_e.swTolFITWITHTOL or swTolType_e.swTolFITTOLONLY;

    private static bool FontMatches(IDimensionTolerance t,SizeRule rule) =>
        t.GetFontUseDimension()==rule.Same && (rule.Same || t.GetFontUseScale()==rule.Scaled &&
        Math.Abs((rule.Scaled?t.GetFontScale():t.GetFontHeight())-rule.Value)<1e-8);

    private void ApplyToleranceSize(IView view,IDisplayDimension d,IDimension parameter,IDisplayDimension[] all,bool hole,List<string> findings)
    {
        void Report(string reason) => findings.Add(view.GetName2()+" · SW25 "+d.GetNameForSelection()+" "+reason+"，请核对公差字号。");
        try
        {
            if(hole)
            {
                var variables=(d.GetHoleCalloutVariables() as object[] ?? Array.Empty<object>())
                    .OfType<ICalloutVariable>().Where(v=>HasDeviation(v.ToleranceType)).ToArray();
                var rule=ToleranceStyle(swDimensionType_e.swDiameterDimension,true).Rule;
                if(!rule.Valid){Report("未读到孔标注文档设置");return;}
                foreach(var v in variables)
                {
                    // 向导孔与普通切除孔的变量有时读到相同比例，但后者仍显示模型字号。
                    // 写回所属类别的文档值，复开仍检查实际显示片段。
                    v.UseTextScale=rule.Scaled;
                    if(rule.Scaled)
                    {
                        v.TextScale=rule.Value;
                    }
                    else if(Math.Abs(v.TextHeight-rule.Value)>1e-8) v.TextHeight=rule.Value;
                }
                if(d.GetDisplayData() is IDisplayData data && data.GetTextCount() is int count && count>0)
                {
                    var runs=Enumerable.Range(0,count).Select(data.GetTextAtIndex).ToArray();
                    var digits=Rules.DeviationDigits(runs).ToArray();
                    if(digits.Length==0) return;
                    var name=d.GetNameForSelection();
                    var reference=Rules.ReadbackKey(name,view.GetName2(),out var modelHole);
                    PluginDiagnosticLog.Record("原生孔偏差",name+" · 变量 "+variables.Length+" · 字高 "+
                        string.Join("/",digits.Select(i=>Millimetres(data.GetTextHeightAtIndex(i)))));
                    // 原生切除孔有时没有带偏差的向导变量。只从当前工程图解析 RD 参考尺寸。
                    if(variables.Length==0 && !modelHole && reference!=null &&
                       document.Parameter(reference) is IDimension local && local.IsReference() &&
                       local.FullName.EndsWith(".Drawing",StringComparison.OrdinalIgnoreCase) &&
                       local.Tolerance is IDimensionTolerance localTol && HasDeviation(localTol.Type) &&
                       !FontMatches(localTol,rule))
                    {
                        if(!localTol.SetFont(rule.Same,rule.Scaled,rule.Value) || !FontMatches(localTol,rule))
                            Report("未能确认孔径偏差字高");
                    }
                }
                return;
            }
            if(parameter?.Tolerance is not IDimensionTolerance t || !HasDeviation(t.Type)) return;
            var kind=(swDimensionType_e)d.Type2;
            var style=ToleranceStyle(kind,false);
            if(!style.Rule.Valid){Report("未读到尺寸文档设置");return;}
            if(FontMatches(t,style.Rule)) return;
            var selection=d.GetNameForSelection();
            var key=Rules.ReadbackKey(selection,view.GetName2(),out var model);
            if(key==null){Report("未能核实尺寸所属文档");return;}
            if(model)
            {
                // 导入的 IDimensionTolerance 直接引用模型，即使 GetSaveFlag 为假也不能对它 SetFont。
                if(kind!=swDimensionType_e.swDiameterDimension || !TransferTolerance(view,d,parameter,t,all,style.Rule))
                    Report("保留模型原尺寸，未找到能安全承接公差的图纸尺寸");
                else pendingSketchTolerances.Remove(selection);
                return;
            }
            if(!t.SetFont(style.Rule.Same,style.Rule.Scaled,style.Rule.Value) || !FontMatches(t,style.Rule))
                Report("未能确认文档字号已生效");
        }
        catch(COMException ex)
        {
            PluginDiagnosticLog.Record("公差字号继承",ex.ToString());
            Report("未能确认原生公差设置");
        }
    }

    // 只读复核复用排版读取的实际片段，避免 SW2022 复开后经显示对象访问模型尺寸。
    private void CheckToleranceSize(IDisplayDimension d,swDimensionType_e kind,bool hole,string label,List<string> findings)
    {
        string name=null;
        try
        {
            // 未运行完整排版核对或长标注超出排版片段上限时，只读一次原生文字片段。
            if(!audit.FullTexts.ContainsKey(d))
            {
                if(d.GetDisplayData() is not IDisplayData display || display.GetTextCount()<=0)
                {
                    findings.Add(label+" · SW27 "+d.GetNameForSelection()+" 未读到显示文字，请核实公差数字。");
                    return;
                }
                var runs=Enumerable.Range(0,display.GetTextCount()).Select(display.GetTextAtIndex).ToArray();
                audit.CaptureRuns(d,runs,display.GetTextHeightAtIndex);
            }
        }
        catch(COMException ex)
        {
            PluginDiagnosticLog.Record("公差字号自检",ex.ToString());
            findings.Add(label+" · SW27 未读到显示文字，请核实公差和配合字号。");
            return;
        }
        if(audit.DeviationHeights.TryGetValue(d,out var digits)) Check(digits,false,"SW27","公差数字");
        if(audit.FitHeights.TryGetValue(d,out var fits)) Check(fits,true,"SW34","配合代号");

        void Check(double[] heights,bool fit,string code,string what)
        {
            name??=Rules.FindingLabel(CheckedText(d));
            try
            {
                var (rule,main)=ToleranceStyle(kind,hole,fit);
                if(rule.Valid && heights.All(h=>h>0))
                {
                    var incorrect=heights.FirstOrDefault(h=>!rule.Matches(main,h));
                    if(incorrect>0)
                        findings.Add($"{label} · {code} 「{name}」{what}字高 {incorrect*1000:0.###} 毫米，文档要求 {rule.Height(main)*1000:0.###} 毫米，请核对局部字号。");
                    return;
                }
            }
            catch(COMException ex){PluginDiagnosticLog.Record("公差字号自检",ex.ToString());}
            findings.Add($"{label} · {code} 「{name}」未能核实{what}字高或文档设置，请复核。");
        }
    }

    private static bool SameTolerance(IDisplayDimension source,IDimensionTolerance tol,IDisplayDimension d)
    {
        var kind=tol.Type;
        var fit=kind==(int)swTolType_e.swTolFIT || kind==(int)swTolType_e.swTolFITWITHTOL ||
            kind==(int)swTolType_e.swTolFITTOLONLY;
        return DimensionParameter(d)?.Tolerance is IDimensionTolerance copy &&
            copy.Type==kind && Math.Abs(copy.GetMinValue()-tol.GetMinValue())<1e-10 &&
            Math.Abs(copy.GetMaxValue()-tol.GetMaxValue())<1e-10 &&
            (!fit || copy.GetHoleFitValue()==tol.GetHoleFitValue() && copy.GetShaftFitValue()==tol.GetShaftFitValue() &&
                copy.FitDisplayStyle==tol.FitDisplayStyle && copy.FitType==tol.FitType) &&
            d.GetPrimaryPrecision2()==source.GetPrimaryPrecision2() &&
            d.GetPrimaryTolPrecision2()==source.GetPrimaryTolPrecision2() &&
            d.GetAlternatePrecision2()==source.GetAlternatePrecision2() &&
            d.GetAlternateTolPrecision2()==source.GetAlternateTolPrecision2();
    }

    private static void CopyTolerance(IDisplayDimension source,IDimensionTolerance tol,IDisplayDimension d,IDimensionTolerance copy)
    {
        var kind=tol.Type;
        copy.Type=kind;
        if(kind==(int)swTolType_e.swTolFIT || kind==(int)swTolType_e.swTolFITWITHTOL || kind==(int)swTolType_e.swTolFITTOLONLY)
        {
            copy.FitType=tol.FitType;
            copy.SetFitValues(tol.GetHoleFitValue(),tol.GetShaftFitValue());
            copy.FitDisplayStyle=tol.FitDisplayStyle;
        }
        else if(kind!=(int)swTolType_e.swTolNONE) copy.SetValues(tol.GetMinValue(),tol.GetMaxValue());
        d.SetPrecision3(source.GetPrimaryPrecision2(),source.GetAlternatePrecision2(),
            source.GetPrimaryTolPrecision2(),source.GetAlternateTolPrecision2());
    }

    private bool TransferTolerance(IView view,IDisplayDimension source,IDimension parameter,
        IDimensionTolerance tol,IDisplayDimension[] dimensions,SizeRule rule)
    {
        if(ProtectedDesignDimension(source) || source.GetOverride() || !source.ShowDimensionValue ||
            source.GetAnnotation() is not IAnnotation old ||
            old.GetAttachedEntities3() is not object[] {Length:1} refs || refs[0] is not ISketchArc arc ||
            SketchCircleReference(refs[0]) is not double[] axis ||
            view.ReferencedDocument is not IPartDoc part) return false;
        string Prefix(IDisplayDimension x)=>(x.GetText(TextPrefix)??"").Trim();
        if(Prefix(source) is not ("" or "<MOD-DIAM>") ||
            new[]{TextSuffix,(int)swDimensionTextParts_e.swDimensionTextCalloutAbove,
                (int)swDimensionTextParts_e.swDimensionTextCalloutBelow}.Any(i=>!string.IsNullOrWhiteSpace(source.GetText(i)))) return false;
        var key=parameter.FullName.Split('@');
        if(key.Length<2 || part.FeatureByName(key[1]) is not IFeature sketch) return false;
        // 同一个草图经零件和圆柱父特征取得的 COM 包装对象可能不同。
        var sketchId=sketch.GetID();
        if(sketchId<=0) return false;
        var displayedLinear=source.DisplayAsLinear;
        var fullCircle=Convert.ToBoolean(arc.IsCircle());
        if(displayedLinear && !fullCircle) return false;
        var diameter=parameter.SystemValue;
        if(Math.Abs(axis[6]*2-diameter)>Rules.StationTolerance) return false;
        bool FromSketch(IEdge edge) =>
            (edge.GetTwoAdjacentFaces2() as object[]??Array.Empty<object>()).OfType<IFace2>().Any(f=>
                IsInternalCylinder(f,axis,diameter) && f.GetFeature() is IFeature owner &&
                owner.GetParents() is object[] parents && parents.OfType<IFeature>().Any(parent=>
                    parent.GetID()==sketchId && parent.Name==key[1]));
        bool SameFeature(IDisplayDimension x)
        {
            if(x==source || x.Type2!=(int)swDimensionType_e.swDiameterDimension || x.DisplayAsLinear ||
                Rules.ReadbackKey(x.GetNameForSelection(),view.GetName2(),out var model)==null || model ||
                !PlainDiameter(x) || Math.Abs(ReadValue(x)-diameter)>Rules.StationTolerance ||
                x.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                a.IsDangling() || a.GetAttachedEntities3() is not object[] {Length:1} edges || edges[0] is not IEdge edge ||
                edge.GetCurve() is not ICurve c || !c.IsCircle() || c.CircleParams is not double[] rim ||
                !SameAxis(axis,rim) || Math.Abs(rim[6]*2-diameter)>Rules.StationTolerance) return false;
            return Rules.ToleranceRimMatches(displayedLinear,fullCircle,false,axis,rim) && FromSketch(edge);
        }
        var matched=dimensions.Where(SameFeature).Take(2).ToArray();
        if(matched.Length==0 && pendingSketchTolerances.ContainsKey(source.GetNameForSelection()) &&
            old.GetPosition() is double[] {Length:>=2} pos && !view.IsBroken() && !view.IsCropped())
        {
            // 限定当前视图当前实体。不同孔口、同心台阶或现有孔标注存在歧义时保留设计尺寸。
            if(!layoutGeometry.TryGetValue(view,out var g) || g.Scale!=view.ScaleDecimal)
                g=ReadGeometry(view,true,partCoordinates:true,tableOnly:true);
            var rims=g.Circles.Where(h=>h.Entity is IEdge e && Math.Abs(h.Diameter-diameter)<=Rules.StationTolerance &&
                SameAxis(axis,h.Axis) && FromSketch(e)).ToArray();
            if(displayedLinear || rims.Length>1)
                rims=rims.Where(r=>Rules.ToleranceRimMatches(displayedLinear,fullCircle,rims.Length>1,axis,r.Axis)).ToArray();
            if(rims.Length!=1 || dimensions.Any(x=>x!=source && x.Type2==(int)swDimensionType_e.swDiameterDimension &&
                x.GetAnnotation() is IAnnotation a && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                RefersToHole(x,rims))) return false;
            return TryCreate(g,rims[0].Entity,null,diameter,swDimensionType_e.swDiameterDimension,
                ()=>document.AddDiameterDimension2(pos[0],pos[1],0) as IDisplayDimension,
                verify:x=>
                {
                    try { return SameFeature(x) && Transfer(x); }
                    catch(COMException ex) { RecordNativeAnnotation("原生孔径公差承接",view,ex); return false; }
                });
        }
        return matched.Length==1 && Transfer(matched[0]);

        bool Transfer(IDisplayDimension target)
        {
            var copy=DimensionParameter(target)?.Tolerance;
            if(copy?.Type!=(int)swTolType_e.swTolNONE) return false;
            var precision=target.GetPrimaryPrecision2();
            var alternate=target.GetAlternatePrecision2();
            var tolPrecision=target.GetPrimaryTolPrecision2();
            var altTolPrecision=target.GetAlternateTolPrecision2();
            bool accepted=false;
            try
            {
                CopyTolerance(source,tol,target,copy);
                if(!copy.SetFont(rule.Same,rule.Scaled,rule.Value) || !FontMatches(copy,rule) ||
                    !SameTolerance(source,tol,target) || !target.ShowDimensionValue || target.GetOverride()) return false;
                var transferred=ToleranceCode(target,false,DimensionParameter(target),TolerancePrecision);
                if(string.IsNullOrEmpty(transferred)) return false;
                HideDimension(source);
                accepted=old.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                if(accepted)
                {
                    var oldKey=(view.GetName2(),source.GetNameForSelection());
                    if(toleranceProof.Remove(oldKey))
                        toleranceProof[(oldKey.Item1,target.GetNameForSelection())]=transferred;
                    toleranceLabels.Add(target);
                    PluginDiagnosticLog.Record("公差承接",parameter.FullName+" → "+target.GetNameForSelection());
                }
                return accepted;
            }
            finally
            {
                if(!accepted)
                {
                    copy.Type=(int)swTolType_e.swTolNONE;
                    target.SetPrecision3(precision,alternate,tolPrecision,altTolPrecision);
                }
            }
        }
    }
}
