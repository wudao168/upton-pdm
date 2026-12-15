using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed class DrawingToolRunner
{
    private readonly ISldWorks application;
    private readonly Func<Func<DrawingToolEvent>, DrawingToolEvent> runNative;
    private readonly Func<string, bool> isReadOnlyPreview;
    private readonly Func<string, CancellationToken, Task> authorizeOutput;
    private readonly TaskPaneSynchronizationContext taskPaneContext;

    internal DrawingToolRunner(ISldWorks application, Func<Func<DrawingToolEvent>, DrawingToolEvent> runNative,
        Func<string, bool> isReadOnlyPreview, Func<string, CancellationToken, Task> authorizeOutput,
        TaskPaneSynchronizationContext taskPaneContext)
    {
        this.application = application;
        this.runNative = runNative;
        this.isReadOnlyPreview = isReadOnlyPreview;
        this.authorizeOutput = authorizeOutput;
        this.taskPaneContext = taskPaneContext;
    }

    internal DrawingToolModel ReadCurrentDesign() => RunOnHost(() =>
        new DrawingToolEvent { Model = DrawingEngine.InspectModel(application.ActiveDoc as IModelDoc2) }).Model;

    internal string ReadSystemTemplate() => RunOnHost(() =>
        new DrawingToolEvent { DefaultTemplate = DrawingEngine.ReadSystemTemplate(application) }).DefaultTemplate;

    private string GetCurrentOutputDocument()
    {
        var path = (application.ActiveDoc as IModelDoc2)?.GetPathName();
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            throw new DrawingToolException("请先打开并保存当前 SOLIDWORKS 文档，再生成工程图。");
        path = Path.GetFullPath(path);
        if (isReadOnlyPreview(path))
            throw new DrawingToolException("当前图档位于只读预览目录，请打开工作副本后再生成工程图。");
        if (!File.Exists(path))
            throw new DrawingToolException("找不到当前图档，请重新打开后再生成工程图。");
        return path;
    }

    internal Task RunOnTaskPaneAsync(Func<Task> operation)
    {
        if (taskPaneContext.IsCurrentThread && ReferenceEquals(SynchronizationContext.Current, taskPaneContext))
            return operation();

        // Send installs the task-pane context for the synchronous part of the
        // operation so its continuations also run on the SOLIDWORKS UI thread.
        Task pending = null;
        taskPaneContext.Send(_ => pending = operation(), null);
        return pending;
    }

    internal Task RunAsync(DrawingToolRequest request, IProgress<DrawingToolEvent> progress, CancellationToken stop) =>
        RunOnTaskPaneAsync(() => RunBatchAsync(request, progress, stop));

    private async Task RunBatchAsync(DrawingToolRequest request, IProgress<DrawingToolEvent> progress, CancellationToken stop)
    {
        var batch = Stopwatch.StartNew();
        var count = request.Files.Length;
        string outputDirectory = null;
        var options = request.Options;
        if (request.Operation == "generate")
        {
            stop.ThrowIfCancellationRequested();
            var context = RunOnHost(() => new DrawingToolEvent
            {
                Path = GetCurrentOutputDocument(),
                DefaultTemplate = string.IsNullOrWhiteSpace(options.Template) ? DrawingEngine.ReadSystemTemplate(application) : null
            });
            var outputDocument = context.Path;
            options = await options.PrepareFilesAsync(context.DefaultTemplate, request.SelectReplacement,
                detail => PluginDiagnosticLog.Record("工程图文件预检", detail), stop);
            stop.ThrowIfCancellationRequested();
            await authorizeOutput(outputDocument, stop);
            stop.ThrowIfCancellationRequested();
            // 访问共享模板、用户重选和权限等待都可能让宿主切换到其他文档。
            RunOnHost(() =>
            {
                if (!string.Equals(GetCurrentOutputDocument(), outputDocument, StringComparison.OrdinalIgnoreCase))
                    throw new DrawingToolException("准备出图时活动文档已切换，请确认出图范围后重试。");
                return null;
            });
            outputDirectory = Path.GetDirectoryName(outputDocument);
        }
        var completed = 0;
        foreach (var input in request.Files)
        {
            if (stop.IsCancellationRequested) break;
            progress.Report(new DrawingToolEvent { Kind = "progress", Total = count, Completed = completed,
                DefaultTemplate = completed == 0 ? options?.Template : null,
                Path = input.Path, Message = "正在处理 " + Path.GetFileName(input.Path) });
            await Task.Yield();
            if (stop.IsCancellationRequested) break;
            var item = Stopwatch.StartNew();
            DrawingToolEvent result;
            try
            {
                result = RunOnHost(() =>
                {
                    using var documents = new DrawingNativeDocuments(application);
                    var engine = new DrawingEngine(application, documents);
                    return request.Operation switch
                    {
                        "inspect" => new DrawingToolEvent { Kind = "model", Status = "success", Model = engine.Inspect(input.Path) },
                        "generate" => engine.Generate(input, options, outputDirectory),
                        "check" => engine.Check(input.Path),
                        _ => throw new DrawingToolException("不支持本次工程图操作。")
                    };
                });
            }
            catch (DrawingSessionException error)
            {
                PluginDiagnosticLog.Record("工程图工具", error.ToString());
                progress.Report(new DrawingToolEvent { Kind = "error", Total = count, Completed = completed, Message = error.Message });
                return;
            }
            catch (Exception error)
            {
                PluginDiagnosticLog.Record("工程图工具", error.ToString());
                result = new DrawingToolEvent { Kind = "item", Status = "failed", Message = error is DrawingToolException
                    ? error.Message : "此文件处理失败，请核对文件、模板和引用后重试。" };
            }
            result.Path = input.Path;
            result.Completed = ++completed;
            result.Total = count;
            result.ElapsedMilliseconds = item.ElapsedMilliseconds;
            progress.Report(result);
        }
        progress.Report(new DrawingToolEvent { Kind = "done", Status = completed == count ? "complete" : "stopped",
            Completed = completed, Total = count, ElapsedMilliseconds = batch.ElapsedMilliseconds,
            Message = "当前 SOLIDWORKS 会话处理耗时 " + batch.ElapsedMilliseconds + " 毫秒。" });
    }

    private DrawingToolEvent RunOnHost(Func<DrawingToolEvent> work)
    {
        if (!taskPaneContext.IsCurrentThread || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new DrawingSessionException("无法在当前 SOLIDWORKS 界面的所属线程执行，请重新打开工程图工具。");
        return runNative(work);
    }
}
