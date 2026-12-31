using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// A package may carry released baselines from all three disciplines. Only its submitted
// instances and explicitly confirmed removals belong to this review.
public sealed partial record BomReleaseLock
{
    public Guid PackageId { get; init; }
    public ReleasePackageState State { get; init; }
    public IReadOnlySet<Guid> ItemIds { get; init; } = new HashSet<Guid>();
    public IReadOnlyList<BomItem> SelectedItems { get; init; } = [];
    private IReadOnlySet<Guid> TrackingIds { get; init; } = new HashSet<Guid>();

    public static BomReleaseLock From(ReleasePackage package)
    {
        var result = new BomReleaseLock(package.ProjectId, package.Scope, package.ChangeNumber ?? package.Number,
            HasAllVersions(package.StandardBomVersionId, package.NonStandardBomVersionId, package.ElectricalBomVersionId))
            { PackageId = package.Id, State = package.State };
        if (package.Scope == ReleaseScope.PlannedOutsidePurchase) return result;
        var requested = package.SelectedBomItemIds.Concat(package.ConfirmedRemovedBomItemIds).ToHashSet();
        var rows = package.StandardBomSnapshot.Concat(package.NonStandardBomSnapshot)
            .Concat(package.ElectricalBomSnapshot).Concat(package.MechanicalBomSnapshot)
            .Where(row => result.Covers(row.Kind) && (requested.Count == 0 || requested.Contains(row.Id)))
            .DistinctBy(row => row.Id).ToArray();
        if (requested.Count == 0) requested.UnionWith(rows.Select(row => row.Id));
        return result with
        {
            ItemIds = requested,
            SelectedItems = rows,
            TrackingIds = rows.Select(row => row.ReleaseTrackingId).Where(id => id != Guid.Empty).ToHashSet()
        };
    }

    public bool Covers(BomKind kind) => Scope switch
    {
        ReleaseScope.Nameplate or ReleaseScope.ElectricalDrawing or ReleaseScope.PlannedOutsidePurchase => false,
        ReleaseScope.LegacyCombined => HasAllBomVersions && kind is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical,
        ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement or ReleaseScope.StandardLongLead => kind == BomKind.Standard,
        ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement or ReleaseScope.NonStandardLongLead => kind == BomKind.NonStandard,
        ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement or ReleaseScope.ElectricalLongLead => kind == BomKind.Electrical,
        _ => false
    };

    // Only old releases without any instance identifiers require a whole-kind fallback.
    public bool LocksAll(BomKind kind) => ItemIds.Count == 0 && Covers(kind);
    public bool Contains(BomItem row) => row.ProjectId == ProjectId && Covers(row.Kind)
        && (ItemIds.Count == 0 || ItemIds.Contains(row.Id) || TrackingIds.Contains(row.Id)
            || TrackingIds.Contains(row.ReleaseTrackingId) || ItemIds.Contains(row.ReleaseTrackingId));

    // Concurrent release requests share a purchasing quantity. Ordinary edits, however,
    // are guarded by instance identity, never by a project-wide material code.
    public bool Overlaps(BomReleaseLock other)
    {
        if (ProjectId != other.ProjectId) return false;
        if (!new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical }.Any(k => Covers(k) && other.Covers(k))) return false;
        if (ItemIds.Count == 0 || other.ItemIds.Count == 0 || ItemIds.Overlaps(other.ItemIds)
            || TrackingIds.Overlaps(other.TrackingIds) || TrackingIds.Overlaps(other.ItemIds) || ItemIds.Overlaps(other.TrackingIds)) return true;
        static IEnumerable<(BomKind, string)> Keys(IEnumerable<BomItem> rows) =>
            rows.Where(x => !string.IsNullOrWhiteSpace(x.DrawingNumber)).Select(x => (x.Kind, BomReleaseAggregation.MaterialKey(x)));
        return Keys(SelectedItems).Intersect(Keys(other.SelectedItems)).Any();
    }

    // Sequence is a presentation order. Reconciliation timestamps, projected labels,
    // draft review tokens and display-only attachments are not edits to a working line.
    public static bool SameContent(BomItem left, BomItem right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.IsHistoricalRestricted != right.IsHistoricalRestricted) return false;
        static BomItem Content(BomItem item) => item with
        {
            Sequence = 0, IsComplete = false, IsManuallyOverridden = false, SourceQuantityState = null,
            Files = null, NameplateContent = null, DisplayRevision = null, BomPublishedVersion = null,
            IsPublishedInBom = null, HistoricalBaselineUnchanged = null, MaintainedItem = null, SummaryItemIds = null, SummaryFingerprint = null,
            ReleaseReviewTokens = null, ReleaseReviewToken = null, ReleaseConfirmation = null,
            ReconciliationStatus = null, ReconciliationNote = null, ReconciliationUpdatedBy = null,
            ReconciliationUpdatedAt = null, PropertyWritebackStatus = null, RelationMainBomItemId = null,
            RelationOptionId = null, ReleaseTrackingId = item.Id,
            Unit = U9UnitCatalog.NormalizeBomUnit(item.Unit)
        };
        var a = Content(left);
        var b = Content(right);
        return a == b || JsonElement.DeepEquals(JsonSerializer.SerializeToElement(a), JsonSerializer.SerializeToElement(b));
    }

    public static BomReleaseLock? FirstConflict(IEnumerable<BomReleaseLock> locks, IEnumerable<BomItem> before, IEnumerable<BomItem> after)
    {
        var active = locks.Where(x => x.Scope is not (ReleaseScope.ElectricalDrawing or ReleaseScope.Nameplate or ReleaseScope.PlannedOutsidePurchase)).ToArray();
        if (active.Length == 0) return null;
        var protectedRows = new Dictionary<Guid, (BomItem Row, BomReleaseLock Lock)>();
        foreach (var row in before)
            foreach (var entry in active)
                if (entry.Contains(row))
                {
                    protectedRows[row.Id] = (row, entry);
                    break;
                }
        foreach (var row in after)
        {
            if (protectedRows.Remove(row.Id, out var previous))
            {
                if (!SameContent(previous.Row, row)) return previous.Lock;
            }
            else
            {
                var added = active.FirstOrDefault(entry => entry.Contains(row));
                if (added is not null) return added;
            }
        }
        return protectedRows.Count == 0 ? null : protectedRows.First().Value.Lock;
    }

    public static void EnsureUnchanged(IEnumerable<BomReleaseLock> locks, IEnumerable<BomItem> before, IEnumerable<BomItem> after)
    {
        if (FirstConflict(locks, before, after) is not null) throw Conflict();
    }

    public static void EnsureAvailable(IEnumerable<BomReleaseLock> locks, IEnumerable<BomItem> rows, Guid? publishingPackage = null)
    {
        var active = locks.ToArray();
        if (active.Length == 0) return;
        foreach (var row in rows)
            foreach (var entry in active)
                if (entry.Contains(row) && !(entry.PackageId == publishingPackage && entry.State == ReleasePackageState.Publishing
                    && row.Kind == BomKind.NonStandard && entry.ItemIds.Contains(row.Id)))
                    throw Conflict(row);
    }

    public static PdmConflictException Conflict(BomItem? row = null) =>
        new($"物料{row?.DrawingNumber}正在审批或发布，不能修改本次送审内容。请刷新后仅处理未锁定物料。");
}
