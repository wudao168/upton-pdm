using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private bool RecessArrowCheck(IView view,IDisplayDimension d,IAnnotation a)
    {
        if(audit.Kind(d)!=swDimensionType_e.swDiameterDimension || d.DisplayAsLinear || d.GetOverride() ||
            !d.ShowDimensionValue || audit.Dangling(a) || d.GetDisplayData() is not IDisplayData data ||
            data.GetArrowHeadCount()!=2 || a.GetAttachedEntities3() is not object[] refs) return false;
        var first=data.GetArrowHeadAtIndex2(0) as double[];
        var last=data.GetArrowHeadAtIndex2(1) as double[];
        foreach(var edge in refs.OfType<IEdge>())
        {
            if(edge.GetCurve() is not ICurve c || !c.IsCircle() || c.CircleParams is not double[] axis || axis.Length<7 ||
                Project(axis,null,view.ModelToViewTransform) is not double[] center) continue;
            if(DrawingAnnotationRules.RecessArrows(first,last,center[0],center[1],axis[6]*2,audit.Scale(view))) return true;
        }
        return false;
    }

    private static string DisplayText(IDisplayDimension dim)
    {
        if (dim.GetDisplayData() is not IDisplayData display) return "";
        return string.Join(" ", Enumerable.Range(0, display.GetTextCount()).Select(display.GetTextAtIndex));
    }

    // 独立只读检查器内使用完整原生文本，不能拿经过裁剪的排版标签代替孔深、节距和单位。
    private readonly Dictionary<IDisplayDimension,string> checkedTexts = new();
    private string CheckedText(IDisplayDimension dim)
    {
        var texts=audit?.FullTexts ?? checkedTexts;
        return texts.TryGetValue(dim,out var value) ? value : texts[dim]=DisplayText(dim);
    }

    private static bool LinearDiameter(IDisplayDimension dim,swDimensionType_e kind,string prefix) =>
        kind==swDimensionType_e.swDiameterDimension ? dim.DisplayAsLinear :
        (kind is swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension)
        && DrawingAnnotationRules.DiameterPrefix(prefix);

    private bool TiltedDiameter(IDisplayDimension dim)
    {
        if (audit.FirstAngles.TryGetValue(dim,out var angle)) return !DrawingAnnotationRules.IsHorizontalText(angle);
        return dim.GetDisplayData() is IDisplayData display && display.GetTextCount()>0 &&
            !DrawingAnnotationRules.IsHorizontalText(display.GetTextAngleAtIndex(0));
    }

    private readonly Dictionary<(string Model, string Config), Dictionary<string, (string Rule, string Size)>> machiningByModel = new();
    private readonly HashSet<(string Model, string Config, string Feature)> representedMachining = new();
    private readonly Dictionary<(string Model,string Config,string Feature),IFeature> wizardCounterbores=new();

    private Dictionary<string, (string Rule, string Size)> MachiningFeatures(IView view, List<string> findings)
    {
        if (view.ReferencedDocument is not IPartDoc || view.ReferencedDocument is not IModelDoc2 model) return null;
        var config = view.ReferencedConfiguration;
        var key = (model.GetPathName(), config);
        if (machiningByModel.TryGetValue(key, out var features)) return features;
        features = new Dictionary<string,(string Rule, string Size)>(StringComparer.OrdinalIgnoreCase);
        machiningByModel.Add(key, features);
        if (!string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name, config, StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(view.GetName2() + " · 模型当前配置与视图配置不同，孔加工特征需按图上配置复核。");
            return features;
        }
        foreach (var feature in (model.FeatureManager.GetFeatures(true) as object[] ?? Array.Empty<object>()).OfType<IFeature>())
        {
            if (feature.GetTypeName2() != "HoleWzd") continue;
            var state=feature.IsSuppressed2((int)swInConfigurationOpts_e.swSpecifyConfiguration,new[]{config}) as bool[];
            if(!DrawingAnnotationRules.ReadActiveWizard(true,state) || HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 hole) continue;
            var type = ((swWzdHoleTypes_e)hole.Type).ToString();
            if (type.StartsWith("swCounterBore", StringComparison.Ordinal) || type.StartsWith("swCounterSink", StringComparison.Ordinal) ||
                type.StartsWith("swCounterSunk", StringComparison.Ordinal))
            {
                features[feature.Name]=("R02","");
                if(type.StartsWith("swCounterBore",StringComparison.Ordinal))
                    wizardCounterbores[(key.Item1,key.Item2,feature.Name)]=feature;
            }
            else if (IsThreadOrCountersink(type))
            {
                if (feature.GetFaceCount() == 0)
                {
                    findings.Add(System.IO.Path.GetFileName(key.Item1)+" ["+config+"] · R03 「"+feature.Name+"」"+
                        hole.FastenerSize+" 在当前配置未返回有效加工面，不能据特征名称补孔，请核对模型。");
                    continue;
                }
                features[feature.Name] = ("R03", hole.FastenerSize);
            }
        }
        return features;
    }

    private readonly List<(IView View,IFeature Owner,object[] References,string Text)> pendingPilots = new();

    private void RecordMachiningEvidence(IView view, Dictionary<string,(string Rule, string Size)> features,
        IAnnotation annotation, string text, bool nativeCallout)
    {
        if (features == null || features.Count == 0 || audit.Dangling(annotation)) return;
        var references = audit.Attached(annotation);
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var face in references.OfType<IFace2>().Concat(references.SelectMany(AdjacentFaces)).Distinct())
        {
            var owner=audit.HoleOwner(face);
            if (owner==null || !features.TryGetValue(owner.Name,out var info) || !seen.Add(owner.Name)) continue;
            if (info.Rule == "R02" && !nativeCallout && DrawingAnnotationRules.SplitPilot(text))
            {
                if (!pendingPilots.Any(p => ReferenceEquals(p.Owner,owner) && ReferenceEquals(p.References,references)))
                    pendingPilots.Add((view,owner,references,text));
                continue;
            }
            if (info.Rule == "R03" ? !DrawingAnnotationRules.HasThreadSize(text, info.Size) :
                !nativeCallout && !((DrawingAnnotationRules.RecessSymbol(text) || text.Contains("底孔") && text.Contains("沉孔")) && !text.Contains("待核对"))) continue;
            var path=((IModelDoc2)view.ReferencedDocument).GetPathName();
            representedMachining.Add((path,view.ReferencedConfiguration,owner.Name));
            if (nativeCallout || info.Rule!="R03" || DrawingAnnotationRules.HasSpecialHoleScope(text) ||
                DrawingAnnotationRules.HasSpecialHoleScope(owner.Name) || owner.GetFaceCount()!=1 ||
                HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 tap ||
                (swWzdHoleTypes_e)tap.Type!=swWzdHoleTypes_e.swTapThruCosmeticThread ||
                references.Length!=1 || references[0] is not IEdge rim || rim.GetCurve() is not ICurve curve ||
                !curve.IsCircle() || curve.CircleParams is not double[] axis ||
                !DrawingAnnotationRules.MentionsDiameter(text,axis[6]*2)) continue;
            var plane=AdjacentFaces(rim).FirstOrDefault(f=>IsPerpendicularPlane(f,axis));
            if (plane==null) continue;
            var same=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var other in CircleEdges(plane).Where(r=>EquivalentValue(r.Circle[6],axis[6])))
            {
                var wall=AdjacentFaces(other.Edge).FirstOrDefault(f=>IsInternalCylinder(f,other.Circle,other.Circle[6]*2));
                if (wall?.GetFeature() is IFeature feature && features.TryGetValue(feature.Name,out var rule) &&
                    rule.Rule=="R03" && !DrawingAnnotationRules.HasSpecialHoleScope(feature.Name) &&
                    feature.GetFaceCount()==1 && HoleDefinitions.Get(feature) is IWizardHoleFeatureData2 wizard &&
                    MatchingTaps(tap,wizard,axis[6]*2,other.Circle[6]*2)) same.Add(feature.Name);
            }
            if (same.Contains(owner.Name) && DrawingAnnotationRules.CoversThreadGroup(text,info.Size,same.Count))
                foreach (var name in same) representedMachining.Add((path,view.ReferencedConfiguration,name));
        }
    }

    internal void FinishMachiningCheck(string pageName, List<string> findings)
    {
        // SW 首次隐藏打开时剖切线可返回全零，等图形和箭头初始化完成再匹配。
        foreach (var pilot in pendingPilots)
        {
            try
            {
                if (PilotSectionVerified(pilot.View,pilot.Owner,pilot.References,pilot.Text))
                    representedMachining.Add((((IModelDoc2)pilot.View.ReferencedDocument).GetPathName(),
                        pilot.View.ReferencedConfiguration,pilot.Owner.Name));
            }
            catch (COMException error) { RecordNativeAnnotation("沉孔剖视关联",pilot.View,error); }
        }
        foreach (var check in audit.PendingSections)
        {
            try { check(findings); }
            catch (COMException ex) { PluginDiagnosticLog.Record("工程图沉孔复查",ex.ToString());findings.Add("未能完整核对剖面孔径与中心线，请复核。"); }
        }
        audit.PendingSections.Clear();
        representedMachining.UnionWith(audit.SectionMachining);
        RecoverSectionBoreOwners();
        foreach (var pair in machiningByModel)
        foreach (var feature in pair.Value)
            if (!representedMachining.Contains((pair.Key.Model, pair.Key.Config, feature.Key)))
                findings.Add(pageName + " · " + System.IO.Path.GetFileName(pair.Key.Model) + " [" + pair.Key.Config + "] · " + feature.Value.Rule + " 请核对「" + feature.Key + "」" +
                    (feature.Value.Rule == "R03" ? "的原设计螺纹规格 " + feature.Value.Size : "的孔口与剖视加工尺寸") +
                    "，整份图纸未读到完整关联标注。");
    }

    private void RecoverSectionBoreOwners()
    {
        // 背面轮廓经投影时，面所属特征可能不可读。用孔向导原生面清单核对同一对已验证的孔壁，
        // 并要求映射唯一。轴向位置、表面或配置没有确证时保留提醒。
        if(audit.SectionBoreWalls.Count==0) return;
        var byModel=wizardCounterbores.Keys.GroupBy(key=>(key.Model,key.Config));
        foreach(var model in byModel)
        {
            var walls=audit.SectionBoreWalls.Where(x=>x.Model==model.Key.Model && x.Config==model.Key.Config).ToArray();
            if(walls.Length==0) continue;
            var candidates=new Dictionary<IFace2,HashSet<(string Model,string Config,string Feature)>>();
            foreach(var key in model)
            {
                try
                {
                    if(wizardCounterbores[key].GetFaces() is not object[] faces) continue;
                    foreach(var face in faces.OfType<IFace2>())
                    {
                        if(!candidates.TryGetValue(face,out var owners)) candidates.Add(face,owners=new());
                        owners.Add(key);
                    }
                }
                catch(COMException error){ PluginDiagnosticLog.Record("工程图沉孔所属特征",error.Message); }
            }
            foreach(var wall in walls)
                if(candidates.TryGetValue(wall.Mouth,out var mouth) && candidates.TryGetValue(wall.Pilot,out var pilot))
                {
                    var shared=mouth.Intersect(pilot).Take(2).ToArray();
                    if(shared.Length==1) representedMachining.Add(shared[0]);
                }
        }
    }

    private static void ApplyDimensionColor(IAnnotation visible)
    {
        if (visible.Color != DrawingAnnotationRules.DimensionColor) visible.Color = DrawingAnnotationRules.DimensionColor;
    }

    internal void ApplyDimensionPresentation(IEnumerable<IView> views, bool importedOnly = false)
    {
        var extension = document.Extension;
        const int linear = (int)swUserPreferenceOption_e.swDetailingLinearDimension;
        const int stroke = (int)swUserPreferenceIntegerValue_e.swLineFontDimensionsStyle;
        const int weight = (int)swUserPreferenceIntegerValue_e.swLineFontDimensionsThickness;
        var style = extension.GetUserPreferenceInteger(stroke, linear);
        var thickness = extension.GetUserPreferenceInteger(weight, linear);
        const int textStyle = (int)swDisplayDimensionLeaderText_e.swBrokenLeaderHorizontalText;
        const int textKey = (int)swUserPreferenceIntegerValue_e.swDetailingDimensionTextAndLeaderStyle;
        foreach (var category in new[] { swUserPreferenceOption_e.swDetailingDiameterDimension, swUserPreferenceOption_e.swDetailingHoleDimension })
        {
            var option = (int)category;
            extension.SetUserPreferenceInteger(textKey, option, textStyle);
            extension.SetUserPreferenceInteger(stroke, option, style);
            if (thickness == (int)swLineWeights_e.swLW_CUSTOM)
            {
                const int custom = (int)swUserPreferenceDoubleValue_e.swLineFontDimensionsThicknessCustom;
                extension.SetUserPreferenceDouble(custom, option, extension.GetUserPreferenceDouble(custom, linear));
            }
            else extension.SetUserPreferenceInteger(weight, option, thickness);
        }
        var nonMetricDisplay = document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)
            != (int)swLengthUnit_e.swMM;
        foreach (var view in views)
        foreach (var dim in Dimensions(view))
        {
            if (dim.GetAnnotation() is not IAnnotation visible || visible.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || visible.IsDangling()) continue;
            var diameter = dim.Type2 == (int)swDimensionType_e.swDiameterDimension;
            var callout = dim.IsHoleCallout();
            var prefix = dim.GetText(TextPrefix);
            var aligned = LinearDiameter(dim,(swDimensionType_e)dim.Type2,prefix);
            if (aligned || DrawingAnnotationRules.HorizontalDiameter(diameter, callout, prefix,aligned))
            {
                if (diameter && !callout) dim.SetSecondArrow(false, DrawingAnnotationRules.TwoDiameterArrows);
                dim.SetBrokenLeader2(false, aligned ? (int)swDisplayDimensionLeaderText_e.swSolidLeaderAlignedText : textStyle);
                dim.SetLineFontDimensionStyle(false, style);
                if (thickness != (int)swLineWeights_e.swLW_CUSTOM) dim.SetLineFontDimensionThickness(false, thickness);
            }
            ApplyDimensionColor(visible);
            if (importedOnly) continue;
            var name = dim.GetDimension2(0)?.Name;
            if (DrawingAnnotationRules.ReferenceDesignation(name) || DrawingAnnotationRules.ReferenceText(prefix,
                dim.GetText((int)swDimensionTextParts_e.swDimensionTextSuffix))) dim.ShowParenthesis = true;
            if (!dim.GetUseDocUnits() && dim.Type2 != (int)swDimensionType_e.swAngularDimension &&
                dim.GetUnits() != (int)swLengthUnit_e.swMM) nonMetricDisplay = true;
        }
        if (!importedOnly && nonMetricDisplay) document.Extension.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDetailingShowDimensionUnits, 0, true);
    }

    private int? unitsForAudit;
    private bool? showUnitsForAudit;
    internal void CheckProductionView(IView view, INote[] notes,
        List<(IDisplayDimension Dimension, IAnnotation Annotation)> dimensions, string label, List<string> findings)
    {
        try
        {
            var features = MachiningFeatures(view, findings);
            if (features?.Count > 0)
                foreach (var note in notes)
                    if (note.GetAnnotation() is IAnnotation an && an.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden)
                        RecordMachiningEvidence(view, features, an, note.GetText() ?? "", false);
            if (features?.Count > 0)
            {
                // 只读复开时没有安全的底层尺寸句柄。按视图内的原始特征核对，不改变原标注。
                var tapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (dim, annotation) in dimensions)
                {
                    if (audit.Kind(dim) != swDimensionType_e.swDiameterDimension || dim.IsHoleCallout() ||
                        !dim.ShowDimensionValue || audit.Dangling(annotation)) continue;
                    var text = CheckedText(dim);
                    if (!Regex.IsMatch(text,@"^\s*M\s*\d",RegexOptions.IgnoreCase)) continue;
                    var source = DisplayFeature(view,dim);
                    var owner = source?.GetTypeName2() == "CosmeticThread" ? source.GetOwnerFeature() as IFeature : null;
                    var name = owner?.Name ?? DrawingAnnotationRules.UniqueTapForReview(text,features);
                    if (name == null || tapped.Add(name)) continue;
                    findings.Add(label+" · R03 同规格螺纹有多条装饰标注，请核对分组、孔数及是否需合并。");
                    break;
                }
            }
            var texts = notes.Select(note => note.GetText() ?? "").ToArray();
            for (var i = 0; i < notes.Length; i++)
            {
                var note = notes[i];
                var text = texts[i];
                if((DrawingAnnotationRules.RecessSymbol(text) || text.Contains("底孔") && text.Contains("沉孔")) &&
                    note.GetAnnotation() is IAnnotation legacy && legacy.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                    findings.Add(label+" · "+DrawingAnnotationRules.RecessStyleFinding);
                if (DrawingAnnotationRules.HasSpecialHoleScope(text) && note.GetAnnotation() is IAnnotation special &&
                    special.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden)
                    CheckHoleScope(text,special,label,findings);
                if (!text.Contains("×") || !text.EndsWith("°") || note.GetAnnotation() is not IAnnotation attached ||
                    attached.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                foreach (var feature in (attached.GetAttachedEntities3() as object[] ?? Array.Empty<object>())
                    .SelectMany(AdjacentFaces).Select(f => f.GetFeature()).OfType<IFeature>().Where(f => f.GetTypeName2()=="Chamfer"))
                    if (attached.IsDangling() || CurvedFeatureText(feature,view.ReferencedConfiguration) != text)
                        findings.Add(label + " · 曲面倒角引线或距离、角度与模型不一致，请复核。");
            }
            var units = unitsForAudit ??= document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear);
            var showUnits = showUnitsForAudit ??= document.Extension.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDetailingShowDimensionUnits, 0);
            var checkColor = false;
            var checkDirection = false;
            List<IDisplayDimension> ordinates = new();
            foreach (var (dim, a) in dimensions)
            {
                var kind = audit.Kind(dim);
                var name = (dim.GetNameForSelection() ?? a.GetName() ?? "").Split('@')[0];
                var isCallout = audit.Callout(dim);
                var isMillimetre = (dim.GetUseDocUnits() ? units : dim.GetUnits()) == (int)swLengthUnit_e.swMM;
                string Text() => CheckedText(dim);
                var prefix = audit.Prefix(dim);
                if (!checkColor && a.Color != DrawingAnnotationRules.DimensionColor)
                {
                    checkColor = true;
                    findings.Add(label + " · 请核对尺寸文字与尺寸线是否统一为黑色。");
                }
                var aligned=LinearDiameter(dim,kind,prefix);
                if (!checkDirection && aligned && dim.GetBrokenLeader2() is
                    (int)swDisplayDimensionLeaderText_e.swBrokenLeaderHorizontalText or (int)swDisplayDimensionLeaderText_e.swSolidLeaderHorizontalText)
                {
                    checkDirection=true;
                    findings.Add(label+" · 线性表达的直径文字应沿尺寸线排列，请核对方向。");
                }
                if (!checkDirection && DrawingAnnotationRules.HorizontalDiameter(kind == swDimensionType_e.swDiameterDimension, isCallout, prefix, aligned) &&
                    TiltedDiameter(dim))
                {
                    checkDirection = true;
                    findings.Add(label + " · 直径或螺纹尺寸文字未水平显示，请核对。");
                }
                var suffix = audit.Suffix(dim);
                if(DrawingAnnotationRules.RecessSymbol(prefix+suffix) ||
                    isCallout && DrawingAnnotationRules.RecessSymbol(Text()))
                {
                    if(!isCallout && DrawingAnnotationRules.RecessSymbol(prefix+suffix) &&
                        !audit.Overridden(dim) && dim.ShowDimensionValue)
                        RecordMachiningEvidence(view,features,a,RecessDimensionText(dim,audit.Value(dim)),false);
                    if((!isCallout || !IsThroughSlotCallout(a)) &&
                        (!isMillimetre || DrawingAnnotationRules.RecessUnits(prefix+suffix+Text()) ||
                         !RecessArrowCheck(view,dim,a) || TiltedDiameter(dim)))
                        findings.Add(label+" · "+DrawingAnnotationRules.RecessStyleFinding);
                }
                if (isCallout || DrawingAnnotationRules.HasSpecialHoleScope(prefix+suffix))
                    CheckHoleScope(Text(),a,label,findings);
                if (DrawingAnnotationRules.HasFaceScope(prefix+suffix) || prefix.IndexOf('=') >= 0 ||
                    prefix.IndexOf('＝') >= 0 || isCallout || (prefix+suffix).Contains("组圆周均布"))
                    CheckPatternText(Text(), label, findings,
                        isMillimetre && DrawingAnnotationRules.PitchExpression.IsMatch(Text()) ? audit.Value(dim) : 0);
                var angular = kind == swDimensionType_e.swAngularDimension;
                if (audit.Overridden(dim) && !double.IsNaN(audit.Value(dim)) &&
                    !EquivalentValue(dim.GetOverrideValue(), audit.Value(dim)))
                    findings.Add(label + " · G01 覆盖值与模型尺寸不同，请核对最终加工值。");
                if (!angular && !showUnits && !isMillimetre &&
                    !Regex.IsMatch(prefix + suffix + Text(), @"mm|cm|µm|μm|\bin\b|\bft\b|英寸|英尺|毫米|[″′""]|\bm\b", RegexOptions.IgnoreCase))
                    findings.Add(label + " · G01 非毫米尺寸缺少单位说明。");
                if (DrawingAnnotationRules.StageNeedsQualification(name, prefix + suffix))
                    findings.Add(label + " · G01 工序尺寸需注明加工阶段。");
                if ((DrawingAnnotationRules.ReferenceDesignation(name) || DrawingAnnotationRules.ReferenceText(prefix, suffix)) && !dim.ShowParenthesis &&
                    !(prefix.EndsWith("(") && suffix.StartsWith(")")))
                    findings.Add(label + " · G02 已指定的参考尺寸需用圆括号。");
                if (kind is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension) ordinates.Add(dim);
                if (!isCallout && kind==swDimensionType_e.swDiameterDimension && Regex.IsMatch(prefix,@"^(?:\d+-)?M\s*\d", RegexOptions.IgnoreCase))
                    RecordMachiningEvidence(view,features,a,prefix+suffix,false);
                if (!isCallout && !Regex.IsMatch(prefix, @"\d\s*[-x×]", RegexOptions.IgnoreCase)) continue;
                var text = Text();
                if (DrawingAnnotationRules.HasNestedQuantity(text) || DrawingAnnotationRules.HasNestedQuantity(prefix))
                    findings.Add(label + " · G03 孔标注含两层数量，请核对实际分组及实例。");
                if (isCallout)
                {
                    RecordMachiningEvidence(view, features, a, text, true);
                    AuditHoleCallout(a, text, label, findings);
                }
            }
            if (ordinates.Count > 0 && (!ordinates.Any(dim => EquivalentValue(audit.Value(dim), 0)) ||
                ordinates.Any(dim => audit.Annotation(dim) is not IAnnotation a || audit.Dangling(a)) ||
                ordinates.Count(dim => audit.Kind(dim)==swDimensionType_e.swOrdinateDimension && EquivalentValue(audit.Value(dim), 0)) <
                ordinates.Select(audit.Kind).Where(kind=>kind!=swDimensionType_e.swOrdinateDimension).Distinct().Count()))
                findings.Add(label + " · R04 请核对坐标零点、方向和孔位关联。");
            foreach (var text in texts)
            {
                CheckPatternText(text,label,findings,0);
                if (DrawingAnnotationRules.HasNestedQuantity(text)) findings.Add(label + " · G03 图内说明存在多层数量，请核对分组。");
                if (text.Contains("沉孔") && (text.Contains("待核对") || !text.Contains("底孔")) ||
                    DrawingAnnotationRules.RecessSymbol(text) && text.Contains("待核对"))
                    findings.Add(label + " · R02 请结合孔口和剖视核对同组底孔直径及通盲、沉孔直径及深度。");
            }
            CheckDerivedView(view, texts, label, findings);
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("出图规则核对", view, error);
            findings.Add(label + " · 原生标注信息未能完整读取，请复核。");
        }
    }

    private bool IsThroughSlotCallout(IAnnotation annotation) =>
        audit.Attached(annotation).SelectMany(AdjacentFaces).Distinct().Select(audit.HoleOwner)
            .OfType<IFeature>().Any(feature=>feature.GetTypeName2()=="HoleWzd" &&
                HoleDefinitions.Get(feature) is IWizardHoleFeatureData2 wizard &&
                (swWzdHoleTypes_e)wizard.Type==swWzdHoleTypes_e.swCounterBoreSlotThru);

    private void AuditHoleCallout(IAnnotation annotation, string text, string label, List<string> findings)
    {
        var references=audit.Attached(annotation);
        var features = references.OfType<IFace2>().Concat(references.SelectMany(AdjacentFaces)).Distinct()
            .Select(audit.HoleOwner).OfType<IFeature>()
            .Where(feature => feature.GetTypeName2() == "HoleWzd").Distinct();
        foreach (var feature in features)
        {
            if (HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 wizard) continue;
            var type = ((swWzdHoleTypes_e)wizard.Type).ToString();
            if ((type.StartsWith("swTap", StringComparison.Ordinal) && !type.StartsWith("swTapered", StringComparison.Ordinal) ||
                type.StartsWith("swPipeTap", StringComparison.Ordinal)) &&
                !DrawingAnnotationRules.HasThreadSize(text, wizard.FastenerSize))
                findings.Add(label + " · R03 请核对「" + feature.Name + "」的原螺纹规格、螺距及制式。");
            if (!type.StartsWith("swCounter", StringComparison.Ordinal)) continue;
            if((swWzdHoleTypes_e)wizard.Type==swWzdHoleTypes_e.swCounterBoreSlotThru)
            {
                if(!DrawingAnnotationRules.CompleteThroughSlotRecessForModel(text,wizard.GetSketchPointCount(),
                    wizard.ThruHoleDiameter,wizard.Length,wizard.CounterBoreDiameter,wizard.CounterBoreDepth))
                    findings.Add(label+" · R02 请核对「"+feature.Name+"」的沉头槽宽度、端圆心距、组数及深度。");
                continue;
            }
            var cone = type.StartsWith("swCounterSink", StringComparison.Ordinal) || type.StartsWith("swCounterSunk", StringComparison.Ordinal);
            var mouth = cone ? wizard.CounterSinkDiameter : wizard.CounterBoreDiameter;
            var through = type.IndexOf("Thru",StringComparison.OrdinalIgnoreCase) >= 0;
            var blind = type.IndexOf("Blind",StringComparison.OrdinalIgnoreCase) >= 0;
            var pilot = through ? wizard.ThruHoleDiameter : blind ? wizard.HoleDiameter : wizard.Diameter;
            if (!DrawingAnnotationRules.CompleteRecess(text,cone,through ? true : blind ? false : (bool?)null,
                pilot,mouth,cone ? wizard.CounterSinkAngle : wizard.CounterBoreDepth,blind ? wizard.HoleDepth : 0))
                findings.Add(label + " · R02 请结合该孔剖视和孔口标注复核底孔、" + (cone ? "锥口直径及夹角。" : "沉孔直径及深度。"));
        }
    }

    private readonly List<(IView Parent, IView View, IDrSection Section, string Label)> sectionArrows = new();

    // SOLIDWORKS 2022 的 IDrSection 只读出两个字母的左上角；不得用悬空注释遮盖原标签。
    private static bool? LettersOutside(IDrSection section,double[] arrows)
    {
        if(arrows?.Length!=12 || section.GetTextInfo() is not double[] t || t.Length!=6 ||
            section.GetTextFormat() is not ITextFormat format) return null;
        var height=format.CharHeight;
        var letter=section.GetLabel();
        if(string.IsNullOrWhiteSpace(letter) || height<=0) return null;
        return DrawingAnnotationRules.SectionLettersOutside(arrows,t,height,letter.Length);
    }

    // 在新建图纸的同一 GB 标准内试原生剖切线显示方式。仅当所有生成剖视均通过时保留。
    internal void PreferOutsideLetters(IView[] views,List<string> findings)
    {
        if(sectionEvidence.Count==0) return;
        var cuts=views.Where(v=>sectionEvidence.ContainsKey(v.GetName2())).ToArray();
        if(cuts.Length==0 || views.Any(v=>!sectionEvidence.ContainsKey(v.GetName2()) && v.GetSection()!=null)) return;
        var extension=document.Extension;
        const int key=(int)swUserPreferenceIntegerValue_e.swDetailingSectionViewLineStyleDisplay;
        const int option=(int)swUserPreferenceOption_e.swDetailingNoOptionSpecified;
        bool Matches()
        {
            foreach(var cut in cuts)
            {
                if(cut.GetSection() is not IDrSection s || s.GetArrowInfo() is not double[] arrows ||
                    DrawingAnnotationRules.SectionArrowIssue(arrows,s.GetLineInfo() as double[],s.IsAligned())!=null ||
                    LettersOutside(s,arrows)!=true) return false;
            }
            return true;
        }
        try
        {
            if(Matches()) return;
            var original=extension.GetUserPreferenceInteger(key,option);
            var accepted=false;
            try
            {
                foreach(var style in new[]{swDetailingSectionViewLineStyle_e.swDetailingSectionViewLineStyleDisplay_AlternateWithoutConnector,
                    swDetailingSectionViewLineStyle_e.swDetailingSectionViewLineStyleDisplay_StandardWithoutConnector,
                    swDetailingSectionViewLineStyle_e.swDetailingSectionViewLineStyleDisplay_StandardWithConnector})
                {
                    if(original==(int)style || !extension.SetUserPreferenceInteger(key,option,(int)style)) continue;
                    document.GraphicsRedraw2();
                    if(!Matches()) continue;
                    accepted=true;
                    return;
                }
            }
            finally
            {
                if(!accepted && extension.GetUserPreferenceInteger(key,option)!=original &&
                    !extension.SetUserPreferenceInteger(key,option,original))
                    findings.Add("请核对原生剖切线显示方式。");
            }
            findings.Add(DrawingAnnotationRules.SectionLetterFinding);
        }
        catch(COMException ex)
        {
            RecordNativeAnnotation("剖切字母",cuts[0],ex);
            findings.Add(DrawingAnnotationRules.SectionLetterFinding);
        }
    }

    internal void CheckSectionArrows(List<string> findings)
    {
        // 在本轮显示上下文里直接核对。不能在持有剖切线或尺寸引用期间重新切换窗口。
        foreach (var (parent, view, section, label) in sectionArrows)
        {
            string issue;
            try
            {
                double[] arrows;
                try { arrows = section.GetArrowInfo() as double[]; }
                catch (COMException) { arrows = null; }
                var aligned = section.IsAligned();
                issue = DrawingAnnotationRules.SectionArrowIssue(arrows, section.GetLineInfo() as double[], aligned);
                if(issue==null && !aligned && LettersOutside(section,arrows)!=true)
                    findings.Add(label+" · "+DrawingAnnotationRules.SectionLetterFinding);
                if (issue == null && !aligned)
                {
                    var agrees = DrawingAnnotationRules.ArrowsFaceSection(arrows, parent.ModelToViewTransform?.ArrayData as double[],
                        view.ModelToViewTransform?.ArrayData as double[]);
                    if (agrees != true) issue = agrees == false ? "剖切箭头与子视图观察方向不符。" : "子视图观察方向待核对。";
                }
            }
            catch (COMException error)
            {
                RecordNativeAnnotation("剖切箭头自检", view, error);
                issue = "无法读取剖切箭头的图形数据，请核对原图。";
            }
            if (issue != null) findings.Add(label + " · R10 " + issue);
            else PluginDiagnosticLog.Record("工程图剖视自检", label + " · 已核实剖切线及两端箭头。");
        }
    }

    private void CheckDerivedView(IView view, string[] notes, string label, List<string> findings)
    {
        var type = (swDrawingViewTypes_e)view.Type;
        if (type != swDrawingViewTypes_e.swDrawingSectionView && type != swDrawingViewTypes_e.swDrawingDetailView) return;
        var parent = view.GetBaseView() as IView;
        if (parent == null) { findings.Add(label + " · R10 派生视图的母视图待核对。"); return; }
        var valid = false;
        if (type == swDrawingViewTypes_e.swDrawingSectionView && view.GetSection() is IDrSection section)
        {
            if (!DrawingAnnotationRules.SectionDisplayMatches(section.GetDisplayOnlySurfaceCut()))
                findings.Add(label + " · " + DrawingAnnotationRules.SectionSurfaceFinding);
            var source = section.GetView() as IView;
            var cut = section.GetSectionView() as IView;
            valid = !string.IsNullOrWhiteSpace(section.GetLabel()) && source?.GetName2() == parent.GetName2() &&
                cut?.GetName2() == view.GetName2();
            if (valid) sectionArrows.Add((parent,view,section,label));
            if (valid) CheckSectionRotation(view, section, notes, label, findings);
        }
        if (type == swDrawingViewTypes_e.swDrawingDetailView && view.GetDetail() is IDetailCircle detail)
            valid = !string.IsNullOrWhiteSpace(detail.GetLabel()) &&
                (parent.GetDetailCircles() as object[] ?? Array.Empty<object>()).OfType<IDetailCircle>()
                    .Any(circle => circle.GetLabel() == detail.GetLabel() && circle.GetDetailView()?.GetName2() == view.GetName2());
        if (!valid) findings.Add(label + " · R10 请复核母视图上的剖切线、箭头或放大范围与派生视图索引。");
        if (Math.Abs(view.ScaleDecimal - parent.ScaleDecimal) > 1e-8 && !DrawingAnnotationRules.ShowsViewScale(view.GetName2(), view.ScaleDecimal) &&
            !notes.Any(text => DrawingAnnotationRules.ShowsViewScale(text, view.ScaleDecimal)))
            findings.Add(label + " · R10 与母视图比例不同，请核对该视图标签上的实际比例。");
    }
}
