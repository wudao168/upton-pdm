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
