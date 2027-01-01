using System.Diagnostics;

namespace Upton.Pdm.Application;

public sealed record U9SyncJob(string Name, Guid? Company = null, string Lane = "");
public sealed record U9SyncStage(string Name, long ElapsedMs, long Rows, int Requests, long Bytes);
public sealed record U9SyncAttempt(Guid Id, U9SyncJob Job, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    string Status, bool Automatic, int RetryNumber, DateTimeOffset ScheduledAt, string? Error, IReadOnlyList<U9SyncStage> Stages);
public sealed record U9SyncDue(DateTimeOffset At, int RetryNumber, DateTimeOffset ScheduledAt)
{
    public Guid? PriorAttemptId { get; init; }
    public static U9SyncDue? Plan(U9SyncAttempt? attempt, DateTimeOffset? existingLast, DateTimeOffset now,
        U9SyncTimingPolicy policy, Func<DateTimeOffset?, DateTimeOffset?> regular)
    {
        if (policy.Schedule.Mode == "Manual") return null;
        var anchor = attempt?.ScheduledAt ?? existingLast;
        if (attempt is { Status: "Failed" or "Interrupted", FinishedAt: { } finish })
        {
            if (attempt.RetryNumber < policy.MaximumRetries)
                return new(finish.AddMinutes(policy.RetryMinutes), attempt.RetryNumber + 1, attempt.ScheduledAt)
                    { PriorAttemptId = attempt.Id };
            // Regular polling must not start another cycle before this retry sequence finishes.
            anchor = finish;
        }
        var nextRegular = regular(anchor);
        return nextRegular is { } next ? new(next, 0, next > now ? next : now) { PriorAttemptId = attempt?.Id } : null;
    }
}

public interface IU9SyncAttemptStore
{
    Task<IReadOnlyList<U9SyncAttempt>> ListAsync(U9SyncJob job, int limit, CancellationToken ct,
        bool allLanes = false, bool automaticOnly = false);
    Task StartAsync(U9SyncAttempt run, CancellationToken ct);
    Task ProgressAsync(Guid id, IReadOnlyList<U9SyncStage> stages, CancellationToken ct);
    Task CompleteAsync(U9SyncAttempt run, CancellationToken ct);
}

// The coordinator owns the lifetime. Stage data is shared by concurrent read branches but contains only counts.
public sealed class U9SyncTrace : IDisposable
{
    private static readonly AsyncLocal<U9SyncTrace?> Current = new();
    private readonly U9SyncTrace? previous;
    private readonly object gate = new();
    private readonly Dictionary<string, StageMeasurement> entries = new();
    public U9SyncTimingPolicy Policy { get; }
    public bool Committed { get; private set; }

    public U9SyncTrace(U9SyncTimingPolicy policy)
    {
        Policy = policy;
        previous = Current.Value;
        Current.Value = this;
    }

    public static U9SyncTimingPolicy? ActivePolicy => Current.Value?.Policy;
    public static bool HasCommitted => Current.Value?.Committed == true;
    public static void MarkCommitted()
    {
        if (Current.Value is { } trace) trace.Committed = true;
    }
    public static IDisposable? Stage(string name) => Current.Value?.Begin(name);
    public static void Count(string name, long rows = 0, int requests = 0, long bytes = 0)
    {
        if (Current.Value is not { } trace) return;
        lock (trace.gate)
        {
            var stage = trace.Entry(name);
            stage.Rows += rows;
            stage.Requests += requests;
            stage.Bytes += bytes;
        }
    }

    private StageMeasurement Entry(string name)
    {
        if (!entries.TryGetValue(name, out var entry)) entries.Add(name, entry = new());
        return entry;
    }

    private IDisposable Begin(string name)
    {
        lock (gate)
        {
            var entry = Entry(name);
            if (entry.Active++ == 0) entry.Started = Stopwatch.GetTimestamp();
            return new Measure(this, entry);
        }
    }

    public IReadOnlyList<U9SyncStage> Snapshot()
    {
        lock (gate)
        {
            return entries.Select(pair =>
            {
                var stage = pair.Value;
                var elapsed = stage.Elapsed + (stage.Active > 0 ? Stopwatch.GetElapsedTime(stage.Started).TotalMilliseconds : 0);
                return new U9SyncStage(pair.Key, (long)elapsed, stage.Rows, stage.Requests, stage.Bytes);
            }).ToArray();
        }
    }

    public void Dispose() => Current.Value = previous;

    private sealed class StageMeasurement
    {
        public int Active, Requests;
        public long Started, Rows, Bytes;
        public double Elapsed;
    }

    private sealed class Measure(U9SyncTrace owner, StageMeasurement stage) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (disposed) return;
                disposed = true;
                if (--stage.Active == 0) stage.Elapsed += Stopwatch.GetElapsedTime(stage.Started).TotalMilliseconds;
            }
        }
    }
}
