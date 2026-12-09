using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Remoting.Messaging;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class Program
{
    static async Task PropertyStartupTimingScenario(Form host, string directory)
    {
        Directory.CreateDirectory(directory);
        var addin = New("PdmAddin");
        var addinType = addin.GetType();
        var deferred = addinType.GetMethod("PrepareBatchPropertyWindowAsync", Flags) != null;
        var separateProgress = assembly.GetType("Upton.Pdm.SolidWorks.PropertyReadProgressForm") != null;
        var slowRun = Environment.GetEnvironmentVariable("UPLM_PROPERTY_STARTUP_641") == "1";
        var applicationType = addinType.GetField("application", Flags).FieldType;
        var interop = applicationType.Assembly;
        var ownerThread = Thread.CurrentThread.ManagedThreadId;
        var documentLists = 0;
        var pathReads = 0;
        var propertyReads = 0;
        var mismatchedThread = false;
        var wrongCall = string.Empty;
        var protectedFromClosing = false;
        var nativeCallBlocked = 0;
        var activeRead = 0;
        var duplicateRequested = false;
        var observed = new ConcurrentQueue<PropertyReadProbeSample>();
        var handoffVisible = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = Stopwatch.StartNew();
        double firstShownAt = 0;
        double firstPropertyAt = 0;
        Task<double> separateWindowShownAt = null;
        var files = slowRun ? 641 : 622;
        var skippedIndex = slowRun ? files / 2 : -1;
        var expectedRows = skippedIndex < 0 ? files : files - 1;
        const int fieldsPerFile = 3;
        void Check(bool condition, string message)
        {
            TreeCheck(condition, message);
            Console.WriteLine("PASS: " + message);
        }
        object Stub(Type type, Func<IMethodCallMessage, object> handler) => new Proxy(type, call =>
        {
            if (Thread.CurrentThread.ManagedThreadId != ownerThread) mismatchedThread = true;
            try { return handler(call); }
            catch (Exception error) { wrongCall = call.MethodName + " " + error.Message; throw; }
        }).GetTransparentProxy();
        Type Sw(string name) => interop.GetType("SolidWorks.Interop.sldworks." + name, true);
        object manager = Stub(Sw("CustomPropertyManager"), call =>
        {
            switch (call.MethodName)
            {
                case "GetNames": return new[] { "型号", "品牌", "材料" };
                case "get_Count": return fieldsPerFile;
                case "Get6":
                    var beforeRead = propertyReads++;
                    if (beforeRead == 0)
                    {
                        firstPropertyAt = started.Elapsed.TotalMilliseconds;
                        Volatile.Write(ref activeRead, 1);
                        if (deferred && !separateProgress && Field(addin, "propertyWindow") is Form readingWindow)
                        {
                            readingWindow.Close();
                            protectedFromClosing = readingWindow.Visible && !readingWindow.IsDisposed;
                        }
                        if (slowRun)
                        {
                            TreeCall(addin, "OnBatchPropertyEditRequested", Field(addin, "taskPaneControl"), null);
                            duplicateRequested = true;
                            Volatile.Write(ref nativeCallBlocked, 1);
                            try { Thread.Sleep(600); }
                            finally { Volatile.Write(ref nativeCallBlocked, 0); }
                        }
                    }
                    else if (slowRun && beforeRead % (fieldsPerFile * 2) == 0) Thread.Sleep(2);
                    return new ReturnMessage(2, new object[] { call.Args[0], call.Args[1], "原始属性值", "原始属性值", true, false },
                        6, call.LogicalCallContext, call);
                default: throw new InvalidOperationException("属性读取不得修改字段");
            }
        });
        object extension = Stub(Sw("ModelDocExtension"), call =>
        {
            if (call.MethodName == "get_CustomPropertyManager") return manager;
            if (call.MethodName == "get_CustomPropertyBuilderTemplate") return string.Empty;
            throw new InvalidOperationException("属性读取不得修改图档");
        });
        var nodes = Enumerable.Range(0, files).Select(index => LinkedNode(directory,
            index == 0 ? "ROOT.SLDASM" : "PART-" + index + ".SLDPRT", index == 0 ? "Assembly" : "Part")).ToArray();
        foreach (var node in nodes.Skip(1)) ((IList)Get(nodes[0], "Children")).Add(node);
        var documents = nodes.Select((node, index) => Stub(Sw("ModelDoc2"), call =>
        {
            switch (call.MethodName)
            {
                case "GetPathName": pathReads++; return Get(node, "FullPath");
                case "GetType": return index == 0 ? 2 : 1;
                case "GetTitle": return Get(node, "FileName");
                case "GetSaveFlag": return false;
                case "get_ConfigurationManager": return null;
                case "get_Extension": return index == skippedIndex
                    ? (object)new ReturnMessage(new COMException("隔离测试读取失败，必须跳过该图档。"), call) : extension;
                default: throw new InvalidOperationException("属性读取不得变更原生窗口");
            }
        })).ToArray();
        object activeDocument = documents[0];
        SetField(addin, "application", Stub(applicationType, call =>
        {
            switch (call.MethodName)
            {
                case "get_ActiveDoc": return activeDocument;
                case "GetDocuments": documentLists++; return documents;
                case "GetRunningCommandInfo":
                    return new ReturnMessage(null, new object[] { 0, string.Empty, false }, 3, call.LogicalCallContext, call);
                case "GetUserPreferenceStringValue": return string.Empty;
                default: throw new InvalidOperationException("属性读取不得打开、保存或关闭已加载图档");
            }
        }));
        host.ClientSize = new System.Drawing.Size(1440, 900);
        using var pane = (Control)New("PdmTaskPaneControl", "属性首屏计时");
        host.Controls.Add(pane);
        pane.CreateControl();
        SetField(addin, "taskPaneControl", pane);
        SetField(addin, "currentTree", nodes[0]);
        started.Restart();
        using var observationStop = new CancellationTokenSource();
        var observer = slowRun ? ObservePropertyStartupAsync(addin, directory, observed, observationStop.Token,
            () => Volatile.Read(ref nativeCallBlocked) != 0,
            () => Volatile.Read(ref activeRead) != 0 && Volatile.Read(ref propertyReads) < expectedRows * fieldsPerFile * 2,
            handoffVisible) : Task.CompletedTask;
        try
        {
            TreeCall(addin, "OnBatchPropertyEditRequested", pane, null);
            var visibleWindow = (Form)Field(addin, "propertyWindow");
            if (separateProgress)
            {
                var progressSession = Field(addin, "propertyReadProgress");
                var shown = (Task<bool>)Get(progressSession, "Ready");
                separateWindowShownAt = shown.ContinueWith(task => task.GetAwaiter().GetResult()
                    ? started.Elapsed.TotalMilliseconds : double.NaN, TaskScheduler.Default);
            }
            else
            {
                visibleWindow.Update();
                firstShownAt = started.Elapsed.TotalMilliseconds;
                if (deferred)
                {
                    Check(visibleWindow.Visible && propertyReads == 0 && Field(visibleWindow, "loadingNotice") is Label,
                        "初始原生属性读取前显示属性窗口和加载状态");
                    Check(((Button)Field(visibleWindow, "execute")).Parent == null && ((Button)Field(visibleWindow, "setPropertyCard")).Parent == null,
                        "加载状态不提供属性写入按钮");
                }
            }

            bool Ready() => Field(addin, "propertyWindow") is Form window && window.Visible
                && Field(window, "items") is IList rows && rows.Count == expectedRows;
            var readyDeadline = DateTime.UtcNow.AddSeconds(slowRun ? 60 : 10);
            while (!Ready() && DateTime.UtcNow < readyDeadline) await Task.Delay(20);
            TreeCheck(Ready(), "属性窗口未加载完成，意外原生调用：" + wrongCall);
            Volatile.Write(ref activeRead, 0);
            var readyAt = started.Elapsed.TotalMilliseconds;
            if (separateWindowShownAt != null)
            {
                firstShownAt = await separateWindowShownAt;
                Check(firstShownAt < firstPropertyAt, "独立读取窗首帧先于第一次原生属性读取");
            }
            var readyWindow = (Form)Field(addin, "propertyWindow");
            Check(!mismatchedThread && propertyReads == expectedRows * fieldsPerFile * 2 && string.IsNullOrEmpty(wrongCall),
                "正常图档完整读取全局与配置属性，原生调用留在所属 STA");
            if (!separateProgress) Check(ReferenceEquals(visibleWindow, readyWindow), "旧属性加载方式保留同一窗体");
            if (skippedIndex >= 0)
            {
                var finalRows = ((IList)Field(readyWindow, "items")).Cast<object>().ToArray();
                Check(finalRows.Length == files - 1 && !finalRows.Any(item =>
                    ReferenceEquals(Get(Get(item, "OperationItem"), "Node"), nodes[skippedIndex])),
                    "641份图档中仅跳过一份无法读取的图档，其他图档全部进入属性表格");
            }
            if (slowRun)
            {
                if (separateProgress) await TreeWait(() => !PropertyStartupForms().Any(form => form.GetType().Name == "PropertyReadProgressForm"),
                    "就绪后读取窗没有结束");
                observationStop.Cancel();
                await observer;
                var samples = observed.ToArray();
                var progress = samples.Where(sample => sample.Visible && sample.Total == files).ToArray();
                var callbackDuringBlock = samples.Count(sample => sample.DuringBlockedNativeCall && sample.Visible);
                var beforeReady = samples.Where(sample => sample.DuringRead && sample.Visible).ToArray();
                Check(duplicateRequested && samples.All(sample => !sample.DuringRead || sample.VisibleWindowCount <= 1),
                    "读取期间重复打开没有创建第二个可见属性窗");
                if (separateProgress)
                {
                    Check(beforeReady.Length > 1 && callbackDuringBlock > 0,
                        "单次原生调用阻塞期间，独立读取窗口可见且能处理 UI 消息");
                    Check(samples.Any(sample => sample.DuringBlockedNativeCall && sample.CloseWasRejected),
                        "读取中的关闭请求可以响应，并安全保持读取窗口");
                    Check(progress.Length >= 3 && progress.Select(sample => sample.Completed).Distinct().Count() >= 3
                        && progress.Zip(progress.Skip(1), (previous, next) => previous.Completed <= next.Completed).All(advances => advances)
                        && progress.All(sample => sample.Completed >= 0 && sample.Completed <= files),
                        "原生进度条按641份图档分段推进并保持计数范围");
                    Check(progress.Any(sample => sample.CountText.Contains("641") && sample.CountText.Contains("%")),
                        "读取状态可见已处理份数和百分比");
                    Check(samples.Any(sample => sample.NativeHideWasPrevented) || samples.Any(sample => sample.WasNativelyHidden)
                        && samples.Any(sample => sample.RecoveredNativeVisibility),
                        "模拟原生隐藏后，仍在读取时恢复进度窗可见性");
                    Check(await Task.WhenAny(handoffVisible.Task, Task.Delay(2000)) == handoffVisible.Task && await handoffVisible.Task,
                        "读取窗口关闭时，已经就绪的属性表格已可见");
                    Check(readyWindow.Visible && !readyWindow.IsDisposed && ((Button)Field(readyWindow, "execute")).Parent != null,
                        "结束独立读取窗口后，属性表格保持可见、可交互");
                }
                Console.WriteLine($"OBSERVED: property-read-641 independent-progress={separateProgress} visible-read-probes={beforeReady.Length} blocked-native-probes={callbackDuringBlock} progress-values={string.Join(",", progress.Select(sample => sample.Completed).Distinct())} processed={files} ready-rows={expectedRows}");
            }
            Console.WriteLine($"OBSERVED: property-startup deferred={deferred} files={files} property-reads={propertyReads} fixture-bytes={Directory.EnumerateFiles(directory, "*.SLD*", SearchOption.TopDirectoryOnly).Sum(path => new FileInfo(path).Length)} first-visible-ms={firstShownAt:F2} first-read-ms={firstPropertyAt:F2} ready-ms={readyAt:F2} native-document-lists={documentLists} native-path-reads={pathReads}");
            if (slowRun && separateProgress)
            {
                TreeCall(addin, "OnBatchPropertyEditRequested", pane, null);
                Check(ReferenceEquals(readyWindow, Field(addin, "propertyWindow")) && readyWindow.Visible && !readyWindow.TopMost,
                    "已就绪时重复打开激活原属性窗，不强制系统置顶或创建第二个窗口");
            }
            readyWindow.Close();
            Check(readyWindow.IsDisposed && Field(addin, "propertyWindow") == null, "属性就绪后正常关闭并清理单窗口记录");
            if (!deferred && !separateProgress) return;

            if (!separateProgress) Check(protectedFromClosing, "读取中的关闭请求被拦截，实际属性读取完成后正常关闭");
            var readsBeforeCancel = propertyReads;
            if (!separateProgress)
            {
                TreeCall(addin, "OnBatchPropertyEditRequested", pane, null);
                var cancelled = (Form)Field(addin, "propertyWindow");
                cancelled.Close();
                await Task.Yield();
                Check(cancelled.IsDisposed && Field(addin, "propertyWindow") == null && propertyReads == readsBeforeCancel,
                    "关闭尚未开始读取的窗口后，已排队操作不会读取图档");
            }
            else if (slowRun)
            {
                await PropertyReadPreStartAndOwnerVisibilityAsync(host);
                Check(propertyReads == readsBeforeCancel, "关闭预读窗口没有触发新的 CAD 属性读取");
            }
            activeDocument = documents[1];
            var rejected = false;
            try { TreeCall(addin, "EnsurePropertyOpenTarget", documents[0], (string)Get(nodes[0], "FullPath"), string.Empty); }
            catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException) { rejected = true; }
            Check(rejected && propertyReads == readsBeforeCancel, "活动文档切换使原属性读取请求失效");
        }
        finally
        {
            observationStop.Cancel();
            await observer;
        }
    }

    private sealed class PropertyReadProbeSample
    {
        internal bool Visible, DuringRead, DuringBlockedNativeCall, CloseWasRejected, WasNativelyHidden, NativeHideWasPrevented,
            RecoveredNativeVisibility;
        internal int Completed, Total, VisibleWindowCount;
        internal string CountText;
    }

    private static Form[] PropertyStartupForms()
    {
        try { return Application.OpenForms.Cast<Form>().Where(form => !form.IsDisposed).ToArray(); }
        catch (InvalidOperationException) { return Array.Empty<Form>(); }
    }

    private static Task ObservePropertyStartupAsync(object addin, string directory, ConcurrentQueue<PropertyReadProbeSample> samples,
        CancellationToken stopping, Func<bool> blocked, Func<bool> activeRead, TaskCompletionSource<bool> handoffVisible) => Task.Run(async () =>
    {
        var closeAttempted = false;
        var nativeHideAttempted = false;
        var screenshotSaved = false;
        var closeObserved = false;
        while (!stopping.IsCancellationRequested)
        {
            var forms = PropertyStartupForms();
            var independent = forms.FirstOrDefault(candidate => candidate.GetType().Name == "PropertyReadProgressForm");
            var window = independent ?? Field(addin, "propertyWindow") as Form;
            if (window != null && !window.IsDisposed && window.IsHandleCreated)
            {
                var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    window.BeginInvoke((Action)(() =>
                    {
                        try
                        {
                            if (stopping.IsCancellationRequested || window.IsDisposed) return;
                            var handle = window.Handle;
                            if (independent != null && !closeObserved)
                            {
                                window.FormClosed += (_, _) =>
                                {
                                    var ready = Field(addin, "propertyWindow") as Form;
                                    handoffVisible.TrySetResult(ready != null && !ready.IsDisposed && ready.IsHandleCreated
                                        && LayerVisible(ready.Handle));
                                };
                                closeObserved = true;
                            }
                            var sample = new PropertyReadProbeSample
                            {
                                Visible = window.Visible && LayerVisible(handle), DuringRead = activeRead(),
                                DuringBlockedNativeCall = blocked(),
                                VisibleWindowCount = PropertyStartupForms().Count(form =>
                                    (form == window || form == Field(addin, "propertyWindow")) && form.IsHandleCreated && LayerVisible(form.Handle))
                            };
                            var elements = ArchiveControls(window).ToArray();
                            var bar = elements.OfType<ProgressBar>().FirstOrDefault(control => control.AccessibleName == "图纸属性读取进度");
                            if (bar != null && bar.Visible && bar.Style != ProgressBarStyle.Marquee)
                            {
                                sample.Total = bar.Maximum;
                                sample.Completed = bar.Value;
                            }
                            sample.CountText = string.Join(" ", elements.OfType<Label>().Where(label => label.Visible).Select(label => label.Text));
                            if (independent != null && sample.Visible && sample.DuringBlockedNativeCall && !closeAttempted)
                            {
                                closeAttempted = true;
                                window.Close();
                                sample.CloseWasRejected = !window.IsDisposed && window.Visible;
                            }
                            if (independent != null && sample.Visible && sample.DuringBlockedNativeCall && !nativeHideAttempted)
                            {
                                nativeHideAttempted = true;
                                LayerRaise(handle, IntPtr.Zero, 0, 0, 0, 0, 0x497);
                                sample.WasNativelyHidden = !LayerVisible(handle);
                                sample.NativeHideWasPrevented = !sample.WasNativelyHidden;
                            }
                            else if (nativeHideAttempted && independent != null && sample.DuringRead && sample.Visible)
                            {
                                sample.RecoveredNativeVisibility = true;
                            }
                            if (!screenshotSaved && sample.Visible && sample.Completed >= 100 && sample.Completed < 600)
                            {
                                screenshotSaved = true;
                                using var bitmap = new Bitmap(window.Width, window.Height);
                                window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                                bitmap.Save(Path.Combine(directory, "property-read-progress.png"));
                            }
                            samples.Enqueue(sample);
                        }
                        catch (Exception error) { completed.TrySetException(error); }
                        finally { completed.TrySetResult(true); }
                    }));
                    if (await Task.WhenAny(completed.Task, Task.Delay(100)).ConfigureAwait(false) == completed.Task)
                        await completed.Task.ConfigureAwait(false);
                }
                catch (InvalidOperationException) when (window.IsDisposed || !window.IsHandleCreated) { }
            }
            await Task.Delay(35).ConfigureAwait(false);
        }
    });

    private static async Task PropertyReadPreStartAndOwnerVisibilityAsync(Form host)
    {
        var session = Type("PropertyReadProgressSession").GetMethod("Start", Flags).Invoke(null,
            new object[] { host.Handle, new Rectangle(100, 100, 760, 400) });
        var closed = (Task)Get(session, "Closed");
        try
        {
            TreeCheck(await (Task<bool>)Get(session, "Ready"), "预读窗口没有显示");
            var progressWindow = (Form)Field(session, "window");
            var handle = progressWindow.Handle;
            await OnPropertyProgressUiAsync(progressWindow, () =>
            {
                var bar = ArchiveControls(progressWindow).OfType<ProgressBar>().Single();
                TreeCheck(bar.Visible && bar.Style == ProgressBarStyle.Marquee, "读取总数未知时应显示准备中的进度动画");
                CheckPlmTitleBarIcon(progressWindow, "属性读取窗口", (condition, message) =>
                {
                    TreeCheck(condition, message);
                    Console.WriteLine("PASS: " + message);
                });
            });
            using (var foreign = new Form { Text = "UPLM 属性检查：其他应用", ShowInTaskbar = false, Opacity = 0 })
            {
                var foreignHandle = foreign.Handle;
                LayerShow(foreignHandle, 4);
                await OnPropertyProgressUiAsync(progressWindow, () =>
                {
                    var foreground = GetForegroundWindow();
                    LayerRaise(handle, foreignHandle, 0, 0, 0, 0, 0x13);
                    TreeCall(progressWindow, "MaintainResidency", foreignHandle);
                    TreeCheck(LayerDepth(foreignHandle) < LayerDepth(handle) && GetForegroundWindow() == foreground,
                        "其他应用在前时，读取窗口不可改变其窗口顺序或焦点");
                });
            }
            LayerShow(host.Handle, 7);
            await TreeWait(() => !LayerVisible(handle), "模拟 CAD 宿主最小化时读取窗仍挡在前面");
            LayerShow(host.Handle, 4);
            await TreeWait(() => LayerVisible(handle), "模拟 CAD 宿主恢复后未恢复原读取窗");
            await OnPropertyProgressUiAsync(progressWindow, progressWindow.Close);
            await closed;
            TreeCheck(!await (Task<bool>)TreeCall(session, "BeginReadAsync"), "预读窗口关闭后仍允许开始读取");
            Console.WriteLine("PASS: 预读动画、其他应用顺序、CAD 宿主最小化恢复及预读关闭");
        }
        finally
        {
            LayerShow(host.Handle, 4);
            TreeCall(session, "CloseForHandoff");
            await closed;
        }
    }

    private static async Task OnPropertyProgressUiAsync(Form window, Action action)
    {
        var complete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.BeginInvoke((Action)(() =>
        {
            try { action(); complete.TrySetResult(true); }
            catch (Exception error) { complete.TrySetException(error); }
        }));
        TreeCheck(await Task.WhenAny(complete.Task, Task.Delay(2000)) == complete.Task, "独立属性读取窗口未响应测试消息");
        await complete.Task;
    }
}
