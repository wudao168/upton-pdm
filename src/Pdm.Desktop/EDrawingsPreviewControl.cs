using System;
using System.Collections.Generic;
using System.Configuration;
using System.Globalization;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

namespace Upton.Pdm.Desktop;

internal sealed class EDrawingsPreviewControl : Forms.UserControl
{
    private static readonly Color PreviewBackground = Color.FromArgb(151, 166, 184);
    private static readonly object DiagnosticLogSync = new();
    private static readonly string DiagnosticLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "UPTON",
        "PLM",
        "Logs",
        "client-edrawings.log");

    private readonly EDrawingsAxHost viewer = new();
    private readonly EDrawingsComponentMenu componentMenu;
    private string contextHighlightedComponent = string.Empty;
    private readonly RecoveryToolStrip toolbar = new();
    private readonly Forms.TextBox measureResultBox = new();
    private readonly Forms.Timer repaintTimer = new();
    private readonly Forms.Timer markupDisplayTimer = new();
    private readonly Forms.Timer markupStateTimer = new();
    private readonly Forms.Timer documentLoadTimer = new();
    private TaskCompletionSource<bool>? documentLoadCompletion;
    private string currentDocumentPath = string.Empty;
    private readonly Dictionary<string, Forms.ToolStripButton> modeButtons = new(StringComparer.OrdinalIgnoreCase);
    private TransparentToolStripRenderer? toolbarRenderer;
    private readonly Forms.ToolStripButton measureButton;
    private object? markupControl;
    private string pendingMarkupPath = string.Empty;
    private string currentDocumentName = string.Empty;
    private int pendingRepaintAttempts;
    private int pendingMarkupDisplayAttempts;
    private bool? lastMarkupModified;
    private bool documentOpen;
    private bool documentReady;
    private bool documentLoadFailed;
    private bool documentTransitioning;
    private int reviewSheetCount;
    private bool measureResultReadFailureLogged;
    private bool disposed;
    private PreviewButtonTheme buttonTheme = PreviewButtonTheme.Resolve("a");

    internal event Action<string>? UserMessageRequested;
    internal event Action<bool>? MarkupModifiedChanged;
    internal event Action<string, string, string>? ComponentSelectionChanged;
    internal event Action<string, string, string, int>? ComponentMenuRequested;
    internal event Action<string, string, string, string>? ComponentActionRequested;

    internal void ApplyTheme(string theme)
    {
        buttonTheme = PreviewButtonTheme.Resolve(theme);
        foreach (Forms.ToolStripItem item in toolbar.Items)
        {
            if (item is not Forms.ToolStripButton button || button.Tag is not string command)
            {
                continue;
            }

            var previousImage = button.Image;
            button.Image = CreateCommandIcon(command, buttonTheme.IconColor);
            previousImage?.Dispose();
        }
        var previousRenderer = toolbarRenderer;
        toolbarRenderer = new TransparentToolStripRenderer(buttonTheme);
        toolbar.Renderer = toolbarRenderer;
        previousRenderer?.Dispose();
        toolbar.Invalidate();
    }

    internal EDrawingsPreviewControl()
    {
        SuspendLayout();
        BackColor = PreviewBackground;

        viewer.Dock = Forms.DockStyle.Fill;
        viewer.BackColor = PreviewBackground;
        viewer.BeginInit();
        Controls.Add(viewer);
        viewer.EndInit();
        viewer.DocumentLoaded += OnDocumentLoaded;
        viewer.DocumentFailed += OnDocumentFailed;
        componentMenu = new EDrawingsComponentMenu(viewer, () => CanUseDocument && modeButtons["select"].Checked);
        viewer.ComponentMouseOver += componentMenu.OnMouseOver;
        componentMenu.Requested += (name, configuration, id) =>
        {
            SetContextHighlight(name);
            ComponentMenuRequested?.Invoke(currentDocumentPath, name, configuration, id);
        };
        componentMenu.Invoked += (name, configuration, command) =>
            ComponentActionRequested?.Invoke(currentDocumentPath, name, configuration, command);
        viewer.ComponentSelected += (name, configuration) =>
        {
            if (documentReady && !documentTransitioning)
            {
                SetContextHighlight(string.Empty);
                ComponentSelectionChanged?.Invoke(currentDocumentPath, name, configuration);
            }
        };
        var configuredSeconds = ConfigurationManager.AppSettings["EDrawingsLoadTimeoutSeconds"];
        var timeoutSeconds = int.TryParse(configuredSeconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 1 && seconds <= int.MaxValue / 1000
            ? seconds
            : 180;
        documentLoadTimer.Interval = timeoutSeconds * 1000;
        documentLoadTimer.Tick += (_, _) => OnDocumentFailed(currentDocumentPath, -1, "加载超时");

        ConfigureToolbar();
        toolbar.PaintResourceFailure += OnToolbarPaintResourceFailure;
        AddModeButton("select", "选择").Checked = true;
        AddModeButton("pan", "平移");
        AddModeButton("rotate", "旋转");
        AddModeButton("zoom", "缩放");
        AddCommandButton("fit", "适合窗口");
        AddToolbarSpacer();
        AddCommandButton("front", "前视");
        AddCommandButton("top", "上视");
        AddCommandButton("right", "右视");
        AddCommandButton("isometric", "等轴测");
        AddToolbarSpacer();
        measureButton = AddModeButton("measure", "测量");

        Controls.Add(toolbar);
        measureResultBox.ReadOnly = true;
        measureResultBox.Multiline = true;
        measureResultBox.ScrollBars = Forms.ScrollBars.Vertical;
        measureResultBox.TabStop = false;
        measureResultBox.BackColor = Color.FromArgb(237, 245, 255);
        measureResultBox.BorderStyle = Forms.BorderStyle.FixedSingle;
        measureResultBox.Font = new Font("Microsoft YaHei UI", 9F);
        measureResultBox.Visible = false;
        Controls.Add(measureResultBox);
        viewer.SendToBack();
        toolbar.BringToFront();
        measureResultBox.BringToFront();

        repaintTimer.Interval = 220;
        repaintTimer.Tick += OnRepaintTimerTick;
        markupDisplayTimer.Interval = 300;
        markupDisplayTimer.Tick += OnMarkupDisplayTimerTick;
        markupStateTimer.Interval = 500;
        markupStateTimer.Tick += OnMarkupStateTimerTick;
        Resize += (_, _) =>
        {
            componentMenu.Reset();
            LayoutOverlays();
            ScheduleRefresh(1);
        };
        VisibleChanged += (_, _) =>
        {
            if (!Visible) componentMenu.Reset();
            if (Visible)
            {
                LayoutOverlays();
                ScheduleRefresh(1);
            }
        };

        Dock = Forms.DockStyle.Fill;
        ResumeLayout(true);
        LayoutOverlays();
    }

    internal bool IsShowingDocument(string path) => CanUseDocument
        && string.Equals(currentDocumentPath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);

    internal void PrepareViewer() => viewer.PrepareViewer();

    internal void EndReview()
    {
        reviewSheetCount = 0;
        if (CanUseDocument) viewer.RestoreStandardMode();
    }

    internal (int Page, int Count) ReadReviewSheet(int? requestedPage)
    {
        if (!CanUseDocument || !Visible || !viewer.Visible || viewer.ClientSize.Width <= 0 || viewer.ClientSize.Height <= 0)
            return default;
        dynamic control = viewer.ActiveControl;
        // 核对版本缓存的完整路径。即使 ActiveX 内部切到了同名图纸，也不能替原图计时。
        if (!MatchesCurrentDocument((string)control.FileName)) return default;
        if (reviewSheetCount < 1)
        {
            int count = control.SheetCount;
            if (count < 1) return default;
            if (count > 1 && !viewer.PrepareReviewSheets()) return default;
            reviewSheetCount = count;
        }
        if (requestedPage is int target)
        {
            if (target < 1 || target > reviewSheetCount) return default;
            control.ShowSheet(target - 1);
            ScheduleRefresh(1);
        }
        // eDrawings 返回从 0 开始的页号。只报告实际回读值，不把翻页请求当作切换成功。
        int index = control.CurrentSheetIndex;
        return index >= 0 && index < reviewSheetCount ? (index + 1, reviewSheetCount) : default;
    }

    internal void EnableComponentMenu(bool enabled) => componentMenu.SetEnabled(enabled);

    internal void ShowComponentMenu(int id, string title, bool open, bool bom) =>
        componentMenu.Show(id, title, open, bom);

    private void SetContextHighlight(string name)
    {
        if (contextHighlightedComponent == name) return;
        try
        {
            dynamic control = viewer.ActiveControl;
            const int highlight = 2; // eMVHighlight
            if (contextHighlightedComponent.Length > 0) control.ComponentState[contextHighlightedComponent, highlight] = false;
            if (name.Length > 0) control.ComponentState[name, highlight] = true;
        }
        catch (Exception error)
        {
            WriteDiagnostic("组件高亮失败", error.ToString());
        }
        contextHighlightedComponent = name;
    }

    internal Task OpenDocumentAsync(string path, string? markupPath = null)
    {
        ThrowIfDisposed();
        CloseDocument();
        var documentName = Path.GetFileName(path);
        pendingMarkupPath = markupPath != null && File.Exists(markupPath) ? markupPath : string.Empty;
        WriteDiagnostic("open-start", Path.GetFullPath(path));
        documentTransitioning = true;
        documentOpen = true;
        documentReady = false;
        documentLoadFailed = false;
        currentDocumentName = documentName;
        currentDocumentPath = Path.GetFullPath(path);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        documentLoadCompletion = completion;
        try
        {
            viewer.OpenDocument(path);
            WriteDiagnostic("open-accepted", currentDocumentPath);
            if (!documentReady && documentLoadCompletion == completion) documentLoadTimer.Start();
        }
        catch (Exception exception)
        {
            documentOpen = false;
            currentDocumentName = string.Empty;
            documentLoadTimer.Stop();
            documentLoadCompletion = null;
            WriteDiagnostic("open-failed", $"{documentName} | {exception.GetType().Name}: {exception.Message}");
            completion.TrySetException(new InvalidOperationException("eDrawings预览启动失败，请关闭预览后重试；若仍失败，请检查本机eDrawings组件。"));
        }
        finally
        {
            documentTransitioning = false;
        }
        UpdateToolbarState();
        SetMarkupModified(false, true);
        LayoutOverlays();
        return completion.Task;
    }

    internal void SaveMarkup(string path)
    {
        ThrowIfDisposed();
        if (!CanUseDocument)
        {
            throw new InvalidOperationException("当前预览尚未加载完成，不能保存批注。");
        }

        dynamic control = viewer.ActiveControl;
        markupControl ??= control.CoCreateInstance("{9FCFE7FE-2ED5-4720-94F9-6B712F7D11A2}");
        if (markupControl == null)
        {
            throw new InvalidOperationException("当前 eDrawings 控件未提供图形批注组件。");
        }

        dynamic markup = markupControl;
        markup.ShowSaveMarkup(path, false);
    }

    private void OnDocumentLoaded(string fileName)
    {
        if (disposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(new Action<string>(OnDocumentLoaded), fileName);
            return;
        }

        if (documentTransitioning)
        {
            BeginInvoke(new Action<string>(OnDocumentLoaded), fileName);
            return;
        }

        if (!documentOpen || documentLoadFailed
            || !MatchesCurrentDocument(fileName))
        {
            return;
        }

        documentReady = true;
        documentLoadTimer.Stop();
        viewer.SetLoadingSilent(false);
        documentLoadCompletion?.TrySetResult(true);
        documentLoadCompletion = null;
        UpdateToolbarState();
        markupStateTimer.Start();
        LayoutOverlays();
        ScheduleRefresh(1);
        WriteDiagnostic("load-complete", currentDocumentPath);

        if (string.IsNullOrWhiteSpace(pendingMarkupPath))
        {
            return;
        }

        var markupPath = pendingMarkupPath;
        pendingMarkupPath = string.Empty;
        try
        {
            dynamic control = viewer.ActiveControl;
            markupControl ??= control.CoCreateInstance("{9FCFE7FE-2ED5-4720-94F9-6B712F7D11A2}");
            if (markupControl == null)
            {
                throw new InvalidOperationException("当前 eDrawings 控件未提供图形批注组件。");
            }

            viewer.OpenMarkup(markupPath);
            viewer.ApplyDocumentSafety();
            pendingMarkupDisplayAttempts = 8;
            markupDisplayTimer.Stop();
            WriteDiagnostic("markup-load-complete", $"{Path.GetFileName(fileName)} | {Path.GetFileName(markupPath)}");
        }
        catch (Exception exception)
        {
            WriteDiagnostic("markup-load-failed", $"{Path.GetFileName(fileName)} | {exception.GetType().Name}: {exception.Message}");
            UserMessageRequested?.Invoke($"历史批注加载失败：{exception.Message}");
            return;
        }

        try
        {
            if (TryShowLatestMarkupComment())
            {
                return;
            }
        }
        catch (Exception exception)
        {
            WriteDiagnostic("markup-show-pending", $"{currentDocumentName} | {exception.GetType().Name}: {exception.Message}");
        }

        markupDisplayTimer.Start();
    }

    internal void FitDocument()
    {
        if (!CanUseDocument)
        {
            return;
        }

        componentMenu.Reset();
        try
        {
            dynamic control = viewer.ActiveControl;
            control.ZoomToFit();
        }
        catch
        {
            // Older eDrawings controls may not expose ZoomToFit.
        }

        ScheduleRefresh(2);
    }

    internal void ExecuteCommand(string command)
    {
        if (!CanUseDocument)
        {
            return;
        }
        componentMenu.Reset();

        if (TryGetMarkupOperator(command, out var markupOperator))
        {
            if (!TryActivateMarkup(markupOperator, out var message))
            {
                UserMessageRequested?.Invoke(message);
            }
            return;
        }

        try
        {
            dynamic control = viewer.ActiveControl;
            switch (command)
            {
                case "select":
                    control.ViewOperator = 0;
                    break;
                case "rotate":
                    control.ViewOperator = 1;
                    break;
                case "zoom":
                    control.ViewOperator = 2;
                    break;
                case "pan":
                    control.ViewOperator = 4;
                    break;
                case "fit":
                    control.ViewOrientation = 7;
                    break;
                case "front":
                    control.ViewOrientation = 0;
                    break;
                case "top":
                    control.ViewOrientation = 2;
                    break;
                case "right":
                    control.ViewOrientation = 5;
                    break;
                case "isometric":
                    control.ViewOrientation = 6;
                    break;
            }
        }
        catch
        {
            // Some older eDrawings controls do not expose every operator.
        }

        if (command is "fit" or "front" or "top" or "right" or "isometric")
        {
            ScheduleRefresh(2);
        }
    }

    internal bool IsMeasureAvailable
    {
        get
        {
            if (!CanUseDocument)
            {
                return false;
            }

            try
            {
                dynamic control = viewer.ActiveControl;
                return control.IsMeasureEnabled;
            }
            catch
            {
                return false;
            }
        }
    }

    internal bool TryActivateMeasure(out string message)
    {
        message = string.Empty;
        if (!IsMeasureAvailable)
        {
            message = "当前图档未启用测量，不能使用测量工具。";
            return false;
        }

        try
        {
            dynamic control = viewer.ActiveControl;
            markupControl = null;
            markupControl = control.CoCreateInstance("{9FCFE7FE-2ED5-4720-94F9-6B712F7D11A2}");
            if (markupControl == null)
            {
                message = "当前 eDrawings 控件未提供测量组件。";
                return false;
            }

            dynamic markup = markupControl;
            markup.ViewOperator = 11;
            measureResultReadFailureLogged = false;
            measureResultBox.Text = string.Empty;
            measureResultBox.Visible = false;
            WriteDiagnostic("measure-activate", currentDocumentName);
            return true;
        }
        catch (Exception exception)
        {
            message = $"测量工具启动失败：{exception.Message}";
            return false;
        }
    }

    private bool TryActivateMarkup(int markupOperator, out string message)
    {
        message = string.Empty;
        WriteDiagnostic("markup-activate-start", $"{currentDocumentName} | operator={markupOperator}");
        try
        {
            dynamic control = viewer.ActiveControl;
            markupControl ??= control.CoCreateInstance("{9FCFE7FE-2ED5-4720-94F9-6B712F7D11A2}");
            if (markupControl == null)
            {
                message = "当前 eDrawings 控件未提供图形批注组件。";
                return false;
            }
            dynamic markup = markupControl;
            markup.ViewOperator = markupOperator;
            WriteDiagnostic("markup-activate-complete", $"{currentDocumentName} | operator={markupOperator}");
            return true;
        }
        catch (Exception exception)
        {
            WriteDiagnostic("markup-activate-failed", $"{currentDocumentName} | operator={markupOperator} | {exception.GetType().Name}: {exception.Message}");
            message = $"图形批注工具启动失败：{exception.Message}";
            return false;
        }
    }

    private static bool TryGetMarkupOperator(string command, out int markupOperator)
    {
        markupOperator = command switch
        {
            "markup-text-leader" => 0,
            "markup-text" => 1,
            "markup-cloud-leader" => 2,
            "markup-cloud-text" => 3,
            "markup-cloud" => 4,
            "markup-line" => 5,
            "markup-rectangle" => 6,
            "markup-circle" => 7,
            "markup-spline" => 9,
            "markup-stamp" => 14,
            _ => -1,
        };
        return markupOperator >= 0;
    }

    private bool MatchesCurrentDocument(string fileName) => !string.IsNullOrWhiteSpace(fileName)
        && string.Equals(Path.GetFullPath(fileName), currentDocumentPath, StringComparison.OrdinalIgnoreCase);

    private void OnDocumentFailed(string fileName, int errorCode, string error)
    {
        if (disposed) return;
        if (InvokeRequired || documentTransitioning)
        {
            BeginInvoke(new Action<string, int, string>(OnDocumentFailed), fileName, errorCode, error);
            return;
        }
        if (!documentOpen || documentLoadFailed || !MatchesCurrentDocument(fileName)) return;
        documentLoadFailed = true;
        documentLoadTimer.Stop();
        documentReady = false;
        viewer.SetLoadingSilent(false);
        UpdateToolbarState();
        WriteDiagnostic("load-failed", $"{currentDocumentPath} | code={errorCode} | {error}");
        var message = errorCode == -1
            ? "eDrawings加载超时，请关闭预览后重试。"
            : Path.GetExtension(currentDocumentPath).Equals(".slddrw", StringComparison.OrdinalIgnoreCase)
                ? "eDrawings无法读取此版本工程图。请在SolidWorks中打开最新版本，完整还原引用模型并重建、保存后重新存档；重新下载同一版本无法补齐缺失的显示数据。"
                : "eDrawings无法读取此版本图档，请在SolidWorks中检查文件后重新存档。";
        documentLoadCompletion?.TrySetException(new InvalidOperationException(message));
        documentLoadCompletion = null;
    }

    internal void RefreshPreview()
    {
        ScheduleRefresh(1);
    }

    internal void CloseDocument()
    {
        if (disposed)
        {
            return;
        }

        repaintTimer.Stop();
        componentMenu.SetEnabled(false);
        contextHighlightedComponent = string.Empty;
        documentLoadTimer.Stop();
        documentLoadCompletion?.TrySetCanceled();
        documentLoadCompletion = null;
        markupDisplayTimer.Stop();
        reviewSheetCount = 0;
        markupStateTimer.Stop();
        pendingRepaintAttempts = 0;
        pendingMarkupDisplayAttempts = 0;
        pendingMarkupPath = string.Empty;
        markupControl = null;
        measureResultReadFailureLogged = false;
        measureResultBox.Text = string.Empty;
        measureResultBox.Visible = false;
        documentReady = false;
        SetMarkupModified(false, true);
        if (!documentOpen)
        {
            currentDocumentPath = string.Empty;
            UpdateToolbarState();
            return;
        }

        documentTransitioning = true;
        documentOpen = false;
        WriteDiagnostic("close-start", currentDocumentPath);
        try
        {
            viewer.CloseDocument();
            WriteDiagnostic("close-complete", currentDocumentPath);
        }
        finally
        {
            currentDocumentName = string.Empty;
            currentDocumentPath = string.Empty;
            documentTransitioning = false;
            UpdateToolbarState();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            CloseDocument();
            componentMenu.Dispose();
            repaintTimer.Dispose();
            documentLoadTimer.Dispose();
            markupDisplayTimer.Dispose();
            markupStateTimer.Dispose();
            viewer.Dispose();
            disposed = true;
            base.Dispose(true);
            toolbarRenderer?.Dispose();
            toolbarRenderer = null;
            return;
        }

        base.Dispose(disposing);
    }

    private void ConfigureToolbar()
    {
        toolbar.AutoSize = true;
        toolbar.BackColor = PreviewBackground;
        toolbar.CanOverflow = false;
        toolbar.Dock = Forms.DockStyle.None;
        toolbar.GripStyle = Forms.ToolStripGripStyle.Hidden;
        toolbar.ImageScalingSize = new Size(26, 26);
        toolbar.Padding = Forms.Padding.Empty;
        toolbarRenderer = new TransparentToolStripRenderer(buttonTheme);
        toolbar.Renderer = toolbarRenderer;
        toolbar.ShowItemToolTips = true;
        toolbar.TabStop = false;
    }

    private Forms.ToolStripButton AddModeButton(string command, string toolTip)
    {
        var button = CreateButton(command, toolTip);
        button.CheckOnClick = true;
        button.Click += OnModeButtonClick;
        toolbar.Items.Add(button);
        modeButtons[command] = button;
        return button;
    }

    private Forms.ToolStripButton AddCommandButton(string command, string toolTip)
    {
        var button = CreateButton(command, toolTip);
        button.Click += (_, _) => ExecuteCommand(command);
        toolbar.Items.Add(button);
        return button;
    }

    private void AddToolbarSpacer()
    {
        toolbar.Items.Add(new Forms.ToolStripLabel
        {
            AutoSize = false,
            Enabled = false,
            Size = new Size(8, 40),
        });
    }

    private Forms.ToolStripButton CreateButton(string command, string toolTip)
    {
        return new Forms.ToolStripButton
        {
            AccessibleName = toolTip,
            AutoSize = false,
            DisplayStyle = Forms.ToolStripItemDisplayStyle.Image,
            Height = 40,
            Image = CreateCommandIcon(command, buttonTheme.IconColor),
            ImageScaling = Forms.ToolStripItemImageScaling.None,
            Margin = new Forms.Padding(3, 0, 3, 0),
            Tag = command,
            ToolTipText = toolTip,
            Width = 44,
        };
    }

    private static Bitmap CreateCommandIcon(string command, Color color)
    {
        var bitmap = new Bitmap(26, 26);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

        using var pen = new Pen(color, 1.8F)
        {
            EndCap = LineCap.Round,
            StartCap = LineCap.Round,
        };
        using var brush = new SolidBrush(color);

        switch (command)
        {
            case "select":
                graphics.DrawPolygon(pen, new[]
                {
                    new PointF(6, 3), new PointF(19, 12), new PointF(13, 13),
                    new PointF(17, 21), new PointF(13, 23), new PointF(9, 15), new PointF(5, 19),
                });
                break;
            case "pan":
                graphics.DrawLine(pen, 13, 3, 13, 23);
                graphics.DrawLine(pen, 3, 13, 23, 13);
                DrawArrowHead(graphics, pen, new PointF(13, 3), new PointF(13, 8));
                DrawArrowHead(graphics, pen, new PointF(13, 23), new PointF(13, 18));
                DrawArrowHead(graphics, pen, new PointF(3, 13), new PointF(8, 13));
                DrawArrowHead(graphics, pen, new PointF(23, 13), new PointF(18, 13));
                break;
            case "rotate":
                graphics.DrawArc(pen, 4, 4, 18, 18, 45, 285);
                DrawArrowHead(graphics, pen, new PointF(20, 5), new PointF(16, 5));
                break;
            case "zoom":
                graphics.DrawEllipse(pen, 4, 4, 13, 13);
                graphics.DrawLine(pen, 15, 15, 22, 22);
                graphics.DrawLine(pen, 8, 10.5F, 13, 10.5F);
                graphics.DrawLine(pen, 10.5F, 8, 10.5F, 13);
                break;
            case "fit":
                graphics.DrawLines(pen, new[] { new Point(10, 4), new Point(4, 4), new Point(4, 10) });
                graphics.DrawLines(pen, new[] { new Point(16, 4), new Point(22, 4), new Point(22, 10) });
                graphics.DrawLines(pen, new[] { new Point(4, 16), new Point(4, 22), new Point(10, 22) });
                graphics.DrawLines(pen, new[] { new Point(22, 16), new Point(22, 22), new Point(16, 22) });
                break;
            case "front":
                DrawCube(graphics, pen, "front");
                break;
            case "top":
                DrawCube(graphics, pen, "top");
                break;
            case "right":
                DrawCube(graphics, pen, "right");
                break;
            case "isometric":
                DrawCube(graphics, pen, "isometric");
                break;
            case "measure":
                graphics.TranslateTransform(13, 13);
                graphics.RotateTransform(-38);
                graphics.DrawRectangle(pen, -10, -4, 20, 8);
                for (var x = -6; x <= 6; x += 4)
                {
                    graphics.DrawLine(pen, x, -4, x, -1);
                }
                graphics.ResetTransform();
                break;
            default:
                graphics.FillEllipse(brush, 9, 9, 8, 8);
                break;
        }

        return bitmap;
    }

    private static void DrawArrowHead(Graphics graphics, Pen pen, PointF tip, PointF toward)
    {
        var dx = toward.X - tip.X;
        var dy = toward.Y - tip.Y;
        var length = Math.Max(1F, (float)Math.Sqrt((dx * dx) + (dy * dy)));
        var ux = dx / length;
        var uy = dy / length;
        var px = -uy;
        var py = ux;
        graphics.DrawLine(pen, tip, new PointF(tip.X + (ux * 4F) + (px * 3F), tip.Y + (uy * 4F) + (py * 3F)));
        graphics.DrawLine(pen, tip, new PointF(tip.X + (ux * 4F) - (px * 3F), tip.Y + (uy * 4F) - (py * 3F)));
    }

    private static void DrawCube(Graphics graphics, Pen pen, string highlightedFace)
    {
        var top = new[] { new PointF(13, 3), new PointF(22, 8), new PointF(13, 13), new PointF(4, 8) };
        var front = new[] { new PointF(4, 8), new PointF(13, 13), new PointF(13, 23), new PointF(4, 18) };
        var right = new[] { new PointF(13, 13), new PointF(22, 8), new PointF(22, 18), new PointF(13, 23) };
        using var faceBrush = new SolidBrush(Color.FromArgb(90, 59, 130, 246));
        using var isoBrush = new SolidBrush(Color.FromArgb(48, 59, 130, 246));

        if (highlightedFace == "isometric")
        {
            graphics.FillPolygon(isoBrush, top);
            graphics.FillPolygon(isoBrush, front);
            graphics.FillPolygon(isoBrush, right);
        }
        else if (highlightedFace == "top")
        {
            graphics.FillPolygon(faceBrush, top);
        }
        else if (highlightedFace == "front")
        {
            graphics.FillPolygon(faceBrush, front);
        }
        else if (highlightedFace == "right")
        {
            graphics.FillPolygon(faceBrush, right);
        }

        graphics.DrawPolygon(pen, top);
        graphics.DrawPolygon(pen, front);
        graphics.DrawPolygon(pen, right);
    }

    private void OnModeButtonClick(object? sender, EventArgs eventArgs)
    {
        if (sender is not Forms.ToolStripButton button || button.Tag is not string command)
        {
            return;
        }

        if (command == "measure")
        {
            if (!TryActivateMeasure(out var message))
            {
                button.Checked = false;
                UserMessageRequested?.Invoke(message);
                SelectMode("select");
                return;
            }
        }
        else
        {
            ExecuteCommand(command);
        }

        SelectMode(command);
    }

    private void SelectMode(string command)
    {
        foreach (var item in modeButtons)
        {
            item.Value.Checked = string.Equals(item.Key, command, StringComparison.OrdinalIgnoreCase);
        }
        if (command != "measure")
        {
            measureResultBox.Visible = false;
        }
    }

    private void LayoutOverlays()
    {
        if (disposed || ClientSize.Width <= 0)
        {
            return;
        }

        toolbar.PerformLayout();
        toolbar.Location = new Point(Math.Max(8, (ClientSize.Width - toolbar.Width) / 2), 10);
        toolbar.BringToFront();
        measureResultBox.Size = new Size(Math.Min(460, Math.Max(120, ClientSize.Width - 24)), 90);
        measureResultBox.Location = new Point(12, Math.Max(12, ClientSize.Height - measureResultBox.Height - 12));
        measureResultBox.BringToFront();
    }

    private void OnToolbarPaintResourceFailure(OutOfMemoryException exception)
    {
        WriteDiagnostic("toolbar-paint-recovered", $"{currentDocumentName} | {exception.Message}");
    }

    private void ScheduleRefresh(int attempts)
    {
        if (!CanUseDocument || !IsHandleCreated || !Visible)
        {
            return;
        }

        pendingRepaintAttempts = Math.Max(pendingRepaintAttempts, attempts);
        if (!repaintTimer.Enabled)
        {
            repaintTimer.Start();
        }
    }

    private void OnRepaintTimerTick(object? sender, EventArgs eventArgs)
    {
        repaintTimer.Stop();
        if (!CanUseDocument || !Visible)
        {
            pendingRepaintAttempts = 0;
            return;
        }

        RedrawNow();
        pendingRepaintAttempts--;
        if (pendingRepaintAttempts > 0)
        {
            repaintTimer.Start();
        }
    }

    private void OnMarkupDisplayTimerTick(object? sender, EventArgs eventArgs)
    {
        markupDisplayTimer.Stop();
        if (!CanUseDocument || !Visible)
        {
            pendingMarkupDisplayAttempts = 0;
            return;
        }

        try
        {
            if (TryShowLatestMarkupComment())
            {
                return;
            }
        }
        catch (Exception exception)
        {
            if (pendingMarkupDisplayAttempts <= 1)
            {
                WriteDiagnostic("markup-show-failed", $"{currentDocumentName} | {exception.GetType().Name}: {exception.Message}");
            }
        }

        pendingMarkupDisplayAttempts--;
        if (pendingMarkupDisplayAttempts > 0)
        {
            markupDisplayTimer.Start();
        }
        else
        {
            WriteDiagnostic("markup-show-empty", currentDocumentName);
        }
    }

    private void OnMarkupStateTimerTick(object? sender, EventArgs eventArgs)
    {
        if (!CanUseDocument)
        {
            return;
        }

        try
        {
            dynamic control = viewer.ActiveControl;
            SetMarkupModified(Convert.ToBoolean(control.IsMarkupModified));
        }
        catch
        {
            // The ActiveX control can briefly reject property reads while changing documents.
        }

        if (!measureButton.Checked || markupControl == null)
        {
            return;
        }

        try
        {
            dynamic markup = markupControl;
            var result = Convert.ToString(markup.MeasureResultString) ?? string.Empty;
            var text = string.IsNullOrWhiteSpace(result) ? string.Empty : $"测量结果\r\n{result}";
            if (measureResultBox.Text != text)
            {
                measureResultBox.Text = text;
                measureResultBox.Visible = text.Length > 0;
                WriteDiagnostic("measure-result", $"{currentDocumentName} | {result.Replace('\r', ' ').Replace('\n', ' ')}");
            }
        }
        catch (Exception exception)
        {
            if (!measureResultReadFailureLogged)
            {
                measureResultReadFailureLogged = true;
                WriteDiagnostic("measure-result-read-failed", $"{currentDocumentName} | {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    private void SetMarkupModified(bool modified, bool force = false)
    {
        if (!force && lastMarkupModified == modified)
        {
            return;
        }

        lastMarkupModified = modified;
        MarkupModifiedChanged?.Invoke(modified);
    }

    private bool TryShowLatestMarkupComment()
    {
        if (markupControl == null
            || !ShowLatestMarkupComment(markupControl, out var commentCount, out var commentId))
        {
            return false;
        }

        pendingMarkupDisplayAttempts = 0;
        WriteDiagnostic("markup-show", $"{currentDocumentName} | count={commentCount} | comment={commentId}");
        ScheduleRefresh(2);
        return true;
    }

    private static bool ShowLatestMarkupComment(object markupControl, out long commentCount, out long commentId)
    {
        dynamic markup = markupControl;
        try
        {
            commentCount = Convert.ToInt64(markup.CommentCountx64);
            if (commentCount > 0)
            {
                commentId = Convert.ToInt64(markup.CommentIDx64[Convert.ToInt32(commentCount - 1)]);
                markup.ShowCommentx64(commentId);
                return true;
            }
        }
        catch (Exception)
        {
            // eDrawings 2022 can reject the x64 comment accessor; use the legacy accessor below.
        }

        var count = Convert.ToInt32(markup.CommentCount);
        commentCount = count;
        if (count <= 0)
        {
            commentId = 0;
            return false;
        }

        var id = Convert.ToInt32(markup.CommentID[count - 1]);
        commentId = id;
        markup.ShowComment(id);
        return true;
    }

    private void RedrawNow()
    {
        if (!CanUseDocument)
        {
            return;
        }

        // OpenDoc performs its own asynchronous scene updates. Forcing UpdateScene/Refresh
        // while the native control is loading or closing can enter EModelView.dll reentrantly.
        viewer.Invalidate(true);
    }

    private void UpdateToolbarState()
    {
        measureButton.Enabled = CanUseDocument;
        measureButton.ToolTipText = measureButton.Enabled ? "测量" : "请先打开图档";
    }

    private bool CanUseDocument => !disposed
        && documentOpen
        && documentReady
        && !documentTransitioning
        && viewer.IsHandleCreated;

    private static void WriteDiagnostic(string action, string detail)
    {
        detail = Upton.Pdm.ClientShared.ClientLogRedaction.Clean(detail);
        Upton.Pdm.ClientShared.ClientDiagnostics.Record(action.EndsWith("failed", StringComparison.Ordinal) ? "error" : "runtime", "预览/" + action, detail);
        try
        {
            lock (DiagnosticLogSync)
            {
                var directory = Path.GetDirectoryName(DiagnosticLogPath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.AppendAllText(
                    DiagnosticLogPath,
                    $"{DateTimeOffset.Now:O} | thread={Environment.CurrentManagedThreadId} | gdi={GetGuiResources(GetCurrentProcess(), 0)} | user={GetGuiResources(GetCurrentProcess(), 1)} | {action} | {detail}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // Diagnostics must never prevent document preview or client shutdown.
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    private sealed class TransparentToolStripRenderer : Forms.ToolStripProfessionalRenderer, IDisposable
    {
        private readonly PreviewButtonTheme theme;
        private readonly SolidBrush shadowBrush = new(Color.FromArgb(35, 15, 23, 42));
        private readonly SolidBrush normalBrush = new(Color.White);
        private readonly SolidBrush hoverBrush;
        private readonly SolidBrush activeBrush;
        private readonly Pen normalBorderPen;
        private readonly Pen activeBorderPen;
        private GraphicsPath? buttonPath;
        private GraphicsPath? shadowPath;
        private Rectangle cachedBounds;
        private bool pathsCreated;
        private bool disposed;

        internal TransparentToolStripRenderer(PreviewButtonTheme theme)
        {
            this.theme = theme;
            hoverBrush = new SolidBrush(theme.HoverBackground);
            activeBrush = new SolidBrush(theme.ActiveBackground);
            normalBorderPen = new Pen(theme.Border);
            activeBorderPen = new Pen(theme.ActiveBorder);
        }

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs eventArgs)
        {
            // Keep the preview visible behind the toolbar; only individual hot/checked icons are highlighted.
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs eventArgs)
        {
        }

        protected override void OnRenderButtonBackground(Forms.ToolStripItemRenderEventArgs eventArgs)
        {
            if (eventArgs.Item is not Forms.ToolStripButton button)
            {
                return;
            }

            var bounds = new Rectangle(1, 1, Math.Max(1, eventArgs.Item.Width - 3), Math.Max(1, eventArgs.Item.Height - 3));
            EnsurePaths(bounds);
            var isActive = button.Checked || button.Pressed;
            var backBrush = isActive
                ? activeBrush
                : button.Selected
                    ? hoverBrush
                    : normalBrush;
            var borderPen = isActive ? activeBorderPen : normalBorderPen;
            eventArgs.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            eventArgs.Graphics.FillPath(shadowBrush, shadowPath!);
            eventArgs.Graphics.FillPath(backBrush, buttonPath!);
            eventArgs.Graphics.DrawPath(borderPen, buttonPath!);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs eventArgs)
        {
        }

        private static GraphicsPath CreateRoundedRectangle(Rectangle bounds, int radius)
        {
            var diameter = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void EnsurePaths(Rectangle bounds)
        {
            if (pathsCreated && cachedBounds == bounds)
            {
                return;
            }

            buttonPath?.Dispose();
            shadowPath?.Dispose();
            buttonPath = CreateRoundedRectangle(bounds, 5);
            var shadowBounds = bounds;
            shadowBounds.Offset(0, 1);
            shadowPath = CreateRoundedRectangle(shadowBounds, 5);
            cachedBounds = bounds;
            pathsCreated = true;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            buttonPath?.Dispose();
            shadowPath?.Dispose();
            shadowBrush.Dispose();
            normalBrush.Dispose();
            hoverBrush.Dispose();
            activeBrush.Dispose();
            normalBorderPen.Dispose();
            activeBorderPen.Dispose();
        }
    }

    private sealed class RecoveryToolStrip : Forms.ToolStrip
    {
        private const int WmPaint = 0x000F;
        private bool recoveryPending;
        private DateTime lastRecoveryUtc = DateTime.MinValue;

        internal event Action<OutOfMemoryException>? PaintResourceFailure;

        protected override void WndProc(ref Forms.Message message)
        {
            try
            {
                base.WndProc(ref message);
            }
            catch (OutOfMemoryException exception) when (message.Msg == WmPaint)
            {
                PaintResourceFailure?.Invoke(exception);
                ScheduleHandleRecovery();
            }
        }

        private void ScheduleHandleRecovery()
        {
            if (recoveryPending || IsDisposed || !IsHandleCreated
                || DateTime.UtcNow - lastRecoveryUtc < TimeSpan.FromSeconds(2))
            {
                return;
            }

            recoveryPending = true;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    recoveryPending = false;
                    lastRecoveryUtc = DateTime.UtcNow;
                    if (IsDisposed)
                    {
                        return;
                    }

                    RecreateHandle();
                    Invalidate();
                }));
            }
            catch (InvalidOperationException)
            {
                recoveryPending = false;
            }
        }
    }

    private sealed class PreviewButtonTheme
    {
        private PreviewButtonTheme(Color hoverBackground, Color activeBackground, Color border, Color activeBorder)
        {
            HoverBackground = hoverBackground;
            ActiveBackground = activeBackground;
            Border = border;
            ActiveBorder = activeBorder;
            IconColor = activeBorder;
        }

        internal Color HoverBackground { get; }
        internal Color ActiveBackground { get; }
        internal Color Border { get; }
        internal Color ActiveBorder { get; }
        internal Color IconColor { get; }

        internal static PreviewButtonTheme Resolve(string theme)
        {
            if (string.Equals(theme, "c", StringComparison.OrdinalIgnoreCase))
            {
                return new PreviewButtonTheme(
                    ColorTranslator.FromHtml("#EFFAF7"),
                    ColorTranslator.FromHtml("#CCF1EA"),
                    ColorTranslator.FromHtml("#C2D6D1"),
                    ColorTranslator.FromHtml("#0F766E"));
            }

            if (string.Equals(theme, "p", StringComparison.OrdinalIgnoreCase))
            {
                return new PreviewButtonTheme(
                    ColorTranslator.FromHtml("#F5F0FE"),
                    ColorTranslator.FromHtml("#EDE4FC"),
                    ColorTranslator.FromHtml("#D5CCE4"),
                    ColorTranslator.FromHtml("#6D28D9"));
            }

            if (string.Equals(theme, "o", StringComparison.OrdinalIgnoreCase))
            {
                return new PreviewButtonTheme(
                    ColorTranslator.FromHtml("#FFF6EC"),
                    ColorTranslator.FromHtml("#FCE6CF"),
                    ColorTranslator.FromHtml("#DFCDBA"),
                    ColorTranslator.FromHtml("#A84B08"));
            }

            if (string.Equals(theme, "g", StringComparison.OrdinalIgnoreCase))
            {
                return new PreviewButtonTheme(
                    ColorTranslator.FromHtml("#F4F4F5"),
                    ColorTranslator.FromHtml("#E4E4E7"),
                    ColorTranslator.FromHtml("#D1D1D7"),
                    ColorTranslator.FromHtml("#52525B"));
            }

            return new PreviewButtonTheme(
                ColorTranslator.FromHtml("#EFF6FF"),
                ColorTranslator.FromHtml("#DBEAFE"),
                ColorTranslator.FromHtml("#C7D3E3"),
                ColorTranslator.FromHtml("#1D4ED8"));
        }
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(EDrawingsPreviewControl));
        }
    }

    private sealed class EDrawingsAxHost : Forms.AxHost
    {
        private static readonly Guid ModelViewEventsId = new("2EA4AE0F-494C-4554-97AE-F02F3076A90D");
        private const int ComponentSelectionEventId = 10; // OnComponentSelectionNotify2
        private const int ComponentMouseOverEventId = 11; // OnComponentMouseOverNotify2
        private object? eventSource;
        private Action<string>? documentLoadedHandler;
        private Action<string, int, string>? documentFailedHandler;
        private Action<string, string, int, int>? componentSelectedHandler;
        private Action<string, string, int, int>? componentMouseOverHandler;
        private bool interfacePrepared;
        private bool simplifiedForReview;

        internal EDrawingsAxHost() : base("{C59EEF21-0223-4C39-A708-A3BE9008C67E}")
        {
        }

        internal event Action<string>? DocumentLoaded;
        internal event Action<string, int, string>? DocumentFailed;
        internal event Action<string, string>? ComponentSelected;
        internal event Action<string, string, int, int>? ComponentMouseOver;

        internal dynamic ActiveControl
        {
            get
            {
                CreateControl();
                return GetOcx();
            }
        }

        internal void OpenDocument(string path)
        {
            PrepareViewer();
            RestoreStandardMode();
            dynamic control = ActiveControl;
            ApplyDocumentSafety(control);
            SetLoadingSilent(true);
            control.OpenDoc(path, false, false, true, string.Empty);
        }

        internal void RestoreStandardMode()
        {
            if (!simplifiedForReview) return;
            ShowCompleteUi(ActiveControl);
            ApplyDocumentSafety();
            simplifiedForReview = false;
        }

        internal bool PrepareReviewSheets()
        {
            dynamic control = ActiveControl;
            // eDrawings 2022 的完整模式在载入完成后会失去有效页宽，ShowSheet 也不再生效。
            // 多页送审原图统一使用简化模式，保留只读、禁用保存等选项。
            const int fullUi = 16, simplifiedUi = 32;
            int features = control.EnableFeatures;
            if ((features & fullUi) != 0)
            {
                control.EnableFeatures = (features & ~fullUi) | simplifiedUi;
                simplifiedForReview = true;
            }
            return control.SheetWidth > 0;
        }

        internal void PrepareViewer()
        {
            if (interfacePrepared) return;
            dynamic control = ActiveControl;
            ShowCompleteUi(control);
            ApplyDocumentSafety(control);
            SetLoadingSilent(true);
            interfacePrepared = true;
        }

        internal void SetLoadingSilent(bool enabled)
        {
            const int silentMode = 16384;
            dynamic control = ActiveControl;
            var features = (int)control.EnableFeatures;
            control.EnableFeatures = enabled ? features | silentMode : features & ~silentMode;
        }

        internal void OpenMarkup(string path)
        {
            dynamic control = ActiveControl;
            control.OpenMarkupFile(path);
        }

        internal void ApplyDocumentSafety()
        {
            ApplyDocumentSafety(ActiveControl);
        }

        private static void ApplyDocumentSafety(dynamic control)
        {
            const int suppressSavePrompt = 2;
            const int disableMenuSave = 8;
            const int readOnly = 64;
            control.EnableFeatures = (int)control.EnableFeatures
                | suppressSavePrompt
                | disableMenuSave
                | readOnly;
        }

        protected override void CreateSink()
        {
            base.CreateSink();
            try
            {
                eventSource = GetOcx();
                documentLoadedHandler = fileName => DocumentLoaded?.Invoke(fileName);
                ComEventsHelper.Combine(eventSource, ModelViewEventsId, 3, documentLoadedHandler);
                documentFailedHandler = (fileName, code, error) => DocumentFailed?.Invoke(fileName, code, error);
                ComEventsHelper.Combine(eventSource, ModelViewEventsId, 5, documentFailedHandler);
            }
            catch
            {
                eventSource = null;
                documentLoadedHandler = null;
                documentFailedHandler = null;
                return;
            }
            try
            {
                componentSelectedHandler = (name, configuration, _, _) => ComponentSelected?.Invoke(name, configuration);
                ComEventsHelper.Combine(eventSource, ModelViewEventsId, ComponentSelectionEventId, componentSelectedHandler);
            }
            catch (COMException error)
            {
                componentSelectedHandler = null;
                WriteDiagnostic("组件选择事件订阅失败", error.ToString());
            }
            try
            {
                componentMouseOverHandler = (name, configuration, x, y) => ComponentMouseOver?.Invoke(name, configuration, x, y);
                ComEventsHelper.Combine(eventSource, ModelViewEventsId, ComponentMouseOverEventId, componentMouseOverHandler);
            }
            catch (COMException error)
            {
                componentMouseOverHandler = null;
                WriteDiagnostic("组件悬停事件订阅失败", error.ToString());
            }
        }

        protected override void DetachSink()
        {
            if (eventSource != null && documentLoadedHandler != null)
            {
                try
                {
                    ComEventsHelper.Remove(eventSource, ModelViewEventsId, 3, documentLoadedHandler);
                    if (documentFailedHandler != null)
                        ComEventsHelper.Remove(eventSource, ModelViewEventsId, 5, documentFailedHandler);
                    if (componentSelectedHandler != null)
                        ComEventsHelper.Remove(eventSource, ModelViewEventsId, ComponentSelectionEventId, componentSelectedHandler);
                    if (componentMouseOverHandler != null)
                        ComEventsHelper.Remove(eventSource, ModelViewEventsId, ComponentMouseOverEventId, componentMouseOverHandler);
                }
                catch
                {
                    // The ActiveX control may already be disconnecting during client shutdown.
                }
            }
            eventSource = null;
            documentLoadedHandler = null;
            documentFailedHandler = null;
            componentSelectedHandler = null;
            componentMouseOverHandler = null;
            base.DetachSink();
        }

        private static void ShowCompleteUi(dynamic control)
        {
            // eDrawings defines FullUI as an integer: -1 is complete UI and 0 is simple UI.
            control.FullUI = -1;
            control.ShowToolbar(true);
            try
            {
                control.BackgroundColor = ColorTranslator.ToOle(PreviewBackground);
                control.BackgroundColorGradient = false;
                control.BackgroundColorOverride = true;
            }
            catch
            {
                // Older controls may not expose background overrides; the host still uses the same fallback color.
            }
        }

        internal void CloseDocument()
        {
            try
            {
                if (IsHandleCreated)
                {
                    dynamic control = GetOcx();
                    control.CloseActiveDoc(string.Empty);
                }
            }
            catch
            {
                // The COM control can already be closing with its parent client window.
            }
        }
    }
}
