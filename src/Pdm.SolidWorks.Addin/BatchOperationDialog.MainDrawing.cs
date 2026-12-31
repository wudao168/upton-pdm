using System;
using System.Drawing;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal sealed partial class BatchOperationDialog
{
    private ArchiveMainDrawingReview mainDrawing;
    private ArchiveMainDrawingReview mainDrawingReview;
    private readonly TextBox mainDrawingProject = MainDrawingValue("项目名称");
    private readonly TextBox mainDrawingSerial = MainDrawingValue("项目序列号");
    private readonly TextBox mainDrawingIdentity = MainDrawingValue("主图名称");
    private readonly TextBox mainDrawingMaterialName = MainDrawingValue("主图物料名称");
    private readonly TextBox mainDrawingNumber = MainDrawingValue("主图图号");
    private readonly TextBox mainDrawingModel = MainDrawingValue("主图型号");
    private readonly Label materialNameCheck = MainDrawingBadge();
    private readonly Label drawingNumberCheck = MainDrawingBadge();
    private readonly Label modelCheck = MainDrawingBadge();
    private readonly Button confirmMainDrawing = new Button
    {
        Text = "确认", AccessibleName = "确认主图对照结果", Dock = DockStyle.Fill,
        Margin = new Padding(6, 2, 3, 2)
    };
    private TableLayoutPanel mainDrawingPanel;

    internal ArchiveMainDrawingReview ConfirmedMainDrawing { get; private set; }
    private bool IsProjectArchive => checkIn.Checked && !ArchiveToStandardLibrary;
    private bool RequiresMainDrawingReview => IsProjectArchive && mainDrawing?.IdentityOnly != true;
    internal ArchiveMainDrawingReview MainDrawingSnapshot =>
        mainDrawingReview?.IdentityOnly == true ? mainDrawingReview : ConfirmedMainDrawing;
    private bool MainDrawingConfirmed => ConfirmedMainDrawing != null && ConfirmedMainDrawing.SameAs(mainDrawingReview);

    private void AddMainDrawingPanel(TableLayoutPanel layout)
    {
        mainDrawingPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 9, RowCount = 2, Padding = new Padding(4), Margin = new Padding(0, 2, 0, 4),
            AccessibleName = "主图与项目确认"
        };
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        mainDrawingPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 109));
        for (var row = 0; row < mainDrawingPanel.RowCount; row++)
            mainDrawingPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        AddValue(mainDrawingProject, 0, 0);
        AddValue(mainDrawingMaterialName, 2, 0);
        mainDrawingPanel.Controls.Add(materialNameCheck, 4, 0);
        AddValue(mainDrawingIdentity, 5, 0);
        mainDrawingPanel.SetColumnSpan(mainDrawingIdentity, 2);
        AddValue(mainDrawingSerial, 0, 1);
        AddValue(mainDrawingNumber, 2, 1);
        mainDrawingPanel.Controls.Add(drawingNumberCheck, 4, 1);
        AddValue(mainDrawingModel, 5, 1);
        mainDrawingPanel.Controls.Add(modelCheck, 7, 1);

        ArchiveCommandAppearance.Apply(confirmMainDrawing, PdmTaskPaneControl.AuthenticatedUserDeepAccentColor);
        mainDrawingPanel.Controls.Add(confirmMainDrawing, 8, 0);
        mainDrawingPanel.SetRowSpan(confirmMainDrawing, 2);
        confirmMainDrawing.Click += (_, _) =>
        {
            if (!CanConfirmMainDrawing()) return;
            ConfirmedMainDrawing = mainDrawingReview;
            SetSelectionHint("主图对照已确认，可以提交存档。");
            RefreshMainDrawingConfirmation();
            UpdateWorkflowButtons();
        };
        mainDrawingPanel.Visible = false;
        layout.Controls.Add(mainDrawingPanel, 0, 1);
        checkIn.CheckedChanged += (_, _) => RefreshMainDrawingReview();
        standardLibrary.CheckedChanged += (_, _) => RefreshMainDrawingReview();

        void AddValue(TextBox input, int column, int row)
        {
            mainDrawingPanel.Controls.Add(new Label { Text = input.AccessibleName, AutoSize = true, Anchor = AnchorStyles.Left }, column, row);
            mainDrawingPanel.Controls.Add(input, column + 1, row);
        }
    }

    internal void SetMainDrawing(ArchiveMainDrawingReview evidence)
    {
        mainDrawing = evidence;
        RefreshMainDrawingReview();
    }

    internal void InvalidateMainDrawingConfirmation(string message)
    {
        ConfirmedMainDrawing = null;
        RefreshMainDrawingConfirmation();
        confirmMainDrawing.Text = "需重核";
        SetSelectionHint(message);
        UpdateWorkflowButtons();
    }

    private void RefreshMainDrawingReview()
    {
        var project = projectSelector.SelectedProject;
        mainDrawingReview = IsProjectArchive && project != null
            ? mainDrawing?.ForProject(project.Id, project.Name, project.SerialNumbers) : null;
        if (!RequiresMainDrawingReview || !MainDrawingConfirmed) ConfirmedMainDrawing = null;
        mainDrawingPanel.Visible = RequiresMainDrawingReview;
        AcceptButton = IsProjectArchive ? null : execute;
        if (!RequiresMainDrawingReview)
        {
            UpdateWorkflowButtons();
            return;
        }

        var review = mainDrawingReview;
        SetMainDrawingValue(mainDrawingProject, project?.Name, "未填写");
        SetMainDrawingValue(mainDrawingSerial, review?.Serial, "未能确认唯一序列号");
        SetMainDrawingValue(mainDrawingIdentity, mainDrawing?.Name, "无法读取");
        UpdateMainDrawingField(mainDrawingMaterialName, materialNameCheck, mainDrawing?.MaterialName, review?.MaterialNameCheck);
        UpdateMainDrawingField(mainDrawingNumber, drawingNumberCheck, mainDrawing?.DrawingNumber,
            review?.DrawingNumberCheck, review?.UsesModelForNumber == true);
        UpdateMainDrawingField(mainDrawingModel, modelCheck, mainDrawing?.Model, review?.ModelCheck,
            review?.UsesModelForNumber == false && review.ModelCheck == ArchiveMainDrawingFieldCheck.Empty);
        RefreshMainDrawingConfirmation();
        UpdateWorkflowButtons();
    }

    private bool CanConfirmMainDrawing() =>
        RequiresMainDrawingReview && mainDrawingReview?.DocumentLoaded == true
        && projectSelector.SelectedProject?.CanSubmitArchive == true
        && !workflowDisplayOnly && !workflowFinished && !MainDrawingConfirmed;

    private void RefreshMainDrawingConfirmation()
    {
        var review = mainDrawingReview;
        var warning = review?.HasWarning == true;
        mainDrawingPanel.BackColor = warning ? Color.FromArgb(255, 236, 215) : Color.FromArgb(224, 239, 252);
        mainDrawingPanel.ForeColor = warning ? Color.FromArgb(137, 52, 16) : Color.FromArgb(25, 65, 100);
        var prompt = review == null ? "请选择目标项目，再核对本次主图。"
            : !review.DocumentLoaded ? "无法读取当前主图，请回到 SOLIDWORKS 核对图档。"
            : warning ? "重点核对主图 · 请检查标记的字段"
            : "主图信息匹配 · 请人工确认";
        if (MainDrawingConfirmed) prompt = warning ? "已确认主图 · 请注意标记的字段" : "已确认主图 · 可以提交";
        if (review?.UsesModelForNumber == true) prompt += " · 使用型号核对序列号";
        mainDrawingPanel.AccessibleDescription = confirmMainDrawing.AccessibleDescription = prompt;
        standardLibraryTip.SetToolTip(mainDrawingPanel, prompt);
        standardLibraryTip.SetToolTip(confirmMainDrawing, prompt);
        confirmMainDrawing.Text = MainDrawingConfirmed ? "已确认" : review == null ? "请选择项目"
            : !review.DocumentLoaded ? "主图未加载" : "确认";
        confirmMainDrawing.Enabled = CanConfirmMainDrawing();
        if (!workflowDisplayOnly) operationCancel.Text = warning ? "返回核对" : "取消存档";
    }

    private static TextBox MainDrawingValue(string label) =>
        new TextBox { Dock = DockStyle.Fill, AccessibleName = label, ReadOnly = true, TabStop = false,
            Margin = new Padding(2), ForeColor = SystemColors.WindowText };

    private static Label MainDrawingBadge() => new Label
    {
        AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(3, 2, 3, 2), Margin = new Padding(2)
    };

    private void SetMainDrawingValue(TextBox field, string value, string placeholder)
    {
        field.Text = string.IsNullOrWhiteSpace(value) ? placeholder : value;
        field.Select(0, 0);
        standardLibraryTip.SetToolTip(field, field.Text);
    }

    private void UpdateMainDrawingField(TextBox field, Label badge, string value, ArchiveMainDrawingFieldCheck? check, bool displayOnly = false)
    {
        SetMainDrawingValue(field, value, value == null ? "无法读取" : "未填写");
        badge.Text = check switch
        {
            ArchiveMainDrawingFieldCheck.Match => "✓ 匹配",
            ArchiveMainDrawingFieldCheck.Mismatch => "⚠ 不符",
            ArchiveMainDrawingFieldCheck.Empty when badge == drawingNumberCheck => "用型号核对",
            ArchiveMainDrawingFieldCheck.Empty => displayOnly ? string.Empty : "⚠ 未填写",
            ArchiveMainDrawingFieldCheck.Unreadable => "⚠ 无法读取",
            ArchiveMainDrawingFieldCheck.ProjectValueMissing => "⚠ 项目待核对",
            _ => "待核对"
        };
        var warning = !displayOnly && check.HasValue && check != ArchiveMainDrawingFieldCheck.Match;
        var matched = check == ArchiveMainDrawingFieldCheck.Match;
        field.BackColor = warning ? Color.FromArgb(255, 247, 238) : SystemColors.Window;
        field.ForeColor = warning ? Color.FromArgb(137, 52, 16) : SystemColors.WindowText;
        badge.ForeColor = warning ? Color.FromArgb(137, 52, 16) :
            matched ? PdmTaskPaneControl.AuthenticatedUserDeepAccentColor : SystemColors.GrayText;
        badge.BackColor = warning ? Color.FromArgb(255, 216, 172) : Color.Transparent;
        standardLibraryTip.SetToolTip(badge, badge.Text);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (IsProjectArchive && keyData == Keys.Enter && !(ActiveControl is Button))
            return true;
        return base.ProcessDialogKey(keyData);
    }
}
