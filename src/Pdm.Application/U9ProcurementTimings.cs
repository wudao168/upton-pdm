using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Upton.Pdm.Application;

public sealed record U9ProcurementProgress(
    int? ProjectCount, int Pages, long Rows, int Retries, int Renewals, long ElapsedMs,
    long IdleMs, string Stage, IReadOnlyList<U9ProcurementStageProgress> Stages,
    IReadOnlyList<U9ProcurementPageProgress> Pending);
public sealed record U9ProcurementStageProgress(string Name, long ElapsedMs, int Pages, long Rows);
public sealed record U9ProcurementPageProgress(string Scope, int Page, long ElapsedMs);

// 每轮单独创建。只接收固定阶段名、计数和耗时，不记录接口地址、凭据、项目号或业务字段。
public sealed class U9ProcurementTimings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };
    private readonly Dictionary<string, Stage> stages = new();

    private readonly Dictionary<string, Stage> phases = new();
    private readonly Dictionary<string, (int Page, long Start)> pending = new();
    private readonly long started = Stopwatch.GetTimestamp();
    private long lastAdvance = Stopwatch.GetTimestamp();
    private long finished;
    private Guid id;
    private int? projects;
    private string current = "准备同步";

    public Guid RunId { get { lock (stages) return id; } internal set { lock (stages) id = value; } }
    internal void SetProjects(int count) { lock (stages) projects = count; }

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
                pending.Select(p => new U9ProcurementPageProgress(p.Key, p.Value.Page, Elapsed(p.Value.Start))).ToArray());
        }
    }

    private static string? Phase(string name) => name switch
    {
        "Start" => "登记任务", "Settings" => "读取配置", "Projects" => "确定项目范围",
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
        internal Measurement(U9ProcurementTimings owner, string name, Stage stage, string? scope, Stage? parent) =>
            (this.owner, this.name, this.stage, this.scope, this.parent) = (owner, name, stage, scope, parent);

        public void BeginPage(int page)
        {
            if (scope is null) return;
            lock (owner.stages) owner.pending[scope] = (page, Stopwatch.GetTimestamp());
        }

        // 同一路查询按页串行，每个阶段只由所属分支累加。
        public void Request(int page, long elapsedMs, long bytes)
        {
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
