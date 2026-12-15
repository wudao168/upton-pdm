using System.Diagnostics;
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

public sealed class ProcessInspectionMySqlTests(ITestOutputHelper output)
{
    [PrivateInspectionMySqlFact]
    public async Task MigrationAndInspectionCommitKeepBatchEvidenceAndHistoryConsistent()
    {
        var pipe = Environment.GetEnvironmentVariable("UPLM_INSPECTION_TEST_PIPE")!;
        var settings = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe, PipeName = pipe,
            UserID = "root", SslMode = MySqlSslMode.Disabled, GuidFormat = MySqlGuidFormat.Binary16,
            AllowUserVariables = true
        };
        await using var server = new MySqlConnection(settings.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var directory = await server.QuerySingleAsync<string>("SELECT @@datadir");
        var id = pipe[^32..];
        Assert.EndsWith($"/tmp/process-inspection-mysql-{id}/data", directory.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        var schema = $"inspection_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            settings.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = settings.ConnectionString });
            var migrations = new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
            var timer = Stopwatch.StartNew();
            await migrations.RunAsync(default);
            output.WriteLine($"独立 MySQL 空库迁移耗时 {timer.Elapsed.TotalSeconds:F2} 秒。");
            await using var db = new MySqlConnection(settings.ConnectionString);
            await db.OpenAsync();
            var history = await MySqlMigrationRunner.FindHistoryTableAsync(db);
            Assert.True(history is "plm_schema_migration" or "pdm_schema_migration");
            const string migration = "252_process_inspection";
            Assert.Equal(1, await db.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {history} WHERE version=@migration", new { migration }));

            var production = new MySqlProductionTrackingStore(options);
            IProcessInspectionStore store = production;
            var project = Guid.NewGuid();
            var other = Guid.NewGuid();
            var package = Guid.NewGuid();
            var lot = new ProductionLot(Guid.NewGuid(), Guid.NewGuid(), "External", 8, "外协测试", null, null, null, null, 0);
            var now = DateTimeOffset.UtcNow;
            var initial = await production.CreateAsync(new(package, project, Guid.NewGuid(), "P1", "独立测试", "RP-P1",
                ReleaseScope.NonStandardWithDrawing, now, [], [lot], []), default);
            var incoming = InspectionValidation.Normalize(new(null, "外协来料", "", "incoming", 0,
                [new("孔径", "range", 9.95m, 10.05m, "mm", true)]));
            var assembly = InspectionValidation.Normalize(new(null, "装配自检", "A01", "assembly", 0,
                [new("托盘一致性", "spread", null, 0.02m, "mm", false)]));
            var empty = await store.CatalogAsync(project, default);
            Assert.Equal(0, empty.Version);
            Assert.True(await store.CommitInspectionAsync(project, empty, [incoming, assembly], null, [], null, default));
            Assert.False(await store.CommitInspectionAsync(project, empty, [incoming], null, [], null, default));
            var catalog = await store.CatalogAsync(project, default);
            Assert.Equal(1, catalog.Version);
            Assert.Equal(2, catalog.Templates.Length);
            Assert.Equal(incoming.Items.Single(), catalog.Templates[0].Items.Single());
            Assert.Equal(assembly.Station, catalog.Templates[1].Station);

            var bytes = new byte[1024 * 1024];
            new Random(42).NextBytes(bytes);
            var files = new Dictionary<Guid, byte[]>();
            var input = new SubmitInspection(Guid.NewGuid(), "incoming", incoming.Id, incoming.Version, null, "",
                [new([10.07m], null, [new("检测报告.pdf", bytes)])], [new("备注.txt", [1, 2, 3])],
                "超差返工", package, lot.Id, Guid.NewGuid(), 8, 2, "rework");
            var result = InspectionValidation.Evaluate(project, input, incoming, null, "质检员", now, files);
            var entry = new InspectionEntry(result, "qa", "test-hash");
            var file = Assert.Single(result.Values[0].Files);
            var movement = new ProductionMovement(Guid.NewGuid(), result.Id, lot.Id, "Pass", 6, "qa", now);
            var batch = initial with { State = initial.State with { Movements = [movement] } };

            // 最后一个生产批次更新失败时，前面的模板版本、检验记录与附件也必须回滚。
            Assert.False(await store.CommitInspectionAsync(project, catalog, null, entry, files, batch with { RowVersion = 99 }, default));
            Assert.Null(await store.EntryAsync(project, result.Id, default));
            Assert.Null(await store.FileAsync(project, file.Id, default));
            Assert.Equal(catalog.Version, (await store.CatalogAsync(project, default)).Version);
            Assert.Empty((await production.FindAsync(package, default))!.State.Movements);

            timer.Restart();
            var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                store.CommitInspectionAsync(project, catalog, null, entry, files, batch, default)));
            var submitMs = timer.Elapsed.TotalMilliseconds;
            Assert.Equal(1, attempts.Count(success => success));
            var savedBatch = await production.FindAsync(package, default);
            Assert.Equal(initial.RowVersion + 1, savedBatch!.RowVersion);
            Assert.Equal(movement.RequestId, Assert.Single(savedBatch.State.Movements).RequestId);
            var after = await store.CatalogAsync(project, default);
            Assert.Equal(catalog.Version + 1, after.Version);
            Assert.False(await store.CommitInspectionAsync(project, after, null, entry, files, null, default));
            Assert.Equal(after.Version, (await store.CatalogAsync(project, default)).Version);
            timer.Restart();
            var content = await store.FileAsync(project, file.Id, default);
            output.WriteLine($"预热后两次并发提交，2 个附件共 {bytes.Length + 3} 字节，耗时 {submitMs:F2} ms，读取 1 MiB 附件耗时 {timer.Elapsed.TotalMilliseconds:F2} ms。");
            Assert.True(bytes.AsSpan().SequenceEqual(content));
            Assert.Equal(new byte[] { 1, 2, 3 }, await store.FileAsync(project, result.Files.Single().Id, default));
            Assert.Null(await store.EntryAsync(other, result.Id, default));
            Assert.Null(await store.FileAsync(other, file.Id, default));
            Assert.Empty(await store.HistoryAsync(other, default));

            var issue = Guid.NewGuid();
            await store.LinkIssueAsync(other, result.Id, issue, default);
            Assert.True((await store.EntryAsync(project, result.Id, default))!.Result.IssuePending);
            await store.LinkIssueAsync(project, result.Id, issue, default);
            var linked = (await store.EntryAsync(project, result.Id, default))!;
            Assert.Equal(issue, linked.Result.IssueId);
            Assert.False(linked.Result.IssuePending);
            Assert.Equal(entry.Hash, linked.Hash);
            Assert.Equal(file, linked.Result.Values[0].Files.Single());
            var retryFiles = new Dictionary<Guid, byte[]>();
            var retryInput = input with { RequestId = Guid.NewGuid(), OriginalId = result.Id, Quantity = 2, FailedQuantity = 0,
                Values = [new([10m], null, [new("复检.pdf", [4, 5])])], Files = [], Disposition = "", Remark = "" };
            var retry = InspectionValidation.Evaluate(project, retryInput, incoming, linked.Result, "质检员", now.AddMinutes(1), retryFiles);
            var nextMovement = movement with { Id = Guid.NewGuid(), RequestId = retry.Id, Quantity = 2 };
            var next = savedBatch with { State = savedBatch.State with { Movements = [movement, nextMovement] } };
            Assert.True(await store.CommitInspectionAsync(project, after, null, new(retry, "qa", "retry-hash"), retryFiles, next, default));
            Assert.Equal(8m, (await production.FindAsync(package, default))!.State.Movements.Sum(m => m.Quantity));

            // 在已有业务记录的隔离库内重放 252，核对台账及附件历史。
            await db.ExecuteAsync($"DELETE FROM {history} WHERE version=@migration", new { migration });
            await migrations.RunAsync(default);
            Assert.Equal(1, await db.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {history} WHERE version=@migration", new { migration }));
            var records = await store.HistoryAsync(project, default);
            Assert.Equal(2, records.Length);
            Assert.Equal(result.Id, records[0].OriginalId);
            Assert.True(records[0].Qualified);
            Assert.Equal(issue, records[0].IssueId);
            Assert.Equal(issue, records[1].IssueId);
            Assert.Equal(10.07m, records[1].Values.Single().Numbers.Single());
            Assert.Equal(new byte[] { 4, 5 }, await store.FileAsync(project, retry.Values[0].Files.Single().Id, default));
        }
        finally { await server.ExecuteAsync($"DROP DATABASE `{schema}`"); }
    }
}

public sealed class PrivateInspectionMySqlFactAttribute : FactAttribute
{
    public PrivateInspectionMySqlFactAttribute()
    {
        if (!Regex.IsMatch(Environment.GetEnvironmentVariable("UPLM_INSPECTION_TEST_PIPE") ?? "", "^UPLM_INSPECTION_QA_[a-f0-9]{32}$"))
            Skip = "需要隔离的本机过程检验 MySQL 命名管道。";
    }
}
