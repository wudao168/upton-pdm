using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class ArchiveQueueMySqlTests(ITestOutputHelper output)
{
    [PrivateRepairMySqlFact]
    public async Task PausedQueueCanResumeWithoutStarvingUnrelatedWork()
    {
        var pipe = Environment.GetEnvironmentVariable("UPLM_REPAIR_TEST_PIPE")!;
        var settings = new MySqlConnectionStringBuilder {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe, PipeName = pipe, UserID = "root",
            SslMode = MySqlSslMode.Disabled, GuidFormat = MySqlGuidFormat.Binary16, AllowUserVariables = true
        };
        await using var server = new MySqlConnection(settings.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var directory = await server.QuerySingleAsync<string>("SELECT @@datadir");
        Assert.EndsWith($"/tmp/plm-repair-mysql-{pipe[^32..]}/data", directory.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        var schema = $"repair_test_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            settings.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = settings.ConnectionString });
            await using var db = new MySqlConnection(settings.ConnectionString);
            await db.OpenAsync();
            await db.ExecuteAsync("""
                CREATE TABLE archive_batch_followup(batch_id BINARY(16) PRIMARY KEY, project_id BINARY(16), followup_json JSON, next_attempt_at DATETIME(6), KEY ix_archive_followup_due(next_attempt_at));
                CREATE TABLE project_reference_root(project_id BINARY(16) PRIMARY KEY, reference_snapshot_id BINARY(16));
                CREATE TABLE archive_batch_receipt(batch_id BINARY(16) PRIMARY KEY, result_json JSON);
                CREATE TABLE reference_snapshot(id BINARY(16) PRIMARY KEY, project_id BINARY(16), sha256 CHAR(64));
                CREATE TABLE pdm_system_setting(setting_key VARCHAR(128) PRIMARY KEY, setting_value LONGTEXT);
                CREATE TABLE document(id BINARY(16) PRIMARY KEY, project_id BINARY(16), revision_label VARCHAR(20));
                CREATE TABLE document_version(id BINARY(16) PRIMARY KEY,document_id BINARY(16),revision_label VARCHAR(20),
                    sha256 CHAR(64),property_snapshot_json JSON,created_at DATETIME(6));
                CREATE TABLE release_package(id BINARY(16) PRIMARY KEY,
                    selected_bom_item_ids_json JSON, confirmed_removed_bom_item_ids_json JSON,
                    standard_bom_snapshot_json JSON, non_standard_bom_snapshot_json JSON,
                    mechanical_bom_snapshot_json JSON, electrical_bom_snapshot_json JSON,
                    project_id BINARY(16), package_number VARCHAR(48), state VARCHAR(48), release_scope VARCHAR(48), change_number VARCHAR(48), created_at DATETIME(6), standard_bom_version_id BINARY(16), non_standard_bom_version_id BINARY(16), electrical_bom_version_id BINARY(16));
                CREATE TABLE project_contact_information(project_id BINARY(16) PRIMARY KEY, payload_json JSON);
                CREATE TABLE spare_part(company_id BINARY(16), id BINARY(16), project_id BINARY(16), identity_hash CHAR(64), row_version BIGINT, payload_json JSON, PRIMARY KEY(company_id,id), UNIQUE KEY uq_spare_part_identity(company_id,project_id,identity_hash));
                """);
            var contacts = new MySqlProjectContactInformationRepository(options);
            var repo = new MySqlPdmRepository(options, TimeProvider.System, contacts);
            var project = Guid.NewGuid();
            var other = Guid.NewGuid();
            var package = Guid.NewGuid();
            var wait = new ArchiveBomReleaseWait([package], "正在等待发布流程结束。");
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            await db.ExecuteAsync("""
                INSERT INTO project_reference_root(project_id) VALUES (@project);
                INSERT INTO release_package (id, project_id, package_number, state, release_scope, created_at) VALUES
                (@package,@project,'QA-001','Approval','NonStandardWithDrawing',UTC_TIMESTAMP(6)),
                (@published,@other,'QA-002','Published','NonStandardWithDrawing',UTC_TIMESTAMP(6));
                """, new { project, other, package, published = Guid.NewGuid() });
            var active = Assert.Single(await repo.ListActiveBomLocksAsync(project, default));
            Assert.Equal(project, active.ProjectId);
            Assert.True(PdmWorkflowService.BlocksMechanicalBom(active));
            Assert.Empty(await repo.ListActiveBomLocksAsync(other, default));
            async Task<Guid> Queue(Guid id, bool ready)
            {
                var key = Guid.NewGuid();
                var work = new ArchiveBatchFollowup(new(key, id, "qa", "hash", []), [])
                    { HandoffsComplete = ready, ReleaseWait = ready && id == project ? wait : null };
                await db.ExecuteAsync("INSERT INTO archive_batch_followup VALUES (@key,@id,@body,UTC_TIMESTAMP(6))",
                    new { key, id, body = JsonSerializer.Serialize(work, json) });
                return key;
            }
            for (var i = 0; i < 176; i++) await Queue(project, true);
            var handoff = await Queue(project, false);
            var free = await Queue(other, true);
            var taken = await repo.ListArchiveBatchFollowupsAsync(10, default);
            Assert.Equal([handoff, free], taken.Select(x => x.Receipt.BatchId).ToArray());
            await repo.MarkArchiveHandoffsCompleteAsync(handoff, default);
            await db.ExecuteAsync("INSERT INTO archive_batch_receipt VALUES(@handoff, @body)",
                new { handoff, body = JsonSerializer.Serialize(taken[0].Receipt, json) });
            await repo.FinishArchiveBomFollowupsAsync([taken[0]], null, default, wait);
            Assert.Equal(wait.Message, await repo.FindArchiveBomWarningAsync(project, default));
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 18; i++) Assert.Empty(await repo.ListArchiveBatchFollowupsAsync(10, default));
            output.WriteLine($"审批锁定，18 轮共领取 0 项，耗时 {sw.Elapsed.TotalMilliseconds:F1} ms。");
            await db.ExecuteAsync("UPDATE release_package SET state='Rejected' WHERE project_id=@project", new { project });
            var groups = await Task.WhenAll(repo.ListArchiveBatchFollowupsAsync(10, default), repo.ListArchiveBatchFollowupsAsync(10, default));
            var seen = groups.SelectMany(x => x).Select(x => x.Receipt.BatchId).ToHashSet();
            Assert.Equal(20, seen.Count);
            for (var i = 0; i < 16; i++)
                foreach (var work in await repo.ListArchiveBatchFollowupsAsync(10, default))
                    Assert.True(seen.Add(work.Receipt.BatchId));
            Assert.Equal(177, seen.Count);
            Assert.Contains(handoff, seen);
            Assert.DoesNotContain(free, seen);
            await VerifyUnitWaitAsync(db, repo, new MySqlPdmRepository(options, TimeProvider.System, contacts), json);
            var company = Guid.NewGuid();
            ISparePartStore store = repo;
            SparePart Part(string code) => new(Guid.NewGuid(), project, code, "", code, "A", "", "件", 1, "Spare", false, "", "", "", null, null, null, []);
            var a = Part("A"); var b = Part("B");
            Assert.Equal(2, await store.AddAsync(company, [a,b], default));
            await store.SaveAsync(company, a with { Identity = "CODE", MaterialCode = "CODE" }, default);
            Assert.Equal(0, await store.AddAsync(company, [Part("CODE")], default));
            await Assert.ThrowsAsync<PdmConflictException>(() => store.SaveAsync(company, b with { Identity = "CODE" }, default));
            await Assert.ThrowsAsync<PdmConflictException>(() => store.SaveAsync(company, a, default));
            Assert.Equal(b.Identity, (await store.FindAsync(company, b.Id, default))!.Identity);
            Assert.Equal(1, await store.AddAsync(Guid.NewGuid(), [Part("CODE")], default));
            var roots = Enumerable.Range(0, 176).Select(_ => Guid.NewGuid()).ToArray();
            await db.ExecuteAsync("INSERT INTO project_contact_information VALUES (@id,@body)",
                roots.Select(id => new { id, body = JsonSerializer.Serialize(new ProjectContactInformation(id, "测试资料"), json) }));
            _ = await repo.FindProjectContactsAsync(roots, default);
            _ = await repo.FindProjectContactInformationAsync(roots[0], default);
            for (int round = 0; round < 3; round++)
            {
                sw.Restart();
                foreach (var root in roots)
                    Assert.Equal(root, (await repo.FindProjectContactInformationAsync(root, default))!.ProjectId);
                var before = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                var all = await repo.FindProjectContactsAsync(roots, default);
                foreach (var id in roots) Assert.Equal(id, all[id].ProjectId);
                output.WriteLine($"176 个主项目，同实例预热后，逐项 {before:F1} ms，批量 {sw.Elapsed.TotalMilliseconds:F1} ms。");
            }
        }
        finally { await server.ExecuteAsync($"DROP DATABASE `{schema}`"); }
    }

    private async Task VerifyUnitWaitAsync(MySqlConnection db, MySqlPdmRepository repo, MySqlPdmRepository restarted,
        JsonSerializerOptions json)
    {
        var project = Guid.NewGuid();
        var doc = Guid.NewGuid();
        var version = Guid.NewGuid();
        var snapshot = Guid.NewGuid();
        var digest = new string('a',64);
        await db.ExecuteAsync("""
            INSERT INTO project_reference_root VALUES (@project,@snapshot);
            INSERT INTO reference_snapshot VALUES (@snapshot,@project,@digest);
            INSERT INTO document VALUES (@doc,@project,'W1');
            INSERT INTO document_version VALUES (@version,@doc,'W1',@digest,JSON_OBJECT('单位','10'),UTC_TIMESTAMP(6));
            INSERT INTO pdm_system_setting VALUES ('bom_unit_property','单位');
            """,new { project,doc,snapshot,version,digest });
        var source = Assert.Single(await repo.ListBomSourceVersionPropertiesAsync([doc], default));
        Assert.Equal(version, source.VersionId);
        Assert.Equal(digest, source.Sha256);
        Assert.Equal("10",source.PropertySnapshot["单位"]);
        var wait = new ArchiveBomUnitWait(snapshot, digest, doc, version, "W1", "默认配置", "单位",
            U9UnitCatalog.BomUnitRuleVersion, "计量单位待核实") { SourceSha256 = digest, CurrentRevision = "W1" };
        async Task<Guid> Enqueue(Guid projectId)
        {
            var id = Guid.NewGuid();
            var receipt = new ArchiveBatchReceipt(id, projectId, "qa", "hash", []) { FollowupPending = true };
            await db.ExecuteAsync("""
                INSERT INTO archive_batch_receipt VALUES (@id,@receipt);
                INSERT INTO archive_batch_followup VALUES (@id,@projectId,@work,UTC_TIMESTAMP(6));
                """,new { id,projectId,receipt=JsonSerializer.Serialize(receipt,json),
                    work=JsonSerializer.Serialize(ArchiveBatchFollowup.Create(receipt,[]),json) });
            return id;
        }
        var batch = await Enqueue(project);
        var claimed = Assert.Single(await repo.ListArchiveBatchFollowupsAsync(1,default));
        Assert.Equal(batch,claimed.Receipt.BatchId);
        // 核对回执与任务在第二条语句失败时一并回滚。
        await db.ExecuteAsync("""
            CREATE TRIGGER unit_wait_failure BEFORE UPDATE ON archive_batch_followup FOR EACH ROW
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='模拟等待写入失败'
            """);
        await Assert.ThrowsAsync<MySqlException>(() => repo.FinishArchiveBomFollowupsAsync([claimed],wait,default));
        await db.ExecuteAsync("DROP TRIGGER unit_wait_failure");
        Assert.Null((await repo.FindArchiveBatchAsync(batch,default))!.BomUpdateError);
        Assert.Null(await repo.FindArchiveBomUnitWaitAsync(project,default));
        await repo.FinishArchiveBomFollowupsAsync([claimed],wait,default);
        await repo.FinishArchiveBomFollowupsAsync([claimed],null,default);
        Assert.Equal(wait,await restarted.FindArchiveBomUnitWaitAsync(project,default));
        var pending = (await restarted.FindArchiveBatchAsync(batch,default))!;
        Assert.Equal(wait.Message,pending.BomUpdateError);
        Assert.Equal("hash",pending.RequestHash);
        Assert.True(pending.FollowupPending);
        var clock = Stopwatch.StartNew();
        for (var i=0;i<18;i++) Assert.Empty(await restarted.ListArchiveBatchFollowupsAsync(1,default));
        output.WriteLine($"等待单位核对，重建仓储后 18 轮共领取 0 项，耗时 {clock.Elapsed.TotalMilliseconds:F1} ms。");
        var free = await Enqueue(Guid.NewGuid());
        Assert.Equal(free,Assert.Single(await restarted.ListArchiveBatchFollowupsAsync(1,default)).Receipt.BatchId);
        async Task<ArchiveBatchFollowup> ClaimOnce()
        {
            var results = await Task.WhenAll(repo.ListArchiveBatchFollowupsAsync(1,default),restarted.ListArchiveBatchFollowupsAsync(1,default));
            var item = Assert.Single(results.SelectMany(list=>list));
            Assert.Equal(batch,item.Receipt.BatchId);
            Assert.True(item.HandoffsComplete);
            return item;
        }
        await db.ExecuteAsync("UPDATE document SET revision_label='W2' WHERE id=@doc",new { doc });
        await repo.FinishArchiveBomFollowupsAsync([await ClaimOnce()], wait with { CurrentRevision = "W2" }, default);
        Assert.Empty(await repo.ListArchiveBatchFollowupsAsync(1,default));
        await db.ExecuteAsync("UPDATE document SET revision_label='W1' WHERE id=@doc",new { doc });
        await repo.FinishArchiveBomFollowupsAsync([await ClaimOnce()], wait with { RuleVersion = 0 }, default);
        await repo.FinishArchiveBomFollowupsAsync([await ClaimOnce()], wait with { SourceVersionId = Guid.NewGuid() }, default);
        await repo.FinishArchiveBomFollowupsAsync([await ClaimOnce()], wait with { SnapshotSha256 = new string('b',64) }, default);
        await repo.FinishArchiveBomFollowupsAsync([await ClaimOnce()], wait with { SnapshotId = Guid.NewGuid() }, default);
        await repo.FinishArchiveBomFollowupsAsync([await ClaimOnce()], wait, default);
        Assert.Empty(await repo.ListArchiveBatchFollowupsAsync(1,default));
        var mapping = new BomPropertyMapping("unit","单位","核实单位",BomPropertyMappingCatalog.SolidWorksSource,true);
        await db.ExecuteAsync("INSERT INTO pdm_system_setting VALUES ('bom_property_mappings',@body)",
            new { body = JsonSerializer.Serialize(new[] { mapping }, json) });
        var retry = await ClaimOnce();
        await restarted.FinishArchiveBomFollowupsAsync([retry],null,default);
        var done = (await repo.FindArchiveBatchAsync(batch,default))!;
        Assert.False(done.FollowupPending);
        Assert.Null(done.BomUpdateError);
        Assert.Null(await repo.FindArchiveBomUnitWaitAsync(project,default));
        Assert.Equal("hash",done.RequestHash);
    }
}

public sealed class PrivateRepairMySqlFactAttribute : FactAttribute
{
    public PrivateRepairMySqlFactAttribute()
    {
        if (!Regex.IsMatch(Environment.GetEnvironmentVariable("UPLM_REPAIR_TEST_PIPE") ?? "", "^UPLM_REPAIR_QA_[a-f0-9]{32}$"))
            Skip = "需要本机隔离验证库的命名管道。";
    }
}
