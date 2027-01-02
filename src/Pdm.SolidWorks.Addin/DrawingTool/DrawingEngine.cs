using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingEngine
{
    private const double SheetTolerance = 0.0005;
    private static readonly Regex LinkedProperty = new Regex(@"\$(?:PRP|PRPSHEET|PRPVIEW):""([^""]+)""", RegexOptions.IgnoreCase);
    private static readonly string[] IsometricNames = { "*等轴测", "*等軸測", "*Isometric" };
    private readonly ISldWorks app;
    internal DrawingSheetFormats.Batch FormatBatch { get; set; }
    internal DrawingMirrorBatch MirrorBatch { get; set; }=new();
    internal DrawingChangeHistory History { get; set; }
    internal Func<string> HistoryScope { get; set; }
    private readonly DrawingNativeDocuments documents;
    private readonly CancellationToken stop;
    internal Action<IModelDoc2> RequireHost { get; set; }
    internal DrawingIndependentSession DraftSession { get; set; }
    internal Action<string> ReportStage { get; set; }

    internal DrawingEngine(ISldWorks application, DrawingNativeDocuments documents)
        : this(application, documents, CancellationToken.None) { }

    internal DrawingEngine(ISldWorks application, DrawingNativeDocuments documents, CancellationToken stop)
    {
        app = application;
        this.documents = documents;
        this.stop = stop;
    }

    internal static string ReadSystemTemplate(ISldWorks app) =>
        app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateDrawing);

    private const int StandardPreference = (int)swUserPreferenceIntegerValue_e.swDetailingDimensionStandard;
    private const int StandardOption = (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified;

    // 从新建文档读回实际样式，避免依靠模板文件名推断。跨复开只保存标量。
    private static string DraftStyle(IModelDoc2 model)
    {
        try
        {
            var ext=model.Extension;
            int Value(swUserPreferenceIntegerValue_e key,int option)=>ext.GetUserPreferenceInteger((int)key,option);
            string Read(swUserPreferenceOption_e category)
            {
                int option=(int)category;
                var f=ext.GetUserPreferenceTextFormat((int)swUserPreferenceTextFormat_e.swDetailingDimensionTextFormat,option) as ITextFormat;
                return $"{category} {f?.TypeFaceName} {f?.CharHeight:F6} {f?.WidthFactor:F3} "+
                    Value(swUserPreferenceIntegerValue_e.swDetailingDimensionTextAndLeaderStyle,option)+"/"+
                    Value(swUserPreferenceIntegerValue_e.swLineFontDimensionsStyle,option)+"/"+
                    Value(swUserPreferenceIntegerValue_e.swLineFontDimensionsThickness,option);
            }
            return ext.GetUserPreferenceInteger(StandardPreference,StandardOption)+" · "+
                Value(swUserPreferenceIntegerValue_e.swLineFontVisibleEdgesThickness,StandardOption)+"/"+
                Value(swUserPreferenceIntegerValue_e.swLineFontVisibleEdgesStyle,StandardOption)+" · "+
                string.Join("/",DrawingAnnotationRules.NumericStylePreferences.Select(k=>Value(k,StandardOption)))+" · "+
                ext.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDetailingDualDimensions,StandardOption)+" · "+
                Read(swUserPreferenceOption_e.swDetailingLinearDimension)+" · "+
                Read(swUserPreferenceOption_e.swDetailingDiameterDimension)+" · "+
                Read(swUserPreferenceOption_e.swDetailingHoleDimension)+" · "+
                Read(swUserPreferenceOption_e.swDetailingRadiusDimension)+" · "+
                Read(swUserPreferenceOption_e.swDetailingChamferDimension)+" · "+
                Read(swUserPreferenceOption_e.swDetailingAngleDimension)+" · "+
                Read(swUserPreferenceOption_e.swDetailingArcLengthDimension)+" · "+
                Read(swUserPreferenceOption_e.swDetailingOrdinateDimension);
        }
        catch(COMException ex) { PluginDiagnosticLog.Record("模板样式核对",ex.ToString()); return null; }
    }

    private static void CheckDraftingStandard(IModelDoc2 document, string standardFile, List<string> findings)
    {
        if (!DrawingAnnotationRules.InheritDraftStyle(standardFile)) return;
        string actual = null;
        try
        {
            var value = document.Extension.GetUserPreferenceInteger(StandardPreference, StandardOption);
            var standard = (swDetailingStandard_e)value;
            if (standard == swDetailingStandard_e.swDetailingStandardUserDefined) actual = "自定义";
            else if (Enum.IsDefined(typeof(swDetailingStandard_e), standard))
                actual = standard.ToString().Substring("swDetailingStandard".Length);
        }
        catch (COMException error) { PluginDiagnosticLog.Record("工程图制图标准复核", error.ToString()); }
        var finding = DrawingAnnotationRules.StandardFinding(actual, standardFile);
        if (finding != null) findings.Add(finding);
    }

    internal static DrawingToolModel InspectModel(IModelDoc2 model, bool ignoreClassification)
    {
        var path = model?.GetPathName();
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            throw new DrawingToolException("请先打开已保存的零件、装配体或工程图。");
        if (DrawingToolProtocol.IsDrawing(path))
            return new DrawingToolModel
            {
                Path = path,
                ReferencedClassifications = model is IDrawingDoc drawing
                    ? ReadDrawingClassifications(drawing) : Array.Empty<DrawingPartClassification>()
            };
        if (!DrawingToolProtocol.IsPart(path) && !DrawingToolProtocol.IsAssembly(path))
            throw new DrawingToolException("请切换到 SOLIDWORKS 零件、装配体或工程图。");
        var active = model.ConfigurationManager.ActiveConfiguration;
        var result = new DrawingToolModel { Path = path, Configuration = active?.Name };
        (result.Configuration,result.Classification)=DrawingChoice(model,active?.Name,ignoreClassification);
        result.ClassificationRead = result.Classification != DrawingPartClassification.Unreadable;
        if (DrawingToolProtocol.IsAssembly(path))
        {
            var chain = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { OccurrenceKey(path, active?.Name) };
            result.Children = ReadChildren(active?.GetRootComponent3(false), chain,
                new Dictionary<string, DrawingPartClassification>(StringComparer.OrdinalIgnoreCase));
            if (result.Children.Length == 0) result.Warning = "当前配置中没有读取到可出图的外部零件。";
        }
        return result;
    }

    private static DrawingToolModel[] ReadChildren(Component2 parent, HashSet<string> chain, Dictionary<string, DrawingPartClassification> classifications)
    {
        var children = new List<DrawingToolModel>();
        var siblings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in (parent?.GetChildren() as object[] ?? Array.Empty<object>()).OfType<Component2>())
        {
            if (component.IsSuppressed()) continue;
            var native = component.GetModelDoc2() as IModelDoc2;
            var path = native?.GetPathName();
            if (string.IsNullOrWhiteSpace(path)) path = component.GetPathName();
            var config = component.ReferencedConfiguration;
            var isVirtual = component.IsVirtual;
            if (isVirtual || string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || native == null && !File.Exists(path))
            {
                children.Add(new DrawingToolModel
                {
                    Path = string.IsNullOrWhiteSpace(path) ? component.Name2 : path, Configuration = config,
                    Classification = isVirtual ? DrawingPartClassification.Virtual : DrawingPartClassification.Unclassified,
                    ClassificationRead = isVirtual,
                    NativeFileType = native is IPartDoc ? DrawingFileType.Part : native is IAssemblyDoc ? DrawingFileType.Assembly : null,
                    Warning = "引用文件未找到或属于虚拟零件，已跳过。"
                });
                continue;
            }
            if (!DrawingToolProtocol.IsAssembly(path) && !DrawingToolProtocol.IsPart(path)) continue;
            var key = OccurrenceKey(path, config);
            if (!siblings.Add(key) || !chain.Add(key)) continue;
            try
            {
                var item = new DrawingToolModel { Path = path, Configuration = config };
                // CF03 装配中的实际引用优先，不能用独立打开时的活动配置或弹簧推荐配置改写。
                if(native!=null)
                {
                    if(!classifications.TryGetValue(key,out var kind))
                        classifications.Add(key,kind=DrawingSourcePolicy.Read(native,config));
                    item.Classification=kind;
                    item.ClassificationRead = kind != DrawingPartClassification.Unreadable;
                }
                if (DrawingToolProtocol.IsAssembly(path))
                {
                    item.Children = ReadChildren(component, chain, classifications);
                    if (item.Children.Length == 0) item.Warning = "此子装配未读取到可出图零件。";
                }
                children.Add(item);
            }
            finally { chain.Remove(key); }
        }
        return children.ToArray();
    }

    private static DrawingPartClassification[] ReadDrawingClassifications(IDrawingDoc drawing)
    {
        try
        {
            return Views(drawing).Select(view => (Model: view.ReferencedDocument as IModelDoc2, Configuration: view.ReferencedConfiguration))
                .Where(reference => reference.Model is IPartDoc or IAssemblyDoc && !string.IsNullOrWhiteSpace(reference.Configuration))
                .Distinct()
                .Select(reference => DrawingSourcePolicy.Read(reference.Model, reference.Configuration))
                .Where(category => category != DrawingPartClassification.Unreadable)
                .Distinct().ToArray();
        }
        catch (COMException error) when (!DrawingAnnotationRules.IsDraftDisconnect(error.ErrorCode))
        {
            PluginDiagnosticLog.Record("选择图档分类", error.ToString());
            return Array.Empty<DrawingPartClassification>();
        }
    }

    private static (string Configuration,DrawingPartClassification Classification) DrawingChoice(
        IModelDoc2 model,string cfg,bool ignoreClassification)
    {
        var kind=DrawingSourcePolicy.Read(model,cfg);
        if(DrawingSourcePolicy.GenerationExclusion(kind,ignoreClassification)!=null || model is not IPartDoc) return (cfg,kind);
        var preferred=DrawingSpring.Preferred(model,cfg);
        return (preferred,preferred==cfg?kind:DrawingSourcePolicy.Read(model,preferred));
    }

    private static string OccurrenceKey(string path, string config) => path + "\0" + config;

    internal DrawingToolEvent Generate(DrawingToolInput input, DrawingToolOptions options, string outputDirectory)
    {
        stop.ThrowIfCancellationRequested();
        var source = Path.GetFullPath(input.Path);
        if (!DrawingToolProtocol.IsSource(source)) throw new DrawingToolException("请选择原生零件或装配体出图。");
        PluginDiagnosticLog.Record("工程图本件开始",Path.GetFileName(source));
        var preferred = Path.Combine(outputDirectory, Path.ChangeExtension(Path.GetFileName(source), ".SLDDRW"));
        if (options.SkipSameName && (File.Exists(preferred) || documents.DrawingNameInUse(preferred))) return Skipped(source,preferred);
        // C36 只用调用插件的宿主。按本件的实体引用核对待保存内容，另行保护会话中的其他图档。
        try
        {
            return GenerateDraft(input, options, preferred);
        }
        catch (Exception error) when (error is InvalidComObjectException ||
            (error is COMException && DrawingAnnotationRules.IsDraftDisconnect(error.HResult)))
        {
            PluginDiagnosticLog.Record("C36 出图中断", Path.GetFileName(source) + " · " + error);
            throw new DrawingSessionException("当前 SOLIDWORKS 连接中断。已停止本批，请核对已生成的图纸。");
        }
    }

    private DrawingToolEvent GenerateDraft(DrawingToolInput input, DrawingToolOptions options, string preferred,
        bool allowTable=true,string breakNotice=null,string arrayNotice=null,string manualAnnotationNotice=null)
    {
        DrawingToolEvent Work() => BuildDraft(input,options,preferred,allowTable,breakNotice,arrayNotice,manualAnnotationNotice);
        if(DraftSession==null) return Work();
        if(!ReferenceEquals(DraftSession.Application,app))
            throw new DrawingSessionException("独立出图会话已变化，请检查当前窗口后重试。");
        var owned = false;
        void SetBatchCommand(bool value)
        {
            if (owned == value) return;
            try { app.CommandInProgress=value; owned=value; }
            catch(COMException error)
            {
                PluginDiagnosticLog.Record("工程图命令状态",error.ToString());
                throw new DrawingSessionException("独立出图窗口无法切换命令状态，已停止本批，请检查窗口是否正常。");
            }
        }
        documents.BeforeDraftPartRelease = () => SetBatchCommand(false);
        return DrawingAnnotationRules.RunDraftSequence(()=>app.CommandInProgress, SetBatchCommand,
            stop,Work);
    }

    private bool nativeHoleTableStarted;
    private bool basicHoleTableRecovery;

    private DrawingToolEvent BuildDraft(DrawingToolInput input,DrawingToolOptions options,string preferred,
        bool allowTable,string breakNotice,string arrayNotice,string manualAnnotationNotice)
    {
        if(basicHoleTableRecovery)
            return TryDraft(input,options,preferred,false,breakNotice,arrayNotice,manualAnnotationNotice)
                ?? throw new DrawingToolException("基础工程图未能通过核对，请查看出图诊断。");

        var attempt=Stopwatch.StartNew();
        void ReportAttempt(string cause) => PluginDiagnosticLog.Record("出图回退耗时",
            Path.GetFileName(input.Path)+" · "+cause+" · 本轮 "+attempt.ElapsedMilliseconds+" 毫秒");
        string holeTableIssue=null;
        try
        {
            var draft=TryDraft(input,options,preferred,allowTable,breakNotice,arrayNotice,manualAnnotationNotice);
            if(draft!=null) return draft;
            if(!allowTable) throw new DrawingAnnotationFallback("孔表回退稿未能通过核对。");
            holeTableIssue="当前草稿的孔表或索引未能通过最终核对。";
        }
        catch(DrawingHoleTableFallback reason) when(allowTable)
        {
            holeTableIssue=reason.Message;
        }
        catch(DrawingArrayFallback reason) when(arrayNotice==null)
        {
            arrayNotice="LA20 "+reason.Message+"，按实际站位重新定位，请复核。";
            ReportAttempt("阵列回退");
            PluginDiagnosticLog.Record("阵列回退",arrayNotice);
        }
        catch(DrawingBreakFallback reason) when(breakNotice==null)
        {
            breakNotice="BR20 "+reason.Message+"，已回到完整视图重新排版，请复核。";
            ReportAttempt("断裂回退");
            PluginDiagnosticLog.Record("断裂回退",breakNotice);
        }
        catch(DrawingAnnotationFallback reason) when(manualAnnotationNotice==null)
        {
            manualAnnotationNotice="自动标注未能安全保留，按原模型和出图方案生成供人工补标的工程图。"+reason.Message;
            ReportAttempt("保留基础工程图");
            PluginDiagnosticLog.Record("工程图标注回退",reason.ToString());
            options=options.ForManualAnnotation();
            allowTable=false;
        }
        stop.ThrowIfCancellationRequested();
        // 已动过原生孔表的草稿如无法继续，只重建一份基础图。避免同件紧接着再次建表和导入模型标注。
        bool recoverBasic=holeTableIssue!=null || nativeHoleTableStarted;
        if(recoverBasic)
        {
            var detail=holeTableIssue??arrayNotice??breakNotice??manualAnnotationNotice;
            manualAnnotationNotice="孔表处理后未能安全保留完整标注，已生成基础工程图，孔位及尺寸请人工核对。"+detail;
            PluginDiagnosticLog.Record("工程图孔表","PG09 "+manualAnnotationNotice);
            ReportAttempt("孔表草稿回退至基础工程图");
            options=options.ForManualAnnotation();
            allowTable=false;
        }
        using(DrawingBatchObservation.Measure("关闭未通过复核的草稿"))
            documents.Restore();
        if(documents.CloseFailed) throw new DrawingSessionException("临时工程图未正常释放，请先检查当前窗口。");
        stop.ThrowIfCancellationRequested();
        RequireHost?.Invoke(null);
        using var retry=new DrawingNativeDocuments(app) { SourceBatch=documents.SourceBatch };
        return new DrawingEngine(app,retry,stop) { FormatBatch=FormatBatch,MirrorBatch=MirrorBatch,History=History,
            HistoryScope=HistoryScope,DraftSession=DraftSession,ReportStage=ReportStage,RequireHost=RequireHost,
            basicHoleTableRecovery=recoverBasic }
            .GenerateDraft(input,options,preferred,allowTable,breakNotice,arrayNotice,manualAnnotationNotice);
    }

    private static bool AnnotationOperationFailure(Exception error) => error is DrawingToolException ||
        error is COMException com && !DrawingAnnotationRules.IsDraftDisconnect(com.HResult);

    private bool? ImportEvidence(IModelDoc2 model,string configuration,bool toleranced,
        Func<IFeature,IDisplayDimension,bool> covered=null)
    {
        try
        {
            if(!string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,configuration,StringComparison.OrdinalIgnoreCase))
                return null;
            var seen=new HashSet<IFeature>();
            var budget=512;
            bool? Visit(IFeature f)
            {
                if(!seen.Add(f)) return false;
                stop.ThrowIfCancellationRequested();
                if(--budget<0) return null;
                for(var d=f.GetFirstDisplayDimension() as IDisplayDimension;d!=null;d=f.GetNextDisplayDimension(d) as IDisplayDimension)
                {
                    stop.ThrowIfCancellationRequested();
                    if(--budget<0) return null;
                    if(d.MarkedForDrawing)
                    {
                        if(covered==null || !covered(f,d)) return true;
                        continue;
                    }
                    if(toleranced)
                    {
                        var tol=DrawingFeatureEvidence.Parameter(model,f,d)?.Tolerance;
                        if(tol==null) return null;
                        if(tol.Type!=0) return true;
                    }
                }
                for(var child=f.GetFirstSubFeature() as IFeature;child!=null;child=child.GetNextSubFeature() as IFeature)
                {
                    if(--budget<0) return null;
                    var result=Visit(child);
                    if(result!=false) return result;
                }
                return false;
            }
            for(var item=model.FirstFeature() as IFeature;item!=null;item=item.GetNextFeature() as IFeature)
            {
                if(--budget<0) return null;
                var result=Visit(item);
                if(result!=false) return result;
            }
            return seen.Count==0 ? (bool?)null : false;
        }
        catch(Exception ex) when(ex is InvalidComObjectException or DrawingToolException ||
            ex is COMException com && !DrawingAnnotationRules.IsDraftDisconnect(com.ErrorCode))
        {
            PluginDiagnosticLog.Record("模型导入证据",ex.ToString());
            return null;
        }
    }

    private DrawingToolEvent TryDraft(DrawingToolInput input, DrawingToolOptions options, string preferred,
        bool allowTable,string breakNotice,string arrayNotice,string manualAnnotationNotice)
    {
        stop.ThrowIfCancellationRequested();
        var source = Path.GetFullPath(input.Path);
        var elapsed = Stopwatch.StartNew();
        documents.RequireSavedSource(source);
        ReportStage?.Invoke("正在打开模型并加载工程图模板");
        var originalConfiguration=documents.OpenConfiguration(source);
        var model = documents.OpenDraftPart(source, input.Configuration, DraftSession);
        var sourceConfig=model.ConfigurationManager.ActiveConfiguration?.Name;
        if(string.IsNullOrWhiteSpace(sourceConfig) ||
            originalConfiguration==null && !string.Equals(input.Configuration,sourceConfig,StringComparison.OrdinalIgnoreCase))
            throw new DrawingToolException("CF06 无法确认模型的活动配置，请重新打开「选择图档」。");
        void ProtectDraft(IModelDoc2 draft)
        {
            stop.ThrowIfCancellationRequested();
            // 批量入口的 RequireHost 已核实同一活动图档，同时检查账号及输入保护。
            var verifyHost=RequireHost;
            verifyHost?.Invoke(draft);
            if((verifyHost==null && !ReferenceEquals(app.IActiveDoc2,draft)) || !SamePath(model.GetPathName(),source) ||
                !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,sourceConfig,StringComparison.OrdinalIgnoreCase))
                throw new DrawingSessionException("Q40 活动图纸、源图档或配置已切换，已停止出图，原图保留。");
        }
        void ProtectOriginal()
        {
            if(originalConfiguration!=null && !string.Equals(originalConfiguration,documents.OpenConfiguration(source),StringComparison.OrdinalIgnoreCase))
                throw new DrawingSessionException("CF06 源模型活动配置已变化，已暂停出图。请核对原窗口，本件未提交。");
            documents.RequireSavedSource(source);
            documents.VerifyInputEdits();
        }
        stop.ThrowIfCancellationRequested();
        var config = input.Configuration;
        if (string.IsNullOrWhiteSpace(config) || model.GetConfigurationByName(config) == null)
            throw new DrawingToolException("找不到指定模型配置，请重新打开「选择图档」并选择配置。");
        // EX01 默认在建图前重查本配置，包括轻化引用、续做及回退重试。放开分类时无需再读分类属性。
        if(!options.IgnoreDrawingClassification)
        {
            var category=DrawingSourcePolicy.Read(model,config);
            if(DrawingSourcePolicy.Reason(category) is string reason)
            {
                PluginDiagnosticLog.Record("工程图范围",Path.GetFileName(source)+" ["+config+"] · "+reason);
                return new DrawingToolEvent { Kind="item",Status="skipped",Message=reason+"，已跳过本件。",
                    SkipReason=category==DrawingPartClassification.Unreadable?"unreadable":"excluded" };
            }
        }
        // SM05/22 禁止把展开派生配置作为成型主视，也不在用户会话中改换配置。
        if(model.GetConfigurationByName(config) is IConfiguration draftConfiguration &&
            draftConfiguration.Type==(int)swConfigurationType_e.swConfiguration_SheetMetal)
            throw new DrawingToolException("选中的是钣金展开配置，请指定对应的成型配置生成工程图。");
        var assembly=DrawingToolProtocol.IsAssembly(source);
        if(assembly!=(model is IAssemblyDoc)) throw new DrawingToolException("模型类型与所选图档不符，请确认当前引用。");
        var assemblyPlan=assembly?DrawingAssemblyPlan.Read(model,config,stop,true):null;
        documents.CheckInputEdits(model,config,assemblyPlan,stop);
        var modelReady = elapsed.ElapsedMilliseconds;
        var inputFile=new FileInfo(source);
        var version=(inputFile.Length,inputFile.LastWriteTimeUtc);
        // 指针经过哪个投影不应改变原生选择上下文。仅在本件生成期间抑制，保存、复开前恢复。
        using var activation = new AutomaticDrawingCommand(app,swUserPreferenceToggle_e.swDynamicDrawingViewActivation);
        using var dimensionInput = options.AnnotationsEnabled
            ? new AutomaticDrawingCommand(app,swUserPreferenceToggle_e.swInputDimValOnCreate) : null;
        var document = NewTemplateDocument(options);
        var createdAt=elapsed.ElapsedMilliseconds;
        stop.ThrowIfCancellationRequested();
        if (!(document is IDrawingDoc drawing)) throw new DrawingToolException("无法从指定模板新建工程图。");
        var omissions = new List<string>();
        if(manualAnnotationNotice!=null) omissions.Add(manualAnnotationNotice);
        T ReadAnnotationResult<T>(string phase,Func<T> read)
        {
            try { return read(); }
            catch(Exception error) when(AnnotationOperationFailure(error))
            {
                if(options.AnnotationsEnabled)
                {
                    if(error is DrawingAnnotationFallback) throw;
                    throw new DrawingAnnotationFallback(phase+"未能完成标注核对。"+
                        (error is DrawingToolException ? error.Message : ""),error);
                }
                omissions.Add(phase+"未能完成标注核对，请按模型人工检查。");
                PluginDiagnosticLog.Record("工程图标注核对",phase+" · "+error);
                return default;
            }
        }
        if(breakNotice!=null) omissions.Add(breakNotice);
        if(arrayNotice!=null) omissions.Add(arrayNotice);
        if(assemblyPlan!=null) omissions.AddRange(assemblyPlan.Reviews);
        if (options.TemplateNotice is string notice) omissions.Add(notice);
        // Q11 新建临时工程图的窗口必须就绪。只允许激活本次跟踪的空白稿，不切换源零件。
        PluginDiagnosticLog.Record("出图上下文","宿主可见 "+app.Visible+" · 工程图可见 "+document.Visible+" · 图形上下文 "+(document.ActiveView!=null));
        if(options.AnnotationsEnabled && !document.Visible && ReferenceEquals(app.IActiveDoc2,document))
        {
            document.Visible=true;
            if(!ReferenceEquals(app.IActiveDoc2,document)) throw new DrawingToolException("新建工程图未能保持活动状态，已保留原图。");
        }
        ProtectDraft(document);
        using var dimensionAccess=new DrawingDimensioner.DraftDimensionAccess(document);
        var displayedAt=elapsed.ElapsedMilliseconds;
        // SW29 旧方案可能携带另一套制图标准，禁止在新建后覆盖模板。
        if(!DrawingAnnotationRules.InheritDraftStyle(options.DraftingStandard))
            omissions.Add("SW29 已沿用工程图模板，未另行套用方案中的制图标准，请核对。");
        // PG01～03 保留全部模板页。只登记本次新建且核实的一个孔表尾页。
        var templateSheets=OrderedSheets(drawing);
        if(templateSheets.Length==0) throw new DrawingToolException("模板没有可用的图页。");
        var sheet=drawing.GetCurrentSheet() as ISheet;
        if(sheet?.GetName()!=templateSheets[0])
        {
            if(!drawing.ActivateSheet(templateSheets[0]) ||
                (sheet=drawing.GetCurrentSheet() as ISheet)?.GetName()!=templateSheets[0])
                throw new DrawingToolException("PG04 无法确认模板首页，已停止生成本张图纸。");
        }
        ProtectDraft(document);
        if (!drawing.GetEditSheet())
        {
            drawing.EditSheet();
            ProtectDraft(document);
            if (!drawing.GetEditSheet() || (drawing.GetCurrentSheet() as ISheet)?.GetName()!=templateSheets[0])
                throw new DrawingToolException("未能将本次新建草稿切回首页图纸编辑状态，请检查模板。");
        }
        DrawingDimensioner dimensioner = null;
        // 图纸提交继续核实原生图框、模板页序、宿主及实际模型引用。
        bool AppendixIssue(DrawingToolException error)=>dimensioner?.HasHoleSheet==true &&
            error.Message.StartsWith(DrawingAnnotationRules.HoleTableSheetName+" · ",StringComparison.Ordinal);
        void RequireTemplatePages(TitleProof proof)
        {
            var appended=dimensioner?.HasHoleSheet==true;
            if(DrawingAnnotationRules.OutputSheetsMatch(templateSheets,proof.Names,appended)) return;
            if(appended) throw new DrawingHoleTableFallback("孔表附页的页码、数量或原图页顺序未核实");
            throw new DrawingToolException("PG03 图页数量、名称或顺序偏离模板，未提交本张图纸，请检查模板和图页引用。");
        }
        using var ownBatch=FormatBatch==null ? new DrawingSheetFormats.Batch() : null;
        DrawingSheetFormats formats;
        using (DrawingBatchObservation.Measure("核对模板及图框静态资料"))
            formats=(FormatBatch??ownBatch).ForDraft(drawing,sheet,options.Template);
        var templateFiles=TemplateFiles(options.Template,sheet,omissions);
        if(options.AnnotationsEnabled)
        {
            try
            {
                if(!DrawingDimensioner.ApplyChamferDocumentConvention(document))
                    omissions.Add("SW36 当前工程图未能采用原生 C 格式默认设置，请在复核时确认等边倒角显示。");
            }
            catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
            {
                PluginDiagnosticLog.Record("模板倒角样式",ex.ToString());
                omissions.Add("SW36 未能核实原生 C 格式设置，请在复核时确认等边倒角显示。");
            }
        }
        var templateStyle=DraftStyle(document);
        PluginDiagnosticLog.Record("工程图模板样式",templateStyle??"未能读取");
        var templateReady = elapsed.ElapsedMilliseconds;
        PluginDiagnosticLog.Record("首图准备","新建 "+(createdAt-modelReady)+" 毫秒 · 显示 "+(displayedAt-createdAt)+
            " 毫秒 · 模板图框和样式 "+(templateReady-displayedAt)+" 毫秒");
        ProtectDraft(document);
        AuxiliaryDisplay(document,true,omissions);
        ReportStage?.Invoke("正在生成视图");
        var properties = sheet.GetProperties2() as double[];
        var templateFirstAngle = properties == null || properties.Length <= 4 || properties[4] != 0;
        var firstAngle = options.ExplicitProjection ?? templateFirstAngle;
        var differentProjection = options.Projection != "模板" && firstAngle != templateFirstAngle;
        var originalViews=Views(drawing).ToArray();
        var blankTemplate=originalViews.Length==0;
        if (differentProjection && !blankTemplate)
            throw new DrawingToolException("指定投影法与预定义视图冲突，请选用投影方向匹配的模板。");
        if (options.ExplicitProjection.HasValue)
        {
            ApplySheetProjection(drawing,firstAngle);
            properties = sheet.GetProperties2() as double[];
        }
        var freshProjection = options.AutoLayout && blankTemplate;
        double width = 0, height = 0;
        sheet.GetSize(ref width, ref height);
        var parameterProperties=new DrawingParameterProperties();
        var spring=!assembly && (options.AnnotationsEnabled || freshProjection || options.Isometric)?
            DrawingSpring.Read(model,config,stop,omissions,parameterProperties):null;
        var drive=!assembly && spring?.Certain!=true && options.AutoDimension?DrawingTransmission.Read(model,config,stop,omissions,parameterProperties):null;
        var stock=options.AutoDimension?DrawingStructuralMembers.Read(model,config,omissions):null;
        var orientation=freshProjection ?
            (assembly?assemblyPlan.Orientation(width,height):PlanOrientation(model,config,width,height,firstAngle,stock,drive,spring,parameterProperties)) : null;
        using (DrawingBatchObservation.Measure("建立基础投影"))
        {
            if (orientation==null || (orientation.Face==3 && orientation.Turns==0 && firstAngle) ||
                !TryAutomaticProjection(drawing,model,source,firstAngle,orientation,ProtectDraft))
                CreateModelViews(drawing, source, firstAngle, differentProjection,model);
        }
        ProtectDraft(document);
        // 单页模板可共用刚创建的视图集合。多页仍分开读取当前页和全部图页。
        var projected=Views(drawing).ToArray();
        var newIso=options.Isometric && !(templateSheets.Length==1 && projected.Length>0
            ? projected : CurrentViews(drawing)).Any(DrawingSheetLayout.Isometric);
        foreach (var view in projected)
        {
            if (SamePath(Reference(view), source) && !string.Equals(view.ReferencedConfiguration, config, StringComparison.OrdinalIgnoreCase))
                view.ReferencedConfiguration = config;
            ShowTangentEdges(view);
        }
        projected=null;
        var projectionsReady = elapsed.ElapsedMilliseconds;
        stop.ThrowIfCancellationRequested();
        var fitScale = DrawingAnnotationRules.IsAutomaticScale(options.Scale);
        DrawingSheetLayout.SetExplicitScale(sheet, options.Scale,properties);
        foreach (var view in CurrentViews(drawing).Where(DrawingSheetLayout.RequiresScale)) DrawingSheetLayout.LinkScale(view);
        document.ForceRebuild3(false);

        ProtectDraft(document);
        var viewsReady = elapsed.ElapsedMilliseconds;
        var stageTime = Stopwatch.StartNew();
        var pageViews = CurrentViews(drawing).ToArray();
        var baseViews = pageViews.Select(view => (View:view, Iso:DrawingSheetLayout.Isometric(view))).ToArray();
        var isometric = baseViews.FirstOrDefault(item => item.Iso).View;
        var projectionRead = new DrawingProjectionRead();
        var orthographic = DrawingOrthographicViews.Identify(baseViews.Where(item => !item.Iso && !DrawingDimensioner.Auxiliary(item.View))
            .Select(item => item.View).ToArray(), projectionRead);
        baseViews=null;
        if(orientation!=null && orthographic!=null) orientation.ViewName=orthographic.Front.GetName2();
        var formatView=options.AutoLayout || options.AutoDimension || newIso ? drawing.GetFirstView() as IView : null;
        var formatNotes=formatView!=null ? Notes(formatView) : Array.Empty<INote>();
        var title=DrawingSheetLayout.ReadTitleBlock(sheet,formatNotes,width,height);
        var reserved=Array.Empty<DrawingBounds>();
        var frame=options.AutoLayout || options.AutoDimension || newIso ?
            DrawingSheetLayout.Frame(sheet,formatNotes,width,height,formatView,out reserved,omissions) : default;
        if (blankTemplate)
        {
            if (orthographic == null || !ValidProjection(orthographic, source, width, height,projectionRead) ||
                !StandardProjection(orthographic,firstAngle,projectionRead))
                throw new DrawingToolException("三视图的实际位置、投影关系或引用不完整，未提交本件。请检查模板和投影方向。");
            PluginDiagnosticLog.Record("C38 三视图",orthographic.Front.GetName2() + " · 已核实位置、轴向及模型引用");
        }
        projectionRead=null;
        var primaryView=orthographic?.Front ?? pageViews.FirstOrDefault(v=>v!=isometric &&
            !DrawingDimensioner.Auxiliary(v) && v.GetBaseView()==null);
        void ReferenceView(IView[] current,IReadOnlyList<DrawingDimensionLabel> labels)
        {
            if(!newIso || primaryView==null) return;
            stop.ThrowIfCancellationRequested();
            if(freshProjection && options.AutoLayout && labels!=null &&
                !DrawingSheetLayout.ProjectionSpace(current,labels,DrawingSheetLayout.ViewBorder(width,height),
                    frame,title,reserved,out var reason))
            {
                PluginDiagnosticLog.Record("轴测让位","BL46 "+reason+"，省略本次自动参考轴测图。");
                return;
            }
            AddReferenceView(document,drawing,source,config,primaryView,current,labels,orientation,width,height,title,frame,reserved,omissions,spring?.Certain==true);
        }
        void PlaceViews()
        {
            var area = DrawingSheetLayout.WorkingArea(width, height, title);
            DrawingSheetLayout.Apply(document, sheet, orthographic, isometric, area, title, width, height, firstAngle, fitScale, omissions,orientation,frame,
                reserved:freshProjection && options.AutoDimension ? reserved : null);
        }
        // 用成品特征和图框先确定投影及初始比例。后续定排可按实显范围微调，不重新生成标注。
        if(options.AutoLayout) PlaceViews();

        var layoutMilliseconds = stageTime.ElapsedMilliseconds;
        stop.ThrowIfCancellationRequested();
        stageTime.Restart();
        long arrangeMilliseconds = 0;
        DrawingDimensioner toleranceOwner = null;
        DrawingDimensioner assemblyRules = null;
        IReadOnlyList<DrawingDimensionLabel> finalLeaderLabels = null;
        DrawingGeometricControls geometric = null;
        var canvas = options.AnnotationsEnabled ? document.ActiveView as IModelView : null;
        var redraw = DrawingAnnotationRules.DeferAnnotationDisplay(options.AnnotationsEnabled,canvas?.EnableGraphicsUpdate == true);
        var tree=options.AutoDimension ? document.FeatureManager : null;
        var updating=tree?.EnableFeatureTree==true;
        var interactive=updating && tree.EnableFeatureTreeWindow;
        try
        {
            // Keep the viewport live through model-item import and the first native annotation read.
            // SOLIDWORKS 2022 can return handles before their rendered annotation data is ready.
            if (redraw && assembly) canvas.EnableGraphicsUpdate = false;
            if (interactive) tree.EnableFeatureTreeWindow=false;
            if (updating) tree.EnableFeatureTree=false;
            if(assembly && options.AnnotationsEnabled)
            {
                ReportStage?.Invoke("正在核对装配关系、外形和材料明细表");
                ProtectDraft(document);
                if(options.AutoDimension) ReferenceView(CurrentViews(drawing).ToArray(),null);
                geometric=DrawingGeometricControls.FromModel(model,config);
                assemblyRules=new DrawingDimensioner(document,app.GetMathUtility() as IMathUtility,width,height,title,stop:stop);
                GenerateAssembly(document,drawing,model,assemblyPlan,primaryView,options,frame,title,reserved,width,height,
                    omissions,geometric,freshProjection,assemblyRules);
            }
            if (!assembly && options.AnnotationsEnabled)
            {
                ReportStage?.Invoke(options.AutoDimension?"正在核对投影、孔位和标注方案":"正在导入模型尺寸");
                int host=app.GetProcessID();
                bool Current() => app.GetProcessID()==host && ReferenceEquals(app.IActiveDoc2,document);
                var targets=pageViews.Where(v=>!DrawingSheetLayout.Isometric(v)).ToArray();
                bool Linked() => targets.Length>0 && targets.All(v=>v.ReferencedDocument is IModelDoc2 sourceDoc &&
                    string.Equals(sourceDoc.GetPathName(),source,StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(v.ReferencedConfiguration,config,StringComparison.OrdinalIgnoreCase));
                if(!Current() || !Linked()) throw new DrawingSessionException("当前工程图、模型或配置已变化，已保留原图，请重新核对后出图。");
                var planning=Stopwatch.StartNew();
                geometric=DrawingGeometricControls.FromModel(model,config);
                dimensioner = new DrawingDimensioner(document, app.GetMathUtility() as IMathUtility, width, height, title, stop: stop,
                    nativeApplication: app) { HoleAnnotationMode=options.EffectiveHoleMode };
                if(DraftSession!=null && ReferenceEquals(DraftSession.Application,app) && !documents.WasOpen(document))
                    dimensioner.ChamferSession=DraftSession;
                dimensioner.IndividualStations=arrayNotice!=null;
                bool? needMarked=null;
                if(options.AutoDimension)
                {
                    if(allowTable && options.EffectiveHoleMode!="尺寸链")
                    {
                        dimensioner.NativeHoleTableStarted=()=>nativeHoleTableStarted=true;
                        dimensioner.PrepareHoleTemplate(()=>FormalTableTemplate(options.Template,holes:true),frame,reserved);
                        dimensioner.PrepareHoleSheet(templateSheets,formats.MainFile,formats.Main.Path,()=>ProtectDraft(document));
                    }
                    else if(!allowTable && options.EffectiveHoleMode!="尺寸链") omissions.Add(DrawingAnnotationRules.TableFallback);
                    if(templateFiles!=null)
                        dimensioner.TapFormats=new Lazy<string[]>(()=>ReadTapFormats(omissions));
                    dimensioner.ReportStage=ReportStage;
                    dimensioner.PinPlan=orientation;
                    dimensioner.Stock=stock;
                    dimensioner.Transmission=drive;
                    dimensioner.Spring=spring;
                    dimensioner.AllowSectionSubstitution=freshProjection;
                    ProtectDraft(document);
                    var stable=freshProjection ? orthographic?.Front : null;
                    dimensioner.PlanAutomaticDimensions(targets,stable,allowTable,omissions);
                    if(!Current() || !Linked()) throw new DrawingSessionException("预排后当前图档或配置已变化，未提交本件。");
                    needMarked=ImportEvidence(model,config,false,(feature,d)=>
                        dimensioner.CoveredModelMark(model,config,feature,d));
                    PluginDiagnosticLog.Record("工程图标注方案",$"D130e 投影 {targets.Length} · 先验孔表 {dimensioner.HasFaceTables} · 普通模型标记 {needMarked?.ToString()??"待核"} · 预排 {planning.ElapsedMilliseconds} 毫秒");
                    ReportStage?.Invoke("正在导入必要的模型标注");
                }
                var mask=DrawingAnnotationRules.PlannedModelMask((int)swInsertAnnotation_e.swInsertDimensionsMarkedForDrawing,
                    (int)swInsertAnnotation_e.swInsertTolerancedDims,options.AutoDimension,needMarked);
                var importing=Stopwatch.StartNew();
                var controls=geometric.Mask;
                var importedFinishes=new HashSet<IAnnotation>();
                // D249、D253、PT15 按实体可见性选图，同一目标只选择和导入一次。
                var processTarget=geometric.ProcessTarget(model,targets,primaryView);
                var plans=new[]{controls&~DrawingGeometricControls.FinishMask,controls&DrawingGeometricControls.FinishMask}
                    .Where(bits=>bits!=0).Select(bits=>(Bits:bits,View:geometric.PreferredView(model,targets,primaryView,bits)))
                    .Concat(new[]{(Bits:(int)swInsertAnnotation_e.swInsertNotes,View:processTarget)})
                    .Where(p=>p.View!=null).GroupBy(p=>p.View);
                foreach(var plan in plans)
                {
                    stop.ThrowIfCancellationRequested();
                    var requested=plan.Aggregate(0,(bits,p)=>bits|p.Bits);
                    try
                    {
                        document.ClearSelection2(true);
                        if(Current() && Linked() && document.Extension.SelectByID2(plan.Key.GetName2(),
                            "DRAWINGVIEW",0,0,0,false,0,null,0))
                        {
                            var directed=DrawingSheetLayout.PlaceNativeAnnotation(document,
                                ()=>drawing.InsertModelAnnotations3(0,requested,false,true,false,false)) as Array;
                            DrawingGeometricControls.TrackFinishes(requested,directed,importedFinishes);
                            if((requested&(int)swInsertAnnotation_e.swInsertNotes)!=0 && Current() && Linked())
                                geometric.GroupProcessNotes(model,plan.Key,directed,omissions);
                            controls&=~(requested&~geometric.MissingKinds(plan.Key));
                        }
                    }
                    finally { document.ClearSelection2(true); }
                }
                if((geometric.Mask!=0 || processTarget!=null) && (!Current() || !Linked()))
                    throw new DrawingSessionException("导入模型标注时图档或配置已变化，本件未提交。");
                int weldMask=stock?.Weldment==true && (stock.HasWelds || stock.NeedsTable)?
                    (int)swInsertAnnotation_e.swInsertWelds:0;
                // 附页可能已在本轮预排生成。仅对本次首页已核实的投影合并导入一次，不把普通尺寸带入孔位图。
                bool scoped=dimensioner.HasHoleSheet;
                if(scoped)
                {
                    ProtectDraft(document);
                    var mgr=(ISelectionMgr)document.SelectionManager;
                    document.ClearSelection2(true);
                    try
                    {
                        if((drawing.GetCurrentSheet() as ISheet)?.GetName()!=templateSheets[0] || !Linked() ||
                            !targets.All(new HashSet<IView>(CurrentViews(drawing)).Contains))
                            throw new DrawingHoleTableFallback("孔表预排后首页投影发生变化");
                        for(int i=0;i<targets.Length;i++)
                        {
                            stop.ThrowIfCancellationRequested();
                            if(!document.Extension.SelectByID2(targets[i].GetName2(),"DRAWINGVIEW",0,0,0,i!=0,0,null,0) ||
                                mgr.GetSelectedObjectCount2(-1)!=i+1 || !Equals(mgr.GetSelectedObject6(i+1,-1),targets[i]))
                                throw new DrawingHoleTableFallback("未能将模型标注导入范围限定到首页投影");
                        }
                        if(!Current() || !Linked()) throw new DrawingSessionException("核对孔表后当前图档或配置已变化。");
                    }
                    catch { document.ClearSelection2(true); throw; }
                }
                var inserted=DrawingSheetLayout.PlaceNativeAnnotation(document,
                    ()=>drawing.InsertModelAnnotations3(0,mask|controls|weldMask,!scoped,true,false,!options.AutoDimension)) as Array;
                DrawingGeometricControls.TrackFinishes(controls,inserted,importedFinishes);
                if(importedFinishes.Count>1 && Current() && Linked())
                    geometric.ReduceFinishCopies(model,targets,primaryView,importedFinishes,omissions);
                PluginDiagnosticLog.Record("模型导入","宿主 "+host+" · 首次 "+importing.ElapsedMilliseconds+" 毫秒 · 返回 "+(inserted?.Length??0));
                document.ClearSelection2(true);
                ProtectDraft(document);
                var importedViews=CurrentViews(drawing).ToArray();
                // 模型优先并补标只做一次批量尺寸导入。仅导入模型标记保留原空结果复核流程。
                var noModelDimensions=importedViews.Length>0 && importedViews.All(v=>v.GetDisplayDimensionCount()==0);
                if(options.AutoDimension && noModelDimensions && needMarked!=false)
                    omissions.Add("Q12 必要模型尺寸未读回，请复核标记、公差与配置。已保留可补标的图纸。");
                if(!options.AutoDimension && noModelDimensions)
                {
                    stop.ThrowIfCancellationRequested();
                    document.ClearSelection2(true);
                    var retry=importing.ElapsedMilliseconds;
                    var evidence=ImportEvidence(model,config,options.AutoDimension);
                    var rebuilt=evidence!=false && document.ForceRebuild3(false);
                    try
                    {
                        // 恢复原生选择上下文，整组核实后只重试一次。
                        if(rebuilt && updating) tree.EnableFeatureTree=true;
                        if(rebuilt && redraw)
                        {
                            canvas.EnableGraphicsUpdate=true;
                            document.GraphicsRedraw2();
                        }
                        if(rebuilt && DrawingAnnotationRules.RetryEmptyImport(Current(),Linked(),rebuilt,targets.Length,
                            importedViews.Sum(v=>v.GetDisplayDimensionCount())))
                        {
                            // 一次重建后只请求当前页已核实的投影，合并选择避免每个视图重复扫描模型。
                            document.ClearSelection2(true);
                            bool selected=true;
                            for(int i=0;i<targets.Length;i++)
                            {
                                stop.ThrowIfCancellationRequested();
                                if(!document.Extension.SelectByID2(targets[i].GetName2(),"DRAWINGVIEW",0,0,0,i!=0,0,null,0))
                                { selected=false; break; }
                            }
                            if(selected && Current())
                                DrawingSheetLayout.PlaceNativeAnnotation(document,
                                    ()=>drawing.InsertModelAnnotations3(0,mask,false,true,false,!options.AutoDimension));
                        }
                    }
                    finally
                    {
                        document.ClearSelection2(true);
                        if(rebuilt && updating) tree.EnableFeatureTree=false;
                    }
                    ProtectDraft(document);
                    var restored=0;
                    if(evidence!=false)
                    {
                        importedViews=CurrentViews(drawing).ToArray();
                        restored=importedViews.Sum(v=>v.GetDisplayDimensionCount());
                    }
                    PluginDiagnosticLog.Record("模型标注复核","导入证据 "+evidence+" · 重查 "+(importing.ElapsedMilliseconds-retry)+" 毫秒 · 读到 "+restored+" 项");
                    if(restored==0 && evidence!=false)
                        omissions.Add(evidence==true?"Q12 模型有标记尺寸或公差，工程图导入为空，已保留草稿，请复核。":
                            "Q12 未能确认模型可导入项，已保留草稿，请复核配置与公差。");
                }
                stop.ThrowIfCancellationRequested();
                dimensioner.ReportPitch(omissions);
                toleranceOwner=dimensioner;
                void VerifyImported(string phase,Action action)
                {
                    stop.ThrowIfCancellationRequested();
                    ProtectDraft(document);
                    if(!Current() || !Linked())
                        throw new DrawingSessionException("导入后活动工程图、模型或配置已经变化，已停止本批。");
                    PluginDiagnosticLog.Record("模型标注复核","开始"+phase);
                    using(DrawingBatchObservation.Measure(phase)) action();
                }
                VerifyImported("承接模型检验标识",()=>geometric.PrepareInspections(drawing,model,config,omissions,stop));
                VerifyImported("核对导入尺寸及草图引用",()=>dimensioner.FilterImportedSketches(importedViews,omissions));
                if(options.AutoDimension) VerifyImported("复查导入后的孔表关联",()=>dimensioner.CompletePlannedImport(omissions));
                if(redraw) canvas.EnableGraphicsUpdate=false;
            }
            if (!assembly && options.AutoDimension)
            {
                using var wizardReads=new DrawingDimensioner.HoleDefinitions();
                ReportStage?.Invoke("正在按加工特征补标");
                ProtectDraft(document);
                dimensioner.Supplement(orthographic, omissions,null);
                stop.ThrowIfCancellationRequested();
                var arrangeStart = stageTime.ElapsedMilliseconds;
                if(freshProjection)
                {
                    var replaced=dimensioner.FinalizeSectionSlots(CurrentViews(drawing).ToArray(),omissions);
                    replaced|=dimensioner.ReplaceEquivalentSectionProjections(CurrentViews(drawing).ToArray(),omissions);
                    if(!replaced) dimensioner.CheckRepeatedProjection(orthographic,CurrentViews(drawing).ToArray(),omissions,true);
                }
                var visibleViews = CurrentViews(drawing).ToArray();
                dimensioner.PreferOutsideLetters(visibleViews,omissions);
                dimensioner.ApplyDimensionPresentation(visibleViews,omissions);
                DrawingSheetLayout.RefreshPlacement(document);
                if(freshProjection)
                    DrawingSheetLayout.SeparateProjections(document,orthographic,visibleViews,title,width,height,firstAngle);
                dimensioner.FinishFeatureDuplicates(visibleViews,omissions);
                ReportStage?.Invoke("正在排布文字、尺寸和引线");
                ProtectDraft(document);
                var layoutLabels=dimensioner.Arrange(visibleViews);
                if(freshProjection)
                {
                    var border=DrawingSheetLayout.ViewBorder(width,height);
                    // D130c 在必要投影移位和可读性试排期间保护孔表。定排重新测量，不把表自身算成障碍。
                    var required=dimensioner.HasFaceTables?reserved.Concat(dimensioner.TableClearance).ToArray():reserved;
                    layoutLabels=DrawingSheetLayout.ClearProjectionLabels(document,orthographic,visibleViews,
                        layoutLabels,border,frame,title,required);
                    stop.ThrowIfCancellationRequested();
                    layoutLabels=DrawingSheetLayout.FitNewProjections(document,orthographic,visibleViews,
                        layoutLabels,border,frame,title,required);
                }
                stop.ThrowIfCancellationRequested();
                var finalLabels=layoutLabels.ToList();
                dimensioner.AlignLeaders(visibleViews,finalLabels,frame,omissions,freshProjection && options.AutoLayout ? orthographic?.Front : null);
                layoutLabels=finalLabels;
                // 引线和折点最后落位后才决定换档。只有仍越界的组再试一次平移，不重建投影或尺寸。
                if(freshProjection && options.AutoLayout)
                {
                    var border=DrawingSheetLayout.ViewBorder(width,height);
                    var required=dimensioner.HasFaceTables?reserved.Concat(dimensioner.TableClearance).ToArray():reserved;
                    if(!DrawingSheetLayout.ProjectionSpace(visibleViews,layoutLabels,border,frame,title,required,out var reason))
                    {
                        PluginDiagnosticLog.Record("引线后净空",reason+"，复排关联投影。");
                        layoutLabels=DrawingSheetLayout.FitNewProjections(document,orthographic,visibleViews,
                            layoutLabels,border,frame,title,required);
                    }
                    stop.ThrowIfCancellationRequested();
                    layoutLabels=DrawingSheetLayout.ReviewScale(document,sheet,orthographic,visibleViews,
                        layoutLabels,border,frame,title,orientation,dimensioner,required,fitScale,omissions);
                }
                dimensioner.ReportHiddenSketchDimensions(omissions);
                dimensioner.ArrangeSectionLabels(visibleViews,layoutLabels,omissions);
                if(breakNotice==null && options.AutoLayout && !assembly &&
                    dimensioner.TryLongBreak(drawing,primaryView,visibleViews,layoutLabels,frame,reserved,
                        ()=>DrawingAnnotationRules.BreakStyle(document,originalViews),omissions))
                {
                    try
                    {
                        DrawingSheetLayout.RefreshPlacement(document);
                        layoutLabels=dimensioner.Arrange(visibleViews);
                        var afterBreak=layoutLabels.ToList();
                        dimensioner.AlignLeaders(visibleViews,afterBreak,frame,omissions,primaryView);
                        layoutLabels=afterBreak;
                        dimensioner.CheckBreakLayout(visibleViews,layoutLabels,frame,reserved);
                    }
                    catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
                    {
                        PluginDiagnosticLog.Record("断裂排版",ex.ToString());
                        throw new DrawingBreakFallback("断裂后排版未能核实");
                    }
                }
                if(!dimensioner.HasFaceTables) ReferenceView(visibleViews,layoutLabels);
                dimensioner.MarkAmbiguousHoles(visibleViews,layoutLabels,omissions);
                AddWeldmentList(stock,document,drawing,primaryView,visibleViews,layoutLabels,options.Template,frame,title,reserved,omissions);
                AddParameterTable(spring?.Certain==true?(DrawingParameterPlan)spring:drive,document,drawing,layoutLabels,options.Template,frame,title,reserved,omissions);
                using(DrawingBatchObservation.Measure("孔表与图页索引定排"))
                    dimensioner.ArrangeSameSheetTables(layoutLabels,frame,reserved,omissions);
                if(dimensioner.HasFaceTables)
                {
                    reserved=reserved.Concat(dimensioner.TableFootprints).ToArray();
                    ReferenceView(visibleViews,layoutLabels);
                }
                finalLeaderLabels=layoutLabels;
                arrangeMilliseconds = stageTime.ElapsedMilliseconds-arrangeStart;
            }
            else if (!assembly && options.AnnotationsEnabled)
            {
                dimensioner.ApplyDimensionPresentation(CurrentViews(drawing),omissions);
                dimensioner = null;
            }
            if(newIso && !options.AutoDimension) ReferenceView(CurrentViews(drawing).ToArray(),null);
            // 包括后补的剖视、局部视图和同页孔表，复用最终重建。
            var printLayers=new DrawingPrintLayers(document);
            foreach(var v in Views(drawing))
            {
                ShowTangentEdges(v);
                if(!options.AnnotationsEnabled) continue;
                foreach(var dim in DrawingDimensioner.Dimensions(v))
                {
                    stop.ThrowIfCancellationRequested();
                    if(dim.GetAnnotation() is IAnnotation note && note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                        printLayers.Assign(v,dim,note,dim.IsHoleCallout(),omissions);
                }
            }
            document.ForceRebuild3(false);
            if(finalLeaderLabels!=null)
                DrawingDimensionLabel.CheckDeferredCenters(document,finalLeaderLabels,
                    CurrentViews(drawing).ToArray(),DrawingSheetLayout.ViewBorder(width,height),frame,title,dimensioner.LayoutPitch);
            dimensioner?.FinishChamferTips(drawing,finalLeaderLabels,omissions);
            dimensioner?.ReviewSplitEqualChamfers(omissions);
            dimensioner?.FinishRadiusLeaders(CurrentViews(drawing),omissions);
        }
        catch(Exception error) when(options.AnnotationsEnabled && AnnotationOperationFailure(error)
            && error is not DrawingAnnotationFallback)
        {
            throw new DrawingAnnotationFallback("未能完成原生标注的导入、创建或排版。"+
                (error is DrawingToolException ? error.Message : ""),error);
        }
        finally
        {
            try { if(updating) tree.EnableFeatureTree=true; }
            finally
            {
                try { if(interactive) tree.EnableFeatureTreeWindow=true; }
                finally { if(redraw) canvas.EnableGraphicsUpdate=true; }
            }
        }
        stop.ThrowIfCancellationRequested();
        if (redraw) document.GraphicsRedraw2();
        dimensionInput?.Dispose();
        activation.Dispose();
        ReportStage?.Invoke("正在核对保存前的尺寸和引用");
        ProtectDraft(document);
        DrawingReadback verifiedPage;
        try { verifiedPage=formats.VerifyDraft(drawing,options.ExplicitProjection); }
        catch(DrawingToolException error) when(AppendixIssue(error))
        { throw new DrawingToolException("附页未通过原生图框核对，当前稿未提交。"+error.Message); }
        if(dimensioner?.ReviewDraftTables(drawing,verifiedPage,omissions)==true)
        {
            verifiedPage=formats.VerifyDraft(drawing,options.ExplicitProjection);
            dimensioner.ReviewSavedTables(drawing,verifiedPage,omissions);
        }
        if(dimensioner?.VerifyLinearArrays(verifiedPage,omissions,repairDraft:true)==true)
        {
            verifiedPage=formats.VerifyDraft(drawing,options.ExplicitProjection);
            dimensioner.ReviewSavedTables(drawing,verifiedPage,omissions);
        }
        ProtectOriginal();
        RequireSource(drawing,source,config,verifiedPage);
        var titleProof=AuditTitles(drawing,verifiedPage,options,omissions);
        RequireTemplatePages(titleProof);
        dimensioner?.SupplyHoleMembers(verifiedPage);
        DrawingDerivedViews.Review(verifiedPage,omissions,true);
        CheckTangentEdges(verifiedPage,omissions);
        var requireCoverage=DrawingAnnotationRules.RequireCoverage(options.AnnotationsEnabled,options.CheckAfter);
        string[] missingBeforeSave=Array.Empty<string>();
        var proof=ReadAnnotationResult("保存前",()=>
        {
            dimensioner?.VerifyLinearSupplements(verifiedPage,"保存前",omissions);
            dimensioner?.VerifyOrdinateAxes(verifiedPage,"保存前",omissions);
            dimensioner?.VerifyChamferLeaders(verifiedPage,omissions);
            toleranceOwner?.VerifyReferenceMarks(verifiedPage,omissions);
            toleranceOwner?.VerifyToleranceControls(verifiedPage,"保存前",omissions);
            dimensioner?.VerifyMergedProfiles(verifiedPage);
            var textProof=requireCoverage ? verifiedPage.DisplayProof(omissions,options.AnnotationsEnabled) : null;
            ReviewOutput(verifiedPage,omissions);
            geometric?.Review(verifiedPage,verifiedPage.Views,"保存前",omissions);
            ReviewDocumentRequirements(geometric,drawing,verifiedPage,options,verifiedPage.Views,omissions);
            ReviewDeliveryReadiness(drawing,verifiedPage,omissions);
            geometric?.ReviewInspections(verifiedPage,verifiedPage.Views,omissions,stop);
            dimensioner?.VerifyLongBreak(verifiedPage);
            if(requireCoverage)
            {
                var snapshot=new DrawingDimensioner(document,app.GetMathUtility() as IMathUtility,width,height,title,verifiedPage,stop,app)
                    {PinPlan=orientation,HoleAnnotationMode=options.EffectiveHoleMode};
                snapshot.CheckMandatory(orthographic?.Front,omissions);
                verifiedPage.RequireConsistentParameters();
                missingBeforeSave=verifiedPage.Coverage.Missing;
                if(dimensioner?.HasLongBreak==true && missingBeforeSave.Length>0)
                    throw new DrawingBreakFallback("断裂后必标清单仍有缺项");
                PluginDiagnosticLog.Record("保存前必标清单",Path.GetFileName(source)+" · "+string.Join("；",verifiedPage.Coverage.Details()));
            }
            return (Text:textProof,Print:verifiedPage.OutputProof(),Values:verifiedPage.CaptureSavedValues(stop),
                ChamferFeatures:verifiedPage.ChamferFeatureValues,ModelParameters:verifiedPage.CaptureSavedModelParameters(stop),
                ChamferDimensions:verifiedPage.CaptureSavedChamferValues(stop),Features:verifiedPage.Features);
        });
        verifiedPage=null;
        finalLeaderLabels=null;
        dimensioner?.FinishDraftPlacement();
        assemblyRules?.FinishDraftPlacement();
        dimensionAccess.Dispose();
        stop.ThrowIfCancellationRequested();
        var dimensionMilliseconds = stageTime.ElapsedMilliseconds;

        var stage = Path.Combine(Path.GetDirectoryName(preferred), ".UPLM-" + Guid.NewGuid().ToString("N") + ".SLDDRW");
        try
        {
            int errors = 0, warnings = 0;
            ReportStage?.Invoke("正在保存工程图草稿");
            DrawingSheetLayout.FinishPlacement(document);
            ProtectDraft(document);
            var saveStart = elapsed.ElapsedMilliseconds;
            bool written;
            using (DrawingBatchObservation.Measure("原生保存临时稿"))
                written=document.Extension.SaveAs(stage, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref errors, ref warnings);
            if (!written || errors != 0 ||
                !File.Exists(stage) || new FileInfo(stage).Length == 0)
                throw new DrawingToolException("工程图保存失败，请检查输出目录写入权限。");
            var fileSaved = elapsed.ElapsedMilliseconds;
            stop.ThrowIfCancellationRequested();
            // 保存成功后不再使用本稿的投影和图形窗口。复开沿用模型及配置核对，不保留旧视图树。
            sheet=null;
            pageViews=null;
            originalViews=null;
            orthographic=null;
            primaryView=null;
            isometric=null;
            canvas=null;
            tree=null;
            ReportStage?.Invoke("正在复开草稿并核对引用");
            IModelDoc2 savedDocument;
            using (DrawingBatchObservation.During("复开临时稿"))
                savedDocument = documents.ReopenSavedDraft(document,stage);
            var saved = savedDocument as IDrawingDoc;
            if (saved == null) throw new DrawingToolException("已生成文件无法作为工程图重新打开。");
            var fileReopened = elapsed.ElapsedMilliseconds;
            var verifyStart = stageTime.ElapsedMilliseconds;
            var findings = omissions;
            long auditMilliseconds = 0, verificationMilliseconds = 0;
            // 视图、标注和尺寸 COM 子对象不得跨越显示/隐藏或激活原总装的边界。
            DrawingCoverage finalCoverage=null;
            DrawingChangeHistory.Snapshot revision=null;
            var retainedHoleTable=dimensioner?.HasFaceTables==true;
            var openingMilliseconds = dimensioner?.OpeningMilliseconds ?? 0;
            void VerifySaved()
            {
                stop.ThrowIfCancellationRequested();
                var phase=stageTime.ElapsedMilliseconds;
                void Mark(string name)
                {
                    var now=stageTime.ElapsedMilliseconds;
                    PluginDiagnosticLog.Record("复开细分",name+" "+(now-phase)+" 毫秒");
                    phase=now;
                }
                PluginDiagnosticLog.Record("复开细分","显示 "+(phase-verifyStart)+" 毫秒");
                var readback = new DrawingReadback(saved);
                readback.RestoreSavedValues(proof.Values,proof.ChamferFeatures,proof.ModelParameters,proof.ChamferDimensions,proof.Features);
                using var dimensionEvidence=new DrawingDimensioner.ReopenedDimensionScope(readback);
                Mark("枚举视图");
                using (DrawingBatchObservation.During("复开核对模型引用"))
                    RequireSource(saved,source,config,readback);
                Mark("模型引用");
                try
                {
                    using (DrawingBatchObservation.During("复开核对图框"))
                        formats.VerifySaved(saved,readback,options.ExplicitProjection);
                }
                catch(DrawingToolException error) when(AppendixIssue(error))
                { throw new DrawingToolException("附页未通过只读复开的图框核对，当前稿未提交。"+error.Message); }
                Mark("图框");
                RequireTemplatePages(AuditTitles(saved,readback,options,findings,titleProof));
                Mark("图签与图页");
                DrawingDerivedViews.Review(readback,findings,true);
                Mark("派生视图");
                if(orientation!=null)
                {
                    var main=readback.Views.FirstOrDefault(v=>v.GetName2()==orientation.ViewName);
                    MirrorBatch.Review(orientation.PairPart,readback,main,findings);
                    if(main==null) findings.Add(DrawingAnnotationRules.MainProjectionRule);
                    else if(orientation.Difference(main.ModelToViewTransform?.ArrayData as double[]) is string reason)
                        findings.Add(orientation.ViewName+" · "+reason);
                }
                ReadAnnotationResult("复开后",()=>
                {
                    dimensioner?.SupplyHoleMembers(readback);
                    assemblyRules?.VerifyPartialSections(readback,findings);
                    dimensioner?.VerifyOverallPairs(readback,findings);
                    dimensioner?.VerifyMergedProfiles(readback);
                    dimensioner?.VerifySlotVariables(readback,findings);
                    toleranceOwner?.VerifyReferenceMarks(readback,findings);
                    toleranceOwner?.VerifyToleranceControls(readback,"复开后",findings);
                    dimensioner?.ReviewSavedTables(saved,readback,findings);
                    CheckTangentEdges(readback,findings);
                    dimensioner?.VerifyLinearSupplements(readback,"复开后",findings);
                    dimensioner?.VerifyOrdinateAxes(readback,"复开后",findings);
                    if (proof.Text != null)
                    {
                        var reopened = readback.DisplayProof(findings,options.AnnotationsEnabled);
                        if (!proof.Text.SequenceEqual(reopened,StringComparer.Ordinal))
                        {
                            PluginDiagnosticLog.Record("D217 复开文字变化", "保存前 " + string.Join("、",proof.Text.Except(reopened).Take(6)) +
                                " · 复开后 " + string.Join("、",reopened.Except(proof.Text).Take(6)));
                            const string difference="复开后尺寸、孔注或公差文字发生变化，请核对原生标注。";
                            // 文字重排与真实测量值分开处理。实体、公差与模型引用仍由各自校验核对。
                            findings.Add(difference);
                        }
                    }
                    if(templateFiles!=TemplateFiles(options.Template,saved.GetCurrentSheet() as ISheet,findings))
                        findings.Add("SW29 标注期间模板、图纸格式或孔标注文件发生变化，请重新核对。");
                    var reopenedStyle=DraftStyle(savedDocument);
                    if(templateStyle==null || reopenedStyle!=templateStyle)
                    {
                        findings.Add("NU22 图纸复开后未能核实制图标准、单位、精度、零值样式、字体或引线与新建时一致，请检查文档属性。");
                        PluginDiagnosticLog.Record("工程图复开样式",reopenedStyle??"未能读取");
                    }

                    HashSet<IView> openingViews = null;
                    if (dimensioner != null)
                    {
                        // Q17/Q25 本次改动的原生引用必须核实，完整自检开关只控制附加检查。
                        Mark("视图与样式");
                        dimensioner.VerifyCylinderAxes(readback,omissions);
                        dimensioner.VerifyLinearTransfers(readback,omissions);
                        Mark("轴线");
                        stop.ThrowIfCancellationRequested();
                        dimensioner.VerifyLinkedChamfers(readback,omissions);
                        dimensioner.VerifyHoleNotes(readback,omissions);
                        if(!options.CheckAfter)
                        {
                            foreach(var sheetViews in readback.Pages)
                            {
                                var models=sheetViews.OfType<IView>().Skip(1).Where(v=>!DrawingSheetLayout.Isometric(v)).ToArray();
                                var byView=models.ToDictionary(v=>v,v=>readback.Dimensions(v));
                                if(!byView.Values.SelectMany(ds=>ds).Any(d=>
                                    readback.Kind(d)==swDimensionType_e.swDiameterDimension && d.DisplayAsLinear)) continue;
                                var labels=byView.SelectMany(pair=>pair.Value
                                    .Where(d=>readback.Annotation(d) is IAnnotation a &&
                                        a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                                    .Select(d=>DrawingDimensionLabel.ReadVisible(pair.Key,d,readback.Annotation(d),readback)))
                                    .OfType<DrawingDimensionLabel>().ToArray();
                                var bodies=models.Select(v=>DrawingBounds.Read(v).Inset(DrawingSheetLayout.ViewBorder(width,height))).ToArray();
                                foreach(var view in models)
                                    dimensioner.ReviewSavedDiameterCenters(view,labels,bodies,readback,omissions);
                            }
                        }
                        Mark("孔与倒角");
                        dimensioner.VerifyDetails(readback,omissions);
                        dimensioner.VerifyPartialSections(readback,omissions);
                        dimensioner.VerifySectionSizes(readback,omissions);
                        stop.ThrowIfCancellationRequested();
                        Mark("局部与剖视");
                        openingViews = dimensioner.VerifyOpeningViews(readback,omissions);
                        Mark("孔口");
                    }
                    ReviewOutput(readback,findings);
                    geometric?.Review(readback,readback.Views,"复开后",findings);
                    ReviewDocumentRequirements(geometric,saved,readback,options,readback.Views,findings);
                    ReviewDeliveryReadiness(saved,readback,findings);
                    geometric?.ReviewInspections(readback,readback.Views,findings,stop);
                    dimensioner?.VerifyLongBreak(readback);
                    dimensioner?.VerifyLinearArrays(readback,findings);
                    if(proof.Print!=null && !proof.Print.SequenceEqual(readback.OutputProof(),StringComparer.Ordinal))
                        findings.Add("LY22 复开后标注图层、可见性或打印状态有变化，请核对输出，完整性以复开后的有效标注为准。");
                    verificationMilliseconds = stageTime.ElapsedMilliseconds-verifyStart;
                    if(!options.CheckAfter && options.AnnotationsEnabled)
                        new DrawingDimensioner(savedDocument,app.GetMathUtility() as IMathUtility,width,height,title,readback,stop)
                            .CheckTemplateOnly(readback,findings);
                    if (options.CheckAfter)
                    {
                        ReportStage?.Invoke("正在自检工程图");
                        stageTime.Restart();
                        findings.AddRange(ReadFindings(saved, Path.GetDirectoryName(stage),openingViews: openingViews, readback: readback, verifiedPlan:orientation, pending:dimensioner, automaticScale:fitScale));
                        auditMilliseconds = stageTime.ElapsedMilliseconds;
                    }
                    if(requireCoverage)
                    {
                        if(!options.CheckAfter)
                        {
                            var started=stageTime.ElapsedMilliseconds;
                            var reference=readback.Views.FirstOrDefault(v=>orientation?.ViewName==readback.ViewName(v));
                            new DrawingDimensioner(savedDocument,app.GetMathUtility() as IMathUtility,width,height,title,readback,stop,app) {PinPlan=orientation,HoleAnnotationMode=options.EffectiveHoleMode}
                                .CheckMandatory(reference,findings);
                            readback.RenderedText.Review(app,saved,readback,findings,stop,true);
                            readback.ReportUnresolved(findings);
                            auditMilliseconds=stageTime.ElapsedMilliseconds-started;
                        }
                        readback.RequireConsistentParameters();
                        finalCoverage=readback.Coverage;
                        finalCoverage.Reconcile(missingBeforeSave);
                        if(dimensioner?.HasLongBreak==true && finalCoverage.Missing.Length>0)
                            throw new DrawingBreakFallback("断裂后必标清单仍有缺项");
                        finalCoverage.Finish(findings);
                        if(History!=null)
                            revision=DrawingDimensioner.CaptureChanges(readback,findings,stop);
                    }
                    if (dimensioner != null) findings.AddRange(dimensioner.PendingRings.Select(p=>p.Message));
                    return true;
                });
                // 展开尺寸与公差核对可共享同一标注器，关闭前同时解除两个引用。
                dimensioner=null;
                toleranceOwner=null;
                assemblyRules=null;
                geometric=null;
            }
            if (options.CheckAfter || options.AnnotationsEnabled || dimensioner?.HasOrdinateRows == true) documents.ReadGraphics(saved,VerifySaved);
            else VerifySaved();
            if (warnings != 0) findings.Add("SOLIDWORKS 保存返回提醒（" + warnings + "），请打开草稿核对。");
            var checksFinished = elapsed.ElapsedMilliseconds;
            ReportStage?.Invoke("正在释放临时稿并恢复原窗口");
            documents.Close(savedDocument);
            // 提交阶段仅使用已读回的数据。释放工程图对象后，恢复原活动窗口。
            savedDocument=null;
            saved=null;
            document=null;
            drawing=null;
            documents.Restore();
            var inputsReleased = elapsed.ElapsedMilliseconds;
            // A cancellation before this point discards the staged file. After commit, report the saved drawing.
            stop.ThrowIfCancellationRequested();
            RequireHost?.Invoke(null);
            // DC12 质量状态只影响结果展示与统计，不参与图号、路径或同名策略。
            ReportStage?.Invoke("正在核对源文件并提交图纸");
            // RequireSource 已逐视图查过路径与配置。对通过核对的草稿留存内容依据，
            // 在同卷提交前读取，避免把后来替换的同名文件记为本次结果。
            var sourceVersion=DrawingBatchJournal.Version(source,stop);
            var outputVersion=DrawingBatchJournal.Version(stage,stop);
            inputFile.Refresh();
            if(!inputFile.Exists || version!=(inputFile.Length,inputFile.LastWriteTimeUtc))
                throw new DrawingToolException("出图期间源文件已变化，本件未提交，请重新核对模型。");
            ProtectOriginal();
            assemblyPlan?.VerifySource(stop);
            stop.ThrowIfCancellationRequested();
            var output = DrawingToolProtocol.CommitDrawing(stage, preferred, options.SkipSameName,documents.DrawingNameInUse);
            if (output == null) return Skipped(source,preferred);
            var published = new FileInfo(output);
            if (!published.Exists || published.Length == 0)
                throw new DrawingToolException("无法确认草稿文件已写入输出目录，请检查目录后重试。");
            PluginDiagnosticLog.Record("工程图全阶段耗时", Path.GetFileName(output)
                + " · 源模型 " + modelReady + " 毫秒 · 模板 " + (templateReady-modelReady)
                + " 毫秒 · 创建投影 " + (projectionsReady-templateReady) + " 毫秒 · 投影比例和重建 " + (viewsReady-projectionsReady)
                + " 毫秒 · 保存临时稿 " + (fileSaved-saveStart) + " 毫秒 · 复开合计 " + (fileReopened-fileSaved)
                + " 毫秒 · 打开后处理 " + (checksFinished-fileReopened)
                + " 毫秒 · 恢复原窗口 " + (inputsReleased-checksFinished) + " 毫秒 · 提交文件 " + (elapsed.ElapsedMilliseconds-inputsReleased) + " 毫秒");
            PluginDiagnosticLog.Record("工程图分项耗时",Path.GetFileName(output)
                + " · 补视图 "+openingMilliseconds+" 毫秒 · 标注整理 "+arrangeMilliseconds
                +" 毫秒 · 复开关联核对 "+verificationMilliseconds+" 毫秒");
            PluginDiagnosticLog.Record("工程图质量耗时", Path.GetFileName(output)
                + " · 排版 " + layoutMilliseconds + " 毫秒 · 标注 " + dimensionMilliseconds + " 毫秒 · 自检 " + auditMilliseconds + " 毫秒");
            History?.Record(revision,output,preferred,findings,HistoryScope?.Invoke());
            if(!requireCoverage) findings.Add("未启用标注和生成后自检，本次未执行尺寸完整性检查，请人工复核。");
            var incomplete=finalCoverage?.Missing.Length>0;
            if(!incomplete) MirrorBatch.Remember(orientation?.PairPart);
            var reviewItems=findings.Distinct().ToArray();
            var coverage=finalCoverage?.Details() ?? Array.Empty<string>();
            if(coverage.Length>0) PluginDiagnosticLog.Record("复开必标清单",Path.GetFileName(output)+" · "+string.Join("；",coverage));
            PluginDiagnosticLog.Record("工程图生成诊断",Path.GetFileName(output)+" · "+reviewItems.Length+" 项"+
                " · "+string.Join("；",reviewItems));
            var savedMessage=string.Equals(output,preferred,StringComparison.OrdinalIgnoreCase)?
                "图纸已生成。":"保留同名原图，已另存新文件。";
            if(retainedHoleTable && reviewItems.Any(x=>x.Contains("PG09")))
                savedMessage+="孔表已保留，部分孔位、规格或排版待核对。";
            return new DrawingToolEvent
            {
                SourceVersion=sourceVersion,OutputVersion=outputVersion,VerifiedSource=source,VerifiedConfiguration=config,
                Components=assemblyPlan?.Inputs.ToDictionary(p=>p.Key,p=>DrawingBatchJournal.Stamp(p.Value.Length,p.Value.Stamp),
                    StringComparer.OrdinalIgnoreCase),
                Kind = "item", Status = "success", Output = output,
                Message = savedMessage
            };
        }
        finally
        {
            try { documents.Restore(); }
            finally
            {
                try { if (!documents.CloseFailed && File.Exists(stage)) File.Delete(stage); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // 宿主断开时文件可能仍被占用，不让清理异常掩盖原始失败。
                    PluginDiagnosticLog.Record("工程图暂存清理", stage + " · " + error);
                }
            }
        }
    }

    // 两项都是宿主选项，绝不写到模板。只在 CAD STA 中同步使用，作用域中不等待用户输入。
    private sealed class AutomaticDrawingCommand : IDisposable
    {
        private readonly ISldWorks host;
        private readonly swUserPreferenceToggle_e option;
        private bool restore;

        internal AutomaticDrawingCommand(ISldWorks host,swUserPreferenceToggle_e option)
        {
            this.host=host;
            this.option=option;
            if(!host.GetUserPreferenceToggle((int)option)) return;
            restore=true;
            try
            {
                host.SetUserPreferenceToggle((int)option,false);
                if(host.GetUserPreferenceToggle((int)option))
                    throw new DrawingSessionException("未能暂停自动视图命令，请结束当前交互命令后重试。");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if(!restore) return;
            if(!host.GetUserPreferenceToggle((int)option))
            {
                host.SetUserPreferenceToggle((int)option,true);
                if(!host.GetUserPreferenceToggle((int)option))
                {
                    PluginDiagnosticLog.Record("工程图恢复交互选项",option.ToString());
                    throw new DrawingSessionException("未能恢复自动视图设置，已停止本批，请核对 SOLIDWORKS 工程图选项。");
                }
            }
            restore=false;
        }
    }

    private IModelDoc2 NewTemplateDocument(DrawingToolOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Template)) return null;
        // 仅在 SW 明确未创建文档时换模板。宿主忙、断开或出现未跟踪窗口时禁止再次新建。
        var canRetry=!options.UsingBackup && !string.IsNullOrWhiteSpace(options.BackupTemplate);
        var before=canRetry ? app.GetDocumentCount() : 0;
        // 必须在 NewDocument 之前处理。返回后再退出放置模式无法阻止模型视图面板先等待鼠标。
        using var insertion=new AutomaticDrawingCommand(app,swUserPreferenceToggle_e.swInsertViewForNewDrawing);
        using var sheetFormatDialog=new AutomaticDrawingCommand(app,swUserPreferenceToggle_e.swDrawingShowSheetFormatDialog);
        DrawingSheetLayout.VerifyPlacementInput?.Invoke();
        var document=app.NewDocument(options.Template,0,0,0) as IModelDoc2;
        if (document==null && canRetry && !stop.IsCancellationRequested && before==app.GetDocumentCount() &&
            options.TryBackup(detail=>PluginDiagnosticLog.Record("工程图模板",detail)))
        {
            stop.ThrowIfCancellationRequested();
            document=app.NewDocument(options.Template,0,0,0) as IModelDoc2;
        }
        documents.TrackCreated(document);
        if(document is IDrawingDoc && ReferenceEquals(app.IActiveDoc2,document))
            DrawingSheetLayout.FinishPlacement(document);
        return document;
    }

    internal DrawingSheetFormats ReadFormats(DrawingToolOptions options)
    {
        var sample=NewTemplateDocument(options);
        if (sample==null)
        {
            // 同一批只读核对不为每一张重复打开已失败的模板。
            options.Template=null;
            return null;
        }
        try { return DrawingSheetFormats.Reference((IDrawingDoc)sample); }
        finally { documents.Close(sample); }
    }

    internal DrawingToolEvent Check(string path,DrawingSheetFormats referenceFormats,DrawingToolOptions options)
    {
        stop.ThrowIfCancellationRequested();
        if (!DrawingToolProtocol.IsDrawing(path)) throw new DrawingToolException("请选择原生 .SLDDRW 工程图。");
        var source = Path.GetFullPath(path);
        var timer = Stopwatch.StartNew();
        ReportStage?.Invoke("正在只读打开工程图");
        var drawing = documents.Open(source, swDocumentTypes_e.swDocDRAWING, string.Empty) as IDrawingDoc;
        if (drawing == null) throw new DrawingToolException("未能以工程图方式打开文件。");
        var opened = timer.ElapsedMilliseconds;
        ReportStage?.Invoke("正在只读核对模型、标注和图面");
        var findings = new List<string>();
        string[] coverage=Array.Empty<string>();
        DrawingMirrorBatch.Part inspectedPair=null;
        DrawingChangeHistory.Snapshot revision=null;
        documents.ReadGraphics(drawing,()=>
        {
            var readback=new DrawingReadback(drawing) { Historical=true };
            using var dimensionEvidence=new DrawingDimensioner.ReopenedDimensionScope(readback);
            if (referenceFormats == null) findings.Add("未能读取参考模板，图框待核实。请在「更多设置」中核对模板后重试。");
            else referenceFormats.Audit(drawing, readback, findings,options.ExplicitProjection);
            if (options.TemplateNotice is string notice) findings.Add(notice);
            AuditTitles(drawing,readback,options,findings);
            DrawingDerivedViews.Review(readback,findings,false);
            CheckTangentEdges(readback,findings);
            readback.DisplayProof(findings);
            ReviewOutput(readback,findings);
            ReviewDeliveryReadiness(drawing,readback,findings);
            ReviewDeliveryCompanions(source,drawing,readback,findings);
            findings.AddRange(ReadFindings(drawing, Path.GetDirectoryName(source), checkExisting:true, readback:readback,
                inspected:part=>inspectedPair??=part,existingOptions:options));
            readback.Coverage.Finish(findings);
            if(History!=null) revision=DrawingDimensioner.CaptureChanges(readback,findings,stop);
            if(readback.Coverage.Missing.Length>0) inspectedPair=null;
            coverage=readback.Coverage.Details();
        });
        stop.ThrowIfCancellationRequested();
        History?.Record(revision,source,null,findings,HistoryScope?.Invoke());
        MirrorBatch.Remember(inspectedPair);
        PluginDiagnosticLog.Record("工程图只读耗时",Path.GetFileName(source)+" · 打开 "+opened+
            " 毫秒 · 规则核对 "+(timer.ElapsedMilliseconds-opened)+" 毫秒");
        var result = DrawingToolEvent.CheckedDrawing(source, findings.Distinct().ToArray());
        result.Coverage=coverage;
        PluginDiagnosticLog.Record("工程图只读检查", source + " · " + result.Message + " " + findings.FirstOrDefault());
        return result;
    }

    private DrawingToolEvent Skipped(string source,string preferred)
    {
        DrawingToolEvent Result(string reason,string message)=>new DrawingToolEvent
        {
            Kind="item",Status="skipped",SkipReason=reason,Message=message+"，按本次设置保留原图并跳过。",
            Findings=new[]{message+"。"}
        };
        if(documents.DrawingNameInUse(preferred) || !File.Exists(preferred))
            return Result("occupied","同名工程图已打开或被占用，无法确认当前引用");
        try
        {
            // 只读已保存的直接依赖，不打开同名图、不搜索替代引用、不改变当前文档。
            if(app.GetDocumentDependencies2(preferred,false,false,false) is Array refs && refs.Length>0 && refs.Length%2==0)
            {
                var paths=Enumerable.Range(0,refs.Length/2)
                    .SelectMany(i=>(Convert.ToString(refs.GetValue(i*2+1))??"").Split('|'))
                    .Where(DrawingToolProtocol.IsSource).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if(paths.Length>0 && paths.All(Path.IsPathRooted))
                {
                    if(!paths.Any(p=>SamePath(p,source))) return Result("different","同名工程图引用的是其他源文件");
                    if(paths.Length==1) return Result("sameName","同名工程图引用路径相同，配置与版本尚未核实");
                }
            }
        }
        catch(Exception ex) when(ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException ||
            ex is COMException com && !DrawingAnnotationRules.IsDraftDisconnect(com.ErrorCode))
        {
            PluginDiagnosticLog.Record("同名工程图引用核对",ex.ToString());
        }
        return Result("unverified","同名工程图的来源未能唯一确认");
    }

    private const int VisibleTangentEdges = (int)swDisplayTangentEdges_e.swTangentEdgesVisible;

    internal static void ShowTangentEdges(IView view)
    {
        try
        {
            // LY08～LY11 采用隐藏线消除，保留局部指定的隐藏边及原生剖面。
            if(view.GetDisplayMode2()!=(int)swDisplayMode_e.swHIDDEN)
                view.SetDisplayMode4(false,(int)swDisplayMode_e.swHIDDEN,false,false,true);
        }
        catch(COMException e) when(!DrawingAnnotationRules.IsDraftDisconnect(e.HResult))
        {
            PluginDiagnosticLog.Record("LY08 视图隐藏线",e.ToString());
        }
        try
        {
            if (view.GetDisplayTangentEdges2()!=VisibleTangentEdges)
                view.SetDisplayTangentEdges2(VisibleTangentEdges);
        }
        catch (COMException e) when (!DrawingAnnotationRules.IsDraftDisconnect(e.HResult))
        {
            PluginDiagnosticLog.Record("F31 设置切边可见",e.ToString());
        }
    }

    private static void CheckTangentEdges(DrawingReadback page,List<string> findings)
    {
        foreach (var v in page.Views)
        {
            try
            {
                if (v.GetDisplayTangentEdges2()==VisibleTangentEdges) continue;
            }
            catch (COMException e) when (!DrawingAnnotationRules.IsDraftDisconnect(e.HResult))
            {
                PluginDiagnosticLog.Record("F32 读取切边显示",e.ToString());
            }
            findings.Add(v.GetName2()+" · F32 未核实切边显示，请在视图中选择「切边可见」。");
        }
    }

    private static IEnumerable<IView> CurrentViews(IDrawingDoc drawing)
    {
        for (var view = (drawing.GetFirstView() as IView)?.GetNextView() as IView; view != null; view = view.GetNextView() as IView)
            yield return view;
    }

    private static INote[] Notes(IView sheetView) => (sheetView?.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>().ToArray();

    private static IEnumerable<IView> Views(IDrawingDoc drawing) =>
        (drawing.GetViews() as object[] ?? Array.Empty<object>()).OfType<object[]>()
            .SelectMany(sheet => sheet.Skip(1).OfType<IView>());

    internal static bool SamePath(string left, string right) =>
        !string.IsNullOrWhiteSpace(left) && Path.IsPathRooted(left) &&
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static string Reference(IView view)
    {
        var loadedPath = (view.ReferencedDocument as IModelDoc2)?.GetPathName();
        return string.IsNullOrWhiteSpace(loadedPath) ? view.GetReferencedModelName() : loadedPath;
    }

    private static bool StandardProjection(DrawingOrthographicViews group,bool firstAngle,DrawingProjectionRead read=null)
    {
        read ??= new DrawingProjectionRead();
        if(group.Front.ModelToViewTransform?.ArrayData is not double[] {Length:>=9} front ||
            read.Position(group.Front) is not double[] {Length:>=2} origin) return false;
        bool Matches(IView child,int axis,int normal)
        {
            if(child.ModelToViewTransform?.ArrayData is not double[] {Length:>=9} pose ||
                read.Position(child) is not double[] {Length:>=2} at) return false;
            var alignment=front[axis]*pose[2]+front[axis+3]*pose[5]+front[axis+6]*pose[8];
            var side=(firstAngle?1:-1)*(axis==0?1:-1);
            return normal*alignment>.9999999 && side*(at[axis]-origin[axis])>SheetTolerance &&
                Math.Abs(at[1-axis]-origin[1-axis])<=SheetTolerance;
        }
        return Matches(group.Side,0,-1) && Matches(group.Top,1,1);
    }

    private static bool ValidProjection(DrawingOrthographicViews group,string source,double w,double h,DrawingProjectionRead read=null)
    {
        read ??= new DrawingProjectionRead();
        if (read.Position(group.Front) is not double[] {Length:>=2} p || !(p[0]>0 && p[0]<w && p[1]>0 && p[1]<h)) return false;
        bool Child(IView v, bool side)
        {
            if (read.Position(v) is not double[] {Length:>=2} q || !(q[0]>0 && q[0]<w && q[1]>0 && q[1]<h) ||
                !SamePath(Reference(v),source)) return false;
            if (read.Parent(v) is IView parent && !ReferenceEquals(parent,group.Front)) return false;
            var along = side ? 0 : 1;
            return Math.Abs(q[along]-p[along])>SheetTolerance &&
                Math.Abs(q[1-along]-p[1-along])<=SheetTolerance;
        }
        return SamePath(Reference(group.Front),source) && Child(group.Top,false) && Child(group.Side,true);
    }

    private static void CreateModelViews(IDrawingDoc drawing, string source, bool firstAngle, bool differentProjection,IModelDoc2 model)
    {
        var draft=(IModelDoc2)drawing;
        var templateViews = Views(drawing).ToArray();
        if (templateViews.Length > 0)
        {
            DrawingSheetLayout.PlaceNativeView(draft,()=>drawing.InsertModelInPredefinedView(source));
            var references = Views(drawing).Select(view => (View: view, Path: Reference(view)))
                .Where(item => !string.IsNullOrWhiteSpace(item.Path)).ToArray();
            var foreign = references.FirstOrDefault(item => !SamePath(item.Path, source));
            if (foreign.View != null)
                throw new DrawingToolException("模板视图「" + foreign.View.GetName2() + "」关联到其他模型，请检查模板引用。");
            if (references.Length > 0)
            {
                if (differentProjection)
                    throw new DrawingToolException("选定投影法与模板预定义视图不一致，请改为按模板或更换模板。");
                return;
            }
        }

        if (firstAngle ? DrawingSheetLayout.PlaceNativeView(draft,()=>drawing.Create1stAngleViews2(source)) :
            TryPlateProjection(drawing,model,source,false,null)) return;
        var remaining=Views(drawing).Count();
        PluginDiagnosticLog.Record("工程图投影","标准投影失败，预定义 "+templateViews.Length+"，现有视图 "+remaining);
        if (!firstAngle || !DrawingAnnotationRules.RetryProjection(templateViews.Length==0,!differentProjection,remaining==0) ||
            !TryPlateProjection(drawing,model,source,firstAngle,null))
            throw new DrawingToolException("模板未生成模型视图，SOLIDWORKS 补建三视图失败，请核对模板和模型。");
    }

    // CF05 新图以任务为准。旧图只比较引用一致性，不把首个视图当作已验证的设计意图。
    private static string ReferenceIssue(IView view,string actual,string current,string path,string config)
    {
        if(string.IsNullOrWhiteSpace(actual) || !Path.IsPathRooted(actual))
            return "模型引用路径无法确认。";
        if(!SamePath(actual,path)) return "模型引用与预期图档不一致，实际为「"+actual+"」，预期为「"+path+"」。";
        if(string.IsNullOrWhiteSpace(current)) return "未读取到引用配置。";
        if(string.Equals(current,config,StringComparison.OrdinalIgnoreCase)) return null;
        // SM23 展开图须追溯至同一零件的成型配置。
        if(view.IsFlatPatternView() && view.ReferencedDocument is IModelDoc2 doc &&
            doc.GetConfigurationByName(current) is IConfiguration flat &&
            flat.Type==(int)swConfigurationType_e.swConfiguration_SheetMetal &&
            string.Equals(flat.GetParent()?.Name,config,StringComparison.OrdinalIgnoreCase)) return null;
        return "引用配置为「"+current+"」，预期为「"+config+"」。";
    }

    private static void RequireSource(IDrawingDoc drawing, string path, string configuration, DrawingReadback readback = null)
    {
        var views=readback?.Views ?? Views(drawing).ToArray();
        if(views.Length==0) throw new DrawingToolException("工程图未包含模型视图，无法输出草稿。");
        foreach(var view in views)
            if(ReferenceIssue(view,Reference(view),view.ReferencedConfiguration,path,configuration) is string issue)
                throw new DrawingToolException("CF05 工程图视图「"+view.GetName2()+"」"+issue);
    }

    private List<string> ReadFindings(IDrawingDoc drawing, string directory, bool checkExisting = false,
        HashSet<IView> openingViews = null, DrawingReadback readback = null, DrawingAnnotationRules.MainOrientation verifiedPlan = null, DrawingDimensioner pending=null, bool automaticScale=false,
        Action<DrawingMirrorBatch.Part> inspected=null,DrawingToolOptions existingOptions=null)
    {
        stop.ThrowIfCancellationRequested();
        var findings = new List<string>();
        if (checkExisting) CheckDraftingStandard((IModelDoc2)drawing, null, findings);
        readback ??= new DrawingReadback(drawing);
        if(checkExisting)
            foreach(var scope in readback.Views.Where(v=>v.ReferencedDocument is IModelDoc2)
                .GroupBy(v=>(Model:(IModelDoc2)v.ReferencedDocument,Config:v.ReferencedConfiguration)))
            {
                var controls=DrawingGeometricControls.FromModel(scope.Key.Model,scope.Key.Config);
                var views=scope.ToArray();
                controls.Review(readback,views,scope.Key.Model.GetTitle()+" ["+scope.Key.Config+"]",findings,true);
                ReviewDocumentRequirements(controls,drawing,readback,existingOptions,views,findings);
                controls.ReviewInspections(readback,views,findings,stop);
            }
        var pages = readback.Pages;
        DrawingDimensioner primaryRules=null;
        IView firstMain=null;
        string referencePath=null,referenceConfig=null;
        if(checkExisting)
        {
            foreach(var view in readback.Views)
            {
                if(view.IsFlatPatternView()) continue;
                var path=Reference(view);
                if(string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) continue;
                if(!DrawingToolProtocol.IsPart(path)) break; // 装配图另按 AS 规则检查
                var config=view.ReferencedConfiguration;
                if(string.IsNullOrWhiteSpace(config)) continue;
                referencePath=path;
                referenceConfig=config;
                break;
            }
        }
        var timer = Stopwatch.StartNew();
        long annotationMs=0,graphicsMs=0;
        var math = app.GetMathUtility() as IMathUtility;
        var production = new DrawingDimensioner((IModelDoc2)drawing, math, 0, 0, default, readback,stop);
        if(checkExisting) production.ReviewHoleSheet(drawing,readback,findings);
        if (pages.Length == 0) findings.Add("未读取到图页，请打开原生图纸核对。");
        foreach (var entries in pages)
        {
            stop.ThrowIfCancellationRequested();
            using var wizardReads=new DrawingDimensioner.HoleDefinitions();
            if (!(entries.FirstOrDefault() is IView sheetView))
            {
                findings.Add("无法读取一张图页，请打开原生图纸核对。");
                continue;
            }
            var page = sheetView.GetName2();
            var sheet = drawing.Sheet[page] as ISheet;
            if (sheet == null) findings.Add(page + " · 无法读取图页尺寸。");
            double width = 0, height = 0;
            sheet?.GetSize(ref width, ref height);
            var sheetProperties = sheet?.GetProperties2() as double[];
            var sheetRatio = sheetProperties?.Length > 3 && sheetProperties[3] > 0 ? sheetProperties[2]/sheetProperties[3] : 0;
            var modelViews = entries.Skip(1).OfType<IView>().ToArray();
            if (modelViews.Length == 0) findings.Add(page + " · 没有模型视图。");
            var sheetNotes = readback.Notes(sheetView);
            var title = DrawingSheetLayout.ReadTitleBlock(sheet, sheetNotes, width, height);
            var outlines = new List<(IView View, DrawingBounds Bounds)>();
            var labels = new List<DrawingDimensionLabel>();
            long labelMilliseconds=0;
            var dimensionCount = 0;
            var rules = new DrawingDimensioner((IModelDoc2)drawing, math, width, height, title, readback,stop,app)
                { HoleAnnotationMode=pending?.HoleAnnotationMode ?? existingOptions?.EffectiveHoleMode ?? "自动" };
            rules.ReportPitch(findings);
            if(pending!=null) rules.PendingRings=pending.PendingRings;
            rules.RegisterOpeningViews(openingViews);
            foreach (var current in modelViews)
            {
                stop.ThrowIfCancellationRequested();
                var viewLabel = page + " · " + current.GetName2();
                if (sheetRatio > 0 && DrawingSheetLayout.RequiresScale(current) &&
                    !DrawingAnnotationRules.ScaleLinked(DrawingSheetLayout.HasLinkedScale(current),current.ScaleDecimal,sheetRatio))
                    findings.Add(viewLabel+" · "+(DrawingDimensioner.Auxiliary(current) ?
                        DrawingAnnotationRules.OpeningScaleFinding:DrawingAnnotationRules.ScaleLinkFinding));
                var reference = Reference(current);
                if (string.IsNullOrWhiteSpace(reference) ||
                    !File.Exists(Path.IsPathRooted(reference) ? reference : Path.Combine(directory, reference)))
                    findings.Add(viewLabel + " · 模型引用缺失。");
                else
                {
                    var currentConfig=current.ReferencedConfiguration;
                    if(checkExisting && referencePath!=null &&
                        ReferenceIssue(current,reference,currentConfig,referencePath,referenceConfig) is string issue)
                        findings.Add(viewLabel+" · CF05 "+issue+"请核对各视图引用。");
                    else if(string.IsNullOrWhiteSpace(currentConfig))
                        findings.Add(viewLabel+" · CF05 未读取到引用配置，请核对视图。");
                    else if(current.ReferencedDocument is IModelDoc2 model)
                    {
                        if(model.GetConfigurationByName(currentConfig)==null)
                            findings.Add(viewLabel+" · 引用配置不存在。");
                    }
                    else findings.Add(viewLabel+" · CF05 模型未加载，无法核实引用配置。");
                }
                var bounds = DrawingBounds.Projection(current,DrawingSheetLayout.ViewBorder(width,height));
                if (bounds.Valid)
                {
                    if (width > 0 && height > 0 && !new DrawingBounds(0, 0, width, height).Contains(bounds, SheetTolerance))
                        findings.Add(viewLabel + " · 视图或其标注超出图页。");
                    if (title.Valid && bounds.Intersects(title, SheetTolerance))
                        findings.Add(viewLabel + " · 视图或其标注进入标题栏区域。");
                    foreach (var other in outlines)
                        if (bounds.Intersects(other.Bounds, DrawingAnnotationRules.ViewOverlapTolerance) &&
                            VisibleOverlap(current,bounds,other,DrawingSheetLayout.ViewBorder(width,height)))
                            findings.Add(viewLabel + " · 与「" + other.View.GetName2() + "」的视图范围或标注重叠。");
                    outlines.Add((current, bounds));
                }
                if(readback.VerifiedHoleSheet==current) continue;
                if(readback.LegacyCoordinatePage(current) && current.GetDatumOriginCount()>0)
                {
                    if(!ReferenceEquals(current,readback.VerifiedCoordinates) && !rules.CheckTable(current,findings))
                        findings.Add("孔位坐标 · 孔号或坐标与附页孔口不符，请重新核对孔表。");
                    readback.VerifiedCoordinates=current;
                    continue;
                }
                var visibleDimensions = new List<(IDisplayDimension Dimension, IAnnotation Annotation)>();
                foreach (var dimension in readback.Dimensions(current))
                {
                    stop.ThrowIfCancellationRequested();
                    var annotation = readback.Annotation(dimension);
                    if (annotation == null || annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    if (readback.Dangling(annotation))
                    {
                        findings.Add(viewLabel + " · 尺寸失联，跳过原生尺寸值读取。");
                        continue;
                    }
                    visibleDimensions.Add((dimension, annotation));
                    dimensionCount++;
                    var startLabel=timer.ElapsedMilliseconds;
                    var label=DrawingDimensionLabel.ReadVisible(current,dimension,annotation,readback);
                    if (label!=null) labels.Add(label);
                    labelMilliseconds+=timer.ElapsedMilliseconds-startLabel;
                }
                labels.AddRange(readback.Controls(current).Labels);
                rules.RegisterDimensions(current,visibleDimensions.Select(item => item.Dimension));
                if (!readback.UnverifiedDerived.Contains(current)) production.CollectPageEvidence(current,page,visibleDimensions,findings);
                production.CheckProductionView(current, readback.Notes(current), visibleDimensions, viewLabel, findings);
                CheckAnnotations(current, viewLabel, findings, readback);
            }
            if(modelViews.Length==1 && (modelViews[0]==readback.VerifiedHoleSheet || ReferenceEquals(modelViews[0],readback.VerifiedCoordinates)))
            {
                if(labels.Count>0)
                    DrawingDimensionLabel.Check(labels,outlines,new DrawingBounds(0,0,width,height),title,
                        DrawingSheetLayout.ViewBorder(width,height),page,findings,rules.LeaderStep,checkExisting);
                continue;
            }
            if (checkExisting || modelViews.Any(v=>v.ReferencedDocument is IAssemblyDoc || v.ReferencedDocument is IPartDoc weldPart && weldPart.IsWeldment()))
                DrawingAssemblyAudit.Check(entries.OfType<IView>().ToArray(), page, width, height, findings);
            var beginRules=timer.ElapsedMilliseconds;
            var orthographic = DrawingOrthographicViews.Identify(modelViews.Where(view => !DrawingSheetLayout.Isometric(view) && !DrawingDimensioner.Auxiliary(view) &&
                view.Type!=(int)swDrawingViewTypes_e.swDrawingSectionView && view.Type!=(int)swDrawingViewTypes_e.swDrawingDetailView).ToArray());
            var mainView=orthographic?.Front ?? modelViews.FirstOrDefault(v=>!DrawingSheetLayout.Isometric(v) &&
                !DrawingDimensioner.Auxiliary(v) && v.GetBaseView()==null);
            var layoutPlan=verifiedPlan;
            if(checkExisting && mainView?.ReferencedDocument is IModelDoc2 layoutModel &&
                !mainView.IsFlatPatternView() && DrawingToolProtocol.IsPart(mainView.GetReferencedModelName()))
            {
                rules.Stock=DrawingStructuralMembers.Read(layoutModel,mainView.ReferencedConfiguration,findings);
                rules.Spring=readback.Spring(layoutModel,mainView.ReferencedConfiguration,stop,findings);
                if(rules.Spring?.Certain!=true) rules.Transmission=readback.Drive(layoutModel,mainView.ReferencedConfiguration,stop,findings);
                layoutPlan=PlanOrientation(layoutModel,mainView.ReferencedConfiguration,width,height,
                    sheetProperties==null || sheetProperties.Length<=4 || sheetProperties[4]!=0,rules.Stock,rules.Transmission,rules.Spring);
                MirrorBatch.Review(layoutPlan?.PairPart,readback,mainView,findings);
                inspected?.Invoke(layoutPlan?.PairPart);
            }
            if(layoutPlan==null && mainView?.ReferencedDocument is IModelDoc2 assemblyModel && assemblyModel is IAssemblyDoc)
                layoutPlan=DrawingAssemblyPlan.Read(assemblyModel,mainView.ReferencedConfiguration,stop,false).Orientation(width,height);
            rules.PinPlan=layoutPlan;
            var mainMatrix=layoutPlan==null ? null : mainView?.ModelToViewTransform?.ArrayData as double[];
            if(orthographic==null && mainView!=null && !mainView.IsFlatPatternView() && mainView.ReferencedDocument is IPartDoc &&
                layoutPlan?.Difference(mainMatrix) is string simplifiedDifference)
                findings.Add(page+" · "+simplifiedDifference);
            if(mainView!=null && layoutPlan?.PinReview(mainMatrix) is string pinReview)
                findings.Add(page+" · "+mainView.GetName2()+" · "+pinReview);
            DrawingSheetLayout.CheckFamily(modelViews,outlines,mainView,sheetProperties?.Length>4 && sheetProperties[4]!=0,
                DrawingSheetLayout.ViewBorder(width,height),page,findings);
            var partViews=modelViews.Where(v=>v.ReferencedDocument is not IAssemblyDoc).ToArray();
            if(partViews.Length>0)
                rules.CheckAnnotationStandard(partViews, page, findings, checkExisting,partViews.Length==modelViews.Length?orthographic:null);
            if(checkExisting) rules.ReviewExistingSources(entries.OfType<IView>().ToArray(),page,findings);
            if(primaryRules==null || page==readback.SheetOrder.FirstOrDefault())
            {
                primaryRules=rules;
                firstMain=mainView;
            }
            var beginGraphics=timer.ElapsedMilliseconds;
            annotationMs+=beginGraphics-beginRules;
            graphicsMs+=labelMilliseconds;
            foreach (var view in modelViews)
            foreach (var note in readback.Notes(view))
            {
                if (DrawingDimensionLabel.ReadHoleNote(view,note) is DrawingDimensionLabel hole) labels.Add(hole);
                else if(DrawingAnnotationRules.LinkedChamferText(note.GetText()) &&
                    DrawingDimensionLabel.ReadHoleNote(view,note,true) is DrawingDimensionLabel chamfer &&
                    chamfer.Annotation.GetLeaderCount()>0)
                {
                    if(!rules.VerifiedChamferLeader(view,note,readback))
                        findings.Add(page+" · "+view.GetName2()+" · C11 倒角引线与加工范围未核实，请核对实体及公差。");
                    if(labels.Any(o=>chamfer.ChamferContact(o,
                        outlines.FirstOrDefault(t=>t.View==view).Bounds.Inset(DrawingSheetLayout.ViewBorder(width,height)))))
                        findings.Add(page+" · "+view.GetName2()+" · C06 倒角注释与邻近尺寸或引线净空不足，请复核。");
                    labels.Add(chamfer);
                }
                else if (DrawingDimensionLabel.ReadHoleNote(view,note,ordinary:true) is DrawingDimensionLabel ordinary)
                    labels.Add(ordinary);
            }
            foreach(var outline in outlines)
                if(readback.ViewOnPaper(outline.View) && !DrawingSheetLayout.Isometric(outline.View))
                    DrawingDimensionLabel.ReviewHatchText(outline.View,outline.Bounds,labels,findings);
            var railObstacles=outlines.Select(o=>o.Bounds.Inset(DrawingSheetLayout.ViewBorder(width,height))).ToArray();
            foreach (var current in modelViews.Where(view => !DrawingSheetLayout.Isometric(view)))
                rules.CheckLinearPlacement(current,page,findings,labels,railObstacles);
            rules.ArrangeSectionLabels(modelViews,labels,findings);
            var frame=DrawingSheetLayout.Frame(sheet,sheetNotes,width,height,sheetView,out var reserved,findings);
            // 同一只读快照复用已核实的分栏，不把未拆分逻辑表的总高重复计入每栏。
            foreach(var v in modelViews.Where(v=>!readback.HoleTableAreas.ContainsKey(v) &&
                !readback.LegacyCoordinatePage(v) && v.GetDatumOriginCount()==1 && v.ReferencedDocument is IPartDoc))
            {
                if(!rules.CheckTable(v,findings,output:readback))
                    findings.Add(page+" · "+v.GetName2()+" · PG09 孔表未通过实体、规格、字高或坐标核对。");
            }
            var tableBoxes=modelViews.Where(readback.HoleTableAreas.ContainsKey).SelectMany(v=>readback.HoleTableAreas[v]).ToArray();
            if(tableBoxes.Length!=0)
            {
                var occupied=outlines.Select(o=>DrawingSheetLayout.Isometric(o.View)?
                    DrawingSheetLayout.ReferenceBounds(o.View,DrawingSheetLayout.ViewBorder(width,height)):o.Bounds)
                    .Concat(labels.Select(l=>l.Envelope)).Append(title);
                DrawingDimensioner.CheckTableClearance(readback,modelViews,frame.Inset(DrawingAnnotationRules.CoordinateGap),occupied,findings);
                reserved=reserved.Concat(tableBoxes).Distinct().ToArray();
            }
            foreach(var l in labels.Where(l=>frame.Valid && !frame.Contains(l.Envelope,DrawingAnnotationRules.ContactTolerance)))
            {
                var b=l.Envelope;
                var edge=b.Left<frame.Left?"左":b.Right>frame.Right?"右":b.Bottom<frame.Bottom?"下":"上";
                findings.Add(page+" · "+l.View.GetName2()+" · BL41 「"+l.Text+"」进入图框"+edge+"侧安全区，请复核文字、公差和引线。");
            }
            DrawingSheetLayout.AuditLayout(outlines,mainView,labels,DrawingSheetLayout.ViewBorder(width,height),
                frame,title,layoutPlan,page,findings,rules,reserved,automaticScale);
            CheckReferences(modelViews,mainView,outlines,labels,width,height,title,frame,reserved,layoutPlan,page,findings,(IModelDoc2)drawing,mainMatrix);
            DrawingDimensionLabel.Check(labels, outlines, new DrawingBounds(0, 0, width, height), title,
                DrawingSheetLayout.ViewBorder(width, height), page, findings,rules.LeaderStep,checkExisting);
            graphicsMs+=timer.ElapsedMilliseconds-beginGraphics;
            if (orthographic != null)
            {
                var primary=orthographic.Front;
                if(primary.ReferencedDocument is IModelDoc2 sourceModel && !primary.IsFlatPatternView() &&
                    layoutPlan is { } choice)
                {
                    if(choice.Difference(primary.ModelToViewTransform?.ArrayData as double[]) is string difference)
                        findings.Add(page+" · "+difference);
                    foreach(var end in new[]{orthographic.Top,orthographic.Side})
                    {
                        int face=DrawingAnnotationRules.ViewAxis(end.ModelToViewTransform?.ArrayData as double[],2);
                        if(choice.EndMismatch(face) && !modelViews.Any(v=>v!=end &&
                            DrawingAnnotationRules.ViewAxis(v.ModelToViewTransform?.ArrayData as double[],2)==-face))
                            findings.Add(page+" · K06 "+end.GetName2()+" 可从沉孔正面表达，请核对孔口关联、深度与反面标记。");
                    }
                }
                if(!StandardProjection(orthographic,sheetProperties==null || sheetProperties.Length<=4 || sheetProperties[4]!=0))
                    findings.Add(page+" · C38 请核对主视图、左视图、俯视图的实际方向及投影位置。反向独有信息可用剖视或补充投影表达。");
                if(!AlignedProjection(primary,orthographic.Top,false) || !AlignedProjection(primary,orthographic.Side,true))
                    findings.Add(page+" · "+DrawingAnnotationRules.MainProjectionRule);
                PluginDiagnosticLog.Record("工程图跨视图复核",page+" · 开始");
                rules.CheckRepeatedProjection(orthographic,modelViews,findings,false);
                PluginDiagnosticLog.Record("工程图跨视图复核",page+" · 完成");
                var front = outlines.FirstOrDefault(item => ReferenceEquals(item.View, orthographic.Front)).Bounds;
                var side = outlines.FirstOrDefault(item => ReferenceEquals(item.View, orthographic.Side)).Bounds;
                var top = outlines.FirstOrDefault(item => ReferenceEquals(item.View, orthographic.Top)).Bounds;
                double Area(DrawingBounds box,IView v)
                {
                    var actual=box.Inset(DrawingSheetLayout.ViewBorder(width,height));
                    return DrawingAnnotationRules.ProjectionArea(actual.Width,actual.Height,v.ScaleDecimal);
                }
                var primaryArea=Area(front,orthographic.Front);
                // M01 已有模型选向时以真实包络与候选比较为准。图面范围只在模型证据缺失时辅助提示。
                var maximum=Math.Max(Area(side,orthographic.Side),Area(top,orthographic.Top));
                if(layoutPlan==null && primary.ReferencedDocument is IPartDoc && primaryArea>0 && maximum>0 &&
                    !DrawingAnnotationRules.MainAreaEligible(primaryArea,maximum))
                    findings.Add(page+" · "+DrawingAnnotationRules.MainAreaFinding);
            }
            if (pages.Length == 1 && modelViews.Length > 0 && dimensionCount == 0)
                findings.Add(page + " · 未检测到尺寸标注，请补充必要的加工尺寸。");
            CheckAnnotations(sheetView, page + " · 图页", findings, readback);
        }
        var beginArrows=timer.ElapsedMilliseconds;
        // 先读完剖切和实际孔壁，再汇总必标项。剖视已表达的孔不能先按缺项记入清单。
        production.FinishPageEvidence(findings);
        production.CheckSectionArrows(findings);
        using(var wizardReads=new DrawingDimensioner.HoleDefinitions())
        {
            production.FinishMachiningCheck("工程图", findings);
            primaryRules?.CheckDocumentCoverage(firstMain,findings);
        }
        PluginDiagnosticLog.Record("工程图自检分段","视图和属性 "+(beginArrows-annotationMs-graphicsMs)+
            " 毫秒 · 标注及特征 "+annotationMs+" 毫秒 · 排版核对 "+graphicsMs+
            " 毫秒 · 剖切和汇总 "+(timer.ElapsedMilliseconds-beginArrows)+" 毫秒");
        var rendering=timer.ElapsedMilliseconds;
        readback.RenderedText.Review(app,drawing,readback,findings,stop,!checkExisting);
        PluginDiagnosticLog.Record("工程图自检分段","图面字形 "+(timer.ElapsedMilliseconds-rendering)+" 毫秒，总计 "+timer.ElapsedMilliseconds+" 毫秒");
        readback.ReportUnresolved(findings);
        return findings.Distinct().ToList();
    }

    private static void CheckAnnotations(IView view, string label, List<string> findings, DrawingReadback readback)
    {
        void Check(IAnnotation annotation)
        {
            if (readback.Dangling(annotation)) findings.Add(label + " · 注解或尺寸失联（" + annotation.GetName() + "）。");
        }
        if (view.GetAnnotations() is object[] all && all.Length > 0 && all.All(a => a is IAnnotation))
            foreach (var annotation in all) Check((IAnnotation)annotation);
        else
            for (var annotation = view.GetFirstAnnotation3(); annotation != null; annotation = annotation.GetNext3())
                Check(annotation);
    }
}
