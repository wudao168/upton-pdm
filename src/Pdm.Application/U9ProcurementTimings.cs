using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Upton.Pdm.Application;

// 每轮单独创建。只接收固定阶段名、计数和耗时，不记录接口地址、凭据、项目号或业务字段。
public sealed class U9ProcurementTimings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };
    private readonly Dictionary<string, Stage> stages = new();

    public Guid RunId { get; internal set; }
    public bool Committed { get; internal set; }
    public string Summary() => JsonSerializer.Serialize(stages, JsonOptions);

    public Measurement Measure(string name)
    {
        lock (stages)
        {
            if (!stages.TryGetValue(name, out var stage))
                stages.Add(name, stage = new Stage());
            return new Measurement(stage);
        }
    }

    internal sealed class Stage
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public long Ms { get; set; }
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
        private readonly Stage stage;
        internal Measurement(Stage stage) => this.stage = stage;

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

        public void Retry(long delayMs) { stage.Retries++; stage.BackoffMs += delayMs; }
        public void Renew() => stage.Renewals++;
        public void Page(int count) { stage.Pages++; stage.Rows += count; }
        public void Dispose() => stage.Ms += (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }
}
