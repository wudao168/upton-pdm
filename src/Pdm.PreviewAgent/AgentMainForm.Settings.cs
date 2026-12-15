using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Upton.Pdm.Protocol;

namespace Upton.Pdm.PreviewAgent;

internal sealed partial class AgentMainForm
{
    private readonly ComboBox advertisedIp = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label registration = TextLabel("正在核对接入状态…", 9, false, Muted);
    private readonly CheckBox followPlm = new CheckBox { Text = "更新地址跟随 PLM", AutoSize = true };
    private readonly CheckBox autoUpdate = new CheckBox { Text = "空闲时自动检查并安装", AutoSize = true };
    private readonly TextBox channelBox = new TextBox();
    private readonly Label channelStatus = TextLabel("", 9, false, Muted);
    private readonly Button checkVersion = ActionButton("检查更新"), installVersion = ActionButton("立即更新", true);
    private readonly Button register = ActionButton("重新申请");
    private bool saving;
    private string separateChannel = string.Empty;

    private void AddSettingsPage(string heading, Panel content)
    {
        var panel = new Panel { AutoScroll = true, BackColor = Color.White };
        panel.Controls.Add(content);
        AddPage(heading, panel, settings: true);
    }

    private void LoadIpChoices(string saved)
    {
        advertisedIp.Items.Clear();
        advertisedIp.Items.Add("自动选择");
        try { advertisedIp.Items.AddRange(AgentRegistration.LocalIps(Program.Options)); }
        catch (Exception error) { Program.Journal.Diagnostic(error.ToString()); }
        if (!string.IsNullOrWhiteSpace(saved) && !advertisedIp.Items.Contains(saved)) advertisedIp.Items.Add(saved);
        advertisedIp.SelectedIndex = Math.Max(0, advertisedIp.Items.IndexOf(saved ?? ""));
    }

    private string SelectedIp => advertisedIp.SelectedIndex > 0 ? advertisedIp.Text : "";
    private void AddConnectionControls(TableLayoutPanel fields)
    {
        AddField(fields,"本机 IP",advertisedIp,2,3);
        advertisedIp.DropDown += (_,__) => LoadIpChoices(SelectedIp);
        var buttons = new FlowLayoutPanel { Dock=DockStyle.Fill,WrapContents=false };
        var test = ActionButton("测试连接");
        test.Height = register.Height = 28;
        test.Click += async (_,__) => await ProbeConnectionAsync(serverBox.Text.Split('#')[0].Trim(),true);
        register.Click += async (_,__) =>
        {
            if (saving || Program.SettingsPending || !SettingsMatch())
            { settingsMessage.Text = "请先保存连接信息并等待生效，再重新申请。"; return; }
            await RegisterAsync(true);
        };
        buttons.Controls.AddRange(new Control[] {test,register});
        fields.Controls.Add(buttons,0,4); fields.SetColumnSpan(buttons,2);
        fields.Controls.Add(connection,2,4); fields.SetColumnSpan(connection,2);
        registration.Dock = connection.Dock = DockStyle.Fill;
        fields.Controls.Add(registration,0,5); fields.SetColumnSpan(registration,4);
    }

    private bool SettingsMatch()
    {
        var o = Program.Options;
        return AgentOptions.TryEnrollment(serverBox.Text,out var url,out var company) && url == o.ServerUrl.TrimEnd('/') && company == o.EnrollmentCompany &&
            nameBox.Text.Trim() == o.Name && tokenBox.Text.Trim() == o.Token && portBox.Value == o.Port &&
            timeoutBox.Value == o.TimeoutMinutes && SelectedIp == o.AdvertisedIp;
    }

    private Panel BuildUpdateSettings()
    {
        var page = SettingsGroup("版本更新", 210, out var fields);
        fields.Controls.Add(followPlm,1,0); fields.Controls.Add(autoUpdate,3,0);
        followPlm.CheckedChanged += (_,__) =>
        {
            if (followPlm.Checked) separateChannel = channelBox.Text;
            channelBox.ReadOnly = followPlm.Checked;
            channelBox.Text = followPlm.Checked ? serverBox.Text.Split('#')[0].TrimEnd('/') : separateChannel;
        };
        serverBox.TextChanged += (_,__) =>
        {
            if (followPlm.Checked) channelBox.Text = serverBox.Text.Split('#')[0].Trim().TrimEnd('/');
        };
        AddField(fields,"更新服务器地址",channelBox,0,1); fields.SetColumnSpan(channelBox,3);
        AddField(fields,"当前版本",TextLabel(Program.InstalledVersion,10,true),0,2);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents=false };
        var history = ActionButton("更新记录");
        checkVersion.Height = installVersion.Height = history.Height = 28;
        checkVersion.Click += async (_,__) => await RequestUpdateAsync(false);
        installVersion.Click += async (_,__) => await RequestUpdateAsync(true);
        history.Click += (_,__) =>
        {
            using var dialog = new Form { Text="更新记录（最近 100 条）", Font=Font, ClientSize=new Size(680,390),
                StartPosition=FormStartPosition.CenterParent, MinimizeBox=false };
            var list = new TextBox { Multiline=true,ReadOnly=true,Dock=DockStyle.Fill,ScrollBars=ScrollBars.Vertical };
            try { list.Text=Program.ReadUpdates(Program.Options); }
            catch (Exception error) { Program.Journal.Diagnostic(error.ToString()); list.Text="无法读取更新记录，请检查本机数据目录。"; }
            dialog.Controls.Add(list); dialog.ShowDialog(this);
        };
        actions.Controls.AddRange(new Control[] {checkVersion,installVersion,history});
        fields.Controls.Add(actions,2,2); fields.SetColumnSpan(actions,2);
        channelStatus.Dock=DockStyle.Fill;
        fields.Controls.Add(channelStatus,0,3); fields.SetColumnSpan(channelStatus,4);
        return page;
    }

    private async Task RequestUpdateAsync(bool install)
    {
        var options=Program.Options;
        if (saving || Program.SettingsPending || startup.Checked != options.StartWithWindows || followPlm.Checked != options.FollowPlmUpdates ||
            autoUpdate.Checked != options.AutomaticUpdates || !AgentOptions.TryAddress(followPlm.Checked ? serverBox.Text.Split('#')[0] : channelBox.Text, out var origin)
            || origin != options.ChannelOrigin.TrimEnd('/'))
        { settingsMessage.Text="请先保存更新地址和选项，等待设置生效后再检查。"; return; }
        checkVersion.Enabled=installVersion.Enabled=false;
        try { await Task.Run(() => Program.CheckForUpdateAsync(options, true, install)); }
        finally
        {
            if (!IsDisposed)
            {
                channelStatus.Text=Program.UpdateStatus;
                checkVersion.Enabled=installVersion.Enabled=true;
            }
        }
    }

    private async Task<bool> TestPlmAsync(string address)
    {
        if (!AgentOptions.TryAddress(address, out var origin)) return false;
        try
        {
            var data = wire.Deserialize<Health>(await http.GetStringAsync(origin + "/health"));
            return data?.Status == "ok" && data.Service == PlmHttpContract.ApiService;
        }
        catch (Exception error) { Program.Journal.Diagnostic(error.ToString()); return false; }
    }

    private sealed class Health
    {
        public string Status {get;set;}
        public string Service {get;set;}
    }
}
