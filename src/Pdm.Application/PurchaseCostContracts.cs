using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record PurchaseCostSettings(long RowVersion, decimal DisplayMultiplier, string U9OrganizationCode, string Currency,
    bool AutoSyncEnabled = false, int IntervalMinutes = 1440, int BatchSize = 75, TimeOnly StartTime = default)
{
    private const decimal MinimumDisplayMultiplier = 0.01m;
    private const decimal MaximumDisplayMultiplier = 10000m;
    private const int DisplayMultiplierDecimals = 2;

    public static PurchaseCostSettings FromPricing(SparePricing pricing) =>
        new(0, pricing.CostMultiplier, pricing.U9OrganizationCode, pricing.Currency, StartTime: new TimeOnly(2, 0));

    internal PurchaseCostSettings WithCurrentDisplayPrecision() => this with
    {
        DisplayMultiplier = Math.Max(MinimumDisplayMultiplier,
            decimal.Round(DisplayMultiplier, DisplayMultiplierDecimals, MidpointRounding.AwayFromZero))
    };

    public PurchaseCostSettings Normalize()
    {
        var organization = U9OrganizationCode?.Trim() ?? "";
        var currency = Currency?.Trim().ToUpperInvariant() ?? "";
        if (organization.Length is < 1 or > 50 || organization.Any(c => char.IsControl(c) || c == ','))
            throw new PdmRuleException("请填写当前公司有效的 U9C 采购组织编码。");
        if (currency.Length != 3 || currency.Any(c => c is < 'A' or > 'Z'))
            throw new PdmRuleException("请填写三位 U9C 本位币编码，例如 CNY。");
        if (DisplayMultiplier is < MinimumDisplayMultiplier or > MaximumDisplayMultiplier ||
            decimal.Round(DisplayMultiplier, DisplayMultiplierDecimals) != DisplayMultiplier)
            throw new PdmRuleException("成本显示倍率须为 0.01 至 10000.00，最多两位小数。");
        if (IntervalMinutes is < 15 or > 10080 || BatchSize is < 1 or > 75 || StartTime.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new PdmRuleException("请设置有效的同步基准时间、15 至 10080 分钟的间隔，以及每批 1 至 75 个料号。");
        return this with { U9OrganizationCode = organization, Currency = currency };
    }

    public DateTimeOffset NextRunAt(DateTimeOffset? lastStartedAt, DateTimeOffset utcNow)
    {
        var offset = TimeSpan.FromHours(8);
        if (lastStartedAt is null)
        {
            var local = utcNow.ToOffset(offset);
            return new(DateOnly.FromDateTime(local.DateTime).ToDateTime(StartTime), offset);
        }
        if (IntervalMinutes % 1440 == 0)
        {
            var lastLocal = lastStartedAt.Value.ToOffset(offset);
            return new(DateOnly.FromDateTime(lastLocal.DateTime).AddDays(IntervalMinutes / 1440).ToDateTime(StartTime), offset);
        }
        return lastStartedAt.Value.AddMinutes(IntervalMinutes);
    }

    public bool SameSource(PurchaseCostSettings other) =>
        StringComparer.OrdinalIgnoreCase.Equals(U9OrganizationCode, other.U9OrganizationCode) &&
        StringComparer.OrdinalIgnoreCase.Equals(Currency, other.Currency);

    public decimal? Display(decimal? unitPrice) => unitPrice.HasValue
        ? decimal.Round(unitPrice.Value * DisplayMultiplier, 2, MidpointRounding.AwayFromZero) : null;
}

public sealed record PurchaseCostRun(string Status, string Actor, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
    DateTimeOffset? LastSuccessAt, int Total, int Processed, int Matched, string? LastError,
    string? U9OrganizationCode = null, string? Currency = null)
{
    public bool SameSource(PurchaseCostSettings settings) =>
        settings.SameSource(settings with { U9OrganizationCode = U9OrganizationCode ?? "", Currency = Currency ?? "" });
}
public sealed record PurchaseCostSettingsView(PurchaseCostSettings Settings, PurchaseCostRun? Run, DateTimeOffset? NextRunAt);

public sealed record SparePurchaseCostRequest(Guid Id, Guid Company, string Actor, string Organization, string Currency,
    string[] MaterialCodes, DateTimeOffset RequestedAt, string Status = "Queued", int Matched = 0, string? Error = null)
{
    public SparePurchaseCostStatus Summary() => new(Id, Status, Matched, Error);
}

public sealed record SparePurchaseCostStatus(Guid? RequestId, string Status, int Matched, string? Error = null);

public interface IPurchaseCostStore
{
    Task<PurchaseCostSettings?> ReadSettingsAsync(Guid company, CancellationToken ct);
    Task<PurchaseCostSettings> SaveSettingsAsync(Guid company, PurchaseCostSettings settings, CancellationToken ct);
    Task<PurchaseCostRun?> ReadRunAsync(Guid company, CancellationToken ct);
    Task<IReadOnlyList<Guid>> ListCandidatesAsync(CancellationToken ct);
    Task QueueAsync(Guid company, string actor, CancellationToken ct);
    Task StartAsync(Guid company, PurchaseCostSettings settings, string actor, DateTimeOffset started, CancellationToken ct);
    Task ProgressAsync(Guid company, DateTimeOffset started, int total, int processed, int matched, CancellationToken ct);
    Task PublishAsync(Guid company, PurchaseCostSettings settings, IReadOnlyList<SparePurchasePrice> prices, DateTimeOffset started, DateTimeOffset completed, CancellationToken ct);
    Task FailAsync(Guid company, DateTimeOffset started, DateTimeOffset completed, string error, CancellationToken ct);
    Task EnqueueSpareAsync(SparePurchaseCostRequest request, CancellationToken ct);
    Task<SparePurchaseCostStatus?> ReadSpareAsync(Guid company, Guid id, string actor, CancellationToken ct);
    Task<bool> HasPendingSparesAsync(Guid company, CancellationToken ct);
    Task<IReadOnlyList<SparePurchaseCostRequest>> ListPendingSparesAsync(Guid company, CancellationToken ct);
    Task StartSparesAsync(Guid company, Guid[] requests, CancellationToken ct);
    Task CompleteSparesAsync(Guid company, string organization, string currency, IReadOnlyList<SparePurchasePrice> prices,
        IReadOnlyDictionary<Guid, int> matched, DateTimeOffset completed, CancellationToken ct);
    Task FailSparesAsync(Guid company, Guid[] requests, string error, DateTimeOffset completed, CancellationToken ct);
}
