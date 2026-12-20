using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class WorkshopStoreMySqlTests(ITestOutputHelper output)
{
    [PrivateWorkshopMySqlFact]
    public async Task ConcurrentChangesHistoryUndoAndPermissionUpgradeUseRealTables()
    {
        var pipe = Environment.GetEnvironmentVariable(PrivateWorkshopMySqlFactAttribute.Variable)!;
        var config = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe, PipeName = pipe, UserID = "root",
            SslMode = MySqlSslMode.Disabled, GuidFormat = MySqlGuidFormat.Binary16, AllowUserVariables = true
        };
        await using var server = new MySqlConnection(config.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var directory = await server.QuerySingleAsync<string>("SELECT @@datadir");
        Assert.EndsWith($"/tmp/workshop-mysql-{pipe[^32..]}/data", directory.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        var schema = $"workshop_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            config.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = config.ConnectionString });
            var runner = new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
            var timer = Stopwatch.StartNew();
            await runner.RunAsync(default);
            output.WriteLine($"隔离 MySQL 空库全量迁移 {timer.Elapsed.TotalMilliseconds:F1} ms");
            await using var db = new MySqlConnection(config.ConnectionString);
            await db.OpenAsync();
            var history = await MySqlMigrationRunner.FindHistoryTableAsync(db);
            Assert.True(history is "plm_schema_migration" or "pdm_schema_migration");
            Assert.Equal(1, await db.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {history} WHERE version='253_workshop_layout'"));
            await VerifyUpgradeAsync(options, db);
            await VerifyStoreAsync(options, db);
            await runner.RunAsync(default);
            Assert.Equal(1, await db.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {history} WHERE version='253_workshop_layout'"));
            Assert.True(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM workshop_layout_revision") > 0);
        }
        finally
        {
            TenantContext.Clear();
            await server.ExecuteAsync($"DROP DATABASE `{schema}`");
        }
    }

    private static async Task VerifyUpgradeAsync(IOptions<PdmDatabaseOptions> options, MySqlConnection db)
    {
        var seed = await new InMemoryPdmRepository(TimeProvider.System).GetAuthorizationSettingsAsync(default);
        var original = seed with
        {
            WorkshopDefaultsApplied = false,
            Templates = seed.Templates.Select(t => t with
            {
                Grants = t.Grants.Where(g => !WorkshopPermissions.Codes.Contains(g.Permission)).ToArray()
            }).ToArray()
        };
        // 全新库迁移可能已写入初始组织权限。在独立测试库中填入升级前的配置。
        await db.ExecuteAsync("""
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('authorization_center_v1',@json,UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE setting_value=@json,updated_at=UTC_TIMESTAMP(6)
            """, new { json = JsonSerializer.Serialize(original, JsonSerializerOptions.Web) });
        var repository = new MySqlPdmRepository(options, TimeProvider.System);
        var upgraded = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(upgraded.WorkshopDefaultsApplied);
        Assert.Equal(original.Revision + 1, upgraded.Revision);
        Assert.Equal(JsonSerializer.Serialize(AuthorizationMigration.EnableWorkshopDefaults(original) with { Revision = upgraded.Revision }),
            JsonSerializer.Serialize(upgraded));
        var revoked = await repository.SaveAuthorizationSettingsAsync(original, upgraded.Revision, default);
        Assert.True(revoked.WorkshopDefaultsApplied);
        var restarted = await new MySqlPdmRepository(options, TimeProvider.System).GetAuthorizationSettingsAsync(default);
        Assert.Equal(revoked.Revision, restarted.Revision);
        Assert.DoesNotContain(restarted.Templates.SelectMany(t => t.Grants), g => WorkshopPermissions.Codes.Contains(g.Permission));
    }

    private async Task VerifyStoreAsync(IOptions<PdmDatabaseOptions> options, MySqlConnection db)
    {
        var store = new MySqlWorkshopStore(options);
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var company = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First(o => o.IsActive).Id;
        var actor = new UserAccount(Guid.NewGuid(), "workshop-qa", "场地测试", "unused", UserRole.Administrator, true, CompanyId: company);
        await repository.CreateUserAsync(actor, default);
        var rights = await repository.GetUserPermissionsAsync(actor.Username, actor.Role, default);
        TenantContext.Set(new(actor.Id, company, company, actor.Username, actor.EffectiveRoleCode, false, rights) { UserDisplayName = actor.DisplayName });
        var service = new WorkshopLayoutService(repository, store, TimeProvider.System);
        try
        {
            var project = await repository.CreateProjectAsync(new("QA-WS", "装配测试", actor.Username, "vault", "release"), actor.Username, default);
            var first = await service.ReadAsync(null, default);
            Assert.Equal(0, first.Version);
            Assert.True(first.CanAssign && first.CanManage);
            var cells = Enumerable.Range(0, 48).Select(i => $"B.{i % 6}.{i / 6}").ToArray();
            WorkshopAllocationInput Request(long version, string[] selected) =>
                new(version, project.Id, selected, "#64B7A7", first.Today, first.Today.AddDays(2), "预装配");

            long version = 0;
            WorkshopAnnotation[] notes = [new("A", 3, 5.5m, "机加办公室"), new("B", 6.5m, 10, "工具间")];
            foreach (var labels in new[] { Array.Empty<WorkshopAnnotation>(), notes })
            {
                var annotated = first.Plan with { Annotations = labels };
                version = (await service.SavePlanAsync(new(version, annotated), default)).Version;
                Assert.Equal(labels, (await service.ReadAsync(null, default)).Plan.Annotations);
            }
            var samples = new List<(double Individual, double Batch, double Read, double Release)>();
            var board = first;
            var input = Request(version, cells);
            // Two warmup passes fill the latest 100 history slots and exercise both write paths.
            for (var round = 0; round < 5; round++)
            {
                if (round > 0) version = (await service.ReleaseAsync(new(version, project.Id, null, true), default)).Version;
                var timer = Stopwatch.StartNew();
                foreach (var cell in cells) version = (await service.AllocateAsync(Request(version, [cell]), default)).Version;
                var individual = timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                version = (await service.ReleaseAsync(new(version, project.Id, null, true), default)).Version;
                var release = timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                input = Request(version, cells);
                version = (await service.AllocateAsync(input, default)).Version;
                var batch = timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                board = await service.ReadAsync(null, default);
                if (round >= 2) samples.Add((individual, batch, timer.Elapsed.TotalMilliseconds, release));
            }
            Assert.Equal(100, board.History.Length);
            var bytes = await db.QuerySingleAsync<long>("SELECT OCTET_LENGTH(snapshot_json) FROM workshop_layout_revision WHERE company_id=@company AND row_version=@version", new { company, version });
            output.WriteLine($"1200 格，选 48 格，快照 {bytes} B。独立 MySQL 命名管道，内存测试账号，两轮预热后三轮均值。逐格 {samples.Average(s => s.Individual):F2} ms，批量 {samples.Average(s => s.Batch):F2} ms，读取含 100 条历史 {samples.Average(s => s.Read):F2} ms，释放 {samples.Average(s => s.Release):F2} ms。");
            Assert.Equal(cells, Assert.Single(board.Allocations).Cells);
            Assert.Equal("预装配", board.Allocations[0].Remark);
            Assert.Equal(first.Today.AddDays(2), board.Allocations[0].ExpectedReleaseDate);
            Assert.Equal(actor.DisplayName, board.History[0].ActorName);
            Assert.Equal(version, board.History[0].Version);
            Assert.Null(await store.LatestAsync(company, first.Today.AddDays(-1), default));
            Assert.Null(await store.LatestAsync(Guid.NewGuid(), null, default));
            Assert.Empty(await store.HistoryAsync(Guid.NewGuid(), version, default));
            Assert.Empty((await store.PreviousAsync(company, version, default))!.Allocations);
            await Assert.ThrowsAsync<PdmConflictException>(() => service.AllocateAsync(input, default));
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.UndoAsync(new(version), canceled.Token));
            Assert.Equal(version, (await store.LatestAsync(company, null, default))!.Change.Version);
            var next = await service.UndoAsync(new(version), default);
            Assert.Empty((await service.ReadAsync(null, default)).Allocations);
            var restored = (await store.LatestAsync(company, null, default))!;
            Assert.Equal(next.Version, restored.Change.Version);
            Assert.Equal("撤销分配场地", restored.Change.Action);
            Assert.Equal(notes, restored.Plan.Annotations);
            var contenders = Enumerable.Range(0, 4).Select(_ => restored with
            {
                ActorId = Guid.NewGuid(), BusinessDate = first.Today.AddDays(1),
                Change = restored.Change with { Version = next.Version + 1, Action = "并发测试" }
            }).ToArray();
            var results = await Task.WhenAll(contenders.Select(r => store.AppendAsync(company, r, default)));
            var winner = Assert.Single(Enumerable.Range(0, contenders.Length), i => results[i]);
            var latest = (await store.LatestAsync(company, null, default))!;
            Assert.Equal(contenders[winner].ActorId, latest.ActorId);
            Assert.Equal(restored.Change.Version, (await store.LatestAsync(company, first.Today, default))!.Change.Version);
            Assert.Equal(latest.Change.Version, await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM workshop_layout_revision WHERE company_id=@company", new { company }));
        }
        finally { TenantContext.Clear(); }
    }
}

public sealed class PrivateWorkshopMySqlFactAttribute : FactAttribute
{
    public const string Variable = "UPLM_WORKSHOP_TEST_PIPE";
    public PrivateWorkshopMySqlFactAttribute()
    {
        if (!Regex.IsMatch(Environment.GetEnvironmentVariable(Variable) ?? "", "^UPLM_WORKSHOP_QA_[a-f0-9]{32}$"))
            Skip = "需要本机隔离的装配场地 MySQL 命名管道。";
    }
}
