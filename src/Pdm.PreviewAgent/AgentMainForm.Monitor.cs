using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Upton.Pdm.Protocol;

namespace Upton.Pdm.PreviewAgent;

// 只有成功取得新一轮主机状态才计入离线时间。空白、暂停及更新都中断连续性。
internal sealed class OfflineWatch
{
    private DateTime first, last;
    public bool Observe(string state, DateTime now, int seconds)
    {
        if (state != "离线" && state != "响应异常" && state != "故障隔离")
        {
            first = last = default;
            return false;
        }
        if (first == default || now < last || now - last > TimeSpan.FromSeconds(60)) first = now;
        last = now;
        return now > first && (now - first).TotalSeconds >= Math.Max(1, seconds);
    }
}

internal sealed partial class AgentMainForm
{
    private readonly Panel monitorPane = new Panel { Dock = DockStyle.Fill, Visible = false };
    private RadioButton monitorTab;
    private readonly Label monitorTitle = TextLabel("", 11, true);
    private readonly DataGridView hosts = Grid();
    private readonly Dictionary<string, OfflineWatch> watches = new Dictionary<string, OfflineWatch>();
    private readonly HashSet<string> offline = new HashSet<string>();
    private Server[] fleet = Array.Empty<Server>();
    private DateTime nextMonitor, observedFleet;
    private bool showingMonitor => monitorTab?.Checked == true;
    private string monitorWarning;
    private int previousWarnings;
    private bool hadRemoteWarning;

    private void BuildMonitor()
    {
        monitorTitle.Dock = DockStyle.Top;
        monitorTitle.Height = 40;
        var hint = TextLabel("统计最近 24 小时结束的批次，重试单独计次。批次用时从接收到结束，P95 为 95% 的批次可在该时间内结束。未回传含中断。", 9, false, Muted);
        hint.Dock = DockStyle.Bottom;
        hint.Height = 38;
        hosts.Font = new Font(Font.FontFamily, 9.5f);
        hosts.ColumnHeadersDefaultCellStyle.Alignment = hosts.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        hosts.ColumnHeadersDefaultCellStyle.Padding = hosts.DefaultCellStyle.Padding = new Padding(2);
        hosts.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        hosts.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        var widths = new[] { 110, 80, 80, 50, 55, 55, 72, 72, 75, 205 };
        foreach (var title in new[] { "主机", "状态", "可用空间", "批次", "成功件", "失败件", "未回传批", "平均秒", "P95 秒", "检查建议" })
        {
            var i = hosts.Columns.Add("metric" + hosts.Columns.Count, title);
            var column = hosts.Columns[i];
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
            column.DefaultCellStyle = new DataGridViewCellStyle
            {
                Alignment = DataGridViewContentAlignment.MiddleCenter, WrapMode = DataGridViewTriState.True,
                Padding = new Padding(3, 7, 3, 7)
            };
            column.MinimumWidth = widths[i];
            column.FillWeight = widths[i];
        }
        monitorPane.Controls.Add(hosts);
        monitorPane.Controls.Add(hint);
        monitorPane.Controls.Add(monitorTitle);
    }

    private void SetFleet(Hub hub)
    {
        fleet = hub?.CanManageServers == true ? hub.Servers : Array.Empty<Server>();
        observedFleet = hub == null ? default : DateTime.UtcNow;
        var keys = new HashSet<string>(fleet.Select(s => s.Key));
        foreach (var key in watches.Keys.Where(k => !keys.Contains(k)).ToList()) watches.Remove(key);
        offline.Clear();
        foreach (var host in fleet.Where(s => !string.IsNullOrWhiteSpace(s.Key)))
        {
            if (!watches.TryGetValue(host.Key, out var watch)) watches[host.Key] = watch = new OfflineWatch();
            if (watch.Observe(host.State, observedFleet, Program.Options.OfflineWarningSeconds)) offline.Add(host.Key);
        }
        if (hub?.CanManageServers != true)
        {
            hosts.Rows.Clear();
            if (previousWarnings > 0 && hadRemoteWarning) previousWarnings = 0;
        }
        UpdateMonitor();
    }

    internal static string Advice(PreviewHostMetrics stats, AgentOptions options)
    {
        if (stats == null) return "";
        var issues = new List<string>();
        if (stats.DiskBlocked) issues.Add("工作盘不可用或空间不足，已暂停接单");
        else if (stats.DiskLow) issues.Add("工作盘空间偏低，请及时清理");
        if (stats.StartupIssue) issues.Add("SolidWorks 启动异常，请检查许可、桌面会话和弹窗，运行启动自检");
        if (stats.Stalled) issues.Add("转换长时间无进度，请检查会话和弹窗");
        if (stats.ConsecutiveFailures >= Math.Max(1, options.FailureWarningCount))
            issues.Add("连续 " + stats.ConsecutiveFailures + " 批失败或未回传，请检查日志");
        return string.Join("；", issues);
    }

    private void UpdateMonitor()
    {
        var now = DateTime.UtcNow;
        nextMonitor = now.AddSeconds(5);
        if (observedFleet != default && now - observedFleet > TimeSpan.FromSeconds(60))
        {
            SetFleet(null);
            serversLabel.Text = "主机状态已过期，等待刷新";
            return;
        }
        var local = Program.LocalMetrics();
        ShowResources(local.FreeMb);
        var current = new Server { Name = "本机 · " + Program.Options.Name, Monitor = local,
            State = !Program.Listening ? "未监听" : Program.Busy ? "处理中" :
                Program.Paused || local.DiskBlocked ? "暂停接单" : "空闲" };
        var warnings = new List<string>();
        hadRemoteWarning = false;
        if (showingMonitor)
        {
            monitorTitle.Text = "主机监控　·　近 24 小时　　" + (access == null ? "登录 PLM 后可按权限查看其他主机" :
                observedFleet == default ? "等待中央队列刷新" : !canManageServers ? "当前账号仅可查看本机" :
                "中央登记 " + fleet.Length + " 台　更新于 " + observedFleet.ToLocalTime().ToString("HH:mm:ss"));
        }
        var index = 0;
        foreach (var server in new[] { current }.Concat(fleet))
        {
            var stats = server.Monitor;
            var advice = Advice(stats, Program.Options);
            if (server == current && Program.LastCache?.Total >= Program.Options.CacheLimitGb * 1073741824L)
                advice = (advice.Length == 0 ? "" : advice + "；") + "缓存达到上限，请查看顶部的缓存管理";
            if (server.State == "缺少转换程序") advice = "请核对转换程序安装路径";
            if (offline.Contains(server.Key)) advice = "持续异常，请检查网络、端口和代理进程";
            if (advice.Length > 0)
            {
                warnings.Add(server.Name + " · " + advice);
                if (server != current) hadRemoteWarning = true;
            }
            else if (stats == null && (server.State == "空闲" || server.State == "处理中" || server.State == "暂停接单"))
                advice = "无统计，请核对代理版本、登记和系统时间";
            if (!showingMonitor) continue;
            if (hosts.Rows.Count <= index) hosts.Rows.Add();
            var row = hosts.Rows[index++];
            row.MinimumHeight = 40;
            row.Cells[9].ToolTipText = advice;
            string Duration(double? value) => stats?.Batches > 0 ? value?.ToString("0.0") : null;
            var values = new object[] { server == current ? server.Name : "中央 · " + server.Name, server.State,
                stats?.FreeMb == null ? null : (stats.FreeMb.Value / 1024d).ToString("0.0") + " GB",
                stats?.Batches, stats?.Succeeded, stats?.Failed, stats?.NotReturned, Duration(stats?.MeanSeconds),
                Duration(stats?.P95Seconds), advice.Length > 0 ? advice.Replace("；", Environment.NewLine) : null };
            for (int i = 0; i < values.Length; ++i)
                if (!Equals(row.Cells[i].Value, values[i] ?? "—")) row.Cells[i].Value = values[i] ?? "—";
        }
        while (hosts.Rows.Count > index) hosts.Rows.RemoveAt(hosts.Rows.Count - 1);
        monitorWarning = warnings.FirstOrDefault();
        if (monitorTab != null) monitorTab.Text = warnings.Count == 0 ? "主机监控" : "主机监控 (" + warnings.Count + ")";
        if (warnings.Count != previousWarnings)
            Program.Journal.Log(warnings.Count == 0 ? "信息" : "提醒", warnings.Count == 0 ? "主机提醒已解除" : "主机提醒共 " + warnings.Count + " 项，请查看主机监控。");
        previousWarnings = warnings.Count;
        RefreshNotice();
    }
}
