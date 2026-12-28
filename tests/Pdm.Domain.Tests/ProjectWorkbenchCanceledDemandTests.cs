using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Tests;

public sealed class ProjectWorkbenchCanceledDemandTests
{
    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.Electrical)]
    public async Task CanceledDemandKeepsHistoryButOnlyActiveSplitOrdersAffectWorkbench(BomKind kind)
    {
        var clock = TimeProvider.System;
        var now = clock.GetUtcNow();
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(clock);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        var planning = new InMemoryProjectPlanningRepository();
        var materials = new InMemoryMaterialRepository(clock);
        var snapshot = new InMemoryU9ProcurementRepository();
        var tracking = new U9ProcurementService(snapshot, materials, repository, planning, null!, null!, null!, clock);
        var workbench = new ProjectWorkbenchService(repository, planning,
            new ProjectBudgetService(repository, new InMemoryProjectBudgetRepository(), snapshot, clock, materials),
            tracking, new InMemoryValidationPlanRepository(), new InMemoryQualityInspectionRepository(),
            new InMemoryProjectWorkbenchRiskRepository(), clock);

        BomItem Item(int sequence, string code) =>
            new(Guid.NewGuid(), project.Id, kind, sequence, code, code, 2, "001", null, null, "A", true);
        var partial = Item(1, "PARTIAL");
        var pending = Item(2, "PENDING");
        var split = Item(3, "SPLIT");
        async Task Publish(string number, DateTimeOffset at, BomItem[] items, Guid[] removed)
        {
            await repository.CreateReleasePackageAsync(new(Guid.NewGuid(), project.Id, number,
                ReleasePackageState.Published, null, "", "", [], at.AddMinutes(-1), at, null)
            {
                Scope = kind == BomKind.Standard ? ReleaseScope.StandardSupplement : ReleaseScope.ElectricalSupplement,
                StandardBomSnapshot = kind == BomKind.Standard ? items : [],
                ElectricalBomSnapshot = kind == BomKind.Electrical ? items : [],
                ConfirmedRemovedBomItemIds = removed
            }, default);
        }
        async Task<WorkbenchProcurement> Summary()
        {
            var view = await workbench.GetAsync("procurement", "admin", UserRole.Administrator, default, "company");
            return Assert.IsType<WorkbenchProcurement>(Assert.Single(view.Projects).Procurement);
        }

        U9ProcurementSourceRow Request(BomItem item) =>
            new("001", "PR", item.DrawingNumber, null, "PR-" + item.DrawingNumber, 1, 2, false, now,
                item.DrawingNumber, item.Name, null, null, project.Code, null, null, 2, 2, 0, 0, null, now, null);
        U9ProcurementSourceRow Order(BomItem item, string id, int quantity, int arrived) =>
            new("001", "PO", id, item.DrawingNumber, id, 1, 2, false, now, item.DrawingNumber, item.Name,
                null, null, project.Code, null, null, 0, 0, quantity, arrived, null, now.AddDays(1), null);
        U9ProcurementSourceRow Receipt(BomItem item, string orderId) => Request(item) with
        {
            RecordKind = "RCV", LineId = "RCV-" + orderId, DocumentNumber = "RCV-" + orderId,
            LineStatus = 4, SourcePoLineId = orderId, MovementDate = now, MovementQuantity = 1,
            RequestedQuantity = 0, ApprovedQuantity = 0
        };
        await snapshot.ReplaceSnapshotAsync(Guid.NewGuid(), [
            Request(partial), Order(partial, "PO-PARTIAL", 2, 1), Receipt(partial, "PO-PARTIAL"),
            Request(pending),
            Request(split), Order(split, "PO-A", 1, 1), Receipt(split, "PO-A"), Order(split, "PO-B", 1, 0)
        ], now, default);
        await Publish("RP-1", now.AddMinutes(-4), [partial, pending, split], []);
        var before = await Summary();
        Assert.Equal((3, 1, 2), (before.Missing, before.PendingOrder, before.Delayed));

        await Publish("RP-2", now.AddMinutes(-2), [split], [partial.Id, pending.Id]);
        var rows = (await tracking.ListProjectAsync(project.Id, "admin", UserRole.Administrator, default)).Items;
        var history = Assert.Single(rows, row => row.MaterialCode == partial.DrawingNumber);
        Assert.True(history.IsDemandCanceled);
        Assert.False(history.IsFullyReceived);
        Assert.Contains("PO-PARTIAL", history.PurchaseOrderNumbers);
        Assert.True(Assert.Single(rows, row => row.MaterialCode == pending.DrawingNumber).IsDemandCanceled);
        var continuation = Assert.Single(rows, row => row.PurchaseOrderNumbers.Contains("PO-B"));
        Assert.Null(continuation.Quantity);
        Assert.True(continuation.HasDeliveryDelay);
        var after = await Summary();
        Assert.Equal((1, 0, 1), (after.Missing, after.PendingOrder, after.Delayed));

        // C 已全额退回，A 的补发还待核实。切换首行不能让 C 再次占用需求。
        foreach (var number in new[] { "AAA-C", "ZZZ-C" })
        {
            var run = Guid.NewGuid();
            U9ProcurementSourceRow Reversal(string id) => Receipt(split, id) with
            {
                LineId = "REV-" + id, DocumentNumber = "REV-" + id, MovementQuantity = -1
            };
            await snapshot.ReplaceSnapshotAsync(run, [
                Request(split),
                Order(split, "PO-A", 1, 1), Receipt(split, "PO-A"), Reversal("PO-A"),
                Receipt(split, "PO-A") with { LineId = "RCV-A2", DocumentNumber = "RCV-A2" },
                Order(split, "PO-B", 1, 1), Receipt(split, "PO-B"),
                Order(split, "PO-C", 1, 0) with { DocumentNumber = number }, Receipt(split, "PO-C"), Reversal("PO-C")
            ], now, default);
            var current = await tracking.ListProjectAsync(project.Id, "admin", UserRole.Administrator, default);
            var c = current.Items.SelectMany(r => r.ReturnLines).Single(l => l.PoLineId == "PO-C");
            Assert.True(await snapshot.SaveReturnReviewAsync(new(Guid.NewGuid(), project.Id, "001", split.DrawingNumber,
                "PO-C", c.EvidenceKey, "Refund", 1, 0, "第二次补购已退款", "admin", now), c.ReviewId, run, default));
            var updated = await tracking.ListProjectAsync(project.Id, "admin", UserRole.Administrator, default);
            var lead = Assert.Single(updated.Items, r => r.ReturnReviewRequired);
            Assert.Equal(number == "AAA-C", lead.PurchaseOrderNumbers.Contains(number));
            var reviewed = await Summary();
            Assert.Equal((1, 0, 1), (reviewed.Missing, reviewed.PendingOrder, reviewed.Delayed));
        }

        await Publish("RP-3", now, [], [split.Id]);
        var allCanceled = await Summary();
        Assert.Equal((0, 0, 0), (allCanceled.Missing, allCanceled.PendingOrder, allCanceled.Delayed));
    }
}
