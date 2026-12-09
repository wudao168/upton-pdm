using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

internal static partial class Program
{
    private static void PropertyLayoutScenario(Form host, bool baseline)
    {
        const int rowCount = 239;
        const int targetWidth = 2340;
        const int filterSamples = 10;
        var coreFields = new[]
        {
            "图号", "名称", "材料", "规格", "分类", "易损件", "物料编码", "零件名称", "型号", "品牌", "备注", "数量", "热处理", "表面处理"
        };
        var additionalFields = new[]
        {
            "设计", "制图", "校对", "批准", "设备型号", "制造商", "检验要求", "装配区域", "尺寸公差", "涂层厚度", "采购来源", "项目备注甲"
        };
        var cards = new[]
        {
            Card("layout-primary", coreFields.Concat(additionalFields).ToArray()),
            Card("layout-secondary", coreFields.Concat(additionalFields.Skip(2)).ToArray())
        };
        var items = Array.CreateInstance(Type("BatchPropertyEditItem"), rowCount);
        for (var index = 0; index < rowCount; index++)
        {
            var group = index % 4 < 2 ? "回归组甲" : "回归组乙";
            var row = Item(group + "-P700031-28000-非标组件-" + (index + 1).ToString("000"), cards[index % 2]);
            Call(row, "SetPropertyValue", "材料", "6061-T6");
            Call(row, "SetPropertyValue", "热处理", "调质处理");
            Call(row, "SetPropertyValue", "表面处理", "黑色阳极氧化");
            Call(row, "SetPropertyValue", "项目号", "P700031-28");
            Call(row, "SetPropertyValue", "项目名称", "锂电池模组自动装配与检测整线项目");
            Call(row, "AcceptChanges");
            items.SetValue(row, index);
        }

        var watch = Stopwatch.StartNew();
        Form CreateDialog(Array data) => (Form)New("BatchPropertyEditDialog", data,
            Array.CreateInstance(Type("PropertyWritebackPreviewItem"), 0), 0, Enum.Parse(Type("PropertyOperationMode"), "BatchEdit"),
            null, null, null, null, null, null, null, null, host.Handle);
        using var dialog = CreateDialog(items);
        var constructMs = watch.Elapsed.TotalMilliseconds;
        DataGridView ShowFixture(Form window, int width)
        {
            window.TopLevel = false;
            window.FormBorderStyle = FormBorderStyle.None;
            window.ShowInTaskbar = false;
            window.WindowState = FormWindowState.Normal;
            window.ClientSize = new Size(width, 850);
            host.Controls.Add(window);
            window.Show();
            Application.DoEvents();
            var displayedGrid = (DataGridView)Field(window, "grid");
            window.ClientSize = new Size(window.ClientSize.Width + width - displayedGrid.ClientSize.Width, window.ClientSize.Height);
            window.PerformLayout();
            displayedGrid.Refresh();
            Application.DoEvents();
            return displayedGrid;
        }
        var grid = ShowFixture(dialog, targetWidth);
        var visibleMs = watch.Elapsed.TotalMilliseconds;
        DataGridViewColumn Column(string title) => grid.Columns.Cast<DataGridViewColumn>().Single(column => column.HeaderText == title);
        string[] DisplayOrder() => grid.Columns.Cast<DataGridViewColumn>().OrderBy(column => column.DisplayIndex).Select(column => column.HeaderText).ToArray();
        void Save(string name)
        {
            using var bitmap = new Bitmap(dialog.Width, dialog.Height);
            dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save(Path.Combine(fixtures, name + ".png"));
        }
        var file = Column("文件");
        var card = Column("属性卡");
        var material = Column("材料");
        var heat = Column("热处理");
        var surface = Column("表面处理");
        var right = Column("项目备注甲");
        var materialIndex = material.DisplayIndex;
        var heatIndex = heat.DisplayIndex;
        var surfaceBounds = grid.GetColumnDisplayRectangle(surface.Index, true);
        var leftWidths = new[] { file.Width, card.Width, Column("项目名称").Width };
        File.WriteAllLines(Path.Combine(fixtures, "left-widths.txt"), leftWidths.Select(width => width.ToString()));
        var horizontal = grid.Controls.OfType<HScrollBar>().Single();
        using var graphics = grid.CreateGraphics();
        Require(grid.Rows.Count == rowCount && Math.Abs(grid.ClientSize.Width - targetWidth) <= 20,
            $"239行属性布局样本未正确显示，rows={grid.Rows.Count} width={grid.ClientSize.Width}");
        Save("property-layout-left");

        if (!baseline)
        {
            Require(materialIndex + 1 == heatIndex, "材料列没有紧邻热处理左侧");
            Require(surfaceBounds.Width == surface.Width && surfaceBounds.Right <= grid.ClientRectangle.Right,
                $"表面处理未在2340列宽的左侧视口完整显示，范围={surfaceBounds}");
            Require(leftWidths[0] >= 130 && leftWidths[1] >= 105 && leftWidths[2] >= 105,
                "左侧优先列仍过窄：文件/属性卡/项目名称=" + string.Join("/", leftWidths));
            Require(Column("新文件名/新值").DisplayIndex == file.DisplayIndex + 1
                && Column("改名类型").DisplayIndex > right.DisplayIndex && Column("改名状态").DisplayIndex > right.DisplayIndex,
                "批量改名列没有保持原有位置");
            var baselineWidthsPath = Environment.GetEnvironmentVariable("UPLM_PROPERTY_LAYOUT_BASELINE_WIDTHS");
            if (!string.IsNullOrWhiteSpace(baselineWidthsPath))
            {
                var baselineWidths = File.ReadAllLines(baselineWidthsPath).Select(int.Parse).ToArray();
                Require(baselineWidths.Length == leftWidths.Length && leftWidths.Zip(baselineWidths, (actual, previous) => actual > previous).All(raised => raised),
                    "左侧优先列较同窗口基线未加宽");
            }
            Require(horizontal.Visible && !right.Displayed, "右侧列未通过可用的横向滚动折叠到视口右边");
        }

        var scrollMs = double.NaN;
        if (horizontal.Visible)
        {
            watch.Restart();
            grid.FirstDisplayedScrollingColumnIndex = right.Index;
            grid.Refresh();
            var scrolledRight = grid.HorizontalScrollingOffset > 0 && right.Displayed;
            scrollMs = watch.Elapsed.TotalMilliseconds;
            if (!baseline)
            {
                Require(scrolledRight, "横向滚动未显示最后一个属性列");
                grid.CurrentCell = grid.Rows[0].Cells[right.Index];
                Require(grid.BeginEdit(true), "右侧字段无法进入编辑");
                ((TextBox)grid.EditingControl).Text = "右侧字段已编辑";
                Require(grid.EndEdit() && (string)Call(items.GetValue(0), "PropertyValue", "项目备注甲") == "右侧字段已编辑",
                    "右侧编辑未写入对应属性");
            }
            Save("property-layout-right");
            grid.CurrentCell = grid.Rows[0].Cells[file.Index];
            grid.HorizontalScrollingOffset = 0;
        }

        Column("品牌").DisplayIndex = Column("型号").DisplayIndex;
        var reordered = DisplayOrder();
        var filter = (TextBox)Field(dialog, "itemFilterText");
        watch.Restart();
        for (var sample = 0; sample < filterSamples; sample++)
        {
            filter.Text = "回归组甲";
            Call(dialog, "ApplyItemFilter");
            Require(grid.Rows.Count == 120, "项目样本过滤行数错误");
            if (!baseline) Require(DisplayOrder().SequenceEqual(reordered), "相同字段集筛选后丢失拖动顺序");
            filter.Text = string.Empty;
            Call(dialog, "ApplyItemFilter");
        }
        var filterMs = watch.Elapsed.TotalMilliseconds / filterSamples;
        if (!baseline)
        {
            Require(DisplayOrder().SequenceEqual(reordered) && grid.Rows.Count == rowCount, "清除筛选后丢失拖动顺序或样本行");
            grid.ClearSelection();
            grid.CurrentCell = grid.Rows[0].Cells[Column("品牌").Index];
            Call(dialog, "PasteGridText", "布局测试品牌\t布局测试型号");
            Require((string)Call(items.GetValue(0), "PropertyValue", "品牌") == "布局测试品牌"
                && (string)Call(items.GetValue(0), "PropertyValue", "型号") == "布局测试型号", "横向布局或拖动列后多列粘贴错位");
        }

        var fixtureCardBytes = new[] { "layout-primary", "layout-secondary" }.Sum(name => new FileInfo(Path.Combine(fixtures, name + ".prtprp")).Length);
        Console.WriteLine($"OBSERVED: property-grid baseline={baseline} rows={rowCount} columns={grid.Columns.Count} width={grid.ClientSize.Width} dpi={graphics.DpiX} fixture-card-bytes={fixtureCardBytes} cad-file-bytes=0 left-widths={string.Join("/", leftWidths)} material-index={materialIndex} heat-index={heatIndex} surface-visible-width={surfaceBounds.Width} scroll-ms={scrollMs:F2} construct-ms={constructMs:F2} show-and-draw-ms={visibleMs:F2} filter-pair-ms={filterMs:F2} filter-samples={filterSamples}");
        dialog.Close();
        if (baseline) return;
        Console.WriteLine("PASS: 239行属性表格的材料排序、左侧列、横向滚动编辑、筛选列顺序和粘贴");

        var cardWithoutSurface = Card("layout-without-surface", coreFields.Where(field => field != "表面处理").Concat(additionalFields).ToArray());
        var narrowItems = Array.CreateInstance(Type("BatchPropertyEditItem"), 12);
        for (var index = 0; index < narrowItems.Length; index++)
            narrowItems.SetValue(Item("窄屏验收-" + index, cardWithoutSurface), index);
        using var narrowDialog = CreateDialog(narrowItems);
        var narrowGrid = ShowFixture(narrowDialog, 1280);
        var narrowColumns = narrowGrid.Columns.Cast<DataGridViewColumn>().ToArray();
        var narrowMaterial = narrowColumns.Single(column => column.HeaderText == "材料");
        var narrowHeat = narrowColumns.Single(column => column.HeaderText == "热处理");
        var narrowLast = narrowColumns.Single(column => column.HeaderText == "项目备注甲");
        Require(!narrowColumns.Any(column => column.HeaderText == "表面处理") && narrowMaterial.DisplayIndex + 1 == narrowHeat.DisplayIndex,
            "无表面处理字段时新增了无效列或丢失材料排序");
        Require(Math.Abs(narrowGrid.ClientSize.Width - 1280) <= 20 && narrowGrid.Rows.Count == 12
            && narrowGrid.Controls.OfType<HScrollBar>().Single().Visible, "窄窗格不可横向滚动");
        narrowGrid.FirstDisplayedScrollingColumnIndex = narrowLast.Index;
        Require(narrowLast.Displayed && narrowGrid.HorizontalScrollingOffset > 0, "窄窗格的右侧属性无法查看");
        narrowDialog.Close();
        Console.WriteLine("PASS: 1280像素窄表格在无表面处理字段时保留列序和右侧滚动");
    }
}
