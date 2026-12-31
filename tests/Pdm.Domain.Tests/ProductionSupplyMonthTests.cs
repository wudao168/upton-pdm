using System.Diagnostics;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProductionSupplyMonthTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2027, 1, 5, 2, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset At = new(2026, 12, 31, 1, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Due = new(2026, 10, 22);
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private static ProductionMovement Move(ProductionLot lot, string kind, int quantity, DateTimeOffset? at = null,
        string? source = null) => new(Guid.NewGuid(), Guid.NewGuid(), lot.Id, kind, quantity, "admin", at ?? At) { SourceKind = source };

    private static async Task Scenario(Func<ProductionTrackingService, ProductionTrackingState, InMemoryProductionTrackingStore, Task> run)
    {
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        TenantContext.Set(new(Guid.NewGuid(), company, company, "admin", "Administrator", false,
            new HashSet<string> { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProductionCenterPermissions.SupplyView,
                ProductionCenterPermissions.ExternalView }));
        try
        {
            var clock = new Clock();
            var repository = BusinessTestRepository.Create(clock);
            var store = new InMemoryProductionTrackingStore();
            var service = new ProductionTrackingService(repository, store, clock, new ProductionDrawingService(repository));
            var project = await repository.CreateProjectAsync(new("MONTH", "月度看板", "admin", "vault", "release"), "admin", default);
            var line = new ProductionLine(Guid.NewGuid(), "M", [], "M-01", "连接件", "A", "件", 4, "Urgent", Due, null, null, null, null);
            var lot = new ProductionLot(Guid.NewGuid(), line.Id, "External", 4, "同名供应商", null, Due, null, null, 0);
            var assigned = Move(lot, "Assigned", 4, At.AddDays(-70));
            var state = new ProductionTrackingState(Guid.NewGuid(), project.Id, company, project.Code, project.Name,
                "RP-TEST", ReleaseScope.NonStandardSupplement, At.AddDays(-72), [line], [lot], [assigned], "admin", At.AddDays(-71));
            await run(service, state, store);
        }
        finally { TenantContext.Clear(); }
    }

    private static Task<SupplyMonthReport> Read(ProductionTrackingService service, int month = 12, string? metric = null,
        string? search = null, int page = 1) => service.SupplyMonthAsync(new(new(month == 1 ? 2027 : 2026, month, 1),
            Metric: metric, Search: search, Page: page), "admin", UserRole.Administrator, default);

    [Fact]
    public Task PartialReceiptAndTwoRoundsStayWithOriginalLot() => Scenario(async (service, state, store) =>
    {
        var lot = state.Lots[0];
        var first = Move(lot, "Rework", 3);
        var second = Move(lot, "Rework", 1, source: "ReworkReceived");
        var moves = new List<ProductionMovement>(state.Movements) { Move(lot, "ExternalDelivered", 4),
            Move(lot, "QualityReceived", 4), Move(lot, "Pass", 1), first };
        foreach (var qty in new[] { 1, 2, 1 })
        {
            moves.Add(Move(lot, "ReworkDelivered", qty));
            moves.Add(Move(lot, "ReworkReceived", qty));
            moves.Add(Move(lot, "Pass", 1, source: "ReworkReceived"));
            if (qty == 2) moves.Add(second);
        }
        var entries = new[] { first, second }.SelectMany((move, i) => new[] {
            new SupplyEntry(Guid.NewGuid(), "ReworkPromise", "admin", At, "补交", After: new(2027, 1, i + 1), ReworkId: move.Id),
            new SupplyEntry(Guid.NewGuid(), "ReworkContact", "admin", At, "跟进", ReworkId: move.Id)
        }).ToArray();
        await store.CreateAsync(state with { Lots = [lot with { Supply = new(Due, "机加工", [], entries) }], Movements = moves }, default);
        var october = (await Read(service, 10)).Summary!.Total.Counts;
        Assert.Equal(1, october["projects"]);
        Assert.Equal(1, october["due"]);
        Assert.Equal(1, october["overdue"]);
        Assert.Equal(1, (await Read(service, 11)).Summary!.Total.Counts["overdue"]);
        var dec = (await Read(service)).Summary!;
        var c = dec.Total.Counts;
        Assert.Equal(1, c["full"]);
        Assert.Equal(70, c["delayDays"]);
        Assert.Equal(1, c["originalSample"]);
        Assert.False(c.ContainsKey("overdue"));
        Assert.Equal(2, c["rounds"]);
        Assert.Equal(2, c["contacts"]);
        Assert.Equal(6, c["judged"]);
        Assert.Equal(2, c["problems"]);
        var q = dec.Total.Units["件"];
        foreach (var key in new[] { "delivered", "received", "redelivered", "rereceived", "pass", "inspected", "reinspected" })
            Assert.Equal(4, q[key]);
        Assert.Equal(1, q["firstPass"]);
        Assert.Equal(3, q["firstRework"]);
        Assert.Equal(1, q["rejectedAgain"]);
        Assert.Equal(3, q["repass"]);
        Assert.Equal("unlinked", Assert.Single(dec.Suppliers).Key);
        Assert.Equal(12, dec.Trend.Length);
        Assert.Equal(1, dec.Trend.Last().Counts["deliveredBatches"]);
        Assert.Empty((await Read(service, 1)).Summary!.Total.Counts);
        var returns = (await Read(service, metric: "redelivered", search: lot.Id.ToString()[..8])).Details!;
        Assert.Equal(new[] { 1, 1, 2 }, returns.Rows.Select(r => r.Movement!.Round!.Value));
        Assert.All(returns.Rows, r => Assert.Equal(lot.Id, r.LotId));
        var again = Assert.Single((await Read(service, metric: "rejectedAgain")).Details!.Rows);
        Assert.Equal(first.Id, again.Movement!.RoundId);
        Assert.Equal(second.Id, again.Movement.Id);
        Assert.Equal(6, (await Read(service, metric: "judged")).Details!.Total);
        Assert.Equal(1, (await store.FindAsync(state.ReleasePackageId, default))!.RowVersion);
    });

    [Fact]
    public Task HistoricalCutoffExcludesFutureMovesAndSeparatesWaitingReturnsAndUnknown() => Scenario(async (service, state, store) =>
    {
        var lot = state.Lots[0];
        var jan = new DateTimeOffset(2026, 12, 31, 16, 0, 0, TimeSpan.Zero);
        var waiting = lot with { Id = Guid.NewGuid(), PromisedOn = new(2027, 1, 20),
            Supply = new(Due, "", [], [new(Guid.NewGuid(), "Promise", "admin", jan, "延后", Before: Due, After: new(2027, 1, 20))]) };
        var reassigned = lot with { Id = Guid.NewGuid() };
        var self = lot with { Id = Guid.NewGuid(), Route = "Self" };
        var returned = Move(lot, "Rework", 1) with { Disposition = "SupplierReturned" };
        var log = new SupplyLog(Due, "机加工", [], [new(Guid.NewGuid(), "ReworkPromise", "admin", At, "退货",
            After: new(2026, 12, 30), ReworkId: returned.Id)]);
        await store.CreateAsync(state with { Lots = [lot with { Supply = log }, waiting, reassigned, self], Movements = [
            ..state.Movements, Move(waiting, "Assigned", 4), Move(reassigned, "Assigned", 4), Move(self, "Pass", 400),
            Move(reassigned, "AllocationChanged", 4, jan) with { ResetsFlow = true }, Move(waiting, "ExternalDelivered", 4),
            Move(waiting, "QualityReceived", 4, jan), Move(lot, "ExternalDelivered", 4), Move(lot, "QualityReceived", 4),
            Move(lot, "Pass", 2) with { Disposition = "ConcessionAccepted" }, returned, Move(lot, "Scrap", 1),
            Move(lot, "ReworkDelivered", 1, jan), Move(lot, "ReworkReceived", 1, jan)] }, default);
        var dec = (await Read(service)).Summary!.Total;
        Assert.Equal(1, dec.Counts["review"]);
        Assert.Equal(1, dec.Counts["overdue"]);
        Assert.Equal(1, dec.Counts["reworkOverdue"]);
        Assert.Equal(1, dec.Counts["awaitingReceipt"]);
        Assert.Equal(3, dec.Counts["problems"]);
        Assert.Equal(2, dec.Units["件"]["conceded"]);
        Assert.Equal(1, dec.Units["件"]["returned"]);
        Assert.Equal(1, dec.Units["件"]["scrap"]);
        Assert.False(dec.Units["件"].ContainsKey("firstPass"));
        Assert.Equal(Due, Assert.Single((await Read(service, metric: "awaitingReceipt")).Details!.Rows).Promise);
        var next = (await Read(service, 1)).Summary!.Total;
        Assert.Equal(1, next.Units["件"]["redelivered"]);
        Assert.Equal(1, next.Units["件"]["rereceived"]);
        Assert.Equal(1, next.Counts["latestOnTime"]);
    });

    [Theory]
    [InlineData(88)]
    [InlineData(1200)]
    public Task CompareMonthlyReportsAndPaging(int count) => Scenario(async (service, state, store) =>
    {
        var lots = Enumerable.Range(0, count).Select(_ => state.Lots[0] with { Id = Guid.NewGuid() }).ToArray();
        var sample = state with { Lots = lots, Movements = lots.SelectMany(l => new[] { Move(l, "Assigned", 4),
            Move(l, "ExternalDelivered", 4), Move(l, "QualityReceived", 4), Move(l, "Pass", 4) }).ToArray() };
        await store.CreateAsync(sample, default);
        var sw = Stopwatch.StartNew();
        for (var run = 0; run < 3; run++)
        {
            sw.Restart();
            var old = await service.SupplySummaryAsync(new(2026, 12, 1), "admin", UserRole.Administrator, default);
            var oldTime = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            var report = await Read(service);
            var time = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            var details = (await Read(service, metric: "pass", page: 2)).Details!;
            var detail = sw.Elapsed.TotalMilliseconds;
            Assert.Equal(count, report.Summary!.Total.Counts["full"]);
            Assert.Equal(count, details.Total);
            Assert.Equal(30, details.Rows.Length);
            Assert.Single(old);
            output.WriteLine($"lots={count}, run={run}, old={oldTime:F2}ms, monthly={time:F2}ms, detail={detail:F2}ms, bytes={JsonSerializer.SerializeToUtf8Bytes(sample).Length}/{JsonSerializer.SerializeToUtf8Bytes(report).Length}/{JsonSerializer.SerializeToUtf8Bytes(details).Length}");
        }
    });
}
