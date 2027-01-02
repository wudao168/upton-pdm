namespace Upton.Pdm.Application;

public sealed record U9SyncSchedule(string Mode = "Interval", int Every = 60, int Weekday = 0,
    int MonthDay = 1, TimeOnly At = default)
{
    public static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    private static readonly DateOnly Epoch = new(2000, 1, 3);

    public void Validate()
    {
        var valid = Mode switch
        {
            "Interval" => Every is >= 1 and <= 525600,
            "Daily" => Every is >= 1 and <= 366,
            "Weekly" => Every is >= 1 and <= 52,
            "Monthly" => Every is >= 1 and <= 24,
            "Manual" => true,
            _ => false
        };
        if (!valid || Weekday is < 0 or > 6 || MonthDay is < 1 or > 31 ||
            At.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new PdmRuleException("请核对执行周期、星期、日期及北京时间。");
    }

    public DateTimeOffset? Next(DateTimeOffset? last, DateTimeOffset now)
    {
        if (Mode == "Manual") return null;
        if (Mode == "Interval") return last?.AddMinutes(Every) ?? now;
        var local = (last ?? now).ToOffset(BeijingOffset);
        if (!last.HasValue) local = new DateTimeOffset(local.Date, BeijingOffset);
        var date = DateOnly.FromDateTime(local.DateTime);
        DateTimeOffset Slot(DateOnly day) => new(day.ToDateTime(At), BeijingOffset);
        var next = AtOrAfter(date);
        if (Slot(next) < local || (last.HasValue && Slot(next) == local))
            next = AtOrAfter(next.AddDays(1));
        return Slot(next);
    }

    private DateOnly AtOrAfter(DateOnly date)
    {
        if (Mode == "Monthly")
        {
            var month = new DateOnly(date.Year, date.Month, 1);
            var offset = (month.Year - Epoch.Year) * 12 + month.Month - Epoch.Month;
            month = month.AddMonths(Align(offset, Every));
            DateOnly Day(DateOnly m) => m.AddDays(Math.Min(MonthDay, DateTime.DaysInMonth(m.Year, m.Month)) - 1);
            return Day(month) >= date ? Day(month) : Day(month.AddMonths(Every));
        }
        var start = Mode == "Weekly" ? Epoch.AddDays((Weekday + 6) % 7) : Epoch;
        return date.AddDays(Align(date.DayNumber - start.DayNumber, Mode == "Weekly" ? Every * 7 : Every));
    }

    private static int Align(int value, int period) => ((-value % period) + period) % period;
}

public sealed record U9SyncTimingPolicy
{
    public U9SyncSchedule Schedule { get; init; } = new();
    public int TimeoutMinutes { get; init; } = 15;
    public int RequestTimeoutSeconds { get; init; }
    public int RetryMinutes { get; init; } = 10;
    public int MaximumRetries { get; init; } = 3;
    public int ProgressSeconds { get; init; } = 5;
    public int StatusWriteSeconds { get; init; } = 30;
    public int RequestRetries { get; init; } = 2;
    public int RequestRetryMilliseconds { get; init; } = 250;
    public int DatesPerRequest { get; init; } = 31;
    public int FullCheckHours { get; init; } = 168;
    public int StaggerMinutes { get; init; } = 15;
    public bool Resume { get; init; } = true;
    public int ActiveProjectDays { get; init; } = 360;
    public int OrdinaryProjectDays { get; init; } = 720;
    public string? AutomaticStartProjectCode { get; init; }
    public U9SyncSchedule OrdinarySchedule { get; init; } = new("Daily", 1, At: new(2, 0));
    public int RecentDocumentDays { get; init; } = 30;
    public int OrdinaryDocumentDays { get; init; } = 90;
    public int HistoricalDocumentDays { get; init; } = 360;
    public int RecentPurchaseDays { get; init; } = 30;
    public U9SyncSchedule OrdinaryDocumentSchedule { get; init; } = new("Daily", 1, At: new(2, 0));
    public U9SyncSchedule CompletedDocumentSchedule { get; init; } = new("Daily", 1, At: new(2, 0));
    public U9SyncSchedule HistoricalDocumentSchedule { get; init; } = new("Weekly", 1, At: new(3, 0));
    public bool TrackOpenDocuments { get; init; } = true;

    public int DocumentDays(int band) => band switch
    {
        3 => HistoricalDocumentDays,
        2 => OrdinaryDocumentDays,
        _ => RecentDocumentDays
    };

    public void Validate()
    {
        if (Schedule is null || OrdinarySchedule is null || OrdinaryDocumentSchedule is null || HistoricalDocumentSchedule is null || CompletedDocumentSchedule is null)
            throw new PdmRuleException("请填写完整的同步周期。");
        Schedule.Validate();
        OrdinarySchedule.Validate();
        OrdinaryDocumentSchedule.Validate();
        CompletedDocumentSchedule.Validate();
        HistoricalDocumentSchedule.Validate();
        if (TimeoutMinutes is < 1 or > 1440 || RequestTimeoutSeconds is < 0 or > 3600 || RetryMinutes is < 1 or > 1440 ||
            MaximumRetries is < 0 or > 20 || ProgressSeconds is < 1 or > 120 ||
            StatusWriteSeconds is < 1 or > 300 || RequestRetries is < 0 or > 8 ||
            RequestRetryMilliseconds is < 50 or > 30000 || DatesPerRequest is < 1 or > 31 ||
            FullCheckHours is < 1 or > 8760 || StaggerMinutes is < 0 or > 1440)
            throw new PdmRuleException("请核对超时、重试、进度或复核间隔。");
        if (ActiveProjectDays < 1 || OrdinaryProjectDays <= ActiveProjectDays || OrdinaryProjectDays > 36500 ||
            RecentDocumentDays < 1 || OrdinaryDocumentDays <= RecentDocumentDays ||
            HistoricalDocumentDays <= OrdinaryDocumentDays || HistoricalDocumentDays > 36500 ||
            RecentPurchaseDays is < 1 or > 36500)
            throw new PdmRuleException("项目和单据的时间期限须依次递增，最大为 36500 天。");
        if (!string.IsNullOrWhiteSpace(AutomaticStartProjectCode) &&
            !ProcurementSyncScope.TryParseMainProjectCode(AutomaticStartProjectCode, out _, out _))
            throw new PdmRuleException("请输入主项目号，使用字母前缀及数字，如 P702245。留空时只按日期筛选。");
    }
}

public interface IU9SyncPolicyStore
{
    Task<U9SyncTimingPolicy?> ReadAsync(string job, Guid? company, CancellationToken ct);
    Task SaveAsync(string job, Guid? company, U9SyncTimingPolicy policy, CancellationToken ct);
}

public sealed class U9SyncRequestTimeout : IDisposable
{
    private static readonly AsyncLocal<int?> Current = new();
    private readonly int? previous;

    public U9SyncRequestTimeout(U9SyncTimingPolicy? policy)
    {
        previous = Current.Value;
        Current.Value = policy?.RequestTimeoutSeconds is > 0 ? policy.RequestTimeoutSeconds : null;
    }

    public static CancellationTokenSource? Start(CancellationToken ct, TimeSpan? defaultTimeout)
    {
        var timeout = Current.Value is { } seconds ? TimeSpan.FromSeconds(seconds) : defaultTimeout;
        if (!timeout.HasValue) return null;
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(timeout.Value);
        return source;
    }

    public void Dispose() => Current.Value = previous;
}

// Host timing applies to the background polling loop and MySQL ownership checks.
public sealed record U9SyncWorkerTiming
{
    public int PollSeconds { get; init; } = 60;
    public int StartupDelaySeconds { get; init; } = 20;
    public int LockHeartbeatSeconds { get; init; } = 30;
    public TimeSpan Poll => TimeSpan.FromSeconds(Math.Clamp(PollSeconds, 1, 600));
    public TimeSpan StartupDelay => TimeSpan.FromSeconds(Math.Clamp(StartupDelaySeconds, 0, 600));
    public TimeSpan Heartbeat => TimeSpan.FromSeconds(Math.Clamp(LockHeartbeatSeconds, 1, 300));
}
