using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class MaterialBrandMySqlTests
{
    [PrivateBomMySqlFact]
    public async Task AliasSearchPreservesSourceAndDraftDoesNotEnterCatalog()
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
        settings.Database = $"brand_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{settings.Database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci");
        try
        {
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = settings.ConnectionString });
            await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System).RunAsync(default);
            await using var db = new MySqlConnection(settings.ConnectionString);
            await db.OpenAsync();
            const string insert = """
                INSERT INTO material_master(id,material_code,name,material_kind,supply_mode,unit_code,brand,specification,
                    approval_status,sync_status,created_by,created_at,updated_by,updated_at,row_version,source_system,master_owner,category_code)
                VALUES(@id,@code,@name,'Electrical','Purchase','001',@brand,@model,@status,'PreviewReady',
                    'qa',UTC_TIMESTAMP(6),'qa',UTC_TIMESTAMP(6),1,@source,@source,'0101')
                """;
            var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
            await db.ExecuteAsync(insert, new[] {
                new { id=ids[0], code="01010009123", name="PLC", brand="西门子", model="QA-A", status="Approved", source="U9C" },
                new { id=ids[1], code="01010009124", name="触点", brand="SIEMENS", model="QA-B", status="Approved", source="U9C" },
                new { id=ids[2], code="01010009125", name="检测", brand="new-draft", model="QA-C", status="Draft", source="Pdm" },
                new { id=ids[3], code="01010009126", name="检测", brand="u9-added", model="QA-D", status="Approved", source="U9C" },
            });
            var brands = new MySqlMaterialBrandRepository(options);
            Assert.Equal("SIEMENS", (await brands.FindAsync("西门子", default))!.Name);
            Assert.Equal("U9-ADDED", (await brands.FindAsync("u9-added", default))!.Name);
            Assert.Null(await brands.FindAsync("new-draft", default));
            Assert.DoesNotContain(await brands.ListAsync(default), x => x.Name == "西门子");
            var materials = new MySqlMaterialRepository(options);
            var keyword = await materials.ListMaterialPageAsync("西门子 QA-B", null, null, false, 1, 20, default);
            Assert.Equal(ids[1], Assert.Single(keyword.Items).Id);
            var filtered = await materials.ListMaterialPageAsync(null, null, "西门子", false, 1, 20, default);
            Assert.Equal(2, filtered.Total);
            Assert.All(filtered.Items, item => Assert.Equal("SIEMENS", item.DisplayBrand));
            var duplicates = await materials.FindMaterialsByDuplicateFieldsAsync(null, "QA-A", "SIEMENS", ["Specification","Brand"], default);
            Assert.Equal(ids[0], Assert.Single(duplicates).Id);
            Assert.Equal("西门子", await db.QuerySingleAsync<string>("SELECT brand FROM material_master WHERE id=@id", new { id=ids[0] }));
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM u9_material_sync_task"));
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{settings.Database}`");
        }
    }
}
