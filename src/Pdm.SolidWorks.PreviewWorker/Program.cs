using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Upton.Pdm.Domain;
using Upton.Pdm.SolidWorks.Drawing;

namespace Upton.Pdm.SolidWorks.PreviewWorker;

internal static partial class Program
{
    private const int OpenOptionsCommon = (int)swOpenDocOptions_e.swOpenDocOptions_Silent | (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly;
    // 装配体按轻化方式打开：引用件不立即全部载入内存，总装打开时间可大幅下降；需要几何导出时 SolidWorks 会自行载入。
    private const int OpenOptionsLightweight = (int)swOpenDocOptions_e.swOpenDocOptions_LoadLightweight;

    [STAThread]
    private static int Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        var flags = args.Where(argument => argument.StartsWith("--", StringComparison.Ordinal))
            .Select(argument => argument.ToLowerInvariant())
            .ToArray();
        var paths = args.Where(argument => !argument.StartsWith("--", StringComparison.Ordinal)).ToArray();
        var useLightweight = !flags.Contains("--no-lightweight");
        var dedicatedHost = flags.Contains("--dedicated-host");
        if (flags.Contains("--probe-startup"))
        {
            try
            {
                using var probe = new ConversionSession(useLightweight, false);
                probe.CheckStartup();
                Console.Out.WriteLine("专用SolidWorks会话已就绪。");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
        }
        if (flags.Contains("--serve")) return Serve(useLightweight, dedicatedHost);
        if (paths.Length != 2)
        {
            Console.Error.WriteLine("Usage: Upton.Pdm.SolidWorks.PreviewWorker <manifest.json> <result.json> [--no-lightweight] | --serve [--no-lightweight]");
            return 2;
        }

        try
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var manifest = serializer.Deserialize<PreviewWorkerManifest>(File.ReadAllText(paths[0], Encoding.UTF8));
            if (manifest?.Jobs == null || manifest.Jobs.Count == 0)
                throw new InvalidDataException("发布转换清单为空。");
            using (var session = new ConversionSession(useLightweight, dedicatedHost))
            {
                var result = session.Convert(manifest.Jobs);
                File.WriteAllText(paths[1], serializer.Serialize(result), new UTF8Encoding(false));
            }
            return 0;
        }
        catch (Exception exception)
        {
            try
            {
                var serializer = new JavaScriptSerializer();
                File.WriteAllText(paths[1], serializer.Serialize(new PreviewWorkerResult { Success = false, Error = exception.Message }), new UTF8Encoding(false));
            }
            catch
            {
            }
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    /// <summary>
    /// 常驻模式：SolidWorks 只启动一次并跨请求复用（启动一次约十几秒），代理通过标准输入输出逐次下发转换请求。
    /// </summary>
    private static int Serve(bool lightweightAssemblies = true, bool dedicatedHost = false)
    {
        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        var session = new ConversionSession(lightweightAssemblies, dedicatedHost);
        try
        {
            Console.Out.WriteLine("{\"ready\":true}");
            Console.Out.Flush();
            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var request = serializer.Deserialize<ServeRequest>(line);
                PreviewWorkerResult result;
                try
                {
                    if (request == null || string.IsNullOrWhiteSpace(request.Manifest) || string.IsNullOrWhiteSpace(request.Result))
                        throw new InvalidDataException("常驻转换请求字段不完整。");
                    var manifest = serializer.Deserialize<PreviewWorkerManifest>(File.ReadAllText(request.Manifest, Encoding.UTF8));
                    if (manifest?.Jobs == null || manifest.Jobs.Count == 0)
                        throw new InvalidDataException("发布转换清单为空。");
                    result = session.Convert(manifest.Jobs, (stage, completed, total, solidWorksPid, item) => { Console.Out.WriteLine(serializer.Serialize(new { Progress = true, Stage = stage, Completed = completed, Total = total, SolidWorksPid = solidWorksPid, Item = item })); Console.Out.Flush(); });
                }
                catch (Exception exception)
                {
                    // 一次失败可能让 SolidWorks 处于异常状态，直接重启实例，下一次请求会重新创建。
                    result = new PreviewWorkerResult { Success = false, Error = exception.Message };
                    session.Reset();
                    Console.Error.WriteLine(exception.Message);
                }
                if (!string.IsNullOrWhiteSpace(request?.Result))
                    File.WriteAllText(request.Result, serializer.Serialize(result), new UTF8Encoding(false));
                Console.Out.WriteLine(serializer.Serialize(new { result.Success, result.Error }));
                Console.Out.Flush();
            }
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
        finally
        {
            session.Dispose();
        }
    }

    /// <summary>一次转换会话：持有一个 SolidWorks 实例，串行转换清单里所有需要转出的任务。</summary>
    private sealed partial class ConversionSession : IDisposable
    {
        private readonly bool lightweightAssemblies;
        private readonly bool dedicatedHost;
        private ISldWorks application;
        private Process ownedProcess;
        private long ownedStartTicksUtc;
        private OwnedSolidWorksJob ownedJob;

        public ConversionSession(bool lightweightAssemblies) : this(lightweightAssemblies, false) { }
        public ConversionSession(bool lightweightAssemblies, bool dedicatedHost)
        { this.lightweightAssemblies = lightweightAssemblies; this.dedicatedHost = dedicatedHost; }

        public PreviewWorkerResult Convert(IReadOnlyList<PreviewWorkerJob> jobs, Action<string, int, int, int, PreviewWorkerItem> progress = null)
        {
            var total = jobs.Count(job => job.Convert); var completed = 0;
            progress?.Invoke("启动或连接SolidWorks", completed, total, 0, null);
            var items = new List<PreviewWorkerItem>();
            Exception startupFailure = null;
            foreach (var job in jobs)
            {
                // Convert=false 的任务只作为引用文件下发（SolidWorks 解析装配体引用时需要），不需要转出。
                if (!job.Convert) continue;
                // 旧清单可能把正式工程图当成输出。必须在启动、覆盖和失败清理之前拒绝。
                if (string.Equals(Path.GetExtension(job.OutputPath), ".slddrw", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(job.Kind, "Drawing", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(Path.GetExtension(job.OutputPath), ".pdf", StringComparison.OrdinalIgnoreCase)))
                {
                    var rejected = new PreviewWorkerItem
                    {
                        DocumentId = job.DocumentId, FailureKind = "Document",
                        Error = "工程图仅支持转出 PDF，已停止旧版 CAD 加码任务。请重新发起 PDF 转图。"
                    };
                    items.Add(rejected);
                    progress?.Invoke("已跳过旧版工程图任务", ++completed, total, 0, rejected);
                    continue;
                }
                var solidWorksPid = 0;
                // 工程图/装配体会留下已加载的引用模型；下一任务必须使用本次清单中的源文件，避免同名文档冲突。
                try
                {
                    if (startupFailure != null)
                        throw new InvalidOperationException("本批次SolidWorks启动失败，已停止重复启动。请检查转图电脑的启动日志，修复后重新发起。", startupFailure);
                    ISldWorks current;
                    try { current = EnsureApplication(); }
                    catch (Exception exception) { startupFailure = exception; throw; }
                    solidWorksPid = current.GetProcessID();
                    progress?.Invoke("转换文件：" + Path.GetFileName(job.SourcePath), completed, total, solidWorksPid, null);
                    CloseSessionDocuments();
                    var delivery = ConvertOne(current, job, lightweightAssemblies, AssertPrivateApplication);
                    items.Add(new PreviewWorkerItem { DocumentId = job.DocumentId, Success = true, Delivery = delivery });
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"转换文件 {job.SourcePath} 失败：{exception}");
                    try { if (File.Exists(job.OutputPath)) File.Delete(job.OutputPath); } catch (Exception cleanupError) { Console.Error.WriteLine(cleanupError); }
                    items.Add(new PreviewWorkerItem { DocumentId = job.DocumentId, FailureKind = startupFailure == null ? "Document" : "HostStartup", Error = exception is InvalidOperationException
                        ? exception.Message : "SolidWorks转换异常，请在转图电脑打开该文件检查引用和弹窗后，单独重试；详细原因已记录到诊断日志。" });
                    Reset();
                    solidWorksPid = 0;
                }
                progress?.Invoke("已处理文件：" + Path.GetFileName(job.SourcePath), ++completed, total, solidWorksPid, items[items.Count - 1]);
            }
            try { if (application != null) CloseSessionDocuments(); } catch (Exception error) { Console.Error.WriteLine(error); }
            var failed = items.Count(item => !item.Success);
            return new PreviewWorkerResult { Success = failed == 0, Items = items, AssemblyPreviewVersion = 1,
                Error = failed == 0 ? null : $"{failed}项图档转换失败，其余{items.Count - failed}项已完成，可单独重试失败项。" };
        }

        public void CheckStartup() => EnsureApplication();

        private ISldWorks EnsureApplication()
        {
            if (application == null)
            {
                StartPrivateApplication();
                AssertPrivateApplication();
                application.CommandInProgress = true;
            }
            AssertPrivateApplication();
            return application;
        }

        private void AssertPrivateApplication()
        {
            if (application == null || ownedProcess == null || ownedProcess.HasExited
                || ownedProcess.StartTime.ToUniversalTime().Ticks != ownedStartTicksUtc
                || application.GetProcessID() != ownedProcess.Id || application.UserControl || application.Visible)
            {
                // A user may take control of the new instance. Do not terminate it on worker exit.
                ownedJob?.PreserveProcess();
                throw new InvalidOperationException("后台转图的进程归属已变化，已停止操作并保留当前SolidWorks窗口及文件。");
            }
        }

        private void CloseSessionDocuments()
        {
            AssertPrivateApplication();
            application.CloseAllDocuments(true);
        }

        public void Reset()
        {
            if (application != null)
            {
                try
                {
                    AssertPrivateApplication();
                    application.CommandInProgress = false;
                    AssertPrivateApplication();
                    application.ExitApp();
                }
                catch (Exception error) { ownedJob?.PreserveProcess(); Console.Error.WriteLine("未关闭未经核对的SolidWorks会话：" + error); }
                try { if (Marshal.IsComObject(application)) Marshal.FinalReleaseComObject(application); } catch { }
            }
            application = null;
            ownedJob?.Dispose();
            ownedJob = null;
            ownedProcess?.Dispose();
            ownedProcess = null;
            ownedStartTicksUtc = 0;
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        public void Dispose() => Reset();
    }

    private static DrawingDeliveryEvidence ConvertOne(ISldWorks application, PreviewWorkerJob job, bool lightweightAssemblies, Action verifyApplication)
    {
        if (job == null || string.IsNullOrWhiteSpace(job.SourcePath) || string.IsNullOrWhiteSpace(job.OutputPath))
            throw new InvalidDataException("发布转换任务字段不完整。");
        if (!File.Exists(job.SourcePath)) throw new FileNotFoundException("发布源文件不存在。", job.SourcePath);
        verifyApplication();
        var documentType = DocumentType(job.Kind);
        Directory.CreateDirectory(Path.GetDirectoryName(job.OutputPath));
        if (File.Exists(job.OutputPath)) File.Delete(job.OutputPath);

        var isDrawing = documentType == (int)swDocumentTypes_e.swDocDRAWING;
        var sourceHash = isDrawing ? DeliveryFileHash(job.SourcePath) : "";
        var openErrors = 0;
        var openWarnings = 0;
        IModelDoc2 document = null;
        try
        {
            if (job.AssemblyPreview)
            {
                if (documentType != (int)swDocumentTypes_e.swDocASSEMBLY
                    || !string.Equals(Path.GetExtension(job.OutputPath), ".easm", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("最新装配预览任务的来源或输出格式不正确。");
                PrepareAssemblyPreviewReferences(application, Path.GetDirectoryName(job.SourcePath));
            }
            var openOptions = OpenOptionsCommon
                | (lightweightAssemblies && !job.AssemblyPreview && documentType == (int)swDocumentTypes_e.swDocASSEMBLY ? OpenOptionsLightweight : 0);
            document = application.OpenDoc6(
                job.SourcePath,
                documentType,
                openOptions,
                job.AssemblyPreview ? job.Configuration ?? string.Empty : string.Empty,
                ref openErrors,
                ref openWarnings) as IModelDoc2;
            if (document == null || openErrors != 0)
                throw new InvalidOperationException($"SolidWorks打开{Path.GetFileName(job.SourcePath)}失败，错误码{openErrors}，警告码{openWarnings}。");

            if (job.AssemblyPreview)
            {
                if (!string.IsNullOrWhiteSpace(job.Configuration)
                    && !string.Equals(document.ConfigurationManager.ActiveConfiguration.Name, job.Configuration, StringComparison.OrdinalIgnoreCase)
                    && (!document.ShowConfiguration2(job.Configuration)
                        || !string.Equals(document.ConfigurationManager.ActiveConfiguration.Name, job.Configuration, StringComparison.OrdinalIgnoreCase)))
                {
                    Console.Error.WriteLine("装配预览配置：要求=" + job.Configuration + "；实际=" + document.ConfigurationManager.ActiveConfiguration.Name
                        + "；可用=" + string.Join("、", (document.GetConfigurationNames() as Array)?.Cast<object>() ?? Enumerable.Empty<object>()));
                    throw new InvalidOperationException("装配预览指定的配置不存在，请核对存档配置后重试。");
                }
                ((IAssemblyDoc)document).ResolveAllLightWeightComponents(false);
                VerifyAssemblyPreviewReferences((IAssemblyDoc)document, Path.GetDirectoryName(job.SourcePath));
                if (!document.ForceRebuild3(false))
                    throw new InvalidOperationException("最新装配预览重建失败，请检查装配特征和引用后重试。");
                var activationErrors = 0;
                if (application.ActivateDoc3(document.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                    ref activationErrors) == null || activationErrors != 0)
                    throw new InvalidOperationException("无法激活最新装配预览，请检查转图日志后重试。");
                document.ClearSelection2(true);
            }

            var sheets = Array.Empty<DrawingDeliverySheet>();
            if (isDrawing)
            {
                if (document is not IDrawingDoc drawing || string.IsNullOrWhiteSpace(document.GetPathName()) ||
                    !string.Equals(Path.GetFullPath(document.GetPathName()), Path.GetFullPath(job.SourcePath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("当前工程图与转换任务的源文件不一致，已停止输出。");
                sheets = DrawingDeliveryNative.ReadSheets(drawing);
                if (sheets.Length == 0)
                    throw new InvalidOperationException("未能读取工程图的全部图页和纸幅，请在转图电脑核对源文件。");
                document.ClearSelection2(true);
            }
            // SaveAs 的 ExportData 为空时导出全部图页。实际 PDF 仍须与原生图页清单核对。
            var saveErrors = 0;
            var saveWarnings = 0;
            var saved = document.Extension.SaveAs(
                job.OutputPath,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null,
                ref saveErrors,
                ref saveWarnings);
            if ((saveErrors & (int)swFileSaveError_e.swFileSaveAsNotSupported) != 0)
            {
                Console.Error.WriteLine($"图档 {job.SourcePath} 保存错误码{saveErrors}、警告码{saveWarnings}，切换可见窗口激活文档后重试一次。");
                var wasVisible = application.Visible;
                try
                {
                    application.Visible = true;
                    var activateErrors = 0;
                    var active = application.ActivateDoc3(document.GetTitle(), false,
                        (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateErrors);
                    if (active == null || activateErrors != 0)
                        throw new InvalidOperationException("SolidWorks自动恢复时无法激活图档，请在转图电脑打开该文件并检查弹窗后单独重试。");
                    if (File.Exists(job.OutputPath)) File.Delete(job.OutputPath);
                    saveErrors = 0;
                    saveWarnings = 0;
                    if (isDrawing) document.ClearSelection2(true);
                    saved = document.Extension.SaveAs(job.OutputPath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                        (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref saveErrors, ref saveWarnings);
                }
                finally { try { application.Visible = wasVisible; } catch (Exception exception) { Console.Error.WriteLine(exception); } }
            }
            if (isDrawing && !saved && saveErrors == (int)swFileSaveError_e.swGenericSaveError && saveWarnings == 0)
            {
                // 失败的原生导出可能已中断当前图页的绘制。重新打开冻结文件再运行打印恢复。
                verifyApplication();
                application.CloseDoc(document.GetTitle());
                Marshal.FinalReleaseComObject(document);
                document = null;
                var retryOpenError = 0;
                var retryOpenWarning = 0;
                document = application.OpenDoc6(job.SourcePath, documentType, openOptions, string.Empty,
                    ref retryOpenError, ref retryOpenWarning) as IModelDoc2;
                if (retryOpenError == 0 && document is IDrawingDoc reopened &&
                    string.Equals(document.GetPathName(), job.SourcePath, StringComparison.OrdinalIgnoreCase) &&
                    DrawingDeliveryNative.ReadSheets(reopened).Select(sheet => (sheet.Name, sheet.WidthMm, sheet.HeightMm))
                        .SequenceEqual(sheets.Select(sheet => (sheet.Name, sheet.WidthMm, sheet.HeightMm))) &&
                    ContainsHoleTable(reopened, sheets) &&
                    TryCompleteHoleTablePdf(application, document, sheets, job.OutputPath))
                {
                    saved = true;
                    saveErrors = 0;
                }
            }
            if (!saved || saveErrors != 0 || !File.Exists(job.OutputPath) || new FileInfo(job.OutputPath).Length == 0)
                throw new InvalidOperationException($"图档{Path.GetFileName(job.SourcePath)}导出失败（错误码{saveErrors}，警告码{saveWarnings}）。"
                    + ((saveErrors & 4096) != 0 ? "已尝试可见窗口自动恢复，请在转图电脑手动打开该图档并试导出。" : "请在转图电脑检查该图档后单独重试。")
                    + ((saveWarnings & 512) != 0 ? "检测到缺失的嵌入对象，请检查图纸中的嵌入表格、图片或链接对象。" : ""));
            if (!isDrawing) return null;
            if (!string.Equals(sourceHash, DeliveryFileHash(job.SourcePath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("PDF 转出期间原生工程图发生变化，请使用同一冻结源版本重新转换。");
            return new DrawingDeliveryEvidence { Schema = 1, Sheets = sheets, SourceSha256 = sourceHash,
                OutputSha256 = DeliveryFileHash(job.OutputPath) };
        }
        finally
        {
            if (document != null)
            {
                try { verifyApplication(); application.CloseDoc(document.GetTitle()); } catch { }
                try { Marshal.FinalReleaseComObject(document); } catch { }
            }
        }
    }

    private static string DeliveryFileHash(string path)
    {
        using var stream = File.OpenRead(path);
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
    }

    private static int DocumentType(string kind)
    {
        if (string.Equals(kind, "Assembly", StringComparison.OrdinalIgnoreCase)) return (int)swDocumentTypes_e.swDocASSEMBLY;
        if (string.Equals(kind, "Part", StringComparison.OrdinalIgnoreCase)) return (int)swDocumentTypes_e.swDocPART;
        if (string.Equals(kind, "Drawing", StringComparison.OrdinalIgnoreCase)) return (int)swDocumentTypes_e.swDocDRAWING;
        throw new InvalidDataException($"不支持的SolidWorks图档类型：{kind}");
    }

    private static void PrepareAssemblyPreviewReferences(ISldWorks application, string directory)
    {
        var files = Directory.GetFiles(directory).ToDictionary(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        application.SetSearchFolders((int)swSearchFolderTypes_e.swDocumentType, directory);
        foreach (var owner in files.Values.Where(path => new[] { ".sldasm", ".sldprt" }.Contains(Path.GetExtension(path).ToLowerInvariant())))
        {
            var dependencies = application.GetDocumentDependencies2(owner, false, false, false) as Array;
            if (dependencies == null) continue;
            if (dependencies.Length % 2 != 0)
                throw new InvalidOperationException("无法读取装配预览引用清单，请检查转图日志后重试。");
            for (var index = 1; index < dependencies.Length; index += 2)
            {
                var reference = (Convert.ToString(dependencies.GetValue(index)) ?? "").Split('|')[0];
                if (!files.TryGetValue(Path.GetFileName(reference), out var target)
                    || string.Equals(reference, target, StringComparison.OrdinalIgnoreCase)) continue;
                if (!application.ReplaceReferencedDocument(owner, reference, target))
                    throw new InvalidOperationException("无法将装配预览引用定位到受控副本，请检查转图日志后重试。");
            }
        }
    }

    private static void VerifyAssemblyPreviewReferences(IAssemblyDoc assembly, string directory)
    {
        var prefix = Path.GetFullPath(directory).TrimEnd('\\') + Path.DirectorySeparatorChar;
        foreach (var component in ((assembly.GetComponents(false) as Array)?.Cast<object>() ?? Enumerable.Empty<object>()).OfType<IComponent2>())
        {
            if (component.IsSuppressed() || component.IsVirtual) continue;
            var path = component.GetPathName();
            if (string.IsNullOrWhiteSpace(path) || !Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path) || component.GetModelDoc2() == null)
                throw new InvalidOperationException("装配预览存在未还原或未使用受控副本的组件，请检查引用后重试。");
        }
    }

    private sealed class PreviewWorkerManifest
    {
        public List<PreviewWorkerJob> Jobs { get; set; }
    }

    private sealed class ServeRequest
    {
        public string Manifest { get; set; }
        public string Result { get; set; }
    }

    private sealed class PreviewWorkerJob
    {
        public Guid DocumentId { get; set; }
        public string SourcePath { get; set; }
        public string OutputPath { get; set; }
        public string Kind { get; set; }
        // 老版本服务端不带该字段，缺省按“需要转出”处理。
        public bool Convert { get; set; } = true;
        public bool AssemblyPreview { get; set; }
        public string Configuration { get; set; }
    }

    private sealed class PreviewWorkerResult
    {
        public int AssemblyPreviewVersion { get; set; }
        public bool Success { get; set; }
        public string Error { get; set; }
        public List<PreviewWorkerItem> Items { get; set; }
    }

    private sealed class PreviewWorkerItem
    {
        public string FailureKind { get; set; }
        public Guid DocumentId { get; set; }
        public bool Success { get; set; }
        public string Error { get; set; }
        public DrawingDeliveryEvidence Delivery { get; set; }
    }
}
