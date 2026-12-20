using System;
using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingToolRunner
{
    internal Func<CancellationToken, Task<Func<string,string,string>>> ReadTitleMapping { get; set; }
    internal Func<string> BatchScope { get; set; }
    internal Func<DrawingBatchJournal,DrawingToolInput[]> ChooseJobs { get; set; }
    private readonly ISldWorks application;
    private readonly DrawingChangeHistory changeHistory=new();
    private readonly Func<Func<DrawingToolEvent>, DrawingToolEvent> runNative;
    private readonly Func<string, bool> isReadOnlyPreview;
    private readonly Func<string, CancellationToken, Task> authorizeOutput;
    private readonly Action<string> openGenerated;
    private readonly TaskPaneSynchronizationContext taskPaneContext;
    private readonly IntPtr owner;

    internal DrawingToolRunner(ISldWorks application, Func<Func<DrawingToolEvent>, DrawingToolEvent> runNative,
        Func<string, bool> isReadOnlyPreview, Func<string, CancellationToken, Task> authorizeOutput,
        TaskPaneSynchronizationContext taskPaneContext, IntPtr owner, Action<string> openGenerated)
    {
        this.application = application;
        this.runNative = runNative;
        this.isReadOnlyPreview = isReadOnlyPreview;
        this.authorizeOutput = authorizeOutput;
        this.openGenerated = openGenerated;
        this.taskPaneContext = taskPaneContext;
        this.owner = owner;
    }

    private DrawingToolModel ReadCurrentDesign() => RunOnHost(() =>
        new DrawingToolEvent { Model = DrawingEngine.InspectModel(application.ActiveDoc as IModelDoc2) }).Model;

    internal async Task<DrawingToolModel> ReadCurrentDesignAsync(Action<string> reportWaiting, CancellationToken stop)
    {
        DrawingToolModel model = null;
        await RunOnTaskPaneAsync(async () =>
        {
            const int IdleCheckIntervalMilliseconds = 300;
            string busyReason = null;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                try { model = ReadCurrentDesign(); return; }
                catch (DrawingHostBusyException error) when (error.WaitForIdle)
                {
                    if (busyReason != error.Message) reportWaiting(busyReason = error.Message);
                    await Task.Delay(IdleCheckIntervalMilliseconds, stop);
                }
            }
        });
        return model;
    }

    internal string ReadSystemTemplate() => RunOnHost(() =>
        new DrawingToolEvent { DefaultTemplate = DrawingEngine.ReadSystemTemplate(application) }).DefaultTemplate;

    internal Task OpenGeneratedAsync(string path) => RunOnTaskPaneAsync(async () =>
    {
        await authorizeOutput(path, CancellationToken.None);
        if (isReadOnlyPreview(path) || !DrawingToolProtocol.IsDrawing(path) || !File.Exists(path))
            throw new DrawingToolException("无法打开生成的图纸，请核对文件是否已移动或删除。");
        openGenerated(path);
    });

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

    internal Task RunAsync(DrawingToolRequest request, IProgress<DrawingToolEvent> progress, CancellationTokenSource cancellation) =>
        RunOnTaskPaneAsync(() => RunBatchAsync(request, progress, cancellation));

    private async Task RunBatchAsync(DrawingToolRequest request, IProgress<DrawingToolEvent> progress, CancellationTokenSource cancellation)
    {
        var stop = cancellation.Token;
        var batch = Stopwatch.StartNew();
        string outputDirectory = null;
        string outputDocument = null;
        var options = request.Options;
        if (request.Operation == "generate")
        {
            stop.ThrowIfCancellationRequested();
            var context = RunOnHost(() => new DrawingToolEvent
            {
                Path = GetCurrentOutputDocument(),
                DefaultTemplate = string.IsNullOrWhiteSpace(options.Template) ? DrawingEngine.ReadSystemTemplate(application) : null
            });
            outputDocument = context.Path;
            options = await options.PrepareFilesAsync(context.DefaultTemplate, true,
                detail => PluginDiagnosticLog.Record("工程图文件预检", detail), stop);
            stop.ThrowIfCancellationRequested();
            await authorizeOutput(outputDocument, stop);
            stop.ThrowIfCancellationRequested();
            // 访问共享模板、权限等待都可能让宿主切换到其他文档。
            RunOnHost(() =>
            {
                if (!string.Equals(GetCurrentOutputDocument(), outputDocument, StringComparison.OrdinalIgnoreCase))
                    throw new DrawingToolException("准备出图时活动文档已切换，请确认出图范围后重试。");
                return null;
            });
            outputDirectory = Path.GetDirectoryName(outputDocument);
        }
        else if (request.Operation == "check")
        {
            options ??= new DrawingToolOptions();
            options = await options.PrepareFilesAsync(string.IsNullOrWhiteSpace(options.Template) ? ReadSystemTemplate() : null,
                false, detail => PluginDiagnosticLog.Record("工程图文件预检", detail), stop);
        }
        using var journal = outputDocument==null ? null : new DrawingBatchJournal(outputDocument,BatchScope?.Invoke());
        var resume=false;
        if(journal!=null)
        {
            if(journal.Matches(request.Files) && ChooseJobs!=null)
            {
                await Task.Run(()=>journal.ReviewResults(stop),stop);
                stop.ThrowIfCancellationRequested();
                if(BatchScope?.Invoke()!=journal.Scope)
                    throw new DrawingSessionException("出图账号已变化，请重新选择任务。");
                var selection=ChooseJobs(journal);
                if(selection==null || selection.Length==0) throw new OperationCanceledException();
                // 恢复界面可能长时间停留。重新核对原文档权限后才允许执行。
                if(BatchScope?.Invoke()!=journal.Scope)
                    throw new DrawingSessionException("出图账号已变化，请重新选择任务。");
                await authorizeOutput(outputDocument,stop);
                stop.ThrowIfCancellationRequested();
                request.Files=selection;
                resume=true;
            }
            if(request.Files.Length==0) throw new DrawingToolException("当前图档没有可恢复的批次，请先选择图档。");
        }
        CadOperationProgressSession window = null;

        try
        {
            if (request.Operation != "inspect")
            {
                stop.ThrowIfCancellationRequested();
                var title = request.Operation == "generate" ? "生成图纸" : "检查图纸";
                var bounds = DialogWindowSizing.CenteredBounds(Screen.FromHandle(owner).WorkingArea, new Size(520, 176));
                window = CadOperationProgressSession.Start(owner, bounds, title, "正在准备" + title + "…",
                    cancelOperation: cancellation.Cancel, stopText: DrawingToolProtocol.StopStatus);
                if (!await window.Ready) throw new DrawingSessionException("工程图进度窗口未能打开，请重新启动任务。");
            }
            using var onStop = stop.Register(() =>
            {
                window?.MarkStopping();
                PluginDiagnosticLog.Record("工程图停止请求","已接收，批次已运行 "+batch.ElapsedMilliseconds+" 毫秒");
            });
            if (options != null && ReadTitleMapping != null && (request.Operation=="generate" || request.Operation=="check"))
            {
                var started=batch.ElapsedMilliseconds;
                try { options.TitleMapping = await ReadTitleMapping(stop); }
                catch (Exception error) when (!stop.IsCancellationRequested)
                {
                    PluginDiagnosticLog.Record("图签属性映射",error.ToString());
                }
                stop.ThrowIfCancellationRequested();
                PluginDiagnosticLog.Record("图签属性映射","整批读取一次，用时 "+(batch.ElapsedMilliseconds-started)+" 毫秒");
            }
            // 进度窗属于独立的 UI 线程。整批持有图面保护，避免逐件切换及 Task.Yield 时重新开放图面。
            using var guard = request.Operation == "generate" ? new DrawingBatchInput(owner) : null;
            if (guard != null)
                PluginDiagnosticLog.Record("C36 当前实例出图", "宿主 " + application.GetProcessID() + " · " + request.Files.Length + " 件");
            stop.ThrowIfCancellationRequested();
            if(journal!=null)
            {
                if(BatchScope?.Invoke()!=journal.Scope || !DrawingEngine.SamePath(GetCurrentOutputDocument(),journal.Document))
                    throw new DrawingSessionException("当前账号或活动文档已变化，请重新开始出图。");
                journal.Begin(request.Files,resume);
            }
            await ProcessFilesAsync(request, options, outputDirectory, progress, window, batch, guard, outputDocument, journal, stop);
        }
        finally
        {
            if (window != null)
            {
                window.CloseForHandoff();
                await window.Closed;
            }
        }
    }

    private async Task ProcessFilesAsync(DrawingToolRequest request, DrawingToolOptions options, string outputDirectory,
        IProgress<DrawingToolEvent> progress, CadOperationProgressSession window, Stopwatch batch,
        DrawingBatchInput guard, string outputDocument, DrawingBatchJournal journal, CancellationToken stop)
    {
        var count = request.Files.Length;
        var completed = 0;
        DrawingSheetFormats referenceFormats=null;
        using var formatBatch=new DrawingSheetFormats.Batch();
        using var sourceBatch=request.Operation=="generate" ? new DrawingNativeDocuments.BatchSources(application) : null;
        var mirrorBatch=new DrawingMirrorBatch();
        changeHistory.Begin(BatchScope?.Invoke());
        foreach (var input in request.Files)
        {
            if (stop.IsCancellationRequested) break;
            var message = "正在处理 " + Path.GetFileName(input.Path);
            window?.Report(message, completed, count);
            progress.Report(new DrawingToolEvent { Kind = "progress", Total = count, Completed = completed,
                DefaultTemplate = completed == 0 && options?.UsingBackup == false ? options.Template : null,
                Path = input.Path, Message = message });
            await Task.Yield();
            if (stop.IsCancellationRequested) break;
            var item = Stopwatch.StartNew();
            DrawingToolEvent result;
            var stage="正在核对文档和配置";
            var stageGate=new object();
            long changed=0;
            var finished=false;
            void Stage(string value)
            {
                lock(stageGate)
                {
                    if(finished || stop.IsCancellationRequested) return;
                    stage=value;
                    changed=item.ElapsedMilliseconds;
                    window?.Report(value+" · "+Path.GetFileName(input.Path),completed,count);
                }
            }
            // 只更新独立进度窗口，计时器不访问原生文档、窗体或 CAD 线程。
            const int remindSeconds=30;
            using var monitor=window==null ? null : new System.Threading.Timer(_=>
            {
                lock(stageGate)
                {
                    var seconds=(item.ElapsedMilliseconds-changed)/1000;
                    if(finished || stop.IsCancellationRequested || seconds<remindSeconds) return;
                    window.Report(stage+" · "+Path.GetFileName(input.Path)+" · 已等待 "+seconds+" 秒",completed,count);
                }
            },null,remindSeconds*1000,5000);
            try
            {
                guard?.RequireBlocked();
                result = RunOnHost(() =>
                {
                    void RequireHost(IModelDoc2 draft)
                    {
                        guard.RequireBlocked();
                        if(journal!=null && BatchScope?.Invoke()!=journal.Scope)
                            throw new DrawingSessionException("出图账号已变化，已暂停本批。请恢复原账号后继续。");
                        var active = application.IActiveDoc2;
                        if (draft != null ? !ReferenceEquals(active, draft) :
                            active == null || !DrawingEngine.SamePath(active.GetPathName(), outputDocument))
                            throw new DrawingSessionException("出图期间活动文档已变化，已停止本批，请核对原图和临时稿。");
                    }
                    if (guard != null) RequireHost(null);
                    sourceBatch?.ReleaseCompleted(keepLatest:true);
                    if (request.Operation=="generate" && input.NeedsChoice) return input.PendingChoice();
                    using var documents = new DrawingNativeDocuments(application)
                    {
                        SourceBatch=sourceBatch
                    };
                    var engine = new DrawingEngine(application, documents, stop)
                    {
                        RequireHost = guard == null ? null : (Action<IModelDoc2>)RequireHost,
                        FormatBatch=formatBatch,
                        MirrorBatch=mirrorBatch,
                        History=changeHistory,
                        HistoryScope=BatchScope,
                        ReportStage=Stage
                    };
                    return request.Operation switch
                    {
                        "inspect" => new DrawingToolEvent { Kind = "model", Status = "success", Model = engine.Inspect(input.Path) },
                        "generate" => engine.Generate(input, options, outputDirectory),
                        "check" => engine.Check(input.Path,referenceFormats ??= engine.ReadFormats(options), options),
                        _ => throw new DrawingToolException("不支持本次工程图操作。")
                    };
                });
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                PluginDiagnosticLog.Record("工程图停止响应",Path.GetFileName(input.Path)+" · 当前项已运行 "+item.ElapsedMilliseconds+" 毫秒");
                break;
            }
            catch (Exception error) when (error is DrawingSessionException || error is DrawingHostBusyException ||
                error is System.Runtime.InteropServices.InvalidComObjectException ||
                error is System.Runtime.InteropServices.COMException && DrawingAnnotationRules.IsDraftDisconnect(error.HResult))
            {
                PluginDiagnosticLog.Record("工程图工具", error.ToString());
                var reason=error is DrawingSessionException or DrawingHostBusyException ? error.Message :
                    "当前 SOLIDWORKS 会话已断开，请恢复原文档后继续。";
                var detail = request.Operation == "generate"
                    ? Path.GetFileName(input.Path) + " · "+stage+"未完成。此前已处理 " + completed + "/" + count
                        + "，后续 " + (count-completed-1) + " 件尚未开始。" + reason
                    : reason;
                progress.Report(new DrawingToolEvent { Kind = "error", Total = count, Completed = completed,
                    Path = input.Path, Message = detail });
                return;
            }
            catch (Exception error)
            {
                PluginDiagnosticLog.Record("工程图工具", error.ToString());
                var reason=stage+" · "+(error is DrawingToolException ? error.Message : "此文件处理失败，请核对文件、模板和引用后重试。");
                result = new DrawingToolEvent { Kind = "item", Status = "failed", Message = reason, Findings=new[]{reason} };
            }
            finally
            {
                lock(stageGate) finished=true;
            }
            PluginDiagnosticLog.Record("工程图单件结束",Path.GetFileName(input.Path)+" · "+stage+
                " · 本阶段 "+(item.ElapsedMilliseconds-changed)+" 毫秒 · 总计 "+item.ElapsedMilliseconds+" 毫秒");
            journal?.Record(input,result);
            result.Path = input.Path;
            result.Completed = ++completed;
            result.Total = count;
            result.ElapsedMilliseconds = item.ElapsedMilliseconds;
            progress.Report(result);
        }
        if(sourceBatch!=null)
            RunOnHost(() =>
            {
                guard.RequireBlocked();
                sourceBatch.ReleaseCompleted(keepLatest:false);
                return null;
            });
        progress.Report(new DrawingToolEvent { Kind = "done", Status = completed == count ? "complete" : "stopped",
            Completed = completed, Total = count, ElapsedMilliseconds = batch.ElapsedMilliseconds,
            Message = "当前 SOLIDWORKS 会话处理耗时 " + batch.ElapsedMilliseconds + " 毫秒。" });
    }

    // 不拦截系统输入，不把锁扩展到进度窗。SOLIDWORKS 在切换图档时可能自行恢复输入。
    private sealed class DrawingBatchInput : IDisposable
    {
        private readonly IntPtr frame;
        private readonly uint thread;
        private IDisposable block;

        internal DrawingBatchInput(IntPtr owner)
        {
            frame = DialogWindowSizing.ResolveNativeOwner(owner);
            thread = GetCurrentThreadId();
            try { RequireBlocked(); }
            catch { Dispose(); throw; }
        }

        internal void RequireBlocked()
        {
            if (frame == IntPtr.Zero || GetWindowThreadProcessId(frame, out _) != thread || GetCurrentThreadId() != thread)
                throw new DrawingSessionException("无法核实当前 SOLIDWORKS 窗口，已停止出图。");
            if (DialogWindowSizing.OwnsInputBlock(block, frame)) return;
            var popup = GetLastActivePopup(frame);
            if (popup != frame && IsWindowVisible(popup))
                throw new DrawingSessionException("当前 SOLIDWORKS 有待处理的对话框，请处理后重新出图。");
            block = DialogWindowSizing.BlockOwnerInput(frame);
            if (!DialogWindowSizing.OwnsInputBlock(block, frame))
                throw new DrawingSessionException("无法取得当前窗口的图面输入保护，已停止出图。");
        }

        public void Dispose()
        {
            if (GetWindowThreadProcessId(frame, out _) == thread && DialogWindowSizing.OwnsInputBlock(block, frame))
                block.Dispose();
            block = null;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetLastActivePopup(IntPtr window);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    }

    private DrawingToolEvent RunOnHost(Func<DrawingToolEvent> work)
    {
        if (!taskPaneContext.IsCurrentThread || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new DrawingSessionException("无法在当前 SOLIDWORKS 界面的所属线程执行，请重新打开工程图工具。");
        return runNative(work);
    }
}
