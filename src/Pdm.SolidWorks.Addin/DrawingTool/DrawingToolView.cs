using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed class DrawingToolView : UserControl
{
    private readonly DrawingToolRunner runner;
    private readonly DrawingToolPreferences preferences;
    private readonly List<FileChoice> files = new List<FileChoice>();
    private readonly List<Button> browseButtons = new List<Button>();
    private readonly List<RowStyle> buttonRows = new List<RowStyle>();
    private readonly List<ColumnStyle> buttonColumns = new List<ColumnStyle>();
    private readonly Dictionary<float, Font> compactButtonFonts = new Dictionary<float, Font>();
    private Size actionButtonSize;
    private readonly TreeView fileTree = new TreeView { Dock = DockStyle.Fill, CheckBoxes = true, HideSelection = false, ShowNodeToolTips = true };
    private readonly TextBox filter = TextField("筛选文件名或配置");
    private readonly Label selection = new Label { AutoSize = true, Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft, Text = "已选 0 个零件", Margin = new Padding(0, 0, 6, 0) };
    private readonly CheckBox enabledTool = Check("启用工程图工具");
    private readonly Button add = Button("添加文件");
    private readonly Button readCurrent = Button("读取设计树");
    private readonly Button remove = Button("移除勾选");
    private readonly Button generate = Button("生成草稿");
    private readonly Button check = Button("检查图纸");
    private readonly Button save = Button("保存方案");
    private readonly Button moreSettings = Button("更多设置");
    private readonly Button stop = Button("停止");
    private readonly Button selectFiles = Button("选择图档");
    private readonly Button selectVisible = Button("勾选可见");
    private readonly Button clearVisible = Button("取消可见");
    private readonly Button confirmFiles = Button("确定");
    private readonly Button cancelFiles = Button("取消");
    private readonly ComboBox classification = Select("物料分类");
    private readonly Label selectionStatus = Label("");
    private readonly Label dialogSelectionCount = Label("");
    private string systemTemplate;
    private bool displayingSystemTemplate;
    private bool changingTemplateDisplay;
    private Form selectionDialog;
    private TableLayoutPanel selectionLayout;
    private int designEpoch;
    private readonly ComboBox preset = Select("出图方案", true);
    private readonly TextBox template = TextField("工程图模板");
    private readonly ComboBox projection = Select("三视图投影法");
    private readonly ComboBox scale = Select("图纸比例");
    private readonly ComboBox sameName = Select("同名文件处理");
    private readonly CheckBox iso = Check("添加轴测图");
    private readonly CheckBox autoLayout = Check("自动排版");
    private readonly CheckBox annotate = Check("启用标注");
    private readonly ComboBox dimensionMode = Select("标注方式");
    private readonly TextBox draftingStandard = TextField("制图标准文件");
    private readonly CheckBox autoCheck = Check("生成后自检");
    private const int ProgressHeight = 20;
    private const int ProgressGap = 2;
    private readonly PdmQuantityProgressBar progress = new PdmQuantityProgressBar(compact: true) { Dock = DockStyle.Fill };
    private readonly DrawingElapsedClock clock = new DrawingElapsedClock();
    private readonly Label status = Label("请选择要出图或检查的图档。");
    private string batchSummary;
    private string compactBatchSummary;
    private Panel settingsViewport;
    private TableLayoutPanel settingsForm;
    private RowStyle settingsRow;
    private bool showSettings;
    private readonly DataGridView results = new DataGridView
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders,
        BackgroundColor = SystemColors.Window, AccessibleName = "工程图处理结果"
    };
    private readonly Dictionary<string, DataGridViewRow> resultByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly DataGridViewCellStyle successStyle = new DataGridViewCellStyle
    {
        ForeColor = Color.DarkGreen, SelectionForeColor = Color.DarkGreen, SelectionBackColor = Color.Honeydew
    };
    private CancellationTokenSource stopSource;
    private bool synchronizing;
    private bool shuttingDown;
    private bool allowRun;
    private bool readingCurrent;
    private FileChoice currentDesign;

    internal DrawingToolView(DrawingToolRunner runner)
    {
        this.runner = runner;
        preferences = DrawingToolPreferences.Load();
        AccessibleName = "工程图工具";
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 8.5F);
        Controls.Add(BuildLayout());
        selectionLayout = BuildSelectionLayout();
        projection.Items.AddRange(new object[] { "按模板", "第一角", "第三角" });
        scale.Items.AddRange(DrawingAnnotationRules.ScaleOptions());
        dimensionMode.Items.AddRange(new object[] { "模型优先并补标", "仅导入模型标记" });
        sameName.Items.AddRange(new object[] { "保留原图并另存", "跳过同名文件" });
        preset.Items.AddRange(preferences.Presets.Select(item => (object)item.Name).ToArray());
        preset.Text = preferences.SelectedName ?? preferences.Presets[0].Name;
        enabledTool.Checked = preferences.Enabled;
        allowRun = preferences.Enabled;
        ApplyPreset();
        template.TextChanged += (_, _) =>
        {
            if (!changingTemplateDisplay) displayingSystemTemplate = string.IsNullOrWhiteSpace(template.Text);
        };
        enabledTool.CheckedChanged += (_, _) => SetEnabled();
        annotate.CheckedChanged += (_, _) => UpdateDimensionMode();
        preset.SelectionChangeCommitted += (_, _) => ApplyPreset();
        selectFiles.Click += (_, _) => ShowFileSelection();
        classification.Items.AddRange(new object[] { "全部分类", "非标件", "标准件", "未归类", "其他分类" });
        classification.SelectedIndex = 0;
        classification.SelectionChangeCommitted += (_, _) => RenderFiles();
        selectVisible.Click += (_, _) => SetVisibleSelection(null, true);
        clearVisible.Click += (_, _) => SetVisibleSelection(null, false);
        add.Click += async (_, _) => await runner.RunOnTaskPaneAsync(() => ChooseFilesAsync(false));
        readCurrent.Click += (_, _) => ReadCurrentDesign();
        check.Click += async (_, _) => await runner.RunOnTaskPaneAsync(() => ChooseFilesAsync(true));
        generate.Click += async (_, _) => await runner.RunOnTaskPaneAsync(GenerateAsync);
        save.Click += (_, _) => SavePreset();
        stop.Click += (_, _) => RequestStop();
        SetActionButtonSize(new Size(80, 30));
        filter.TextChanged += (_, _) => RenderFiles();
        fileTree.AfterCheck += (_, e) => ChangeCheck(e.Node);
        remove.Click += (_, _) =>
        {
            RemoveSelected(files);
            RenderFiles();
        };
        UpdateCommands();
    }

    private Control BuildLayout()
    {
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 7, RowCount = 5 };
        PdmTaskPaneControl.ConfigureStructureActionColumns(content);
        content.RowStyles.Add(ActionRow());
        settingsRow = new RowStyle(SizeType.Absolute, 0);
        content.RowStyles.Add(settingsRow);
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, ProgressHeight + 2 * ProgressGap));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        AddToolbarButton(selectFiles, 0);
        PdmTaskPaneControl.ConfigurePrimaryToolbarButton(generate);
        AddToolbarButton(generate, 2);
        AddToolbarButton(check, 4);
        var lastAction = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 1, 0, 1) };
        foreach (var button in new[] { moreSettings, stop })
        {
            button.Dock = DockStyle.Fill;
            button.AutoSize = false;
            button.Margin = Padding.Empty;
            lastAction.Controls.Add(button);
        }
        content.Controls.Add(lastAction, 6, 0);

        settingsViewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Visible = false, Margin = Padding.Empty };
        settingsForm = BuildSettings();
        settingsViewport.Controls.Add(settingsForm);
        content.Controls.Add(settingsViewport, 0, 1);
        content.SetColumnSpan(settingsViewport, 7);
        moreSettings.Click += (_, _) =>
        {
            showSettings = !showSettings;
            moreSettings.Text = moreSettings.AccessibleName = showSettings ? "收起设置" : "更多设置";
            settingsViewport.Visible = showSettings;
            UpdateSettingsHeight();
        };

        var summary = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 3, RowCount = 1 };
        summary.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        summary.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        summary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        status.TextAlign = ContentAlignment.MiddleRight;
        status.Margin = Padding.Empty;
        summary.SizeChanged += (_, _) =>
        {
            if (batchSummary != null && (status.Text == batchSummary || status.Text == compactBatchSummary))
                FitBatchSummary();
        };
        summary.Controls.Add(selection, 0, 0);
        summary.Controls.Add(clock, 1, 0);
        summary.Controls.Add(status, 2, 0);
        content.Controls.Add(summary, 0, 2);
        content.SetColumnSpan(summary, 7);

        progress.Margin = new Padding(0, ProgressGap, 0, ProgressGap);
        content.Controls.Add(progress, 0, 3);
        content.SetColumnSpan(progress, 7);
        ConfigureResults();
        results.Margin = Padding.Empty;
        content.Controls.Add(results, 0, 4);
        content.SetColumnSpan(results, 7);
        SizeChanged += (_, _) => UpdateSettingsHeight();
        return content;

        void AddToolbarButton(Button button, int column)
        {
            button.Dock = DockStyle.Fill;
            button.AutoSize = false;
            button.Margin = new Padding(0, 1, 0, 1);
            content.Controls.Add(button, column, 0);
        }
    }

    private void UpdateSettingsHeight()
    {
        if (settingsRow == null || settingsForm == null) return;
        var actionHeight = actionButtonSize.Height > 0 ? actionButtonSize.Height : 30;
        var rowHeight = actionHeight + 2;
        var extra = 0;
        // 按实际字体测量两个开关组，窄窗下可换行，同时给结果栏留出滚动空间。
        foreach (var index in new[] { 2, settingsForm.RowCount - 1 })
        {
            if (settingsForm.GetControlFromPosition(1,index) is not FlowLayoutPanel options) continue;
            var width = Math.Max(1,ClientSize.Width - (int)settingsForm.ColumnStyles[0].Width -
                SystemInformation.VerticalScrollBarWidth);
            var groupHeight = Math.Max(rowHeight,options.GetPreferredSize(new Size(width,0)).Height);
            if (index<settingsForm.RowCount-1) settingsForm.RowStyles[index].Height=groupHeight;
            extra += groupHeight-rowHeight;
        }
        settingsForm.Height = rowHeight * settingsForm.RowCount + extra;
        var available = ClientSize.Height - rowHeight - LogicalToDeviceUnits(124 + ProgressHeight + 2 * ProgressGap);
        var height = showSettings ? Math.Min(settingsForm.Height, Math.Max(LogicalToDeviceUnits(48), available)) : 0;
        if (settingsRow.Height != height) settingsRow.Height = height;
    }

    private TableLayoutPanel BuildSelectionLayout()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(8) };
        layout.RowStyles.Add(ActionRow());
        layout.RowStyles.Add(ActionRow());
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        layout.RowStyles.Add(ActionRow());
        layout.Controls.Add(Buttons(readCurrent, add, remove), 0, 0);

        var filters = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty };
        filters.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
        filters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        filters.ColumnStyles.Add(ActionColumn());
        filters.ColumnStyles.Add(ActionColumn());
        SetTextHintOnHandleCreated(filter, "文件名或配置");
        filters.Controls.Add(classification, 0, 0);
        filters.Controls.Add(filter, 1, 0);
        filters.Controls.Add(selectVisible, 2, 0);
        filters.Controls.Add(clearVisible, 3, 0);
        layout.Controls.Add(filters, 0, 1);
        layout.Controls.Add(fileTree, 0, 2);
        var feedback = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        feedback.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        feedback.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        dialogSelectionCount.TextAlign = ContentAlignment.MiddleRight;
        feedback.Controls.Add(selectionStatus, 0, 0);
        feedback.Controls.Add(dialogSelectionCount, 1, 0);
        layout.Controls.Add(feedback, 0, 3);

        PdmTaskPaneControl.ConfigurePrimaryToolbarButton(confirmFiles);
        confirmFiles.DialogResult = DialogResult.OK;
        cancelFiles.DialogResult = DialogResult.Cancel;
        var actions = Buttons(cancelFiles, confirmFiles);
        actions.FlowDirection = FlowDirection.RightToLeft;
        layout.Controls.Add(actions, 0, 4);
        return layout;
    }

    private void ShowFileSelection()
    {
        if (selectionDialog != null || stopSource != null || readingCurrent || !allowRun) return;
        var epoch = designEpoch;
        var savedDesignIndex = files.IndexOf(currentDesign);
        var savedFiles = files.Select(file => file.Copy()).ToArray();
        using var dialog = new Form
        {
            Text = "选择图档",
            ShowInTaskbar = false, MinimizeBox = false, Font = Font,
            AutoScaleMode = AutoScaleMode.Dpi, AcceptButton = confirmFiles, CancelButton = cancelFiles
        };
        DialogWindowSizing.FitPropertyDialog(dialog, Handle, 460, 760);
        dialog.Controls.Add(selectionLayout);
        selectionDialog = dialog;
        selectionStatus.Text = "";
        dialog.Shown += (_, _) =>
        {
            if (currentDesign == null) ReadCurrentDesign();
        };
        dialog.FormClosing += (_, args) =>
        {
            if (!shuttingDown && (readingCurrent || stopSource != null))
            {
                args.Cancel = true;
                RequestStop();
            }
        };
        RenderFiles();
        UpdateCommands();
        try
        {
            var confirmed = dialog.ShowDialog(this) == DialogResult.OK;
            if (!confirmed && !shuttingDown)
            {
                files.Clear();
                files.AddRange(savedFiles);
                currentDesign = savedDesignIndex >= 0 ? files[savedDesignIndex] : null;
                if (epoch != designEpoch) DropCurrentDesign();
                RenderFiles();
            }
            else if (confirmed && !shuttingDown) PreviewSelection();
        }
        catch (Exception error) { ReportFailure("无法打开图档选择窗口，请重试。", error); }
        finally
        {
            dialog.Controls.Remove(selectionLayout);
            selectionDialog = null;
            if (!IsDisposed) UpdateCommands();
        }
    }

    internal void InvalidateCurrentDesign()
    {
        if (IsDisposed || shuttingDown) return;
        designEpoch++;
        DropCurrentDesign();
        if (selectionDialog != null) RenderFiles();
        else
        {
            UpdateSelection();
            if (stopSource == null && resultByPath.Values.Any(row => row.Tag is DrawingToolEvent { Kind: "pending" }))
                PreviewSelection();
        }
    }

    private void DropCurrentDesign()
    {
        if (currentDesign != null) files.Remove(currentDesign);
        currentDesign = null;
    }

    private TableLayoutPanel BuildSettings()
    {
        var form = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, RowCount = 9, Margin = Padding.Empty };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 77));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        form.ColumnStyles.Add(ActionColumn());
        for (var i = 0; i < form.RowCount - 1; i++) form.RowStyles.Add(ActionRow());
        form.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        AddRow(0, "工具开关", enabledTool);
        AddRow(1, "出图方案", preset, save);
        AddRow(2, "出图开关", WrapButtons(annotate, autoCheck));
        var viewOptions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        viewOptions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));
        viewOptions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
        viewOptions.Controls.Add(projection, 0, 0);
        viewOptions.Controls.Add(scale, 1, 0);
        AddRow(3, "标注方式", dimensionMode);
        AddRow(4, "投影 / 比例", viewOptions);
        AddRow(5, "同名图纸", sameName);
        SetTextHintOnHandleCreated(draftingStandard, DrawingAnnotationRules.DefaultStandardHint);
        SetTextHintOnHandleCreated(template, "工程图模板");
        AddRow(6, "工程图模板", template, Browse(DrawingSetupFile.Template));
        AddRow(7, "制图标准", draftingStandard, Browse(DrawingSetupFile.DraftingStandard));
        AddRow(8, "生成选项", WrapButtons(autoLayout, iso));
        return form;

        void AddRow(int index, string caption, Control control, Control action = null)
        {
            form.Controls.Add(Label(caption), 0, index);
            form.Controls.Add(control, 1, index);
            if (action == null) form.SetColumnSpan(control, 2);
            else
            {
                action.AutoSize = false;
                action.Dock = DockStyle.Fill;
                action.Margin = new Padding(2, 1, 2, 1);
                form.Controls.Add(action, 2, index);
            }
        }
    }

    private void ConfigureResults()
    {
        results.DefaultCellStyle = new DataGridViewCellStyle
        {
            Alignment = DataGridViewContentAlignment.MiddleCenter, WrapMode = DataGridViewTriState.True
        };
        results.EnableHeadersVisualStyles = false;
        results.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        results.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        results.ColumnHeadersDefaultCellStyle.Padding = new Padding(0, 4, 0, 4);
        results.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        results.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "图档", SortMode = DataGridViewColumnSortMode.NotSortable, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            DefaultCellStyle = new DataGridViewCellStyle
            {
                Alignment = DataGridViewContentAlignment.MiddleLeft, Padding = new Padding(LogicalToDeviceUnits(4), 0, 0, 0)
            }
        });
        results.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "状态", SortMode = DataGridViewColumnSortMode.NotSortable, Width = LogicalToDeviceUnits(68), AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        results.CellDoubleClick += (_, args) =>
        {
            if (args.RowIndex >= 0 && results.Rows[args.RowIndex].Tag is DrawingToolEvent item && !string.IsNullOrWhiteSpace(item.Output))
                OpenResultFile(item.Output);
        };
    }

    private void OpenResultFile(string path)
    {
        if (!File.Exists(path))
        {
            status.Text = "结果文件当前无法找到，请检查是否已被移动或删除。";
            return;
        }
        try { PdmAddin.RevealFileInExplorer(path); }
        catch (Exception error) { ReportFailure("无法定位结果文件，请在当前文档所在的文件夹中查看。", error); }
    }

    private void SetEnabled()
    {
        allowRun = enabledTool.Checked;
        preferences.Enabled = allowRun;
        SavePreferences();
        UpdateCommands();
    }

    private void ApplyPreset()
    {
        var plan = preferences.Presets.FirstOrDefault(p => string.Equals(p.Name, preset.Text, StringComparison.OrdinalIgnoreCase))
            ?? preferences.Presets[0];
        displayingSystemTemplate = string.IsNullOrWhiteSpace(plan.Template);
        DisplayTemplate(displayingSystemTemplate ? systemTemplate : plan.Template);
        projection.SelectedIndex = plan.Projection == "第一角" ? 1 : plan.Projection == "第三角" ? 2 : 0;
        scale.SelectedIndex = Math.Max(0, scale.Items.IndexOf(plan.Scale ?? ""));
        sameName.SelectedIndex = plan.SkipSameName ? 1 : 0;
        iso.Checked = plan.Isometric;
        autoLayout.Checked = plan.AutoLayout;
        draftingStandard.Text = plan.DraftingStandard ?? string.Empty;
        annotate.Checked = plan.AnnotationsEnabled;
        dimensionMode.SelectedIndex = plan.ImportOnly ? 1 : 0;
        autoCheck.Checked = plan.CheckAfter;
    }

    private DrawingToolOptions ReadOptions() => new DrawingToolOptions
    {
        Name = preset.Text.Trim(), Template = displayingSystemTemplate ? null : template.Text.Trim(),
        Projection = projection.SelectedIndex <= 0 ? "模板" : projection.Text,
        Scale = scale.Text, DraftingStandard = draftingStandard.Text.Trim(), AutoLayout = autoLayout.Checked,
        SkipSameName = sameName.SelectedIndex == 1, Isometric = iso.Checked,
        ImportDimensions = annotate.Checked, AutoDimension = annotate.Checked && dimensionMode.SelectedIndex == 0,
        CheckAfter = autoCheck.Checked, RestoreImportOnly = !annotate.Checked && dimensionMode.SelectedIndex == 1
    };

    private void SavePreset()
    {
        if (IsDisposed || stopSource != null || !allowRun) return;
        var plan = ReadOptions();
        if (plan.Name.Length == 0) { status.Text = "请填写出图方案名称。"; return; }
        var old = preferences.Presets.FindIndex(item => string.Equals(item.Name, plan.Name, StringComparison.OrdinalIgnoreCase));
        if (old < 0) preferences.Presets.Add(plan);
        else preferences.Presets[old] = plan;
        preferences.SelectedName = plan.Name;
        if (!SavePreferences()) return;
        preset.Items.Clear();
        preset.Items.AddRange(preferences.Presets.Select(item => (object)item.Name).ToArray());
        preset.Text = plan.Name;
        status.Text = "出图方案已保存在本机。";
    }

    private bool SavePreferences()
    {
        try { preferences.Save(); return true; }
        catch (Exception error) { ReportFailure("无法保存工程图工具配置，请检查本机目录权限。", error); return false; }
    }

    private async Task ChooseFilesAsync(bool drawings)
    {
        using var picker = new OpenFileDialog
        {
            Multiselect = true, CheckFileExists = true, Title = drawings ? "选择要自检的本地工程图" : "选择要出图的本地零件或总装",
            Filter = drawings ? "SOLIDWORKS 工程图|*.slddrw" : "SOLIDWORKS 零件和装配体|*.sldprt;*.sldasm"
        };
        if (picker.ShowDialog((IWin32Window)selectionDialog ?? this) != DialogResult.OK) return;
        var existing = new HashSet<string>(files.Select(file => file.Model.Path), StringComparer.OrdinalIgnoreCase);
        var paths = picker.FileNames.Distinct(StringComparer.OrdinalIgnoreCase).Where(path => drawings || !existing.Contains(path)).ToArray();
        if (paths.Length == 0) { selectionStatus.Text = "这些文件已在图档清单内。"; return; }
        await RunAsync(drawings ? "check" : "inspect", paths.Select(path => new DrawingToolInput { Path = path }).ToArray(), null);
    }

    private void ReadCurrentDesign()
    {
        if (readingCurrent || stopSource != null || IsDisposed) return;
        readingCurrent = true;
        selectionStatus.Text = "正在读取设计树…";
        UpdateCommands();
        try
        {
            if (IsDisposed || shuttingDown) return;
            var epoch = designEpoch;
            var model = runner.ReadCurrentDesign();
            if (epoch != designEpoch) return;
            DropCurrentDesign();
            currentDesign = new FileChoice(model);
            files.Insert(0, currentDesign);
            selectionStatus.Text = model.Warning ?? ("已读取 " + Path.GetFileName(model.Path) + " 的设计树。");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ReportFailure("无法读取设计树，请检查当前零件或装配体后重试。", error, selectionStatus); }
        finally
        {
            readingCurrent = false;
            if (!IsDisposed)
            {
                RenderFiles();
                UpdateCommands();
            }
        }
    }

    // 预览和实际出图共用文件身份。不同目录的同名文件可分别显示，同一文件多配置仍须先消除冲突。
    private DrawingToolInput[] SelectedInputs(out bool conflict)
    {
        var groups = Flatten(files).Where(file => file.Selected && file.Eligible)
            .GroupBy(file => file.Model.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        conflict = groups.Any(group => group.Select(file => file.Model.Configuration).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any());
        return groups.Select(group => new DrawingToolInput
        {
            Path = group.Key, Configuration = group.First().Model.Configuration
        }).ToArray();
    }

    private const string ConfigurationConflict = "同一零件勾选了多个配置，请在设计树中取消勾选本次无需出图的实例。";

    private void PreviewSelection()
    {
        var inputs = SelectedInputs(out var conflict);
        ShowPending(inputs, false);
        status.Text = conflict ? ConfigurationConflict : inputs.Length == 0 ? "请选择图档。" : "待生成 " + inputs.Length;
    }

    private async Task GenerateAsync()
    {
        var inputs = SelectedInputs(out var conflict);
        if (conflict) { status.Text = ConfigurationConflict; return; }
        await RunAsync("generate", inputs, ReadOptions());
    }

    private void ShowPending(DrawingToolInput[] inputs, bool checking)
    {
        progress.SetProgress(0, inputs.Length);
        var caption = checking ? "待检查" : "待生成";
        if (results.Rows.Count == inputs.Length && inputs.Select((input, i) =>
                results.Rows[i].Tag is DrawingToolEvent { Kind: "pending" } prior &&
                string.Equals(prior.Path, input.Path, StringComparison.OrdinalIgnoreCase) &&
                prior.Status == caption).All(same => same)) return;
        results.SuspendLayout();
        try
        {
            resultByPath.Clear();
            results.Rows.Clear();
            var rows = new List<DataGridViewRow>(inputs.Length);
            foreach (var input in inputs)
            {
                if (resultByPath.ContainsKey(input.Path)) continue;
                var row = new DataGridViewRow { Tag = new DrawingToolEvent { Kind = "pending", Path = input.Path, Status = caption } };
                row.CreateCells(results, Path.GetFileName(input.Path), caption);
                row.Cells[0].ToolTipText = input.Path;
                rows.Add(row);
                resultByPath.Add(input.Path, row);
            }
            if (rows.Count != 0) results.Rows.AddRange(rows.ToArray());
            results.ClearSelection();
        }
        finally { results.ResumeLayout(true); }
    }

    private async Task RunAsync(string operation, DrawingToolInput[] items, DrawingToolOptions options)
    {
        if (stopSource != null || readingCurrent || !allowRun || items.Length == 0) return;
        var inspecting = operation == "inspect";
        using var cancel = new CancellationTokenSource();
        stopSource = cancel;
        UpdateCommands();
        try
        {
            if (cancel.IsCancellationRequested || IsDisposed) return;
            if (inspecting) selectionStatus.Text = "正在读取图档…";
            else
            {
                batchSummary = compactBatchSummary = null;
                progress.SetProgress(0, items.Length);
                clock.StartClock();
                status.Text = operation == "generate" ? "正在核对出图模板…" : "正在准备当前 SOLIDWORKS 会话中的任务。";
            }
            var previouslySelected = inspecting
                ? new HashSet<string>(Flatten(files).Where(file => file.Selected).Select(file => file.Model.Path), StringComparer.OrdinalIgnoreCase)
                : null;
            // Runner 已在窗格 STA 上逐件回调。首件预检通过后再切换结果，取消重选模板保留原清单。
            IProgress<DrawingToolEvent> observer = inspecting
                ? new CallbackProgress<DrawingToolEvent>(item => ObserveSelection(item, previouslySelected))
                : new CallbackProgress<DrawingToolEvent>(item =>
                {
                    if (IsDisposed || shuttingDown) return;
                    if (item.Kind == "progress" && item.Completed == 0) ShowPending(items, operation == "check");
                    Observe(item);
                });
            var request = new DrawingToolRequest { Operation = operation, Files = items, Options = options };
            if (operation == "generate") request.SelectReplacement = kind => ChooseSetupFile(kind, true);
            await runner.RunAsync(request, observer, cancel.Token);
        }
        catch (OperationCanceledException) { if (!IsDisposed) (inspecting ? selectionStatus : status).Text = "任务已停止。"; }
        catch (Exception error) { ReportFailure("工程图任务无法启动，请检查本机目录和 SOLIDWORKS 安装。", error, inspecting ? selectionStatus : null); }
        finally
        {
            stopSource = null;
            if (!IsDisposed)
            {
                if (inspecting) RenderFiles();
                else clock.StopClock();
                UpdateCommands();
            }
        }
    }

    private void Observe(DrawingToolEvent item)
    {
        if (IsDisposed || shuttingDown) return;
        if (item.Kind == "progress" && item.Completed == 0 && !string.IsNullOrWhiteSpace(item.DefaultTemplate))
        {
            if (displayingSystemTemplate) DisplayTemplate(systemTemplate = item.DefaultTemplate);
        }
        if (item.Total > 0)
        {
            progress.SetProgress(item.Completed, item.Total);
        }
        if (item.Kind != "item" && item.Kind != "done")
            status.Text = item.Message ?? (item.Completed + " / " + item.Total + " 已处理");
        if (item.Kind == "progress")
        {
            // 下一件可能长时间占用宿主线程。仅绘制已失效区域，避免处理无关消息。
            progress.Update();
            status.Update();
            results.Update();
        }
        if (item.Kind == "item") AddResult(item);
        if (item.Kind != "done") return;

        clock.StopClock();
        var completed = item.Status == "stopped" ? "已停止" : "已完成";
        var rows = results.Rows.Cast<DataGridViewRow>().Select(row => row.Tag).OfType<DrawingToolEvent>().Where(row => row.Kind == "item").ToArray();
        if (rows.Length == 0)
        {
            ShowBatchSummary(item, completed, "已处理 " + item.Completed + " / " + progress.Maximum);
            return;
        }
        var succeeded = rows.Count(row => row.Succeeded);
        var skipped = rows.Count(row => row.Status == "skipped");
        var failed = rows.Length - succeeded - skipped;
        ShowBatchSummary(item, completed, "成功 " + succeeded
            + (failed > 0 ? " / 失败 " + failed : string.Empty)
            + (skipped > 0 ? " / 跳过 " + skipped : string.Empty));
    }

    private void ShowBatchSummary(DrawingToolEvent batch, string completed, string counts)
    {
        // done 为整批计时，包含准备和自检。单件时间相加会漏掉准备阶段。
        var duration = DrawingElapsedClock.Duration(batch.ElapsedMilliseconds);
        batchSummary = "耗时 " + duration + "　" + completed + " · " + counts;
        compactBatchSummary = "耗时" + duration + " " + (batch.Status == "stopped" ? "已停止 " : "")
            + counts.Replace(" ", "").Replace("/", " ");
        FitBatchSummary();
    }

    private void FitBatchSummary()
    {
        status.Text = TextRenderer.MeasureText(batchSummary, status.Font).Width <= status.Parent.ClientSize.Width - selection.Width - selection.Margin.Horizontal
            ? batchSummary : compactBatchSummary;
    }

    private void ObserveSelection(DrawingToolEvent item, HashSet<string> selectedPaths)
    {
        if (IsDisposed || shuttingDown || selectionDialog == null) return;
        if (item.Kind == "model" && item.Model != null)
        {
            var choice = new FileChoice(item.Model);
            foreach (var file in Flatten(new[] { choice }).Where(file => file.Eligible))
                file.Selected = selectedPaths.Add(file.Model.Path);
            files.Add(choice);
        }
        else if (item.Kind == "error" || item.Status == "failed")
            selectionStatus.Text = item.Message;
        else if (item.Kind == "done")
        {
            if (item.Status == "stopped") selectionStatus.Text = "已停止读取图档。";
            else if (selectionStatus.Text == "正在读取图档…") selectionStatus.Text = "图档已读取。";
        }
    }

    private void AddResult(DrawingToolEvent item)
    {
        var findings = item.Findings ?? Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(item.Path) || !resultByPath.TryGetValue(item.Path, out var row)) return;
        var output = !string.IsNullOrWhiteSpace(item.Output);
        var path = output ? item.Output : item.Path;
        row.Tag = item;
        row.Cells[0].Value = Path.GetFileName(path);
        row.Cells[0].ToolTipText = output ? path + Environment.NewLine + "双击定位文件" : path;
        row.Cells[1].Value = item.ResultCaption;
        row.Cells[1].Style = item.Succeeded ? successStyle : null;
        var receipt = new[] { item.Message }
            .Concat(findings).Where(value => !string.IsNullOrWhiteSpace(value));
        row.Cells[1].ToolTipText = string.Join(Environment.NewLine, receipt);
    }

    private void RenderFiles()
    {
        synchronizing = true;
        fileTree.BeginUpdate();
        try
        {
            var current = fileTree.SelectedNode?.Tag;
            var firstVisible = fileTree.TopNode?.Tag;
            fileTree.Nodes.Clear();
            foreach (var item in files)
            {
                var node = CreateNode(item, filter.Text.Trim(), classification.SelectedIndex);
                if (node != null) fileTree.Nodes.Add(node);
            }
            fileTree.ExpandAll();
            fileTree.SelectedNode = FindNode(fileTree.Nodes, current) ?? (fileTree.Nodes.Count == 0 ? null : fileTree.Nodes[0]);
            var restoredTop = FindNode(fileTree.Nodes, firstVisible);
            if (restoredTop != null) fileTree.TopNode = restoredTop;
        }
        finally { fileTree.EndUpdate(); synchronizing = false; }
        UpdateSelection();
    }

    private static TreeNode FindNode(TreeNodeCollection nodes, object item)
    {
        if (item == null) return null;
        foreach (TreeNode node in nodes)
        {
            if (ReferenceEquals(node.Tag, item)) return node;
            var child = FindNode(node.Nodes, item);
            if (child != null) return child;
        }
        return null;
    }

    private static TreeNode CreateNode(FileChoice item, string search, int category)
    {
        var children = item.Children.Select(child => CreateNode(child, search, category)).Where(node => node != null).ToArray();
        var text = FileCaption(item.Model);
        var matches = category == 0 || item.Eligible && category == (int)item.Model.Classification;
        if (children.Length == 0 && (!matches || text.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0)) return null;
        var hint = item.Model.Warning ?? (item.Eligible ? item.Model.Classification switch
        {
            DrawingPartClassification.Standard => "标准件",
            DrawingPartClassification.NonStandard => "非标件",
            DrawingPartClassification.Other => "其他分类",
            _ => "未归类"
        } : null);
        var node = new TreeNode(text) { Tag = item, Checked = item.Eligible && item.Selected,
            ToolTipText = item.Model.Path + (string.IsNullOrWhiteSpace(hint) ? "" : Environment.NewLine + hint) };
        node.Nodes.AddRange(children);
        UpdateBranchCheck(node);
        return node;
    }

    private static string FileCaption(DrawingToolModel item) =>
        Path.GetFileName(item.Path) + (string.IsNullOrWhiteSpace(item.Configuration) ? "" : "  [" + item.Configuration + "]");

    private void ChangeCheck(TreeNode node)
    {
        if (synchronizing || stopSource != null) return;
        SetVisibleSelection(node, node.Checked);
    }

    private void SetVisibleSelection(TreeNode node, bool selected)
    {
        var top = fileTree.TopNode;
        synchronizing = true;
        fileTree.BeginUpdate();
        try
        {
            if (node == null)
            {
                foreach (TreeNode root in fileTree.Nodes) SetSubtreeSelection(root, selected);
            }
            else
            {
                SetSubtreeSelection(node, selected);
                for (var parent = node.Parent; parent != null; parent = parent.Parent) UpdateBranchCheck(parent);
            }
            if (top != null && fileTree.TopNode != top) fileTree.TopNode = top;
        }
        finally { fileTree.EndUpdate(); synchronizing = false; }
        UpdateSelection();
    }

    private static void SetSubtreeSelection(TreeNode node, bool selected)
    {
        foreach (TreeNode child in node.Nodes) SetSubtreeSelection(child, selected);
        var item = (FileChoice)node.Tag;
        if (item.Eligible) item.Selected = node.Checked = selected;
        else if (node.Nodes.Count == 0) node.Checked = false;
        else UpdateBranchCheck(node);
    }

    private static void UpdateBranchCheck(TreeNode node)
    {
        if (node.Nodes.Count == 0) return;
        var selectable = node.Nodes.Cast<TreeNode>().Where(child => ((FileChoice)child.Tag).HasSelectableFiles).ToArray();
        node.Checked = selectable.Length > 0 && selectable.All(child => child.Checked);
    }

    private void UpdateSelection()
    {
        var eligible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Flatten(files).Where(file => file.Eligible))
        {
            eligible.Add(file.Model.Path);
            if (file.Selected) selected.Add(file.Model.Path);
        }
        var count = eligible.Count;
        var picked = selected.Count;
        dialogSelectionCount.Text = "已选 " + picked + "/" + count + " 个零件";
        selection.Text = "已选 " + picked + " 个零件";
        var ready = stopSource == null && !readingCurrent && allowRun && picked > 0;
        generate.Enabled = ready;
        remove.Enabled = ready;
    }

    private static IEnumerable<FileChoice> Flatten(IEnumerable<FileChoice> collection)
    {
        foreach (var item in collection)
        {
            yield return item;
            foreach (var child in Flatten(item.Children)) yield return child;
        }
    }

    private static void RemoveSelected(List<FileChoice> items)
    {
        items.RemoveAll(item => item.Selected && item.Eligible);
        foreach (var item in items) RemoveSelected(item.Children);
    }

    private void UpdateDimensionMode() => dimensionMode.Enabled = stopSource==null && !readingCurrent && allowRun && annotate.Checked;

    private void UpdateCommands()
    {
        var idle = stopSource == null && !readingCurrent;
        readCurrent.Enabled = idle;
        enabledTool.Enabled = idle;
        foreach (var control in new Control[] { selectFiles, add, remove, generate, check, save, fileTree, filter, classification,
            selectVisible, clearVisible, confirmFiles, preset, template,
            projection, scale, sameName, iso, autoLayout, annotate, draftingStandard, autoCheck }) control.Enabled = idle && allowRun;
        UpdateDimensionMode();
        foreach (var button in browseButtons) button.Enabled = idle && allowRun;
        var running = stopSource != null && selectionDialog == null;
        moreSettings.Visible = !running;
        stop.Visible = running;
        stop.Enabled = stopSource != null && !stopSource.IsCancellationRequested;
        UpdateSelection();
    }

    private void RequestStop()
    {
        if (stopSource == null) return;
        stopSource.Cancel();
        stop.Enabled = false;
        (selectionDialog == null ? status : selectionStatus).Text = "正在停止，当前文件处理结束后停止。";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            shuttingDown = true;
            stopSource?.Cancel();
            selectionDialog?.Close();
            selectionLayout?.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            foreach (var font in compactButtonFonts.Values) font.Dispose();
            compactButtonFonts.Clear();
        }
    }

    private void ReportFailure(string fallback, Exception error, Label target = null)
    {
        PluginDiagnosticLog.Record("工程图工具", error.ToString());
        if (!IsDisposed && !shuttingDown)
        {
            var message = error is DrawingToolAccessException || error is DrawingToolException || error is DrawingSessionException
                ? error.Message : fallback;
            (target ?? status).Text = message;
        }
    }

    private Button Browse(DrawingSetupFile kind)
    {
        var button = Button("浏览");
        browseButtons.Add(button);
        button.Click += (_, _) =>
        {
            if (allowRun && stopSource == null) ChooseSetupFile(kind, false);
        };
        return button;
    }

    private string ChooseSetupFile(DrawingSetupFile kind, bool replacing)
    {
        if (IsDisposed || shuttingDown || stopSource?.IsCancellationRequested == true) return null;
        var isTemplate = kind == DrawingSetupFile.Template;
        var label = isTemplate ? "工程图模板" : "制图标准";
        if (replacing) status.Text = label + "不可用，请重新选择。";
        using var dialog = new OpenFileDialog
        {
            Title = replacing ? label + "不可用，请重新选择" : "选择" + label,
            Filter = isTemplate ? "工程图模板|*.drwdot" : "SOLIDWORKS 制图标准|*.sldstd",
            CheckFileExists = true, RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK || IsDisposed || shuttingDown) return null;
        if (isTemplate)
        {
            displayingSystemTemplate = false;
            DisplayTemplate(dialog.FileName);
        }
        else draftingStandard.Text = dialog.FileName;
        return dialog.FileName;
    }

    internal void RefreshSystemTemplate()
    {
        if (stopSource != null || shuttingDown || readingCurrent) return;
        try
        {
            systemTemplate = runner.ReadSystemTemplate();
            if (displayingSystemTemplate) DisplayTemplate(systemTemplate);
        }
        catch (Exception error) { PluginDiagnosticLog.Record("工程图模板", error.ToString()); }
    }

    private void DisplayTemplate(string path)
    {
        changingTemplateDisplay = true;
        try { template.Text = path ?? string.Empty; }
        finally { changingTemplateDisplay = false; }
    }

    private static void SetTextHintOnHandleCreated(TextBox field, string text) =>
        field.HandleCreated += (_, _) => SendMessage(field.Handle, 0x1501, IntPtr.Zero, text);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, string lParam);

    private static Button Button(string text)
    {
        var button = new Button { Text = text, AccessibleName = text };
        PdmTaskPaneControl.ConfigureStructureToolbarButton(button);
        button.Dock = DockStyle.None;
        button.AutoEllipsis = false;
        button.AutoSize = false;
        button.Size = new Size(80, 30);
        button.Margin = new Padding(2, 1, 2, 1);
        return button;
    }

    internal void SetActionButtonSize(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0 || size == actionButtonSize) return;
        actionButtonSize = size;
        SuspendLayout();
        try
        {
            foreach (var button in new[] { selectFiles, add, readCurrent, remove, selectVisible, clearVisible, confirmFiles, cancelFiles,
                generate, check, stop, moreSettings, save }.Concat(browseButtons))
            {
                button.AutoSize = false;
                button.Size = size;
                button.Font = FitButtonFont(button.Text, size.Width - 10);
            }
            foreach (var row in buttonRows) row.Height = size.Height + 2;
            foreach (var column in buttonColumns) column.Width = size.Width + 4;
            UpdateSettingsHeight();
        }
        finally { ResumeLayout(true); }
    }

    private Font FitButtonFont(string caption, int width)
    {
        var font = Font;
        for (var points = Font.Size - 0.25F; points >= 6F &&
            TextRenderer.MeasureText(caption, font, Size.Empty, TextFormatFlags.SingleLine).Width > width; points -= 0.25F)
        {
            if (!compactButtonFonts.TryGetValue(points, out font))
                compactButtonFonts.Add(points, font = new Font(Font.FontFamily, points, Font.Style));
        }
        return font;
    }

    private RowStyle ActionRow()
    {
        var row = new RowStyle(SizeType.Absolute, 32);
        buttonRows.Add(row);
        return row;
    }

    private ColumnStyle ActionColumn()
    {
        var column = new ColumnStyle(SizeType.Absolute, 84);
        buttonColumns.Add(column);
        return column;
    }

    private static TextBox TextField(string name)
    {
        var field = new TextBox { AccessibleName = name };
        PdmTaskPaneControl.ConfigureTaskPaneTextField(field);
        field.Margin = new Padding(1, 1, 1, 1);
        return field;
    }
    private static ComboBox Select(string name, bool editable = false) => new ComboBox { AccessibleName = name, Dock = DockStyle.Fill, Margin = new Padding(1, 1, 1, 0),
        DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList };
    private static CheckBox Check(string text) => new CheckBox { Text = text, AutoSize = true, Margin = new Padding(1, 2, 4, 0) };
    private static Label Label(string text) => new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private static FlowLayoutPanel Buttons(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    private static FlowLayoutPanel WrapButtons(params Control[] controls)
    {
        var row = Buttons(controls);
        row.WrapContents = true;
        return row;
    }

    private sealed class FileChoice
    {
        internal DrawingToolModel Model { get; }
        internal bool Selected { get; set; }
        internal bool Eligible => string.IsNullOrWhiteSpace(Model.Warning) && DrawingToolProtocol.IsPart(Model.Path);
        internal bool HasSelectableFiles => Eligible || Children.Any(child => child.HasSelectableFiles);
        internal List<FileChoice> Children { get; }
        internal FileChoice(DrawingToolModel model)
        {
            Model = model;
            Children = (model.Children ?? Array.Empty<DrawingToolModel>()).Select(item => new FileChoice(item)).ToList();
        }

        private FileChoice(FileChoice original)
        {
            Model = original.Model;
            Selected = original.Selected;
            Children = original.Children.Select(child => child.Copy()).ToList();
        }

        internal FileChoice Copy() => new FileChoice(this);
    }
}

internal sealed class DrawingToolPreferences
{
    private static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "UPLM", "DrawingTool", "choices.json");
    public bool Enabled { get; set; }
    public string SelectedName { get; set; }
    public List<DrawingToolOptions> Presets { get; set; } = new List<DrawingToolOptions>();

    internal static DrawingToolPreferences Load()
    {
        DrawingToolPreferences value = null;
        try
        {
            if (File.Exists(FilePath)) value = new JavaScriptSerializer().Deserialize<DrawingToolPreferences>(File.ReadAllText(FilePath));
        }
        catch (Exception error) { PluginDiagnosticLog.Record("工程图工具设置", error.ToString()); }
        value ??= new DrawingToolPreferences();
        value.Presets = value.Presets?.Where(item => !string.IsNullOrWhiteSpace(item?.Name)).ToList() ?? new List<DrawingToolOptions>();
        if (value.Presets.Count == 0)
            value.Presets.Add(new DrawingToolOptions());
        return value;
    }

    internal void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(this));
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
            else File.Move(temporary, FilePath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
