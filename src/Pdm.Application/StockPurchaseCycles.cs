using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record StockCycleSettings(int MinDays = 60, int MaxDays = 120, int TargetMonths = 3,
    int UsageMonths = 12, int HistoryMonths = 24, int IdleDays = 180)
{
    public void Validate()
    {
        if (MinDays is < 1 or > 365 || MaxDays <= MinDays || MaxDays > 730 || TargetMonths is < 1 or > 24
            || TargetMonths * 30 < MinDays || TargetMonths * 30 > MaxDays)
            throw new PdmRuleException("请设置有效的周期上下限，目标月数按每月30天折算后应在上下限之间。");
        if (UsageMonths is < 1 or > 60 || HistoryMonths < Math.Max(12, UsageMonths) || HistoryMonths > 120
            || IdleDays < MaxDays || IdleDays > HistoryMonths * 30)
            throw new PdmRuleException("用量统计范围为1至60个月，历史范围至少覆盖12个月及用量统计期，最多120个月。长期未采购天数不得低于周期上限或超出历史范围。");
    }
}

public sealed record StockPurchaseDay(DateOnly Date, decimal Quantity, int Orders, decimal ExcludedQuantity);
public sealed record StockPurchaseCycle(string Rating, bool Idle, int? DaysSince, int? LastInterval, decimal? AverageDays,
    int? AnnualCount, int SampleCount, int SampleMonths, decimal? MonthlyEstimate, decimal? SuggestedQuantity,
    int DifferentUnitLines, IReadOnlyList<StockPurchaseDay> History,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InsufficientReason = null)
{
    public bool Matches(string? filter) => filter switch
    {
        null or "" => true,
        "frequent" => Rating is "frequent" or "veryFrequent",
        "long" => Rating is "long" or "veryLong",
        "idle" => Idle,
        "review" => Idle || Rating is not ("normal" or "insufficient"),
        _ => Rating == filter
    };
}
public sealed record StockCycleSummary(StockCycleSettings Settings, DateOnly Today, DateOnly? From, DateOnly? Through,
    string? Notice, Dictionary<string, int> Counts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InsufficientReason = null);

// 输入为已按公司授权的有效采购订单快照，不含请购、到货或实时 U9C 调用。
public sealed class StockPurchaseCycles
{
    private const int MinimumRatingDays = 3;
    // 快照发布后内容不可变。仅复用原始料号索引，每次查看分别核对公司、组织、日期及权限。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<PurchaseAnalysisLine>,
        ILookup<string, PurchaseAnalysisLine>> Indexes = new();
    private readonly ILookup<string, PurchaseAnalysisLine> byMaterial;
    private readonly string organization;
    private readonly DateOnly since;
    private readonly DateOnly annual;
    private readonly bool canEstimate;
    public StockCycleSummary Summary { get; }

    public StockPurchaseCycles(StockCycleSettings settings, DateOnly today, string organization, PurchaseAnalysisSnapshot snapshot,
        string? unavailable = null, bool stale = false)
    {
        var status = snapshot.Status;
        this.organization = organization;
        var asOf = status.Through.HasValue && status.Through < today ? status.Through.Value : today;
        var from = asOf.AddMonths(-settings.HistoryMonths).AddDays(1);
        if (status.From > from) from = status.From.Value;
        var through = status.Through > today ? today : status.Through;
        // Older snapshots recorded company-level success only. New snapshots record successful scope even for empty organizations.
        var covered = status.CollectedOrganizations?.Contains(organization, StringComparer.OrdinalIgnoreCase) ?? true;
        var ready = unavailable == null && covered && status.LastSuccess.HasValue && status.From.HasValue && through >= from;
        var failed = !string.IsNullOrWhiteSpace(status.Error);
        canEstimate = ready && !failed;
        var insufficientReason = unavailable ?? (failed ? $"最近一次采购采集失败。{status.Error}"
            : !ready ? "当前组织尚未完成采购采集，请在「采购采集设置」中执行「立即采集」。" : null);
        var notice = !ready ? insufficientReason
            : failed ? "采购采集未完成，保留上次统计，暂停数量估算。请在「采购采集设置」中重新采集。"
            : stale ? "采购数据有延迟，间隔与用量按截止日统计。调整前请核对后续订单。"
            : status.From > asOf.AddMonths(-settings.HistoryMonths).AddDays(1) ? "采购历史未覆盖完整查询期，按已同步范围展示。" : null;
        Summary = new(settings, today, ready ? from : null, ready ? through : null, notice,
            new() { ["all"] = 0, ["frequent"] = 0, ["normal"] = 0, ["long"] = 0, ["idle"] = 0, ["insufficient"] = 0, ["review"] = 0 },
            insufficientReason);
        since = asOf.AddMonths(-settings.UsageMonths).AddDays(1);
        annual = asOf.AddYears(-1).AddDays(1);
        byMaterial = Indexes.GetValue(ready ? snapshot.Lines : Array.Empty<PurchaseAnalysisLine>(),
            rows => rows.ToLookup(l => l.MaterialCode, StringComparer.OrdinalIgnoreCase));
    }

    public StockPurchaseCycle Evaluate(string code, string unit)
    {
        var lines = byMaterial[code].Where(l => l.Date >= Summary.From && l.Date <= Summary.Through && l.Quantity > 0
            && string.Equals(l.Organization, organization, StringComparison.OrdinalIgnoreCase)).ToArray();
        var valid = lines.Where(l => !string.IsNullOrWhiteSpace(unit) &&
            string.Equals(unit, l.UnitCode, StringComparison.OrdinalIgnoreCase)).ToArray();
        var other = lines.Length - valid.Length;
        var days = valid.GroupBy(l => l.Date).OrderByDescending(g => g.Key).ToArray();
        // 单个项目仅出现一天且数量超过典型批量两倍时，保留真实采购记录，扣除该项目的集中用量。
        static string Project(PurchaseAnalysisLine l) => string.IsNullOrWhiteSpace(l.SubprojectCode) ? l.ProjectCode : l.SubprojectCode;
        var isolated = valid.Where(l => !string.IsNullOrWhiteSpace(Project(l))).GroupBy(Project, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.All(l => l.Date == g.First().Date)).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var typical = days.Length < 3 ? decimal.MaxValue : days.Select(g => g.Sum(l => l.Quantity)).Order().ElementAt((days.Length - 1) / 2);
        var history = days.Select(g => new StockPurchaseDay(g.Key, g.Sum(l => l.Quantity), g.Select(l => l.OrderId).Distinct().Count(),
            g.Where(l => isolated.Contains(Project(l))).GroupBy(Project, StringComparer.OrdinalIgnoreCase)
                .Select(p => p.Sum(l => l.Quantity)).Where(q => q / 2 > typical).Sum())).ToArray();
        var s = Summary.Settings;
        var recent = history.Where(d => d.Date >= since).ToArray();
        var sample = recent.Length >= MinimumRatingDays ? recent : history;
        int? elapsed = history.Length == 0 ? null : Summary.Today.DayNumber - history[0].Date.DayNumber;
        int? last = history.Length < 2 ? null : history[0].Date.DayNumber - history[1].Date.DayNumber;
        decimal? average = sample.Length < 2 ? null : (sample[0].Date.DayNumber - sample[^1].Date.DayNumber) / (decimal)(sample.Length - 1);
        var idle = other == 0 && (history.FirstOrDefault()?.Date ?? Summary.From) <= Summary.Through?.AddDays(-s.IdleDays);
        var rating = other != 0 || sample.Length < MinimumRatingDays ? "insufficient"
            : average < s.MinDays / 2m ? "veryFrequent" : average < s.MinDays ? "frequent"
            : average <= s.MaxDays ? "normal" : average <= s.IdleDays ? "long" : "veryLong";
        // 仅按已覆盖的用量统计期估算采购量，不把缺失的历史或一次性采购当作稳定消耗。
        decimal? monthly = canEstimate && rating != "insufficient" && !idle && Summary.From <= since &&
            recent.Count(d => d.Quantity > d.ExcludedQuantity) >= 3
            ? recent.Sum(d => d.Quantity - d.ExcludedQuantity) / s.UsageMonths : null;
        var insufficientReason = rating != "insufficient" || Summary.From is null ? null
            : other != 0 ? $"该料号有 {other} 行采购记录的单位与库存单位不一致，请核对单位。"
            : $"该料号在统计期内只有 {sample.Length} 个有效采购日期，至少需要 {MinimumRatingDays} 个。";
        var result = new StockPurchaseCycle(rating, idle, elapsed, last, average.HasValue ? decimal.Round(average.Value, 2) : null,
            Summary.From <= annual ? history.Count(d => d.Date >= annual) : null, sample.Length,
            recent.Length >= MinimumRatingDays ? s.UsageMonths : s.HistoryMonths, monthly.HasValue ? decimal.Round(monthly.Value, 9) : null,
            monthly.HasValue ? decimal.Ceiling(decimal.Round(monthly.Value * s.TargetMonths, 9)) : null, other, history, insufficientReason);
        foreach (var key in Summary.Counts.Keys)
            if (key == "all" || result.Matches(key)) Summary.Counts[key]++;
        return result;
    }
}
