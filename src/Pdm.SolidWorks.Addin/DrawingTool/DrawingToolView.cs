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
    private Font assemblyNodeFont;
    private readonly TreeView fileTree = new TreeView { Dock = DockStyle.Fill, CheckBoxes = true, HideSelection = false, ShowNodeToolTips = true };
    private readonly TextBox filter = TextField("筛选文件名或配置");
    private readonly Label selection = new Label { AutoSize = true, Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft, Text = "已选 0 个零件", Margin = new Padding(0, 0, 6, 0) };
    private readonly CheckBox enabledTool = Check("启用工程图工具");
    private readonly Button add = Button("添加文件");
    private readonly Button readCurrent = Button("读取设计树");
    private readonly Button remove = Button("移除勾选");
    private readonly Button generate = Button("生成图纸");
    private readonly Button check = Button("检查图纸");
    private readonly Button save = Button("保存方案");
    private readonly Button moreSettings = Button("更多设置");
    private readonly Button stop = Button("停止");
    private readonly Button selectFiles = Button("选择图档");
    private readonly Button selectVisible = Button("勾选可见");
    private readonly Button clearVisible = Button("取消可见");
    private readonly Button confirmFiles = Button("确定");
    private readonly Button cancelFiles = Button("取消");
    private readonly ComboBox classification = SelectionFilter("物料分类");
    private readonly ComboBox fileType = SelectionFilter("图档类型");
    private readonly Label filterHint = Label("");
    private readonly Dictionary<FileChoice, FileChoice[]> assemblyGroups = new();
    private readonly Label selectionStatus = Label("");
    private readonly Label dialogSelectionCount = Label("");
    private string systemTemplate;
    private bool displayingSystemTemplate;
    private bool changingTemplateDisplay;
    private Form selectionDialog;
    private TableLayoutPanel selectionLayout;
    private int designEpoch;
    private readonly ComboBox preset = Select("出图方案", true);
    private readonly TextBox backupTemplate = TextField("备用企业模板");
    private readonly TextBox template = TextField("工程图模板");
    private readonly ComboBox projection = Select("三视图投影法");
    private readonly ComboBox scale = Select("图纸比例");
    private readonly ComboBox sameName = Select("同名文件处理");
    private readonly CheckBox iso = Check("智能添加轴测图");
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
    private readonly ToolTip hints = new ToolTip();
    private bool openingResult;
    private readonly DataGridViewCellStyle successStyle = new DataGridViewCellStyle
    {
        ForeColor = Color.DarkGreen, SelectionForeColor = Color.DarkGreen, SelectionBackColor = Color.Honeydew
    };
    private CancellationTokenSource stopSource;
    private CancellationTokenSource currentDesignRead;
    private bool synchronizing;
    private bool shuttingDown;
    private bool allowRun;
    private bool readingCurrent;
    private FileChoice currentDesign;

    internal DrawingToolView(DrawingToolRunner runner)
    {
        this.runner = runner;
        runner.ChooseJobs=ChooseJobs;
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
        classification.Items.AddRange(new object[] { "全部分类", "非标件", "标准件", "未归类", "其他分类", "外购件", "二次加工件" });
        classification.SelectedIndex = 0;
        classification.SelectedIndexChanged += (_, _) => RenderFiles();
        fileType.Items.AddRange(new object[] { "全部类型", "ASM 装配体", "PRT 零件", "装配图" });
        fileType.SelectedIndex = (int)DrawingFileType.All;
        fileType.SelectedIndexChanged += (_, _) => RenderFiles();
        selectVisible.Click += (_, _) => SetVisibleSelection(null, true);
        clearVisible.Click += (_, _) => SetVisibleSelection(null, false);
        add.Click += async (_, _) => await runner.RunOnTaskPaneAsync(() => ChooseFilesAsync(false));
        readCurrent.Click += (_, _) => ReadCurrentDesign();
        check.Click += async (_, _) => await runner.RunOnTaskPaneAsync(() => ChooseFilesAsync(true));
        hints.SetToolTip(check, "只读检查已有工程图的图框、模型引用、视图布局和标注。点击结果状态查看详情。");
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
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var toolbar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 6, RowCount = 2, Margin = Padding.Empty };
        toolbar.RowStyles.Add(ActionRow());
        toolbar.RowStyles.Add(ActionRow());
        for (var i = 0; i < 3; i++) toolbar.ColumnStyles.Add(ActionColumn());
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        toolbar.ColumnStyles.Add(ActionColumn());
        toolbar.ColumnStyles.Add(ActionColumn());
        toolbar.Controls.Add(readCurrent, 0, 0);
        toolbar.Controls.Add(add, 1, 0);
        toolbar.Controls.Add(remove, 2, 0);
        toolbar.Controls.Add(cancelFiles, 4, 0);
        toolbar.Controls.Add(confirmFiles, 5, 0);
        layout.Controls.Add(toolbar, 0, 0);

        SetTextHintOnHandleCreated(filter, "文件名或配置");
        toolbar.Controls.Add(fileType, 0, 1);
        toolbar.Controls.Add(classification, 1, 1);
        toolbar.Controls.Add(filter, 2, 1);
        toolbar.SetColumnSpan(filter, 2);
        toolbar.Controls.Add(selectVisible, 4, 1);
        toolbar.Controls.Add(clearVisible, 5, 1);
        layout.Controls.Add(fileTree, 0, 1);
        var feedback = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        feedback.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        feedback.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        dialogSelectionCount.TextAlign = ContentAlignment.MiddleRight;
        feedback.Controls.Add(selectionStatus, 0, 0);
        feedback.Controls.Add(dialogSelectionCount, 1, 0);
        layout.Controls.Add(feedback, 0, 2);

        PdmTaskPaneControl.ConfigurePrimaryToolbarButton(confirmFiles);
        confirmFiles.DialogResult = DialogResult.OK;
        cancelFiles.DialogResult = DialogResult.Cancel;
        filterHint.AutoSize = true;
        layout.Controls.Add(filterHint, 0, 3);
        return layout;
    }

    private void ShowFileSelection()
    {
        if (selectionDialog != null || stopSource != null || readingCurrent || !allowRun) return;
        var epoch = designEpoch;
        var savedDesignIndex = files.IndexOf(currentDesign);
        var savedType=fileType.SelectedIndex;
        var savedFiles = files.Select(file => file.Copy()).ToArray();
        using var dialog = new Form
        {
            Text = "选择图档",
            ShowInTaskbar = false, MinimizeBox = false, Font = Font,
            AutoScaleMode = AutoScaleMode.Dpi, AcceptButton = confirmFiles, CancelButton = cancelFiles
        };
        var minWidth = Math.Max(540, 5 * (actionButtonSize.Width + 4) + 40);
        DialogWindowSizing.FitPropertyDialog(dialog, Handle, minWidth, Math.Max(minWidth, 760));
        dialog.Controls.Add(selectionLayout);
        selectionDialog = dialog;
        selectionStatus.Text = "";
        dialog.Shown += (_, _) =>
        {
            if (currentDesign == null) ReadCurrentDesign();
        };
        dialog.FormClosing += (_, args) =>
        {
            currentDesignRead?.Cancel();
            if (!shuttingDown && stopSource != null)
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
                fileType.SelectedIndex=savedType;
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
        if (readingCurrent)
        {
            currentDesignRead?.Cancel();
            selectionStatus.Text = "当前图档已切换，请重新读取设计树。";
        }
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
        var form = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, RowCount = 10, Margin = Padding.Empty };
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
        draftingStandard.ReadOnly=true;
        draftingStandard.Text="沿用工程图模板";
        SetTextHintOnHandleCreated(template, "工程图模板");
        AddRow(6, "工程图模板", template, Browse(DrawingSetupFile.Template));
        SetTextHintOnHandleCreated(backupTemplate, "备用企业模板（可选）");
        AddRow(7, "备用模板", backupTemplate, Browse(DrawingSetupFile.BackupTemplate));
        AddRow(8, "制图标准", draftingStandard);
        AddRow(9, "生成选项", WrapButtons(autoLayout, iso));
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
        results.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "状态", SortMode = DataGridViewColumnSortMode.NotSortable, Width = LogicalToDeviceUnits(90), AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        results.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "操作", SortMode = DataGridViewColumnSortMode.NotSortable,
            Width = LogicalToDeviceUnits(58), AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Visible = false });
        results.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "待复核", SortMode = DataGridViewColumnSortMode.NotSortable,
            Width = LogicalToDeviceUnits(65), AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Visible = false });
        results.Columns[3].DisplayIndex = 2;
        results.CellContentClick += async (_, args) =>
        {
            if (args.RowIndex < 0 || stopSource != null || readingCurrent || openingResult ||
                results.Rows[args.RowIndex].Tag is not DrawingToolEvent { Kind: "item" } item) return;
            if (args.ColumnIndex == 1 || args.ColumnIndex == 3 && (item.GeneratedWithFindings || item.Incomplete)) await ShowResultDetails(item);
            if (args.ColumnIndex != 2 || !item.CanOpenGenerated || !allowRun) return;
            openingResult = true;
            UpdateCommands();
            try { await runner.OpenGeneratedAsync(item.Output); }
            catch (Exception error) { ReportFailure("无法打开生成的图纸，请核对文件路径及当前工作区。", error); }
            finally
            {
                openingResult = false;
                if (!IsDisposed) UpdateCommands();
            }
        };
        results.CellDoubleClick += (_, args) =>
        {
            if (args.ColumnIndex == 0 && args.RowIndex >= 0 && results.Rows[args.RowIndex].Tag is DrawingToolEvent item && !string.IsNullOrWhiteSpace(item.Output))
                RevealResultFile(item.Output);
        };
    }

    private async Task ShowResultDetails(DrawingToolEvent item)
    {
        using var dialog = new Form
        {
            Text = "处理详情 · " + Path.GetFileName(item.Output ?? item.Path), Font = Font,
            StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, MinimizeBox = false,
            Bounds = DialogWindowSizing.CenteredBounds(Screen.FromHandle(Handle).WorkingArea, new Size(680, 460)),
            Padding = new Padding(10)
        };
        var details=new ListView {Dock=DockStyle.Fill,View=View.Details,FullRowSelect=true,MultiSelect=false,
            HideSelection=false,ShowItemToolTips=true,HeaderStyle=ColumnHeaderStyle.Nonclickable};
        details.Columns.Add("类别",LogicalToDeviceUnits(110));
        details.Columns.Add("复核内容",LogicalToDeviceUnits(500));
        var preview=new TextBox { Dock=DockStyle.Bottom,Multiline=true,Height=LogicalToDeviceUnits(90),
            ScrollBars=ScrollBars.Vertical,ReadOnly=true,BackColor=SystemColors.Window };
        var header=new Label { Dock=DockStyle.Top,Height=LogicalToDeviceUnits(65),AutoEllipsis=true,
            Text=item.Message+Environment.NewLine+(item.Output??item.Path)+Environment.NewLine+
                "生成和自检结果均须人工二次审核。双击问题或选择后点击定位。" };
        void Add(string category,string text)
        {
            details.Items.Add(new ListViewItem(new[]{category,text}) {Tag=text,ToolTipText=text});
        }
        var groups=item.Findings.Distinct().ToLookup(f=>item.Status=="failed"?0:DrawingAnnotationRules.ReviewGroup(f));
        for(var i=0;i<DrawingAnnotationRules.ReviewGroups.Length;i++)
            foreach(var f in groups[i]) Add(DrawingAnnotationRules.ReviewGroups[i],f);
        foreach(var evidence in item.Coverage??Array.Empty<string>()) Add("必标清单",evidence);
        var close=Button("关闭");
        close.DialogResult=DialogResult.Cancel;
        var locate=Button("定位");
        locate.Enabled=false;
        locate.DialogResult=DialogResult.OK;
        details.SelectedIndexChanged+=(_,_)=>{
            preview.Text=details.SelectedItems.Count==1 ? (string)details.SelectedItems[0].Tag : "";
            locate.Enabled=preview.Text.Length>0 && allowRun && DrawingToolProtocol.IsDrawing(item.Output??"");
        };
        details.ItemActivate+=(_,_)=>{if(locate.Enabled) locate.PerformClick();};
        details.Resize+=(_,_)=>details.Columns[1].Width=Math.Max(140,details.ClientSize.Width-details.Columns[0].Width-22);
        var actions=Buttons(close,locate);
        actions.Dock=DockStyle.Bottom;
        actions.FlowDirection=FlowDirection.RightToLeft;
        actions.Height=close.Height+4;
        dialog.Controls.Add(details);
        dialog.Controls.Add(preview);
        dialog.Controls.Add(header);
        dialog.Controls.Add(actions);
        dialog.CancelButton=close;
        if(dialog.ShowDialog(this)!=DialogResult.OK || !allowRun || openingResult || stopSource!=null) return;
        openingResult=true;
        UpdateCommands();
        try
        {
            status.Text="正在定位工程图问题…";
            await runner.LocateAsync(item,preview.Text,text=>{if(!IsDisposed) status.Text=text;});
        }
        catch(Exception error) { ReportFailure("无法定位，请核对工程图、权限及活动窗口。",error); }
        finally { openingResult=false; if(!IsDisposed) UpdateCommands(); }
    }

    private void RevealResultFile(string path)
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
        backupTemplate.Text = plan.BackupTemplate ?? string.Empty;
        displayingSystemTemplate = string.IsNullOrWhiteSpace(plan.Template);
        DisplayTemplate(displayingSystemTemplate ? systemTemplate : plan.Template);
        projection.SelectedIndex = plan.Projection == "第一角" ? 1 : plan.Projection == "第三角" ? 2 : 0;
        scale.SelectedIndex = Math.Max(0, scale.Items.IndexOf(plan.Scale ?? ""));
        sameName.SelectedIndex = plan.SkipSameName ? 1 : 0;
        iso.Checked = plan.Isometric;
        autoLayout.Checked = plan.AutoLayout;
        annotate.Checked = plan.AnnotationsEnabled;
        dimensionMode.SelectedIndex = plan.ImportOnly ? 1 : 0;
        autoCheck.Checked = plan.CheckAfter;
    }

    private DrawingToolOptions ReadOptions() => new DrawingToolOptions
    {
        Name = preset.Text.Trim(), Template = displayingSystemTemplate ? null : template.Text.Trim(),
        BackupTemplate = backupTemplate.Text.Trim(),
        Projection = projection.SelectedIndex <= 0 ? "模板" : projection.Text,
        Scale = scale.Text, AutoLayout = autoLayout.Checked,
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
        await RunAsync(drawings ? "check" : "inspect", paths.Select(path => new DrawingToolInput { Path = path }).ToArray(),
            drawings ? ReadOptions() : null);
    }

    private async void ReadCurrentDesign()
    {
        if (readingCurrent || stopSource != null || IsDisposed) return;
        using var read = new CancellationTokenSource();
        currentDesignRead = read;
        readingCurrent = true;
        selectionStatus.Text = "正在读取设计树，等待图档加载完成…";
        UpdateCommands();
        try
        {
            if (IsDisposed || shuttingDown) return;
            var epoch = designEpoch;
            await Task.Yield();
            var model = await runner.ReadCurrentDesignAsync(message =>
            {
                if (!IsDisposed && !shuttingDown) selectionStatus.Text = message + "结束后自动读取，可取消。";
            }, read.Token);
            if (read.IsCancellationRequested || IsDisposed || shuttingDown || epoch != designEpoch) return;
            DropCurrentDesign();
            currentDesign = new FileChoice(model);
            files.Insert(0, currentDesign);
            selectionStatus.Text = model.Warning ?? ("已读取 " + Path.GetFileName(model.Path) + " 的设计树。");
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) { ReportFailure("无法读取设计树，请检查当前零件或装配体后重试。", error, selectionStatus); }
        finally
        {
            currentDesignRead = null;
            readingCurrent = false;
            if (!IsDisposed)
            {
                RenderFiles();
                UpdateCommands();
            }
        }
    }

    // 预览和实际出图共用文件身份。不同目录的同名文件可分别显示，同一文件多配置仍须先消除冲突。
    // 装配图按组件节点本身勾选，切换到原有筛选仍按下属零件出图。两个选择集互不混入。
    private bool AssemblyMode => fileType.SelectedIndex==(int)DrawingFileType.AssemblyDrawing;
    private bool InScope(FileChoice item)=>AssemblyMode ? item.AssemblyEligible : item.Eligible;

    private DrawingToolInput[] SelectedInputs() =>
        Flatten(files).Where(file=>file.Selected && InScope(file)).OrderBy(file=>file.Order)
            .Select(file=>file.Model).GroupBy(model=>Path.GetFullPath(model.Path),StringComparer.OrdinalIgnoreCase)
            .Select(DrawingToolInput.FromSelection).ToArray();

    private void PreviewSelection()
    {
        var inputs=SelectedInputs();
        ShowPending(inputs,false);
        var waiting=inputs.Count(input=>input.NeedsChoice);
        status.Text = waiting>0 ? "待选配置 "+waiting+"，其余 "+(inputs.Length-waiting)+" 件可生成。" :
            inputs.Length==0 ? "请选择图档。" : "待生成 "+inputs.Length;
    }

    private DrawingToolInput[] ChooseJobs(DrawingBatchJournal journal)
    {
        using var dialog=new Form
        {
            Text="继续出图 · "+Path.GetFileName(journal.Document),Font=Font,ShowInTaskbar=false,
            StartPosition=FormStartPosition.Manual,MinimizeBox=false,Padding=new Padding(10),
            Bounds=DialogWindowSizing.CenteredBounds(Screen.FromHandle(Handle).WorkingArea,new Size(720,480))
        };
        var list=new CheckedListBox { Dock=DockStyle.Fill,CheckOnClick=true,HorizontalScrollbar=true };
        var tip=new Label {Dock=DockStyle.Top,Height=LogicalToDeviceUnits(52),
            Text="默认勾选未完成、失败、缺项、结果丢失或可重试的任务。已写出且版本变化的图请核对后另选。\r\n"+
                "请核对文件和配置。本次按当前方案执行，同名图纸"+(sameName.SelectedIndex==1?"将跳过。":"将另存，原图保留。") };
        foreach(var row in journal.Rows)
        {
            var pending=row.Pending;
            var name=row.Input.NeedsChoice ? "待选配置，请返回选择图档" : row.Review ?? row.Status switch {
                "success" or "warning"=>pending?"未找到结果":"成功","skipped"=>row.SkipReason=="excluded"?"出图范围已排除":"已跳过",
                "failed"=>"失败","incomplete"=>"尺寸不完整",_=>"未完成，需核对输出" };
            list.Items.Add("【"+name+"】"+row.Input.Path+"  ["+(row.Input.Configuration??string.Join("、",row.Input.ConfigurationChoices??Array.Empty<string>()))+"]",pending && !row.Input.NeedsChoice);
        }
        var run=Button("生成勾选");
        run.DialogResult=DialogResult.OK;
        run.Enabled=list.CheckedIndices.Count>0;
        list.ItemCheck+=(_,e)=>run.Enabled=list.CheckedIndices.Count+(e.NewValue==CheckState.Checked?1:-1)>0;
        var all=Button("全选");
        all.Click+=(_,_)=>{for(int i=0;i<list.Items.Count;i++) list.SetItemChecked(i,true);};
        var cancel=Button("取消");
        cancel.DialogResult=DialogResult.Cancel;
        var actions=Buttons(run,all,cancel);
        actions.Dock=DockStyle.Bottom;
        actions.Height=run.Height+4;
        dialog.Controls.Add(list);
        dialog.Controls.Add(tip);
        dialog.Controls.Add(actions);
        dialog.CancelButton=cancel;
        return dialog.ShowDialog(this)==DialogResult.OK
            ? journal.Rows.Where((r,i)=>list.GetItemChecked(i)).Select(r=>r.Input).ToArray() : null;
    }

    private async Task GenerateAsync()
    {
        var inputs = SelectedInputs();
        if(inputs.Length>0 && inputs.All(i=>i.NeedsChoice))
        {
            ShowPending(inputs,false);
            status.Text="请在「选择图档」中为每个文件仅勾选一个配置。";
            return;
        }
        await RunAsync("generate", inputs, ReadOptions());
    }

    private void ShowPending(DrawingToolInput[] inputs, bool checking)
    {
        progress.SetProgress(0, inputs.Length);
        string Caption(DrawingToolInput input) => checking ? "待检查" : input.NeedsChoice ? "待选配置" : "待生成";
        string Hint(DrawingToolInput input) => !checking && input.NeedsChoice ? input.SelectionHint : input.Configuration??"";
        if (results.Rows.Count == inputs.Length && inputs.Select((input, i) =>
                results.Rows[i].Tag is DrawingToolEvent { Kind: "pending" } prior &&
                string.Equals(prior.Path, input.Path, StringComparison.OrdinalIgnoreCase) &&
                prior.Status == Caption(input) && prior.Message == Hint(input)).All(same => same)) return;
        results.SuspendLayout();
        try
        {
            resultByPath.Clear();
            results.Rows.Clear();
            results.Columns[2].Visible = false;
            results.Columns[3].Visible = false;
            var rows = new List<DataGridViewRow>(inputs.Length);
            foreach (var input in inputs)
            {
                if (resultByPath.ContainsKey(input.Path)) continue;
                var caption=Caption(input);
                var hint=Hint(input);
                var row = new DataGridViewRow { Tag = new DrawingToolEvent { Kind = "pending", Path = input.Path, Status = caption, Message=hint } };
                row.CreateCells(results, Path.GetFileName(input.Path), caption);
                row.Cells[0].ToolTipText = input.Path;
                row.Cells[1].ToolTipText = hint;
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
        if (stopSource != null || readingCurrent || !allowRun || items.Length == 0 && operation!="generate") return;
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
                ? new HashSet<string>(Flatten(files).Where(file => file.Selected).Select(SelectionKey), StringComparer.OrdinalIgnoreCase)
                : null;
            // Runner 已在窗格 STA 上逐件回调。首件预检通过后再切换结果，取消重选模板保留原清单。
            var request = new DrawingToolRequest { Operation = operation, Files = items, Options = options };
            IProgress<DrawingToolEvent> observer = inspecting
                ? new CallbackProgress<DrawingToolEvent>(item => ObserveSelection(item, previouslySelected))
                : new CallbackProgress<DrawingToolEvent>(item =>
                {
                    if (IsDisposed || shuttingDown) return;
                    if (item.Kind == "progress" && item.Completed == 0) ShowPending(request.Files, operation == "check");
                    Observe(item);
                });
            await runner.RunAsync(request, observer, cancel);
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
        if (item.Kind == "error" && item.Path != null || item.Kind=="done" && item.Status=="stopped")
        {
            foreach (var pair in resultByPath)
            {
                if (pair.Value.Tag is DrawingToolEvent prior && prior.Kind == "item") continue;
                var cell = pair.Value.Cells[1];
                cell.Value = string.Equals(pair.Key, item.Path, StringComparison.OrdinalIgnoreCase) ? "未完成" : "未处理";
                pair.Value.Tag = new DrawingToolEvent { Kind = "interrupted", Path = pair.Key, Message = item.Message };
                cell.ToolTipText = item.Kind=="done" ? "任务已停止，尚未完成。可继续出图。" : item.Message;
            }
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
        var generatedReview = rows.Count(row => row.GeneratedWithFindings);
        var review = rows.Count(row => row.NeedsReview) - generatedReview;
        var succeeded = rows.Count(row => row.Succeeded) - review;
        var skipped = rows.Count(row => row.Status == "skipped");
        var incomplete = rows.Count(row => row.Incomplete);
        var waiting=rows.Count(row=>row.Status=="configuration");
        var failed = rows.Length - succeeded - review - skipped - incomplete - waiting;
        var counts = new List<string>();
        if (succeeded > 0) counts.Add("成功 " + succeeded + (generatedReview>0 ? "（待复核 "+generatedReview+"）" : ""));
        if (review > 0) counts.Add("待复核 " + review);
        if (incomplete > 0) counts.Add("尺寸不完整 " + incomplete);
        if (failed > 0) counts.Add("失败 " + failed);
        if (skipped > 0) counts.Add("跳过 " + skipped);
        if (waiting > 0) counts.Add("待选配置 " + waiting);
        ShowBatchSummary(item, completed, string.Join(" / ", counts));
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
        hints.SetToolTip(status,batchSummary);
        status.Text = TextRenderer.MeasureText(batchSummary, status.Font).Width <= status.Parent.ClientSize.Width - selection.Width - selection.Margin.Horizontal
            ? batchSummary : compactBatchSummary;
    }

    private static string SelectionKey(FileChoice file) => Path.GetFullPath(file.Model.Path)+"\0"+file.Model.Configuration;

    private void ObserveSelection(DrawingToolEvent item, HashSet<string> selectedPaths)
    {
        if (IsDisposed || shuttingDown || selectionDialog == null) return;
        if (item.Kind == "model" && item.Model != null)
        {
            var choice = new FileChoice(item.Model);
            foreach(var assembly in Flatten(new[]{choice}).Where(file=>file.AssemblyEligible))
                assembly.Selected=selectedPaths.Contains(SelectionKey(assembly));
            foreach (var file in Flatten(new[] { choice }).Where(file => file.Eligible))
                file.Selected = selectedPaths.Add(SelectionKey(file));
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
        row.Cells[1] = new DataGridViewLinkCell { Value = item.ResultCaption, TrackVisitedState = false,
            LinkColor = item.Succeeded && !item.NeedsReview ? successStyle.ForeColor : SystemColors.HotTrack };
        if (item.GeneratedWithFindings || item.Incomplete)
        {
            row.Cells[3] = new DataGridViewLinkCell { Value = findings.Length>0 ? findings.Length+" 项" : "查看",
                TrackVisitedState = false, LinkColor = SystemColors.HotTrack,
                ToolTipText = item.Incomplete ? "尺寸不完整，点击查看缺失尺寸及自检意见。" : "文件已生成，标注仍需核对。点击查看全部自检意见。" };
            results.Columns[3].Visible = true;
        }
        if (item.CanOpenGenerated)
        {
            row.Cells[2] = new DataGridViewButtonCell { Value = "打开", ToolTipText = "在 SOLIDWORKS 中打开生成的图纸" };
            results.Columns[2].Visible = true;
        }
        var receipt = new[] { item.Message }
            .Concat(findings).Where(value => !string.IsNullOrWhiteSpace(value));
        row.Cells[1].ToolTipText = "点击查看详情" + Environment.NewLine + string.Join(Environment.NewLine, receipt.Take(2));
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
            assemblyNodeFont?.Dispose();
            assemblyNodeFont = null;
            assemblyGroups.Clear();
            var type = (DrawingFileType)fileType.SelectedIndex;
            var category = classification.SelectedIndex;
            var search = filter.Text.Trim();
            // 全部保留设计树，按类型筛选时仅平铺命中项，复用原实例的选择状态和配置。
            foreach (var item in type == DrawingFileType.All ? files : Flatten(files))
            {
                if (!DrawingToolProtocol.MatchesType(item.Model.Path, type)) continue;
                var node = CreateNode(item, search, category, type);
                if (node != null) fileTree.Nodes.Add(node);
            }
            filterHint.Text = fileTree.Nodes.Count == 0 && files.Count > 0 ? "没有匹配的图档，请调整筛选条件。" :
                type == DrawingFileType.AssemblyDrawing ? "仅生成勾选的装配图，零件勾选保留在原筛选中。" :
                type == DrawingFileType.Assembly ? "勾选装配体将选中其下符合分类的可用零件，含子装配体。" :
                type == DrawingFileType.Part ? "只显示零件，切换筛选保留已勾选项。" : "";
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

    private TreeNode CreateNode(FileChoice item, string search, int category, DrawingFileType type)
    {
        var children = type == DrawingFileType.All
            ? item.Children.Select(child => CreateNode(child, search, category, type)).Where(node => node != null).ToArray()
            : Array.Empty<TreeNode>();
        var text = FileCaption(item.Model);
        if (children.Length == 0 && text.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0) return null;
        bool MatchesCategory(FileChoice choice) => category == 0 ||
            DrawingToolProtocol.IsPart(choice.Model.Path) && category == (int)choice.Model.Classification;
        if (type == DrawingFileType.Assembly)
        {
            var parts = Flatten(item.Children).Where(part => part.Eligible && MatchesCategory(part)).ToArray();
            if (category != 0 && parts.Length == 0) return null;
            assemblyGroups.Add(item, parts);
        }
        else if (!AssemblyMode && children.Length == 0 && !MatchesCategory(item)) return null;
        var exclusion=DrawingToolProtocol.IsPart(item.Model.Path) || AssemblyMode ? item.Exclusion : null;
        if(exclusion!=null) text+="  ["+exclusion+"]";
        var hint = exclusion ?? item.Model.Warning ?? (item.Eligible ? item.Model.Classification switch
        {
            DrawingPartClassification.Standard => "标准件",
            DrawingPartClassification.NonStandard => "非标件",
            DrawingPartClassification.Other => "其他分类",
            _ => "未归类"
        } : null);
        var node = new TreeNode(text) { Tag = item, Checked = InScope(item) && item.Selected,
            ToolTipText = item.Model.Path + (string.IsNullOrWhiteSpace(hint) ? "" : Environment.NewLine + hint) };
        if(exclusion!=null) node.ForeColor=SystemColors.GrayText;
        if (DrawingToolProtocol.IsAssembly(item.Model.Path))
            node.NodeFont = assemblyNodeFont ??= new Font(fileTree.Font, fileTree.Font.Style | FontStyle.Bold);
        node.Nodes.AddRange(children);
        if (assemblyGroups.TryGetValue(item, out var group))
            node.Checked = group.Length > 0 && group.All(part => part.Selected);
        else if(!AssemblyMode) UpdateBranchCheck(node);
        return node;
    }

    private static string FileCaption(DrawingToolModel item) =>
        Path.GetFileName(item.Path) + (string.IsNullOrWhiteSpace(item.Configuration) ? "" : "  [" + item.Configuration + "]");

    private void ChangeCheck(TreeNode node)
    {
        if (synchronizing || stopSource != null) return;
        if(node.Checked && node.Tag is FileChoice file && file.Exclusion is string reason &&
            (AssemblyMode || DrawingToolProtocol.IsPart(file.Model.Path)))
            selectionStatus.Text=reason+"，已有工程图仍可单独检查。";
        SetVisibleSelection(node, node.Checked);
    }

    private void SetVisibleSelection(TreeNode node, bool selected)
    {
        var top = fileTree.TopNode;
        synchronizing = true;
        fileTree.BeginUpdate();
        try
        {
            if (assemblyGroups.Count > 0)
            {
                var parts = node == null ? assemblyGroups.Values.SelectMany(group => group).Distinct() :
                    assemblyGroups[(FileChoice)node.Tag];
                foreach (var part in parts) part.Selected = selected;
                // 父、子装配体可能同时显示，按同一批零件刷新勾选状态。
                foreach (TreeNode root in fileTree.Nodes)
                {
                    var group = assemblyGroups[(FileChoice)root.Tag];
                    root.Checked = group.Length > 0 && group.All(part => part.Selected);
                }
            }
            else if (node == null)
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

    private void SetSubtreeSelection(TreeNode node, bool selected)
    {
        foreach (TreeNode child in node.Nodes) SetSubtreeSelection(child, selected);
        var item = (FileChoice)node.Tag;
        if (InScope(item)) item.Selected = node.Checked = selected;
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
        foreach (var file in Flatten(files).Where(InScope))
        {
            var path=Path.GetFullPath(file.Model.Path);
            eligible.Add(path);
            if (file.Selected) selected.Add(path);
        }
        var count = eligible.Count;
        var picked = selected.Count;
        dialogSelectionCount.Text = "已选 " + picked + "/" + count + (AssemblyMode?" 个装配体":" 个零件");
        selection.Text = "已选 " + picked + (AssemblyMode?" 个装配体":" 个零件");
        var ready = stopSource == null && !readingCurrent && !openingResult && allowRun && picked > 0;
        generate.Text=picked==0 ? "继续出图" : "生成图纸";
        generate.Enabled = stopSource==null && !readingCurrent && !openingResult && allowRun;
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

    private void RemoveSelected(List<FileChoice> items)
    {
        if(AssemblyMode)
        {
            foreach(var choice in Flatten(items).Where(InScope)) choice.Selected=false;
            return;
        }
        items.RemoveAll(item => item.Selected && item.Eligible);
        foreach (var item in items) RemoveSelected(item.Children);
    }

    private void UpdateDimensionMode() => dimensionMode.Enabled = stopSource==null && !readingCurrent && allowRun && annotate.Checked;

    private void UpdateCommands()
    {
        var idle = stopSource == null && !readingCurrent && !openingResult;
        readCurrent.Enabled = idle;
        enabledTool.Enabled = idle;
        foreach (var control in new Control[] { selectFiles, add, remove, generate, check, save, fileTree, filter, fileType, classification,
            selectVisible, clearVisible, confirmFiles, preset, template, backupTemplate,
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
        (selectionDialog == null ? status : selectionStatus).Text = "正在停止，等待当前步骤安全结束…";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            shuttingDown = true;
            hints.Dispose();
            currentDesignRead?.Cancel();
            stopSource?.Cancel();
            selectionDialog?.Close();
            selectionLayout?.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            foreach (var font in compactButtonFonts.Values) font.Dispose();
            compactButtonFonts.Clear();
            assemblyNodeFont?.Dispose();
            assemblyNodeFont = null;
        }
    }

    private void ReportFailure(string fallback, Exception error, Label target = null)
    {
        PluginDiagnosticLog.Record("工程图工具", error.ToString());
        if (!IsDisposed && !shuttingDown)
        {
            var message = error is DrawingToolAccessException || error is DrawingToolException
                || error is DrawingSessionException || error is DrawingHostBusyException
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
            if (allowRun && stopSource == null) ChooseSetupFile(kind);
        };
        return button;
    }

    private void ChooseSetupFile(DrawingSetupFile kind)
    {
        if (IsDisposed || shuttingDown || stopSource?.IsCancellationRequested == true) return;
        using var dialog = new OpenFileDialog
        {
            Title = kind == DrawingSetupFile.BackupTemplate ? "选择备用企业模板" : "选择工程图模板",
            Filter = "工程图模板|*.drwdot",
            CheckFileExists = true, RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK || IsDisposed || shuttingDown) return;
        if (kind == DrawingSetupFile.BackupTemplate) backupTemplate.Text = dialog.FileName;
        else
        {
            displayingSystemTemplate = false;
            DisplayTemplate(dialog.FileName);
        }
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
            foreach (var combo in new[] { fileType, classification })
                combo.ItemHeight = Math.Max(1, combo.ItemHeight + size.Height - combo.Height);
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
    private static ComboBox SelectionFilter(string name)
    {
        var combo = Select(name);
        combo.Margin = new Padding(2, 1, 2, 1);
        combo.DrawMode = DrawMode.OwnerDrawFixed;
        combo.DrawItem += (_, e) =>
        {
            e.DrawBackground();
            if (e.Index >= 0 && e.Index < combo.Items.Count)
                TextRenderer.DrawText(e.Graphics, combo.GetItemText(combo.Items[e.Index]), e.Font, e.Bounds,
                    combo.Enabled ? e.ForeColor : SystemColors.GrayText,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            e.DrawFocusRectangle();
        };
        return combo;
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
        private static long nextOrder;
        internal long Order { get; private set; }
        private bool selected;
        internal bool Selected
        {
            get => selected;
            set
            {
                if(value && !selected) Order=Interlocked.Increment(ref nextOrder);
                selected=value;
            }
        }
        internal string Exclusion => DrawingSourcePolicy.Reason(Model.Classification);
        internal bool AssemblyEligible => Exclusion==null && string.IsNullOrWhiteSpace(Model.Warning) && DrawingToolProtocol.IsAssembly(Model.Path);
        internal bool Eligible => Exclusion==null && string.IsNullOrWhiteSpace(Model.Warning) && DrawingToolProtocol.IsPart(Model.Path);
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
            selected = original.Selected;
            Order=original.Order;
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
