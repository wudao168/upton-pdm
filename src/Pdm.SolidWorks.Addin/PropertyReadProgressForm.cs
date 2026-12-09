using System;
using System.Drawing;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal sealed class PropertyReadProgressForm : CadResidentForm
{
    private readonly Label file = new Label
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
        UseMnemonic = false, Text = "正在核对图档结构…", AccessibleName = "读取状态"
    };
    private readonly ProgressBar progress = new ProgressBar
    {
        Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 35,
        AccessibleName = "图纸属性读取进度", Margin = new Padding(0, 3, 0, 3)
    };
    private readonly Label count = new Label
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, AutoSize = true,
        Margin = new Padding(10, 0, 0, 0), AccessibleName = "已处理图档数"
    };
    private bool closing;

    internal PropertyReadProgressForm(IntPtr cadOwner, IntPtr presentationOwner, Rectangle bounds, Action ownerClosed)
        : base(cadOwner, presentationOwner, ownerClosed)
    {
        Text = "属性";
        Icon = PlmTitleBarIcon.Small;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        ShowInTaskbar = false;
        MinimizeBox = false;
        var center = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 4, ColumnCount = 3 };
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        center.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        center.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        var line = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, RowCount = 1, ColumnCount = 2 };
        line.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        line.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        line.Controls.Add(progress, 0, 0);
        line.Controls.Add(count, 1, 0);
        center.Controls.Add(file, 1, 1);
        center.Controls.Add(line, 1, 2);
        Controls.Add(center);
        Shown += (_, __) => residencyTimer.Start();
    }

    protected override bool ProtectVisibility => !closing;
    internal bool ReadInProgress { get; set; }

    internal void Report(string message, int completed, int total)
    {
        if (closing) return;
        file.Text = message;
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

    internal void CloseForHandoff()
    {
        closing = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (ReadInProgress && !closing && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        base.OnFormClosing(e);
        if (!e.Cancel) closing = true;
    }
}
