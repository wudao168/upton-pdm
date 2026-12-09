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

public sealed class BomInventoryReplacementMySqlTests(ITestOutputHelper output)
{
    [PrivateBomMySqlFact]
    public async Task MigratedBomRoundTripsInventoryProvenanceThroughBothStoragePaths()
    {
        var connectionString = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
            PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"), UserID = "root",
            AllowUserVariables = true, GuidFormat = MySqlGuidFormat.Binary16, SslMode = MySqlSslMode.Disabled, Pooling = false
        };
        await using var server = new MySqlConnection(connectionString.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var schema = $"bom_provenance_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            connectionString.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connectionString.ConnectionString });
            var runner = new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
            await runner.RunAsync(default);
            await using var db = new MySqlConnection(connectionString.ConnectionString);
            Assert.Equal("plm_schema_migration", await MySqlMigrationRunner.FindHistoryTableAsync(db));
            var columns = await db.QuerySingleAsync<int>("""
                SELECT COUNT(*) FROM information_schema.columns
                WHERE table_schema=DATABASE() AND table_name='bom_item' AND column_name='inventory_replacement_original_material_codes'
                  AND data_type='json' AND is_nullable='YES'
                """);
            Assert.Equal(1, columns);
            const string migration = "240_bom_inventory_replacement_original_material_codes";
            var firstApplied = await db.QuerySingleAsync<DateTime>("SELECT applied_at FROM plm_schema_migration WHERE version='001_initial'");
            await db.ExecuteAsync("RENAME TABLE plm_schema_migration TO pdm_schema_migration");
            Assert.Equal(1, await db.ExecuteAsync("DELETE FROM pdm_schema_migration WHERE version=@migration", new { migration }));
            await Task.WhenAll(runner.RunAsync(default), runner.RunAsync(default));
            Assert.Equal("pdm_schema_migration", await MySqlMigrationRunner.FindHistoryTableAsync(db));
            Assert.Equal(firstApplied, await db.QuerySingleAsync<DateTime>("SELECT applied_at FROM pdm_schema_migration WHERE version='001_initial'"));
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM pdm_schema_migration WHERE version=@migration", new { migration }));

            var projectId = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at)
                VALUES(@projectId,'BOM-QA','库存替换验收','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                """, new { projectId });
            var repository = new MySqlPdmRepository(options, TimeProvider.System);
            var rows = Enumerable.Range(1, 185).Select(i => new BomItem(Guid.NewGuid(), projectId, BomKind.Standard, i,
                $"STOCK-{i}", "库存料品", 1, "001", null, $"MODEL-{i}", "W1", true) { Remark = "业务备注" }).ToArray();
            var timer = Stopwatch.StartNew();
            await repository.ReplaceBomAsync(projectId, BomKind.Standard, rows, default);
            var baselineSaveMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var baseline = await repository.GetBomAsync(projectId, BomKind.Standard, default);
            var baselineReadMs = timer.Elapsed.TotalMilliseconds;
            Assert.All(baseline, item => Assert.Null(item.InventoryReplacementOriginalMaterialCode));

            rows[0] = BomInventoryReplacement.WithOriginals(rows[0] with { InventoryReplacementMaterialCode = rows[0].DrawingNumber }, ["ORIGINAL-A", "ORIGINAL-B"]);
            rows[1] = BomInventoryReplacement.WithOriginals(rows[1] with { InventoryReplacementMaterialCode = rows[1].DrawingNumber }, ["ORIGINAL-C"]);
            timer.Restart();
            await repository.ReplaceBomAsync(projectId, BomKind.Standard, rows, default);
            var provenanceSaveMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var current = await repository.GetBomAsync(projectId, BomKind.Standard, default);
            var provenanceReadMs = timer.Elapsed.TotalMilliseconds;
            output.WriteLine($"隔离 MySQL 8.4，185 行，空来源保存/读取 {baselineSaveMs:F1}/{baselineReadMs:F1} ms，两行来源保存/读取 {provenanceSaveMs:F1}/{provenanceReadMs:F1} ms");
            Assert.Equal(rows.Length, current.Count);
            Assert.Equal(new[] { "ORIGINAL-A", "ORIGINAL-B" }, current[0].InventoryReplacementOriginalMaterialCodes);
            Assert.Equal("ORIGINAL-C", current[1].InventoryReplacementOriginalMaterialCode);
            Assert.Equal(rows[0].Remark, current[0].Remark);

            await repository.ApplyBomBatchAsync(projectId, rows, [], [], [], [], [], [], [], default);
            var reloaded = await repository.FindBomItemAsync(projectId, rows[0].Id, default);
            Assert.Equal(new[] { "ORIGINAL-A", "ORIGINAL-B" }, reloaded!.InventoryReplacementOriginalMaterialCodes);
            var same = await repository.UpdateBomMaterialCodeAsync(projectId, rows[0].Id, " stock-1 ", default);
            Assert.Equal("ORIGINAL-A", same.InventoryReplacementOriginalMaterialCode);
            var changed = await repository.UpdateBomMaterialCodeAsync(projectId, rows[0].Id, "OTHER", default);
            Assert.Null(changed.InventoryReplacementMaterialCode);
            Assert.Null(changed.InventoryReplacementOriginalMaterialCode);
            Assert.Equal(rows[0].Remark, changed.Remark);
            Assert.Equal(0, await db.QuerySingleAsync<int>("""
                SELECT COUNT(*) FROM bom_item WHERE id=@id AND (inventory_replacement_material_code IS NOT NULL
                    OR inventory_replacement_original_material_codes IS NOT NULL)
                """, new { id = rows[0].Id }));
        }
        finally { await server.ExecuteAsync($"DROP DATABASE `{schema}`"); }
    }
}

public sealed class PrivateBomMySqlFactAttribute : FactAttribute
{
    public PrivateBomMySqlFactAttribute()
    {
        if (!Regex.IsMatch(Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE") ?? "", "^UPLM_MV_QA_[a-f0-9]{32}$"))
            Skip = "需要隔离的本机 MySQL 命名管道。";
    }
}
