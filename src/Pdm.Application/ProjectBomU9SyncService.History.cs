using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProjectBomU9SyncService
{
    private Task<string?> HistoricalCodeAsync(Guid projectId, ProjectBomHeaderKind kind, CancellationToken ct) =>
        historyProtection?.ReadOnlyCodeAsync(projectId, kind, ct) ?? Task.FromResult<string?>(null);

    private async Task<HistoricalWindow?> HistoricalWindowAsync(Guid projectId, ProjectBomHeaderKind kind, CancellationToken ct)
    {
        if (kind == ProjectBomHeaderKind.Master) return null;
        var history = await repository.ListReleasePackagesAsync(projectId, ct);
        var enabled = history.Where(package => package is
            { State: ReleasePackageState.Published, PublishedAt: not null, EnablesHistoricalBomSync: true }
            && BomHeaderService.ReleasedHeaderKinds(package).Contains(kind)).ToArray();
        return enabled.Length == 0 ? null
            : new(enabled.Min(package => package.PublishedAt!.Value), enabled.Select(package => package.Id).ToHashSet(), history);
    }

    private async Task<ApprovedComponents> BuildHistoricalCategoryAsync(Guid projectId, ProjectBomHeaderKind kind,
        string mother, HistoricalWindow window, CancellationToken ct)
    {
        var (before, approved, scope) = await ReadHistoricalReleaseAmountsAsync(projectId, kind, window, ct);
        if (scope is null)
            throw new WaitingForBomException("等待本级历史 BOM 的新发布版本。已有发布包不会自动补写。", null);
        var quantities = HistoricalManagedRows(before, approved, mother);
        var historical = before.Select(row => row.DrawingNumber.Trim())
            .Concat(approved.Where(row => row.HistoricalOrigin is { } origin
                && string.Equals(origin.Mother, mother, StringComparison.OrdinalIgnoreCase)).Select(row => row.HistoricalOrigin!.Code.Trim()))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resolved = await ResolveRowsAsync(quantities, kind, ct, historical);
        if (resolved.Issues.FirstOrDefault() is { } issue)
            throw new WaitingForBomException($"子件{issue.MaterialCode} {issue.Reason}，暂不能同步到U9C。", scope);
        return new(true, resolved.Components, scope, resolved.Identities, historical);
    }

    private async Task<(IReadOnlyList<BomItem> Before, IReadOnlyList<BomItem> Approved, U9ReleaseScope? Scope)>
        ReadHistoricalReleaseAmountsAsync(Guid projectId, ProjectBomHeaderKind kind, HistoricalWindow window, CancellationToken ct)
    {
        var versions = await repository.ListBomVersionsAsync(projectId, BomKindFor(kind), ct);
        var older = window.History.Where(package => package.PublishedAt < window.FirstPublishedAt).ToArray();
        var baselineVersion = LatestReleased(versions.Where(version => version.ReleasedAt < window.FirstPublishedAt));
        var before = SelectApprovedCategory(kind, baselineVersion, older, includeLegacy: true);
        var approved = SelectApprovedCategory(kind, baselineVersion,
            older.Concat(window.History.Where(package => window.Packages.Contains(package.Id))).ToArray(), includeLegacy: true);
        var sourceIds = approved.SourceScope?.ReleasePackageIds.Where(window.Packages.Contains).ToArray() ?? [];
        return (before.Items, approved.Items, sourceIds.Length == 0 ? null : new(null, sourceIds));
    }

    internal static BomItem[] HistoricalManagedRows(IReadOnlyList<BomItem> before,
        IReadOnlyList<BomItem> approved, string mother)
    {
        var prior = before.GroupBy(BomReleaseAggregation.MaterialKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(row => row.Quantity), StringComparer.OrdinalIgnoreCase);
        var current = approved.GroupBy(BomReleaseAggregation.MaterialKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        // The imported U9 baseline is not a new purchase requirement even if there is no pre-change PLM release.
        var origins = before.Concat(approved).Where(row => row.HistoricalOrigin is { } origin
                && string.Equals(origin.Mother, mother, StringComparison.OrdinalIgnoreCase) && origin.Version == "A1")
            .DistinctBy(row => row.Id)
            .GroupBy(row => $"{row.HistoricalOrigin!.Code.Trim().ToUpperInvariant()}|{U9UnitCatalog.NormalizeBomUnit(row.HistoricalOrigin.Unit)}",
                StringComparer.OrdinalIgnoreCase);
        foreach (var original in origins)
            prior[original.Key] = Math.Max(prior.GetValueOrDefault(original.Key), original.Sum(row => row.HistoricalOrigin!.Total));

        foreach (var original in prior)
        {
            if ((current.GetValueOrDefault(original.Key)?.Sum(item => item.Quantity) ?? 0) < original.Value)
                throw new U9BomReviewRequiredException($"本次发布减少了历史子件 {original.Key.Split('|')[0]} 的原有数量，请先复核 U9C 原明细。");
        }

        var result = new List<BomItem>();
        foreach (var (key, items) in current)
        {
            var extra = items.Sum(item => item.Quantity) - prior.GetValueOrDefault(key);
            if (extra <= 0) continue;
            HistoricalReleaseGuard.RequireAllowed(items);
            result.Add(items[0] with { Quantity = extra });
        }
        return result.ToArray();
    }
}
