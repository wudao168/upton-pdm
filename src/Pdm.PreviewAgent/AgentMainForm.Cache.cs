using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Upton.Pdm.PreviewAgent;

internal sealed partial class AgentMainForm
{
    private readonly Label cacheSummary = TextLabel("", 11, true);
    private readonly Label cacheDetail = TextLabel("");
    private readonly Label cacheInfo = TextLabel("", 9, false, Muted);
    private readonly Button measureCache = ActionButton("刷新"), clearCache = ActionButton("立即安全清理", true);
    private readonly Button togglePolicy = ActionButton("清理规则");
    private bool scanning;
    private CacheReport displayedCache;
    private readonly NumericUpDown valueOrphanHours = Number(1, 8760);
    private readonly NumericUpDown valueFailureDays = Number(1, 3650);
    private readonly NumericUpDown valueResultRetentionMinutes = Number(1, 525600);
    private readonly NumericUpDown valueBackupCount = Number(2, 100);
    private readonly NumericUpDown valueCleanupMinutes = Number(1, 1440);
    private readonly NumericUpDown valueCacheLimitGb = Number(1, 1048576);
    private readonly NumericUpDown valueCleanupFreeSpaceMb = Number(1, 2147483647);
    private readonly NumericUpDown valueWarningFreeSpaceMb = Number(1, 2147483647);
    private readonly NumericUpDown valueMinimumFreeSpaceMb = Number(0, 2147483647);

    private Panel BuildCachePage()
    {
        var pane = new Panel { Dock = DockStyle.Top, Height = 195, Padding = new Padding(12, 5, 12, 3) };
        var usage = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        usage.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        cacheSummary.Dock = cacheDetail.Dock = DockStyle.Fill;
        usage.Controls.Add(cacheSummary, 0, 0);
        usage.Controls.Add(cacheDetail, 0, 1);
        var policy = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 6, Visible = false };
        for (int i = 0; i < 3; i++)
        {
            policy.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 142));
            policy.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            policy.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
        }
        AddField(policy, "异常残留（小时）", valueOrphanHours, 0, 0);
        AddField(policy, "失败诊断（天）", valueFailureDays, 2, 0);
        AddField(policy, "回传包（分钟）", valueResultRetentionMinutes, 4, 0);
        AddField(policy, "升级备份（份）", valueBackupCount, 0, 1);
        AddField(policy, "清理间隔（分钟）", valueCleanupMinutes, 2, 1);
        AddField(policy, "缓存上限（GB）", valueCacheLimitGb, 4, 1);
        AddField(policy, "触发清理（MB）", valueCleanupFreeSpaceMb, 0, 2);
        AddField(policy, "空间预警（MB）", valueWarningFreeSpaceMb, 2, 2);
        AddField(policy, "暂停接单（MB）", valueMinimumFreeSpaceMb, 4, 2);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 34, WrapContents = false };
        foreach (var button in new[] { measureCache, clearCache, togglePolicy })
        {
            button.Size = new Size(button == clearCache ? 138 : 80, 28);
            RoundButton(button, button == clearCache);
            actions.Controls.Add(button);
        }
        var note = TextLabel("按已保存规则清理到期文件，保留在用文件、有效回传包及至少两份已验证备份。", 9, false, Muted);
        note.Width = 657;
        note.Margin = new Padding(10,0,0,0);
        actions.Controls.Add(note);
        cacheInfo.Dock = DockStyle.Bottom;
        cacheInfo.Height = 31;
        pane.Controls.Add(usage);
        pane.Controls.Add(policy);
        pane.Controls.Add(cacheInfo);
        pane.Controls.Add(actions);
        togglePolicy.Click += (_, __) =>
        {
            policy.Visible = !policy.Visible;
            usage.Visible = !policy.Visible;
            togglePolicy.Text = policy.Visible ? "容量明细" : "清理规则";
            note.Text = policy.Visible ? "剩余空间依次触发清理、预警和停单。修改后请保存设置。记录天数在处理参数中设置。" :
                "按已保存规则清理到期文件，保留在用文件、有效回传包及至少两份已验证备份。";
        };
        clearCache.Click += async (_, __) => await RefreshCacheAsync(true);
        measureCache.Click += async (_, __) => await RefreshCacheAsync(false);
        pane.VisibleChanged += async (_, __) => { if (pane.Visible && !scanning) await RefreshCacheAsync(false); };
        return pane;
    }

    private void LoadCachePolicy(AgentOptions options)
    {
        valueOrphanHours.Value = options.OrphanHours;
        valueFailureDays.Value = options.FailureDays;
        valueResultRetentionMinutes.Value = options.ResultRetentionMinutes;
        valueBackupCount.Value = options.BackupCount;
        valueCleanupMinutes.Value = options.CleanupMinutes;
        valueCacheLimitGb.Value = options.CacheLimitGb;
        valueCleanupFreeSpaceMb.Value = options.CleanupFreeSpaceMb;
        valueWarningFreeSpaceMb.Value = options.WarningFreeSpaceMb;
        valueMinimumFreeSpaceMb.Value = options.MinimumFreeSpaceMb;
    }

    private bool SaveCachePolicy(AgentOptions next)
    {
        if (valueCleanupFreeSpaceMb.Value < valueWarningFreeSpaceMb.Value ||
            valueWarningFreeSpaceMb.Value < valueMinimumFreeSpaceMb.Value)
        {
            settingsMessage.Text = "缓存管理中，触发清理的剩余空间应不小于预警值，预警值应不小于停单值。";
            return false;
        }
        next.CustomCachePolicy |= CachePolicyChanged(next);
        next.OrphanHours = (int)valueOrphanHours.Value;
        next.FailureDays = (int)valueFailureDays.Value;
        next.ResultRetentionMinutes = (int)valueResultRetentionMinutes.Value;
        next.BackupCount = (int)valueBackupCount.Value;
        next.CleanupMinutes = (int)valueCleanupMinutes.Value;
        next.CacheLimitGb = (int)valueCacheLimitGb.Value;
        next.CleanupFreeSpaceMb = (int)valueCleanupFreeSpaceMb.Value;
        next.WarningFreeSpaceMb = (int)valueWarningFreeSpaceMb.Value;
        next.MinimumFreeSpaceMb = (int)valueMinimumFreeSpaceMb.Value;
        return true;
    }

    private bool CachePolicyChanged(AgentOptions options) =>
        valueOrphanHours.Value != options.OrphanHours ||
        valueFailureDays.Value != options.FailureDays ||
        valueResultRetentionMinutes.Value != options.ResultRetentionMinutes ||
        valueBackupCount.Value != options.BackupCount ||
        valueCleanupMinutes.Value != options.CleanupMinutes ||
        valueCacheLimitGb.Value != options.CacheLimitGb ||
        valueCleanupFreeSpaceMb.Value != options.CleanupFreeSpaceMb ||
        valueWarningFreeSpaceMb.Value != options.WarningFreeSpaceMb ||
        valueMinimumFreeSpaceMb.Value != options.MinimumFreeSpaceMb;

    private async Task RefreshCacheAsync(bool clean)
    {
        var options = Program.Options;
        if (scanning) return;
        if (clean && (CachePolicyChanged(options) || retentionBox.Value != options.HistoryRetentionDays ||
            !string.Equals(options.WorkRoot, workBox.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
        { cacheInfo.Text = "工作目录或清理规则尚未保存，请先保存设置或取消修改。"; return; }
        scanning = true;
        measureCache.Enabled = clearCache.Enabled = false;
        cacheInfo.Text = clean ? "正在清理已到期的缓存…" : "正在核对缓存占用…";
        try
        {
            var report = await Task.Run(() => Program.InspectCache(options, clean));
            if (IsDisposed) return;
            if (report == null || options != Program.Options)
            { cacheInfo.Text = "设置切换、版本更新或其他清理正在进行，请稍后刷新。"; return; }
            DisplayCache(report, clean);
        }
        catch (Exception ex)
        {
            Program.Journal.Diagnostic(ex.ToString());
            if (!IsDisposed) cacheInfo.Text = "缓存检查未完成，请核对工作目录、磁盘空间及读写权限。";
        }
        finally
        {
            scanning = false;
            if (!IsDisposed) measureCache.Enabled = clearCache.Enabled = true;
        }
    }

    private void DisplayCache(CacheReport report, bool cleaned)
    {
        displayedCache = report;
        string Size(CacheKind kind) => CacheReport.Size(report[kind]);
        var last = report.LastAutomatic == default ? "本次启动后尚未执行" : report.LastAutomatic.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        cacheSummary.Text = "缓存合计  " + CacheReport.Size(report.Total) + "　　 可释放  " + CacheReport.Size(report.Eligible)
            + "　　 上次自动清理  " + last;
        cacheDetail.Text = "任务临时文件  " + Size(CacheKind.Temporary) + "　　 异常残留  " + Size(CacheKind.Interrupted)
            + "　　 失败诊断  " + Size(CacheKind.Diagnostics) + "　　 回传包  " + Size(CacheKind.Receipts)
            + Environment.NewLine + "记录与日志  " + Size(CacheKind.History) + "　　 升级缓存  " + Size(CacheKind.Updates)
            + "　　 升级备份  " + Size(CacheKind.Backups);
        cacheInfo.Text = (cleaned ? "已释放 " + CacheReport.Size(report.Released) + "，移除 " + report.Removed + " 个文件。" : "仅统计已识别的代理文件，可释放空间为预估值。")
            + (report.Skipped > 0 ? "已跳过 " + report.Skipped + " 项，请核对归属、占用或权限。" : "")
            + (report.Pressure ? "已达到容量或剩余空间阈值，请检查工作盘。" : "");
    }
}
