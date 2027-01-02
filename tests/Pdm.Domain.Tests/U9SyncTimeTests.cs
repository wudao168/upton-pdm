using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Domain.Tests;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Tests;

public sealed class U9SyncTimeTests
{
    [Fact]
    public void FailureRetriesInSameCycleThenReturnsToRegularSchedule()
    {
        var now = DateTimeOffset.Parse("2027-01-01T00:00:00Z");
        var regular = now.AddDays(7);
        var policy = new U9SyncTimingPolicy { RetryMinutes = 12, MaximumRetries = 2 };
        var attempt = new U9SyncAttempt(Guid.NewGuid(), new("purchase-analysis", Guid.NewGuid()), now,
            now.AddMinutes(5), "Failed", true, 0, now, null, []);
        var retry = U9SyncDue.Plan(attempt, null, now.AddMinutes(5), policy, _ => regular);
        Assert.Equal(now.AddMinutes(17), retry?.At);
        Assert.Equal(1, retry?.RetryNumber);
        Assert.Equal(attempt.Id, retry?.PriorAttemptId);
        Assert.Equal(now, retry?.ScheduledAt);
        var fastRegular = U9SyncDue.Plan(attempt, null, now.AddMinutes(5), policy, _ => now.AddMinutes(6));
        Assert.Equal(now.AddMinutes(17), fastRegular?.At);
        var exhausted = U9SyncDue.Plan(attempt with { RetryNumber = 2 }, null, now, policy, _ => regular);
        Assert.Equal(regular, exhausted?.At);
        Assert.Equal(0, exhausted?.RetryNumber);
        Assert.Null(U9SyncDue.Plan(attempt, null, now, policy with { Schedule = new("Manual") }, _ => regular));
        Assert.Equal(regular, U9SyncDue.Plan(attempt with { Status = "Succeeded" }, null, now, policy, _ => regular)?.At);
    }

    [Fact]
    public void ScheduleUsesBeijingCalendarAndSupportsShortMonths()
    {
        var now = DateTimeOffset.Parse("2027-01-04T10:00:00+08:00");
        var weekly = new U9SyncSchedule("Weekly", 1, At: new(3, 0));
        Assert.Equal(DateTimeOffset.Parse("2027-01-10T03:00:00+08:00"), weekly.Next(null, now));
        Assert.Equal(DateTimeOffset.Parse("2027-01-10T03:00:00+08:00"), weekly.Next(now.AddDays(-1), now));
        Assert.Equal(DateTimeOffset.Parse("2027-02-28T04:00:00+08:00"),
            new U9SyncSchedule("Monthly", 1, MonthDay: 31, At: new(4, 0))
                .Next(DateTimeOffset.Parse("2027-01-31T04:00:00+08:00"), now));
        Assert.Null(new U9SyncSchedule("Manual").Next(now, now));
    }

    [Fact]
    public void ProjectThresholdsAreInclusiveAndHistoricalImportKeepsItsBusinessAge()
    {
        var now = DateTimeOffset.Parse("2027-01-01T10:00:00+08:00");
        var today = DateOnly.FromDateTime(now.DateTime);
        Project Make(string code, int age) => new(Guid.NewGuid(), code, code, "", "", "", true)
            { DeliveryDate = today.AddDays(-age), CreatedAt = now };
        var parent = Make("P-720", 720);
        var projects = new[] { Make("P-360", 360), parent, Make("P-721", 721),
            Make("P-720-1", 800) with { ParentProjectId = parent.Id, RootProjectId = parent.Id } };
        var policy = new U9SyncTimingPolicy();
        Assert.Equal(["P-360"], ProcurementSyncScope.Select(projects, now, policy, "ScheduledActive", null));
        Assert.Equal(["P-720", "P-720-1"], ProcurementSyncScope.Select(projects, now, policy, "ScheduledOrdinary", null));
        Assert.Equal(["P-721"], ProcurementSyncScope.Select(projects, now, policy, "Project", "P-721"));
        Assert.Equal(["P-360", "P-720", "P-720-1"],
            ProcurementSyncScope.Select(projects, now, policy with { ActiveProjectDays = 720, OrdinaryProjectDays = 900 }, "ScheduledActive", null));
        Assert.True(ProcurementSyncScope.Open("PR", 1, false, 0, 0));
        Assert.True(ProcurementSyncScope.Open("PO", 2, false, 10, 5));
        Assert.False(ProcurementSyncScope.Open("PO", 3, false, 10, 5));
        Assert.False(ProcurementSyncScope.Open("PR", 2, true, 0, 0));
    }

    [Fact]
    public void AutomaticProjectBaselineUsesRootAndNumericOrderAndLeavesManualScopesAvailable()
    {
        var now = DateTimeOffset.Parse("2027-01-01T10:00:00+08:00");
        var today = DateOnly.FromDateTime(now.DateTime);
        Project ProjectAt(string code, int age = 10) => new(Guid.NewGuid(), code, code, "", "", "", true)
        { SignedDate = today.AddDays(-age) };
        var below = ProjectAt("P99");
        var start = ProjectAt("P100");
        var inactive = ProjectAt("P98") with { IsActive = false };
        var both = new[]
        {
            below, start, inactive, ProjectAt("P101", 500), ProjectAt("P500", 1000), ProjectAt("X9"),
            ProjectAt("P99-10") with { ParentProjectId = below.Id, RootProjectId = below.Id },
            ProjectAt("P100-1") with { ParentProjectId = start.Id, RootProjectId = start.Id },
            ProjectAt("P98-1") with { ParentProjectId = inactive.Id, RootProjectId = inactive.Id }
        };
        var policy = new U9SyncTimingPolicy { AutomaticStartProjectCode = "p0100" };
        policy.Validate();
        Assert.Equal(["P100", "P100-1", "X9"], ProcurementSyncScope.Select(both, now, policy, "ScheduledActive", null));
        Assert.Equal(["P101"], ProcurementSyncScope.Select(both, now, policy, "ScheduledOrdinary", null));
        Assert.Equal(["P99", "P99-10"], ProcurementSyncScope.Select(both, now, policy, "Project", "P99"));
        Assert.Contains("P99", ProcurementSyncScope.Select(both, now, policy, "Manual", null));
        Assert.Contains("P500", ProcurementSyncScope.Select(both, now, policy, "Full", null));
        Assert.Throws<PdmRuleException>(() => (policy with { AutomaticStartProjectCode = "P100-1" }).Validate());
    }

    [PrivateBomMySqlFact]
    public async Task PartitionedSnapshotRetainsOtherProjectsAndOldClosedRowsAndCommitsCurrentChanges()
    {
        var connection = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
            PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"), UserID = "root",
            AllowUserVariables = true, GuidFormat = MySqlGuidFormat.Binary16, SslMode = MySqlSslMode.Disabled, Pooling = false
        };
        await using var server = new MySqlConnection(connection.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        connection.Database = $"procurement_policy_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{connection.Database}`");
        try
        {
            var now = DateTimeOffset.Parse("2027-01-01T00:00:00Z");
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connection.ConnectionString });
            await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System).RunAsync(default);
            var policies = new U9SyncPolicyStore(options);
            var policy = new U9SyncTimingPolicy { ActiveProjectDays = 361 };
            await policies.SaveAsync("procurement", null, policy, default);
            Assert.Equal(policy, await new U9SyncPolicyStore(options).ReadAsync("procurement", null, default));
            var attempts = new U9SyncAttemptStore(options);
            var job = new U9SyncJob("purchase-analysis", Guid.NewGuid());
            var execution = new U9SyncAttempt(Guid.NewGuid(), job, now, null, "Running", true, 1, now.AddMinutes(-15), null, []);
            await attempts.StartAsync(execution, default);
            U9SyncStage[] observed = [new("读取采购明细", 672, 45, 2, 1200)];
            await attempts.ProgressAsync(execution.Id, observed, default);
            var visible = Assert.Single(await attempts.ListAsync(job, 5, default));
            Assert.Equal(observed, visible.Stages);
            Assert.Empty(await attempts.ListAsync(job with { Company = Guid.NewGuid() }, 5, default));
            await attempts.CompleteAsync(execution with { FinishedAt = now.AddSeconds(2), Status = "Succeeded", Stages = observed }, default);
            Assert.Equal("Succeeded", Assert.Single(await attempts.ListAsync(job, 5, default, automaticOnly: true)).Status);
            var store = new MySqlU9ProcurementRepository(options);
            U9ProcurementSourceRow Row(string id, string project, int age, int status, decimal arrived = 0) =>
                new("7", "PO", id, null, id, 1, status, false, now.AddDays(-age), "M", "物料",
                    null, null, project, null, null, 0, 0, 10, arrived, null, null, null);
            var initial = Guid.NewGuid();
            var historical = Row("frozen", "P1", 100, 4, 10);
            var open = Row("open", "P1", 100, 2);
            await store.ReplaceSnapshotAsync(initial,
                [historical, open, Row("remove", "P1", 1, 2), Row("keep", "P2", 1, 2)], now, default);
            var activeRun = new U9ProcurementSyncRun(Guid.NewGuid(), "ScheduledActive",
                U9InventorySyncStatus.Running, 0, 0, 1, null, now, null) { DocumentBand = 1 };
            await store.SaveRunAsync(activeRun, default);
            var activeRead = await store.BeginReadAsync(activeRun.Id, "active", initial, now,
                new() { ReadSlot = 2 }, default);
            var payload = new ProcurementCachedPage([1, 2], new byte[32]);
            await store.SavePageAsync(activeRead, "active-query", 1, payload, default);
            await store.BeginReadAsync(Guid.NewGuid(), "ordinary", initial, now, new() { ReadSlot = 3 }, default);
            var resumed = await store.BeginReadAsync(Guid.NewGuid(), "active", initial, now,
                new() { ReadSlot = 2 }, default);
            Assert.True(resumed.Resuming);
            Assert.Equal(payload.Payload, (await store.FindPageAsync(resumed, "active-query", 1, default))?.Payload);
            Assert.Equal(payload.Payload, (await store.FindCheckpointPageAsync(resumed, "active-query", 1, default))?.Payload);
            await store.SavePageAsync(resumed, "issue-query", 1, payload, default);
            await store.ResetCheckpointsAsync(resumed, ["issue-query"], default);
            Assert.Null(await store.FindCheckpointPageAsync(resumed, "issue-query", 1, default));
            Assert.NotNull(await store.FindCheckpointPageAsync(resumed, "active-query", 1, default));
            Assert.Equal(1, (await store.ListRunsAsync("ScheduledActive", 1, default))[0].DocumentBand);
            var run = new U9ProcurementSyncRun(Guid.NewGuid(), "ScheduledActive",
                U9InventorySyncStatus.Running, 0, 0, 1, null, now, null);
            await store.SaveRunAsync(run, default);
            var newer = new[] { historical with { PurchaseQuantity = 20 }, open with { LineStatus = 4, ArrivedQuantity = 10 },
                Row("new", "P1", 1, 2) };
            await store.ReplaceSnapshotAsync(run.Id, newer, now.AddHours(1), default, run with
            {
                Status = U9InventorySyncStatus.Succeeded, CompletedAt = now.AddHours(1), DocumentBand = 1,
                RefreshScope = new(["P1"], "7", new DateOnly(2026, 12, 2), true)
            });
            var p1 = await store.ListForProjectAsync("P1", null, default);
            Assert.Equal(new[] { "frozen", "new", "open" }, p1.Select(row => row.LineId).Order());
            Assert.Equal(10, p1.Single(row => row.LineId == "frozen").PurchaseQuantity);
            Assert.Equal(10, p1.Single(row => row.LineId == "open").ArrivedQuantity);
            var retained = Assert.Single(await store.ListForProjectAsync("P2", null, default));
            Assert.Equal(now, retained.RefreshedAt);
            Assert.Equal(run.Id, retained.SnapshotRunId);
            var finishedRun = Assert.Single(await store.ListRunsAsync("ScheduledActive", 2, default),
                item => item.Status == U9InventorySyncStatus.Succeeded);
            Assert.Equal(1, finishedRun.DocumentBand);
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{connection.Database}`");
        }
    }
}
