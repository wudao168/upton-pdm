using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record PlannedOutsideReleaseEntry(Guid ReleasePackageId, string PackageNumber, DateTimeOffset PublishedAt,
    string Reason, decimal? PublishedQuantity, string UnitCode);

public sealed record PlannedOutsideBomItem(Guid BomItemId, decimal? DesignQuantity, IReadOnlyList<PlannedOutsideReleaseEntry> Releases);

public static class PlannedOutsideReleaseProjection
{
    public static bool IsPlannedOutsideReason(ReleaseChangeReasonSelection reason) => reason.CategoryCode == "Other";

    public static bool IsPublishedPlannedOutside(ReleasePackage package) => package.State == ReleasePackageState.Published
        && package.PublishedAt.HasValue && SupplementKind(package.Scope).HasValue && ReadReason(package) is not null;

    public static bool IsPlannedOutside(PublishedSupplementChange package) => SupplementKind(package.Scope).HasValue
        && ReadReason(package.ChangeReason, package.ChangeReasonSelections) is not null;

    public static IReadOnlyList<PlannedOutsideBomItem> Build(IReadOnlyList<ReleasePackage> history, IReadOnlyList<BomItem> workingItems)
    {
        var published = history.Where(package => package.State == ReleasePackageState.Published && package.PublishedAt.HasValue)
            .OrderBy(package => package.PublishedAt).ThenBy(package => package.CreatedAt)
            .ThenBy(package => package.Number, StringComparer.Ordinal).ToLookup(package => package.ProjectId);
        var result = new List<PlannedOutsideBomItem>();
        foreach (var group in workingItems.Where(item => item.Kind is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical)
                     .GroupBy(item => (item.ProjectId, item.Kind)))
        {
            var projectHistory = published[group.Key.ProjectId].ToArray();
            var working = new RowIndex(group);
            var evidence = new Dictionary<Guid, Evidence>();
            foreach (var package in projectHistory.Where(package => CoversBaseline(package.Scope, group.Key.Kind)))
            {
                if (SupplementKind(package.Scope) == group.Key.Kind && ReadReason(package) is {} reason)
                    AddRelease(package, group.Key.Kind, projectHistory, reason, working, evidence);
                else if (evidence.Count > 0)
                    ObserveRegularRelease(package, group.Key.Kind, working, evidence);
            }
            result.AddRange(group.Where(item => evidence.ContainsKey(item.Id)).Select(item =>
            {
                var known = evidence[item.Id];
                var design = item.Quantity == known.TargetQuantity && MaterialKey(item) == known.MaterialKey
                    ? known.DesignQuantity : null;
                return new PlannedOutsideBomItem(item.Id, design, known.Releases.AsEnumerable().Reverse().Distinct().ToArray());
            }));
        }
        return result;
    }

    private static void AddRelease(ReleasePackage package, BomKind kind, IReadOnlyList<ReleasePackage> history, ReasonInfo reason,
        RowIndex working, Dictionary<Guid, Evidence> evidence)
    {
        var selectedIds = package.SelectedBomItemIds.ToHashSet();
        var removedIds = package.ConfirmedRemovedBomItemIds.ToHashSet();
        ReleaseQuantityComparison.Comparison comparison;
        try { comparison = ReleaseQuantityComparison.Compare(package, kind, history); }
        catch (PdmRuleException)
        {
            // Older snapshots can contain obsolete units. Preserve the selected rows as evidence for review.
            var frozen = ReleaseQuantityComparison.FrozenItems(package, kind);
            var baseline = ReleaseQuantityComparison.PreviousPublishedPackages(package, history).LastOrDefault(candidate => CoversBaseline(candidate.Scope, kind));
            var priorRows = baseline is null ? [] : ReleaseQuantityComparison.FrozenItems(baseline, kind);
            var previousIndex = new RowIndex(priorRows);
            var currentIndex = new RowIndex(frozen);
            var resolvedSelected = currentIndex.Resolve(selectedIds).Select(row => row.Id).ToHashSet();
            var resolvedRemoved = previousIndex.Resolve(removedIds).Select(row => row.Id).ToHashSet();
            var inferAffected = baseline is not null && selectedIds.Count == 0 && removedIds.Count == 0;
            var affectedCurrent = frozen.Where(row => resolvedSelected.Contains(row.Id) || inferAffected
                    && (previousIndex.Match(row, currentIndex.HasUniqueTracking(row)) is {} previousRow
                        ? previousRow.Quantity != row.Quantity || IdentityKey(previousRow) != IdentityKey(row)
                        : !previousIndex.ForMaterial(row).Any()));
            var affectedPrevious = priorRows.Where(row => resolvedRemoved.Contains(row.Id) || inferAffected
                && currentIndex.Match(row, previousIndex.HasUniqueTracking(row)) is null && !currentIndex.ForMaterial(row).Any());
            foreach (var row in affectedCurrent)
                AddEvidence(row, null, null, null, currentIndex.HasUniqueTracking(row));
            foreach (var row in affectedPrevious)
                AddEvidence(row, null, null, null, previousIndex.HasUniqueTracking(row));
            return;
        }

        var current = new RowIndex(comparison.Current);
        var selected = current.Resolve(selectedIds);
        var removed = new RowIndex(comparison.Previous).Resolve(removedIds);
        var exactRemovedIds = removed.Select(row => row.Id).ToHashSet();
        var previousItems = BomSummaryProjection.BaselineForSelectedTotals(comparison.Previous, comparison.Current, selected, exactRemovedIds.ToArray());
        var previous = new RowIndex(previousItems);
        var multiplier = Math.Max(1, package.WholeSetMultiplier);
        var exactMultiplier = package.SetSelection?.DemandQuantities is null
            && comparison.PreviousPackage is {} previousPackage && previousPackage.SetSelection?.DemandQuantities is null
            && Math.Max(1, previousPackage.WholeSetMultiplier) == multiplier;
        var exactScope = selectedIds.Count + removedIds.Count > 0 && selected.Length == selectedIds.Count && removed.Length == removedIds.Count;

        if (!exactScope)
        {
            var changedKeys = comparison.Lines.Where(line => line.DemandChange != 0).Select(line => line.MaterialKey).ToHashSet();
            selected = selected.Concat(comparison.Current.Where(row => MaterialKey(row) is {} key && changedKeys.Contains(key)
                && (!exactMultiplier || previous.Match(row, current.HasUniqueTracking(row))?.Quantity != row.Quantity))).DistinctBy(row => row.Id).ToArray();
            removed = removed.Concat(previousItems.Where(row => MaterialKey(row) is {} key && changedKeys.Contains(key)
                && current.Match(row, previous.HasUniqueTracking(row)) is null)).DistinctBy(row => row.Id).ToArray();
        }

        var affected = selected.Select(row => new ReleaseRow(row, PreviousQuantity(row), row.Quantity, current.HasUniqueTracking(row)))
            .Concat(removed.Select(row => new ReleaseRow(row, row.Quantity, 0, previous.HasUniqueTracking(row))))
            .GroupBy(candidate => MaterialKey(candidate.Item));
        var lines = comparison.Lines.ToDictionary(line => line.MaterialKey);
        foreach (var group in affected)
        {
            var rows = group.ToArray();
            var line = group.Key is {} key ? lines.GetValueOrDefault(key) : null;
            var canAttributeIndividually = comparison.PreviousPackage is not null && line is not null && exactMultiplier
                && rows.All(row => row.PreviousQuantity.HasValue)
                && rows.All(row => Math.Sign(row.TargetQuantity - row.PreviousQuantity!.Value) is 0
                    || Math.Sign(row.TargetQuantity - row.PreviousQuantity!.Value) == Math.Sign(line.DemandChange))
                && rows.Sum(row => row.TargetQuantity - row.PreviousQuantity!.Value) * multiplier == line.DemandChange;
            foreach (var row in rows)
            {
                var publishedQuantity = exactScope && reason.IsUnambiguous && comparison.PreviousPackage is not null
                    ? canAttributeIndividually ? (row.TargetQuantity - row.PreviousQuantity!.Value) * multiplier
                        : rows.Length == 1 ? line?.DemandChange : null
                    : (decimal?)null;
                var previousQuantity = canAttributeIndividually && exactScope && reason.IsUnambiguous ? row.PreviousQuantity : null;
                AddEvidence(row.Item, previousQuantity, row.TargetQuantity, publishedQuantity, row.AllowTracking);
            }
        }

        decimal? PreviousQuantity(BomItem row)
        {
            if (previous.Match(row, current.HasUniqueTracking(row)) is {} old)
                return MaterialKey(old) == MaterialKey(row) ? old.Quantity : null;
            // A previously absent row has zero design quantity only when predecessor rows for this material still have a known destination.
            return previous.ForMaterial(row).All(prior => current.Match(prior, previous.HasUniqueTracking(prior)) is not null
                || exactRemovedIds.Contains(prior.Id)) ? 0 : null;
        }

        void AddEvidence(BomItem frozen, decimal? previousQuantity, decimal? targetQuantity, decimal? publishedQuantity, bool allowTracking)
        {
            var materialKey = MaterialKey(frozen);
            var unit = UnitCode(frozen) ?? frozen.Unit;
            var match = working.Match(frozen, allowTracking);
            var matches = match is null ? working.PossibleMatches(frozen, allowTracking) : [match];
            foreach (var item in matches)
            {
                var sameMaterial = materialKey is not null && MaterialKey(item) == materialKey;
                var exact = match is not null && sameMaterial && previousQuantity.HasValue && targetQuantity.HasValue;
                var existed = evidence.TryGetValue(item.Id, out var known);
                known ??= new Evidence();
                var design = exact && !existed ? previousQuantity
                    : exact && known.TargetQuantity == previousQuantity && known.MaterialKey == materialKey
                        && known.RootDocumentId == package.RootDocumentId ? known.DesignQuantity : null;
                known.DesignQuantity = design.HasValue && targetQuantity >= design ? design : null;
                known.TargetQuantity = targetQuantity;
                known.MaterialKey = materialKey;
                known.RootDocumentId = package.RootDocumentId;
                known.Releases.Add(new PlannedOutsideReleaseEntry(package.Id, package.Number, package.PublishedAt!.Value, reason.Label,
                    match is not null ? publishedQuantity : null, unit));
                evidence[item.Id] = known;
            }
        }
    }

    private static void ObserveRegularRelease(ReleasePackage package, BomKind kind, RowIndex working, Dictionary<Guid, Evidence> evidence)
    {
        var frozen = ReleaseQuantityComparison.FrozenItems(package, kind);
        var current = new RowIndex(frozen);
        var selected = current.Resolve(package.SelectedBomItemIds).Select(row => row.Id).ToHashSet();
        foreach (var row in frozen)
            if (working.Match(row, current.HasUniqueTracking(row)) is {} match && evidence.TryGetValue(match.Id, out var known)
                && (selected.Contains(row.Id) || row.Quantity != known.TargetQuantity || MaterialKey(row) != known.MaterialKey))
                known.DesignQuantity = null;
        foreach (var match in working.Resolve(package.ConfirmedRemovedBomItemIds))
            if (evidence.TryGetValue(match.Id, out var known))
                known.DesignQuantity = null;
    }

    private static BomKind? SupplementKind(ReleaseScope scope) => scope switch
    {
        ReleaseScope.StandardSupplement => BomKind.Standard,
        ReleaseScope.NonStandardSupplement => BomKind.NonStandard,
        ReleaseScope.ElectricalSupplement => BomKind.Electrical,
        _ => null
    };

    private static bool CoversBaseline(ReleaseScope scope, BomKind kind) => scope == ReleaseScope.LegacyCombined || SupplementKind(scope) == kind
        || (scope, kind) is (ReleaseScope.StandardFormal, BomKind.Standard) or (ReleaseScope.NonStandardWithDrawing, BomKind.NonStandard)
            or (ReleaseScope.ElectricalFormal, BomKind.Electrical);

    private static ReasonInfo? ReadReason(ReleasePackage package) => ReadReason(package.ChangeReason, package.ChangeReasonSelections);

    private static ReasonInfo? ReadReason(string? changeReason, IReadOnlyList<ReleaseChangeReasonSelection> selections)
    {
        var reasons = selections.Where(IsPlannedOutsideReason)
            .Select(reason => string.IsNullOrWhiteSpace(reason.Detail) ? reason.Reason : reason.Detail).ToArray();
        if (reasons.Length > 0)
            return new(string.Join("、", reasons), selections.Count == 1);
        if (selections.Count > 0) return null;
        var legacy = (changeReason ?? string.Empty).Split(['；', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(reason => reason.Split(" / ", 2, StringSplitOptions.TrimEntries))
            .Where(reason => reason[0] is "其他" or "计划外").Select(reason => reason[^1]).ToArray();
        return legacy.Length == 0 ? null : new(string.Join("、", legacy), false);
    }

    private static string? MaterialKey(BomItem item) => UnitCode(item) is {} unit && !string.IsNullOrWhiteSpace(item.DrawingNumber)
        ? $"{item.DrawingNumber.Trim().ToUpperInvariant()}|{unit}" : null;

    private static string? IdentityKey(BomItem item) => MaterialKey(item) ?? (string.IsNullOrWhiteSpace(item.DrawingNumber)
        ? null : $"{item.DrawingNumber.Trim().ToUpperInvariant()}|未识别:{item.Unit?.Trim().ToUpperInvariant()}");

    private static string? UnitCode(BomItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Unit)) return null;
        try { return U9UnitCatalog.NormalizeBomUnit(item.Unit); }
        catch (PdmRuleException) { return null; }
    }

    private sealed record ReasonInfo(string Label, bool IsUnambiguous);

    private sealed record ReleaseRow(BomItem Item, decimal? PreviousQuantity, decimal TargetQuantity, bool AllowTracking);

    private sealed class Evidence
    {
        public decimal? TargetQuantity { get; set; }
        public decimal? DesignQuantity { get; set; }
        public string? MaterialKey { get; set; }
        public Guid? RootDocumentId { get; set; }
        public List<PlannedOutsideReleaseEntry> Releases { get; } = [];
    }

    private sealed class RowIndex(IEnumerable<BomItem> rows)
    {
        private readonly BomItem[] items = rows.ToArray();
        private Dictionary<Guid, BomItem>? byId;
        private ILookup<Guid, BomItem>? byTracking;
        private ILookup<string?, BomItem>? byMaterial;

        private BomItem? ById(Guid id) => (byId ??= items.DistinctBy(item => item.Id).ToDictionary(item => item.Id)).GetValueOrDefault(id);

        private IEnumerable<BomItem> ForTracking(Guid id) => id == Guid.Empty ? []
            : (byTracking ??= items.ToLookup(row => row.ReleaseTrackingId))[id];

        public IEnumerable<BomItem> ForMaterial(BomItem item) => IdentityKey(item) is {} key
            ? (byMaterial ??= items.ToLookup(IdentityKey))[key] : [];

        private BomItem? ByUniqueTracking(Guid id) => ForTracking(id).Take(2).ToArray() is [var match] ? match : null;

        public BomItem[] Resolve(IEnumerable<Guid> ids) => ids.Select(id => ById(id) ?? ByUniqueTracking(id))
            .OfType<BomItem>().DistinctBy(row => row.Id).ToArray();

        public bool HasUniqueTracking(BomItem item) => ByUniqueTracking(item.ReleaseTrackingId)?.Id == item.Id;

        public BomItem? Match(BomItem item, bool allowTracking = true) => ById(item.Id)
            ?? (allowTracking ? ByUniqueTracking(item.ReleaseTrackingId) : null);

        public IEnumerable<BomItem> PossibleMatches(BomItem item, bool allowTracking) => (allowTracking ? ForTracking(item.ReleaseTrackingId) : [])
            .Concat(ForMaterial(item)).DistinctBy(row => row.Id);
    }
}
