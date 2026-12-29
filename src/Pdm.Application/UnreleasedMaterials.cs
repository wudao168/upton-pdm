using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record MaterialReminderPolicy(int TodoDays = 3, int PopupDays = 5, int RiskDays = 7)
{
    public void Validate()
    {
        if (TodoDays < 1 || PopupDays <= TodoDays || RiskDays <= PopupDays || RiskDays > 365)
            throw new PdmRuleException("请按从小到大填写待办、弹窗和风险提醒时间，范围为 1 至 365 个工作日。");
    }
}
public sealed record MaterialReminderSetup(Guid CompanyId, long Version, MaterialReminderPolicy Policy);
public sealed record MaterialDeferral(string[] Keys, string Reason, DateOnly Until, long Version);
public sealed record MaterialDelay(string Reason, DateOnly Until, string Actor, DateTimeOffset RecordedAt);
public sealed record MaterialChange(string Key, BomKind Kind, string Code, string Name, Guid[] ItemIds, decimal Remaining,
    string Reason, string Revision, string? Editor, DateOnly Since, bool Historical, int PausedDays = 0,
    MaterialDelay? Delay = null, bool Locked = false, Guid? PackageId = null)
{
    public bool Urgent => Reason is "审批退回" or "发布失败";
}
public sealed record MaterialWatch(DateOnly Checked, bool Paused, string Stamp, MaterialChange[] Rows)
{
    // Missing from older snapshots. A single recalculation restores the original grace period after regrouping.
    public int HistoryVersion { get; init; }
}
public sealed record MaterialWatchSource(Guid ProjectId, string Stamp);
public sealed record MaterialWatchDocument(Guid Id, long Version, string Body);

public interface IMaterialWatchStore
{
    Task<HashSet<Guid>> HistoricalItemsAsync(Guid projectId, DateTimeOffset activated, CancellationToken ct);
    Task<MaterialWatchSource[]> SourcesAsync(CancellationToken ct, Guid[]? ids = null);
    Task<MaterialWatchDocument[]> LoadWatchAsync(string section, Guid[]? ids, CancellationToken ct);
    Task<bool> WriteWatchAsync(string section, Guid id, long expected, string body, CancellationToken ct);
}

public static class UnreleasedMaterials
{
    public static readonly BomKind[] Kinds = [BomKind.Standard, BomKind.NonStandard, BomKind.Electrical];
    public const int CleanupDays = 7;
    internal const int CurrentHistoryVersion = 1;
    public const string Category = "BomUnreleased";
    public static string Label(BomKind kind) => kind == BomKind.Standard ? "标准件" : kind == BomKind.NonStandard ? "非标件" : "电气件";
    public static int WorkDays(DateOnly from, DateOnly through, IWorkHoursCalendar calendar)
    {
        var count = 0;
        while (from < through)
        {
            from = from.AddDays(1);
            if (calendar.IsWorkingDay(from)) count++;
        }
        return count;
    }

    public static MaterialWatch Advance(MaterialWatch? before, DateOnly today, bool paused,
        string stamp, IEnumerable<MaterialChange> changes, IWorkHoursCalendar calendar)
    {
        var prior = before?.Rows.ToDictionary(x => x.Key) ?? [];
        Dictionary<(BomKind, Guid), MaterialChange>? byItem = null;
        var stoppedDays = before is { Paused: true } ? WorkDays(before.Checked, today, calendar) : 0;
        var rows = changes.Where(row => row.Remaining > 0).Select(next =>
        {
            if (!prior.TryGetValue(next.Key, out var old))
            {
                if (prior.Count == 0) return next;
                // A provisional non-standard row can split from a group or acquire a code. Preserve its original clock.
                if (byItem is null)
                {
                    byItem = new();
                    foreach (var previous in prior.Values)
                        foreach (var id in previous.ItemIds)
                            if (id != Guid.Empty) byItem.TryAdd((previous.Kind, id), previous);
                }
                old = next.ItemIds.Select(id => byItem.GetValueOrDefault((next.Kind, id)))
                    .OfType<MaterialChange>().MinBy(row => row.Since);
                if (old is null) return next;
            }
            return next with
            {
                Since = next.Historical && next.Since < old.Since ? next.Since : old.Since,
                Historical = old.Historical || next.Historical, PausedDays = old.PausedDays + stoppedDays,
                Delay = old.Key == next.Key && old.Revision == next.Revision && (!next.Urgent || old.Reason == next.Reason) ? old.Delay : null,
                Editor = old.Revision == next.Revision ? old.Editor ?? next.Editor : next.Editor
            };
        }).ToArray();
        return new(today, paused, stamp, rows) { HistoryVersion = CurrentHistoryVersion };
    }

    public static int Level(MaterialChange row, int days, DateOnly today, MaterialReminderPolicy policy,
        bool paused, bool overdue, bool approaching, bool assembly)
    {
        if (paused || row.Locked || row.Historical && days < CleanupDays) return 0;
        if (row.Delay is { } delay && today < delay.Until) return 0;
        if (overdue || days >= policy.RiskDays || assembly) return 3;
        if (row.Urgent || row.Delay is not null || days >= policy.PopupDays || approaching) return 2;
        return days >= policy.TodoDays ? 1 : 0;
    }

    // 使用最后一次明确分配的套数。来源有变化时仅核对仍能对应当前实例和单位的配置行。
    private static BomSetConfigurations WatchConfiguration(BomSetConfigurations settings, IReadOnlyDictionary<Guid, BomItem> rows)
    {
        bool Matches(BomSetConfigurationItem item) => rows.TryGetValue(item.BomItemId, out var row)
            && (string.IsNullOrWhiteSpace(item.Unit) || U9UnitCatalog.NormalizeBomUnit(item.Unit) == U9UnitCatalog.NormalizeBomUnit(row.Unit))
            && (string.IsNullOrWhiteSpace(item.DrawingNumber) || string.Equals(item.DrawingNumber.Trim(), row.DrawingNumber.Trim(), StringComparison.OrdinalIgnoreCase));
        return settings with
        {
            BomChanged = false,
            Configurations = settings.Configurations.Select(config => config with
            {
                Items = config.Items.Where(Matches).ToArray()
            }).ToArray()
        };
    }

    public static IEnumerable<MaterialChange> Compare(Project project, BomKind kind, IReadOnlyList<BomItem> source,
        IReadOnlyList<BomVersion> versions, IReadOnlyList<ReleasePackage> packages, DateOnly today, bool historical, BomSetConfigurations? settings = null)
    {
        var rows = source.Where(r => r.ProjectId == project.Id && r.Kind == kind && r.DeletedAt is null && !r.IsPendingRemoval
            && !r.IsManuallyExcluded && !r.IsReleaseExcluded && !r.IsPendingClassification && r.ReleaseConfirmation is null).ToArray();
        if (rows.Length == 0) yield break;
        var relevant = versions.Where(v => v.ProjectId == project.Id && v.Kind == kind && v.State != BomVersionState.Obsolete).ToArray();
        var latest = relevant.MaxBy(v => v.VersionNumber);
        var multiplier = Math.Max(1, latest is not null && (latest.IsMultiplierOverridden || latest.State == BomVersionState.InReview)
            ? latest.WholeSetMultiplier : project.Quantity);
        var sheet = PdmWorkflowService.PrepareBomSetConfigurations(project.Id, kind, source, multiplier, settings);
        var byId = rows.ToDictionary(row => row.Id);
        var fallback = relevant.Where(v => v.State == BomVersionState.Released).MaxBy(v => v.VersionNumber);
        var demand = BomSetReleaseCalculator.ProjectDemand(project.Id, kind, rows, WatchConfiguration(sheet, byId), packages, fallback);
        var active = packages.Where(p => p.ProjectId == project.Id && p.State != ReleasePackageState.Published)
            .OrderByDescending(p => p.CreatedAt).Select(p => (Package: p, Lock: BomReleaseLock.From(p)))
            .Where(pair => pair.Lock.Covers(kind)).ToArray();
        foreach (var line in demand)
        {
            var gap = line.Quantity;
            if (gap <= 0) continue;
            var affected = line.SourceBomItemIds.Select(id => byId[id]).ToArray();
            var unlocked = affected.Where(row => !active.Any(p => BomReleaseLock.ActiveStates.Contains(p.Package.State) && p.Lock.Contains(row))).ToArray();
            var locked = unlocked.Length == 0;
            if (!locked) affected = unlocked;
            var package = active.FirstOrDefault(pair => affected.Any(pair.Lock.Contains)).Package;
            var first = affected[0];
            var reason = package?.State switch
            {
                ReleasePackageState.PublishFailed => "发布失败", ReleasePackageState.Rejected => "审批退回",
                ReleasePackageState.Draft => "草稿未提交", _ when locked => "审批或发布中",
                _ when sheet.BomChanged => "单套配置待更新",
                _ when line.PublishedQuantity > 0 => "部分已发布",
                _ => "新增未发布"
            };
            var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
                multiplier, gap, Items = affected.Select(r => new { r.Id, Token = r.ReleaseReviewToken ?? BomReleaseReview.Token(r, new Dictionary<Guid, Guid>()) })
            })));
            yield return new($"{kind}/{line.MaterialKey}", kind, first.DrawingNumber, first.Name, affected.Select(r => r.Id).ToArray(),
                gap, reason, revision, latest?.UpdatedBy, today, historical, Locked: locked, PackageId: package?.Id);
        }
    }
}
