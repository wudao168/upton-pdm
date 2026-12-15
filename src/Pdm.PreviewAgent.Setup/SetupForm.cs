using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Upton.Pdm.PreviewAgent.Setup;

internal sealed class SetupForm : Form
{
    private readonly SetupOptions options;
    private readonly TextBox serverBox = new TextBox();
    private readonly TextBox nameBox = new TextBox();
    private readonly TextBox portBox = new TextBox();
    private readonly TextBox timeoutBox = new TextBox();
    private readonly TextBox logBox = new TextBox();
    private readonly TextBox folderBox = new TextBox();
    private readonly CheckBox dedicatedHost = new CheckBox { Text = "专用转图机（仅回收代理启动的 SolidWorks 会话）", Dock = DockStyle.Top, Height = 34, Padding = new Padding(12, 0, 0, 0) };
    private readonly Button installButton = new Button();
    private readonly Button upgradeButton = new Button();
    private readonly Button repairButton = new Button();
    private readonly Button localButton = new Button();
    private readonly Button uninstallButton = new Button();
    private readonly Button closeButton = new Button();
    private readonly Timer saveTimer = new Timer { Interval = 500 };
    private bool runningOperation;

    public SetupForm(SetupOptions options)
    {
        this.options = options;
        Text = WindowsIntegration.Product + " " + typeof(SetupForm).Assembly.GetName().Version.ToString(3) + " · 安装与维护";
        Width = 878;
        Icon = Icon.ExtractAssociatedIcon(typeof(SetupForm).Assembly.Location);
        Height = 640;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(760, 580);
        Font = new Font("Microsoft YaHei UI", 9F);

        var info = new Label
        {
            Dock = DockStyle.Top,
            Height = 76,
            Padding = new Padding(12, 10, 12, 0),
            Text = "在 PLM「编号与存储 → 图纸转换」点击“复制地址”，将含 # 和公司标识的完整地址粘贴到下方，点击“安装并申请接入”。批准前不会分配任务。"
                 + "已有代理可修复程序及快捷方式，保留原配置。安装后可从桌面启动，在开始菜单中修复或卸载。"
        };

        var table = new TableLayoutPanel { Dock = DockStyle.Top, Height = 190, ColumnCount = 3, Padding = new Padding(12, 6, 12, 6) };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 188));
        AddRow(table, "本公司接入地址", serverBox, options.ServerUrl, string.Empty);
        AddRow(table, "本机代理端口", portBox, options.Port.ToString(), "5199");
        AddRow(table, "转换超时（分钟）", timeoutBox, options.TimeoutMinutes.ToString(), "30");
        AddRow(table, "转图服务器名称", nameBox, options.Name, Environment.MachineName);
        AddRow(table, "安装目录", folderBox, options.InstallDirectory, string.Empty);
        var browse = new Button { Text = "选择目录", Dock = DockStyle.Fill };
        browse.Click += (_, _) => { using (var dialog = new FolderBrowserDialog { Description = "选择目标转图代理的安装目录", SelectedPath = folderBox.Text }) if (dialog.ShowDialog(this) == DialogResult.OK) folderBox.Text = dialog.SelectedPath; };
        table.Controls.Remove(table.GetControlFromPosition(2, 4)); table.Controls.Add(browse, 2, 4);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(12, 6, 12, 6), FlowDirection = FlowDirection.LeftToRight };
        installButton.Text = "安装并申请接入";
        installButton.Width = 134;
        localButton.Text = "仅安装";
        localButton.Size = new Size(82, 30);
        localButton.Click += async (_, _) => await RunAsync(false, localOnly: true);
        repairButton.Text = "修复安装";
        repairButton.Size = new Size(88, 30);
        repairButton.Click += async (_, _) => await RunAsync(false, repair: true);
        installButton.Height = 30;
        installButton.Click += async (_, _) => await RunAsync(false);
        upgradeButton.Text = "升级（保留配置）";
        upgradeButton.Width = 145; upgradeButton.Height = 30;
        upgradeButton.Enabled = System.IO.File.Exists(System.IO.Path.Combine(options.InstallDirectory, "PdmPreviewAgent.json"));
        upgradeButton.Click += async (_, _) => await RunAsync(false, true);
        uninstallButton.Text = "卸载本机代理";
        uninstallButton.Width = 112;
        uninstallButton.Height = 30;
        uninstallButton.Click += async (_, _) => await RunAsync(true);
        closeButton.Text = "关闭";
        closeButton.Width = 90;
        closeButton.Height = 30;
        closeButton.Click += (_, _) => Close();
        actions.Controls.Add(localButton);
        actions.Controls.Add(installButton);
        actions.Controls.Add(upgradeButton);
        actions.Controls.Add(repairButton);
        actions.Controls.Add(uninstallButton);
        actions.Controls.Add(closeButton);

        logBox.Dock = DockStyle.Fill;
        logBox.Multiline = true;
        logBox.ReadOnly = true;
        logBox.ScrollBars = ScrollBars.Vertical;
        logBox.BackColor = Color.White;

        Controls.Add(logBox);
        Controls.Add(actions);
        dedicatedHost.Checked = options.DedicatedConversionHost;
        Controls.Add(dedicatedHost);
        Controls.Add(table);
        Controls.Add(info);
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); SaveFields(); };
        foreach (var box in new[] { serverBox, portBox, timeoutBox, nameBox, folderBox })
            box.TextChanged += (_, _) => { saveTimer.Stop(); saveTimer.Start(); };
        FormClosing += (_, e) => { if (runningOperation) { e.Cancel = true; return; } SaveFields(); };
        FormClosed += (_, _) => saveTimer.Dispose();
        RefreshActions();
        if (options.Uninstall || options.Repair)
            Shown += async (_, _) => await RunAsync(options.Uninstall, repair: options.Repair);
    }

    private void RefreshActions()
    {
        var path = folderBox.Text.Trim();
        var valid = path.Length > 0 && path.IndexOfAny(System.IO.Path.GetInvalidPathChars()) < 0 && System.IO.Path.IsPathRooted(path);
        var configured = valid && System.IO.File.Exists(System.IO.Path.Combine(path, "PdmPreviewAgent.json"));
        var installed = valid && System.IO.File.Exists(System.IO.Path.Combine(path, WindowsIntegration.Agent));
        repairButton.Enabled = !runningOperation && configured;
        upgradeButton.Enabled = !runningOperation && installed && configured;
        uninstallButton.Enabled = !runningOperation && (installed || valid && string.Equals(
            new WindowsIntegration(path).RegisteredDirectory, path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        localButton.Enabled = installButton.Enabled = !runningOperation && !installed && !configured;
    }

    private void SaveFields()
    {
        options.ServerUrl = serverBox.Text.Trim();
        options.Name = nameBox.Text.Trim();
        options.InstallDirectory = folderBox.Text.Trim();
        options.DedicatedConversionHost = dedicatedHost.Checked;
        RefreshActions();
        options.TimeoutMinutes = int.TryParse(timeoutBox.Text.Trim(), out var timeout) && timeout > 0 ? timeout : 30;
        options.Port = int.TryParse(portBox.Text.Trim(), out var port) && port > 0 ? port : 5199;
        try { SetupPreferences.Save(options); }
        catch (Exception exception) when (exception is System.IO.IOException || exception is UnauthorizedAccessException || exception is System.Security.Cryptography.CryptographicException)
        { logBox.AppendText("配置保存失败：" + SetupRunner.Describe(exception) + Environment.NewLine); }
    }

    private static void AddRow(TableLayoutPanel table, string label, TextBox box, string value, string placeholder)
    {
        var row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        table.Controls.Add(new Label { Text = label, TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, row);
        box.Dock = DockStyle.Fill;
        box.Text = value;
        table.Controls.Add(box, 1, row);
        var hint = new Label
        {
            Text = string.IsNullOrEmpty(placeholder) ? string.Empty : $"例：{placeholder}",
            ForeColor = Color.Gray,
            TextAlign = ContentAlignment.MiddleLeft,
            Dock = DockStyle.Fill
        };
        table.Controls.Add(hint, 2, row);
    }

    private async Task RunAsync(bool uninstall, bool upgrade = false, bool repair = false, bool localOnly = false)
    {
        SaveFields();
        if (!System.IO.Path.IsPathRooted(options.InstallDirectory)) { MessageBox.Show(this, "请填写有效的安装目录完整路径。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        if (repair && MessageBox.Show(this, "修复代理、转换程序、登录任务和快捷方式，保留连接配置。请先等待当前任务完成。\r\n" + options.InstallDirectory + "\r\n确认修复？", Text,
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        if (uninstall && MessageBox.Show(this, "将移除本机程序、快捷方式、计划任务及防火墙规则，保留配置和历史记录。退役时请在 PLM 中停用本机。\r\n" + options.InstallDirectory + "\r\n确认卸载？", Text,
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        if (!uninstall && !upgrade && !repair && !confirmOverwrite()) return;
        options.LocalOnly = localOnly;
        options.ServerUrl = serverBox.Text.Trim();
        options.TimeoutMinutes = int.TryParse(timeoutBox.Text.Trim(), out var timeout) && timeout > 0 ? timeout : 30;
        options.Port = int.TryParse(portBox.Text.Trim(), out var port) && port > 0 ? port : 5199;

        installButton.Enabled = false;
        upgradeButton.Enabled = false;
        uninstallButton.Enabled = false;
        saveTimer.Stop();
        runningOperation = true;
        RefreshActions();
        foreach (Control item in Controls) if (item != logBox) item.Enabled = false;
        logBox.Clear();
        try
        {
            var runner = new SetupRunner(options, message => { logBox.AppendText(message + Environment.NewLine); logBox.Update(); });
            var ok = uninstall ? await runner.UninstallAsync() : repair ? await runner.RepairAsync() : upgrade ? await runner.UpgradeAsync() : await runner.InstallAsync();
            SaveFields();
            runningOperation = false;
            MessageBox.Show(this, ok ? (uninstall ? "本机卸载完成，配置与历史记录已保留。请核对 PLM 服务器列表中的本机登记。" : repair ? "修复完成，配置已保留，桌面和开始菜单入口已恢复。" : localOnly ? "安装完成，可从桌面启动。请在本机设置中申请接入。" : upgrade ? "升级完成，原配置已保留，前台代理已启动。" : "安装完成。代理将自动申请接入，请在 PLM 转图服务器设置中审批，接入结果以工作台显示为准。") : "操作未完成，请查看日志。",
                Text, MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            if (ok) Close();
        }
        catch (Exception exception)
        {
            SetupRunner.RecordDiagnostic(exception.ToString());
            var message = SetupRunner.Describe(exception);
            logBox.AppendText("失败：" + message + Environment.NewLine);
            MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            runningOperation = false;
            if (!IsDisposed) { foreach (Control item in Controls) item.Enabled = true; SaveFields(); }
        }
    }

    private bool confirmOverwrite() =>
        !System.IO.Directory.Exists(options.InstallDirectory)
        || MessageBox.Show(this, $"目标目录已存在：\n{options.InstallDirectory}\n\n继续将覆盖其中的转图代理文件，是否继续？", Text,
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
}
