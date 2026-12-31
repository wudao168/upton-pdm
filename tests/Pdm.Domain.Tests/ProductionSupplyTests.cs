using System.Diagnostics;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProductionSupplyTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = SupplyRules.Day(Now);
    private static ProductionLot External() => new(Guid.NewGuid(), Guid.NewGuid(), "External", 10, "甲厂", null,
        Today.AddDays(3), null, null, 0) { SupplierId = Guid.NewGuid() };

    [Fact]
    public void MigrationOnlyGrantsTwoNewOperationsOnce()
    {
        var settings = new AuthorizationSettings(1, [], [], [], Now);
        var roles = new[] { nameof(UserRole.Administrator), "supply" }.Select(code =>
            new AuthorizationTemplate(code, code, "测试", [new(PermissionCodes.ProjectView, ["company"])]) { RoleCode = code }).ToArray();
        var upgraded = AuthorizationMigration.EnableSupplyFollowDefaults(settings with { Templates = roles });
        Assert.Equal(3, upgraded.Templates[0].Grants.Count);
        Assert.Single(upgraded.Templates[1].Grants);
        var revoked = upgraded with { Templates = roles };
        Assert.Same(revoked, AuthorizationMigration.EnableSupplyFollowDefaults(revoked));
        Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(ProductionCenterPermissions.SupplyFollow));
    }

    [Fact]
    public void NodeEvidenceAndOriginalPromiseSurviveChangesButDoNotFollowReassignment()
    {
        var lot = External();
        var plan = new SupplyCommand(Guid.NewGuid(), lot.Id, 1, "Plan", Category: "钣金",
            Nodes: [new("备料", Today, Today), new("检验", Today.AddDays(2))]);
        var planned = SupplyRules.Apply(lot, plan, "actor", Now);
        Assert.Throws<PdmRuleException>(() => SupplyRules.Apply(planned, plan with {
            RequestId = Guid.NewGuid(), Nodes = [new("检验", Today)] }, "actor", Now));
        var moved = SupplyRules.RecordAllocation(planned, planned with { PromisedOn = Today.AddDays(5) },
            Guid.NewGuid(), "actor", Now, "协商");
        Assert.Equal(lot.PromisedOn, moved.Supply!.Original);
        Assert.Equal(2, moved.Supply.Entries.Length);
        var other = SupplyRules.RecordAllocation(moved, moved with { SupplierId = Guid.NewGuid(), Supplier = "乙厂" },
            Guid.NewGuid(), "actor", Now, null);
        Assert.Null(other.Supply);
        Assert.Equal(moved.Supply, Assert.Single(other.SupplyArchives).Log);
        Assert.False(SupplyRules.NonStandard(ReleaseScope.Nameplate));
        Assert.False(SupplyRules.NonStandard(ReleaseScope.LegacyCombined));
        Assert.True(SupplyRules.NonStandard(ReleaseScope.NonStandardLongLead));
        Assert.True(SupplyRules.NonStandard(ReleaseScope.NonStandardSupplement));
    }

    [Theory]
    [InlineData(-1, "已延期")]
    [InlineData(0, "今日到期")]
    [InlineData(3, "3天内到期")]
    [InlineData(4, "7天内到期")]
    [InlineData(7, "7天内到期")]
    [InlineData(8, "正常")]
    public void Boundaries(int days, string expected) =>
        Assert.Equal(expected, SupplyRules.Alert(Today.AddDays(days), Today));

    private sealed class ReportClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task DeliveryOverviewCountsReceiptOnlyOnceAndKeepsHeldLotsOutsideRiskTotals()
    {
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        TenantContext.Set(new(Guid.NewGuid(), company, company, "admin", "Administrator", false,
            new HashSet<string> { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProductionCenterPermissions.SupplyView }));
        try
        {
            var clock = new ReportClock();
            var repository = BusinessTestRepository.Create(clock);
            var store = new InMemoryProductionTrackingStore();
            var service = new ProductionTrackingService(repository, store, clock, new ProductionDrawingService(repository));
            var project = await repository.CreateProjectAsync(new("OVERVIEW", "外协交付验证", "admin", "vault", "release"), "admin", default);
            var lines = Enumerable.Range(1, 5).Select(i => new ProductionLine(Guid.NewGuid(), $"M{i}", [], $"D{i}",
                "测试支架", "B", "件", 10, i == 3 ? "Urgent" : "Normal", Today, null, null, null, null)).ToArray();
            var received = External() with { LineId = lines[0].Id, PromisedOn = Today.AddDays(1),
                Supply = new(Today.AddDays(-2), "机加工", [], []) };
            var overdue = External() with { LineId = lines[1].Id, PromisedOn = Today.AddDays(-2),
                Supply = new(Today.AddDays(-2), "机加工", [],
                    [new(Guid.NewGuid(), "Issue", "admin", Now, "缺料待补") { IssueType = "材料问题" }]) };
            var cycleId = Guid.NewGuid();
            var rework = External() with { LineId = lines[2].Id, PromisedOn = Today.AddDays(4),
                Supply = new(Today.AddDays(4), "机加工", [],
                    [new(Guid.NewGuid(), "ReworkPromise", "admin", Now, "重新交货", After: Today.AddDays(-1), ReworkId: cycleId)]) };
            var missing = External() with { LineId = lines[3].Id, PromisedOn = null };
            var paused = External() with { LineId = lines[4].Id, PromisedOn = Today.AddDays(-5), Paused = true };
            static ProductionMovement Move(ProductionLot lot, string kind, decimal qty, DateTimeOffset at) =>
                new(Guid.NewGuid(), Guid.NewGuid(), lot.Id, kind, qty, "admin", at);
            ProductionMovement[] moves =
            [
                Move(received, "ExternalDelivered", 10, Now.AddDays(-3)),
                Move(received, "QualityReceived", 4, Now.AddDays(-1)),
                Move(received, "QualityReceived", 6, Now),
                Move(received, "Pass", 10, Now.AddMinutes(1)) with { Disposition = "ConcessionAccepted" },
                Move(rework, "ExternalDelivered", 10, Now.AddDays(-3)),
                Move(rework, "QualityReceived", 10, Now.AddDays(-2)),
                Move(rework, "Rework", 10, Now.AddDays(-1)) with { Id = cycleId }
            ];
            var state = new ProductionTrackingState(Guid.NewGuid(), project.Id, company, project.Code, project.Name,
                "RP-OVERVIEW", ReleaseScope.NonStandardWithDrawing, Now.AddDays(-7), lines,
                [received, overdue, rework, missing, paused], moves, "admin", Now.AddDays(-6));
            await store.CreateAsync(state, default);
            var summary = Assert.Single(await service.SupplySummaryAsync(null, "admin", UserRole.Administrator, default));
            var overview = Assert.IsType<SupplyDeliveryOverview>(summary.Overview);
            Assert.Equal(4, overview.Counts.Batches);
            Assert.Equal(1, overview.Counts.Completed);
            Assert.Equal(2, overview.Counts.Overdue);
            Assert.Equal(1, overview.Counts.Unconfirmed);
            Assert.Equal(1, overview.Counts.UrgentOpen);
            Assert.Equal(1, summary.Held);
            Assert.Equal(1, summary.Ready);
            Assert.Equal(new SupplyOnTimeRate(1, 2), overview.OriginalOnTime);
            Assert.Equal(new SupplyOnTimeRate(2, 2), overview.LatestOnTime);
            Assert.Equal(new[] { overdue.Id, rework.Id, missing.Id }.Order(),
                overview.Bottlenecks.Select(row => row.LotId).Order());
            Assert.Equal(1, overview.Bottlenecks.Single(row => row.LotId == rework.Id).DelayDays);
            Assert.Contains(overview.DelayCategories, item => item.Category == "材料问题" && item.Count == 1);
            Assert.Equal(2, Assert.Single(overview.Suppliers).Overdue);
            Assert.Equal(new SupplyReleaseMonth(new DateOnly(2026, 12, 1), true, true), Assert.Single(overview.ReleaseMonths));

            var monthly = Assert.Single(await service.SupplySummaryAsync(Today, "admin", UserRole.Administrator, default));
            Assert.Null(monthly.Overview);
            Assert.Equal(20m, Assert.Single(monthly.Totals).Received);
        }
        finally { TenantContext.Clear(); }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(100)]
    public async Task CompareExistingTrackingAndBoardAcrossAuthorizedProjects(int perProject)
    {
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        TenantContext.Set(new(Guid.NewGuid(), company, company, "admin", "Administrator", false,
            new HashSet<string> { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProductionCenterPermissions.SupplyView }));
        try
        {
            var repo = BusinessTestRepository.Create(TimeProvider.System);
            var store = new InMemoryProductionTrackingStore();
            var service = new ProductionTrackingService(repo, store, TimeProvider.System, new ProductionDrawingService(repo));
            var projects = new List<Guid>();
            long bytes = 0;
            for (var j = 0; j < 12; j++)
            {
                var project = await repo.CreateProjectAsync(new("GYL-" + j, "演示项目", "admin", "vault", "release"), "admin", default);
                projects.Add(project.Id);
                var lines = Enumerable.Range(0,perProject).Select(k => new ProductionLine(Guid.NewGuid(), "K" + k, [],
                    "D" + k, "支架", "B", "件", 10, "Normal", Today, null, null, null, null)).ToArray();
                var lots = lines.Select(l => External() with { LineId = l.Id }).ToArray();
                var state = new ProductionTrackingState(Guid.NewGuid(), project.Id, company, project.Code, project.Name,
                    "RP", ReleaseScope.NonStandardWithDrawing, Now, lines, lots, [], "admin", Now);
                bytes += JsonSerializer.SerializeToUtf8Bytes(state).Length;
                await store.CreateAsync(state, default);
            }
            for (var pass = 0; pass < 4; pass++)
            {
                var sw = Stopwatch.StartNew();
                foreach (var id in projects)
                    foreach (var r in await store.ListProjectAsync(id, default)) _ = ProductionTrackingRules.ExternalProduction(r.State);
                var old = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                var board = await service.SupplyAsync(new(), "admin", UserRole.Administrator, default);
                var elapsed = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                var summary = await service.SupplySummaryAsync(null, "admin", UserRole.Administrator, default);
                var summaryMs = sw.Elapsed.TotalMilliseconds;
                Assert.Equal(12, summary.Length);
                Assert.Equal(12 * perProject, summary.Sum(p => p.Drawings));
                output.WriteLine($"summaryMs={summaryMs:F1} pass={pass} bytes={bytes} projects={projects.Count} lots={board.Total} baselineMs={old:F1} boardMs={elapsed:F1} pageBytes={JsonSerializer.SerializeToUtf8Bytes(board).Length}");
                Assert.Equal(12 * perProject, board.Total);
                Assert.Equal(30, board.Rows.Length);
            }
        }
        finally { TenantContext.Clear(); }
    }
}
