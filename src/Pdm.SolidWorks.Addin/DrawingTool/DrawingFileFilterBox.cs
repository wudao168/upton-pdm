using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed class DrawingFileFilterBox : Button
{
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly ToolStripMenuItem[] types;
    private readonly ToolStripMenuItem[] categories;
    private readonly ToolStripMenuItem allCategories = new ToolStripMenuItem("全部分类");
    private readonly ToolTip hint = new ToolTip();

    internal int TypeIndex { get; private set; }
    internal IReadOnlyList<string> Categories => categories.Where(c => c.Checked).Select(c => c.Text).ToArray();
    internal bool ChoicesOpen => menu.Visible;
    internal event EventHandler SelectionChanged;

    internal DrawingFileFilterBox(IEnumerable<string> categoryLabels)
    {
        AccessibleName = "图档类型和物料分类";
        TextAlign = ContentAlignment.MiddleLeft;
        AutoEllipsis = true;
        UseMnemonic = false;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderColor = SystemColors.ControlDark;
        BackColor = SystemColors.Window;
        types = new[] { "全部类型", "ASM 装配体", "PRT 零件", "DRW 工程图" }
            .Select(label => new ToolStripMenuItem(label)).ToArray();
        categories = categoryLabels.Select(label => new ToolStripMenuItem(label) { CheckOnClick = true }).ToArray();
        foreach (var item in types)
        {
            menu.Items.Add(item);
            item.Click += (_, _) => { TypeIndex = Array.IndexOf(types, item); ApplySelection(); };
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(allCategories);
        allCategories.Click += (_, _) =>
        {
            foreach (var item in categories) item.Checked = false;
            ApplySelection();
        };
        foreach (var item in categories)
        {
            menu.Items.Add(item);
            item.Click += (_, _) => ApplySelection();
        }
        menu.Closing += (_, e) => { if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true; };
        RefreshSummary();
    }

    internal void Restore(int typeIndex, IEnumerable<string> selected)
    {
        TypeIndex = typeIndex;
        var labels = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        foreach (var item in categories) item.Checked = labels.Contains(item.Text);
        RefreshSummary();
    }

    internal void CloseChoices() => menu.Close();

    private void ApplySelection()
    {
        RefreshSummary();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshSummary()
    {
        for (var i = 0; i < types.Length; i++) types[i].Checked = i == TypeIndex;
        var selected = Categories;
        allCategories.Checked = selected.Count == 0;
        var summary = selected.Count == 0 ? allCategories.Text : selected.Count == 1 ? selected[0] : $"已选{selected.Count}类";
        var type = types[TypeIndex].Text.Split(' ')[0];
        Text = $"{type} · {summary} ▾";
        AccessibleDescription = types[TypeIndex].Text + " · " + (selected.Count == 0 ? allCategories.Text : string.Join("、", selected));
        hint.SetToolTip(this, AccessibleDescription);
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        menu.Show(this, new Point(0, Height));
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Down && keyData != (Keys.Alt | Keys.Down)) return base.ProcessCmdKey(ref msg, keyData);
        PerformClick();
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { menu.Dispose(); hint.Dispose(); }
        base.Dispose(disposing);
    }
}
