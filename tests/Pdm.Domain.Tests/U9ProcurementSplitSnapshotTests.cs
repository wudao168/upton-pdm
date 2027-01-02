using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Domain.Tests;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Tests;

public sealed partial class U9ProcurementServiceTests
{
    [PrivateBomMySqlFact]
    public async Task SplitCheckpointSurvivesServiceRecreationAndPublishesOnlyAfterRecovery()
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
        connection.Database = $"procurement_split_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{connection.Database}`");
        try
        {
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connection.ConnectionString });
            var clock = new PageClock();
            await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, clock).RunAsync(default);
            var materials = new InMemoryMaterialRepository(clock);
            await materials.SaveIntegrationConfigurationAsync(new("https://fixture.invalid", "test", "7", "test",
                "test", "test", "", "", false, null, null), default);
            using var fixture = await SyncFixture.CreateAsync((_, _) => Response(Empty));
            using var handler = new SplitFixture(4723, 100, 46);
            using var http = new HttpClient(handler);
            var tuning = new U9ProcurementSyncTuning { FullCheckHours = 1, PageSize = 100 };
            var client = new U9OpenApiClient(http, procurementTuning: tuning);
            var store = new MySqlU9ProcurementRepository(options);
            async Task<U9ProcurementProgress> Run()
            {
                clock.Advance(1);
                var service = new U9ProcurementService(new MySqlU9ProcurementRepository(options), materials,
                    (IPdmRepository)fixture.Projects, new InMemoryProjectPlanningRepository(), fixture, client, client, clock,
                    tuning: tuning);
                var timings = new U9ProcurementTimings();
                var run = await service.SynchronizeAsync("fixture", "Scheduled", default, timings);
                return timings.Progress(run.Id)!;
            }
            await Run();
            var baseline = (await store.GetSettingsAsync(default)).CurrentSnapshotRunId;
            Assert.NotNull(baseline);
            var expected = await store.ListForProjectAsync("P1", null, default);
            Assert.Equal(4723, expected.Count);

            clock.Advance(61);
            handler.IssueFailure = true;
            handler.BadId = 4567;
            // 模拟旧版只跳过失败页，随后解除整轮归属。此连接只能使用本测试的无网络隔离库。
            client = new U9OpenApiClient(http, procurementTuning: new() { PageSize = 100, SplitRequestLimit = 0 });
            await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run());
            await using var sql = new MySqlConnection(connection.ConnectionString);
            await sql.ExecuteAsync("DELETE FROM u9_procurement_read_page WHERE page_number=46");
            var detached = Guid.NewGuid();
            await sql.ExecuteAsync("UPDATE u9_procurement_read_page SET cycle_id=@detached", new { detached });
            Assert.Equal(47, await sql.QuerySingleAsync<int>("SELECT COUNT(*) FROM u9_procurement_read_page WHERE page_number>1") + 1);
            handler.ResetCounters();
            client = new U9OpenApiClient(http, procurementTuning: tuning);
            await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run());
            var failed = (await store.GetLatestRunAsync(default))!.SavedProgress!;
            Assert.True(failed.Resuming);
            Assert.Equal(4623, failed.ReusedRows);
            Assert.Equal(47, failed.ReusedPages);
            Assert.Equal(0, failed.CheckpointPages);
            Assert.Equal(99, handler.DetailRows);
            Assert.Equal(0, await sql.QuerySingleAsync<int>("SELECT COUNT(*) FROM u9_procurement_read_page WHERE cycle_id=@detached", new { detached }));
            Assert.Equal(1, failed.SkippedRows);
            var gap = Assert.Single(failed.PageGaps);
            Assert.Equal("材料出库", gap.Stage);
            Assert.Equal(46, gap.Page);
            Assert.Equal([67], gap.SkippedPositions);
            Assert.Equal(1, gap.PendingRows);
            Assert.Equal(baseline, (await store.GetSettingsAsync(default)).CurrentSnapshotRunId);
            Assert.Equal(expected, await store.ListForProjectAsync("P1", null, default));

            handler.Requests.Clear();
            handler.BadId = null;
            var recovered = await Run();
            Assert.True(recovered.Resuming);
            Assert.Equal(99, recovered.ReusedSplitRows);
            Assert.Equal(1, recovered.RecoveredPages);
            Assert.Empty(recovered.PageGaps);
            Assert.True(recovered.CheckpointPages >= 47);
            Assert.Equal([4567], Assert.Single(handler.Requests, r => !r.Anchor).Ids);
            Assert.All(handler.Requests.Where(r => r.Anchor), r => Assert.Equal(46, r.Page));
            Assert.NotEqual(baseline, (await store.GetSettingsAsync(default)).CurrentSnapshotRunId);
            var actual = await store.ListForProjectAsync("P1", null, default);
            Assert.Equal(4723, actual.Select(r => r.LineId).Distinct().Count());
            static U9ProcurementSnapshotRow Normalize(U9ProcurementSnapshotRow row) =>
                row with { SnapshotRunId = default, RefreshedAt = default };
            Assert.Equal(expected.Select(Normalize).OrderBy(r => r.LineId), actual.Select(Normalize).OrderBy(r => r.LineId));
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{connection.Database}`");
        }
    }
}
