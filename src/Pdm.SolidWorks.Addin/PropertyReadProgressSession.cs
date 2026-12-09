using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

// This thread owns display controls only. All property and SolidWorks calls remain on the CAD STA.
internal sealed class PropertyReadProgressSession
{
    private readonly TaskCompletionSource<bool> ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Rectangle initialBounds;
    private volatile PropertyReadProgressForm window;
    private ProgressSnapshot pendingProgress = new ProgressSnapshot("正在准备读取图档属性…", 0, 0);
    private int closeRequested;

    private PropertyReadProgressSession(Rectangle initialBounds) => this.initialBounds = initialBounds;

    internal Task<bool> Ready => ready.Task;
    internal Task Closed => closed.Task;

    internal static PropertyReadProgressSession Start(IntPtr cadOwner, Rectangle bounds)
    {
        var session = new PropertyReadProgressSession(bounds);
        var thread = new Thread(() => session.Run(cadOwner))
        {
            IsBackground = true,
            Name = "UPLM 属性读取进度窗口"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return session;
    }

    private void Run(IntPtr cadOwner)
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
            using var form = new PropertyReadProgressForm(cadOwner, presentationOwner.Handle, initialBounds, CloseForHandoff);
            using var timer = new System.Windows.Forms.Timer { Interval = 100 };
            window = form;
            void RenderLatest()
            {
                var update = Interlocked.Exchange(ref pendingProgress, null);
                if (update != null) form.Report(update.Message, update.Completed, update.Total);
            }

            timer.Tick += (_, _) => RenderLatest();
            form.Shown += (_, _) =>
            {
                if (Volatile.Read(ref closeRequested) != 0)
                {
                    form.CloseForHandoff();
                    return;
                }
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
        }
    }

    internal void Report(string message, int completed = 0, int total = 0) =>
        Interlocked.Exchange(ref pendingProgress, new ProgressSnapshot(message, completed, total));

    internal void Activate() => TryPost(form => form.Activate());

    internal async Task<bool> BeginReadAsync()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryPost(form =>
        {
            if (Volatile.Read(ref closeRequested) != 0 || form.IsDisposed) { started.TrySetResult(false); return; }
            form.ReadInProgress = true;
            started.TrySetResult(true);
        })) return false;
        return await Task.WhenAny(started.Task, closed.Task).ConfigureAwait(false) == started.Task
            && await started.Task.ConfigureAwait(false);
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
        TryPost(form => form.CloseForHandoff());
    }

    private bool TryPost(Action<PropertyReadProgressForm> action)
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
