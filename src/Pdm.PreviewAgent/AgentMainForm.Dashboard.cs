using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Upton.Pdm.PreviewAgent;

internal sealed partial class AgentMainForm
{
    private readonly Panel dashboard = new Panel { Dock = DockStyle.Top, Height = 125 };
    private readonly Label todayLabel = TextLabel("", 11, true, Blue), resourceLabel = TextLabel("", 10, false, Muted),
        progressLabel = TextLabel("", 10);
    private readonly TextBox packageFilter = new TextBox { Width = 160 }, drawingFilter = new TextBox { Width = 145 };
    private readonly ComboBox phaseFilter = new ComboBox { Width = 108, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly DateTimePicker dayFilter = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd",
        ShowCheckBox = true, Checked = false, Width = 144 };
    private DateTime countedDay;
    private List<AgentBatch> countedSnapshot;
    private long oldIdle, oldTotal;
    private DateTimeOffset? activeStart;
    private string activity = "";
    private string queryPackage = "", queryFile = "";

    private readonly Button exportHistory = ActionButton("导出记录");
    private sealed class ExportScope { public bool CanExport { get; set; } public Attempt[] Entries { get; set; } }

    private Panel BuildDashboard()
    {
        phaseFilter.Items.AddRange(new object[] { "全部状态", "处理中", "等待中", "失败", "成功" });
        phaseFilter.SelectedIndex = 0;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 37, WrapContents = false };
        Label Caption(string title, int width) { var label = TextLabel(title); label.Width = width; return label; }
        var export = exportHistory; var clear = ActionButton("重置");
        foreach (var button in new[] { export, clear }) { button.Width = 85; button.Height = 28; RoundButton(button); }
        toolbar.Controls.AddRange(new Control[] { Caption("项目/包号", 78), packageFilter, Caption("图纸", 42), drawingFilter,
            Caption("日期", 42), dayFilter, phaseFilter, clear, export });
        void Filter()
        {
            queryPackage = packageFilter.Text.Trim(); queryFile = drawingFilter.Text.Trim();
            checkedFiles.Clear(); fileStamp = null;
            RenderWorkbench();
        }
        packageFilter.TextChanged += (_, __) => Filter();
        drawingFilter.TextChanged += (_, __) => Filter();
        phaseFilter.SelectedIndexChanged += (_, __) => Filter();
        dayFilter.ValueChanged += (_, __) => Filter();
        clear.Click += (_, __) => { packageFilter.Clear(); drawingFilter.Clear(); phaseFilter.SelectedIndex = 0; dayFilter.Checked = false; Filter(); };
        export.Click += async (_, __) => await ExportHistoryAsync();
        dashboard.Controls.Add(toolbar);
        foreach (var label in new[] { progressLabel, resourceLabel, todayLabel })
        {
            label.Dock = DockStyle.Top; label.Padding = new Padding(5,0,0,0); dashboard.Controls.Add(label);
        }
        return dashboard;
    }

    private static bool Matches(string value, string query) => query.Length == 0 || value?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
    private bool IncludesPackage(string number, Header header, AgentBatch local)
    {
        if (!Matches(number, queryPackage) && !Matches(header?.ProjectCode ?? local?.Context?.ProjectCode, queryPackage)) return false;
        if (dayFilter.Checked)
        {
            var day = DateTimeOffset.TryParse(header?.CreatedAt, out var created) ? created.LocalDateTime.Date : local?.ReceivedUtc.ToLocalTime().Date;
            if (day != dayFilter.Value.Date) return false;
        }
        var state = header?.PreviewState ?? local?.Status;
        switch (phaseFilter.SelectedIndex)
        {
            case 1: return state == "Running" || state == "处理中";
            case 2: return state == "Pending" || state == "WaitingForServer" || state == "排队中";
            case 3: return state == "Failed" || state == "失败" || local?.FailedCount > 0 && header == null;
            case 4: return state == "Succeeded" || state == "成功";
            default: return true;
        }
    }

    private void UpdateCounts()
    {
        if (countedSnapshot != snapshot || countedDay != DateTime.Today)
        {
            countedDay = DateTime.Today; countedSnapshot = snapshot;
            var today = snapshot.Where(b => b.ReceivedUtc.ToLocalTime().Date == countedDay).ToList();
            var ok = today.Sum(b => b.SuccessCount); var failed = today.Sum(b => b.FailedCount);
            var rate = ok + failed == 0 ? "—" : (100d * ok / (ok + failed)).ToString("0.0") + "%";
            todayLabel.Text = $"今日本机　接收 {today.Count} 批 / {today.Sum(b => b.Files.Count)} 项　　 成功 {ok}　　 失败 {failed}　　 已处理成功率 {rate}　　 本机排队 {snapshot.Count(b => !b.StartedUtc.HasValue && !b.FinishedUtc.HasValue)} 批";
        }
        exportHistory.Enabled = access != null && fileOwner != null && fileOwner == selectedNumber && canManageServers && !exporting;
        progressLabel.Text = activity + (activeStart.HasValue ? "　 已用 " + Elapsed(DateTimeOffset.UtcNow - activeStart.Value) : "");
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Physical, Available, PageFile, PageAvailable, Virtual, VirtualAvailable, Extended;
    }
    private void ShowResources(long? freeMb)
    {
        var cpu = "采样中";
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var total = kernel + user;
            if (oldTotal > 0 && total > oldTotal) cpu = Math.Max(0, 100 - 100d * (idle - oldIdle) / (total - oldTotal)).ToString("0") + "%";
            oldTotal = total; oldIdle = idle;
        }
        var mem = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
        var memory = GlobalMemoryStatusEx(ref mem) ? mem.Load + "%" : "未知";
        var free = freeMb.HasValue ? (freeMb.Value / 1024d).ToString("0.0") + " GB" : "未检测";
        var cache = Program.LastCache;
        resourceLabel.Text = $"主机　CPU {cpu}　　 内存 {memory}　　 工作盘可用 {free}　　 缓存 {(cache == null ? "待统计" : CacheReport.Size(cache.Total))}　　 版本 {typeof(Program).Assembly.GetName().Version}　 {Program.UpdateStatus}";
    }

    private static string Elapsed(TimeSpan value) => value.TotalSeconds < 0 ? "—" :
        (int)value.TotalHours + value.ToString(@"\:mm\:ss");
    private void DescribeActivity(Header h, AgentBatch batch, FileItem[] files, Attempt attempt)
    {
        var project = h?.ProjectCode ?? batch?.Context?.ProjectCode;
        var submitter = attempt?.SubmitterName;
        activity = (string.IsNullOrWhiteSpace(project) ? "" : "项目 " + project + "　") +
            (h == null ? "" : "提交人 " + (string.IsNullOrWhiteSpace(submitter) ? "姓名待补充" : submitter) + "　");
        activeStart = null;
        if (attempt != null && string.IsNullOrWhiteSpace(attempt.Finished) && h?.PreviewState == "Running")
        {
            if (DateTimeOffset.TryParse(attempt.Started, out var start)) activeStart = start;
            var live = attempt.Progress ?? new Dictionary<string,string>();
            var current = files.FirstOrDefault(f => live.TryGetValue(f.DocumentId.ToString(), out var status) && status == "处理中");
            var left = live.Count(pair => pair.Value == "待处理" || pair.Value == "处理中");
            var estimateMs = 0d; var enough = left > 0;
            foreach (var format in files.GroupBy(f => f.Format))
            {
                var pending = format.Count(f => live.TryGetValue(f.DocumentId.ToString(), out var value) && (value == "待处理" || value == "处理中"));
                if (pending == 0) continue;
                var samples = format.Where(f => live.TryGetValue(f.DocumentId.ToString(), out var state) && state == "成功")
                    .Select(f => attempt.DurationMs != null && attempt.DurationMs.TryGetValue(f.DocumentId.ToString(), out var ms) ? ms : 0L)
                    .Where(ms => ms > 0).ToArray();
                if (samples.Length < 3) { enough = false; break; }
                estimateMs += samples.Average() * pending;
            }
            var estimate = enough && estimateMs > 0 ? "约余 " + Elapsed(TimeSpan.FromMilliseconds(estimateMs)) : "暂无可靠估时";
            activity += attempt.Server + "　" + (current?.FileName ?? attempt.Stage ?? "等待主机报告") + "　" + estimate;
        }
        else if (batch != null && !batch.FinishedUtc.HasValue)
        {
            activeStart = batch.StartedUtc ?? batch.ReceivedUtc;
            activity += batch.Stage;
        }
        else if (h != null)
            activity += Phase(h.PreviewState) + (attempt == null ? "" : "　最近派单 " + attempt.Server) +
                (h.PreviewState == "WaitingForServer" ? "　等待主机，不消耗失败次数" : "");
        else activity += batch?.Stage ?? "暂无匹配记录";
    }

    private static string Csv(string value)
    {
        var text = (value ?? "").Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
        if ("=+-@".Contains(text.TrimStart().FirstOrDefault())) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    private bool exporting;
    private async System.Threading.Tasks.Task ExportHistoryAsync()
    {
        var header = headers.FirstOrDefault(h => h.Number == selectedNumber);
        var token = access;
        if (exporting || token == null || !canManageServers || header == null || fileOwner != header.Number) return;
        exporting = true; exportHistory.Enabled = false;
        try
        {
            var scope = await FetchAsync<ExportScope>("/api/projects/" + header.ProjectId + "/release-preview-items/" + header.Id + "/progress");
            if (IsDisposed || token != access || fileOwner != header.Number || !canManageServers) return;
            if (scope?.CanExport != true) { feedback = "此项目未开放数据导出，请核对项目导出权限。"; return; }
            ExportHistory(header, scope.Entries ?? Array.Empty<Attempt>());
        }
        catch (Exception e)
        {
            Program.Journal.Diagnostic(e.ToString());
            feedback = "未能核实导出权限，请检查服务连接和项目发布权限。";
        }
        finally { exporting = false; if (!IsDisposed) RefreshNotice(); }
    }

    private void ExportHistory(Header header, Attempt[] verified)
    {
        // 本机历史可能来自其他服务或旧环境，只导出本包服务端已确认的派单与文件交集。
        var allowed = new HashSet<string>(verified.SelectMany(a => a.Documents.Select(id => a.Id.Replace("-", "") + "/" + id)), StringComparer.OrdinalIgnoreCase);
        var rows = snapshot.Where(b => GroupKey(b) == header.Number && IncludesPackage(header.Number, header, b)).SelectMany(b =>
            b.Files.Where(f => Matches(f.FileName, queryFile) && allowed.Contains(b.Context?.DispatchId?.Replace("-", "") + "/" + f.DocumentId))
                .Select(f => new { Batch = b, File = f })).ToArray();
        if (rows.Length == 0) { feedback = "当前筛选没有匹配的本机记录。"; RefreshNotice(); return; }
        using var picker = new SaveFileDialog { Title = "导出本机处理记录", Filter = "表格文件 (*.csv)|*.csv",
            FileName = string.Join("-", ((header.ProjectCode ?? "无项目号") + "_转图记录_" + header.Number).Split(Path.GetInvalidFileNameChars()))
                + "_" + rows.Max(r => r.Batch.ReceivedUtc).ToLocalTime().ToString("yyyy-MM-dd") + ".csv", OverwritePrompt = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var path = picker.FileName;
            for (int i = 2; File.Exists(path); i++)
                path = Path.Combine(Path.GetDirectoryName(picker.FileName), Path.GetFileNameWithoutExtension(picker.FileName) + " (" + i + ").csv");
            using var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None), new UTF8Encoding(true));
            output.WriteLine("项目号,发布包,本机批次,接收时间,文件,处理状态,耗时,回传,说明");
            foreach (var row in rows)
            {
                var b = row.Batch; var f = row.File;
                output.WriteLine(string.Join(",", new[] { b.Context?.ProjectCode, GroupKey(b), b.Number.ToString(), b.ReceivedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    f.FileName, f.Status, f.FinishedUtc.HasValue && f.StartedUtc.HasValue ? Elapsed(f.FinishedUtc.Value - f.StartedUtc.Value) : "—",
                    b.Returned ? "已回传" : "未确认", f.Message }.Select(Csv)));
            }
            feedback = $"已导出 {rows.Length} 条本机记录。";
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { feedback = "记录导出失败，请检查目标目录权限和磁盘空间。"; }
        RefreshNotice();
    }
}
