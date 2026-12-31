using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Upton.Pdm.ClientShared;

namespace Upton.Pdm.SolidWorks;

internal static class DocumentRenameReviewDialog
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    internal static string[] ChooseSearchRoots(IWin32Window owner, IEnumerable<string> suggestedRoots)
    {
        using var form = Window("重命名 · 检查引用范围", new Size(710, 360), new Size(540, 310));
        var layout = Layout(form, 0, 100, 0, 0);
        layout.Controls.Add(Note("请包含所有可能引用这些图档的项目目录和旧图目录。\r\n将检查所列目录及子目录中的图档，包括未打开的装配体。"), 0, 0);
        var folders = new ListBox
        {
            Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true,
            AccessibleName = "本次检查的目录", BorderStyle = BorderStyle.FixedSingle
        };
        layout.Controls.Add(folders, 0, 1);
        var add = ActionButton("添加目录");
        var remove = ActionButton("移除所选");
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        buttons.Controls.AddRange(new Control[] { add, remove });
        layout.Controls.Add(buttons, 0, 2);
        var complete = new CheckBox { Text = "已确认检查范围完整", AutoSize = true, Anchor = AnchorStyles.Left };
        var check = Footer(form, layout, complete, "开始检查");
        void UpdateButtons()
        {
            remove.Enabled = folders.SelectedIndex >= 0;
            complete.Enabled = folders.Items.Count != 0;
            check.Enabled = complete.Enabled && complete.Checked;
        }
        void AddFolder(string path, bool suggested)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var root = Path.GetPathRoot(path);
            var folder = path.TrimEnd('\\', '/');
            if (Paths.Equals(folder, root.TrimEnd('\\', '/')))
            {
                // A drive or share must never be included just because a file sits at its root.
                if (suggested) return;
                folder = root;
            }
            if (folders.Items.Cast<string>().Contains(folder, Paths)) return;
            complete.Checked = false;
            folders.SelectedIndex = folders.Items.Add(folder);
        }
        folders.SelectedIndexChanged += (_, _) => UpdateButtons();
        complete.CheckedChanged += (_, _) => UpdateButtons();
        foreach (var path in suggestedRoots ?? Array.Empty<string>()) AddFolder(path, true);
        add.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog { Description = "选择包含项目或旧图的目录", ShowNewFolderButton = false };
            if (picker.ShowDialog(form) == DialogResult.OK) AddFolder(picker.SelectedPath, false);
        };
        remove.Click += (_, _) =>
        {
            complete.Checked = false;
            folders.Items.RemoveAt(folders.SelectedIndex);
            UpdateButtons();
        };
        UpdateButtons();
        return form.ShowDialog(owner) == DialogResult.OK && complete.Checked && folders.Items.Count > 0
            ? folders.Items.Cast<string>().ToArray() : null;
    }

    // Keep pending choices outside the input models so Cancel and Esc have no side effects.
    private sealed class Choice
    {
        internal readonly DocumentRenameReviewItem Item;
        internal readonly string[] Parents;
        internal readonly bool CanCopy;
        internal readonly bool CanRename;
        internal bool? Copy;
        internal string Parent;
        internal bool Ready => Copy == false && CanRename || Copy == true && CanCopy && Parents.Contains(Parent, Paths);
        internal string Status => Copy == false ? "全局改名" : Copy == true ? Ready ? "另存替换" : "待选父装配"
            : CanRename || CanCopy ? "待选方式" : "无法执行";

        internal Choice(DocumentRenameReviewItem item)
        {
            Item = item;
            Parents = Unique(item.ParentPaths);
            CanRename = string.IsNullOrWhiteSpace(item.GlobalBlockReason);
            CanCopy = (Parents.Length > 1 || Parents.Length == 1 && !CanRename)
                && string.IsNullOrWhiteSpace(item.CopyBlockReason);
            if (Parents.Length <= 1 && CanRename) Copy = false;
            Parent = Parents.Length == 1 ? Parents[0] : Parents.FirstOrDefault(p => Paths.Equals(p, item.PreferredParentPath));
        }
    }

    internal static bool Confirm(IWin32Window owner, IReadOnlyList<DocumentRenameReviewItem> items)
    {
        if (items == null || items.Count == 0) return false;
        var choices = items.Select(item => new Choice(item)).ToArray();
        using var form = Window("重命名 · 确认图档和引用", new Size(970, 660), new Size(760, 520));
        var layout = Layout(form, 0, 38, 0, 0, 62, 0);
        layout.Controls.Add(Note("选择上方图档可查看引用明细。执行时会临时关闭并重新打开相关的已保存窗口，遇到未保存的修改会先暂停。"), 0, 0);
        var targets = Grid("改名图档", ("当前文件", 35), ("新文件名", 35), ("直接父装配数", 14), ("处理方式", 16));
        layout.Controls.Add(targets, 0, 1);
        foreach (var choice in choices)
        {
            var item = choice.Item;
            var row = targets.Rows[targets.Rows.Add(Path.GetFileName(item.SourcePath), Path.GetFileName(item.TargetPath),
                choice.Parents.Length, choice.Status)];
            row.Cells[0].ToolTipText = item.SourcePath;
            row.Cells[1].ToolTipText = item.TargetPath;
        }
        var options = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4, RowCount = 1 };
        options.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 175));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var mode = Selector("处理方式");
        var parent = Selector("替换所在的父装配");
        parent.FormattingEnabled = true;
        parent.Format += (_, e) =>
        {
            if (e.ListItem is string path && Path.IsPathRooted(path))
                e.Value = Path.GetFileName(path) + "  ·  " + path;
        };
        parent.DropDown += (_, _) =>
        {
            int widest = parent.Items.Cast<string>()
                .Max(path => TextRenderer.MeasureText(parent.GetItemText(path), parent.Font).Width);
            parent.DropDownWidth = Math.Max(parent.Width,
                Math.Min(Screen.FromControl(parent).WorkingArea.Width, widest + SystemInformation.VerticalScrollBarWidth + 12));
        };
        options.Controls.Add(Note("处理方式"), 0, 0);
        options.Controls.Add(mode, 1, 0);
        options.Controls.Add(Note("替换所在的父装配"), 2, 0);
        options.Controls.Add(parent, 3, 0);
        layout.Controls.Add(options, 0, 2);
        var explanation = Note(string.Empty);
        layout.Controls.Add(explanation, 0, 3);
        var references = Grid("当前图档的引用明细", ("图档类型", 14), ("本次处理", 21), ("完整路径", 65));
        references.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        references.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        layout.Controls.Add(references, 0, 4);
        var summary = Note(string.Empty);
        var confirm = Footer(form, layout, summary, "确认执行");
        const string rename = "全局改名";
        const string copy = "仅指定父装配另存替换";
        int current = -1;
        bool loading = false;

        void Preview()
        {
            var choice = choices[current];
            var item = choice.Item;
            var messages = new List<string>();
            if (!choice.CanRename) messages.Add("不能全局改名，" + item.GlobalBlockReason);
            if ((choice.Parents.Length > 1 || !choice.CanRename) && !string.IsNullOrWhiteSpace(item.CopyBlockReason))
                messages.Add("不能另存替换，" + item.CopyBlockReason);
            if (choice.CanCopy)
                messages.Add("另存替换只更新所选父装配中该文件的全部实例。原文件保留，配图不复制，仍关联原文件。");
            if (!choice.Ready && (choice.CanRename || choice.CanCopy))
                messages.Add(choice.Copy == true ? "请选择一个父装配。" : "请为此图档选择处理方式。");
            explanation.Text = string.Join(Environment.NewLine, messages);
            explanation.ForeColor = !choice.CanRename || !choice.Ready ? Color.SaddleBrown : SystemColors.ControlText;
            explanation.Visible = messages.Count != 0;
            parent.Enabled = choice.Copy == true;
            targets.Rows[current].Cells[3].Value = choice.Status;
            references.Rows.Clear();
            references.Rows.Add("当前图档", choice.Status, item.SourcePath + Environment.NewLine + "→ " + item.TargetPath);
            foreach (var path in choice.Parents)
            {
                var operation = !choice.Ready ? "待确认" : choice.Copy == false ? "仅更新引用"
                    : Paths.Equals(path, choice.Parent) ? "替换全部实例" : "保持原引用";
                references.Rows.Add("直接父装配", operation, path);
            }
            var action = !choice.Ready ? "待确认" : choice.Copy == true ? "保持原引用" : "仅更新引用";
            foreach (var path in Unique((item.DrawingPaths ?? Array.Empty<string>()).Append(item.RenameDrawingPath)))
            {
                var follow = choice.Copy != true && Paths.Equals(path, item.RenameDrawingPath);
                references.Rows.Add("工程图", follow ? choice.Ready ? "跟随改名并更新引用" : "全局改名时跟名" : action,
                    follow ? path + Environment.NewLine + "→ " + item.RenameDrawingTargetPath : path);
            }
            foreach (var path in Unique(item.OtherReferencePaths)) references.Rows.Add("其他引用", action, path);
            var pending = choices.Count(c => !c.Ready);
            summary.Text = pending == 0 ? $"共 {choices.Length} 项，已指定处理方式" : $"共 {choices.Length} 项，仍有 {pending} 项未就绪";
            confirm.Enabled = pending == 0;
        }
        void SelectTarget()
        {
            int index = targets.CurrentCell?.RowIndex ?? -1;
            if (index < 0 || index == current) return;
            current = index;
            var choice = choices[current];
            loading = true;
            mode.Items.Clear();
            if (choice.Copy == null || choice.Parents.Length > 1 || !choice.CanRename)
                mode.Items.Add(choice.CanCopy || choice.CanRename ? "请选择处理方式" : "无法执行");
            if (choice.CanRename) mode.Items.Add(rename);
            if (choice.CanCopy) mode.Items.Add(copy);
            mode.Enabled = mode.Items.Count > 1;
            mode.SelectedIndex = choice.Copy == null ? 0 : mode.Items.IndexOf(choice.Copy.Value ? copy : rename);
            parent.Items.Clear();
            parent.Items.Add("请选择父装配");
            parent.Items.AddRange(choice.Parents);
            parent.SelectedIndex = Array.IndexOf(choice.Parents, choice.Parent) + 1;
            loading = false;
            Preview();
        }
        targets.CurrentCellChanged += (_, _) => SelectTarget();
        mode.SelectedIndexChanged += (_, _) =>
        {
            if (loading || current < 0) return;
            choices[current].Copy = (mode.SelectedItem as string) switch { copy => true, rename => false, _ => null };
            Preview();
        };
        parent.SelectedIndexChanged += (_, _) =>
        {
            if (loading || current < 0) return;
            choices[current].Parent = parent.SelectedIndex > 0 ? (string)parent.SelectedItem : null;
            Preview();
        };
        var firstPending = Array.FindIndex(choices, choice => !choice.Ready);
        targets.CurrentCell = targets.Rows[Math.Max(0, firstPending)].Cells[0];
        SelectTarget();
        if (form.ShowDialog(owner) != DialogResult.OK || choices.Any(choice => !choice.Ready)) return false;
        foreach (var choice in choices) choice.Item.CopyParentPath = choice.Copy == true ? choice.Parent : null;
        return true;
    }

    private static string[] Unique(IEnumerable<string> paths) => (paths ?? Array.Empty<string>())
        .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(Paths).ToArray();

    private static Form Window(string title, Size size, Size minimum)
    {
        var form = new Form
        {
            Text = title, Font = new Font("Microsoft YaHei UI", 9F), ClientSize = size, MinimumSize = minimum,
            ShowInTaskbar = false, MinimizeBox = false, Padding = new Padding(12)
        };
        DialogWindowSizing.CenterOnOwnerScreen(form);
        return form;
    }

    private static TableLayoutPanel Layout(Form form, params int[] weights)
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = weights.Length };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var weight in weights)
            layout.RowStyles.Add(weight == 0 ? new RowStyle(SizeType.AutoSize) : new RowStyle(SizeType.Percent, weight));
        form.Controls.Add(layout);
        return layout;
    }

    private static Label Note(string text) => new Label
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, UseMnemonic = false,
        TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 5, 3, 7)
    };

    private static ComboBox Selector(string name) => new ComboBox
    {
        AccessibleName = name, DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right
    };

    private static DataGridView Grid(string name, params (string Header, int Weight)[] columns)
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AccessibleName = name, MultiSelect = false,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Color.White,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, BorderStyle = BorderStyle.FixedSingle,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
        };
        foreach (var column in columns)
            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = column.Header, FillWeight = column.Weight, SortMode = DataGridViewColumnSortMode.NotSortable
            });
        return grid;
    }

    private static Button ActionButton(string text, bool primary = false)
    {
        var button = new Button { Text = text, Width = 96, Height = 30 };
        ArchiveCommandAppearance.Apply(button, primary ? ColorTranslator.FromHtml(ClientActionColors.Green) : null);
        return button;
    }

    private static Button Footer(Form form, TableLayoutPanel layout, Control leading, string action)
    {
        var footer = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1 };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var cancel = ActionButton("取消");
        var confirm = ActionButton(action, true);
        cancel.DialogResult = DialogResult.Cancel;
        confirm.DialogResult = DialogResult.OK;
        confirm.Enabled = false;
        footer.Controls.Add(leading, 0, 0);
        footer.Controls.Add(cancel, 1, 0);
        footer.Controls.Add(confirm, 2, 0);
        layout.Controls.Add(footer, 0, layout.RowCount - 1);
        form.CancelButton = cancel;
        return confirm;
    }
}
