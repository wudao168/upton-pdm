namespace Upton.Pdm.Application;

public static class ProcurementTrackingAggregation
{
    // Demand belongs to the material, PR quantity to the source line, and PO quantities to the batch.
    // Null on continuation rows means "already counted", never zero or proportional allocation.
    public static IReadOnlyList<ProjectProcurementTrackingItem> Group(
        IReadOnlyList<ProjectProcurementTrackingItem> items, IReadOnlyList<U9ProcurementSnapshotRow> source,
        IReadOnlyList<ProcurementReturnReview>? reviews = null)
    {
        var result = new List<ProjectProcurementTrackingItem>();
        var byMaterial = source.ToLookup(row => Code(row.MaterialCode));
        var reviewsByMaterial = (reviews ?? []).ToLookup(row => Code(row.MaterialCode));
        foreach (var material in items.GroupBy(row => (row.ProjectCode, row.SubprojectCode, Code(row.MaterialCode))))
        {
            var first = material.First() with { IsDemandCanceled = material.All(row => row.IsDemandCanceled), Files = material.SelectMany(row => row.Files).DistinctBy(file => file.Id).ToArray(), FilesFromCurrentBom = material.Any(row => row.FilesFromCurrentBom) };
            // 采购批次和独立出入库行按同一组 BOM 分类筛选。
            first = first with { BomKind = Join(material.Select(row => row.BomKind)) ?? first.BomKind };
            var rows = byMaterial[material.Key.Item3]
                .DistinctBy(row => (Code(row.OrganizationCode), row.RecordKind, Code(row.LineId))).ToArray();
            var prs = rows.Where(row => row.RecordKind == "PR").ToArray();
            var pos = rows.Where(row => row.RecordKind == "PO").ToArray();
            var coverage = new ProcurementReturnCoverage(pos, rows, reviewsByMaterial[material.Key.Item3]);
            var movements = rows.Where(row =>
                    row.RecordKind is U9ProcurementRecordKinds.Receipt or U9ProcurementRecordKinds.MaterialIssue or U9ProcurementRecordKinds.MiscShipment or U9ProcurementRecordKinds.TransferReceipt or U9ProcurementRecordKinds.DirectStockIssue
                    && !row.IsCanceled && row.MovementDate.HasValue && row.MovementQuantity.HasValue)
                .OrderBy(row => row.MovementDate).ThenBy(row => row.DocumentNumber).ThenBy(row => row.LineNumber).ToArray();
            var linkedMovements = new HashSet<U9ProcurementSnapshotRow>();
            // Consume earlier project receipts once. Only the uncovered part of a direct
            // stock issue is deemed received; later receipts cannot erase that history.
            var deemedReceipts = new Dictionary<U9ProcurementSnapshotRow, WarehouseMovementDetail>();
            foreach (var organization in movements.GroupBy(row => Code(row.OrganizationCode)))
            {
                decimal available = 0;
                foreach (var movement in organization.OrderBy(row => row.MovementDate)
                    .ThenBy(row => row.RecordKind is U9ProcurementRecordKinds.Receipt or U9ProcurementRecordKinds.TransferReceipt ? 0 : 1))
                {
                    var quantity = movement.MovementQuantity!.Value;
                    if (movement.RecordKind is U9ProcurementRecordKinds.Receipt or U9ProcurementRecordKinds.TransferReceipt)
                        available = Math.Max(0, available + quantity);
                    else
                    {
                        var uncovered = Math.Max(0, quantity - available);
                        if (movement.RecordKind == U9ProcurementRecordKinds.DirectStockIssue && uncovered > 0)
                            deemedReceipts.Add(movement, Movement(movement) with { Kind = U9ProcurementRecordKinds.DeemedStockReceipt, Quantity = uncovered });
                        available = Math.Max(0, available - quantity);
                    }
                }
            }
            IReadOnlyList<WarehouseMovementDetail> MovementDetails(U9ProcurementSnapshotRow row) =>
                deemedReceipts.TryGetValue(row, out var deemed) ? [deemed, Movement(row)] : [Movement(row)];
            var purchaseRowIndexes = new List<int>();
            // Unlinked project stock must cover the whole organization's outstanding balance.
            // Do not allocate the same transfer to every PO or guess which partial batch it covers.
            var coveredOrganizations = pos.Where(po => !po.IsCanceled).GroupBy(po => Code(po.OrganizationCode))
                .Where(group => movements.Where(row => row.RecordKind == U9ProcurementRecordKinds.TransferReceipt
                        && Code(row.OrganizationCode) == group.Key).Sum(row => row.MovementQuantity!.Value)
                        + deemedReceipts.Where(pair => Code(pair.Key.OrganizationCode) == group.Key).Sum(pair => pair.Value.Quantity)
                    >= group.Sum(po => Math.Max(0, coverage.Ordered(po) - coverage.Received(po))))
                .Select(group => group.Key).ToHashSet();
            // 原单已转采购的数量不因退款重新变成未转采购。先给有效订单分配需求，
            // 剩余需求再分给未转采购的请购行，避免空单号排序靠前抢占已到货数量。
            var demand = material.Sum(row => row.Quantity) ?? 0;
            var effectiveQuantity = coverage.EffectiveQuantity;
            var allocations = demand > 0 && effectiveQuantity > demand
                ? coverage.AllocateExcessOrders(pos, demand) : null;
            var prByLine = prs.ToDictionary(pr => (Code(pr.OrganizationCode), Code(pr.LineId)));
            var orderedByPr = new Dictionary<(string, string), decimal>();
            var combined = new HashSet<U9ProcurementSnapshotRow>();
            var pairs = new List<(U9ProcurementSnapshotRow? Pr, U9ProcurementSnapshotRow? Po, decimal Ordered, decimal OpenRequest)>();
            foreach (var group in pos.GroupBy(po => (Code(po.OrganizationCode), Code(po.SourcePrLineId))))
            {
                var pr = prByLine.GetValueOrDefault(group.Key);
                var ordered = group.Where(po => !po.IsCanceled).Sum(po => Math.Max(0, po.PurchaseQuantity));
                if (pr is not null) orderedByPr[group.Key] = ordered;
                // 同一请购已足额转单且没有退货时，延续原有首行显示、续行留空的方式。
                var whole = allocations is null && pr is { IsCanceled: false } && ordered == pr.RequestedQuantity
                    && group.All(po => !po.IsCanceled && !coverage.Adjusted(po));
                if (whole) combined.Add(pr!);
                foreach (var po in group)
                    pairs.Add((pr, po, whole || po.IsCanceled ? 0 : allocations?.GetValueOrDefault(po) ?? coverage.Ordered(po), 0));
            }
            foreach (var (key, pr) in prByLine)
            {
                if (!orderedByPr.TryGetValue(key, out var ordered) || (!pr.IsCanceled && ordered < pr.RequestedQuantity))
                    pairs.Add((pr, null, 0, pr.IsCanceled ? 0 : Math.Max(0, pr.RequestedQuantity - ordered)));
            }
            var remainingOrdered = Math.Min(demand, effectiveQuantity);
            var gap = demand - remainingOrdered;
            var remainingOpen = Math.Min(gap, pairs.Sum(pair => pair.OpenRequest));
            var unrequested = gap - remainingOpen;
            if (pairs.Count == 0 || unrequested > 0) pairs.Add((null, null, 0, 0));
            var countedPr = new HashSet<(string, string)>();
            var firstBatch = true;
            foreach (var batch in pairs.GroupBy(pair => new
            {
                PrNumber = Code(pair.Pr?.DocumentNumber),
                PrStatus = Status(pair.Pr, pair.Po is null ? "未请购" : "未关联请购"),
                PoNumber = Code(pair.Po?.DocumentNumber),
                PoStatus = Status(pair.Po, "未采购"),
                ReturnPending = coverage.IsPending(pair.Po),
                Arrival = Arrival(pair.Po),
                Delivery = pair.Po?.DeliveryDate?.Date,
                Organization = Code(pair.Pr?.OrganizationCode ?? pair.Po?.OrganizationCode)
            }).OrderBy(batch => batch.All(pair => pair.Pr is null && pair.Po is null)).ThenBy(batch => batch.Key.PrNumber).ThenBy(batch => batch.Key.PoNumber).ThenBy(batch => batch.Key.Delivery))
            {
                var batchPr = batch.Where(pair => pair.Pr is not null).Select(pair => pair.Pr!).Distinct().ToArray();
                var batchPo = batch.Where(pair => pair.Po is not null).Select(pair => pair.Po!).Distinct().ToArray();
                var newPr = batchPr.Where(pr => countedPr.Add((Code(pr.OrganizationCode), Code(pr.LineId)))).ToArray();
                var activePr = newPr.Where(pr => !pr.IsCanceled).ToArray();
                var activePo = batchPo.Where(po => !po.IsCanceled).ToArray();
                var fromPr = Math.Min(remainingOpen, batch.Sum(pair => pair.OpenRequest));
                var fromOrder = Math.Min(remainingOrdered, batch.Sum(pair => pair.Ordered)
                    + activePr.Where(combined.Contains).Sum(pr => pr.RequestedQuantity));
                remainingOpen -= fromPr;
                remainingOrdered -= fromOrder;
                var allocated = batchPr.Length == 0 && batchPo.Length == 0 ? unrequested : fromPr + fromOrder;
                var adjusted = activePo.Any(coverage.Adjusted);
                var effectiveOrdered = activePo.Sum(coverage.Ordered);
                var batchRow = first with
                {
                    EffectivePurchaseQuantity = adjusted ? effectiveOrdered : null,
                    EffectiveArrivedQuantity = adjusted ? activePo.Sum(coverage.Arrived) : null,
                    Sequence = result.Count + 1,
                    Quantity = allocated > 0 || firstBatch && demand == 0 ? allocated : null,
                    Remark = Join(material.Select(row => row.Remark)),
                    ImpactStage = material.Any(row => row.ImpactStage == "Assembly") ? "Assembly"
                        : material.Any(row => row.ImpactStage == "Commissioning") ? "Commissioning" : null,
                    ReleasePackageNumber = Join(material.SelectMany(row => (row.ReleasePackageNumber ?? "").Split('、'))),
                    PurchaseRequisitionNumbers = batchPr.Select(pr => pr.DocumentNumber).Distinct().ToArray(),
                    PurchaseRequisitionStatus = first.IsDemandCanceled ? "已取消" : batch.Key.PrStatus,
                    PurchaseRequisitionCreatedAt = batchPr.Select(pr => pr.SourceCreatedAt).Min(),
                    PurchaseRequisitionDeliveryDate = Latest(batchPr.Select(pr => pr.DeliveryDate)),
                    PurchaseOrderNumbers = batchPo.Select(po => po.DocumentNumber).Distinct().ToArray(),
                    BuyerName = Join(batchPo.Select(po => po.BuyerName)),
                    PurchaseOrderStatus = batch.Key.PoStatus,
                    PurchaseQuantity = activePo.Sum(po => po.PurchaseQuantity),
                    ArrivedQuantity = activePo.Sum(po => po.ArrivedQuantity),
                    PurchaseRemark = Join(activePo.Select(po => po.PurchaseRemark)),
                    PurchaseDeliveryDate = Latest(activePo.Select(po => po.DeliveryDate)),
                    LatestDeliveryDate = Latest(activePo.Select(po => po.LatestDeliveryDate ?? po.DeliveryDate)),
                    RequestedQuantity = newPr.Length == 0 && batchPr.Length > 0 ? null : activePr.Sum(pr => pr.RequestedQuantity),
                    ApprovedQuantity = newPr.Length == 0 && batchPr.Length > 0 ? null : activePr.Sum(pr => pr.ApprovedQuantity),
                    Details = batchPr.Select(pr => U9ProcurementService.Detail(pr, "请购", "项目+子项目+料号"))
                        .Concat(batchPo.Select(po => U9ProcurementService.Detail(po, "采购", batchPr.Length > 0 ? "源请购行" : "未关联请购"))).ToArray(),
                    HasDeliveryDelay = !first.IsDemandCanceled && batch.Any(pair => pair.Po is { IsCanceled: false }
                        && coverage.Ordered(pair.Po) > 0
                        && pair.Pr is { IsCanceled: false }
                        && pair.Po.DeliveryDate?.Date > pair.Pr.DeliveryDate?.Date),
                    IsReturnLinePending = batch.Key.ReturnPending,
                    IsOutsideDemand = allocations is not null && allocated == 0 && effectiveOrdered > 0,
                    IsFullyReceived = !batch.Key.ReturnPending && effectiveOrdered > 0
                        && activePo.All(po => coverage.Received(po) >= (allocations?.GetValueOrDefault(po) ?? coverage.Ordered(po))
                            || coveredOrganizations.Contains(Code(po.OrganizationCode)))
                        && (allocations is null || allocated > 0)
                };
                var receipts = movements.Where(row => row.RecordKind == U9ProcurementRecordKinds.Receipt
                    && !string.IsNullOrWhiteSpace(row.SourcePoLineId)
                    && batchPo.Any(po => Code(po.LineId) == Code(row.SourcePoLineId)
                        && Code(po.OrganizationCode) == Code(row.OrganizationCode))).ToArray();
                purchaseRowIndexes.Add(result.Count);
                var display = receipts.Length == 0 ? batchRow : batchRow with { WarehouseMovements = [Movement(receipts[0])] };
                if (firstBatch && !first.IsDemandCanceled)
                    display = display with
                    {
                        ReturnLines = coverage.Lines,
                        ReturnReviewRequired = coverage.Pending,
                        PurchaseDemand = demand,
                        PurchaseExcess = coverage.Pending ? null : Math.Max(0, effectiveQuantity - demand),
                        PurchaseGap = coverage.Pending ? null : gap
                    };
                result.Add(display);
                foreach (var receipt in receipts) linkedMovements.Add(receipt);
                foreach (var receipt in receipts.Skip(1))
                    result.Add(batchRow with
                    {
                        Sequence = result.Count + 1,
                        Quantity = null, RequestedQuantity = null, ApprovedQuantity = null,
                        EffectivePurchaseQuantity = null, EffectiveArrivedQuantity = null,
                        PurchaseQuantity = 0, ArrivedQuantity = 0, IsWarehouseMovementRow = true,
                        WarehouseMovements = [Movement(receipt)]
                    });
                firstBatch = false;
            }
            // Transfers and stock issues need no PO. Share the unique material/batch row for
            // display only; keep one document per direction and never mix organizations.
            if (purchaseRowIndexes.Count == 1 && (pos.Length == 0 || pos.Any(po => !po.IsCanceled)))
            {
                var index = purchaseRowIndexes[0];
                bool SameOrganization(U9ProcurementSnapshotRow row) => rows.All(other => Code(other.OrganizationCode) == Code(row.OrganizationCode));
                var transfer = movements.FirstOrDefault(row => row.RecordKind == U9ProcurementRecordKinds.TransferReceipt && SameOrganization(row));
                if (transfer is not null && result[index].WarehouseMovements.Count == 0)
                {
                    result[index] = result[index] with { WarehouseMovements = [Movement(transfer)] };
                    linkedMovements.Add(transfer);
                }
                var outbound = movements.FirstOrDefault(row =>
                    row.RecordKind is U9ProcurementRecordKinds.MaterialIssue or U9ProcurementRecordKinds.MiscShipment or U9ProcurementRecordKinds.DirectStockIssue
                    && SameOrganization(row) && (!deemedReceipts.ContainsKey(row) || result[index].WarehouseMovements.Count == 0));
                if (outbound is not null)
                {
                    result[index] = result[index] with { WarehouseMovements = [.. result[index].WarehouseMovements, .. MovementDetails(outbound)] };
                    linkedMovements.Add(outbound);
                }
            }
            // Further movements and ambiguous or unlinked records keep their own rows.
            foreach (var movement in movements.Where(row => !linkedMovements.Contains(row)))
            {
                result.Add(first with
                {
                    Sequence = result.Count + 1,
                    Quantity = null, RequestedQuantity = null, ApprovedQuantity = null,
                    PurchaseRequisitionNumbers = [], PurchaseRequisitionStatus = "",
                    PurchaseRequisitionCreatedAt = null, PurchaseRequisitionDeliveryDate = null,
                    PurchaseOrderNumbers = [], PurchaseOrderStatus = "", BuyerName = null,
                    PurchaseQuantity = 0, ArrivedQuantity = 0, PurchaseRemark = null,
                    PurchaseDeliveryDate = null, LatestDeliveryDate = null, HasDeliveryDelay = false,
                    Details = [], IsWarehouseMovementRow = true,
                    WarehouseMovements = MovementDetails(movement)
                });
            }
        }
        return result;
    }

    private static string Code(string? value) => (value ?? "").Trim().ToUpperInvariant();
    private static WarehouseMovementDetail Movement(U9ProcurementSnapshotRow row) =>
        new(row.RecordKind == U9ProcurementRecordKinds.DirectStockIssue ? U9ProcurementRecordKinds.MaterialIssue : row.RecordKind,
            row.DocumentNumber, row.LineNumber, row.MovementDate!.Value, row.MovementQuantity!.Value, row.MovementUnit) { LineId = row.LineId };
    private static string Status(U9ProcurementSnapshotRow? row, string empty) => row is null ? empty
        : U9ProcurementService.DescribeStatus(row.RecordKind, row.LineStatus, row.IsCanceled);
    private static string Arrival(U9ProcurementSnapshotRow? po) => po is null || po.IsCanceled ? ""
        : po.ArrivedQuantity <= 0 ? "未到货" : po.ArrivedQuantity < po.PurchaseQuantity ? "部分到货" : "全部到货";
    private static string? Join(IEnumerable<string?> values)
    {
        var text = string.Join("；", values.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
        return text.Length == 0 ? null : text;
    }
    private static DateTimeOffset? Latest(IEnumerable<DateTimeOffset?> values) => values.Max();
}
