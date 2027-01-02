using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Upton.Pdm.Application;

public sealed record U9ProcurementProgress(
    int? ProjectCount, int Pages, long Rows, int Retries, int Renewals, long ElapsedMs,
    long IdleMs, string Stage, IReadOnlyList<U9ProcurementStageProgress> Stages,
    IReadOnlyList<U9ProcurementPageProgress> Pending)
{
    public string Mode { get; init; } = "全量核对";
    public bool ReviewCompleted { get; init; }
    public ProcurementReuseStats? CompletedRows { get; init; }
    public int? RequestCount { get; init; }
    public bool Resuming { get; init; }
    public int? FullCheckHours { get; init; }
    public long ReusedRows { get; init; }
    public long LoadedRows { get; init; }
    public int ReusedPages { get; init; }
    public int FallbackPages { get; init; }
    public int CheckpointPages { get; init; }
    public int DeferredBatches { get; init; }
    public int SplitPages { get; init; }
    public int RecoveredPages { get; init; }
    public int SplitRequests { get; init; }
    public int SkippedRows { get; init; }
    public int ReusedSplitRows { get; init; }
    public IReadOnlyList<U9ProcurementPageGap> PageGaps { get; init; } = [];
    public U9ProcurementPageProgress? FailedPage { get; init; }
}
public sealed record ProcurementReuseStats(int Requisitions, int Orders, int Receipts, int Issues,
    int OmittedShipmentLines, int SavedBatches);
public sealed record U9ProcurementPageGap(string Stage, string Scope, int Batch, int Page, string Reason,
    int? PendingRows, IReadOnlyList<int> SkippedPositions);
public sealed record U9ProcurementStageProgress(string Name, long ElapsedMs, int Pages, long Rows);
public sealed record U9ProcurementPageProgress(string Scope, int Page, long ElapsedMs, int Batch = 1, int Batches = 1,
    string Action = "读取明细");

// 每轮单独创建。只接收固定阶段名、计数和耗时，不记录接口地址、凭据、项目号或业务字段。
public sealed class U9ProcurementTimings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };
    private readonly Dictionary<string, Stage> stages = new();

    private readonly Dictionary<string, Stage> phases = new();
    private readonly Dictionary<string, (int Page, long Start, int Batch, int Batches, string Action)> pending = new();
    private bool incremental, resuming;
    private bool reviewCompleted;
    private ProcurementReuseStats? completedRows;
    private int? fullCheckHours;
    private long reusedRows, loadedRows;
    private int reusedPages, fallbackPages;
    private int checkpointPages, deferredBatches;
    private int splitPages, recoveredPages, splitRequests, skippedRows, reusedSplitRows;
    private readonly List<U9ProcurementPageGap> pageGaps = [];
    private U9ProcurementPageProgress? failedPage;
    private readonly long started = Stopwatch.GetTimestamp();
    private long lastAdvance = Stopwatch.GetTimestamp();
    private long finished;
    private Guid id;
    private int? projects;
    private string current = "准备同步";

    public Guid RunId { get { lock (stages) return id; } internal set { lock (stages) id = value; } }
    internal void SetProjects(int count) { lock (stages) projects = count; }
    internal void SetCycle(ProcurementReadCycle cycle)
    {
        lock (stages)
        {
            incremental = !cycle.Full;
            reviewCompleted = cycle.ReviewCompleted;
            resuming = cycle.Resuming;
            fullCheckHours = cycle.FullCheckHours;
        }
    }

    public void ReportReuse(ProcurementReuseStats stats)
    {
        lock (stages) completedRows = stats;
    }

    public void VerifiedPage(int reused, int loaded, bool fallback)
    {
        lock (stages)
        {
            reusedRows += reused;
            loadedRows += loaded;
            if (reused > 0 && loaded == 0) reusedPages++;
            if (fallback) fallbackPages++;
        }
    }

    public void ReplayCheckpoint(int pages, int rows)
    {
        lock (stages)
        {
            checkpointPages += pages;
            reusedPages += pages;
            reusedRows += rows;
            lastAdvance = Stopwatch.GetTimestamp();
        }
    }

    public void DeferredBatch() { lock (stages) deferredBatches++; }

    // 与结束时的诊断计时共用数据。只在状态请求时创建快照，不按页写库或保留业务明细。
    public U9ProcurementProgress? Progress(Guid runId)
    {
        lock (stages)
        {
            if (runId == Guid.Empty || runId != id) return null;
            var now = finished == 0 ? Stopwatch.GetTimestamp() : finished;
            long Elapsed(long since) => (long)Stopwatch.GetElapsedTime(since, now).TotalMilliseconds;
            return new(projects, stages.Values.Sum(s => s.Pages), stages.Values.Sum(s => (long)s.Rows),
                stages.Values.Sum(s => s.Retries), stages.Values.Sum(s => s.Renewals),
                Elapsed(started), Elapsed(lastAdvance), current,
                phases.Select(p => new U9ProcurementStageProgress(p.Key,
                    p.Value.Ms + (p.Value.Since == 0 ? 0 : Elapsed(p.Value.Since)), p.Value.PhasePages, p.Value.PhaseRows)).ToArray(),
                pending.Select(p => new U9ProcurementPageProgress(p.Key, p.Value.Page, Elapsed(p.Value.Start),
                    p.Value.Batch, p.Value.Batches, p.Value.Action)).ToArray())
            {
                Mode = incremental ? "增量核对" : "全量核对", Resuming = resuming, FullCheckHours = fullCheckHours,
                ReviewCompleted = reviewCompleted, CompletedRows = completedRows, RequestCount = stages.Values.Sum(s => s.Requests),
                ReusedRows = reusedRows, LoadedRows = loadedRows, ReusedPages = reusedPages, FallbackPages = fallbackPages,
                CheckpointPages = checkpointPages, DeferredBatches = deferredBatches,
                SplitPages = splitPages, RecoveredPages = recoveredPages, SplitRequests = splitRequests,
                SkippedRows = skippedRows, ReusedSplitRows = reusedSplitRows, PageGaps = pageGaps.ToArray(),
                FailedPage = failedPage
            };
        }
    }

    private static string? Phase(string name) => name switch
    {
        "Start" => "登记任务", "Settings" => "读取配置", "Projects" => "确定项目范围",
        "Resume" => "核对断点", "Verify" => "复核范围",
        "Query" => "综合查询", "Auth" => "连接 U9C", "Apply" => "领料申请",
        "PR" => "请购", "PO" => "标准采购", "RCV" => "采购入库", "ISSUE" => "材料出库",
        "MISC" => "杂发出库", "TRANSFER" => "转换入库", "Ship" => "采购交期",
        "Map" => "核对明细", "Snapshot" => "提交快照", "Audit" => "记录审计", _ => null
    };

    public bool Committed { get; internal set; }
    public string Summary() => JsonSerializer.Serialize(stages, JsonOptions);

    public Measurement Measure(string name)
    {
        lock (stages)
        {
            if (!stages.TryGetValue(name, out var stage))
                stages.Add(name, stage = new Stage());
            // Read 和 Total 是外层计时。并行查询按单据统计实际耗时，页数则按分支累加。
            if (Phase(name) is { } title)
            {
                current = title;
                phases[title] = stage;
                stage.Since = lastAdvance = Stopwatch.GetTimestamp();
            }
            var (parent, branch) = name.Split('.', 2) switch
            {
                [var entity, var field] => (entity, field),
                _ => (name, name)
            };
            var scope = branch switch
            {
                "Project" => "项目号", "Seiban" => "制番号", "Source" => "来源行",
                "Missing" => "关联补查", "Ship" => "交期", "Query" => "综合查询", _ => null
            };
            return new Measurement(this, name, stage, scope, stages.GetValueOrDefault(parent));
        }
    }

    internal sealed class Stage
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public long Ms { get; set; }
        [JsonIgnore] public long Since { get; set; }
        [JsonIgnore] public int PhasePages { get; set; }
        [JsonIgnore] public long PhaseRows { get; set; }
        public int Pages { get; set; }
        public int Rows { get; set; }
        public long Bytes { get; set; }
        public int Requests { get; set; }
        public long HttpMs { get; set; }
        public long SlowestMs { get; set; }
        public int SlowestPage { get; set; }
        public int Retries { get; set; }
        public long BackoffMs { get; set; }
        public int Renewals { get; set; }
    }

    public sealed class Measurement : IDisposable
    {
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly U9ProcurementTimings owner;
        private readonly string name;
        private readonly Stage stage;
        private readonly string? scope;
        private readonly Stage? parent;
        private readonly IDisposable? common;
        private readonly string? commonName;
        internal Measurement(U9ProcurementTimings owner, string name, Stage stage, string? scope, Stage? parent)
        {
            (this.owner, this.name, this.stage, this.scope, this.parent) = (owner, name, stage, scope, parent);
            commonName = Phase(name.Split('.', 2)[0]);
            if (Phase(name) is { } label) common = U9SyncTrace.Stage(label);
        }

        public void BeginPage(int page, int batch = 1, int batches = 1, string action = "读取明细")
        {
            if (scope is null) return;
            lock (owner.stages) owner.pending[scope] = (page, Stopwatch.GetTimestamp(), batch, batches, action);
        }

        public void FailedPage(int page, int batch, int batches)
        {
            if (scope is null) return;
            lock (owner.stages)
            {
                owner.failedPage ??= owner.pending.TryGetValue(scope, out var read)
                    ? new(scope, read.Page, (long)Stopwatch.GetElapsedTime(read.Start).TotalMilliseconds, batch, batches, read.Action)
                    : new(scope, page, 0, batch, batches, "核对明细");
            }
        }

        public void BeginSplit() { lock (owner.stages) owner.splitPages++; }
        public void SplitRequest() { lock (owner.stages) owner.splitRequests++; }
        public void ReuseSplitRows(int count) { lock (owner.stages) owner.reusedSplitRows += count; }
        public void RecoveredPage() { lock (owner.stages) owner.recoveredPages++; }
        public void RecordGap(int batch, int page, string reason, int? pendingRows, IReadOnlyList<int> positions)
        {
            lock (owner.stages)
            {
                owner.skippedRows += positions.Count;
                // 只保存页内序号，不把业务 ID、请求或接口原文写入进度。
                if (owner.pageGaps.Count < 20)
                    owner.pageGaps.Add(new(commonName ?? "备料", scope ?? "明细", batch, page, reason, pendingRows, positions.ToArray()));
            }
        }

        // 同一路查询按页串行，每个阶段只由所属分支累加。
        public void Request(int page, long elapsedMs, long bytes)
        {
            if (commonName is not null) U9SyncTrace.Count(commonName, requests: 1, bytes: bytes);
            stage.Requests++;
            stage.HttpMs += elapsedMs;
            stage.Bytes += bytes;
            if (elapsedMs > stage.SlowestMs)
            {
                stage.SlowestPage = page;
                stage.SlowestMs = elapsedMs;
            }
        }

        public void Retry(long delayMs) { lock (owner.stages) { stage.Retries++; stage.BackoffMs += delayMs; } }
        public void Renew() { lock (owner.stages) stage.Renewals++; }
        public void Page(int count)
        {
            if (commonName is not null) U9SyncTrace.Count(commonName, rows: count);
            lock (owner.stages)
            {
                stage.Pages++;
                stage.Rows += count;
                if (parent is not null)
                {
                    parent.PhasePages++;
                    parent.PhaseRows += count;
                }
                owner.lastAdvance = Stopwatch.GetTimestamp();
                if (scope is not null) owner.pending.Remove(scope);
            }
        }
        public void Dispose()
        {
            common?.Dispose();
            lock (owner.stages)
            {
                stage.Ms += (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                stage.Since = 0;
                if (scope is not null) owner.pending.Remove(scope);
                if (name == "Total") owner.finished = Stopwatch.GetTimestamp();
            }
        }
    }
}
