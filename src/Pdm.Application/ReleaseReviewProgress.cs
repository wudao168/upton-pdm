using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// The browser reports which frozen item is visible. Never accept elapsed time, totals or completion flags.
public sealed record ReviewPulse(string SessionId, string? Key = null, int Page = 1, int PageCount = 1,
    string? Revision = null, bool Emergency = false, bool Assigned = false);
public sealed record ReviewTarget(string Key, string Kind, Guid Id, string Label, string Detail, long RequiredMs,
    Guid? VersionId = null, int KnownPages = 0);
public sealed record ReviewEntry(string Key, string Kind, Guid Id, string Label, string Detail, long RequiredMs,
    Guid? VersionId, int PageCount, long[] PagesMs, long ElapsedMs, bool Complete);
public sealed record ReviewProgress(string Revision, ReleaseReviewTiming Timing, long ElapsedMs, long RemainingMs,
    bool Complete, IReadOnlyList<ReviewEntry> Entries, bool Delta, DateTimeOffset? StartedAt, int Seen, int Total);
public sealed record ReviewCursor(Guid TaskId, string Revision, string SessionId, string Key, int Page, DateTimeOffset At);
public sealed class ReviewLedger
{
    public DateTimeOffset? StartedAt { get; set; }
    public long ElapsedMs { get; set; }
    public int Seen { get; set; }
    public int Total { get; set; }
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
    private readonly Guid taskId;
    public string Revision { get; }

    public ReleaseReviewPlan(Guid taskId, ReleaseReviewTiming timing, IEnumerable<ReviewTarget> entries, Guid? round = null)
    {
        this.taskId = taskId;
        this.timing = timing;
        targets = entries.ToDictionary(t => t.Key);
        var extra = timing.NodeSeconds * 1000L - targets.Values.Sum(t => t.RequiredMs);
        if (extra > 0) targets.Add("node", new("node", "node", taskId, "审批节点", "请核对本次发布信息", extra));
        Revision = Fingerprint(new { taskId, round, timing, Keys = targets.Keys });
    }

    internal static string Fingerprint(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public ReviewUpdate Pulse(ReviewCursor? previous, ReviewLedger ledger, ReviewPulse pulse, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(pulse.SessionId) || pulse.SessionId.Length > 128)
            throw new PdmRuleException("审核会话无效，请重新打开审批。");
        var same = previous != null && previous.SessionId == pulse.SessionId && previous.TaskId == taskId && previous.Revision == Revision;
        if (string.IsNullOrEmpty(pulse.Key))
            return new(same ? null : previous, Describe(ledger));

        if (pulse.Revision != Revision || !targets.TryGetValue(pulse.Key, out var next))
            throw new PdmConflictException("审核内容或计时设置已变更，请重新打开审核。");
        var sheets = next.Kind is "drawing" or "pdf";
        if (pulse.PageCount is < 1 or > 10000 || pulse.Page < 1 || pulse.Page > pulse.PageCount
            || (!sheets && pulse.PageCount != 1) || (next.KnownPages > 0 && next.KnownPages != pulse.PageCount))
            throw new PdmRuleException("审核图页与送审文件不符，请重新加载原图。");
        if (!ledger.Times.TryGetValue(next.Key, out var pages))
            ledger.Times[next.Key] = new long[pulse.PageCount];
        else if (pages.Length != pulse.PageCount)
            throw new PdmConflictException("图纸页数与首次查看不一致，请核对送审版本。");
        ledger.StartedAt ??= now;
        if (same && targets.TryGetValue(previous!.Key, out var prior) && ledger.Times.TryGetValue(prior.Key, out var times))
        {
            var ms = (long)(now - previous.At).TotalMilliseconds;
            // A single account has only one active interval, even across projects, browsers and computers.
            if (ms > 0 && ms <= MaxGapMs)
            {
                var index = previous.Page - 1;
                var needed = Math.Max(prior.RequiredMs - times.Sum(), SheetMinimum(times) - times[index]);
                if (needed > 0) times[index] += Math.Min(needed, ms);
            }
        }
        var cursor = new ReviewCursor(taskId, Revision, pulse.SessionId, pulse.Key, pulse.Page, now);
        var status = Describe(ledger, next.Key, same ? previous!.Key : null);
        ledger.ElapsedMs = status.ElapsedMs;
        ledger.Seen = status.Seen;
        ledger.Total = status.Total;
        return new(cursor, status);
    }

    private long SheetMinimum(long[] pages) => pages.Length > 1 ? timing.SheetSeconds * 1000L : 0;

    public ReviewProgress Describe(ReviewLedger ledger, string? key = null, string? last = null)
    {
        long elapsed = 0, remaining = 0;
        int seen = 0;
        var result = new List<ReviewEntry>();
        foreach (var target in targets.Values)
        {
            var pages = ledger.Times.GetValueOrDefault(target.Key) ?? [];
            var sheetMinimum = SheetMinimum(pages);
            var spent = pages.Sum();
            var missing = Math.Max(Math.Max(0, target.RequiredMs - spent), pages.Sum(time => Math.Max(0, sheetMinimum - time)));
            elapsed += spent;
            remaining += missing;
            if (missing == 0) seen++;
            if (key != null && target.Key != key && target.Key != last) continue;
            result.Add(new(target.Key, target.Kind, target.Id, target.Label, target.Detail,
                spent + missing, target.VersionId,
                pages.Length > 0 ? pages.Length : Math.Max(1, target.KnownPages), pages.ToArray(), spent, missing == 0));
        }
        return new(Revision, timing, elapsed, remaining, remaining == 0, result, key != null, ledger.StartedAt, seen, targets.Count);
    }
}
