using System.Diagnostics;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class U9MaterialSyncStorageTests(ITestOutputHelper output)
{
    [Fact]
    public async Task InMemoryScopeIsFrozenBeforeTheFirstCategoryChangeAndSurvivesOldClients()
    {
        var repository = new InMemoryMaterialRepository(TimeProvider.System);
        await CheckScopeAsync(repository);
        await CheckRunAsync(repository);
    }

    [Fact]
    public async Task AddingACreatableCategoryDoesNotExpandAnExistingScope()
    {
        var repository = new InMemoryMaterialRepository(TimeProvider.System);
        var categories = await repository.ListCategoriesAsync(true, default);
        var expected = U9MaterialFullSyncSettings.LegacyCategoryCodes(categories);
        var original = categories.First(category => category.Code == expected[0]);
        await repository.SaveCategoryAsync(original with { Code = "9999", U9CategoryId = null }, null, default);
        Assert.Equal(expected, (await repository.GetU9MaterialFullSyncSettingsAsync(default)).CategoryCodes);
    }

    private static async Task CheckScopeAsync(IMaterialRepository repository)
    {
        var original = await repository.GetU9MaterialFullSyncSettingsAsync(default);
        Assert.Null(original.CategoryCodes);
        var categories = await repository.ListCategoriesAsync(true, default);
        var expected = U9MaterialFullSyncSettings.LegacyCategoryCodes(categories);
        var first = categories.First(category => category.Code == expected[0]);
        var changed = first with { AllowCreate = false };
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.SaveCategoryAsync(changed, first.RowVersion + 1, default));
        Assert.Null((await repository.GetU9MaterialFullSyncSettingsAsync(default)).CategoryCodes);
        await repository.SaveCategoryAsync(changed, first.RowVersion, default);
        var frozen = await repository.GetU9MaterialFullSyncSettingsAsync(default);
        Assert.Equal(expected, frozen.CategoryCodes);
        Assert.Equal(original, frozen with { CategoryCodes = null });
        await repository.SaveU9MaterialFullSyncSettingsAsync(frozen with { CategoryCodes = [first.Code] }, default);
        var legacySave = await repository.SaveU9MaterialFullSyncSettingsAsync(original with { DetailBatchSize = 17 }, default);
        Assert.Equal(first.Code, Assert.Single(legacySave.CategoryCodes!));
        Assert.False((await repository.FindCategoryAsync(first.Code, default))!.AllowCreate);
        await repository.SaveU9MaterialFullSyncSettingsAsync(original with { CategoryCodes = [] }, default);
        await repository.SaveU9MaterialFullSyncSettingsAsync(original, default);
        var empty = await repository.GetU9MaterialFullSyncSettingsAsync(default);
        Assert.Empty(empty.CategoryCodes!);
        Assert.Null(empty.NextRunAt(null, DateTimeOffset.UtcNow));
    }

    private static async Task CheckRunAsync(IMaterialRepository repository)
    {
        var now = DateTimeOffset.UtcNow;
        var result = new U9MaterialFullSyncCategoryResult("0101", "电气外购件", 8, 3, 1, 4, 10, true, null,
            U9Count: 7, EnterpriseCode: "01", OrganizationCode: "0101");
        var run = new U9MaterialFullSyncRun(Guid.NewGuid(), "Manual", U9MaterialFullSyncStatus.Succeeded,
            ["0101"], [result], 1, 1, 8, 3, 1, 4, 0, null, now.AddMinutes(-2), now.AddMinutes(-1));
        await repository.SaveU9MaterialFullSyncRunAsync(run, default);
        var active = run with { Id = Guid.NewGuid(), StartedAt = now, CompletedAt = null,
            Status = U9MaterialFullSyncStatus.Running, CategoryResults = [] };
        await repository.SaveU9MaterialFullSyncRunAsync(active, default);
        Assert.Equal(active.Id, (await repository.GetLatestU9MaterialFullSyncRunAsync(default))!.Id);
        var completed = await repository.GetLatestCompletedU9MaterialFullSyncRunAsync(default);
        Assert.Equal(run.Id, completed!.Id);
        Assert.Equal(result, Assert.Single(completed.CategoryResults));
    }

    [Fact]
    public void Workbook_UsesTemplateRetainsLeadingZerosAndTreatsExpressionsAsText()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new U9MaterialFullSyncRun(Guid.NewGuid(), "Manual", U9MaterialFullSyncStatus.Succeeded,
            ["0204"], [new("0204", "非标机加件", 2, 0, 2, 0, 2, true, null, EnterpriseCode: "001", OrganizationCode: "7")],
            1, 1, 2, 0, 2, 0, 0, null, now, now);
        var bytes = U9MaterialDifferenceWorkbook.Write(run,
            [new("0204", "02040000153", "字段差异", "=SUM(A1:A2)", now),
             new("0204", "02040000154", "U9C 未查到", null, now)], now, "验收人员", default);
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes));
        Assert.NotNull(zip.GetEntry("xl/media/uplm-company-logo.png"));
        using var xml = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var sheet = System.Xml.Linq.XDocument.Load(xml);
        var ns = sheet.Root!.Name.Namespace;
        Assert.Equal(9, sheet.Descendants(ns + "row").Count());
        Assert.Empty(sheet.Descendants(ns + "f"));
        Assert.Contains("02040000153", sheet.Root.Value);
        Assert.Contains("=SUM(A1:A2)", sheet.Root.Value);
        Assert.Equal("A7:H9", (string?)sheet.Descendants(ns + "autoFilter").Single().Attribute("ref"));
    }

    [PrivateBomMySqlFact]
    public async Task IsolatedMySqlPreservesScopeAndGroupsAllMaterialsInOneRead()
    {
        var cs = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
            PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"), UserID = "root",
            AllowUserVariables = true, GuidFormat = MySqlGuidFormat.Binary16, SslMode = MySqlSslMode.Disabled, Pooling = false
        };
        await using var server = new MySqlConnection(cs.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var schema = $"u9_scope_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            cs.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = cs.ConnectionString });
            await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System)
                .RunAsync(default);
            await using var db = new MySqlConnection(cs.ConnectionString);
            await db.OpenAsync();
            var repository = new MySqlMaterialRepository(options);
            await db.ExecuteAsync("""
                INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
                VALUES('u9_material_full_sync',
                  '{"autoSyncEnabled":true,"scheduleTime":"03:15:00","syncIntervalHours":12,"referencePageSize":600,"detailBatchSize":30}',
                  UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE setting_value=VALUES(setting_value)
                """);
            await CheckScopeAsync(repository);
            await CheckRunAsync(repository);
            var locks = new U9ScheduledSyncRuns(options, TimeProvider.System, NullLogger<U9ScheduledSyncRuns>.Instance);
            var running = (await repository.GetLatestU9MaterialFullSyncRunAsync(default))!;
            Assert.True(await locks.WithRunAsync(U9ScheduledSyncKind.Materials, async ct =>
            {
                var active = running with { Id = Guid.NewGuid(), StartedAt = DateTimeOffset.UtcNow };
                await repository.SaveU9MaterialFullSyncRunAsync(active, ct);
                Assert.False(await locks.WithRunAsync(U9ScheduledSyncKind.Materials, null, ct));
                Assert.Equal(U9MaterialFullSyncStatus.Running, (await repository.GetLatestU9MaterialFullSyncRunAsync(ct))!.Status);
                // Simulate an outage preventing the final status save.
            }, default));
            Assert.True(await locks.WithRunAsync(U9ScheduledSyncKind.Materials, null, default));
            var recovered = (await repository.GetLatestU9MaterialFullSyncRunAsync(default))!;
            Assert.Equal(U9MaterialFullSyncStatus.Interrupted, recovered.Status);
            Assert.NotNull(recovered.CompletedAt);
            await db.ExecuteAsync("DELETE FROM pdm_system_setting WHERE setting_key='u9_material_full_sync'");
            var settings = await repository.GetU9MaterialFullSyncSettingsAsync(default);
            var category = (await repository.ListCategoriesAsync(true, default)).First(item => item.AllowCreate);
            await Assert.ThrowsAsync<PdmConflictException>(() => repository.SaveCategoryAsync(category, category.RowVersion + 1, default));
            Assert.Equal(0, await db.QuerySingleAsync<int>(
                "SELECT COUNT(*) FROM pdm_system_setting WHERE setting_key='u9_material_full_sync'"));
            await Task.WhenAll(
                repository.SaveCategoryAsync(category with { AllowCreate = false }, category.RowVersion, default),
                repository.SaveU9MaterialFullSyncSettingsAsync(settings with { CategoryCodes = ["0101"] }, default));
            var saved = await new MySqlMaterialRepository(options).GetU9MaterialFullSyncSettingsAsync(default);
            Assert.Equal("0101", Assert.Single(saved.CategoryCodes!));
            await CheckGroupedCountsAsync(repository, db);
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{schema}`");
        }
    }

    private async Task CheckGroupedCountsAsync(IMaterialRepository repository, MySqlConnection db)
    {
        // 默认仅用一批样本，指定规模验收时生成 41 万条，含停用、父类和子类。
        var batches = Environment.GetEnvironmentVariable("UPLM_SCOPE_TEST_ROWS") == "410000" ? 41 : 1;
        await db.ExecuteAsync("CREATE TABLE digits(i INT PRIMARY KEY); INSERT INTO digits VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)");
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < batches; i++)
            await db.ExecuteAsync("""
                INSERT INTO material_master(id,material_code,name,material_kind,supply_mode,unit_code,approval_status,
                    sync_status,created_by,created_at,updated_by,updated_at,category_code,is_archived)
                SELECT UUID_TO_BIN(UUID()), CONCAT('QA',LPAD(n,9,'0')), '验收行', 'Product','Manufacture','001','Approved',
                    'Succeeded','qa',UTC_TIMESTAMP(6),'qa',UTC_TIMESTAMP(6),
                    ELT(1+MOD(n,10),'0101','0102','0201','0203','0204','0301','0302','0104','010404','010407'),MOD(n,7)=0
                FROM (SELECT @startAt+a.i+10*b.i+100*c.i+1000*d.i AS n FROM digits a,digits b,digits c,digits d) s
                """, new { startAt = i * 10000 });
        output.WriteLine($"生成 {batches * 10000} 条用时 {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        var counts = await repository.CountMaterialsByCategoryAsync(default);
        output.WriteLine($"首次分组查询 {clock.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(10, counts.Count);
        Assert.All(counts, pair => Assert.Equal(batches * 1000, pair.Value));
        for (var pass = 1; pass <= 3; pass++)
        {
            clock.Restart();
            foreach (var pair in counts)
                Assert.Equal(pair.Value, await db.QuerySingleAsync<int>(
                    "SELECT COUNT(*) FROM material_master WHERE category_code=@code", new { code = pair.Key }));
            var separate = clock.Elapsed.TotalMilliseconds;
            clock.Restart();
            var grouped = await repository.CountMaterialsByCategoryAsync(default);
            output.WriteLine($"热缓存第 {pass} 轮，逐类查询 {separate:F1} ms，分组查询 {clock.Elapsed.TotalMilliseconds:F1} ms");
            Assert.Equal(counts.Values.Sum(), grouped.Values.Sum());
        }
    }
}
