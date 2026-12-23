using System.Collections.Concurrent;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>
/// 记录"依赖尚未满足"的 U9C BOM 自动同步项，供后台按退避间隔重试。
/// 自动创建原先只在发布与料号同步两个时点触发，依赖晚于触发时点就绪时不会再次执行。
/// </summary>
public interface IBomU9AutomationRetryStore
{
    Task ScheduleAsync(Guid projectId, ProjectBomHeaderKind kind, string message, DateTimeOffset now,
        CancellationToken ct, bool immediate = false);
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
        public string Message { get; set; } = string.Empty;
    }

    private readonly ConcurrentDictionary<(Guid ProjectId, ProjectBomHeaderKind Kind), Entry> entries = new();

    internal static IBomU9AutomationRetryStore Fallback { get; } = new BomU9AutomationRetryQueue();

    public Task ScheduleAsync(Guid projectId, ProjectBomHeaderKind kind, string message, DateTimeOffset now, CancellationToken ct, bool immediate = false)
    {
        var entry = entries.GetOrAdd((projectId, kind), _ => new Entry { DueAt = immediate ? now : now + Backoff[0] });
        lock (entry)
        {
            entry.Message = message;
            if (immediate) entry.DueAt = now;
        }
        return Task.CompletedTask;
    }

    public Task ClearAsync(Guid projectId, ProjectBomHeaderKind kind, DateTimeOffset checkedAt, CancellationToken ct)
    {
        entries.TryRemove((projectId, kind), out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BomU9AutomationRetry>> TakeDueAsync(DateTimeOffset now, int maximum, CancellationToken ct)
    {
        var due = new List<BomU9AutomationRetry>();
        foreach (var pair in entries)
        {
            if (due.Count >= maximum) break;
            var entry = pair.Value;
            lock (entry)
            {
                if (entry.DueAt > now) continue;
                var attempt = entry.Attempt;
                entry.Attempt = Math.Min(attempt + 1, Backoff.Length);
                entry.DueAt = now + Backoff[Math.Min(entry.Attempt, Backoff.Length - 1)];
                due.Add(new BomU9AutomationRetry(pair.Key.ProjectId, pair.Key.Kind, attempt + 1, entry.Message));
            }
        }
        return Task.FromResult<IReadOnlyList<BomU9AutomationRetry>>(due);
    }
}

public sealed record BomU9AutomationRetry(Guid ProjectId, ProjectBomHeaderKind Kind, int Attempt, string Message);
