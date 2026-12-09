using System;
using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class Program
{
    [DllImport("user32.dll", EntryPoint="GetWindowLongW")]
    static extern int TreeColumnWindowStyle(IntPtr window, int index);

    static int[] DesignColumns(object pane)
    {
        var tree = (TreeView)Field(pane, "structureTree");
        var width = tree.ClientSize.Width;
        var resolver = Type("PdmTaskPaneControl").GetMethods(Flags).Where(method => method.Name == "GetStructureColumns")
            .OrderByDescending(method => method.GetParameters().Length).First();
        var args = resolver.GetParameters().Length == 4 ? new object[] { width, 0, 0, 0 } : new object[] { width, 0, 0 };
        resolver.Invoke(pane, args);
        return new[] { (int)args[1], (int)args[2], args.Length == 4 ? (int)args[3] : width };
    }

    static int[] DesignRightColumnWidths(object pane)
    {
        var dividers = DesignColumns(pane);
        return new[] { dividers[1] - dividers[0], dividers[2] - dividers[1] };
    }

    static void DesignHeaderMouse(Panel header, string action, int x, MouseButtons buttons = MouseButtons.Left) =>
        typeof(Control).GetMethod("OnMouse" + action, Flags).Invoke(header, new object[] { new MouseEventArgs(buttons, 1, x, 10, 0) });

    static async Task DesignTreeColumnsScenario(Form host, string output)
    {
        output = Path.GetFullPath(output); Directory.CreateDirectory(output);
        var pathField = Type("PdmTaskPaneControl").GetField("StructureColumnSettingsPath", Flags);
        var originalPath = pathField?.GetValue(null);
        var settings = Path.Combine(output, "columns-" + Guid.NewGuid().ToString("N") + ".json");
        pathField?.SetValue(null, settings);
        var baseline = Environment.GetEnvironmentVariable("UPLM_DESIGN_COLUMNS_BASELINE") == "1";
        try
        {
            host.ClientSize = new Size(700, 1000);
            int[] saved;
            int[] savedRightWidths;
            int[] defaultRightWidths;
            using (var pane = (Control)New("PdmTaskPaneControl", "列宽回归"))
            {
                host.Controls.Add(pane); pane.CreateControl();
                const int rows = 622;
                var root = WindowModel(Path.Combine(output, "ROOT.SLDASM"), rows);
                Set(root, "DrawingVersion", "V1"); Set(root, "PublishedVersion", "未发布");
                Set(root, "StoredVersionStateKnown", true); Set(root, "HasStoredVersion", true);
                TreeCall(pane, "SetTree", root); await WindowReady(pane, root);
                TreeCall(pane, "ExpandAllMaterialized");
                var tree = (TreeView)Field(pane, "structureTree");
                var header = (Panel)Field(pane, "structureTreeSurface");
                TreeCheck(tree.GetNodeCount(true) == rows, "实际任务树未完整载入 622 行样本");
                var versionText = (string)TreeCall(pane, "VersionText", root);
                var statusText = (string)TreeCall(pane, "WorkStateText", root);
                TreeCheck(versionText == "V1 / 未发布" && statusText == "未获取权限", "回归图档未生成现场版本和状态文本");
                var requiredVersion = Math.Max(TextRenderer.MeasureText(versionText, tree.Font).Width,
                    TextRenderer.MeasureText("图纸 / 发布", pane.Font).Width) + 9;
                var requiredStatus = Math.Max(TextRenderer.MeasureText(statusText, tree.Font).Width,
                    TextRenderer.MeasureText("状态", pane.Font).Width) + 9;
                defaultRightWidths = DesignRightColumnWidths(pane);
                var measured = new System.Collections.Generic.List<string>();
                var resizing = Stopwatch.StartNew();
                foreach (var width in new[] { 700, 440, 350, 280, 250, 440, 700 })
                {
                    host.ClientSize = new Size(width, 1000);
                    header.Update();
                    var rightWidths = DesignRightColumnWidths(pane);
                    measured.Add(width + ":" + tree.ClientSize.Width + ":" + string.Join("/", rightWidths));
                    if (!baseline)
                    {
                        TreeCheck(rightWidths.SequenceEqual(defaultRightWidths), "默认图纸/发布及状态列随任务窗格宽度变化：" + width);
                        TreeCheck(rightWidths[0] >= requiredVersion && rightWidths[1] >= requiredStatus,
                            "图纸/发布或状态列未能完整显示现场文本：" + width);
                        if (width >= 280)
                            TreeCheck(DesignColumns(pane)[2] == tree.ClientSize.Width, "常见宽度下右侧列未完整进入视口：" + width);
                    }
                }
                Console.WriteLine($"OBSERVED: design-columns baseline={baseline} rows={rows} widths(host:tree:version/status)={string.Join(",", measured)} text-required={requiredVersion}/{requiredStatus} resize-sequence-ms={resizing.Elapsed.TotalMilliseconds:F2}");
                tree.TopNode = tree.Nodes[0];
                foreach (var width in new[] { 440, 280 })
                {
                    host.ClientSize = new Size(width, 1000);
                    using var image = new Bitmap(header.Width, header.Height);
                    header.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                    image.Save(Path.Combine(output, "design-tree-default-" + width + ".png"), ImageFormat.Png);
                }
                host.ClientSize = new Size(700, 1000);
                if (baseline) return;
                Console.WriteLine("PASS: 默认列宽完整显示 V1 / 未发布 和 未获取权限，普通与窄任务窗格保留右侧两列实际宽度");

                var original = DesignColumns(pane);
                DesignHeaderMouse(header, "Move", tree.Left + original[0], MouseButtons.None);
                TreeCheck(header.Cursor == Cursors.VSplit, "表头分隔线没有显示列宽拖动光标");
                DesignHeaderMouse(header, "Down", tree.Left + original[0]);
                DesignHeaderMouse(header, "Move", tree.Left + original[0] - 15);
                TreeCheck(!File.Exists(settings), "拖动过程持续写入列宽设置");
                DesignHeaderMouse(header, "Up", tree.Left + original[0] - 15);
                var resized = DesignColumns(pane);
                TreeCheck(resized[0] == original[0] - 15 && resized[1] == original[1] && resized[2] == original[2],
                    "拖动名称与图纸/发布之间的分隔线没有独立调整图纸/发布列");
                Console.WriteLine("PASS: 第一条分隔线独立调整图纸/发布列，松开后保存");

                DesignHeaderMouse(header, "Down", tree.Left + resized[1]);
                DesignHeaderMouse(header, "Move", tree.Left + resized[1] - 12);
                DesignHeaderMouse(header, "Up", tree.Left + resized[1] - 12);
                saved = DesignColumns(pane);
                savedRightWidths = DesignRightColumnWidths(pane);
                TreeCheck(saved[0] == resized[0] - 12 && saved[1] == resized[1] - 12 && saved[2] == resized[2],
                    "拖动图纸/发布与状态之间的分隔线没有独立调整状态列");
                TreeCheck(File.Exists(settings), "松开后未保存列宽");
                Console.WriteLine("PASS: 第二条分隔线调整状态列时保留图纸/发布列宽度");

                DesignHeaderMouse(header, "Down", tree.Left + saved[0]);
                DesignHeaderMouse(header, "Move", tree.Left + saved[0] + 10);
                header.Capture = false;
                TreeCheck((int)Field(pane, "draggingStructureDivider") == 0 && header.Cursor == Cursors.Default,
                    "失去鼠标捕获后仍在拖动列宽");
                DesignHeaderMouse(header, "Down", tree.Left + DesignColumns(pane)[0]);
                DesignHeaderMouse(header, "Move", tree.Left + saved[0]);
                DesignHeaderMouse(header, "Up", tree.Left + saved[0]);
                TreeCheck(DesignColumns(pane).SequenceEqual(saved), "拖动中断后不能继续调整");
                Console.WriteLine("PASS: Interrupted drag releases capture/cursor and supports subsequent resizing");

                var invalidated = false;
                InvalidateEventHandler repaint = (_, __) => invalidated = true;
                header.Invalidated += repaint;
                tree.Dock = DockStyle.None; tree.Width -= 17;
                TreeCheck(invalidated, "内容区宽度变化没有同步重绘表头");
                header.Invalidated -= repaint; tree.Dock = DockStyle.Fill;
                Console.WriteLine("PASS: Tree client-width changes invalidate header for scrollbar alignment");

                var style = TreeColumnWindowStyle(tree.Handle, -16);
                TreeCheck((style & 0x8000) != 0 && (style & 0x100000) == 0, "原生横向滚动条仍可移动自绘列");
                TreeCheck((style & 0x200000) != 0, "禁用横向滚动时丢失了纵向滚动条");
                Console.WriteLine("PASS: Custom columns remain fixed horizontally while vertical scrolling is available");

                using (var image = new Bitmap(header.Width, header.Height))
                {
                    TreeCheck((string)TreeCall(pane, "VersionText", root) == (string)Get(root, "BusinessVersionText"),
                        "列宽修复覆盖了最新图纸与发布版本显示");
                    tree.TopNode = tree.Nodes[0];
                    header.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                    image.Save(Path.Combine(output, "design-tree-columns.png"), ImageFormat.Png);
                    var columns = DesignColumns(pane);
                    foreach (var x in columns.Take(2))
                    {
                        var headerPixel = image.GetPixel(tree.Left + x + 1, 10);
                        var rowPixel = image.GetPixel(tree.Left + x + 1, tree.Top + tree.Nodes[0].Bounds.Top + tree.ItemHeight - 2);
                        TreeCheck(headerPixel.ToArgb() == Color.FromArgb(205, 210, 217).ToArgb()
                            && rowPixel.ToArgb() == Color.FromArgb(225, 228, 233).ToArgb(), "表头与内容实际绘制的分隔线未对齐");
                    }
                }
                Console.WriteLine("PASS: Rendered header and row divider pixels align with a visible vertical scrollbar");

                DesignDeepColumnClip(pane);
                Console.WriteLine("PASS: Deep component icons and expanders stay inside the name column");

                var settingsText = File.ReadAllText(settings);
                foreach (var width in new[] { 440, 350, 280, 250, 700 })
                {
                    host.ClientSize = new Size(width, 1000);
                    var columns = DesignColumns(pane);
                    TreeCheck(columns[0] >= 28 && columns[1] > columns[0] && columns[2] > columns[1]
                        && DesignRightColumnWidths(pane).SequenceEqual(savedRightWidths),
                        "任务窗格缩窄或拉宽时没有保留手动调整的右侧两列宽度");
                }
                TreeCheck(DesignColumns(pane).SequenceEqual(saved) && File.ReadAllText(settings) == settingsText,
                    "临时缩窄任务窗格覆盖了已记忆列宽");
                Console.WriteLine("PASS: 窄窗格和宽窗格保持手动列宽，窗口调整不会写入偏好");
            }
            using (var reopened = (Control)New("PdmTaskPaneControl", "恢复列宽"))
            {
                host.Controls.Add(reopened); reopened.CreateControl();
                TreeCheck(DesignRightColumnWidths(reopened).SequenceEqual(savedRightWidths), "重新创建插件后没有恢复右侧两列宽度");
            }
            Console.WriteLine("PASS: A new plugin pane restores the saved column widths");

            File.WriteAllText(settings, "{\"name\":225,\"version\":111}");
            using (var legacy = (Control)New("PdmTaskPaneControl", "兼容旧偏好"))
            {
                host.Controls.Add(legacy); legacy.CreateControl();
                var widths = DesignRightColumnWidths(legacy);
                TreeCheck(widths[0] == (int)Math.Round(111 * legacy.DeviceDpi / 96d) && widths[1] == defaultRightWidths[1],
                    "旧偏好没有保留原版本宽度和默认状态列宽");
            }
            Console.WriteLine("PASS: 兼容只保存名称和版本宽度的旧版偏好");

            File.WriteAllText(settings, "invalid-json");
            using (var recovered = (Control)New("PdmTaskPaneControl", "设置容错"))
            {
                host.Controls.Add(recovered); recovered.CreateControl();
                TreeCheck(DesignRightColumnWidths(recovered).SequenceEqual(defaultRightWidths), "损坏的列宽设置未回退默认值");
            }
            Console.WriteLine("PASS: Invalid preferences safely fall back to default widths");
        }
        finally { pathField?.SetValue(null, originalPath); }
    }

    static void DesignDeepColumnClip(object pane)
    {
        var tree = (TreeView)Field(pane, "structureTree");
        var columns = DesignColumns(pane);
        var node = new TreeNode("深层组件") { Tag = New("CadTreeNode") };
        for (var level = 0; level < 29; level++)
        {
            var parent = new TreeNode("父组件"); parent.Nodes.Add(node); node = parent;
        }
        while (node.Nodes.Count > 0) node = node.Nodes[0];
        var images = (ImageList)Field(pane, "structureImages");
        using (var withIcon = new Bitmap(tree.ClientSize.Width, 24))
        using (var withoutIcon = new Bitmap(tree.ClientSize.Width, 24))
        {
            foreach (var image in new[] { withIcon, withoutIcon })
            using (var graphics = Graphics.FromImage(image))
            {
                node.ImageKey = image == withIcon ? images.Images.Keys[0] : "";
                TreeCall(pane, "DrawStructureNode", tree,
                    new DrawTreeNodeEventArgs(graphics, node, new Rectangle(0, 0, image.Width, 24), TreeNodeStates.Default));
            }
            for (var x = columns[0]; x < withIcon.Width; x++)
                for (var y = 0; y < withIcon.Height; y++)
                    TreeCheck(withIcon.GetPixel(x, y) == withoutIcon.GetPixel(x, y), "深层组件图标越过名称列分隔线");
        }
    }
}
