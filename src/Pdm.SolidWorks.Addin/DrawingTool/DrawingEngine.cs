using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingEngine
{
    private const double SheetTolerance = 0.0005;
    private static readonly Regex LinkedProperty = new Regex(@"\$(?:PRP|PRPSHEET|PRPVIEW):""([^""]+)""", RegexOptions.IgnoreCase);
    private static readonly string[] IsometricNames = { "*等轴测", "*等軸測", "*Isometric" };
    private readonly ISldWorks app;
    private readonly DrawingNativeDocuments documents;

    internal DrawingEngine(ISldWorks application, DrawingNativeDocuments documents)
    {
        app = application;
        this.documents = documents;
    }

    internal static string ReadSystemTemplate(ISldWorks app) =>
        app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateDrawing);

    private const int StandardPreference = (int)swUserPreferenceIntegerValue_e.swDetailingDimensionStandard;
    private const int StandardOption = (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified;

    // 只操作本轮新建的文档。切换总体标准会重置细项格式，必须早于建视图、导入和补标。
    private static void ApplyDraftingStandard(IModelDoc2 document, string file, bool annotationsEnabled, List<string> findings)
    {
        var extension = document.Extension;
        if (!DrawingAnnotationRules.UseDefaultGb(file))
        {
            if (!extension.LoadDraftingStandard(file))
                throw new DrawingToolException("无法应用所选制图标准，请核对 .sldstd 文件。");
            return;
        }

        const int gb = (int)swDetailingStandard_e.swDetailingStandardGB;
        const int zeros = (int)swUserPreferenceIntegerValue_e.swDetailingDimTrailingZero;
        const int leader = (int)swUserPreferenceIntegerValue_e.swDetailingChamferDimLeaderStyle;
        const int chamfer = (int)swUserPreferenceOption_e.swDetailingChamferDimension;
        var switchStandard = extension.GetUserPreferenceInteger(StandardPreference, StandardOption) != gb;
        var style = DrawingAnnotationRules.ApplyGbAnnotationStyle(file, annotationsEnabled);
        var originalZeros = switchStandard && style
            ? (swDetailingDimTrailingZero_e)extension.GetUserPreferenceInteger(zeros, StandardOption)
            : swDetailingDimTrailingZero_e.swDimShowTrailingZeroes;
        if (switchStandard && !extension.SetUserPreferenceInteger(StandardPreference, StandardOption, gb))
            throw new DrawingToolException("新图无法应用 GB 制图标准，请核对工程图模板。");

        if (style)
        {
            // 旧版智能模式在新版本中只可读取。使用文档显示选项，避免逐个尺寸改写精度。
            if (originalZeros == swDetailingDimTrailingZero_e.swDimSmartTrailingZeroes ||
                originalZeros == swDetailingDimTrailingZero_e.swDimRemoveTrailingZeroes)
                ApplyStyle(zeros, StandardOption, (int)swDetailingDimTrailingZero_e.swDimRemoveTrailingZeroes, "尺寸尾零");
            if (extension.GetUserPreferenceInteger(leader, chamfer) ==
                (int)swDetailingChamferDimLeaderStyle_e.swDetailChamferDimLeaderAlongEdge)
                ApplyStyle(leader, chamfer, (int)swDetailingChamferDimLeaderStyle_e.swDetailChamferDimLeaderHorizAbove, "倒角引线");
        }

        if (extension.GetUserPreferenceInteger(StandardPreference, StandardOption) != gb)
            throw new DrawingToolException("新图的总体制图标准未保持为 GB，请核对工程图模板。");

        void ApplyStyle(int key, int option, int value, string label)
        {
            if (!extension.SetUserPreferenceInteger(key, option, value) ||
                extension.GetUserPreferenceInteger(key, option) != value)
                findings.Add("已应用 GB，请核对" + label + "的显示格式。");
        }
    }

    private static void CheckDraftingStandard(IModelDoc2 document, string standardFile, List<string> findings)
    {
        if (!DrawingAnnotationRules.UseDefaultGb(standardFile)) return;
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

    internal DrawingToolModel Inspect(string source)
    {
        var path = Path.GetFullPath(source);
        var type = DrawingToolProtocol.IsAssembly(path) ? swDocumentTypes_e.swDocASSEMBLY : swDocumentTypes_e.swDocPART;
        if (!DrawingToolProtocol.IsAssembly(path) && !DrawingToolProtocol.IsPart(path))
            throw new DrawingToolException("请选择原生 SOLIDWORKS 零件或装配体。");
        return InspectModel(documents.Open(path, type, string.Empty));
    }

    internal static DrawingToolModel InspectModel(IModelDoc2 model)
    {
        var path = model?.GetPathName();
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            throw new DrawingToolException("请先打开已保存的零件或装配体，也可添加本地文件。");
        if (!DrawingToolProtocol.IsPart(path) && !DrawingToolProtocol.IsAssembly(path))
            throw new DrawingToolException("请切换到要出图的零件或装配体，再读取当前设计树。");
        var active = model.ConfigurationManager.ActiveConfiguration;
        var result = new DrawingToolModel { Path = path, Configuration = active?.Name };
        if (DrawingToolProtocol.IsPart(path)) result.Classification = ReadClassification(model, path, active?.Name);
        else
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
            if (component.IsVirtual || string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || native == null && !File.Exists(path))
            {
                children.Add(new DrawingToolModel { Path = string.IsNullOrWhiteSpace(path) ? component.Name2 : path, Configuration = config,
                    Warning = "引用文件未找到或属于虚拟零件，已跳过。" });
                continue;
            }
            if (!DrawingToolProtocol.IsAssembly(path) && !DrawingToolProtocol.IsPart(path)) continue;
            var key = OccurrenceKey(path, config);
            if (!siblings.Add(key) || !chain.Add(key)) continue;
            try
            {
                var item = new DrawingToolModel { Path = path, Configuration = config };
                if (DrawingToolProtocol.IsAssembly(path))
                {
                    item.Children = ReadChildren(component, chain, classifications);
                    if (item.Children.Length == 0) item.Warning = "此子装配未读取到可出图零件。";
                }
                else if (native != null)
                {
                    if (!classifications.TryGetValue(key, out var classification))
                        classifications.Add(key, classification = ReadClassification(native, path, config));
                    item.Classification = classification;
                }
                children.Add(item);
            }
            finally { chain.Remove(key); }
        }
        return children.ToArray();
    }

    private static DrawingPartClassification ReadClassification(IModelDoc2 model, string path, string configuration)
    {
        try
        {
            return PdmAddin.ReadCachedDrawingClassification(model, configuration) switch
            {
                "标准件" => DrawingPartClassification.Standard,
                "非标件" => DrawingPartClassification.NonStandard,
                "" => DrawingPartClassification.Unclassified,
                _ => DrawingPartClassification.Other
            };
        }
        catch (Exception error)
        {
            PluginDiagnosticLog.Record("出图分类 " + path, error.ToString());
            return DrawingPartClassification.Unclassified;
        }
    }

    private static string OccurrenceKey(string path, string config) => path + "\0" + config;

    internal DrawingToolEvent Generate(DrawingToolInput input, DrawingToolOptions options, string outputDirectory)
    {
        var draft=TryDraft(input,options,outputDirectory,true);
        if(draft!=null) return draft;
        // 仅孔表内容不一致才可能返回空。此时临时稿已关闭，未提交。其他错误与原生异常照常上报。
        if(documents.CloseFailed) throw new DrawingSessionException("原生孔表未通过核对，临时工程图未正常释放，请先检查当前窗口。");
        PluginDiagnosticLog.Record("工程图孔表","孔号或有符号坐标不完整，重新按实体基准定位。");
        using var retry=new DrawingNativeDocuments(app);
        return new DrawingEngine(app,retry).TryDraft(input,options,outputDirectory,false)
            ?? throw new DrawingToolException("孔表和同基准定位均未能通过核对，请检查源图。");
    }

    private DrawingToolEvent TryDraft(DrawingToolInput input, DrawingToolOptions options, string outputDirectory,bool allowTable)
    {
        var source = Path.GetFullPath(input.Path);
        if (!DrawingToolProtocol.IsPart(source)) throw new DrawingToolException("本批仅从原生零件创建工程图。");
        var preferred = Path.Combine(outputDirectory, Path.ChangeExtension(Path.GetFileName(source), ".SLDDRW"));
        if (options.SkipSameName && File.Exists(preferred)) return Skipped();

        var elapsed = Stopwatch.StartNew();
        var model = documents.Open(source, swDocumentTypes_e.swDocPART, input.Configuration);
        var originalModel = documents.WasOpen(model);
        if (originalModel && model.GetSaveFlag())
            throw new DrawingToolException("此零件有未保存修改，请在 SOLIDWORKS 保存源模型后再出图。");
        var config = input.Configuration;
        if (string.IsNullOrWhiteSpace(config)) config = model.ConfigurationManager.ActiveConfiguration?.Name;
        if (string.IsNullOrWhiteSpace(config) || model.GetConfigurationByName(config) == null)
            throw new DrawingToolException("找不到指定模型配置，请重新读取设计树并选择配置。");
        documents.RequireSafeCleanup();
        var modelReady = elapsed.ElapsedMilliseconds;
        var document = app.NewDocument(options.Template, 0, 0, 0) as IModelDoc2;
        documents.TrackCreated(document);
        if (!(document is IDrawingDoc drawing)) throw new DrawingToolException("无法从指定模板新建工程图。");
        var omissions = new List<string>();
        ApplyDraftingStandard(document, options.DraftingStandard, options.AnnotationsEnabled, omissions);
        var sheet = drawing.GetCurrentSheet() as ISheet;
        if (sheet == null) throw new DrawingToolException("模板没有可用的图页。");
        var templateReady = elapsed.ElapsedMilliseconds;
        var properties = sheet.GetProperties2() as double[];
        var templateFirstAngle = properties == null || properties.Length <= 4 || properties[4] != 0;
        var firstAngle = options.Projection != "第三角" && (options.Projection == "第一角" || templateFirstAngle);
        var differentProjection = options.Projection != "模板" && firstAngle != templateFirstAngle;
        var freshProjection=options.AutoLayout && !Views(drawing).Any();
        if (!freshProjection || differentProjection ||
            !TryPlateProjection(drawing,model,source,config,firstAngle))
            CreateModelViews(drawing, source, firstAngle, differentProjection,model,config);
        double width = 0, height = 0;
        sheet.GetSize(ref width, ref height);
        var newIso=options.Isometric && !CurrentViews(drawing).Any(DrawingSheetLayout.Isometric);
        if (newIso)
        {
            var nativeNames = model.GetModelViewNames() as string[] ?? Array.Empty<string>();
            var names = IsometricNames.OrderByDescending(name => nativeNames.Contains(name, StringComparer.OrdinalIgnoreCase));
            if (!names.Any(name => drawing.CreateDrawViewFromModelView3(source, name, width * 0.77, height * 0.66, 0) != null))
                omissions.Add("未生成轴测图，请在工程图中核对模型视图。");
        }

        foreach (var view in Views(drawing))
            if (SamePath(Reference(view), source) && !string.Equals(view.ReferencedConfiguration, config, StringComparison.OrdinalIgnoreCase))
                view.ReferencedConfiguration = config;
        var projectionsReady = elapsed.ElapsedMilliseconds;
        var fitScale = DrawingAnnotationRules.IsAutomaticScale(options.Scale);
        DrawingSheetLayout.SetExplicitScale(sheet, options.Scale);
        foreach (var view in CurrentViews(drawing).Where(DrawingSheetLayout.RequiresScale)) DrawingSheetLayout.LinkScale(view);
        document.ForceRebuild3(false);

        var viewsReady = elapsed.ElapsedMilliseconds;
        var stageTime = Stopwatch.StartNew();
        var pageViews = CurrentViews(drawing).ToArray();
        var isometric = pageViews.FirstOrDefault(DrawingSheetLayout.Isometric);
        var orthographic = DrawingOrthographicViews.Identify(pageViews.Where(view => !DrawingSheetLayout.Isometric(view) && !DrawingDimensioner.Auxiliary(view)).ToArray());
        var title = options.AutoLayout || options.AutoDimension
            ? DrawingSheetLayout.ReadTitleBlock(sheet, Notes(drawing.GetFirstView() as IView), width, height)
            : default;
        if (options.AutoLayout)
        {
            var area = DrawingSheetLayout.WorkingArea(width, height, title);
            DrawingSheetLayout.Apply(document, sheet, orthographic, ref isometric, newIso, area, title, width, height, firstAngle, fitScale, omissions);
        }

        var layoutMilliseconds = stageTime.ElapsedMilliseconds;
        stageTime.Restart();
        long arrangeMilliseconds = 0;
        DrawingDimensioner dimensioner = null;
        var canvas = options.AnnotationsEnabled ? document.ActiveView as IModelView : null;
        var redraw = DrawingAnnotationRules.DeferAnnotationDisplay(options.AnnotationsEnabled,canvas?.EnableGraphicsUpdate == true);
        var tree=options.AutoDimension ? document.FeatureManager : null;
        var updating=tree?.EnableFeatureTree==true;
        var interactive=updating && tree.EnableFeatureTreeWindow;
        try
        {
            if (redraw) canvas.EnableGraphicsUpdate = false;
            if (interactive) tree.EnableFeatureTreeWindow=false;
            if (updating) tree.EnableFeatureTree=false;
            if (options.AnnotationsEnabled)
            {
                drawing.InsertModelAnnotations3(0, DrawingAnnotationRules.ModelDimensionMask(
                    (int)swInsertAnnotation_e.swInsertDimensionsMarkedForDrawing,
                    (int)swInsertAnnotation_e.swInsertTolerancedDims, options.AutoDimension),
                    true, true, false, !options.AutoDimension);
                dimensioner = new DrawingDimensioner(document, app.GetMathUtility() as IMathUtility, width, height, title);
            }
            if (options.AutoDimension)
            {
                if(allowTable) dimensioner.PrepareHoleTemplate(app);
                else omissions.Add(DrawingAnnotationRules.TableFallback);
                using var wizardReads=new DrawingDimensioner.HoleDefinitions();
                dimensioner.Supplement(orthographic, omissions, fitScale,
                    options.AutoLayout && newIso ? isometric : null);
                var arrangeStart = stageTime.ElapsedMilliseconds;
                if(freshProjection) dimensioner.CheckRepeatedProjection(orthographic,CurrentViews(drawing).ToArray(),omissions,true);
                var visibleViews = CurrentViews(drawing).ToArray();
                if(DrawingAnnotationRules.UseDefaultGb(options.DraftingStandard))
                    dimensioner.PreferOutsideLetters(visibleViews,omissions);
                dimensioner.ApplyDimensionPresentation(visibleViews);
                DrawingSheetLayout.RefreshPlacement(document);
                if(freshProjection)
                    DrawingSheetLayout.SeparateProjections(document,orthographic,visibleViews,title,width,height,firstAngle);
                var layoutLabels=dimensioner.Arrange(visibleViews);
                dimensioner.ReportHiddenSketchDimensions(omissions);
                dimensioner.ArrangeSectionLabels(visibleViews,layoutLabels,omissions);
                dimensioner.CreateHoleTablePage(source,config,omissions);
                arrangeMilliseconds = stageTime.ElapsedMilliseconds-arrangeStart;
            }
            else if (options.AnnotationsEnabled)
            {
                dimensioner.ApplyDimensionPresentation(CurrentViews(drawing), importedOnly: true);
                dimensioner = null;
            }
            document.ForceRebuild3(false);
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
        if (redraw) document.GraphicsRedraw2();
        RequireSource(drawing, source, config);
        var dimensionMilliseconds = stageTime.ElapsedMilliseconds;

        var stage = Path.Combine(outputDirectory, ".UPLM-" + Guid.NewGuid().ToString("N") + ".SLDDRW");
        try
        {
            int errors = 0, warnings = 0;
            var saveStart = elapsed.ElapsedMilliseconds;
            if (!document.Extension.SaveAs(stage, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref errors, ref warnings) || errors != 0 ||
                !File.Exists(stage) || new FileInfo(stage).Length == 0)
                throw new DrawingToolException("工程图保存失败，请检查输出目录写入权限。");
            var fileSaved = elapsed.ElapsedMilliseconds;
            documents.Close(document);
            var draftClosed = elapsed.ElapsedMilliseconds;
            var savedDocument = documents.Open(stage, swDocumentTypes_e.swDocDRAWING, string.Empty);
            var saved = savedDocument as IDrawingDoc;
            if (saved == null) throw new DrawingToolException("已生成文件无法作为工程图重新打开。");
            var fileReopened = elapsed.ElapsedMilliseconds;
            var verifyStart = stageTime.ElapsedMilliseconds;
            var findings = omissions;
            long auditMilliseconds = 0, verificationMilliseconds = 0;
            // 视图、标注和尺寸 COM 子对象不得跨越显示/隐藏或激活原总装的边界。
            var tableValid=true;
            void VerifySaved()
            {
                var readback = new DrawingReadback(saved);
                RequireSource(saved,source,config,readback);
                tableValid=dimensioner?.VerifySavedTable(readback,findings) ?? true;
                if(!tableValid) return;
                // 复用关联核对时已打开的草稿，核对保存后的总体标准。可选的标注与排版自检仍由方案控制。
                CheckDraftingStandard(savedDocument, options.DraftingStandard, findings);
                HashSet<IView> openingViews = null;
                if (options.CheckAfter && dimensioner != null)
                {
                    dimensioner.VerifyCylinderAxes(readback,omissions);
                    dimensioner.VerifyLinkedChamfers(readback,omissions);
                    dimensioner.VerifyHoleNotes(readback,omissions);
                    dimensioner.VerifyDetails(readback,omissions);
                    dimensioner.VerifyPartialSections(readback,omissions);
                    dimensioner.VerifySectionSizes(readback,omissions);
                    dimensioner.VerifyOrdinateAxes(readback,omissions);
                    openingViews = dimensioner.VerifyOpeningViews(readback,omissions);
                }
                verificationMilliseconds = stageTime.ElapsedMilliseconds-verifyStart;
                if (options.CheckAfter)
                {
                    stageTime.Restart();
                    findings.AddRange(ReadFindings(saved, Path.GetDirectoryName(stage),openingViews: openingViews, readback: readback));
                    auditMilliseconds = stageTime.ElapsedMilliseconds;
                }
            }
            if (options.CheckAfter) documents.ReadGraphics(saved,VerifySaved);
            else VerifySaved();
            if(!tableValid) return null;
            if (warnings != 0) findings.Add("SOLIDWORKS 保存返回提醒（" + warnings + "），请打开草稿核对。");
            var checksFinished = elapsed.ElapsedMilliseconds;
            documents.Close(savedDocument);
            documents.Restore();
            var inputsReleased = elapsed.ElapsedMilliseconds;
            var output = DrawingToolProtocol.CommitDrawing(stage, preferred, options.SkipSameName);
            if (output == null) return Skipped();
            var published = new FileInfo(output);
            if (!published.Exists || published.Length == 0)
                throw new DrawingToolException("无法确认草稿文件已写入输出目录，请检查目录后重试。");
            PluginDiagnosticLog.Record("工程图全阶段耗时", Path.GetFileName(output)
                + " · 源模型 " + modelReady + " 毫秒 · 模板 " + (templateReady-modelReady)
                + " 毫秒 · 创建投影 " + (projectionsReady-templateReady) + " 毫秒 · 投影比例和重建 " + (viewsReady-projectionsReady)
                + " 毫秒 · 保存临时稿 " + (fileSaved-saveStart) + " 毫秒 · 关闭临时稿 " + (draftClosed-fileSaved)
                + " 毫秒 · 打开临时稿 " + (fileReopened-draftClosed) + " 毫秒 · 打开后处理 " + (checksFinished-fileReopened)
                + " 毫秒 · 恢复原窗口 " + (inputsReleased-checksFinished) + " 毫秒 · 提交文件 " + (elapsed.ElapsedMilliseconds-inputsReleased) + " 毫秒");
            PluginDiagnosticLog.Record("工程图分项耗时",Path.GetFileName(output)
                + " · 补视图 "+(dimensioner?.OpeningMilliseconds ?? 0)+" 毫秒 · 标注整理 "+arrangeMilliseconds
                +" 毫秒 · 复开关联核对 "+verificationMilliseconds+" 毫秒");
            PluginDiagnosticLog.Record("工程图质量耗时", Path.GetFileName(output)
                + " · 排版 " + layoutMilliseconds + " 毫秒 · 标注 " + dimensionMilliseconds + " 毫秒 · 自检 " + auditMilliseconds + " 毫秒");
            return new DrawingToolEvent
            {
                Kind = "item", Status = findings.Count == 0 ? "success" : "warning", Output = output, Findings = findings.Distinct().ToArray(),
                Message = string.Equals(output, preferred, StringComparison.OrdinalIgnoreCase) ? "工程图草稿已生成。" : "保留同名原图，已另存新文件。"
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

    internal DrawingToolEvent Check(string path)
    {
        if (!DrawingToolProtocol.IsDrawing(path)) throw new DrawingToolException("请选择原生 .SLDDRW 工程图。");
        var source = Path.GetFullPath(path);
        var timer = Stopwatch.StartNew();
        var drawing = documents.Open(source, swDocumentTypes_e.swDocDRAWING, string.Empty) as IDrawingDoc;
        if (drawing == null) throw new DrawingToolException("未能以工程图方式打开文件。");
        var opened = timer.ElapsedMilliseconds;
        List<string> findings = null;
        documents.ReadGraphics(drawing,()=>findings=ReadFindings(drawing, Path.GetDirectoryName(source),checkExisting:true));
        PluginDiagnosticLog.Record("工程图只读耗时",Path.GetFileName(source)+" · 打开 "+opened+
            " 毫秒 · 规则核对 "+(timer.ElapsedMilliseconds-opened)+" 毫秒");
        return new DrawingToolEvent { Kind = "item", Status = findings.Count == 0 ? "success" : "warning",
            Output = source, Message = "图纸自检已完成。", Findings = findings.ToArray() };
    }

    private static DrawingToolEvent Skipped() => new DrawingToolEvent
        { Kind = "item", Status = "skipped", Message = "同名工程图已存在，按本次设置跳过。" };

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

    private static void CreateModelViews(IDrawingDoc drawing, string source, bool firstAngle, bool differentProjection,IModelDoc2 model,string config)
    {
        var templateViews = Views(drawing).ToArray();
        if (templateViews.Length > 0)
        {
            drawing.InsertModelInPredefinedView(source);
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

        if (firstAngle ? drawing.Create1stAngleViews2(source) : drawing.Create3rdAngleViews2(source)) return;
        var remaining=Views(drawing).Count();
        PluginDiagnosticLog.Record("工程图投影","标准投影失败，预定义 "+templateViews.Length+"，现有视图 "+remaining);
        if (!DrawingAnnotationRules.RetryProjection(templateViews.Length==0,!differentProjection,remaining==0) ||
            !TryPlateProjection(drawing,model,source,config,firstAngle,standardFront:true))
            throw new DrawingToolException("模板未生成模型视图，SOLIDWORKS 补建三视图失败，请核对模板和模型。");
    }

    private static void RequireSource(IDrawingDoc drawing, string path, string configuration, DrawingReadback readback = null)
    {
        var references = (readback?.Views ?? Views(drawing)).Select(view => (View: view, Path: Reference(view)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Path)).ToArray();
        if (references.Length == 0)
            throw new DrawingToolException("工程图未包含模型视图，无法输出草稿。");
        foreach (var item in references)
        {
            if (!SamePath(item.Path, path))
                throw new DrawingToolException("工程图视图「" + item.View.GetName2() + "」的模型路径与所选零件不一致。");
            var actualConfiguration = item.View.ReferencedConfiguration;
            if (!string.Equals(actualConfiguration, configuration, StringComparison.OrdinalIgnoreCase))
                throw new DrawingToolException("工程图视图「" + item.View.GetName2() + "」的配置为「" + actualConfiguration
                    + "」，预期为「" + configuration + "」。");
        }
    }

    private List<string> ReadFindings(IDrawingDoc drawing, string directory, bool checkExisting = false,
        HashSet<IView> openingViews = null, DrawingReadback readback = null)
    {
        var findings = new List<string>();
        if (checkExisting) CheckDraftingStandard((IModelDoc2)drawing, null, findings);
        readback ??= new DrawingReadback(drawing);
        var pages = readback.Pages;
        var timer = Stopwatch.StartNew();
        long annotationMs=0,graphicsMs=0;
        var math = app.GetMathUtility() as IMathUtility;
        var production = new DrawingDimensioner((IModelDoc2)drawing, math, 0, 0, default, readback);
        if (pages.Length == 0) findings.Add("未读取到图页，请打开原生图纸核对。");
        foreach (var entries in pages)
        {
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
            var rules = new DrawingDimensioner((IModelDoc2)drawing, math, width, height, title, readback);
            rules.RegisterOpeningViews(openingViews);
            var hasOpening=modelViews.Any(DrawingDimensioner.Auxiliary);
            foreach (var current in modelViews)
            {
                var viewLabel = page + " · " + current.GetName2();
                if(hasOpening && DrawingDimensioner.Auxiliary(current) &&
                    current.ScaleDecimal<sheetRatio*DrawingAnnotationRules.MinimumOpeningRatio-1e-9)
                    findings.Add(viewLabel+" · "+DrawingAnnotationRules.TinyOpening);
                if (sheetRatio > 0 && DrawingSheetLayout.RequiresScale(current) &&
                    !DrawingAnnotationRules.ReducedIsometric(DrawingSheetLayout.Isometric(current),current.ScaleDecimal,sheetRatio) &&
                    !DrawingAnnotationRules.ScaleLinked(DrawingSheetLayout.HasLinkedScale(current),current.ScaleDecimal,sheetRatio))
                    findings.Add(viewLabel + " · " + DrawingAnnotationRules.ScaleLinkFinding);
                var reference = Reference(current);
                if (string.IsNullOrWhiteSpace(reference) ||
                    !File.Exists(Path.IsPathRooted(reference) ? reference : Path.Combine(directory, reference)))
                    findings.Add(viewLabel + " · 模型引用缺失。");
                else if (current.ReferencedDocument is IModelDoc2 model &&
                    !string.IsNullOrWhiteSpace(current.ReferencedConfiguration) && model.GetConfigurationByName(current.ReferencedConfiguration) == null)
                    findings.Add(viewLabel + " · 引用配置不存在。");
                var bounds = DrawingBounds.Projection(current,DrawingSheetLayout.ViewBorder(width,height));
                if (bounds.Valid)
                {
                    if (width > 0 && height > 0 && !new DrawingBounds(0, 0, width, height).Contains(bounds, SheetTolerance))
                        findings.Add(viewLabel + " · 视图或其标注超出图页。");
                    if (title.Valid && bounds.Intersects(title, SheetTolerance))
                        findings.Add(viewLabel + " · 视图或其标注进入标题栏区域。");
                    foreach (var other in outlines)
                        if (bounds.Intersects(other.Bounds, DrawingAnnotationRules.ViewOverlapTolerance))
                            findings.Add(viewLabel + " · 与「" + other.View.GetName2() + "」的视图范围或标注重叠。");
                    outlines.Add((current, bounds));
                }
                if(page==DrawingAnnotationRules.HoleSheetName && modelViews.Length==1 && current.GetDatumOriginCount()>0)
                {
                    if(!ReferenceEquals(current,readback.VerifiedCoordinates) && !rules.CheckTable(current,findings))
                        findings.Add("孔位坐标 · 孔号或坐标与附页孔口不符，请重新核对孔表。");
                    readback.VerifiedCoordinates=current;
                    continue;
                }
                var visibleDimensions = new List<(IDisplayDimension Dimension, IAnnotation Annotation)>();
                foreach (var dimension in readback.Dimensions(current))
                {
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
                rules.RegisterDimensions(current,visibleDimensions.Select(item => item.Dimension));
                production.CollectPageEvidence(current,page,visibleDimensions,findings);
                production.CheckProductionView(current, readback.Notes(current), visibleDimensions, viewLabel, findings);
                CheckAnnotations(current, viewLabel, findings, readback);
            }
            if(modelViews.Length==1 && ReferenceEquals(modelViews[0],readback.VerifiedCoordinates)) continue;
            if (checkExisting) DrawingAssemblyAudit.Check(entries.OfType<IView>().ToArray(), page, width, height, findings);
            var beginRules=timer.ElapsedMilliseconds;
            var orthographic = DrawingOrthographicViews.Identify(modelViews.Where(view => !DrawingSheetLayout.Isometric(view) && !DrawingDimensioner.Auxiliary(view) &&
                view.Type!=(int)swDrawingViewTypes_e.swDrawingSectionView && view.Type!=(int)swDrawingViewTypes_e.swDrawingDetailView).ToArray());
            rules.CheckAnnotationStandard(modelViews, page, findings, checkExisting,orthographic);
            var beginGraphics=timer.ElapsedMilliseconds;
            annotationMs+=beginGraphics-beginRules;
            graphicsMs+=labelMilliseconds;
            foreach (var current in modelViews.Where(view => !DrawingSheetLayout.Isometric(view)))
                rules.CheckLinearPlacement(current,page,findings);
            foreach (var view in modelViews)
            foreach (var note in readback.Notes(view))
                if (DrawingDimensionLabel.ReadHoleNote(view,note) is DrawingDimensionLabel hole) labels.Add(hole);
            rules.ArrangeSectionLabels(modelViews,labels,findings);
            DrawingDimensionLabel.Check(labels, outlines, new DrawingBounds(0, 0, width, height), title,
                DrawingSheetLayout.ViewBorder(width, height), page, findings);
            graphicsMs+=timer.ElapsedMilliseconds-beginGraphics;
            if (orthographic != null)
            {
                rules.CheckRepeatedProjection(orthographic,modelViews,findings,false);
                var front = outlines.FirstOrDefault(item => ReferenceEquals(item.View, orthographic.Front)).Bounds;
                var side = outlines.FirstOrDefault(item => ReferenceEquals(item.View, orthographic.Side)).Bounds;
                var top = outlines.FirstOrDefault(item => ReferenceEquals(item.View, orthographic.Top)).Bounds;
                double Area(DrawingBounds box,IView v)
                {
                    var actual=box.Inset(DrawingSheetLayout.ViewBorder(width,height));
                    return DrawingAnnotationRules.ProjectionArea(actual.Width,actual.Height,v.ScaleDecimal);
                }
                var margin=2*DrawingSheetLayout.ViewBorder(width,height);
                if(front.Valid && outlines.Any(item=>item.Bounds.Valid && DrawingSheetLayout.Isometric(item.View) &&
                    DrawingAnnotationRules.OversizedIsometric(Math.Max(front.Width,front.Height)-margin,
                        Math.Max(item.Bounds.Width,item.Bounds.Height)-margin)))
                    findings.Add(page+" · "+DrawingAnnotationRules.OversizedReference);
                var primaryArea=Area(front,orthographic.Front);
                if(primaryArea>0 && Math.Max(Area(side,orthographic.Side),Area(top,orthographic.Top))>
                    primaryArea+DrawingAnnotationRules.StationTolerance*Math.Max(front.Width,front.Height)/orthographic.Front.ScaleDecimal)
                    findings.Add(page+" · "+DrawingAnnotationRules.MainAreaFinding);
                if (front.Valid && (side.Valid && front.HorizontalClearance(side) < DrawingSheetLayout.MinimumViewGap - SheetTolerance ||
                    top.Valid && front.VerticalClearance(top) < DrawingSheetLayout.MinimumViewGap - SheetTolerance))
                    findings.Add(page + " · 三视图之间的标注留白不足，请核对比例或图纸幅面。");
            }
            if (pages.Length == 1 && modelViews.Length > 0 && dimensionCount == 0)
                findings.Add(page + " · 未检测到尺寸标注，请补充必要的加工尺寸。");
            CheckAnnotations(sheetView, page + " · 图页", findings, readback);
            foreach (var note in sheetNotes)
            {
                var linked = note.PropertyLinkedText ?? "";
                var matches = LinkedProperty.Matches(linked);
                if (matches.Count == 0) continue;
                var displayed = (note.GetText() ?? "").Trim();
                if (displayed.Length == 0 || displayed == LinkedProperty.Replace(linked, "").Trim() ||
                    displayed.IndexOf("ERROR!", StringComparison.OrdinalIgnoreCase) >= 0)
                    findings.Add(page + " · 图页属性链接无值（" + matches[0].Groups[1].Value + "）。");
            }
        }
        var beginArrows=timer.ElapsedMilliseconds;
        production.FinishPageEvidence(findings);
        production.CheckSectionArrows(findings);
        production.FinishMachiningCheck("工程图", findings);
        PluginDiagnosticLog.Record("工程图自检分段","视图和属性 "+(beginArrows-annotationMs-graphicsMs)+
            " 毫秒 · 标注及特征 "+annotationMs+" 毫秒 · 排版核对 "+graphicsMs+
            " 毫秒 · 剖切和汇总 "+(timer.ElapsedMilliseconds-beginArrows)+" 毫秒");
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
