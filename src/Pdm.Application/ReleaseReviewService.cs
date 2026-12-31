using System.Runtime.CompilerServices;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class ReleaseReviewService(IPdmRepository repository, TimeProvider timeProvider)
{
    private readonly IReleaseReviewStore store = (IReleaseReviewStore)repository;
    private sealed record CachedPlan(Guid TaskId, ReleaseReviewTiming Timing, ReleaseReviewPlan Plan);
    private static readonly ConditionalWeakTable<ReleasePackage, CachedPlan> Plans = new();

    public async Task<ReviewProgress> PulseAsync(ReleasePackage package, Guid taskId, string actor, ReviewPulse pulse, CancellationToken ct)
    {
        var timing = await store.ReadReviewTimingAsync(ct);
        if (!Plans.TryGetValue(package, out var cached) || cached.TaskId != taskId || cached.Timing != timing)
        {
            cached = new(taskId, timing, await PlanAsync(package, taskId, timing, ct));
            Plans.AddOrUpdate(package, cached);
        }
        var plan = cached.Plan;
        return await store.RecordReviewAsync(taskId, actor,
            (clock, ledger) => plan.Pulse(clock, ledger, pulse, timeProvider.GetUtcNow()), ct);
    }

    public async Task<ReviewProgress> StatusAsync(ReleasePackage package, Guid taskId, string actor, CancellationToken ct)
    {
        var plan = await PlanAsync(package, taskId, await store.ReadReviewTimingAsync(ct), ct);
        return plan.Describe(await store.ReadReviewAsync(taskId, actor, ct));
    }

    public async Task RequireDrawingAsync(ReleasePackage package, Guid taskId, Guid documentId, string actor, CancellationToken ct)
    {
        var status = await StatusAsync(package, taskId, actor, ct);
        if (!status.Entries.Any(e => e.Kind == "drawing" && e.Id == documentId && e.Complete))
            throw new PdmRuleException("请在 Windows 客户端查看当前送审原图的全部图页，并完成该图的审核计时。");
    }

    public async Task<ReviewProgress> RequireNodeAsync(ReleasePackage package, Guid taskId, string actor, CancellationToken ct)
    {
        var status = await StatusAsync(package, taskId, actor, ct);
        if (!status.Complete)
            throw new PdmRuleException(status.RemainingMs == 0
                ? "还有未查看的图页，请查看全部送审图页。"
                : $"审核计时尚未完成，还需至少 {status.RemainingMs / 1000m:0.###} 秒。");
        if (package.DrawingReview is { } review && review.Items.Any(item =>
            !ReleaseDrawingReviewService.IsDrawingConfirmed(review, item, taskId, actor)))
            throw new PdmRuleException("本次送审图纸尚未逐张确认，请在图档页完成审核。");
        return status;
    }

    private async Task<ReleaseReviewPlan> PlanAsync(ReleasePackage package, Guid taskId, ReleaseReviewTiming timing, CancellationToken ct)
    {
        var current = package.ApprovalTasks.OrderBy(t => t.StepOrder).FirstOrDefault(t => t.Decision == null);
        if (current?.Id != taskId || package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval))
            throw new PdmConflictException("审核节点已变化，请刷新发布包。");
        var targets = new List<ReviewTarget>();
        if (package.DrawingReview is { } review)
        {
            foreach (var item in review.Items)
            {
                if (review.HasPreservedConfirmation(taskId, item.Token)) continue;
                targets.Add(new("drawing:" + item.Token, "drawing", item.DocumentId,
                    item.FileName, "送审原图", ReleaseReviewTiming.Milliseconds(timing.DrawingSeconds), item.VersionId));
            }
        }
        foreach (var file in package.ElectricalDrawingFiles)
        {
            var pages = await store.ReadElectricalPageCountAsync(package, file, ct);
            targets.Add(new($"pdf:{file.VersionId}:{file.Sha256}", "pdf", file.FileId, file.FileName,
                "电气图纸", ReleaseReviewTiming.Milliseconds(timing.DrawingSeconds), file.VersionId, pages));
        }

        var removed = package.ConfirmedRemovedBomItemIds.ToHashSet();
        var selected = package.SelectedBomItemIds.ToHashSet();
        var supplement = package.Scope is ReleaseScope.NonStandardSupplement or ReleaseScope.StandardSupplement or ReleaseScope.ElectricalSupplement;
        var kind = package.Scope switch
        {
            ReleaseScope.StandardSupplement or ReleaseScope.StandardFormal or ReleaseScope.StandardLongLead => BomKind.Standard,
            ReleaseScope.ElectricalSupplement or ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalLongLead => BomKind.Electrical,
            _ => BomKind.NonStandard
        };
        var rows = package.Scope switch
        {
            ReleaseScope.ElectricalDrawing => [],
            ReleaseScope.PlannedOutsidePurchase or ReleaseScope.LegacyCombined => OutsidePurchaseDetails.Rows(package)
                .Concat(package.MechanicalBomSnapshot).DistinctBy(b => b.Id).ToArray(),
            _ => ReleaseQuantityComparison.FrozenItems(package, kind)
        };
        if (rows.Any(b => b.ProjectId != package.ProjectId)) throw new PdmConflictException("送审明细不属于当前项目。");
        IReadOnlyList<BomItem> previous = [];
        var previousMultiplier = 1;
        ReleasePackage? previousRelease = null;
        if (supplement)
        {
            var version = kind == BomKind.Standard ? package.StandardBomVersionId
                : kind == BomKind.NonStandard ? package.NonStandardBomVersionId : package.ElectricalBomVersionId;
            if (package.SetSelection?.DemandQuantities is null && version.HasValue
                && await repository.FindBomVersionAsync(package.ProjectId, version.Value, ct) is { BaseVersionId: Guid baseId }
                && await repository.FindBomVersionAsync(package.ProjectId, baseId, ct) is { State: BomVersionState.Released } baseline
                && baseline.Kind == kind && baseline.ProjectId == package.ProjectId)
                previous = baseline.Items;
            if (previous.Count == 0 || removed.Count > 0 && !removed.IsSubsetOf(previous.Select(b => b.Id)))
            {
                var comparison = ReleaseQuantityComparison.Compare(package,kind,await repository.ListReleasePackagesAsync(package.ProjectId,ct));
                previous = comparison.Previous;
                previousRelease = comparison.PreviousPackage;
                previousMultiplier = comparison.PreviousPackage?.WholeSetMultiplier ?? 1;
            }
            if (previous.Any(b => b.ProjectId != package.ProjectId) || !removed.IsSubsetOf(previous.Select(b => b.Id)))
                throw new PdmConflictException("部分删除项无法对应上一正式版，请核对增补清单后再审核。");
            if (selected.Count == 0 && removed.Count == 0 && previous.Count > 0)
            {
                selected.UnionWith(BomSupplementSnapshot.ChangedItems(rows, previous, package.WholeSetMultiplier, previousMultiplier).Select(row => row.Id));
                removed.UnionWith(previous.Select(b => b.Id).Except(rows.Select(b => b.Id)));
            }
        }
        var grouped = package.Scope is not (ReleaseScope.PlannedOutsidePurchase or ReleaseScope.Nameplate);
        decimal PreviousQuantity(BomItem item) => previousRelease?.DemandQuantity(item) ?? item.TotalDemand(previousMultiplier);
        var configured = package.SetSelection?.Configuration?.Rows.SelectMany(row =>
            row.SourceBomItemIds.Select(id => (id, row))).ToDictionary(entry => entry.id, entry => entry.row);
        string Group(BomItem b) => !grouped || b.CopiedFromBomItemId.HasValue ? b.Id.ToString()
            : !string.IsNullOrWhiteSpace(b.DrawingNumber) ? $"{b.Kind}:{BomReleaseAggregation.MaterialKey(b)}"
            : configured is not null ? b.Id.ToString()
            : b.SourceDocumentId.HasValue ? ReleaseReviewPlan.Fingerprint(new { b.Kind, b.SourceDocumentId,
                b.SourceConfiguration, b.Name, b.Specification, b.Brand, b.Unit, b.Material, b.SurfaceTreatment,
                b.HeatTreatment, b.Weight, b.Remark, b.Revision }) : b.Id.ToString();
        var old = previous.GroupBy(Group).ToDictionary(g => g.Key, g => g.ToArray());
        var scoped = selected.Count > 0 || removed.Count > 0;
        foreach (var group in rows.GroupBy(Group))
        {
            var relevant = group.Where(b => !scoped || selected.Contains(b.Id) || b.SummaryItemIds?.Any(selected.Contains) == true).ToArray();
            if (relevant.Length == 0) continue;
            var prior = old.GetValueOrDefault(group.Key);
            var quantity = package.SetSelection?.DemandQuantities is null
                ? relevant.Sum(package.DemandQuantity) : group.Sum(package.DemandQuantity);
            AddRow(relevant[0], quantity, prior?.Sum(PreviousQuantity), false);
        }
        foreach (var group in previous.Where(b => removed.Contains(b.Id)).GroupBy(Group))
            AddRow(group.First(), 0, group.Sum(PreviousQuantity), true);
        if (scoped && !targets.Any(t => t.Kind == "item"))
            throw new PdmConflictException("未找到本次送审的冻结明细，请核对发布包。");
        return new(taskId,timing,targets,package.DrawingReview?.RoundId);

        void AddRow(BomItem item, decimal quantity, decimal? before, bool deletion)
        {
            var label = string.Join(" · ", new[]{item.DrawingNumber, item.Name}.Where(s=>!string.IsNullOrWhiteSpace(s)));
            var unit = item.Unit;
            var change = deletion ? $"删除 {before:G29} → 0" : before.HasValue ? $"变更 {before:G29} → {quantity:G29}" :
                supplement ? $"新增 {quantity:G29}" : $"数量 {quantity:G29}";
            if (!deletion && configured?.TryGetValue(item.Id, out var line) == true)
                change = $"累计需求 {line.TargetQuantity:G29} · 已抵扣 {line.CreditedQuantity:G29} · 本次新增 {line.Quantity:G29}";
            var detail = string.Join(" · ",new[]{change + " " + unit, item.Specification, item.Brand, item.Material,
                item.SurfaceTreatment, item.HeatTreatment, item.Revision, item.Remark}.Where(s=>!string.IsNullOrWhiteSpace(s)));
            if (item.NameplateContent is {} plate)
            {
                label = $"{plate.Name} · {plate.SerialNumber}";
                detail = $"{plate.Model} · {plate.PowerSupply} · {plate.RatedPower:G29} · {plate.Dimensions} · {plate.AirPressure} · {plate.Weight} · {plate.FactoryDate:yyyy-MM-dd}";
            }
            var key = "item:" + ReleaseReviewPlan.Fingerprint(new { item.Id, label, detail, item.Weight, deletion });
            targets.Add(new(key,"item",item.Id,label,detail,ReleaseReviewTiming.Milliseconds(timing.ItemSeconds)));
        }
    }
}
