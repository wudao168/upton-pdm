using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// The browser reports the active review or sheet. Durations and counts come from the frozen server snapshot.
public sealed record ReviewPulse(string SessionId, string? Key = null, int Page = 1, int PageCount = 1,
    string? Revision = null, bool Emergency = false, bool Assigned = false)
{
    public bool Idle { get; init; }
}
public sealed record ReviewTarget(string Key, string Kind, Guid Id, string Label, string Detail, long RequiredMs,
    Guid? VersionId = null, int KnownPages = 0);
public sealed record ReviewEntry(string Key, string Kind, Guid Id, string Label, string Detail, long RequiredMs,
    Guid? VersionId, int PageCount, long[] PagesMs, long ElapsedMs, bool Complete)
{
    public bool[]? ViewedPages { get; init; }
}
public sealed record ReviewDetail(Guid Id, string Label, string Detail);
public sealed record ReviewProgress(string Revision, ReleaseReviewTiming Timing, long ElapsedMs, long RemainingMs,
    bool Complete, IReadOnlyList<ReviewEntry> Entries, bool Delta, DateTimeOffset? StartedAt, int Seen, int Total)
{
    public IReadOnlyList<ReviewDetail>? Details { get; init; }
}
public sealed record ReviewCursor(Guid TaskId, string Revision, string SessionId, string Key, int Page, DateTimeOffset At);
public sealed class ReviewLedger
{
    public DateTimeOffset? StartedAt { get; set; }
    public long ElapsedMs { get; set; }
    public int Seen { get; set; }
    public int Total { get; set; }
    public Dictionary<string,bool[]> ViewedPages { get; init; } = new();
    public Dictionary<string,long[]> Times { get; init; } = new();
}
public sealed record ReviewUpdate(ReviewCursor? Cursor, ReviewProgress Result);
public interface IReleaseReviewStore
{
    Task<ReleasePackage?> ReadReviewPackageAsync(Guid taskId, CancellationToken ct);
    Task<ReleaseReviewTiming> ReadReviewTimingAsync(CancellationToken ct);
    Task<ReviewProgress> RecordReviewAsync(Guid taskId, string actor,
        Func<ReviewCursor?,ReviewLedger,ReviewUpdate> update, CancellationToken ct);
    Task<ReviewLedger> ReadReviewAsync(Guid taskId, string actor, CancellationToken ct);
    Task<int> ReadElectricalPageCountAsync(ReleasePackage package, ElectricalDrawingReleaseFile file, CancellationToken ct);
}

public sealed class ReleaseReviewPlan
{
    private const int MaxGapMs = 2500;
    private readonly Dictionary<string,ReviewTarget> targets;
    private readonly ReleaseReviewTiming timing;
    private readonly ReviewTarget[] rows;
    private readonly ReviewDetail[] details;
    private readonly Guid taskId;
    public string Revision { get; }

    public ReleaseReviewPlan(Guid taskId, ReleaseReviewTiming timing, IEnumerable<ReviewTarget> entries, Guid? round = null)
    {
        this.taskId = taskId;
        this.timing = timing;
        var frozen = entries.ToArray();
        rows = frozen.Where(t => t.Kind == "item").ToArray();
        details = rows.Select(t => new ReviewDetail(t.Id, t.Label, t.Detail)).ToArray();
        targets = frozen.Where(t => t.Kind != "item").ToDictionary(t => t.Key);
        if (rows.Length > 0)
        {
            // 一份冻结清单只使用一个时钟。更换清单后不能沿用另一份清单的总时长。
            var key = "items:" + Fingerprint(rows.Select(t => t.Key).Order(StringComparer.Ordinal));
            var total = rows.Length * ReleaseReviewTiming.Milliseconds(timing.ItemSeconds);
            targets.Add(key, rows[0] with { Key = key, RequiredMs = total });
        }
        var extra = ReleaseReviewTiming.Milliseconds(timing.NodeSeconds) - targets.Values.Sum(t => t.RequiredMs);
        if (extra > 0) targets.Add("node", new("node", "node", taskId, "审批节点", "请核对本次发布信息", extra));
        Revision = Fingerprint(new { taskId, round, timing, Keys = targets.Keys });
    }

    internal static string Fingerprint(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public ReviewUpdate Pulse(ReviewCursor? previous, ReviewLedger ledger, ReviewPulse pulse, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(pulse.SessionId) || pulse.SessionId.Length > 128)
            throw new PdmRuleException("审核会话无效，请重新打开审批。");
        var same = previous != null && previous.SessionId == pulse.SessionId && previous.TaskId == taskId && previous.Revision == Revision;
        var idleStop = pulse.Idle && same && timing.IdleSeconds > 0 && !string.IsNullOrEmpty(previous!.Key);
        if (idleStop)
        {
            // 到达空闲阈值时结算最后一段，最多计入一个空闲窗口。暂停后仅保留无目标的时钟。
            pulse = pulse with { Key = previous!.Key, Page = previous.Page, PageCount = ledger.Times[previous.Key].Length };
        }
        if (string.IsNullOrEmpty(pulse.Key))
            return new(same ? null : previous, Describe(ledger));

        if (pulse.Revision != Revision || !targets.TryGetValue(pulse.Key, out var next))
            throw new PdmConflictException("审核内容或计时设置已变更，请重新打开审核。");
        var sheets = next.Kind is "drawing" or "pdf";
        if (pulse.PageCount is < 1 or > 10000 || pulse.Page < 1 || pulse.Page > pulse.PageCount
            || (!sheets && pulse.PageCount != 1) || (next.KnownPages > 0 && next.KnownPages != pulse.PageCount))
            throw new PdmRuleException("审核图页与送审文件不符，请重新加载原图。");
        if (!ledger.Times.TryGetValue(next.Key, out var pages))
            ledger.Times[next.Key] = pages = next.Kind == "item" ? [LegacyTime(ledger)] : new long[pulse.PageCount];
        else if (pages.Length != pulse.PageCount)
            throw new PdmConflictException("图纸页数与首次查看不一致，请核对送审版本。");
        if (pages.Length > 1)
        {
            if (!ledger.ViewedPages.TryGetValue(next.Key, out var viewed))
                ledger.ViewedPages[next.Key] = viewed = pages.Select(time => time > 0).ToArray();
            viewed[pulse.Page - 1] = true;
        }
        ledger.StartedAt ??= now;
        if (same && targets.TryGetValue(previous!.Key, out var prior) && ledger.Times.TryGetValue(prior.Key, out var times))
        {
            var ms = (long)(now - previous.At).TotalMilliseconds;
            // A single account has only one active interval, even across projects, browsers and computers.
            if (ms > 0 && ms <= MaxGapMs)
            {
                if (idleStop) ms = Math.Min(ms, ReleaseReviewTiming.Milliseconds(timing.IdleSeconds));
                var index = previous.Page - 1;
                var needed = Math.Max(prior.RequiredMs - times.Sum(), SheetMinimum(times.Length) - times[index]);
                if (needed > 0) times[index] += Math.Min(needed, ms);
            }
        }
        var cursor = new ReviewCursor(taskId, Revision, pulse.SessionId, idleStop ? "" : pulse.Key, pulse.Page, now);
        var status = Describe(ledger, next.Key, same ? previous!.Key : null);
        ledger.ElapsedMs = status.ElapsedMs;
        ledger.Seen = status.Seen;
        ledger.Total = status.Total;
        return new(cursor, status);
    }

    private long SheetMinimum(int count) => count > 1 ? ReleaseReviewTiming.Milliseconds(timing.SheetSeconds) : 0;

    // 兼容升级前正在审批的单据。只折算仍在本次清单中的旧行，用整单时钟续计，不重复累加。
    private long LegacyTime(ReviewLedger ledger) => ledger.Times.Count == 0 ? 0 :
        rows.Sum(row => ledger.Times.TryGetValue(row.Key, out var times) ? times.Sum() : 0L);

    public ReviewProgress Describe(ReviewLedger ledger, string? key = null, string? last = null)
    {
        long elapsed = 0, remaining = 0;
        int seen = 0, total = 0;
        var result = new List<ReviewEntry>();
        foreach (var target in targets.Values)
        {
            var items = target.Kind == "item";
            var pages = ledger.Times.GetValueOrDefault(target.Key) ?? (items ? [LegacyTime(ledger)] : Array.Empty<long>());
            var count = pages.Length > 0 ? pages.Length : Math.Max(1, target.KnownPages);
            var sheetMinimum = SheetMinimum(count);
            var spent = items ? Math.Min(target.RequiredMs, pages[0]) : pages.Sum();
            var pageDeficit = pages.Length == 0 ? sheetMinimum * count :
                pages.Sum(time => Math.Max(0, sheetMinimum - time));
            var missing = Math.Max(target.RequiredMs - spent, pageDeficit);
            if (target.Kind == "node")
                missing = Math.Max(0, ReleaseReviewTiming.Milliseconds(timing.NodeSeconds) - elapsed - remaining - spent);
            elapsed += spent;
            remaining += missing;
            var viewed = ledger.ViewedPages.GetValueOrDefault(target.Key);
            var done = missing == 0 && (target.Kind == "node" || pages.Length > 0 &&
                (count == 1 || (viewed != null ? viewed.All(v => v) : pages.All(t => t > 0))));
            var weight = items ? rows.Length : 1;
            total += weight;
            if (done) seen += weight;
            if (key != null && target.Key != key && target.Key != last && target.Kind != "node") continue;
            result.Add(new(target.Key, target.Kind, target.Id, target.Label, target.Detail,
                spent + missing, target.VersionId, count, pages.ToArray(), spent, done) { ViewedPages = viewed?.ToArray() });
        }
        return new(Revision, timing, elapsed, remaining, seen == total, result, key != null, ledger.StartedAt, seen, total)
        {
            Details = key == null ? details : null
        };
    }
}
