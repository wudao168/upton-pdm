using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    private static readonly BomKind[] ReviewKinds = [BomKind.Standard, BomKind.NonStandard, BomKind.Electrical];

    private async Task<BomItem[]> CurrentReleaseCandidatesAsync(ReleasePackage package, BomKind kind, CancellationToken ct)
    {
        var rows = await ReadCurrentBomAsync(package.ProjectId, kind, ct);
        HistoricalReleaseGuard.RequireScope(package.Scope, rows);
        return rows.Where(IsPublishableBomItem).ToArray();
    }

    // A formal package can reference other kinds' released baselines. It only owns its target version.
    public static Dictionary<Guid, IReadOnlyList<BomItem>> ReviewVersions(ReleasePackage package)
    {
        var versions = new Dictionary<Guid, IReadOnlyList<BomItem>>();
        if (IsLongLeadScope(package.Scope)) return versions;
        var scope = BomReleaseLock.From(package);
        void Add(BomKind kind, Guid? id)
        {
            if (id.HasValue && scope.Covers(kind)) versions.Add(id.Value, PackageBomSnapshot(package, kind));
        }
        Add(BomKind.Standard, package.StandardBomVersionId);
        Add(BomKind.NonStandard, package.NonStandardBomVersionId);
        Add(BomKind.Electrical, package.ElectricalBomVersionId);
        return versions;
    }

    private async Task<IReadOnlyList<ReleaseDraftRestore>> PrepareDraftRestoresAsync(
        ReleasePackage package, string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(package.ChangeNumber)) return [];
        var restores = new List<ReleaseDraftRestore>();
        foreach (var id in ReviewVersions(package).Keys)
        {
            var version = await repository.FindBomVersionAsync(package.ProjectId, id, ct);
            // Edits during review may have created a separate draft. Never revive its obsolete predecessor.
            if (version is not { State: BomVersionState.Draft } || version.ChangeNumber != package.ChangeNumber) continue;
            var rows = await repository.GetBomAsync(package.ProjectId, version.Kind, ct);
            var items = await WorkDraftItemsAsync(package.ProjectId, version.Kind, ct, rows);
            restores.Add(new(version, rows, items, actor));
        }
        return restores;
    }

    public static void RequireReviewScopeAvailable(ReleasePackage package, IEnumerable<BomReleaseLock> active)
    {
        var scope = BomReleaseLock.From(package);
        foreach (var other in active)
        {
            if (other.ProjectId != package.ProjectId || other.PackageId == package.Id) continue;
            if (scope.Overlaps(other))
                throw new PdmConflictException($"发布包{other.Number}正在审批或发布，同一物料不能同时进入多个发布流程。");
            if (!IsLongLeadScope(package.Scope) && !IsLongLeadScope(other.Scope)
                && ReviewKinds.Any(kind => scope.Covers(kind) && other.Covers(kind)))
                throw new PdmConflictException($"请先完成或撤回发布包{other.Number}，再提交同类BOM的正式或增补发布。");
        }
    }

    // Check only selected instances. For a supplement, unchanged historical rows are carried
    // in the baseline, but do not have to match the current editable working sheet.
    public static void RequireFrozenSelection(ReleasePackage package, IReadOnlyCollection<BomItem> rows,
        bool raw = false)
    {
        HistoricalReleaseGuard.RequireAllowed(package);
        HistoricalReleaseGuard.RequireScope(package.Scope, rows);
        var scope = BomReleaseLock.From(package);
        if (!ReviewKinds.Any(scope.Covers)) return;
        var current = rows.Where(IsPublishableBomItem).ToDictionary(row => row.Id);
        var removed = package.ConfirmedRemovedBomItemIds.ToHashSet();
        if (removed.Overlaps(current.Keys))
            throw new PdmConflictException("本次确认移除的物料已恢复，请重新核对发布清单。");
        if (package.SelectedBomItemIds.Except(scope.SelectedItems.Select(row => row.Id)).Any())
            throw new PdmConflictException("发布快照缺少所选BOM物料，请更新草稿后重新提交。");
        foreach (var frozen in scope.SelectedItems)
        {
            if (removed.Contains(frozen.Id)) continue;
            if (!current.TryGetValue(frozen.Id, out var actual))
                throw new PdmConflictException($"所选BOM物料{frozen.DrawingNumber}已移除或不可发布，请更新草稿后重新提交。");
            if (actual.IsHistoricalRestricted) throw new PdmRuleException(HistoricalReleaseGuard.Issue(actual));
            if (IsLongLeadScope(package.Scope))
            {
                // Legacy packages only recorded the requested portion, not the full source quantity.
                if (frozen.LongLeadSourceQuantity is decimal sourceQuantity && actual.Quantity != sourceQuantity)
                    throw new PdmConflictException($"长交期物料{frozen.DrawingNumber}来源数量已变化，请更新草稿后重新提交。");
                actual = actual with { Quantity = frozen.Quantity, LongLeadSourceQuantity = frozen.LongLeadSourceQuantity };
            }
            if (raw && MaterialService.UsesCurrentMaterialMaster(actual))
                actual = actual with { Name = frozen.Name, Specification = frozen.Specification, Brand = frozen.Brand,
                    Material = frozen.Material, SurfaceTreatment = frozen.SurfaceTreatment, Weight = frozen.Weight };
            if (!BomReleaseLock.SameContent(ForReleaseComparison(actual), ForReleaseComparison(frozen)))
            {
                var message = frozen.Kind == BomKind.NonStandard ? "非标件BOM在发布草稿创建后已变化" : $"{BomName(frozen.Kind)}在发布包创建后已变化";
                throw new PdmConflictException($"{message}，请核对物料{frozen.DrawingNumber}并更新草稿后重新提交。");
            }
        }
    }

    private async Task CheckFrozenWorkingRowsAsync(ReleasePackage package, CancellationToken ct)
    {
        var scope = BomReleaseLock.From(package);
        var removedIds = package.ConfirmedRemovedBomItemIds.ToHashSet();
        await EnsureApprovedCodesSyncedAsync(scope.SelectedItems.Where(item => !removedIds.Contains(item.Id)), ct);
        if (IsLongLeadScope(package.Scope) && package.State == ReleasePackageState.PublishFailed)
        {
            await CheckLongLeadSourceAsync(package, ct);
            return;
        }
        if (scope.ItemIds.Count == 0)
        {
            HistoricalReleaseGuard.RequireAllowed(package);
            return;
        }
        var rows = new List<BomItem>();
        foreach (var kind in ReviewKinds.Where(scope.Covers))
            rows.AddRange(await ReadCurrentBomAsync(package.ProjectId, kind, ct));
        if (package.State == ReleasePackageState.Publishing && scope.Covers(BomKind.NonStandard)
            && materialRepository is not null && materialService is not null)
        {
            // A crash can leave an approved material code on the working row before the
            // package writeback. Accept only that exact linked code, then replay the writeback.
            var selected = scope.SelectedItems.Where(item => item.Kind == BomKind.NonStandard).ToDictionary(item => item.Id);
            for (var i = 0; i < rows.Count; ++i)
            {
                var actual = rows[i];
                if (!selected.TryGetValue(actual.Id, out var frozen) || actual.DrawingNumber == frozen.DrawingNumber
                    || string.IsNullOrWhiteSpace(actual.DrawingNumber)) continue;
                var material = await materialRepository.FindMaterialBySourceBomItemAsync(actual.Id, ct);
                if (material is { ApprovalStatus: MaterialApprovalStatus.Approved, IsArchived: false }
                    && string.Equals(actual.DrawingNumber, material.MaterialCode, StringComparison.OrdinalIgnoreCase))
                    rows[i] = actual with { DrawingNumber = frozen.DrawingNumber };
            }
        }
        RequireFrozenSelection(package, rows);
    }

    private async Task CheckLongLeadSourceAsync(ReleasePackage package, CancellationToken ct)
    {
        var kind = ReleaseScopeBomKind(package.Scope);
        var items = await CurrentReleaseCandidatesAsync(package, kind, ct);
        RequireFrozenSelection(package, items);
        var multiplier = await CurrentBomMultiplierAsync(package.ProjectId, kind, ct);
        var current = items.Select(item => item with { Quantity = item.TotalDemand(multiplier) }).ToArray();
        var requested = PackageBomSnapshot(package, kind);
        SelectLongLeadItems(kind, current, requested.Select(row => row.Id).ToArray(),
            requested.ToDictionary(row => row.Id, row => row.Quantity));
        var published = (await repository.ListReleasePackagesAsync(package.ProjectId, ct))
            .Where(other => other.Id != package.Id && other.State == ReleasePackageState.Published
                && (!package.RootDocumentId.HasValue || !other.RootDocumentId.HasValue || package.RootDocumentId == other.RootDocumentId)).ToArray();
        RequireNoPublishedBaseline(published, kind, package.Scope);
        RequireLongLeadCapacity(package.Scope, kind, requested, current, published);
    }

    private static void RequireLongLeadCapacity(ReleaseScope requestedScope, BomKind targetKind,
        IReadOnlyCollection<BomItem> requestedBomItems, IReadOnlyCollection<BomItem> currentBomItems,
        IEnumerable<ReleasePackage> packages)
    {
        HistoricalReleaseGuard.RequireScope(requestedScope, currentBomItems);
        static string MaterialKey(BomItem item) => BomReleaseAggregation.MaterialKey(item);
        var currentQuantities = currentBomItems
            .GroupBy(MaterialKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Quantity), StringComparer.OrdinalIgnoreCase);
        var publishedItems = packages
            .Where(package => package.Scope == requestedScope && package.State == ReleasePackageState.Published)
            .SelectMany(package => PackageBomSnapshot(package, targetKind))
            .ToArray();
        var publishedQuantities = BomReleaseAggregation.PriorQuantities(publishedItems, currentBomItems);
        var requestedQuantities = requestedBomItems
            .GroupBy(MaterialKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Quantity), StringComparer.OrdinalIgnoreCase);
        foreach (var key in requestedQuantities.Keys)
        {
            var currentQuantity = currentQuantities.GetValueOrDefault(key);
            var publishedQuantity = publishedQuantities.GetValueOrDefault(key);
            var requestedQuantity = requestedQuantities.GetValueOrDefault(key);
            if (requestedQuantity + publishedQuantity > currentQuantity)
            {
                var drawingNumber = requestedBomItems.First(item => string.Equals(MaterialKey(item), key, StringComparison.OrdinalIgnoreCase)).DrawingNumber;
                throw new PdmRuleException($"物料{drawingNumber}当前BOM数量{currentQuantity}，已提前发布{publishedQuantity}，本次申请{requestedQuantity}，超过剩余可发布数量{Math.Max(0, currentQuantity - publishedQuantity)}。");
            }
        }
    }
}
