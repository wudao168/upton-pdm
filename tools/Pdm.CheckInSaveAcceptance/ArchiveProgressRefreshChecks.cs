using System;
using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class Program
{
    static async Task ArchiveProgressRefreshScenario(Form host, string output)
    {
        Directory.CreateDirectory(output);
        var root = LinkedNode(output, "进度回归.SLDASM", "Assembly");
        var nodes = Enumerable.Range(1, 120).Select(index =>
        {
            var node = LinkedNode(output, "进度样件-" + index + ".SLDPRT", "Part");
            Set(node, "DocumentId", null); ((IList)Get(root, "Children")).Add(node); return node;
        }).Prepend(root).ToArray();
        var session = Type("ArchiveSession").GetMethod("Start", Flags).Invoke(null, new object[] { host.Handle, CancellationToken.None });
        await (Task)Get(session, "Ready");
        void Check(bool condition, string message) { TreeCheck(condition, message); Console.WriteLine("PASS: " + message); }
        try
        {
            ArchiveUi(session, () =>
            {
                CheckPlmTitleBarIcon(ArchiveWindow(session), "存档窗口", Check);
                return true;
            });
            var driver = Task.Run(async () =>
            {
                try
                {
                    await TreeWait(() => ArchiveUi(session, () => ((Panel)Field(ArchiveWindow(session), "selection")).Controls.OfType<Form>().Any()), "未显示存档列表");
                    ArchiveUi(session, () =>
                    {
                        var window = ArchiveWindow(session);
                        var form = ((Panel)Field(window, "selection")).Controls.OfType<Form>().Single();
                        window.BeginInvoke((Action)(() => ((Button)Field(form, "operationCancel")).PerformClick())); return true;
                    });
                }
                catch { TreeCall(session, "RequestCancellation"); throw; }
            });
            ArchiveUi(session, () =>
            {
                var form = (Form)New("BatchOperationDialog", root, LinkedItems(nodes), Array.CreateInstance(Type("ProjectDto"), 0), null, "tester",
                    Enum.Parse(Type("BatchOperationKind"), "CheckIn"), null, null, null, false, false, 0);
                return TreeCall(session, "ShowInline", form, true);
            });
            await driver;
            CheckSegmentedArchiveProgress(output, Check);
            Console.WriteLine("INFO: 存档列表已就绪，开始阶段3/4和4/4的密集进度检查");
            foreach (var phase in new[] { 3, 4 })
            {
                TreeCall(session, "SetPhase", phase, "开始密集进度检查");
                var beforeTicks = ArchiveUi(session, () => (int)Get(ArchiveWindow(session), "RefreshTicks"));
                var beforeElapsed = ArchiveUi(session, () => ((Label)Field(ArchiveWindow(session), "elapsed")).Text);
                var phaseWatch = Stopwatch.StartNew();
                const int updates = 1200;
                var producer = Task.Run(() =>
                {
                    for (var index = 0; index < updates; index++)
                    {
                        var fileName = (string)Get(nodes[1 + index % (nodes.Length - 1)], "FileName");
                        TreeCall(session, "ReportFile", index, updates, fileName, "阶段" + phase + "/4：进度回归记录 " + index);
                        if (index % 16 == 15) Thread.Sleep(20);
                    }
                });
                Thread.Sleep(1200); // CAD caller remains blocked while progress comes from another thread.
                var sample = Task.Run(() => ArchiveUi(session, () => new[]
                {
                    Convert.ToString(Get(ArchiveWindow(session), "RefreshTicks")),
                    ((Label)Field(ArchiveWindow(session), "elapsed")).Text,
                    phaseWatch.ElapsedMilliseconds.ToString()
                }));
                var responsive = await Task.WhenAny(sample, Task.Delay(2500)) == sample;
                await producer;
                Console.WriteLine("INFO: 阶段" + phase + "/4已发送" + updates + "条进度");
                Check(responsive, "阶段" + phase + "/4：密集进度期间存档窗口可及时响应");
                var snapshot = await sample;
                Console.WriteLine("INFO: 阶段" + phase + "，刷新次数=" + beforeTicks + "→" + snapshot[0]
                    + "，计时=" + beforeElapsed + "→" + snapshot[1] + "，采样时刻=" + snapshot[2] + "毫秒");
                Check(int.Parse(snapshot[0]) >= beforeTicks + 2 && snapshot[1] != beforeElapsed,
                    "阶段" + phase + "/4：CAD线程阻塞和密集更新期间，计时持续刷新");
                TreeCall(session, "ReportFile", updates, updates, (string)Get(nodes[1], "FileName"), "阶段" + phase + "/4：本阶段已完成");
                ArchiveUi(session, () =>
                {
                    var window = ArchiveWindow(session); var history = ((TextBox)Field(window, "history")).Text;
                    var step = phase == 3 ? "阶段2/3：准备文件 · 固定快照与最终校验" : "阶段3/3：提交并核对结果 · 上传文件";
                    Check(Enumerable.Range(0, updates).All(index => history.Contains(step + "｜进度回归记录 " + index + "　")),
                        "阶段" + phase + "/4：批量刷新保留每一条过程记录");
                    Check(((Control)Field(window, "progress")).Text.Replace(" ", string.Empty).Contains(updates + "/" + updates)
                        && ((Label)Field(window, "stage")).Text.Contains("本阶段已完成"), "阶段" + phase + "/4：显示最新实际进度");
                    using (var bitmap = new Bitmap(window.Width, window.Height))
                    {
                        window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                        bitmap.Save(Path.Combine(output, "phase-" + phase + ".png"));
                    }
                    return true;
                });
            }
            TreeCall(session, "SetStep", 9, "正在提交整批版本，等待服务器确认…", 1);
            ArchiveUi(session, () =>
            {
                Check(((Control)Field(ArchiveWindow(session), "progress")).Text.Replace(" ", string.Empty).Contains("0/1"),
                    "等待服务器提交时显示0/1批，不提前宣布存档完成");
                return true;
            });
            TreeCall(session, "Complete", "服务器已确认整批存档。", false, false);
            ArchiveUi(session, () => { Check(((Label)Field(ArchiveWindow(session), "resultState")).Text.Contains("成功") && ((Control)Field(ArchiveWindow(session), "progress")).Text.Contains("100%"), "最终结果保持全部进度记录的顺序并在服务器确认后成功结束"); return true; });
        }
        finally { ArchiveClose(session); await (Task)Get(session, "Closed"); ((IDisposable)session).Dispose(); }
    }

    private static void CheckPlmTitleBarIcon(Form window, string windowName, Action<bool, string> check)
    {
        const string assetName = "Upton.Pdm.SolidWorks.Assets.PlmMonochrome.png";
        const string assetHash = "3F19D33915BF35262123100C9D0F33D1A31DD044D504466479EF8BEEDA5B08B7";
        const uint getWindowIcon = 0x007F;
        using var asset = window.GetType().Assembly.GetManifestResourceStream(assetName);
        void Check(bool condition, string message) => check(condition, windowName + " " + message);
        Check(asset != null, "可读取共享 PLM 图标资源");
        using var hash = SHA256.Create();
        Check(BitConverter.ToString(hash.ComputeHash(asset)).Replace("-", string.Empty) == assetHash,
            "嵌入的图标与黑色 PLM 来源资产一致");
        asset.Position = 0;
        using var artwork = new Bitmap(asset);
        var handle = SendMessage(window.Handle, getWindowIcon, IntPtr.Zero, IntPtr.Zero);
        Check(window.ShowIcon && handle != IntPtr.Zero, "已加载原生标题栏小图标");
        using var titleIcon = Icon.FromHandle(handle);
        using var rendered = titleIcon.ToBitmap();
        var size = SystemInformation.SmallIconSize;
        Check(rendered.Size == size, "标题栏使用系统小图标尺寸 " + size.Width + "×" + size.Height);

        var scale = Math.Min((double)size.Width / artwork.Width, (double)size.Height / artwork.Height);
        var fitted = new Size((int)Math.Round(artwork.Width * scale), (int)Math.Round(artwork.Height * scale));
        using var expected = new Bitmap(size.Width, size.Height);
        using (var graphics = Graphics.FromImage(expected))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(artwork, new Rectangle((size.Width - fitted.Width) / 2, (size.Height - fitted.Height) / 2, fitted.Width, fitted.Height));
        }
        var shapePixels = 0;
        var matchedPixels = 0;
        var transparentPixels = 0;
        var darkInk = true;
        for (var x = 0; x < size.Width; x++)
            for (var y = 0; y < size.Height; y++)
            {
                var pixel = rendered.GetPixel(x, y);
                var actualInk = pixel.A >= 128;
                var expectedInk = expected.GetPixel(x, y).A >= 128;
                if (actualInk || expectedInk) shapePixels++;
                if (actualInk && expectedInk) matchedPixels++;
                if (pixel.A == 0) transparentPixels++;
                if (actualInk && (pixel.R > 16 || pixel.G > 16 || pixel.B > 16)) darkInk = false;
            }
        Check(shapePixels > 0 && matchedPixels >= shapePixels * .9 && transparentPixels > 0 && darkInk,
            "原生标题栏图标保持黑色 PLM 轮廓及透明背景");
    }

    private static void CheckSegmentedArchiveProgress(string output, Action<bool, string> check)
    {
        using var progress = (Control)New("ArchiveProgressBar");
        using var font = new Font("Microsoft YaHei UI", 9F);
        progress.Font = font;
        progress.Size = new Size(640, 28);
        Rectangle Bounds(int step) => (Rectangle)TreeCall(progress, "StepBounds", step);
        string Status(int step) => (string)TreeCall(progress, "StepStatus", step);
        void Report(int step, int completed, int total) => TreeCall(progress, "Report", step, completed, total);
        bool HasFill(Bitmap image, int step, Color color)
        {
            var bounds = Bounds(step);
            return Enumerable.Range(bounds.Left, bounds.Width)
                .Any(x => image.GetPixel(x, bounds.Bottom - 1).ToArgb() == color.ToArgb());
        }

        Report(1, 1, 2);
        Report(3, 2, 8);
        check(Status(1) == "100%" && Status(2) == "待开始" && Status(3) == "25%",
            "完成、跳过和当前步骤分别显示自己的进度");
        foreach (var width in new[] { 640, 641, 280 })
        {
            progress.Width = width;
            var rows = Enumerable.Range(1, 10).Select(Bounds).ToArray();
            var gaps = rows.Zip(rows.Skip(1), (left, right) => right.Left - left.Right).ToArray();
            check(gaps.Length == 9 && gaps.All(gap => gap == 2),
                width + " 像素宽时九个间隙均为 2 像素，实测 " + string.Join("/", gaps));
            check(rows.All(bounds => bounds.Width > 0 && bounds.Top == rows[0].Top && bounds.Height == rows[0].Height)
                && rows[0].Height == progress.ClientSize.Height - 2 * rows[0].Top
                && rows[rows.Length - 1].Right == progress.ClientSize.Width - rows[0].Left,
                width + " 像素宽时十个步骤块保持单行且左右内距一致");
        }
        progress.Width = 640;
        using (var image = new Bitmap(progress.Width, progress.Height))
        {
            progress.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            var y = Bounds(1).Bottom - 1;
            var background = SystemColors.Window.ToArgb();
            check(Enumerable.Range(1, 9).All(step =>
            {
                var firstGapPixel = Bounds(step).Right;
                return image.GetPixel(firstGapPixel - 1, y).ToArgb() != background
                    && image.GetPixel(firstGapPixel, y).ToArgb() == background
                    && image.GetPixel(firstGapPixel + 1, y).ToArgb() == background
                    && image.GetPixel(firstGapPixel + 2, y).ToArgb() != background;
            }), "进度条实际绘制的九个留白与边界一致");
            check(HasFill(image, 1, Color.FromArgb(16, 185, 129)) && HasFill(image, 3, Color.FromArgb(255, 149, 0)),
                "已完成步骤与正在准备文件分别使用绿色和橙色");
            image.Save(Path.Combine(output, "progress-segments-counted.png"));
        }

        Report(8, 0, 0);
        check(Status(3) == "100%" && Status(8) == "进行中" && Status(9) == "待开始"
            && (bool)Get(progress, "IsIndeterminate"), "总数未知时只将当前步骤显示为进行中");
        TreeCall(progress, "Animate");
        using (var image = new Bitmap(progress.Width, progress.Height))
        {
            progress.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            check(HasFill(image, 8, Color.FromArgb(90, 200, 250)), "提交阶段使用标识蓝色显示独立活动块");
            image.Save(Path.Combine(output, "progress-segments-indeterminate.png"));
        }

        Report(9, 0, 1);
        progress.Width = 280;
        progress.Text += "｜当前文件 00:00:01";
        var batch = Bounds(9);
        TreeCall(progress, "OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, batch.Left + 1, batch.Top + 1, 0));
        var tooltip = ((ToolTip)Field(progress, "stepTip")).GetToolTip(progress);
        check(tooltip.Contains("整批提交") && tooltip.Contains("0 / 1") && tooltip.Contains("当前文件 00:00:01"),
            "窄宽度悬停保留完整步骤名、真实数量和耗时");
        TreeCall(progress, "Finish", true);
        check(Status(9) == "0%" && Status(10) == "待开始" && progress.Text.Contains("已停止"),
            "失败时保留未确认的提交进度，无后续同步进度");
    }
}
