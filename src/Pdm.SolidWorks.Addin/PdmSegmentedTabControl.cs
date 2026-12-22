using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal sealed class PdmSegmentedTabControl : TabControl
{
    private string theme = "a";
    private Dictionary<string, Color> colors;
    private Button appearanceReference;
    // 由任务窗格承载真实按钮，鼠标和键盘都不需要命中原生 TabControl 的微型标签。
    internal TableLayoutPanel Navigation { get; } = PdmTaskPaneControl.CreateStructureButtonRow();
    internal event Action<TabPage> HeaderRequested;

    internal void UseButtonAppearance(Button referenceButton)
    {
        appearanceReference = referenceButton;
        referenceButton.FontChanged += (_, _) => ArrangeNavigation();
    }

    public PdmSegmentedTabControl()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SizeMode = TabSizeMode.Fixed;
        ItemSize = new Size(1, 1);
        TabIndex = 1;
        Navigation.TabIndex = 0;
        ControlAdded += (_, e) =>
        {
            if (!(e.Control is TabPage page)) return;
            var button = new Button
            {
                Tag = page, Text = page.Text, AccessibleName = page.Text, AutoEllipsis = true,
                FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false, Cursor = Cursors.Hand,
                CausesValidation = false, TabStop = true, Margin = System.Windows.Forms.Padding.Empty,
                Dock = DockStyle.Fill, AutoSize = false
            };
            button.Click += (_, _) =>
            {
                if (page.Enabled && TabPages.Contains(page)) HeaderRequested?.Invoke(page);
            };
            page.EnabledChanged += UpdateNavigation;
            page.TextChanged += UpdateNavigation;
            Navigation.SuspendLayout();
            try
            {
                SetNavigationColumns(Navigation.Controls.Count + 1);
                Navigation.Controls.Add(button, Navigation.Controls.Count * 2, 0);
            }
            finally { Navigation.ResumeLayout(true); }
            ArrangeNavigation();
        };
        ControlRemoved += (_, e) =>
        {
            if (!(e.Control is TabPage page)) return;
            page.EnabledChanged -= UpdateNavigation;
            page.TextChanged -= UpdateNavigation;
            if (Navigation.IsDisposed || Navigation.Disposing) return;
            Navigation.SuspendLayout();
            try
            {
                for (int i = Navigation.Controls.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(Navigation.Controls[i].Tag, page)) Navigation.Controls[i].Dispose();
                for (int i = 0; i < Navigation.Controls.Count; i++)
                    Navigation.SetColumn(Navigation.Controls[i], i * 2);
                SetNavigationColumns(Navigation.Controls.Count);
            }
            finally { Navigation.ResumeLayout(true); }
            ArrangeNavigation();
        };
        ApplyTheme("a");
    }

    private void UpdateNavigation(object sender, EventArgs args) => ArrangeNavigation();

    private void ArrangeNavigation()
    {
        if (Disposing || IsDisposed || Navigation.IsDisposed || Navigation.Disposing || colors == null) return;
        var background = appearanceReference?.BackColor ?? SystemColors.Window;
        var foreground = appearanceReference?.ForeColor ?? SystemColors.ControlText;
        var border = appearanceReference?.FlatAppearance.BorderColor ?? SystemColors.ControlDark;
        var selected = colors.TryGetValue("--pdm-text", out var textColor) ? textColor : foreground;
        foreach (Button button in Navigation.Controls)
        {
            var page = (TabPage)button.Tag;
            var index = TabPages.IndexOf(page);
            if (index < 0) continue;
            button.TabIndex = index;
            button.Enabled = page.Enabled;
            button.Text = page.Text;
            button.AccessibleName = page.Text;
            button.Font = appearanceReference?.Font ?? Font;
            button.BackColor = background;
            button.ForeColor = foreground;
            button.FlatAppearance.BorderColor = index == SelectedIndex ? selected : border;
        }
    }

    public override Rectangle DisplayRectangle => ClientRectangle;

    private void SetNavigationColumns(int count)
    {
        // 常驻四列与操作行同宽，临时版本页签增减时保留已缩放的列间距。
        var buttons = Math.Max(4, count);
        if (Navigation.ColumnCount == buttons * 2 - 1) return;
        var gap = Navigation.ColumnStyles[1].Width;
        Navigation.ColumnCount = buttons * 2 - 1;
        PdmTaskPaneControl.ConfigureStructureActionColumns(Navigation, buttons, gap);
    }

    internal void ApplyTheme(string value)
    {
        var next = value == "c" || value == "p" || value == "o" || value == "g" ? value : "a";
        if (colors != null && next == theme) return;
        theme = next;
        colors = ReadTheme(next);
        ArrangeNavigation();
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        ArrangeNavigation();
    }

    internal static Dictionary<string, Color> ReadTheme(string theme)
    {
        // 与网页使用同一份主题变量，避免原生页签另存一套近似颜色。
        using (var stream = typeof(PdmSegmentedTabControl).Assembly.GetManifestResourceStream("Upton.Pdm.SolidWorks.Assets.Themes.css"))
        using (var reader = new StreamReader(stream))
        {
            var css = reader.ReadToEnd();
            var values = new Dictionary<string, Color>(StringComparer.Ordinal);
            foreach (Match block in Regex.Matches(css, @":root\s*\{([^}]+)\}")) ReadColors(block.Groups[1].Value, values);
            var selected = Regex.Match(css, ":root\\[data-pdm-theme=\"" + theme + "\"\\]\\s*\\{([^}]+)\\}");
            if (selected.Success) ReadColors(selected.Groups[1].Value, values);
            return values;
        }
    }

    private static void ReadColors(string css, Dictionary<string, Color> values)
    {
        foreach (Match value in Regex.Matches(css, @"(--[\w-]+)\s*:\s*(#[\da-fA-F]{3,8})\s*;"))
            values[value.Groups[1].Value] = ColorTranslator.FromHtml(value.Groups[2].Value);
    }
}
