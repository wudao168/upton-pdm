using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

// This thread owns display controls only. All SolidWorks calls remain on the CAD STA.
internal sealed class CadOperationProgressSession
{
    private readonly TaskCompletionSource<bool> ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Rectangle initialBounds;
    private readonly Action cancelOperation;
    private volatile CadOperationProgressForm window;
    // 在进度线程取得 HWND，出图采样不能跨线程访问窗体或触发句柄创建。
    internal IntPtr DisplayHandle { get; private set; }
    private ProgressSnapshot pendingProgress;
    private TaskCompletionSource<bool> resume;
    private TaskCompletionSource<bool> pausedAtBoundary;
    private int stopRequested;
    private int closeRequested;

    private CadOperationProgressSession(Rectangle initialBounds, string message, Action cancelOperation)
    {
        this.initialBounds = initialBounds;
        this.cancelOperation = cancelOperation;
        pendingProgress = new ProgressSnapshot(message, 0, 0);
    }

    internal Task<bool> Ready => ready.Task;
    internal Task Closed => closed.Task;
    internal bool IsStopping => Volatile.Read(ref stopRequested) != 0;
    internal bool IsPaused => Volatile.Read(ref resume) != null;

    internal static CadOperationProgressSession Start(IntPtr cadOwner, Rectangle bounds, string title, string message,
        bool allowPause = false, Action cancelOperation = null, Func<string,TimeSpan,string> stopText = null,
        bool passive = false)
    {
        var session = new CadOperationProgressSession(bounds, message, cancelOperation);
        var thread = new Thread(() => session.Run(cadOwner, title, allowPause, stopText, passive))
        {
            IsBackground = true,
            Name = "UPLM " + title + "进度窗口"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return session;
    }

    private void Run(IntPtr cadOwner, string title, bool allowPause, Func<string,TimeSpan,string> stopText, bool passive)
    {
        try
        {
            if (Volatile.Read(ref closeRequested) != 0) return;
            using var presentationOwner = new Form
            {
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = initialBounds.Location,
                Size = new Size(1, 1)
            };
            using var form = new CadOperationProgressForm(cadOwner, presentationOwner.Handle, initialBounds, title,
                allowPause ? (Action)TogglePause : null, RequestStop, CloseForHandoff, passive) { StopText = stopText };
            using var timer = new System.Windows.Forms.Timer { Interval = 100 };
            window = form;
            (bool Stopping,bool Paused,bool AtBoundary)? displayed = null;
            void RenderLatest()
            {
                var update = Interlocked.Exchange(ref pendingProgress, null);
                if (update != null) form.Report(update.Message, update.Completed, update.Total);
                var gate = Volatile.Read(ref resume);
                var state = (Stopping:IsStopping, Paused:gate != null,
                    AtBoundary:gate != null && ReferenceEquals(gate, Volatile.Read(ref pausedAtBoundary)));
                if (passive && update == null && !state.Stopping && displayed == state) return;
                form.SetControlState(state.Stopping, state.Paused, state.AtBoundary);
                displayed = state;
            }

            timer.Tick += (_, _) => RenderLatest();
            form.Shown += (_, _) =>
            {
                if (Volatile.Read(ref closeRequested) != 0)
                {
                    form.CloseForHandoff();
                    return;
                }
                DisplayHandle = form.Handle;
                RenderLatest();
                form.Update();
                timer.Start();
                ready.TrySetResult(true);
            };
            form.Show(presentationOwner);
            if (!form.IsDisposed) Application.Run(form);
        }
        catch (Exception error)
        {
            ready.TrySetException(error);
            PluginDiagnosticLog.Record("属性读取窗口", error.ToString());
        }
        finally
        {
            window = null;
            ready.TrySetResult(false);
            closed.TrySetResult(true);
            ReleasePause();
        }
    }

    internal void Report(string message, int completed = 0, int total = 0) =>
        Interlocked.Exchange(ref pendingProgress, new ProgressSnapshot(message, completed, total));

    internal void Activate() => TryPost(form => form.Activate());

    internal void TrackRelatedCadOwner(IntPtr owner) => TryPost(form => form.TrackRelatedCadOwner(owner));

    private void TogglePause()
    {
        if (IsStopping || Volatile.Read(ref closeRequested) != 0) return;
        if (IsPaused) ReleasePause();
        else
        {
            Volatile.Write(ref resume, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            if (Volatile.Read(ref closeRequested) != 0) ReleasePause();
        }
    }

    internal Task WaitForResumeAsync()
    {
        var gate = Volatile.Read(ref resume);
        if (gate == null) return Task.CompletedTask;
        Volatile.Write(ref pausedAtBoundary, gate);
        return gate.Task;
    }

    private void ReleasePause()
    {
        Interlocked.Exchange(ref resume, null)?.TrySetResult(true);
    }

    // 任务窗格和进度窗口共用停止状态。外部令牌已取消时不再反向调用 Cancel。
    internal bool MarkStopping()
    {
        if (Interlocked.Exchange(ref stopRequested, 1) != 0) return false;
        ReleasePause();
        return true;
    }

    private void RequestStop()
    {
        if (MarkStopping()) cancelOperation?.Invoke();
    }

    internal async Task<Rectangle> HandoffBoundsAsync()
    {
        var bounds = new TaskCompletionSource<Rectangle>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryPost(form => bounds.TrySetResult(form.Bounds))) return initialBounds;
        return await Task.WhenAny(bounds.Task, closed.Task).ConfigureAwait(false) == bounds.Task
            ? await bounds.Task.ConfigureAwait(false) : initialBounds;
    }

    internal void CloseForHandoff()
    {
        if (Interlocked.Exchange(ref closeRequested, 1) != 0) return;
        ReleasePause();
        TryPost(form => form.CloseForHandoff());
    }

    private bool TryPost(Action<CadOperationProgressForm> action)
    {
        var form = window;
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return false;
        try
        {
            form.BeginInvoke(new Action(() => { if (!form.IsDisposed) action(form); }));
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    private sealed class ProgressSnapshot
    {
        internal ProgressSnapshot(string message, int completed, int total)
        {
            Message = message;
            Completed = completed;
            Total = total;
        }
        internal string Message { get; }
        internal int Completed { get; }
        internal int Total { get; }
    }
}
