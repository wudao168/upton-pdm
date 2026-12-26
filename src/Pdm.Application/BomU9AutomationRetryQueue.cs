using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>
/// 记录"依赖尚未满足"的 U9C BOM 自动同步项，供后台按退避间隔重试。
/// 自动创建原先只在发布与料号同步两个时点触发，依赖晚于触发时点就绪时不会再次执行。
/// </summary>
public interface IBomU9AutomationRetryStore
{
    Task ScheduleAsync(Guid projectId, ProjectBomHeaderKind kind, string message, DateTimeOffset now,
        CancellationToken ct, bool immediate = false, DateTimeOffset? seedDueAt = null);
    Task ClearAsync(Guid projectId, ProjectBomHeaderKind kind, DateTimeOffset checkedAt, CancellationToken ct);
    Task<IReadOnlyList<BomU9AutomationRetry>> TakeDueAsync(DateTimeOffset now, int maximum, CancellationToken ct);
}

public sealed class BomU9AutomationRetryQueue : IBomU9AutomationRetryStore
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1)
    ];

    private sealed class Entry
    {
        public int Attempt { get; set; }
        public DateTimeOffset DueAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    private readonly Dictionary<(Guid ProjectId, ProjectBomHeaderKind Kind), Entry> entries = new();

    internal static IBomU9AutomationRetryStore Fallback { get; } = new BomU9AutomationRetryQueue();

    // 与内存库的本地提交共用临界区，远程调用期间不持有队列锁。
    public bool TryRemoveHeader(Guid projectId, ProjectBomHeaderKind kind, Action? commit = null)
    {
        lock (entries)
        {
            var key = (projectId, kind);
            if (entries.TryGetValue(key, out var entry) && !BomU9AutomationRetry.EvaluationOnly(entry.Message))
                return false;
            if (commit is not null)
            {
                commit();
                entries.Remove(key);
            }
            return true;
        }
    }

    public Task ScheduleAsync(Guid projectId, ProjectBomHeaderKind kind, string message, DateTimeOffset now,
        CancellationToken ct, bool immediate = false, DateTimeOffset? seedDueAt = null)
    {
        ct.ThrowIfCancellationRequested();
        lock (entries)
        {
            var key = (projectId, kind);
            if (!entries.TryGetValue(key, out var entry))
                entries[key] = new Entry { DueAt = seedDueAt ?? (immediate ? now : now + Backoff[0]), UpdatedAt = now, Message = message };
            else if (seedDueAt is null && entry.UpdatedAt <= now)
            {
                entry.UpdatedAt = now;
                entry.Message = message;
                if (immediate && entry.DueAt > now) entry.DueAt = now;
            }
        }
        return Task.CompletedTask;
    }

    public Task ClearAsync(Guid projectId, ProjectBomHeaderKind kind, DateTimeOffset checkedAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (entries)
        {
            var key = (projectId, kind);
            if (entries.TryGetValue(key, out var entry) && entry.UpdatedAt <= checkedAt)
                entries.Remove(key);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BomU9AutomationRetry>> TakeDueAsync(DateTimeOffset now, int maximum, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var due = new List<BomU9AutomationRetry>();
        lock (entries)
        {
            foreach (var pair in entries.Where(pair => pair.Value.DueAt <= now)
                         .OrderBy(pair => pair.Value.DueAt).Take(maximum))
            {
                var entry = pair.Value;
                entry.Attempt = Math.Min(entry.Attempt + 1, int.MaxValue - 1);
                entry.DueAt = now + Backoff[Math.Min(entry.Attempt, Backoff.Length - 1)];
                due.Add(new BomU9AutomationRetry(pair.Key.ProjectId, pair.Key.Kind, entry.Attempt, entry.Message));
            }
        }
        return Task.FromResult<IReadOnlyList<BomU9AutomationRetry>>(due);
    }
}

public sealed record BomU9AutomationRetry(Guid ProjectId, ProjectBomHeaderKind Kind, int Attempt, string Message)
{
    // 既有表只持久化排队原因。只识别明确的评估性任务，其余（含历史未知原因）均须先处理。
    public const string StartupCheck = "启动自检：重新评估U9C BOM自动创建";
    public const string WaitingForFirstRelease = "本级尚无已发布的 BOM，等待首次发布后自动同步。";
    public const string WaitingForFirstComponent = "U9C不接受零子件BOM；BOM料号已就绪，等待BOM审核产生首个正式子件后自动创建A1 BOM。";

    public static bool EvaluationOnly(string message) =>
        message is StartupCheck or WaitingForFirstRelease or WaitingForFirstComponent;
}
