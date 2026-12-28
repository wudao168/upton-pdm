using Upton.Pdm.Application;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProcurementTrackingAggregationTests
{
    [Theory]
    [InlineData("AAA", false)]
    [InlineData("ZZZ", false)]
    [InlineData("AAA", true)]
    public void ReconfirmedExchangeCountsSurplusOnceAndKeepsReceivedDemand(string number, bool canceled)
    {
        var receipt = MovementRow("31", "RCV", 1) with { SourcePoLineId = "2" };
        U9ProcurementSnapshotRow[] source = [
            Pr("1", "PR1", 1), Po("2", "PO1", "1", 1) with { ArrivedQuantity = 1 },
            receipt, receipt with { LineId = "32", MovementQuantity = -1 },
            Pr("3", "PR2", 1), Po("4", "PO2", "3", 1) with { ArrivedQuantity = 1 },
            receipt with { LineId = "33", SourcePoLineId = "4" },
            Pr("5", number, 1), Po("6", number, "5", 1) with { ArrivedQuantity = 0, IsCanceled = canceled }
        ];
        var pending = ProcurementTrackingAggregation.Group([Item(2)], source);
        Assert.True(pending[0].ReturnReviewRequired);
        Assert.All(pending, row => Assert.Null(row.PurchaseExcess));
        var line = pending[0].ReturnLines.Single(l => l.PoLineId == "2");
        var review = new ProcurementReturnReview(Guid.NewGuid(), Guid.NewGuid(), "001", "A", "2",
            line.EvidenceKey, "Exchange", 1, 1, "确认补发", "buyer", DateTimeOffset.UtcNow);
        var rows = ProcurementTrackingAggregation.Group([Item(2)], source, [review]);
        var summary = Assert.Single(rows, r => r.PurchaseExcess.HasValue);
        Assert.Equal(canceled ? 0 : 1, summary.PurchaseExcess);
        Assert.Equal(0, summary.PurchaseGap);
        Assert.Equal(2, summary.PurchaseDemand);
        Assert.Equal(2, rows.Sum(r => r.Quantity));
        Assert.Equal(3, rows.Sum(r => r.RequestedQuantity));
        Assert.Equal(canceled ? 2 : 3, rows.Sum(r => r.PurchaseQuantity));
        var received = Assert.Single(rows, r => r.IsFullyReceived && r.Quantity > 0);
        Assert.Contains("PO2", received.PurchaseOrderNumbers);
        Assert.Equal(1, received.Quantity);
    }

    [Fact]
    public void MixedPurchasedCategoriesShareSurplusAndKeepUnlinkedMovementsInFilter()
    {
        var rows = ProcurementTrackingAggregation.Group(
            [Item(1), Item(1) with { BomKind = "非标件" }, Item(1) with { BomKind = "电气件" }],
            [Po("2", "PO1", null, 2), Po("3", "PO2", null, 2), MovementRow("4", "TRANSFER", 1)]);
        Assert.Single(rows, r => r.IsWarehouseMovementRow);
        Assert.All(rows, r => Assert.True(r.IsPurchase && r.BomKind == "标准件；非标件；电气件"));
        Assert.Equal(1, Assert.Single(rows, r => r.PurchaseExcess.HasValue).PurchaseExcess);
        Assert.Equal(3, rows.Sum(r => r.Quantity));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    public void PartialOrderReceivesDemandBeforeRemainingRequisition(int demand, int open)
    {
        var po = Po("2", "PO1", "1", 1) with { ArrivedQuantity = 1 };
        var receipt = Pr("3", "RCV1", 0) with { RecordKind = "RCV", SourcePoLineId = "2",
            MovementDate = DateTimeOffset.UtcNow, MovementQuantity = 1 };
        var rows = ProcurementTrackingAggregation.Group([Item(demand)], [Pr("1", "PR1", 2), po, receipt]);
        var order = Assert.Single(rows, row => row.PurchaseOrderNumbers.Count != 0);
        Assert.True(order.IsFullyReceived);
        Assert.Equal(1, order.Quantity);
        Assert.Equal(open, Assert.Single(rows, row => row.PurchaseOrderNumbers.Count == 0).Quantity ?? 0);
        Assert.Equal(open, rows[0].PurchaseGap);
        Assert.Equal(2, rows.Sum(row => row.RequestedQuantity));
        Assert.Equal(demand, rows.Sum(row => row.Quantity));
    }

    [Theory]
    [InlineData("AAA", 2)]
    [InlineData("ZZZ", 2)]
    [InlineData("AAA", 3)]
    public void RefundedSplitKeepsDemandOnSurvivingOrdersAndOutstandingRequisition(string document, int requested)
    {
        var po = Po("2", document, "1", 1) with { ArrivedQuantity = 1 };
        var other = Po("3", "PO2", "1", 1) with { ArrivedQuantity = 1 };
        var replacement = Po("4", "PO3", null, 1) with { ArrivedQuantity = 1 };
        U9ProcurementSnapshotRow Receipt(string id) => Pr(id, "RCV" + id, 0) with
        {
            RecordKind = "RCV", SourcePoLineId = id, MovementDate = DateTimeOffset.UtcNow, MovementQuantity = 1
        };
        U9ProcurementSnapshotRow[] source = [Pr("1", "PR", requested), po, other, replacement,
            Receipt("2"), Receipt("3"), Receipt("4"), Receipt("2") with { LineId = "5", MovementQuantity = -1 }];
        var line = ProcurementTrackingAggregation.Group([Item(requested)], source)[0].ReturnLines.Single(l => l.PoLineId == "2");
        var review = new ProcurementReturnReview(Guid.NewGuid(), Guid.NewGuid(), "001", "A", "2",
            line.EvidenceKey, "Refund", 1, 0, "已退款", "buyer", DateTimeOffset.UtcNow);
        var rows = ProcurementTrackingAggregation.Group([Item(requested)], source, [review]);
        Assert.Equal(requested - 2, rows[0].PurchaseGap);
        Assert.Null(Assert.Single(rows, r => r.EffectivePurchaseQuantity == 0).Quantity);
        Assert.Equal(2, rows.Count(r => r.Quantity == 1 && r.IsFullyReceived));
        Assert.Equal(requested - 2, rows.Count(r => r.Quantity == 1 && r.PurchaseOrderNumbers.Count == 0));
        Assert.Equal(requested, rows.Sum(r => r.RequestedQuantity));
    }

    [Theory]
    [InlineData("Refund", 0, 2)]
    [InlineData("Exchange", 1, 1)]
    [InlineData("NoReturn", 0, 1)]
    public void ReturnReviewChangesCoverageOnceAndNeverRewritesProcurementHistory(string status, int replacement, int gap)
    {
        var po = Po("2", "PO1", "1", 1) with { ArrivedQuantity = 1 };
        var received = Pr("3", "RCV1", 0) with { RecordKind = "RCV", SourcePoLineId = "2",
            MovementDate = DateTimeOffset.UtcNow, MovementQuantity = 1 };
        var reversal = received with { LineId = "4", MovementQuantity = -1 };
        U9ProcurementSnapshotRow[] source = [Pr("1", "PR1", 1), po, received, reversal, reversal];
        var pending = ProcurementTrackingAggregation.Group([Item(2)], source);
        Assert.True(pending[0].ReturnReviewRequired);
        Assert.All(pending, row => Assert.Null(row.PurchaseGap));
        var line = Assert.Single(pending[0].ReturnLines);
        var review = new ProcurementReturnReview(Guid.NewGuid(), Guid.NewGuid(), "001", "A", "2",
            line.EvidenceKey, status, status == "NoReturn" ? 0 : 1, replacement, "核实记录", "buyer", DateTimeOffset.UtcNow);
        var refreshed = source.Reverse().Select(r => r with { SnapshotRunId = Guid.NewGuid() }).ToArray();
        var result = ProcurementTrackingAggregation.Group([Item(2)], refreshed, [review]);
        Assert.Equal(gap, Assert.Single(result, r => r.PurchaseGap.HasValue).PurchaseGap);
        Assert.Equal(gap, Assert.Single(result, r => r.PurchaseRequisitionStatus == "未请购").Quantity);
        Assert.Equal(2, result.Sum(r => r.Quantity));
        Assert.Equal(1, result.Sum(r => r.PurchaseQuantity));
        Assert.Equal(1, result.Sum(r => r.ArrivedQuantity));
        Assert.Equal(1, result.Sum(r => r.RequestedQuantity));
        Assert.Single(result.SelectMany(r => r.ReturnLines));
        Assert.DoesNotContain(result, r => r.ReturnReviewRequired || r.IsFullyReceived);
        var changed = ProcurementTrackingAggregation.Group([Item(2)], [.. source, received with { LineId = "5" }], [review]);
        Assert.True(changed[0].ReturnReviewRequired);
        Assert.Null(changed[0].PurchaseGap);
        var canceled = ProcurementTrackingAggregation.Group([Item(0) with { IsDemandCanceled = true }], source, [review]);
        Assert.DoesNotContain(canceled, r => r.PurchaseGap.HasValue || r.ReturnReviewRequired || r.ReturnLines.Count > 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public void MixedRefundAndReplacementDeductsOnlyUnreplacedPartEvenAcrossSplitOrders(int request)
    {
        var po = Po("2", "PO1", "1", 3) with { ArrivedQuantity = 3 };
        var other = Po("3", "PO2", "1", 1);
        U9ProcurementSnapshotRow[] source = [Pr("1", "PR", request), po, other];
        var first = ProcurementTrackingAggregation.Group([Item(5)], source)[0];
        var version = first.ReturnLines.Single(l => l.PoLineId == "2").EvidenceKey;
        var review = new ProcurementReturnReview(Guid.NewGuid(), Guid.NewGuid(), "001", "A", "2",
            version, "Exchange", 2, 1, "部分补发", "buyer", DateTimeOffset.UtcNow);
        foreach (var input in new[] { source, source.Reverse().ToArray() })
        {
            var rows = ProcurementTrackingAggregation.Group([Item(5)], input, [review]);
            Assert.Equal(2, rows[0].PurchaseGap);
            Assert.Equal(2, Assert.Single(rows, r => r.PurchaseRequisitionStatus == "未请购").Quantity);
            Assert.Equal(4, rows.Sum(r => r.PurchaseQuantity));
            Assert.Equal(5, rows.Sum(r => r.Quantity));
        }
    }

    [Theory]
    [InlineData("AAA")]
    [InlineData("ZZZ")]
    [InlineData("PO")]
    public void PendingExchangePreservesReceivedIndependentLineRegardlessOfSortOrder(string document)
    {
        var original = Po("2", "PO", "1", 1) with { ArrivedQuantity = 1 };
        var extra = Po("3", document, "1", 1) with { ArrivedQuantity = 1 };
        U9ProcurementSnapshotRow Receipt(string id, string source, int qty) => Pr(id, "RCV" + id, 0) with
        {
            RecordKind = "RCV", SourcePoLineId = source, MovementDate = DateTimeOffset.UtcNow, MovementQuantity = qty
        };
        U9ProcurementSnapshotRow[] rows = [Pr("1", "PR", 2), original, extra,
            Receipt("4", "2", 1), Receipt("5", "2", -1), Receipt("6", "3", 1)];
        var version = ProcurementTrackingAggregation.Group([Item(2)], rows)[0].ReturnLines.Single(l => l.PoLineId == "2");
        var exchange = new ProcurementReturnReview(Guid.NewGuid(), Guid.NewGuid(), "001", "A", "2",
            version.EvidenceKey, "Exchange", 1, 1, "供应商确认补发", "buyer", DateTimeOffset.UtcNow);
        var posted = rows.Append(Receipt("7", "2", 1)).ToArray();
        var result = ProcurementTrackingAggregation.Group([Item(2)], posted, [exchange]);
        Assert.Single(result, r => r.ReturnReviewRequired);
        Assert.All(result, r => Assert.Null(r.PurchaseGap));
        var demand = result.Where(r => r.Quantity > 0).ToArray();
        Assert.Equal(2, demand.Length);
        Assert.False(Assert.Single(demand, r => r.IsReturnLinePending).IsFullyReceived);
        Assert.True(Assert.Single(demand, r => !r.IsReturnLinePending).IsFullyReceived);
        var changed = result[0].ReturnLines.Single(l => l.PoLineId == "2");
        var checkedRows = ProcurementTrackingAggregation.Group([Item(2)], posted, [exchange with { EvidenceKey = changed.EvidenceKey }]);
        Assert.Equal(0, checkedRows[0].PurchaseGap);
        Assert.Equal(2, checkedRows.Where(r => r.IsFullyReceived).Sum(r => r.Quantity));
        Assert.DoesNotContain(checkedRows, r => r.IsReturnLinePending || r.ReturnReviewRequired);
    }

    [Fact]
    public void UnmatchedReversalNeedsVerificationButCanceledReturnsAndWorkshopIssuesDoNot()
    {
        var po = Po("2", "PO", null, 1);
        var reversal = Pr("3", "RCV1", 0) with { RecordKind = "RCV", SourcePoLineId = "2",
            MovementDate = DateTimeOffset.UtcNow, MovementQuantity = -1, OrganizationCode = "002" };
        var rows = ProcurementTrackingAggregation.Group([Item(2)], [po, reversal]);
        Assert.True(rows[0].ReturnReviewRequired);
        Assert.Null(rows[0].PurchaseGap);
        Assert.Equal("None", Assert.Single(rows[0].ReturnLines).Status);
        Assert.All(rows.Where(r => !r.IsWarehouseMovementRow), r => Assert.True(r.IsReturnLinePending));
        Assert.DoesNotContain(rows, r => r.IsFullyReceived);
        var clean = ProcurementTrackingAggregation.Group([Item(2)], [po, reversal with { IsCanceled = true },
            reversal with { RecordKind = "ISSUE" }, reversal with { RecordKind = "MISC" }]);
        Assert.Equal(1, clean[0].PurchaseGap);
        Assert.False(clean[0].ReturnReviewRequired);
    }

    [Fact]
    public void CanceledDemandKeepsPurchaseBatchesAndWarehouseHistoryWithoutChangingU9Cancellation()
    {
        var receipt=Pr("3","RCV1",0) with {RecordKind="RCV",SourcePoLineId="2",MovementDate=DateTimeOffset.UtcNow,MovementQuantity=1};
        var source=new[]{Pr("1","PR1",2),Po("2","PO1","1",2),receipt};
        var row=Assert.Single(ProcurementTrackingAggregation.Group([Item(0) with {IsDemandCanceled=true}],source));
        Assert.True(row.IsDemandCanceled);Assert.Equal("已取消",row.PurchaseRequisitionStatus);Assert.Equal(0,row.Quantity);
        Assert.Equal(2,row.RequestedQuantity);Assert.Equal(2,row.PurchaseQuantity);Assert.Equal(1,row.ArrivedQuantity);
        Assert.Equal(1,Assert.Single(row.WarehouseMovements).Quantity);Assert.False(row.HasDeliveryDelay);
        Assert.All(row.Details,detail=>Assert.False(detail.IsCanceled));Assert.All(source,item=>Assert.False(item.IsCanceled));
        var mixed=Assert.Single(ProcurementTrackingAggregation.Group([Item(0) with {IsDemandCanceled=true},Item(1)],source));
        Assert.False(mixed.IsDemandCanceled);Assert.Equal(1,mixed.Quantity);Assert.Equal("已核准",mixed.PurchaseRequisitionStatus);
    }
    [Fact]
    public void EveryPurchaseBatchKeepsAllDistinctPublishedFilesForTheMaterial()
    {
        var first = new BomFileReference(Guid.NewGuid(), Guid.NewGuid(), "Drawing2D", "图纸.pdf", 1, 10, new string('A',64), "标准化", DateTimeOffset.UtcNow, "标准物料", "图纸");
        var agreement = first with { Id = Guid.NewGuid(), Kind = "Document", FileName = "技术协议.pdf", VersionNumber = 0 };
        var rows = ProcurementTrackingAggregation.Group([Item(2) with { Files = [first] }, Item(3) with { Files = [first,agreement] }],
            [Pr("1", "PR1", 5), Po("2", "PO1", "1", 2), Po("3", "PO2", "1", 3)]);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => { Assert.Equal(2, row.Files.Count); Assert.Contains(agreement, row.Files); });
        Assert.Equal(5, rows.Sum(row => row.Quantity));
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(10, true)]
    public void DirectStockIssueIsDeemedReceivedOnceAndKeepsOriginalPurchaseQuantities(int quantity, bool complete)
    {
        var issue = MovementRow("71", "DIRECT", quantity);
        var row = Assert.Single(ProcurementTrackingAggregation.Group([Item(10)],
            [Pr("1", "PR1", 10), Po("2", "PO1", "1", 10), issue, issue]));
        Assert.Equal(complete, row.IsFullyReceived);
        Assert.Equal(10, row.PurchaseQuantity);
        Assert.Equal(5, row.ArrivedQuantity);
        Assert.Equal(quantity, row.WarehouseMovements.Single(m => m.Kind == "STOCKIN").Quantity);
        Assert.Equal(quantity, row.WarehouseMovements.Single(m => m.Kind == "ISSUE").Quantity);
        Assert.All(row.WarehouseMovements, m => Assert.Equal(issue.MovementDate, m.Date));
    }

    [Theory]
    [InlineData("RCV", 4, 6)]
    [InlineData("TRANSFER", 10, 0)]
    public void ExistingReceiptsOnlyLeaveAnUncoveredDirectStockBalance(string kind, int received, int deemed)
    {
        var receipt = MovementRow("31", kind, received) with { SourcePoLineId = "2" };
        var source = new[] { Pr("1", "PR1", 10), Po("2", "PO1", "1", 10), receipt, MovementRow("71", "DIRECT", 10) };
        var rows = ProcurementTrackingAggregation.Group([Item(10)], source);
        Assert.True(rows[0].IsFullyReceived);
        Assert.Equal(deemed, rows.SelectMany(r => r.WarehouseMovements).Where(m => m.Kind == "STOCKIN").Sum(m => m.Quantity));
        Assert.Equal(10, rows.SelectMany(r => r.WarehouseMovements).Where(m => m.Kind == "ISSUE").Sum(m => m.Quantity));
        Assert.All(rows, r => Assert.True(r.WarehouseMovements.Count(m => m.Kind is "RCV" or "TRANSFER" or "STOCKIN") <= 1));
    }

    [Fact]
    public void DirectStockWithoutPurchaseKeepsEachDocumentAndDoesNotReuseConsumedReceipts()
    {
        var at = DateTimeOffset.Parse("2026-09-09T08:00:00+08:00");
        var rows = ProcurementTrackingAggregation.Group([Item(10)], [
            MovementRow("31", "TRANSFER", 4) with { MovementDate = at },
            MovementRow("51", "ISSUE", 4) with { MovementDate = at.AddHours(1) },
            MovementRow("71", "DIRECT", 3) with { MovementDate = at.AddHours(2) },
            MovementRow("72", "DIRECT", 3) with { MovementDate = at.AddHours(3), DocumentNumber = "DIRECT2" }]);
        Assert.Equal(3, rows.Count);
        Assert.Equal(6, rows.SelectMany(r => r.WarehouseMovements).Where(m => m.Kind == "STOCKIN").Sum(m => m.Quantity));
        Assert.Equal(10, rows.SelectMany(r => r.WarehouseMovements).Where(m => m.Kind == "ISSUE").Sum(m => m.Quantity));
        Assert.Equal(10, rows.Sum(r => r.Quantity));
    }

    [Fact]
    public void InvalidDirectStockCannotCompleteAnotherOrganizationsOrder()
    {
        var rows = ProcurementTrackingAggregation.Group([Item(10)], [Pr("1", "PR1", 10), Po("2", "PO1", "1", 10),
            MovementRow("71", "DIRECT", 10) with { OrganizationCode = "002" },
            MovementRow("72", "DIRECT", 10) with { IsCanceled = true },
            MovementRow("73", "DIRECT", 10) with { MovementDate = null }]);
        Assert.False(rows[0].IsFullyReceived);
        Assert.Empty(rows[0].WarehouseMovements);
        Assert.Equal(10, rows.SelectMany(r => r.WarehouseMovements).Where(m => m.Kind == "STOCKIN").Sum(m => m.Quantity));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(8, true)]
    public void TransferAndActualReceiptCompleteTheBatchOnlyWhenFullyCovered(int transferred, bool complete)
    {
        var receipt = MovementRow("31", "RCV", 6) with { SourcePoLineId = "2" };
        var transfer = MovementRow("41", "TRANSFER", transferred);
        var rows = ProcurementTrackingAggregation.Group([Item(10)],
            [Pr("1", "PR1", 10), Po("2", "PO1", "1", 10), receipt, transfer, transfer]);
        Assert.Equal(complete, rows[0].IsFullyReceived);
        Assert.Equal(10, rows.Sum(row => row.PurchaseQuantity));
        Assert.Equal(5, rows.Sum(row => row.ArrivedQuantity));
        Assert.Equal(6 + transferred, rows.SelectMany(row => row.WarehouseMovements).Sum(row => row.Quantity));
    }

    [Fact]
    public void TransferIsSharedOnceAcrossAllOutstandingBatchesWithoutAssigningPartialStock()
    {
        var receipt = MovementRow("31", "RCV", 4) with { SourcePoLineId = "2" };
        var transfer = MovementRow("41", "TRANSFER", 5);
        var source = new[] { Pr("1", "PR1", 10), Po("2", "PO1", "1", 6), Po("3", "PO2", "1", 4), receipt, transfer };
        var partial = ProcurementTrackingAggregation.Group([Item(10)], source);
        Assert.All(partial.Where(row => !row.IsWarehouseMovementRow), row => Assert.False(row.IsFullyReceived));
        var full = ProcurementTrackingAggregation.Group([Item(10)], [.. source, transfer with { LineId = "42", MovementQuantity = 1 }]);
        Assert.All(full.Where(row => !row.IsWarehouseMovementRow), row => Assert.True(row.IsFullyReceived));
        Assert.Equal(10, full.SelectMany(row => row.WarehouseMovements).Sum(row => row.Quantity));
        Assert.Equal(10, full.Sum(row => row.PurchaseQuantity));
        Assert.Equal(2, full.SelectMany(row => row.WarehouseMovements).Count(row => row.Kind == "TRANSFER"));
        Assert.Equal(2, full.SelectMany(row => row.WarehouseMovements).Where(row => row.Kind == "TRANSFER").Select(row => row.LineId).Distinct().Count());
    }

    [Fact]
    public void TransfersCannotUseAnotherOrganizationOrCanceledRecordsOrOutboundQuantities()
    {
        var source = new[] { Pr("1", "PR1", 10), Po("2", "PO1", "1", 10),
            MovementRow("41", "TRANSFER", 10) with { OrganizationCode = "002" },
            MovementRow("42", "TRANSFER", 10) with { IsCanceled = true },
            MovementRow("43", "TRANSFER", 10) with { MovementDate = null },
            MovementRow("51", "ISSUE", 10), MovementRow("61", "MISC", 10) };
        Assert.False(ProcurementTrackingAggregation.Group([Item(10)], source)[0].IsFullyReceived);
    }

    [Fact]
    public void ExcessReceiptFromOnePoCannotCompleteADifferentPo()
    {
        var source = new[] { Pr("1", "PR1", 10), Po("2", "PO1", "1", 6), Po("3", "PO2", "1", 4),
            MovementRow("31", "RCV", 10) with { SourcePoLineId = "2" }, MovementRow("41", "TRANSFER", 1) };
        var rows = ProcurementTrackingAggregation.Group([Item(10)], source);
        Assert.True(rows.Single(row => row.PurchaseOrderNumbers.Contains("PO1")).IsFullyReceived);
        Assert.False(rows.Single(row => row.PurchaseOrderNumbers.Contains("PO2")).IsFullyReceived);
    }

    [Fact]
    public void StockTransferAndDirectIssueRequireNoPurchaseAndPreserveTwoOutboundDocuments()
    {
        var transfer = MovementRow("41", "TRANSFER", 10);
        var issue = MovementRow("51", "ISSUE", 6);
        var misc = MovementRow("61", "MISC", 4);
        var rows = ProcurementTrackingAggregation.Group([Item(10)], [transfer, issue, misc, issue]);
        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "TRANSFER", "ISSUE" }, rows[0].WarehouseMovements.Select(row => row.Kind));
        Assert.Equal("MISC", Assert.Single(rows[1].WarehouseMovements).Kind);
        Assert.Equal(10, rows.SelectMany(row => row.WarehouseMovements).Where(row => row.Kind != "TRANSFER").Sum(row => row.Quantity));
        Assert.Equal(10, rows.Sum(row => row.Quantity));
        Assert.All(rows, row => Assert.Equal(0, row.PurchaseQuantity));
        var direct = Assert.Single(ProcurementTrackingAggregation.Group([Item(10)], [issue]));
        Assert.Equal(6, Assert.Single(direct.WarehouseMovements).Quantity);
    }

    private static U9ProcurementSnapshotRow MovementRow(string id, string kind, decimal quantity) => Pr(id, kind + "1", 0) with
    { RecordKind = kind, LineNumber = 10, MovementDate = DateTimeOffset.Parse("2026-09-09T00:00:00+08:00"), MovementQuantity = quantity };

    [Fact]
    public void ReceiptJoinsExactPurchaseLine_WithoutAnExtraMaterialRow()
    {
        var receipt = Pr("31", "RCV1", 0) with { RecordKind = "RCV", SourcePoLineId = "2", MovementDate = DateTimeOffset.UtcNow, MovementQuantity = 10 };
        var rows = ProcurementTrackingAggregation.Group([Item(10)], [Pr("1", "PR1", 10), Po("2", "PO1", "1", 10), receipt, receipt]);
        var row = Assert.Single(rows);
        Assert.Equal("PO1", Assert.Single(row.PurchaseOrderNumbers));
        Assert.Equal("RCV1", Assert.Single(row.WarehouseMovements).DocumentNumber);
        Assert.Equal(10, row.PurchaseQuantity);
        Assert.False(row.IsWarehouseMovementRow);
    }

    [Fact]
    public void MultipleReceiptsExpandOnlyTheirPurchaseBatch_AndDoNotRepeatTotals()
    {
        var receipt = Pr("31", "RCV1", 0) with { RecordKind = "RCV", SourcePoLineId = "2", MovementDate = DateTimeOffset.UtcNow, MovementQuantity = 3 };
        var rows = ProcurementTrackingAggregation.Group([Item(10)], [Pr("1", "PR1", 10),
            Po("2", "PO1", "1", 6), Po("3", "PO2", "1", 4), receipt,
            receipt with { LineId = "32", DocumentNumber = "RCV2", MovementQuantity = 3 }]);
        Assert.Equal(3, rows.Count);
        Assert.Equal(10, rows.Sum(row => row.Quantity));
        Assert.Equal(10, rows.Sum(row => row.RequestedQuantity));
        Assert.Equal(10, rows.Sum(row => row.PurchaseQuantity));
        Assert.Equal(5, rows.Sum(row => row.ArrivedQuantity));
        Assert.Equal(6, rows.SelectMany(row => row.WarehouseMovements).Sum(row => row.Quantity));
        Assert.Empty(rows.Single(row => row.PurchaseOrderNumbers.Contains("PO2")).WarehouseMovements);
        Assert.All(rows.Where(row => row.WarehouseMovements.Count > 0), row => Assert.Contains("PO1", row.PurchaseOrderNumbers));
    }

    [Theory]
    [InlineData(null, "001", "RCV")]
    [InlineData("unknown", "001", "RCV")]
    [InlineData("2", "002", "RCV")]
    [InlineData("2", "002", "ISSUE")]
    [InlineData("2", "002", "MISC")]
    public void MissingOrMismatchedReceiptLinks_AndIssues_RemainSeparate(string? sourcePo, string org, string kind)
    {
        var movement = Pr("31", "MOV1", 0) with { RecordKind = kind, SourcePoLineId = sourcePo, OrganizationCode = org,
            MovementDate = DateTimeOffset.UtcNow, MovementQuantity = 1 };
        var rows = ProcurementTrackingAggregation.Group([Item(10)], [Pr("1", "PR1", 10), Po("2", "PO1", "1", 10), movement]);
        Assert.Equal(2, rows.Count);
        Assert.Empty(rows[0].WarehouseMovements);
        Assert.True(rows[1].IsWarehouseMovementRow);
    }

    [Theory]
    [InlineData("ISSUE")]
    [InlineData("MISC")]
    public void FirstOutboundSharesUniquePurchaseAndReceiptRow(string kind)
    {
        var receipt = Pr("31", "RCV1", 0) with { RecordKind = "RCV", SourcePoLineId = "2",
            MovementDate = DateTimeOffset.UtcNow, MovementQuantity = 10 };
        var issue = receipt with { RecordKind = kind, LineId = "41", DocumentNumber = "OUT1", SourcePoLineId = null };
        var row = Assert.Single(ProcurementTrackingAggregation.Group([Item(10)],
            [Pr("1", "PR1", 10), Po("2", "PO1", "1", 10), receipt, issue, issue]));
        Assert.Equal(2, row.WarehouseMovements.Count);
        Assert.Equal(10, row.WarehouseMovements.Single(m => m.Kind == "RCV").Quantity);
        Assert.Equal(10, row.WarehouseMovements.Single(m => m.Kind == kind).Quantity);
        Assert.Equal(10, row.PurchaseQuantity);
        Assert.False(row.IsWarehouseMovementRow);
    }

    [Fact]
    public void IssueAndMiscRemainTwoOutboundRowsWithoutRepeatingPurchaseTotals()
    {
        var issued = Pr("41", "CRKD1", 0) with { RecordKind = "ISSUE",
            MovementDate = DateTimeOffset.UtcNow, MovementQuantity = 6 };
        var misc = issued with { RecordKind = "MISC", LineId = "51", DocumentNumber = "MIS1",
            MovementDate = issued.MovementDate.Value.AddDays(1), MovementQuantity = 4 };
        var rows = ProcurementTrackingAggregation.Group([Item(10)],
            [Pr("1", "PR1", 10), Po("2", "PO1", "1", 10), issued, misc]);
        Assert.Equal(2, rows.Count);
        Assert.Equal("ISSUE", Assert.Single(rows[0].WarehouseMovements).Kind);
        Assert.Equal("MISC", Assert.Single(rows[1].WarehouseMovements).Kind);
        Assert.Equal(10, rows.Sum(row => row.PurchaseQuantity));
        Assert.Equal(10, rows.Sum(row => row.Quantity));
        Assert.True(rows[1].IsWarehouseMovementRow);
        Assert.Null(rows[1].Quantity);
    }

    [Fact]
    public void WarehouseDocumentsStayOnSeparateRowsWithoutMultiplyingPurchaseQuantities()
    {
        var received = Pr("31", "RCV1", 0) with { RecordKind = "RCV", MovementDate = DateTimeOffset.Parse("2026-09-08T09:30:00+08:00"), MovementQuantity = 3, MovementUnit = "个" };
        var issued = received with { RecordKind = "ISSUE", LineId = "41", DocumentNumber = "CRKD1", MovementQuantity = 2 };
        var misc = received with { RecordKind = "MISC", LineId = "51", DocumentNumber = "Mis1", MovementQuantity = 1, MovementUnit = "盒" };
        var rows = ProcurementTrackingAggregation.Group([Item(10)],
            [Pr("1", "PR1", 10), Po("2", "PO1", "1", 4), Po("3", "PO2", "1", 6),
                received, issued, misc, misc, misc with { LineId = "52", IsCanceled = true }]);
        Assert.Equal(5, rows.Count);
        Assert.Equal(10, rows.Sum(row => row.Quantity));
        Assert.Equal(10, rows.Sum(row => row.RequestedQuantity));
        Assert.Equal(10, rows.Sum(row => row.PurchaseQuantity));
        var movements = rows.Where(row => row.IsWarehouseMovementRow).ToArray();
        Assert.Equal(3, movements.Length);
        Assert.All(movements, row =>
        {
            Assert.Single(row.WarehouseMovements);
            Assert.Null(row.Quantity);
            Assert.Empty(row.PurchaseOrderNumbers);
            Assert.Equal(0, row.PurchaseQuantity);
        });
        Assert.Equal(new[] { "ISSUE", "MISC", "RCV" }, movements.SelectMany(row => row.WarehouseMovements).Select(row => row.Kind).OrderBy(kind => kind));
        Assert.Equal(2, movements.Single(row => row.WarehouseMovements[0].Kind == "ISSUE").WarehouseMovements[0].Quantity);
        Assert.Equal("盒", movements.Single(row => row.WarehouseMovements[0].Kind == "MISC").WarehouseMovements[0].Unit);
    }

    [Theory]
    [InlineData(0, "开立", "开立")]
    [InlineData(1, "核准中", "审核中")]
    [InlineData(2, "已核准", "已核准")]
    [InlineData(3, "自然关闭", "自然关闭")]
    [InlineData(4, "短缺关闭", "短缺关闭")]
    [InlineData(5, "超额关闭", "超额关闭")]
    public void StatusLabelsMatchVerifiedU9NativeEnums(int status, string prStatus, string poStatus)
    {
        var row = Assert.Single(ProcurementTrackingAggregation.Group([Item(10)],
            [Pr("1", "PR1", 10) with { LineStatus = status }, Po("1", "PO1", "1", 10) with { LineStatus = status }]));
        Assert.Equal(prStatus, row.PurchaseRequisitionStatus);
        Assert.Equal(poStatus, row.PurchaseOrderStatus);
        Assert.Equal(prStatus, row.Details.Single(detail => detail.Kind == "请购").LineStatus);
        Assert.Equal(poStatus, row.Details.Single(detail => detail.Kind == "采购").LineStatus);
        Assert.All(row.Details, detail => Assert.Equal(status, detail.RawLineStatus));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(10)]
    public void ArrivalQuantityDoesNotRewriteNativePurchaseStatus(int arrived)
    {
        var row = Assert.Single(ProcurementTrackingAggregation.Group([Item(10)],
            [Pr("1", "PR1", 10), Po("1", "PO1", "1", 10) with { ArrivedQuantity = arrived }]));
        Assert.Equal("已核准", row.PurchaseOrderStatus);
        Assert.Equal(10, row.PurchaseQuantity);
        Assert.Equal(arrived, row.ArrivedQuantity);
    }

    [Fact]
    public void CreationDateComesFromPrAndBuyerFromItsOrderWithoutChangingQuantities()
    {
        var created = DateTimeOffset.Parse("2026-09-08T09:30:00+08:00");
        var pr = Pr("1", "PR1", 10) with { SourceCreatedAt = created, BusinessDate = created.AddDays(-2) };
        var rows = ProcurementTrackingAggregation.Group([Item(10)], [pr,
            Po("1", "PO1", "1", 4) with { BuyerName = "张永珊" },
            Po("2", "PO2", "1", 6) with { BuyerName = "孟丹" }]);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(created, row.PurchaseRequisitionCreatedAt));
        Assert.Equal(new[] { "张永珊", "孟丹" }, rows.Select(row => row.BuyerName));
        Assert.Equal(10, rows.Sum(row => row.RequestedQuantity));
        Assert.Equal(10, rows.Sum(row => row.PurchaseQuantity));
        var missing = Assert.Single(ProcurementTrackingAggregation.Group([Item(1)], [Pr("1", "PR1", 1)]));
        Assert.Null(missing.PurchaseRequisitionCreatedAt);
        Assert.Null(missing.BuyerName);
    }

    [Fact]
    public void UnrequestedMaterialMergesOccurrencesButNotDifferentCodes()
    {
        var rows = ProcurementTrackingAggregation.Group([Item(2), Item(3), Item(1) with { MaterialCode = "B" }], []);
        Assert.Equal(2, rows.Count);
        Assert.Equal(5, rows[0].Quantity);
        Assert.Equal("未请购", rows[0].PurchaseRequisitionStatus);
        Assert.Equal(6, rows.Sum(row => row.Quantity));
    }

    [Fact]
    public void SamePrAndSameStatusMergeDifferentPrsStaySeparate()
    {
        var rows = ProcurementTrackingAggregation.Group([Item(10)],
            [Pr("1", "PR1", 2), Pr("2", "PR1", 3), Pr("3", "PR2", 5)]);
        Assert.Equal(2, rows.Count);
        Assert.Equal(5, rows[0].RequestedQuantity);
        Assert.Equal(5, rows[1].RequestedQuantity);
        Assert.All(rows, row => Assert.Equal(5, row.Quantity));
        Assert.Equal(10, rows.Sum(row => row.Quantity));
    }

    [Fact]
    public void SamePrWithDifferentStatesSplits()
    {
        var rows = ProcurementTrackingAggregation.Group([Item(5)],
            [Pr("1", "PR1", 2), Pr("2", "PR1", 3) with { LineStatus = 1 }]);
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, rows.Select(row => row.PurchaseRequisitionStatus).Distinct().Count());
    }

    [Fact]
    public void MultipleOrdersNeverMultiplyPrOrDemandAndDuplicateSourceIsCountedOnce()
    {
        var po = Po("2", "PO2", "1", 6);
        var rows = ProcurementTrackingAggregation.Group([Item(4), Item(6)],
            [Pr("1", "PR1", 10), Po("1", "PO1", "1", 4), po, po]);
        Assert.Equal(2, rows.Count);
        Assert.Equal(10, rows.Sum(row => row.Quantity));
        Assert.Equal(10, rows.Sum(row => row.RequestedQuantity));
        Assert.Equal(10, rows.Sum(row => row.PurchaseQuantity));
        Assert.Equal(5, rows.Sum(row => row.ArrivedQuantity));
        Assert.Null(rows[1].RequestedQuantity);
    }

    [Fact]
    public void SameOrderAndDateMergeButDifferentDatesOrArrivalStatesSplit()
    {
        var first = Po("1", "PO1", "1", 2);
        var rows = ProcurementTrackingAggregation.Group([Item(8)], [Pr("1", "PR1", 8), first,
            first with { LineId = "2", LineNumber = 2 },
            first with { LineId = "3", DeliveryDate = first.DeliveryDate!.Value.AddDays(1) },
            first with { LineId = "4", ArrivedQuantity = 2 }]);
        Assert.Equal(3, rows.Count);
        Assert.Contains(rows, row => row.PurchaseQuantity == 4);
        Assert.Equal(8, rows.Sum(row => row.PurchaseQuantity));
    }

    [Fact]
    public void CanceledOrdersAndUnlinkedOrdersRemainSeparateAndDoNotStealPr()
    {
        var rows = ProcurementTrackingAggregation.Group([Item(10)], [Pr("1", "PR1", 10),
            Po("1", "PO1", "1", 10) with { IsCanceled = true }, Po("2", "PO2", null, 3)]);
        Assert.Equal(3, rows.Count);
        Assert.Contains(rows, row => row.PurchaseOrderStatus == "已取消" && row.PurchaseQuantity == 0 && row.ArrivedQuantity == 0);
        Assert.Contains(rows, row => row.PurchaseRequisitionStatus == "未关联请购" && row.PurchaseRequisitionNumbers.Count == 0);
        Assert.Equal(3, rows.Sum(row => row.PurchaseQuantity));
        Assert.Equal(10, rows.Sum(row => row.RequestedQuantity));
    }

    [Fact]
    public void ActiveOrderStillCoversDemandAfterItsRequisitionWasCanceled()
    {
        var pr = Pr("1", "PR1", 1) with { IsCanceled = true };
        var po = Po("2", "PO1", "1", 1);
        var row = Assert.Single(ProcurementTrackingAggregation.Group([Item(1)], [pr, po, po]));

        Assert.Equal(1, row.Quantity);
        Assert.Equal("已取消", row.PurchaseRequisitionStatus);
        Assert.Equal("PR1", Assert.Single(row.PurchaseRequisitionNumbers));
        Assert.Equal(0, row.RequestedQuantity);
        Assert.Equal("已核准", row.PurchaseOrderStatus);
        Assert.Equal(1, row.PurchaseQuantity);
        Assert.False(row.HasDeliveryDelay);
    }

    [Fact]
    public void OnlyActiveOrdersOfCanceledRequisitionsCoverTheGapAfterValidRequisitions()
    {
        var canceled = Pr("1", "PR1", 9) with { IsCanceled = true };
        var rows = ProcurementTrackingAggregation.Group([Item(8)], [
            canceled, Po("1", "PO1", "1", 1), Po("2", "PO2", "1", 2),
            Po("3", "PO3", "1", 4) with { IsCanceled = true },
            Pr("2", "PR2", 3), Po("4", "PO4", "2", 1), Po("5", "PO5", "2", 2)
        ]);

        Assert.Equal(2, Assert.Single(rows, row => row.PurchaseRequisitionStatus == "未请购").Quantity);
        Assert.Equal(3, rows.Where(row => row.PurchaseRequisitionStatus == "已取消").Sum(row => row.Quantity));
        Assert.Equal(3, rows.Sum(row => row.RequestedQuantity));
        Assert.Equal(6, rows.Sum(row => row.PurchaseQuantity));
        Assert.Equal(8, rows.Sum(row => row.Quantity));
    }

    [Fact]
    public void SplitOrdersCountOnlyTheirExcessOverTheLinkedRequestAndStayWithinDemand()
    {
        var pr = Pr("1", "PR1", 1);
        var first = Po("1", "PO1", "1", 1);
        var second = Po("2", "PO2", "1", 1);
        var rows = ProcurementTrackingAggregation.Group([Item(3)], [pr, first, second, second]);
        Assert.Equal(1, Assert.Single(rows, row => row.PurchaseRequisitionStatus == "未请购").Quantity);
        Assert.Equal(2, rows.Sum(row => row.PurchaseQuantity));
        Assert.Equal(1, rows.Sum(row => row.RequestedQuantity));
        Assert.Equal(3, rows.Sum(row => row.Quantity));

        var covered = ProcurementTrackingAggregation.Group([Item(1)], [pr, second, first]);
        Assert.Equal(1, covered.Sum(row => row.Quantity));
        Assert.DoesNotContain(covered, row => row.PurchaseRequisitionStatus == "未请购");
    }

    [Fact]
    public void MatchingLineIdsInOtherOrganizationsNeverConsumeAnActiveRequest()
    {
        var pr = Pr("1", "PR1", 2);
        var other = pr with { OrganizationCode = "002", IsCanceled = true };
        var po = Po("1", "PO1", "1", 1) with { OrganizationCode = "002" };
        var rows = ProcurementTrackingAggregation.Group([Item(3)], [pr, other, po]);
        Assert.Equal(1, Assert.Single(rows, row => row.PurchaseRequisitionStatus == "已取消").Quantity);
        Assert.Equal(2, Assert.Single(rows, row => row.PurchaseRequisitionStatus == "已核准").Quantity);
        Assert.DoesNotContain(rows, row => row.PurchaseRequisitionStatus == "未请购");
    }

    [Fact]
    public void CanceledRequisitionAloneDoesNotConsumeTheUnrequestedBalance()
    {
        var canceled = Pr("1", "PR1", 1) with { IsCanceled = true };
        var rows = ProcurementTrackingAggregation.Group([Item(1)], [canceled]);
        Assert.Null(Assert.Single(rows, row => row.PurchaseRequisitionStatus == "已取消").Quantity);
        Assert.Equal(1, Assert.Single(rows, row => row.PurchaseRequisitionStatus == "未请购").Quantity);
    }

    [Fact]
    public void PartialOrderRetainsUnpurchasedPrAndAnyLateLineWarnsEvenWhenMaxDatesMaskIt()
    {
        var pr = Pr("1", "PR1", 6);
        var rows = ProcurementTrackingAggregation.Group([Item(12)], [pr,
            Pr("2", "PR1", 6) with { DeliveryDate = pr.DeliveryDate!.Value.AddDays(10) },
            Po("1", "PO1", "1", 4), Po("2", "PO1", "2", 6)]);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, row => row.PurchaseOrderStatus == "未采购");
        Assert.True(rows.Single(row => row.PurchaseOrderNumbers.Count > 0).HasDeliveryDelay);
        Assert.Equal(12, rows.Sum(row => row.RequestedQuantity));
    }

    [Fact]
    public void ImpactStage_PrefersAssemblyThenCommissioningWhenMaterialRowsMerge()
    {
        var rows = ProcurementTrackingAggregation.Group([
            Item(1) with { ImpactStage = ProjectPlanStage.Commissioning },
            Item(2) with { ImpactStage = ProjectPlanStage.Assembly }
        ], []);

        Assert.Equal(ProjectPlanStage.Assembly, Assert.Single(rows).ImpactStage);
    }

    [Fact]
    public void AddedDemandKeepsOnlyPreviouslyRequisitionedQuantityApproved()
    {
        var pr = Pr("1", "PR1", 1);
        var rows = ProcurementTrackingAggregation.Group([Item(4)], [pr, pr]);
        var approved = Assert.Single(rows, row => row.PurchaseRequisitionStatus == "已核准");
        Assert.Equal(1, approved.Quantity);
        var pending = Assert.Single(rows, row => row.PurchaseRequisitionStatus == "未请购");
        Assert.Equal(3, pending.Quantity);
        Assert.Empty(pending.PurchaseRequisitionNumbers);
        Assert.Null(pending.PurchaseRequisitionCreatedAt);
        Assert.Equal(0, pending.RequestedQuantity);
        Assert.Equal(4, rows.Sum(row => row.Quantity));
    }

    private static ProjectProcurementTrackingItem Item(decimal quantity) => new(1, "P1", "P1-1", "A", "平垫", "M4", null, "国优",
        quantity, "标准件", "R1", [], "未请购", null, [], "未采购", 0, 0, null, null, null, 0, 0, []);
    private static U9ProcurementSnapshotRow Pr(string id, string number, decimal quantity) => new(Guid.Empty, "001", "PR", id, null,
        number, int.Parse(id), 2, false, null, "A", "平垫", "M4", "国优", "P1", null, "P1-1", quantity, quantity,
        0, 0, null, DateTimeOffset.Parse("2026-09-10T00:00:00+08:00"), null, DateTimeOffset.UtcNow);
    private static U9ProcurementSnapshotRow Po(string id, string number, string? prId, decimal quantity) => Pr(id, number, 0) with
    { RecordKind = "PO", SourcePrLineId = prId, PurchaseQuantity = quantity, ArrivedQuantity = quantity / 2,
        DeliveryDate = DateTimeOffset.Parse("2026-09-12T00:00:00+08:00") };
}
