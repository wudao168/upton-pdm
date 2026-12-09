using System;
using System.Drawing;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal sealed class ArchiveProgressBar : Control
{
    private struct StepProgress
    {
        public int Completed, Total;
        public bool Observed, Finished;
    }

    private readonly StepProgress[] steps = new StepProgress[ArchiveStepInfo.Count];
    private readonly ToolTip stepTip = new ToolTip();
    private int currentStep = 1;
    private int hoverStep;
    private bool running = true;
    private int animation;
    private string hint;
    private const int Inset = 3, StepGap = 2;
    private const TextFormatFlags SegmentText = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
        | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

    public int Maximum => steps[currentStep - 1].Total > 0 ? steps[currentStep - 1].Total : 100;
    public int Value => steps[currentStep - 1].Finished ? Maximum : steps[currentStep - 1].Completed;
    public bool IsIndeterminate => running && steps[currentStep - 1].Total == 0;
    public string Hint
    {
        get => hint;
        set
        {
            if (hint == value) return;
            hint = value;
            RefreshToolTip();
            Invalidate();
        }
    }

    public ArchiveProgressBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw, true);
        AccessibleRole = AccessibleRole.ProgressBar;
        Text = "处理中…";
    }

    internal void ObserveStep(int step, int completed, int total)
    {
        if (steps[currentStep - 1].Observed && step > currentStep) steps[currentStep - 1].Finished = true;
        if (step != currentStep) animation = 0;
        currentStep = step;
        steps[step - 1] = new StepProgress
        {
            Total = Math.Max(0, total),
            Completed = Math.Max(0, Math.Min(total, completed)),
            Observed = true
        };
    }

    public void Report(int step, int completed, int total)
    {
        ObserveStep(step, completed, total);
        running = true;
        Text = total > 0 ? ProgressText() : "处理中…";
        RefreshToolTip();
        Invalidate();
    }

    public void Finish(bool failed)
    {
        running = false;
        hint = null;
        var counted = steps[currentStep - 1].Total > 0;
        if (failed) Text = counted ? ProgressText() + "（已停止）" : "已停止";
        else
        {
            steps[currentStep - 1].Finished = true;
            Text = counted ? ProgressText() : "100%";
        }
        RefreshToolTip();
        Invalidate();
    }

    public void Animate()
    {
        if (!IsIndeterminate || hint != null) return;
        animation = (animation + 1) % 16; Invalidate();
    }

    private string ProgressText() => (int)((long)Value * 100 / Maximum) + "%　" + Value + " / " + Maximum;

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        AccessibleDescription = Text;
        if (hoverStep == currentStep) RefreshToolTip();
    }

    private Rectangle StepBounds(int step)
    {
        var index = step - 1;
        var totalGaps = StepGap * (steps.Length - 1);
        var availableWidth = Math.Max(0, ClientSize.Width - 2 * Inset - totalGaps);
        var start = availableWidth * index / steps.Length;
        var end = availableWidth * step / steps.Length;
        return new Rectangle(Inset + start + StepGap * index, Inset,
            end - start, Math.Max(0, ClientSize.Height - 2 * Inset));
    }

    private string StepStatus(int step)
    {
        var state = steps[step - 1];
        if (state.Finished) return "100%";
        if (step == currentStep && running && hint != null) return hint;
        if (state.Total > 0) return (int)((long)state.Completed * 100 / state.Total) + "%";
        if (step == currentStep && running) return "进行中";
        return state.Observed ? "未完成" : "待开始";
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var step = 1;
        while (step <= steps.Length && !StepBounds(step).Contains(e.Location)) step++;
        if (step > steps.Length) step = 0;
        if (step == hoverStep) return;
        hoverStep = step;
        RefreshToolTip();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hoverStep = 0;
        RefreshToolTip();
    }

    private void RefreshToolTip()
    {
        var text = hoverStep == 0 ? string.Empty : ArchiveStepInfo.Title(hoverStep) + "｜" + StepStatus(hoverStep);
        if (hoverStep == currentStep && !string.IsNullOrWhiteSpace(Text))
            text += Environment.NewLine + Text;
        else if (hoverStep > 0 && steps[hoverStep - 1].Total > 0)
        {
            var state = steps[hoverStep - 1];
            text += "　" + (state.Finished ? state.Total : state.Completed) + " / " + state.Total;
        }
        if (stepTip.GetToolTip(this) != text) stepTip.SetToolTip(this, text);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.Clear(SystemColors.Window);
        var textColor = Color.FromArgb(33, 55, 78);
        for (var step = 1; step <= steps.Length; step++)
        {
            var bounds = StepBounds(step);
            var width = bounds.Width;
            if (width == 0) continue;
            var color = ArchiveStepInfo.ProgressColor(step);
            using (var track = new SolidBrush(Color.FromArgb(48, color)))
                e.Graphics.FillRectangle(track, bounds);
            var state = steps[step - 1];
            var fillWidth = state.Finished ? width : state.Total > 0 ? (int)((long)width * state.Completed / state.Total) : 0;
            var fillLeft = bounds.Left;
            if (step == currentStep && IsIndeterminate && hint == null)
            {
                fillWidth = Math.Max(1, width / 4);
                fillLeft += (width - fillWidth) * animation / 15;
            }
            if (fillWidth > 0)
                using (var fill = new SolidBrush(color))
                    e.Graphics.FillRectangle(fill, fillLeft, bounds.Top, fillWidth, bounds.Height);
            var caption = StepStatus(step);
            if (TextRenderer.MeasureText(e.Graphics, caption, Font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width + 2 > width)
                caption = state.Finished ? "✓" : state.Observed ? "…" : "—";
            TextRenderer.DrawText(e.Graphics, caption, Font, bounds, textColor, SegmentText);
        }
        using (var border = new Pen(Color.FromArgb(188, 197, 206)))
            e.Graphics.DrawRectangle(border, 0, 0, Math.Max(0, Width - 1), Math.Max(0, Height - 1));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) stepTip.Dispose();
        base.Dispose(disposing);
    }
}
