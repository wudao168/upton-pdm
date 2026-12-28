using System.Drawing;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal sealed partial class BatchOperationDialog
{
    private ArchiveMainDrawingReview mainDrawing;
    private ArchiveMainDrawingReview mainDrawingReview;
    private readonly Label mainDrawingStatus = new Label
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
    };
    private readonly TextBox mainDrawingProject = MainDrawingValue("目标项目");
    private readonly TextBox mainDrawingSerial = MainDrawingValue("项目序列号");
    private readonly TextBox mainDrawingName = MainDrawingValue("主图当前名称");
    private readonly TextBox mainDrawingModel = MainDrawingValue("主图型号");
    private readonly TextBox mainDrawingReason = new TextBox
    {
        Dock = DockStyle.Fill, AccessibleName = "继续提交原因", MaxLength = 300
    };
    private TableLayoutPanel mainDrawingPanel;
    private Label mainDrawingReasonLabel;

    internal ArchiveMainDrawingReview ConfirmedMainDrawing { get; private set; }
    internal string MainDrawingConfirmationReason => mainDrawingReason.Text.Trim();
    internal string ConfirmedChangeNote => ConfirmedMainDrawing?.RequiresReason == true
        ? ArchiveMainDrawingReview.AppendOverrideReason(ChangeNote, MainDrawingConfirmationReason)
        : ChangeNote;
    private bool RequiresMainDrawingReview => checkIn.Checked && !ArchiveToStandardLibrary && mainDrawing != null;

    private void AddMainDrawingPanel(TableLayoutPanel layout)
    {
        mainDrawingPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4, RowCount = 4, Padding = new Padding(4), Margin = new Padding(0, 2, 0, 4),
            AccessibleName = "主图与项目确认"
        };
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (var row = 0; row < mainDrawingPanel.RowCount; row++)
            mainDrawingPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mainDrawingStatus.MinimumSize = new Size(0, 29);
        mainDrawingPanel.Controls.Add(mainDrawingStatus, 0, 0);
        mainDrawingPanel.SetColumnSpan(mainDrawingStatus, 4);
        AddValue("目标项目", mainDrawingProject, 0, 1);
        AddValue("项目序列号", mainDrawingSerial, 2, 1);
        AddValue("主图当前名称", mainDrawingName, 0, 2);
        AddValue("主图型号", mainDrawingModel, 2, 2);
        mainDrawingReasonLabel = AddValue("继续提交原因", mainDrawingReason, 0, 3);
        mainDrawingPanel.SetColumnSpan(mainDrawingReason, 3);
        mainDrawingPanel.Visible = false;
        layout.Controls.Add(mainDrawingPanel, 0, 1);
        mainDrawingReason.TextChanged += (_, _) => UpdateWorkflowButtons();
        checkIn.CheckedChanged += (_, _) => RefreshMainDrawingReview();
        standardLibrary.CheckedChanged += (_, _) => RefreshMainDrawingReview();

        Label AddValue(string caption, Control input, int column, int row)
        {
            var label = new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left };
            mainDrawingPanel.Controls.Add(label, column, row);
            mainDrawingPanel.Controls.Add(input, column + 1, row);
            return label;
        }
    }

    internal void SetMainDrawing(ArchiveMainDrawingReview evidence)
    {
        mainDrawing = evidence;
        RefreshMainDrawingReview();
    }

    private void RefreshMainDrawingReview()
    {
        var prior = mainDrawingReview;
        var project = projectSelector.SelectedProject;
        mainDrawingReview = RequiresMainDrawingReview && project != null
            ? new ArchiveMainDrawingReview
            {
                ProjectId = project.Id, Serial = ArchiveMainDrawingReview.ProjectSerial(project.SerialNumbers),
                Name = mainDrawing.Name, Model = mainDrawing.Model,
                Path = mainDrawing.Path, Configuration = mainDrawing.Configuration,
                DocumentLoaded = mainDrawing.DocumentLoaded
            }
            : null;

        if (mainDrawingReview?.SameAs(prior) != true) mainDrawingReason.Clear();
        ConfirmedMainDrawing = null;
        mainDrawingPanel.Visible = RequiresMainDrawingReview;
        AcceptButton = RequiresMainDrawingReview ? null : execute;
        var warning = mainDrawingReview?.RequiresReason == true;
        mainDrawingPanel.BackColor = warning ? Color.FromArgb(255, 236, 215) : Color.FromArgb(224, 239, 252);
        mainDrawingStatus.ForeColor = warning ? Color.FromArgb(137, 52, 16) : Color.FromArgb(25, 65, 100);
        mainDrawingStatus.Text = project == null
            ? "请选择目标项目，再人工确认本次提交的主图。"
            : warning ? "重点核对主图 · 序列号未匹配或信息不足"
                : "序列号匹配 · 请人工确认这是本次提交的主图";
        mainDrawingProject.Text = project?.ToString() ?? "未选择";
        mainDrawingSerial.Text = mainDrawingReview?.Serial ?? "未能确认唯一序列号";
        mainDrawingName.Text = mainDrawing?.Name ?? "未能读取";
        mainDrawingModel.Text = mainDrawing?.Model ?? "未能读取";
        SetMainDrawingFieldDisplay(mainDrawingSerial, warning && mainDrawingReview.Serial == null);
        SetMainDrawingFieldDisplay(mainDrawingName, warning && !mainDrawingReview.NameMatches);
        SetMainDrawingFieldDisplay(mainDrawingModel, warning && !mainDrawingReview.ModelMatches);
        mainDrawingReason.Visible = mainDrawingReasonLabel.Visible = warning;
        operationCancel.Text = warning ? "返回核对" : "取消存档";
        if (warning && Visible && prior?.SameAs(mainDrawingReview) != true) operationCancel.Focus();
        UpdateWorkflowButtons();
    }

    private static TextBox MainDrawingValue(string label) =>
        new TextBox { Dock = DockStyle.Fill, AccessibleName = label, ReadOnly = true, TabStop = false };

    private static void SetMainDrawingFieldDisplay(TextBox field, bool warning)
    {
        field.ForeColor = warning ? Color.FromArgb(137, 52, 16) : SystemColors.WindowText;
        field.BackColor = warning ? Color.FromArgb(255, 247, 238) : SystemColors.Window;
        if (string.IsNullOrWhiteSpace(field.Text)) field.Text = "未填写";
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (RequiresMainDrawingReview && keyData == Keys.Enter && !(ActiveControl is Button))
            return true;
        return base.ProcessDialogKey(keyData);
    }
}
