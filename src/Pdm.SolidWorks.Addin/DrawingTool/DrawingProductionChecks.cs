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
    // 复开时从原生附着圆边取直径，用纸面双箭头核实对应的圆口，避免重新打开 IDimension。
    private double RecessRimDiameter(DrawingReadback read,IView view,IDisplayDimension d,IAnnotation a)
    {
        if(read.VerifiedRecessRims.TryGetValue((view,d),out var diameter)) return diameter;
        if(read.Kind(d)!=swDimensionType_e.swDiameterDimension || d.DisplayAsLinear || read.Overridden(d) ||
            !d.ShowDimensionValue || read.Dangling(a)) return double.NaN;
        // 孔口和剖面核对共用本次只读快照。尚未排版量测时才由原生显示数据补读箭头。
        if(!read.ArrowPairs.TryGetValue(d,out var pair))
        {
            read.ProjectionSpan(d);
            if(!read.ArrowPairs.TryGetValue(d,out pair)) return double.NaN;
        }
        var refs=read.Attached(a);
        var (first,last)=pair;
        foreach(var edge in refs.OfType<IEdge>())
        {
            if(edge.GetCurve() is not ICurve c || !c.IsCircle() || c.CircleParams is not double[] axis || axis.Length<7 ||
                Project(axis,null,view.ModelToViewTransform) is not double[] center) continue;
            if(DrawingAnnotationRules.RecessArrows(first,last,center[0],center[1],axis[6]*2,read.Scale(view)))
                return read.VerifiedRecessRims[(view,d)]=axis[6]*2;
        }
        return double.NaN;
    }

    // 同一份 SW 原生读数用于导入项和新建项。只记录原生孔，不能用其他类别的字体替代。
    internal static void LogNativeHoleStyle(object item,string text=null)
    {
        try
        {
            if(item is IAnnotation annotation && annotation.GetType()==(int)swAnnotationType_e.swDisplayDimension)
                item=annotation.GetSpecificAnnotation();
            if(item is not IDisplayDimension d || !d.IsHoleCallout()) return;
            text??=DisplayText(d);
            if(d.GetAnnotation() is IAnnotation a && a.GetTextFormat(0) is ITextFormat font)
                PluginDiagnosticLog.Record("原生孔初值",d.GetNameForSelection()+" · "+text+" · "+
                    font.TypeFaceName+" · "+font.CharHeight*1000+" · "+font.WidthFactor+" · 文档 "+a.GetUseDocTextFormat(0));
        }
        catch(COMException error) { PluginDiagnosticLog.Record("原生孔初值","读取失败 "+error.ErrorCode); }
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
        foreach (var feature in audit.ModelFeatures(model))
        {
            if (feature.GetTypeName2() != "HoleWzd") continue;
            var state=feature.IsSuppressed2((int)swInConfigurationOpts_e.swSpecifyConfiguration,new[]{config}) as bool[];
            if(state is { Length:1 } && state[0]) continue;
            if(!DrawingAnnotationRules.ReadActiveWizard(true,state) || HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 hole)
            {
                findings.Add(view.GetName2()+" · H26 「"+feature.Name+"」的配置状态或孔向导定义未能读取，请核对孔数、规格和定位。");
                continue;
            }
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
        IAnnotation annotation, string text, bool nativeCallout, List<string> depthIssues=null)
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
            if(depthIssues!=null && info.Rule=="R03" && unitsForAudit==(int)swLengthUnit_e.swMM &&
                HoleDefinitions.Get(owner) is IWizardHoleFeatureData2 definition &&
                (swWzdHoleTypes_e)definition.Type is swWzdHoleTypes_e.swTapBlindCosmeticThread or
                    swWzdHoleTypes_e.swTapThruThreadThru or swWzdHoleTypes_e.swTapThruCosmeticThread &&
                !DrawingAnnotationRules.HasSpecialHoleScope(text) && !DrawingAnnotationRules.HasSpecialHoleScope(owner.Name) &&
                !references.OfType<IEdge>().Any(e=>{
                    if(e.GetCurve() is not ICurve c || !c.IsCircle() || c.CircleParams is not double[] axis) return false;
                    var faces=AdjacentFaces(e).ToArray();
                    var entry=faces.FirstOrDefault(f=>IsPerpendicularPlane(f,axis));
                    var wall=faces.FirstOrDefault(f=>IsInternalCylinder(f,axis,axis[6]*2));
                    return DrawingAnnotationRules.VerifiedThreadLabel(text,definition.FastenerSize,definition.ThreadDepth,
                        TapWall(entry,wall,axis,definition),definition.ThreadClass);
                }))
            {
                depthIssues.Add(view.GetName2()+" · H40/H42 「"+owner.Name+"」的通盲、有效深度或孔口关联未能与最终孔壁互证，请复核。");
                continue;
            }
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
        foreach(var item in audit.SlotCallouts.Values.SelectMany(items=>items))
            findings.Add(item.Label+" · R02 请核对「"+item.Feature+"」的沉头槽宽度、端圆心距、组数及深度或锥口夹角。");
        audit.SlotCallouts.Clear();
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
        {
            var known=representedMachining.Contains((pair.Key.Model, pair.Key.Config, feature.Key));
            audit.Coverage.Set(System.IO.Path.GetFileName(pair.Key.Model)+" ["+pair.Key.Config+"] · DC03 "+feature.Key+
                (feature.Value.Rule=="R03"?" 螺纹 "+feature.Value.Size:" 沉孔加工关联"),known?true:null);
            if (!known)
                findings.Add(pageName + " · " + System.IO.Path.GetFileName(pair.Key.Model) + " [" + pair.Key.Config + "] · " + feature.Value.Rule + " 请核对「" + feature.Key + "」" +
                    (feature.Value.Rule == "R03" ? "的原设计螺纹规格 " + feature.Value.Size : "的孔口与剖视加工尺寸") +
                    "，整份图纸未读到完整关联标注。");
        }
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




    // SW03～SW07 不改写字体、数字格式或文档单位。只读文档提供的实际纸面高度。
    private double? pitchTextHeight;
    private double ReadPitchTextHeight()
    {
        if(pitchTextHeight.HasValue) return pitchTextHeight.Value;
        try
        {
            if(document.Extension.GetUserPreferenceTextFormat(
                (int)swUserPreferenceTextFormat_e.swDetailingDimensionTextFormat,
                (int)swUserPreferenceOption_e.swDetailingLinearDimension) is ITextFormat f && f.CharHeight>0)
                return (pitchTextHeight=f.CharHeight).Value;
        }
        catch(COMException ex) { PluginDiagnosticLog.Record("节圆文字高度",ex.ToString()); }
        PluginDiagnosticLog.Record("节圆文字高度","文档未返回有效值");
        return (pitchTextHeight=0).Value;
    }

    internal void ApplyDimensionPresentation(IEnumerable<IView> views,List<string> findings)
    {
        var timer=System.Diagnostics.Stopwatch.StartNew();
        if(pitchTextHeight==0) findings.Add("SW12 未读到文档线性尺寸字高，请核对节圆文字净空。");
        foreach(var view in views)
        {
            var dimensions=Dimensions(view).ToArray();
            foreach(var dim in dimensions)
            {
                if(dim.GetAnnotation() is not IAnnotation visible || visible.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || visible.IsDangling()) continue;
                var hole=dim.IsHoleCallout();
                var parameter=hole?null:dim.GetDimension2(0);
                CaptureTolerance(view,dim,hole,parameter,findings);
                ApplyToleranceSize(view,dim,parameter,dimensions,hole,findings);
                CheckFitIntent(view,dim,hole,visible,findings);
            }
        }
        findings.AddRange(pendingSketchTolerances.Values);
        pendingSketchTolerances.Clear();
        PluginDiagnosticLog.Record("工程图标注显示","含公差字号核对 "+timer.ElapsedMilliseconds+" 毫秒");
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
                    var source = audit==null?DisplayFeature(view,dim):audit.DisplayOwner(view,dim);
                    var owner = source?.GetTypeName2() == "CosmeticThread" ? source.GetOwnerFeature() as IFeature : null;
                    var name = owner?.Name ?? DrawingAnnotationRules.UniqueTapForReview(text,features);
                    if(owner!=null && unitsForAudit==(int)swLengthUnit_e.swMM &&
                        HoleDefinitions.Get(owner) is IWizardHoleFeatureData2 thread && !DrawingAnnotationRules.HasSpecialHoleScope(text) &&
                        (swWzdHoleTypes_e)thread.Type is swWzdHoleTypes_e.swTapBlindCosmeticThread or
                            swWzdHoleTypes_e.swTapThruThreadThru or swWzdHoleTypes_e.swTapThruCosmeticThread)
                    {
                        var valid=(owner.GetFaces() as object[] ?? Array.Empty<object>()).OfType<IFace2>().Any(w=>
                            CircleEdges(w).Any(r=>{
                                if(!IsInternalCylinder(w,r.Circle,r.Circle[6]*2)) return false;
                                var entry=AdjacentFaces(r.Edge).FirstOrDefault(f=>IsPerpendicularPlane(f,r.Circle));
                                if(entry?.Normal is not double[] normal || !DrawingAnnotationRules.FacesOpening(normal,Frame(view).Matrix)) return false;
                                var extent=TapWall(entry,w,r.Circle,thread);
                                PluginDiagnosticLog.Record("H42 螺纹核对",name+" · "+extent+" · 关联剖面 "+audit.SectionParents()[view].Count());
                                return DrawingAnnotationRules.VerifiedThreadLabel(text,thread.FastenerSize,thread.ThreadDepth,extent,thread.ThreadClass) ||
                                    VerifiedThreadSection(view,w,r.Circle,text,thread.FastenerSize,thread.ThreadDepth,extent);
                            }));
                        if(valid) representedMachining.Add((((IModelDoc2)view.ReferencedDocument).GetPathName(),view.ReferencedConfiguration,name));
                        else findings.Add(label+" · H42 "+name+" 的装饰螺纹缺少可核实的有效深度或通盲依据。");
                    }
                    if (name == null || tapped.Add(name)) continue;
                    findings.Add(label+" · R03 同规格螺纹有多条装饰标注，请核对分组、孔数及是否需合并。");
                    break;
                }
            }
            CheckTemplateMarks(view,notes,label,findings);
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
                    if (attached.IsDangling() || CurvedFeatureText(feature,view) != text)
                        findings.Add(label + " · 曲面倒角引线或距离、角度与模型不一致，请复核。");
            }
            unitsForAudit ??= document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear);
            var showUnits = showUnitsForAudit ??= document.Extension.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDetailingShowDimensionUnits, 0);
            List<IDisplayDimension> ordinates = new();
            foreach (var (dim, a) in dimensions)
            {
                var kind = audit.Kind(dim);
                var name = (audit.SelectionName(dim) ?? a.GetName() ?? "").Split('@')[0];
                var isCallout = audit.Callout(dim);
                CheckToleranceSize(dim,kind,isCallout,label,findings);
                CheckFitIntent(view,dim,isCallout,a,findings);
                CheckTemplateDimension(dim,a,kind,isCallout,label,findings);
                var isMillimetre = audit.LengthUnit(dim) == (int)swLengthUnit_e.swMM;
                string Text() => CheckedText(dim);
                var prefix = audit.Prefix(dim);
                var aligned=LinearDiameter(dim,kind,prefix);
                if(kind==swDimensionType_e.swLinearDimension && !isCallout &&
                    DrawingAnnotationRules.DiameterPrefix(prefix) && (audit.Suffix(dim)??"").Trim()==DrawingAnnotationRules.PitchCircleSuffix)
                    findings.Add(label+" · D99 节圆采用相对孔心间距，请复核孔心关联及节圆直径标注形式。");
                var suffix = audit.Suffix(dim);
                // SW 自身控制原生孔标注箭头和单位，普通直径合注才使用双箭头判定。
                if(!isCallout && DrawingAnnotationRules.RecessSymbol(prefix+suffix))
                {
                    var rim=RecessRimDiameter(audit,view,dim,a);
                    if(rim>0) RecordMachiningEvidence(view,features,a,RecessDimensionText(dim,rim),false);
                    if(!isMillimetre || DrawingAnnotationRules.RecessUnits(prefix+suffix+Text()) ||
                         !(rim>0))
                        findings.Add(label+" · "+DrawingAnnotationRules.RecessStyleFinding);
                }
                if (isCallout || DrawingAnnotationRules.HasSpecialHoleScope(prefix+suffix))
                    CheckHoleScope(Text(),a,label,findings);
                if (DrawingAnnotationRules.HasFaceScope(prefix+suffix) || prefix.IndexOf('=') >= 0 ||
                    prefix.IndexOf('＝') >= 0 || isCallout || (prefix+suffix).Contains("组圆周均布"))
                    CheckPatternText(Text(), label, findings,
                        isMillimetre && DrawingAnnotationRules.PitchExpression.IsMatch(Text()) ? audit.Value(dim) : 0);
                var angular = kind == swDimensionType_e.swAngularDimension;
                if (!angular && !showUnits && !isMillimetre &&
                    !Regex.IsMatch(prefix + suffix + Text(), @"mm|cm|µm|μm|\bin\b|\bft\b|英寸|英尺|毫米|[″′""]|\bm\b", RegexOptions.IgnoreCase))
                    findings.Add(label + " · G01 非毫米尺寸缺少单位说明。");
                var stageText=prefix+" "+suffix;
                if (DrawingAnnotationRules.StockStage(name) && !DrawingAnnotationRules.StockStage(stageText))
                    findings.Add(label+" · BK02 "+name+" 的毛坯或工序尺寸阶段未明确显示，请与成品尺寸区分。");
                else if (DrawingAnnotationRules.StageNeedsQualification(name,stageText))
                    findings.Add(label + " · G01 工序尺寸需注明加工阶段。");
                if(DrawingAnnotationRules.StockStage(stageText) && DrawingAnnotationRules.FinishedStockStage(stageText) &&
                    !stageText.Contains("粗加工后"))
                    findings.Add(label+" · BK10 "+name+" 同时出现毛坯和成品阶段说明，请核对适用尺寸与公差。");
                if (kind is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension) ordinates.Add(dim);
                if (!isCallout && kind==swDimensionType_e.swDiameterDimension && Regex.IsMatch(prefix,@"^(?:\d+-)?M\s*\d", RegexOptions.IgnoreCase))
                    RecordMachiningEvidence(view,features,a,prefix+suffix,false,audit.DocumentUnits(dim)?findings:null);
                if (!isCallout && !Regex.IsMatch(prefix, @"\d\s*[-x×]", RegexOptions.IgnoreCase)) continue;
                var text = Text();
                if (DrawingAnnotationRules.HasNestedQuantity(text) || DrawingAnnotationRules.HasNestedQuantity(prefix))
                    findings.Add(label + " · G03 孔标注含两层数量，请核对实际分组及实例。");
                if (isCallout)
                {
                    RecordMachiningEvidence(view, features, a, text, true,findings);
                    AuditHoleCallout(view,dim,a, text, label, findings);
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

    private void AuditHoleCallout(IView view,IDisplayDimension dimension,IAnnotation annotation, string text, string label, List<string> findings)
    {
        var references=audit.Attached(annotation);
        if(audit.Dangling(annotation) || !references.OfType<IEdge>().Any(e=>e.GetCurve() is ICurve c && c.IsCircle()))
            findings.Add(label+" · H23 原生孔标注未核实圆形实体边，请检查孔口引用。");
        var features = references.OfType<IFace2>().Concat(references.SelectMany(AdjacentFaces)).Distinct()
            .Select(audit.HoleOwner).OfType<IFeature>()
            .Where(feature => feature.GetTypeName2() == "HoleWzd").Distinct();
        foreach (var feature in features)
        {
            if (HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 wizard) continue;
            var type = ((swWzdHoleTypes_e)wizard.Type).ToString();
            if((swWzdHoleTypes_e)wizard.Type==swWzdHoleTypes_e.swTapBlindCosmeticThread &&
                unitsForAudit==(int)swLengthUnit_e.swMM && dimension.GetUseDocUnits() &&
                DrawingAnnotationRules.ConflictingTapDepth(text,wizard.FastenerSize,wizard.ThreadDepth))
                findings.Add(label+" · R03 「"+feature.Name+"」的标注深度与模型有效螺纹深度不符，请核对孔向导。");
            var tapped=type.StartsWith("swTap", StringComparison.Ordinal) && !type.StartsWith("swTapered", StringComparison.Ordinal) ||
                type.StartsWith("swPipeTap", StringComparison.Ordinal);
            if(tapped)
            {
                var specification=wizard.FastenerSize;
                if(!DrawingAnnotationRules.HasThreadSize(text,specification))
                    findings.Add(label + " · R03 请核对「" + feature.Name + "」的原螺纹规格、螺距及制式。");
                if(!DrawingAnnotationRules.ThreadHandMatches(specification,text))
                    findings.Add(label+" · MR11 「"+feature.Name+"」的螺纹旋向与设计依据不符，请核实原生孔标注。");
            }
            if (!type.StartsWith("swCounter", StringComparison.Ordinal)) continue;
            if((swWzdHoleTypes_e)wizard.Type==swWzdHoleTypes_e.swCounterBoreSlotThru ||
                ThroughConeSlot((swWzdHoleTypes_e)wizard.Type))
            {
                if(!audit.SlotCallouts.TryGetValue(view,out var pending))
                    audit.SlotCallouts[view]=pending=new();
                pending.Add((feature.Name,dimension,text,label));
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

    // SW06 仅核对剖切字母和箭头，不改整份工程图的剖切线标准。
    internal void PreferOutsideLetters(IView[] views,List<string> findings)
    {
        if(sectionEvidence.Count==0) return;
        foreach(var cut in views.Where(v=>sectionEvidence.ContainsKey(v.GetName2())))
        {
            try
            {
                if(cut.GetSection() is IDrSection section && section.GetArrowInfo() is double[] arrows &&
                    DrawingAnnotationRules.SectionArrowIssue(arrows,section.GetLineInfo() as double[],section.IsAligned())==null &&
                    LettersOutside(section,arrows)==true) continue;
            }
            catch(COMException ex) { RecordNativeAnnotation("剖切字母",cut,ex); }
            findings.Add(DrawingAnnotationRules.SectionLetterFinding);
            break;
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
            var profileOnly=DrawingAnnotationRules.RemovedProfile(view.GetName2());
            if (!DrawingAnnotationRules.SectionDisplayMatches(section.GetDisplayOnlySurfaceCut(),profileOnly))
                findings.Add(label + " · " + (profileOnly ? "P06 移出断面应只显示截形，请核对后方轮廓。" :
                    DrawingAnnotationRules.SectionSurfaceFinding));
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
