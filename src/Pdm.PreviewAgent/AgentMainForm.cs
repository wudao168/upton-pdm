using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Upton.Pdm.PreviewAgent;

internal sealed partial class AgentMainForm : Form
{
    private static readonly Color Blue = Color.FromArgb(37, 99, 235);
    private static readonly Color Muted = Color.FromArgb(100, 116, 139);
    private static readonly Color Border = Color.FromArgb(220, 228, 239);
    private readonly Panel pageHost = new Panel { Dock = DockStyle.Fill };
    private readonly Label status = TextLabel("正在检查连接…", 9, false, Muted);
    private readonly Label machine = TextLabel("", 12);
    private readonly Label runStatus = TextLabel("● 代理运行中", 10, false, Color.SeaGreen);
    private readonly Button pause = ActionButton("暂停接收新任务");
    private readonly Button trayButton = ActionButton("收起到托盘");
    private readonly NotifyIcon tray = new NotifyIcon();
    private readonly Timer refreshTimer = new Timer { Interval = 1000 };
    private readonly Label notice = TextLabel("", 9, false, Color.Firebrick);
    private readonly TextBox nameBox = new TextBox();
    private readonly TextBox serverBox = new TextBox();
    private readonly TextBox tokenBox = new TextBox { UseSystemPasswordChar = true };
    private readonly TextBox workBox = new TextBox();
    private readonly NumericUpDown portBox = Number(1, 65535);
    private readonly NumericUpDown timeoutBox = Number(1, 120);
    private readonly NumericUpDown retentionBox = Number(1, 3650);
    private readonly CheckBox startup = new CheckBox { Text = "登录 Windows 后自动启动", AutoSize = true };
    private readonly CheckBox showWindow = new CheckBox { Text = "启动时显示主窗口", AutoSize = true };
    private readonly CheckBox dedicatedHost = new CheckBox { Text = "专用转图电脑（只回收代理启动的 SolidWorks 会话）", AutoSize = true };
    private readonly ComboBox closeBehavior = Choice("最小化到系统托盘", "完成已接收任务后退出代理");
    private readonly Label connection = TextLabel("尚未测试连接", 10, false, Muted);
    private readonly Label settingsMessage = TextLabel("连接及处理参数在已接收任务完成后生效。", 9, false, Muted);
    private readonly HttpClient http = new HttpClient(PlmTransport.Create()) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize=32768 };
    private long seenRevision = -1;
    private List<AgentBatch> snapshot = new List<AgentBatch>();
    private int tick;
    private bool refreshing, checkingConnection, connected, allowExit, hadPendingSettings;
    private string checkedServer = "";
    private string startupCheckResult;
    private DateTime? startupCheckedUtc;

    internal AgentMainForm()
    {
        Text = "阿普顿 PLM · 转图服务代理";
        Font = new Font("Microsoft YaHei UI", 10.5F);
        BackColor = Color.FromArgb(245, 248, 252);
        ForeColor = Color.FromArgb(23, 36, 56);
        ClientSize = new Size(1320, 850);
        MinimumSize = new Size(1100, 760);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        DoubleBuffered = true;
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 34, BackColor = Color.White, Padding = new Padding(20, 6, 12, 4) };
        status.Dock = DockStyle.Fill; bottom.Controls.Add(status);
        pageHost.Dock = DockStyle.Fill;
        pageHost.Controls.Add(BuildWorkbench());
        Controls.Add(pageHost); Controls.Add(bottom);
        pause.Click += (_, __) => { Program.TogglePause(); RefreshView(); };
        trayButton.Click += (_, __) => HideToTray();
        tray.Icon = Icon; tray.Text = "阿普顿 PLM 转图服务代理"; tray.Visible = true;
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, __) => RestoreWindow());
        menu.Items.Add("退出代理", null, (_, __) => Program.RequestExit());
        tray.ContextMenuStrip = menu; tray.DoubleClick += (_, __) => RestoreWindow();
        FormClosing += (_, args) =>
        {
            if (allowExit) return;
            args.Cancel = true;
            if (Program.Options.CloseToTray && !Program.ExitRequested) HideToTray(); else Program.RequestExit();
        };
        FormClosed += (_, __) => { refreshTimer.Stop(); refreshTimer.Dispose(); tray.Visible = false; tray.Dispose(); http.Dispose(); workHttp.Dispose(); };
        Load += (_, __) =>
        {
            if (!ShowOnLaunch) { Opacity = 0; ShowInTaskbar = false; }
        };
        VisibleChanged += (_, __) => Program.WindowVisible = Visible;
        Shown += (_, __) =>
        {
            if (!ShowOnLaunch) { HideToTray(); Opacity = 1; }
            // 等启动显示策略生效再报告就绪，避免托盘启动被识别为前台窗口。
            Program.WindowCreated = true;
            refreshTimer.Start(); RefreshView();
        };
        refreshTimer.Tick += async (_, __) => await RefreshAsync();
        LoadSettings(); SelectPage(0);
    }

    internal bool ShowOnLaunch { get; set; } = Program.Options.ShowMainWindow;

    internal void RestoreWindow()
    {
        Show(); ShowInTaskbar = true; WindowState = FormWindowState.Normal; Activate();
    }

    private void HideToTray() { Hide(); ShowInTaskbar = false; }

    private readonly FlowLayoutPanel navigation = new FlowLayoutPanel
    {
        Dock = DockStyle.Left, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        WrapContents = false, BackColor = Color.White, AccessibleName = "转图工作台页签"
    };
    private readonly Panel workspace = new Panel { Dock = DockStyle.Fill };
    private readonly List<RadioButton> tabs = new List<RadioButton>();

    private RadioButton AddPage(string heading, Panel content, bool settings = false)
    {
        var tab = new RadioButton
        {
            Appearance = Appearance.Button, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            TextAlign = ContentAlignment.MiddleCenter, Text = heading, AutoEllipsis = true,
            Size = new Size(heading == "主机监控" ? 126 : 103, 36), Margin = Padding.Empty,
            BackColor = Color.White, ForeColor = ForeColor, AccessibleRole = AccessibleRole.PageTab
        };
        tab.FlatAppearance.BorderSize = 0;
        tab.FlatAppearance.CheckedBackColor = Color.FromArgb(234, 243, 255);
        tab.FlatAppearance.MouseOverBackColor = Color.FromArgb(242, 247, 254);
        tab.Paint += (_, e) =>
        {
            if (!tab.Checked) return;
            using var line = new SolidBrush(Blue);
            e.Graphics.FillRectangle(line, 0, tab.Height - 3, tab.Width, 3);
        };
        content.Visible = false;
        content.Dock = DockStyle.Fill;
        var parent = settings ? settingsPane : workspace;
        parent.Controls.Add(content);
        tab.CheckedChanged += (_, __) =>
        {
            tab.ForeColor = tab.Checked ? Blue : ForeColor;
            content.Visible = tab.Checked;
            if (!tab.Checked) return;
            settingsPane.Visible = settings;
            if (content == monitorPane) UpdateMonitor();
        };
        tabs.Add(tab);
        navigation.Controls.Add(tab);
        return tab;
    }

    internal void SelectPage(int index) => tabs[index].Checked = true;


    private void BuildSettings()
    {
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 52, Padding = new Padding(0, 10, 0, 0) };
        var save = ActionButton("保存设置", true); save.Dock = DockStyle.Right; save.Width = 120; save.Click += async (_, __) => await SaveSettingsAsync();
        var cancel = ActionButton("取消"); cancel.Dock = DockStyle.Right; cancel.Width = 88; cancel.Click += (_, __) => LoadSettings();
        settingsMessage.Dock = DockStyle.Fill;
        footer.Controls.Add(settingsMessage); footer.Controls.Add(cancel); footer.Controls.Add(save);
        var windows = SettingsGroup("窗口与启动", 206, out var windowFields);
        windowFields.Controls.Add(startup, 0, 0); windowFields.SetColumnSpan(startup, 4);
        windowFields.Controls.Add(showWindow, 0, 1); windowFields.SetColumnSpan(showWindow, 4);
        AddField(windowFields, "关闭窗口时", closeBehavior, 0, 2); windowFields.SetColumnSpan(closeBehavior, 3);
        var trayHint = TextLabel("双击Windows右下角托盘图标可恢复主窗口，退出代理请使用托盘菜单。", 9, false, Muted); trayHint.Dock = DockStyle.Fill;
        windowFields.Controls.Add(trayHint, 0, 3); windowFields.SetColumnSpan(trayHint, 4);
        var processing = SettingsGroup("处理参数", 198, out var processFields);
        AddField(processFields, "转换超时（分钟）", timeoutBox, 0, 0);
        AddField(processFields, "记录保留（天）", retentionBox, 2, 0);
        var folder = new Panel { Dock = DockStyle.Fill, Height = 30 };
        var browse = ActionButton("浏览"); browse.Dock = DockStyle.Right; browse.Width = 65; browse.Height = 28;
        browse.Click += (_, __) => { using (var dialog = new FolderBrowserDialog { Description = "选择转图工作目录", SelectedPath = Directory.Exists(workBox.Text) ? workBox.Text : "" }) if (dialog.ShowDialog(this) == DialogResult.OK) workBox.Text = dialog.SelectedPath; };
        workBox.Dock = DockStyle.Fill; folder.Controls.Add(workBox); folder.Controls.Add(browse);
        AddField(processFields, "工作目录", folder, 0, 1); processFields.SetColumnSpan(folder, 3);
        var retentionHint = TextLabel("修改端口后请核对回连状态。主机身份由 PLM 审批，退役前请在 PLM 中停用。", 9, false, Muted); retentionHint.Dock = DockStyle.Fill;
        processFields.Controls.Add(retentionHint, 0, 2); processFields.SetColumnSpan(retentionHint, 4);
        processFields.Controls.Add(dedicatedHost, 0, 3); processFields.SetColumnSpan(dedicatedHost, 4);
        var server = SettingsGroup("服务器连接", 282, out var serverFields, rows: 6);
        AddField(serverFields, "本公司接入地址", serverBox, 0, 0);
        serverFields.SetColumnSpan(serverBox, 3);
        var addressHelp = TextLabel("在 PLM「系统设置 → 编号与存储 → 图纸转换」点击“复制地址”，将含 # 和公司标识的完整地址粘贴到上方，保存后自动申请。", 9, false, Muted);
        addressHelp.Dock = DockStyle.Fill;
        serverFields.Controls.Add(addressHelp, 0, 1);
        serverFields.SetColumnSpan(addressHelp, 4);
        AddField(serverFields, "代理名称", nameBox, 0, 2);
        serverBox.AccessibleName = "本公司接入地址";
        AddField(serverFields, "本机代理端口", portBox, 0, 3);
        var tokenPanel = new Panel { Dock = DockStyle.Fill, Height = 30 };
        var visible = new CheckBox { Text = "显示", Dock = DockStyle.Right, Width = 61 };
        visible.CheckedChanged += (_, __) => tokenBox.UseSystemPasswordChar = !visible.Checked;
        visible.Padding = new Padding(6,0,0,0);
        tokenBox.Dock = DockStyle.Fill; tokenPanel.Controls.Add(tokenBox); tokenPanel.Controls.Add(visible);
        if (Program.Options.RequireApproval)
        {
            tokenPanel.Controls.Remove(tokenBox);
            AddField(serverFields, "主机标识", new TextBox { Text = Program.HostId, ReadOnly = true }, 2, 2);
        }
        else AddField(serverFields, "访问令牌", tokenPanel, 2, 2);
        AddConnectionControls(serverFields);
        AddSettingsPage("连接与登记", server);
        AddSettingsPage("版本更新", BuildUpdateSettings());
        AddSettingsPage("处理参数", processing);
        AddSettingsPage("窗口与启动", windows);
        AddSettingsPage("缓存管理", BuildCachePage());
        settingsPane.Controls.Add(footer);
    }

    private async Task RefreshAsync()
    {
        if (refreshing || IsDisposed) return;
        refreshing = true;
        try
        {
            await Program.ApplyPendingSettingsAsync();
            if (IsDisposed) return;
            RefreshView();
            if (!saving) _ = RegisterAsync(false);
            if (++tick % 5 == 0 || checkedServer != Program.Options.ServerUrl) _ = ProbeConnectionAsync(Program.Options.ServerUrl, false);
            if (Program.ExitRequested && !Program.Busy) { allowExit = true; Close(); }
        }
        catch (Exception error) { Program.Journal.Diagnostic(error.ToString()); notice.Text = "界面状态暂未刷新，请稍后重试，转图记录仍保留。"; }
        finally { refreshing = false; }
    }

    private void RefreshView()
    {
        if (access != null && signedServer != Program.Options.ServerUrl?.TrimEnd('/')) ClearLogin();
        if (DateTime.UtcNow >= nextMonitor) UpdateMonitor();
        var cache = Program.LastCache;
        if (!scanning && cache != displayedCache && cacheInfo.Visible)
        {
            if (cache != null) DisplayCache(cache, true);
            else { displayedCache = null; cacheSummary.Text = cacheDetail.Text = ""; cacheInfo.Text = "设置已变化，请刷新缓存。"; }
        }
        if (Program.Journal.RefreshSnapshot(ref seenRevision, ref snapshot)) RenderWorkbench();
        else
        {
            RefreshNotice();
            if (access != null && !reading && DateTime.UtcNow >= nextRead) _ = ReadDashboardAsync();
        }
        status.Text = (connected ? "● 已连接服务器" : "● " + (string.IsNullOrWhiteSpace(Program.Options.ServerUrl) ? "未配置服务器" : "服务器暂未连接"))
            + "    |    " + (string.IsNullOrWhiteSpace(Program.Options.ServerUrl) ? "请在代理设置中填写地址" : Program.Options.ServerUrl)
            + "    |    本机端口 " + Program.Options.Port + (Program.Listening ? "" : "（未监听）");
        if (Program.Options.RequireApproval && !Program.CanReceive(Program.Options)) status.Text = registration.Text + "    |    " + status.Text;
        status.ForeColor = connected && Program.Listening ? Color.SeaGreen : Muted;
        runStatus.Text = Program.ExitRequested ? "● 正在完成任务后退出" : !Program.Listening ? "● 代理未开始监听" : Program.Paused ? "● 已暂停接收" : !Program.CanReceive(Program.Options) ? "● 暂未获准接单" : "● 代理运行中";
        runStatus.ForeColor = Program.Paused || !Program.Listening || !Program.CanReceive(Program.Options) ? Color.DarkOrange : Color.SeaGreen;
        machine.Text = Program.Options.Name;
        channelStatus.Text = Program.UpdateStatus;
        tray.Text = "阿普顿PLM转图代理 · " + (Program.ExitRequested ? "等待退出" : Program.Busy ? "正在处理" : Program.Paused ? "已暂停" : "空闲")
            + (monitorWarning == null ? "" : " · 有主机提醒");
        if (Program.SettingsPending) { settingsMessage.Text = "设置等待生效：已接收任务完成后自动保存。"; hadPendingSettings = true; }
        else if (hadPendingSettings)
        {
            settingsMessage.Text = Program.RuntimeError ?? "设置已保存并生效。";
            hadPendingSettings = false;
            nextSync = DateTime.MinValue;
        }
    }

    private void LoadSettings()
    {
        var options = Program.Options;
        nameBox.Text = options.Name; serverBox.Text = options.EnrollmentAddress; tokenBox.Text = options.Token; workBox.Text = options.WorkRoot;
        portBox.Value = Math.Max(portBox.Minimum, Math.Min(portBox.Maximum, options.Port));
        timeoutBox.Value = Math.Max(timeoutBox.Minimum, Math.Min(timeoutBox.Maximum, options.TimeoutMinutes));
        retentionBox.Value = Math.Max(retentionBox.Minimum, Math.Min(retentionBox.Maximum, options.HistoryRetentionDays));
        startup.Checked = options.StartWithWindows; showWindow.Checked = options.ShowMainWindow; closeBehavior.SelectedIndex = options.CloseToTray ? 0 : 1;
        dedicatedHost.Checked = options.DedicatedConversionHost;
        LoadCachePolicy(options);
        LoadIpChoices(options.AdvertisedIp);
        followPlm.Checked = options.FollowPlmUpdates;
        autoUpdate.Checked = options.AutomaticUpdates;
        separateChannel = options.UpdateServerUrl ?? string.Empty;
        channelBox.ReadOnly = followPlm.Checked;
        channelBox.Text = followPlm.Checked ? options.ServerUrl.TrimEnd('/') : separateChannel;
        settingsMessage.Text = "连接及处理参数在已接收任务完成后保存并生效。";
    }

    private async Task SaveSettingsAsync()
    {
        if (scanning || saving || Program.SettingsPending) { settingsMessage.Text="正在处理连接设置，请稍后再试。"; return; }
        if (string.IsNullOrWhiteSpace(nameBox.Text)) { settingsMessage.Text = "请填写代理名称。"; return; }
        if (!AgentOptions.TryEnrollment(serverBox.Text, out var address, out var company))
        { settingsMessage.Text = "请从 PLM「图纸转换」复制完整的本公司接入地址，保留 # 和公司标识。"; return; }
        try { if (!Path.IsPathRooted(workBox.Text) || Path.GetFullPath(workBox.Text).Length < 4) throw new ArgumentException(); }
        catch (Exception error) when (error is ArgumentException || error is NotSupportedException || error is PathTooLongException) { settingsMessage.Text = "请填写有效的工作目录绝对路径。"; return; }
        var next = Program.Options.Copy();
        if (!SaveCachePolicy(next)) return;
        next.Name = nameBox.Text.Trim(); next.ServerUrl = address; next.EnrollmentCompany = company; next.Token = tokenBox.Text.Trim();
        next.AdvertisedIp = SelectedIp;
        next.FollowPlmUpdates = followPlm.Checked;
        next.AutomaticUpdates = autoUpdate.Checked;
        if (!next.FollowPlmUpdates)
        {
            if (!AgentOptions.TryAddress(channelBox.Text, out var origin))
            { settingsMessage.Text="请填写有效的更新服务器地址，不能包含账号、查询参数或片段。"; return; }
            next.UpdateServerUrl = origin;
        }
        else if (AgentOptions.TryAddress(separateChannel, out var savedChannel)) next.UpdateServerUrl = savedChannel;
        if (next.Token.Length > 200 || next.Token.Any(char.IsControl) || next.Name.Length > 100)
        { settingsMessage.Text="代理名称最多 100 个字符，访问令牌最多 200 个字符，不能包含控制字符。"; return; }
        next.WorkRoot = Path.GetFullPath(workBox.Text); next.Port = (int)portBox.Value; next.TimeoutMinutes = (int)timeoutBox.Value; next.HistoryRetentionDays = (int)retentionBox.Value;
        next.StartWithWindows = startup.Checked; next.ShowMainWindow = showWindow.Checked; next.CloseToTray = closeBehavior.SelectedIndex == 0;
        next.DedicatedConversionHost = dedicatedHost.Checked;
        saving = true;
        settingsPane.Enabled = false;
        try
        {
            if (next.ServerUrl != Program.Options.ServerUrl)
            {
                settingsMessage.Text = "正在核对 PLM 服务和数据库连接…";
                if (!await TestPlmAsync(next.ServerUrl))
                { settingsMessage.Text="PLM 连接失败，原配置已保留。请核对接入地址、网络及服务状态。使用 HTTPS 时请检查系统时间和证书。"; return; }
            }
            if (!next.FollowPlmUpdates && next.ChannelOrigin != Program.Options.ChannelOrigin &&
                !await Program.TestUpdateServerAsync(next.ChannelOrigin))
            { settingsMessage.Text="更新服务连接或清单校验失败，原配置已保留。"; return; }
            if (IsDisposed || Program.ExitRequested) return;
            Program.QueueSettings(next);
            hadPendingSettings = true;
            nextSync = DateTime.MinValue;
            settingsMessage.Text = "设置等待生效，已接收任务完成后自动保存。";
        }
        finally { saving=false; if (!IsDisposed) settingsPane.Enabled=true; }
    }

    private async Task ProbeConnectionAsync(string address, bool manual)
    {
        if (checkingConnection) return;
        checkingConnection = true;
        var success = await TestPlmAsync(address);
        checkingConnection = false;
        if (IsDisposed) return;
        if (address == Program.Options.ServerUrl) { connected = success; checkedServer = address; }
        if (manual || serverBox.Text.Split('#')[0].Trim().TrimEnd('/') == address.TrimEnd('/'))
        {
            connection.Text = success ? "● PLM 网络连接正常" : "● 连接失败，请核对地址、网络及 HTTPS 证书";
            connection.ForeColor = success ? Color.SeaGreen : Color.Firebrick;
        }
    }

    private void CopyLogs(IEnumerable<AgentLog> items)
    {
        try
        {
            var text = string.Join(Environment.NewLine, items.Select(item => item.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + " [" + item.Level + "] " + item.Message));
            if (text.Length > 0) Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(this, "剪贴板暂时不可用，请稍后重试。", "复制日志", MessageBoxButtons.OK, MessageBoxIcon.Information); }
    }

    private static string Value(string value) => string.IsNullOrWhiteSpace(value) ? "未提供" : value;
    private static string Elapsed(DateTime start, DateTime? end) => TimeSpan.FromSeconds(Math.Max(0, ((end ?? DateTime.UtcNow) - start).TotalSeconds)).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    private static DateTimePicker DatePicker(DateTime date) => new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd", Value = date, Width = 128 };
    private static NumericUpDown Number(int minimum, int maximum) => new NumericUpDown { Minimum = minimum, Maximum = maximum, Width = 150 };
    private static ComboBox Choice(params string[] values)
    {
        var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 }; box.Items.AddRange(values); box.SelectedIndex = 0; return box;
    }
    private static Label TextLabel(string text, float size = 10, bool bold = false, Color? color = null) => new Label
    { Text = text, Font = new Font("Microsoft YaHei UI", Math.Max(10.5F, size), bold ? FontStyle.Bold : FontStyle.Regular), ForeColor = color ?? Color.FromArgb(23, 36, 56), AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Height = 28, AutoSize = false };
    private static readonly Color DangerAction = Color.Firebrick;
    private static void RoundButton(Button button, bool danger = false)
    {
        button.FlatAppearance.BorderSize = 0;
        if (danger) { button.BackColor = DangerAction; button.ForeColor = Color.White; }
        button.Paint += (_, e) =>
        {
            var g = e.Graphics;
            var h = button.Height - 1;
            if (h < 1 || button.Width < h) return;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var shape = new System.Drawing.Drawing2D.GraphicsPath();
            shape.AddArc(0, 0, h, h, 90, 180);
            shape.AddArc(button.Width - h - 1, 0, h, h, -90, 180);
            shape.CloseFigure();
            g.Clear(button.Parent?.BackColor ?? Color.White);
            var hover = button.ClientRectangle.Contains(button.PointToClient(Cursor.Position));
            var fill = !button.Enabled ? SystemColors.Control : !hover ? button.BackColor :
                danger ? ControlPaint.Dark(button.BackColor, .1f) : Color.FromArgb(234, 243, 255);
            using var brush = new SolidBrush(fill);
            using var pen = new Pen(button.Focused ? Blue : danger && button.Enabled ? fill : Border, button.Focused ? 2 : 1);
            g.FillPath(brush, shape);
            g.DrawPath(pen, shape);
            TextRenderer.DrawText(g, button.Text, button.Font, button.ClientRectangle,
                button.Enabled ? button.ForeColor : SystemColors.GrayText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        };
    }

    private static Button ActionButton(string text, bool primary = false)
    {
        var button = new Button { Text = text, Height = 36, Width = 120, FlatStyle = FlatStyle.Flat, BackColor = primary ? Blue : Color.White, ForeColor = primary ? Color.White : Blue, Cursor = Cursors.Hand, Margin = new Padding(5, 0, 0, 0) };
        button.FlatAppearance.BorderColor = primary ? Blue : Border; return button;
    }
    private static Panel Card()
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
        panel.Paint += (_, args) => { using (var pen = new Pen(Border)) args.Graphics.DrawRectangle(pen, 0, 0, panel.ClientSize.Width - 1, panel.ClientSize.Height - 1); };
        return panel;
    }
    private static Panel Spacer() => new Panel { Dock = DockStyle.Top, Height = 12 };
    private static Panel SettingsGroup(string heading, int height, out TableLayoutPanel fields, int rows = 4)
    {
        var panel = Card(); panel.Dock = DockStyle.Top; panel.Height = height; panel.Padding = new Padding(18, 10, 18, 10);
        var label = TextLabel(heading, 12, true); label.Dock = DockStyle.Top; label.Height = 34;
        fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = rows };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140)); fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 145)); fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (var i = 0; i < rows; i++) fields.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        panel.Controls.Add(fields); panel.Controls.Add(label); return panel;
    }
    private static void AddField(TableLayoutPanel layout, string label, Control control, int column, int row)
    {
        var caption = TextLabel(label, 9); caption.Dock = DockStyle.Fill; caption.Margin = new Padding(0, 0, 8, 0);
        control.Dock = DockStyle.Fill; control.Margin = new Padding(0, 5, 15, 4); layout.Controls.Add(caption, column, row); layout.Controls.Add(control, column + 1, row);
    }
    private static DataGridView Grid()
    {
        var grid = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false, BackgroundColor = Color.White, BorderStyle = BorderStyle.None, GridColor = Border, EnableHeadersVisualStyles = false,
            ColumnHeadersHeight = 38, AllowUserToResizeRows = false, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal };
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(240, 245, 251), ForeColor = Color.FromArgb(40, 55, 76), Padding = new Padding(8, 0, 5, 0) };
        grid.DefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.White, ForeColor = Color.FromArgb(33, 47, 69), SelectionBackColor = Color.FromArgb(222, 237, 255), SelectionForeColor = Color.FromArgb(22, 39, 70), Padding = new Padding(8, 0, 5, 0) };
        grid.RowTemplate.Height = 34;
        grid.CellFormatting += (_, args) =>
        {
            var value = Convert.ToString(args.Value);
            if (value == "成功") args.CellStyle.ForeColor = Color.SeaGreen;
            else if (value == "失败") args.CellStyle.ForeColor = Color.Firebrick;
            else if (value == "处理中" || value == "部分成功") args.CellStyle.ForeColor = Color.DarkOrange;
        };
        return grid;
    }
}
