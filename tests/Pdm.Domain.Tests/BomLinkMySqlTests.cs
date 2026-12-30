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
    private async Task VerifyApprovalWritebackAsync(Guid project, Guid master, MySqlPdmRepository repository,
        MySqlMaterialRepository materials, MySqlConnection db)
    {
        const string code = "01010000001";
        await db.ExecuteAsync("UPDATE material_master SET u9_sync_confirmed=0,u9_item_code=NULL,sync_status='PreviewReady' WHERE id=@master", new { master });
        var rows = Enumerable.Range(1, 48).Select(n => new BomItem(Guid.NewGuid(), project, BomKind.Standard, n, "",
            "待回填" + n, 1, "001", null, "QA-" + n, "W1", false) { Brand = "TEST" }).ToArray();
        await repository.ReplaceBomAsync(project, BomKind.Standard, rows, default);
        var source = await repository.GetBomAsync(project, BomKind.Standard, default);
        Assert.Equal(project, await materials.FindMaterialSourceProjectAsync(source[0].Id, default));
        Assert.Null(await materials.FindMaterialSourceProjectAsync(Guid.NewGuid(), default));
        var apps = new List<MaterialCodeApplication>();
        foreach (var item in source)
            apps.Add(await materials.CreateMaterialCodeApplicationAsync(new(Guid.NewGuid(), project, item.Id,
                MaterialCodeApplicationStatus.Pending, "request", DateTimeOffset.UtcNow, null, null, null, null, null, 1), default));

        Task<MaterialCodeApplication> Decide(int index, long version, BomItem? target) =>
            materials.DecideMaterialCodeApplicationAsync(apps[index].Id, version, MaterialCodeApplicationStatus.Approved, "qa",
                "同意", master, code, DateTimeOffset.UtcNow, default, writeback: target is null ? null : new(target, repository));
        // 晚到的审批版本、错误的行绑定均须回滚同一事务内的料号更新。
        await Assert.ThrowsAsync<PdmConflictException>(() => Decide(0, 2, source[0]));
        await Assert.ThrowsAsync<PdmConflictException>(() => Decide(0, 1, source[1]));
        Assert.All(await repository.GetBomAsync(project, BomKind.Standard, default), row => Assert.Empty(row.DrawingNumber));
        Assert.Equal(MaterialCodeApplicationStatus.Pending, (await materials.FindMaterialCodeApplicationAsync(apps[0].Id, default))!.Status);

        var before = new List<double>();
        var after = new List<double>();
        var checks = new List<double>();
        var codes = Enumerable.Range(1, 47).Select(n => $"QA-{n}").Append(code).ToArray();
        for (var n = 0; n < 20; ++n)
        {
            var start = Stopwatch.GetTimestamp();
            var decision = await Decide(n, 1, n % 2 == 0 ? null : source[n]);
            (n % 2 == 0 ? before : after).Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Assert.Equal(MaterialCodeApplicationStatus.Approved, decision.Status);
            start = Stopwatch.GetTimestamp();
            Assert.Equal(code, Assert.Single(await materials.FindUnconfirmedApplicationCodesAsync(codes, default)));
            checks.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        output.WriteLine($"48 行热缓存，审批事务不回填 {before.Order().ElementAt(5):F2} ms，同事务回填 {after.Order().ElementAt(5):F2} ms，各 10 次；48 个料号批查 {checks.Order().ElementAt(10):F2} ms，20 次。");
        var afterRows = (await repository.GetBomAsync(project, BomKind.Standard, default)).ToDictionary(row => row.Id);
        for (var n = 0; n < 20; ++n) Assert.Equal(n % 2 == 0 ? "" : code, afterRows[source[n].Id].DrawingNumber);
        var changed = source[20];
        await repository.UpdateBomMaterialCodeAsync(project, changed.Id, "01010000002", default);
        await Assert.ThrowsAsync<PdmConflictException>(() => Decide(20, 1, changed));
        Assert.Equal("01010000002", (await repository.FindBomItemAsync(project, changed.Id, default))!.DrawingNumber);
        Assert.Equal(MaterialCodeApplicationStatus.Pending, (await materials.FindMaterialCodeApplicationAsync(apps[20].Id, default))!.Status);
        await db.ExecuteAsync("UPDATE material_master SET u9_sync_confirmed=1,u9_item_code=material_code,sync_status='Succeeded' WHERE id=@master", new { master });
        Assert.Empty(await materials.FindUnconfirmedApplicationCodesAsync(codes, default));

        var detachedSource = source[21];
        var snapshot = MaterialCodeRequestSnapshot.Capture(detachedSource);
        var detached = await materials.CreateMaterialCodeApplicationAsync(new(Guid.NewGuid(), project, detachedSource.Id,
            MaterialCodeApplicationStatus.Pending, "request", DateTimeOffset.UtcNow, null, null, null, null, null, 1)
        {
            RequestSnapshot = snapshot,
            ProjectCode = "LINK-QA",
            ProjectName = "隔离验收"
        }, default);
        await db.ExecuteAsync("DELETE FROM bom_item WHERE id=@id", new { id = detachedSource.Id });
        var retained = Assert.IsType<MaterialCodeApplication>(await materials.FindMaterialCodeApplicationAsync(detached.Id, default));
        Assert.Equal(snapshot, retained.RequestSnapshot);
        Assert.Equal(detachedSource.Id, retained.BomItemId);
        Assert.Equal("LINK-QA", retained.ProjectCode);
        Assert.Equal(MaterialCodeApplicationStatus.Pending, retained.Status);
        await materials.DecideMaterialCodeApplicationAsync(retained.Id, retained.RowVersion, MaterialCodeApplicationStatus.Approved,
            "qa", "独立审批", master, code, DateTimeOffset.UtcNow, default);
        Assert.Contains(await materials.ListApprovedMaterialCodeApplicationsForMaterialAsync(master, default),
            item => item.Id == retained.Id && item.RequestSnapshot == snapshot);
    }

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
            Assert.Equal(project, await materials.FindMaterialSourceProjectAsync(original[0].Id, default));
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
            await VerifyApprovalWritebackAsync(project, oldMaterial, repository, materials, db);
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{settings.Database}`");
        }
    }
}
