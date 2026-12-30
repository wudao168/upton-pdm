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

public sealed class BomLinkMySqlTests(ITestOutputHelper output)
{
    [PrivateBomMySqlFact]
    public async Task LateBomLinkCannotOverwriteConcurrentReplacementOrPartiallyLinkBatch()
    {
        var settings = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
            PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"), UserID = "root",
            AllowUserVariables = true, GuidFormat = MySqlGuidFormat.Binary16, SslMode = MySqlSslMode.Disabled, Pooling = false
        };
        await using var server = new MySqlConnection(settings.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        settings.Database = $"bom_link_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{settings.Database}`");
        try
        {
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = settings.ConnectionString });
            await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System).RunAsync(default);
            await using var db = new MySqlConnection(settings.ConnectionString);
            await db.OpenAsync();
            var project = Guid.NewGuid();
            var oldMaterial = Guid.NewGuid();
            var newMaterial = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at)
                VALUES(@project,'LINK-QA','隔离验收','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                """, new { project });
            await db.ExecuteAsync("""
                INSERT INTO material_master(id,material_code,name,material_kind,supply_mode,unit_code,approval_status,
                   sync_status,created_by,created_at,updated_by,updated_at,row_version,source_system,master_owner,
                   u9_sync_confirmed,u9_item_code,category_code)
                VALUES(@id,@code,@code,'Electrical','Purchase','001','Approved',
                   'Succeeded','qa',UTC_TIMESTAMP(6),'qa',UTC_TIMESTAMP(6),1,'Pdm','Pdm',1,@code,'0101')
                """, new[] { new { id = oldMaterial, code = "01010000001" }, new { id = newMaterial, code = "01010000002" } });
            var repository = new MySqlPdmRepository(options, TimeProvider.System);
            var materials = new MySqlMaterialRepository(options);
            var row = new BomItem(Guid.NewGuid(), project, BomKind.Electrical, 1, "01010000001", "电气件", 2, "001", null, "QA", "W1", true);
            var rows = Enumerable.Range(1, 50).Select(index => row with { Id = Guid.NewGuid(), Sequence = index }).ToArray();
            await repository.ReplaceBomAsync(project, row.Kind, rows, default);
            var ids = rows.Select(item => item.Id).ToArray();
            var original = await repository.GetBomAsync(project, row.Kind, default);
            await materials.LinkBomItemsAsync(ids, oldMaterial, "qa", DateTimeOffset.UtcNow, default, original);
            // Same warm rows and connection settings. Alternate both paths to avoid charging cold setup to either one.
            foreach (var count in new[] { 1, ids.Length })
            {
                var subset = ids.Take(count).ToArray();
                var expected = original.Take(count).ToArray();
                var baseline = new List<double>();
                var guarded = new List<double>();
                for (var turn = 0; turn < 12; turn++)
                {
                    var check = turn % 2 == 1;
                    var started = Stopwatch.GetTimestamp();
                    await materials.LinkBomItemsAsync(subset, oldMaterial, "qa", DateTimeOffset.UtcNow, default, check ? expected : null);
                    if (turn >= 2) (check ? guarded : baseline).Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                output.WriteLine($"热缓存 {count} 行，5 次中位数，原关联 {baseline.Order().ElementAt(2):F2} ms，带事务核对 {guarded.Order().ElementAt(2):F2} ms");
            }
            var last = ids[^1];
            await using var tx = await db.BeginTransactionAsync();
            await db.ExecuteAsync("SELECT id FROM project WHERE id=@project FOR UPDATE", new { project }, tx);
            await db.ExecuteAsync("UPDATE bom_item SET drawing_number='01010000002' WHERE id=@last", new { last }, tx);
            await db.ExecuteAsync("UPDATE bom_material_link SET material_id=@newMaterial WHERE bom_item_id=@last", new { newMaterial, last }, tx);
            await db.ExecuteAsync("DELETE FROM bom_material_link WHERE bom_item_id=@first", new { first = ids[0] }, tx);
            var stale = materials.LinkBomItemsAsync(ids, oldMaterial, "late", DateTimeOffset.UtcNow, default, original);
            await tx.CommitAsync();
            await Assert.ThrowsAsync<PdmConflictException>(() => stale);
            await Assert.ThrowsAsync<PdmConflictException>(() => materials.UnlinkBomItemAsync(last, default, original[^1]));
            Assert.Equal(newMaterial, await db.QuerySingleAsync<Guid>("SELECT material_id FROM bom_material_link WHERE bom_item_id=@last", new { last }));
            Assert.Equal(49, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM bom_material_link"));
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM bom_material_link WHERE linked_by='late'"));
            await materials.LinkBomItemsAsync([ids[0]], oldMaterial, "retry", DateTimeOffset.UtcNow, default, [original[0]]);
            Assert.Equal(50, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM bom_material_link"));
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{settings.Database}`");
        }
    }
}
