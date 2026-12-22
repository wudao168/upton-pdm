using System;
using System.Drawing;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal sealed class CadOperationProgressForm : CadResidentForm
{
    private readonly Label file = new Label
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
        UseMnemonic = false, AccessibleName = "任务状态"
    };
    private readonly ProgressBar progress = new ProgressBar
    {
        Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 35,
        AccessibleName = "任务进度", Margin = new Padding(0, 3, 0, 3)
    };
    private readonly Label count = new Label
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, AutoSize = true,
        Margin = new Padding(10, 0, 0, 0), AccessibleName = "已处理图档数"
    };
    private readonly Button pause = new Button { Text = "暂停", Size = new Size(80, 28) };
    private readonly Button stop = new Button { Text = "停止", Size = new Size(80, 28) };
    private readonly Action requestStop;
    private string statusText;
    private readonly bool passive;
    protected override bool ShowWithoutActivation => passive;
    private bool closing;
    private readonly System.Diagnostics.Stopwatch stoppingTime = new System.Diagnostics.Stopwatch();
    internal Func<string,TimeSpan,string> StopText { get; set; }

    internal CadOperationProgressForm(IntPtr cadOwner, IntPtr presentationOwner, Rectangle bounds, string title,
        Action togglePause, Action requestStop, Action ownerClosed, bool passive = false)
        : base(cadOwner, presentationOwner, ownerClosed)
    {
        this.requestStop = requestStop;
        this.passive = passive;
        if (passive) residencyTimer.Interval = 350;
        Text = title;
        Icon = PlmTitleBarIcon.Small;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        ShowInTaskbar = false;
        MinimizeBox = false;
        var center = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 5, ColumnCount = 3 };
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 10));
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 80));
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 10));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        center.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        center.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        center.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        var line = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, RowCount = 1, ColumnCount = 2 };
        line.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        line.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        line.Controls.Add(progress, 0, 0);
        line.Controls.Add(count, 1, 0);
        center.Controls.Add(file, 1, 1);
        center.Controls.Add(line, 1, 2);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        stop.Click += (_, _) => Stop();
        actions.Controls.Add(stop);
        if (togglePause != null)
        {
            pause.Click += (_, _) => togglePause();
            actions.Controls.Add(pause);
        }
        center.Controls.Add(actions, 1, 3);
        Controls.Add(center);
        CancelButton = stop;
        stop.DialogResult = DialogResult.None;
        Shown += (_, __) => residencyTimer.Start();
    }

    protected override bool ProtectVisibility => !closing;
    internal void Report(string message, int completed, int total)
    {
        if (closing) return;
        statusText = message;
        if (total <= 0) return;
        progress.Maximum = total;
        progress.Value = Math.Max(0, Math.Min(completed, total));
        if (progress.Style != ProgressBarStyle.Continuous)
        {
            progress.MarqueeAnimationSpeed = 0;
            progress.Style = ProgressBarStyle.Continuous;
        }
        count.Text = $"{progress.Value} / {total}（{100L * progress.Value / total}%）";
        progress.AccessibleDescription = count.Text;
    }

    internal void SetControlState(bool stopping, bool paused, bool pausedAtBoundary)
    {
        if (stopping && !stoppingTime.IsRunning) stoppingTime.Start();
        file.Text = stopping ? (StopText?.Invoke(statusText,stoppingTime.Elapsed) ?? "正在停止，等待当前步骤安全结束…")
            : paused ? (pausedAtBoundary ? "已暂停，可继续或停止。" : "正在暂停，等待当前步骤结束…") : statusText;
        stop.Enabled = pause.Enabled = !stopping;
        pause.Text = paused ? "继续" : "暂停";
    }

    private void Stop()
    {
        SetControlState(true, false, false);
        requestStop();
    }

    internal void CloseForHandoff()
    {
        closing = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!closing && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Stop();
        }
        base.OnFormClosing(e);
        if (!e.Cancel) closing = true;
    }
}
