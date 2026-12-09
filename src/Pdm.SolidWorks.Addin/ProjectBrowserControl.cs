using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Upton.Pdm.Domain;

namespace Upton.Pdm.SolidWorks;

internal sealed class ProjectBrowserControl : UserControl
{
    private readonly TextBox selectedProject = new TextBox
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        BackColor = Color.White,
        TabStop = false
    };
    private readonly Button browse = new Button
    {
        Text = "浏览...",
        Dock = DockStyle.Fill,
        FlatStyle = FlatStyle.Flat,
        UseVisualStyleBackColor = false,
        BackColor = Color.FromArgb(47, 109, 224),
        ForeColor = Color.White
    };
    private readonly ColumnStyle browseGapColumn = new ColumnStyle(SizeType.Absolute, 6);
    private readonly ColumnStyle browseButtonColumn;
    private float requestedBrowseButtonWidth = 96;
    private IReadOnlyList<ProjectDto> projects = Array.Empty<ProjectDto>();
    private ProjectDto selection;
    private readonly bool requireSubmissionAccess;
    private bool useSearchBox;

    public ProjectBrowserControl(bool matchTaskPaneProjectLayout = false, bool requireSubmissionAccess = false)
    {
        this.requireSubmissionAccess = requireSubmissionAccess;
        AutoScaleMode = AutoScaleMode.Inherit;
        MinimumSize = new Size(120, 30);
        Height = 30;

        browse.FlatAppearance.BorderColor = Color.FromArgb(47, 109, 224);
        browse.FlatAppearance.BorderSize = 1;
        browse.Click += (_, _) => BrowseForProject();

        selectedProject.AutoSize = false;
        selectedProject.Margin = Padding.Empty;
        selectedProject.ShortcutsEnabled = false;
        selectedProject.TextChanged += (_, _) => { if (useSearchBox) SearchTextChanged?.Invoke(this, EventArgs.Empty); };
        browse.Margin = Padding.Empty;
        browse.AutoSize = false;
        browse.AutoEllipsis = false;
        browse.TextAlign = ContentAlignment.MiddleCenter;
        browse.UseCompatibleTextRendering = false;

        if (matchTaskPaneProjectLayout)
        {
            selectedProject.BorderStyle = BorderStyle.FixedSingle;
        }

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(browseGapColumn);

        browseButtonColumn = new ColumnStyle(SizeType.Absolute, requestedBrowseButtonWidth);
        layout.ColumnStyles.Add(browseButtonColumn);
        layout.Controls.Add(selectedProject, 0, 0);
        layout.Controls.Add(browse, 2, 0);
        Controls.Add(layout);
        Layout += (_, _) =>
        {
            browseButtonColumn.Width = requestedBrowseButtonWidth;
        };
    }

    public event EventHandler SelectedProjectChanged;
    internal event EventHandler BrowseRequested;
    internal event EventHandler SearchTextChanged;
    internal string SearchText => selectedProject.Text;

    internal void UseProjectSearchBox()
    {
        useSearchBox = true;
        selectedProject.ReadOnly = false;
        selectedProject.TabStop = true;
        selectedProject.ShortcutsEnabled = true;
        selectedProject.AccessibleName = "搜索主项目或图档归属";
        selectedProject.Text = string.Empty;
    }

    public Guid? SelectedProjectId => selection?.Id;

    public ProjectDto SelectedProject => selection;

    public bool ConfirmExistingArchiveTarget { get; set; }

    public string SelectedProjectDisplay => ProjectSelectionText(selection);

    internal int MinimumProjectDisplayWidth => (int)Math.Ceiling(requestedBrowseButtonWidth + browseGapColumn.Width)
        + TextRenderer.MeasureText(selection == null ? "P000000-00" : selectedProject.Text, selectedProject.Font).Width + 10;

    public string SelectedProjectConfirmationCode => selection == null
        ? string.Empty
        : selection.ParentProjectId.HasValue
            ? selection.Code
            : string.Concat(selection.Code, "-0");

    public float BrowseButtonWidth
    {
        set
        {
            requestedBrowseButtonWidth = value;
            if (browseButtonColumn.Width != value) browseButtonColumn.Width = value;
        }
    }

    public string BrowseButtonText
    {
        set
        {
            browse.Text = string.IsNullOrWhiteSpace(value) ? "选择项目" : value.Trim();
            browse.AccessibleName = browse.Text;
        }
    }

    public void SetProjects(IReadOnlyList<ProjectDto> value)
    {
        projects = value ?? Array.Empty<ProjectDto>();
        if (selection != null)
        {
            selection = projects.FirstOrDefault(project => project.Id == selection.Id);
            if (requireSubmissionAccess && selection?.CanSubmitArchive != true)
            {
                selection = null;
            }
        }

        UpdateDisplay();
    }

    public void SelectProject(Guid? projectId)
    {
        selection = projectId.HasValue
            ? projects.FirstOrDefault(project => project.Id == projectId.Value)
            : null;
        if (requireSubmissionAccess && selection?.CanSubmitArchive != true)
        {
            selection = null;
        }
        UpdateDisplay();
    }

    private void BrowseForProject()
    {
        if (BrowseRequested != null)
        {
            BrowseRequested(this, EventArgs.Empty);
            return;
        }
        if (projects.Count == 0)
        {
            TopMostMessageBox.Show(this, "当前账号没有可选择的项目。", "选择项目", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using (var dialog = CreateBrowserDialog())
        {
            if ((ArchiveSession.Current?.ShowInline(dialog) ?? dialog.ShowDialog(FindForm())) != DialogResult.OK || dialog.SelectedProject == null)
            {
                return;
            }

            AcceptProjectSelection(dialog.SelectedProject);
        }
    }

    internal ProjectBrowserDialog CreateBrowserDialog() =>
        new ProjectBrowserDialog(projects, SelectedProjectId, requireSubmissionAccess, ConfirmExistingArchiveTarget);

    internal void AcceptProjectSelection(ProjectDto project)
    {
        if (project == null || requireSubmissionAccess && !project.CanSubmitArchive) return;
        var changed = selection == null || selection.Id != project.Id;
        selection = project;
        UpdateDisplay();
        if (changed) SelectedProjectChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateDisplay()
    {
        if (useSearchBox) return;
        selectedProject.Text = SelectedProjectDisplay;
        selectedProject.AccessibleName = string.IsNullOrWhiteSpace(selectedProject.Text)
            ? "尚未选择项目"
            : string.Concat("当前选择项目：", selectedProject.Text);
    }

    private static string ProjectSelectionText(ProjectDto project) => project == null
        ? string.Empty
        : project.ParentProjectId.HasValue
            ? project.ToString()
            : string.Concat(project.Code, "-0 · 主项目图档");
}

internal sealed class ProjectBrowserDialog : Form
{
    private TableLayoutPanel columns;
    private Control mainGroup;
    private Control childGroup;
    private Button cancel;
    private Action<ProjectDto> taskPaneSelection;
    private string documentStatusNotice;
    private IReadOnlyList<ProjectDto> projects;
    private readonly TextBox search = new TextBox { Dock = DockStyle.Fill, AutoSize = false, Margin = Padding.Empty };
    private readonly ListBox mainProjects = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly ListView childProjects = new ListView
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        HideSelection = false,
        MultiSelect = false,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
        GridLines = true,
        ShowItemToolTips = true,
        UseCompatibleStateImageBehavior = false
    };
    private readonly Label childHint = new Label
    {
        Dock = DockStyle.Bottom,
        Height = 28,
        Text = "请先选择主项目",
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = Color.FromArgb(99, 115, 134)
    };
    private readonly Label selection = new Label
    {
        Dock = DockStyle.Fill,
        AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = Color.FromArgb(54, 76, 102)
    };
    private readonly Button confirm = new Button { Text = "确认选择", AutoSize = false, Size = new Size(96, 30), Margin = Padding.Empty };
    private readonly TableLayoutPanel layout;
    private readonly Guid? initialProjectId;
    private readonly bool requireSubmissionAccess;
    private readonly bool confirmExistingArchiveTarget;
    private Guid? acknowledgedProjectId;
    private readonly CheckBox existingProjectConfirmation = new CheckBox
    {
        Text = "确认存入已有图档项目", AutoSize = true, Anchor = AnchorStyles.None,
        Margin = new Padding(0, 0, 8, 0), Visible = false
    };

    public ProjectBrowserDialog(IReadOnlyList<ProjectDto> projects, Guid? initialProjectId, bool requireSubmissionAccess = false)
        : this(projects, initialProjectId, requireSubmissionAccess, false) { }

    public ProjectBrowserDialog(IReadOnlyList<ProjectDto> projects, Guid? initialProjectId, bool requireSubmissionAccess, bool confirmExistingArchiveTarget)
    {
        this.projects = projects ?? Array.Empty<ProjectDto>();
        this.initialProjectId = initialProjectId;
        this.requireSubmissionAccess = requireSubmissionAccess;
        this.confirmExistingArchiveTarget = confirmExistingArchiveTarget;

        Text = "浏览选择项目";
        DialogWindowSizing.CenterOnOwnerScreen(this);
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(720, 720);
        ClientSize = new Size(820, 810);
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.Font;
        ShowInTaskbar = false;

        search.AccessibleName = "搜索项目号或项目名称";
        search.TextChanged += (_, _) => ApplySearch();
        mainProjects.SelectedIndexChanged += (_, _) => RefreshChildren();
        childProjects.SelectedIndexChanged += (_, _) => UpdateSelectionState();
        existingProjectConfirmation.CheckedChanged += (_, _) => UpdateSelectionState();
        childProjects.DoubleClick += (_, _) => ConfirmProjectSelection();
        confirm.Click += (_, _) => ConfirmProjectSelection();
        childProjects.Resize += (_, _) => ResizeChildColumns();
        childProjects.Columns.Add("名称");
        childProjects.Columns.Add("图档状态");
        childProjects.Columns.Add("业务状态");
        childProjects.Columns.Add("存档权限");

        var searchPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 6) };
        searchPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 126));
        searchPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        searchPanel.Controls.Add(new Label
        {
            Text = "搜索项目号/名称",
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 6, 0),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        searchPanel.Controls.Add(search, 1, 0);

        columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        columns.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        mainGroup = BuildProjectGroup("1. 主项目", mainProjects, null);
        mainGroup.Margin = new Padding(0, 0, 8, 0);
        columns.Controls.Add(mainGroup, 0, 0);
        childGroup = BuildProjectGroup("2. 图档归属（必选）", childProjects, childHint);
        columns.Controls.Add(childGroup, 1, 0);

        cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = false, Size = new Size(96, 30), Margin = new Padding(0, 0, 6, 0) };
        ApplyDialogButtonAppearance(confirm, Color.FromArgb(21, 126, 77), true);
        ApplyDialogButtonAppearance(cancel, Color.FromArgb(230, 126, 34), true);
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = Padding.Empty
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(confirm);

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 10, 0, 0) };
        footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 198));
        selection.Margin = new Padding(0, 0, 6, 0);
        footer.Controls.Add(selection, 0, 0);
        footer.Controls.Add(existingProjectConfirmation, 1, 0);
        footer.Controls.Add(buttons, 2, 0);

        layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 1,
            RowCount = 4
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        layout.Controls.Add(searchPanel, 0, 0);
        layout.Controls.Add(new Label
        {
            Text = "先选择主项目，再选择“项目号-0”的主项目图档或具体子项目。",
            Dock = DockStyle.Fill,
            ForeColor = Color.FromArgb(99, 115, 134),
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 1);
        layout.Controls.Add(columns, 0, 2);
        layout.Controls.Add(footer, 0, 3);
        Controls.Add(layout);

        AcceptButton = confirm;
        CancelButton = cancel;
        ApplySearch();
        RestoreInitialSelection();
    }

    public ProjectDto SelectedProject
    {
        get
        {
            return childProjects.SelectedItems.Count == 1
                ? childProjects.SelectedItems[0].Tag as ProjectDto
                : null;
        }
    }

    internal void ConfigureInlineLayout() => layout.Padding = Padding.Empty;

    internal Control CreateTaskPaneContent(Action<ProjectDto> selected, Action canceled)
    {
        taskPaneSelection = selected;
        cancel.DialogResult = DialogResult.None;
        cancel.Click += (_, _) => canceled();
        columns.SuspendLayout();
        columns.Controls.Remove(mainGroup);
        columns.Controls.Remove(childGroup);
        columns.ColumnCount = 1;
        columns.RowCount = 2;
        columns.ColumnStyles.Clear();
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        columns.RowStyles.Clear();
        columns.RowStyles.Add(new RowStyle(SizeType.Percent, 33));
        columns.RowStyles.Add(new RowStyle(SizeType.Percent, 67));
        mainGroup.Margin = new Padding(0, 0, 0, 8);
        columns.Controls.Add(mainGroup, 0, 0);
        columns.Controls.Add(childGroup, 0, 1);
        columns.ResumeLayout();
        layout.Padding = Padding.Empty;
        layout.GetControlFromPosition(0, 0).Visible = false;
        layout.RowStyles[0].Height = 0;
        layout.GetControlFromPosition(0, 1).Visible = false;
        layout.RowStyles[1].Height = 0;
        Controls.Remove(layout);
        ApplySearch();
        return layout;
    }

    internal void SetProjects(IReadOnlyList<ProjectDto> value)
    {
        var selectedId = SelectedProject?.Id;
        documentStatusNotice = null;
        projects = value ?? Array.Empty<ProjectDto>();
        ApplySearch();
        SelectProjectItem(childProjects, selectedId);
        UpdateSelectionState();
    }

    internal void SetSearchText(string value) => search.Text = value ?? string.Empty;

    internal void SetDocumentStatusNotice(string notice)
    {
        if (documentStatusNotice == notice) return;
        documentStatusNotice = notice;
        foreach (ListViewItem item in childProjects.Items)
            UpdateDocumentStatus(item, (ProjectDto)item.Tag, notice);
    }

    private static Control BuildProjectGroup(string title, Control list, Control footer)
    {
        var group = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        group.Controls.Add(list);
        group.Controls.Add(new Label { Text = title, Dock = DockStyle.Top, Height = 24, TextAlign = ContentAlignment.MiddleLeft });
        if (footer != null)
        {
            group.Controls.Add(footer);
        }

        return group;
    }

    private void ApplySearch()
    {
        var selectedMainId = (mainProjects.SelectedItem as ProjectDto)?.Id;
        var query = search.Text.Trim();
        var matchChildText = taskPaneSelection == null || query.Length == 0 || !query.All(char.IsDigit);
        var roots = projects
            .Where(project => !project.ParentProjectId.HasValue)
            .Where(project => Matches(project, query) || MatchesMainDocuments(project, query)
                || matchChildText && projects.Any(child => child.ParentProjectId == project.Id && Matches(child, query)))
            .OrderBy(project => project.Code, ProjectCodeOrder.Descending)
            .ToArray();

        mainProjects.BeginUpdate();
        mainProjects.Items.Clear();
        mainProjects.Items.AddRange(roots.Cast<object>().ToArray());
        mainProjects.EndUpdate();

        var restoreId = selectedMainId ?? ResolveInitialMainProjectId();
        SelectListItem(mainProjects, restoreId);
        if (mainProjects.SelectedIndex < 0 && roots.Length == 1 && query.Length > 0) mainProjects.SelectedIndex = 0;
        RefreshChildren();
    }

    private void RefreshChildren()
    {
        var parent = mainProjects.SelectedItem as ProjectDto;
        var previousProjectId = SelectedProject?.Id;
        var query = search.Text.Trim();
        var children = parent == null
            ? Array.Empty<ProjectDto>()
            : projects
                .Where(project => project.ParentProjectId == parent.Id)
                .Where(project => string.IsNullOrWhiteSpace(query) || Matches(parent, query) || Matches(project, query))
                .OrderBy(project => project.ChildSequence ?? 0)
                .ThenBy(project => project.Code, ProjectCodeOrder.Ascending)
                .ToArray();

        childProjects.BeginUpdate();
        childProjects.Items.Clear();
        if (parent != null && (string.IsNullOrWhiteSpace(query) || Matches(parent, query) || MatchesMainDocuments(parent, query)))
        {
            AddProjectItem(parent, isMainDocuments: true);
        }
        foreach (var child in children)
        {
            AddProjectItem(child, isMainDocuments: false);
        }
        childProjects.EndUpdate();
        childProjects.Enabled = parent != null;
        childHint.Text = projects.Count == 0 ? "项目清单暂未就绪，请稍候或确认账号权限"
            : parent == null
            ? "请先选择主项目"
            : children.Length == 0 ? "请选择主项目图档（项目号-0）" : string.Concat("可选主项目图档或 ", children.Length, " 个子项目");

        var restoreId = previousProjectId ?? ResolveInitialTargetProjectId(parent?.Id);
        SelectProjectItem(childProjects, restoreId);
        ResizeChildColumns();
        UpdateSelectionState();
    }

    private void RestoreInitialSelection()
    {
        var initial = initialProjectId.HasValue
            ? projects.FirstOrDefault(project => project.Id == initialProjectId.Value)
            : null;
        var mainId = initial?.ParentProjectId ?? initial?.Id;
        SelectListItem(mainProjects, mainId);
        RefreshChildren();
        if (initial != null)
        {
            SelectProjectItem(childProjects, initial.Id);
        }

        UpdateSelectionState();
    }

    private void UpdateSelectionState()
    {
        var selected = SelectedProject;
        if (acknowledgedProjectId != selected?.Id)
        {
            acknowledgedProjectId = selected?.Id;
            existingProjectConfirmation.Checked = false;
        }
        var needsConfirmation = confirmExistingArchiveTarget && selected != null && selected.DocumentCount != 0;
        existingProjectConfirmation.Visible = needsConfirmation;
        var canConfirm = selected != null && (!requireSubmissionAccess || selected.CanSubmitArchive);
        confirm.Enabled = canConfirm && (!needsConfirmation || existingProjectConfirmation.Checked);
        ApplyDialogButtonAppearance(confirm, Color.FromArgb(21, 126, 77), confirm.Enabled);
        selection.Text = selected != null && requireSubmissionAccess && !selected.CanSubmitArchive
            ? "无存档权限：只能浏览，不能获取编辑权限或提交存档"
            : selected != null
            ? string.Concat("将选择：", ProjectSelectionText(selected))
            : mainProjects.SelectedItem == null ? "尚未选择项目" : "请选择图档归属";
    }

    internal bool StandardLibraryDestination { get; private set; }

    internal void ConfigureArchiveDestination(bool allowStandardLibrary)
    {
        Text = "选择存档归属";
        confirm.Text = "选用项目";
        if (!allowStandardLibrary) return;
        var buttons = (FlowLayoutPanel)confirm.Parent;
        ((TableLayoutPanel)buttons.Parent).ColumnStyles[2].SizeType = SizeType.AutoSize;
        buttons.AutoSize = true;
        var library = new Button { Text = "选用标准库", AutoSize = true };
        buttons.Controls.Add(library);
        library.Click += (_, _) =>
        {
            StandardLibraryDestination = true;
            DialogResult = DialogResult.OK;
            Close();
        };
    }

    private void ConfirmProjectSelection()
    {
        if (confirm.Enabled && SelectedProject is { } selected && (!requireSubmissionAccess || selected.CanSubmitArchive))
        {
            if (taskPaneSelection != null)
            {
                taskPaneSelection(selected);
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    private static void ApplyDialogButtonAppearance(Button button, Color availableColor, bool enabled)
    {
        button.FlatStyle = FlatStyle.Flat;
        if (enabled)
        {
            button.UseVisualStyleBackColor = false;
            button.BackColor = availableColor;
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderColor = availableColor;
            button.FlatAppearance.BorderSize = 0;
            return;
        }

        button.UseVisualStyleBackColor = true;
        button.BackColor = SystemColors.Control;
        button.ForeColor = SystemColors.GrayText;
        button.FlatAppearance.BorderColor = Color.FromArgb(122, 122, 122);
        button.FlatAppearance.BorderSize = 1;
    }

    private Guid? ResolveInitialMainProjectId()
    {
        if (!initialProjectId.HasValue)
        {
            return null;
        }

        var initial = projects.FirstOrDefault(project => project.Id == initialProjectId.Value);
        return initial?.ParentProjectId ?? initial?.Id;
    }

    private Guid? ResolveInitialTargetProjectId(Guid? parentId)
    {
        if (!initialProjectId.HasValue || !parentId.HasValue)
        {
            return null;
        }

        var initial = projects.FirstOrDefault(project => project.Id == initialProjectId.Value);
        return initial != null && (initial.Id == parentId || initial.ParentProjectId == parentId)
            ? initial.Id
            : (Guid?)null;
    }

    private static void SelectListItem(ListBox list, Guid? projectId)
    {
        list.SelectedIndex = -1;
        if (!projectId.HasValue)
        {
            return;
        }

        for (var index = 0; index < list.Items.Count; index++)
        {
            if (list.Items[index] is ProjectDto project && project.Id == projectId.Value)
            {
                list.SelectedIndex = index;
                return;
            }
        }
    }

    private static void SelectProjectItem(ListView list, Guid? projectId)
    {
        list.SelectedItems.Clear();
        if (!projectId.HasValue)
        {
            return;
        }

        foreach (ListViewItem item in list.Items)
        {
            if (item.Tag is ProjectDto project && project.Id == projectId.Value)
            {
                item.Selected = true;
                item.Focused = true;
                item.EnsureVisible();
                return;
            }
        }
    }

    private void AddProjectItem(ProjectDto project, bool isMainDocuments)
    {
        var item = CreateProjectItem(project, isMainDocuments);
        if (documentStatusNotice != null) UpdateDocumentStatus(item, project, documentStatusNotice);
        childProjects.Items.Add(item);
    }

    private static ListViewItem CreateProjectItem(ProjectDto project, bool isMainDocuments)
    {
        var name = isMainDocuments
            ? string.Concat(project.Code, "-0 · 主项目图档")
            : project.ToString();
        var item = new ListViewItem(name) { Tag = project };
        item.SubItems.Add(string.Empty);
        item.SubItems.Add(project.CanReadContent
            ? string.IsNullOrWhiteSpace(project.BusinessStatus) ? "正常" : project.BusinessStatus
            : "—");
        item.SubItems.Add(project.CanSubmitArchive ? "可提交" : "无存档权限");
        UpdateDocumentStatus(item, project, null);
        return item;
    }

    private static void UpdateDocumentStatus(ListViewItem item, ProjectDto project, string notice)
    {
        var hasDocuments = project.CanReadContent && notice == null && project.DocumentCount.GetValueOrDefault() > 0;
        var documentStatus = !project.CanReadContent ? "无查看权限"
            : notice ?? (hasDocuments ? string.Concat("有图档（", project.DocumentCount.Value, "）") : "暂无图档");
        item.SubItems[1].Text = documentStatus;
        item.ToolTipText = string.Concat(item.Text, "\r\n图档状态：", documentStatus,
            "\r\n业务状态：", item.SubItems[2].Text, "\r\n存档权限：", item.SubItems[3].Text);
        if (!project.CanSubmitArchive)
        {
            item.BackColor = Color.FromArgb(242, 242, 242);
            item.ForeColor = SystemColors.GrayText;
        }
        else
        {
            item.BackColor = hasDocuments ? Color.FromArgb(232, 245, 233) : SystemColors.Window;
            item.ForeColor = hasDocuments ? Color.FromArgb(22, 101, 52) : SystemColors.WindowText;
        }
    }

    private void ResizeChildColumns()
    {
        if (childProjects.Columns.Count != 4)
        {
            return;
        }

        var available = Math.Max(0, childProjects.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4);
        if (taskPaneSelection != null)
        {
            childProjects.Columns[0].Width = Math.Max(96, available - 88);
            childProjects.Columns[1].Width = 88;
            childProjects.Columns[2].Width = 0;
            childProjects.Columns[3].Width = 0;
            return;
        }
        var documentStatusWidth = Math.Max(60, Math.Min(96, available * 17 / 100));
        var businessStatusWidth = Math.Max(60, Math.Min(96, available * 17 / 100));
        var submissionStatusWidth = Math.Max(68, Math.Min(104, available * 20 / 100));
        childProjects.Columns[0].Width = Math.Max(96, available - documentStatusWidth - businessStatusWidth - submissionStatusWidth);
        childProjects.Columns[1].Width = documentStatusWidth;
        childProjects.Columns[2].Width = businessStatusWidth;
        childProjects.Columns[3].Width = submissionStatusWidth;
    }

    private static string ProjectSelectionText(ProjectDto project) => project.ParentProjectId.HasValue
        ? project.ToString()
        : string.Concat(project.Code, "-0 · 主项目图档");

    private static bool MatchesMainDocuments(ProjectDto project, string query) =>
        string.Concat(project.Code, "-0").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
        || "主项目图档".IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool Matches(ProjectDto project, string query) =>
        string.IsNullOrWhiteSpace(query)
        || (project.Code ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
        || (project.Name ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
}
