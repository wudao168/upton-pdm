using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class HistoricalBomJobTests(ITestOutputHelper output) : IDisposable
{
    private static readonly Guid Company = Guid.Parse("70000000-0000-0000-0000-000000000001");
    private readonly InMemoryPdmRepository repo = BusinessTestRepository.Create(TimeProvider.System);
    private readonly BomHeaderServiceTests.AvailableCodeClient source = new();
    private readonly HistoricalBomQuery query = new(Company);
    private HistoricalBomService history = null!;
    private HistoricalBomJobs Jobs => new(repo, history, TimeProvider.System);
    public void Dispose() => TenantContext.Clear();

    private static Task<CurrentTenant> Resolve(UserAccount user, Guid company, CancellationToken ct) =>
        Task.FromResult(new CurrentTenant(user.Id, company, Company, user.Username, user.EffectiveRoleCode, false, new HashSet<string>()));

    private async Task<HistoricalBomStart> PrepareAsync(int count, int size = 60)
    {
        var materials = new InMemoryMaterialRepository(TimeProvider.System, repo);
        history = new(repo, materials, source, new BomHeaderServiceTests.TestProtector(), TimeProvider.System);
        var org = (await ((IPdmRepository)repo).ListActiveProjectOrganizationsAsync(default)).Single(x => x.Id == Company);
        var projects = Enumerable.Range(0, count).Select(i =>
        {
            var id = Guid.NewGuid();
            return new Project(id, $"P{701791+i}", "设备", "admin", "V", "R", true)
            { OrganizationId = Company, RootProjectId = id, BomItemCategoryCode = "0302", ResponsibleUsers = ["admin"] };
        }).ToArray();
        await repo.ImportHistoricalProjectsAsync(projects, org, false, default);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:test-secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", DateTimeOffset.UtcNow,
            UnitCodeMappings: new Dictionary<string,string>()), default);
        static U9ItemReference Item(string code, string name, string spec) =>
            new(code, code, name, spec, code[..4], U9UnitCode: "001")
            { CreationAttributes = new Dictionary<string,string?> { ["Effective.IsEffective"] = "true" } };
        source.History = new(projects.SelectMany((p, i) => new[] { Item($"0302{i:D7}", "设备", p.Code),
                Item($"0201{i:D7}", "机械外购件合集", p.Code) }).ToArray(),
            projects.Select((_, i) => new HistoricalBomEdge($"0302{i:D7}", "A1", $"0201{i:D7}", true)).ToArray());
        return new(Company, null, "preview", projects.Select(p => new HistoricalBomSelection(p.Id)).ToArray(), size);
    }

    [Fact]
    public async Task PreviewIsReadOnlyAndRetryOnlyRunsChangedProject()
    {
        TenantContext.Set(await Resolve((await repo.FindUserAsync("admin", default))!, Company, default));
        var request = await PrepareAsync(3, 2);
        var progress = await Jobs.StartAsync(request, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => Jobs.StartAsync(request, default));
        Assert.Equal("paused", (await Jobs.QueryAsync(query, progress.Id, "pause", default))!.Status);
        Assert.False(await Jobs.ProcessNextAsync(Resolve, default));
        var resumed = (await Jobs.QueryAsync(query, progress.Id, "resume", default))!;
        Assert.True(await Jobs.ProcessNextAsync(Resolve, default));
        var first = (await Jobs.QueryAsync(query with { KnownVersion = resumed.Version, Incremental = true }, progress.Id, null, default))!;
        Assert.True(first.Incremental);
        Assert.Equal(2, first.Rows!.Length);
        Assert.Null((await Jobs.QueryAsync(query with { KnownVersion = first.Version }, first.Id, null, default))!.Rows);
        Assert.True(await Jobs.ProcessNextAsync(Resolve, default));
        var preview = (await Jobs.QueryAsync(query, null, null, default))!;
        Assert.Equal("completed", preview.Status);
        Assert.All(preview.Rows!, row => Assert.Equal("partial", row.State));
        foreach (var item in request.Projects) Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(item.ProjectId, default));
        var confirmed = request with { Action = "confirm", BatchSize = 3,
            Projects = preview.Rows!.Select(r => new HistoricalBomSelection(r.ProjectId, r.Stamp)).ToArray() };
        var original = source.History;
        source.History = original with { Items = original.Items.Skip(1).ToArray() };
        var created = await Jobs.StartAsync(confirmed, default);
        Assert.True(await Jobs.ProcessNextAsync(Resolve, default));
        var result = (await Jobs.QueryAsync(query, created.Id, null, default))!;
        Assert.Equal("failed", result.Status);
        Assert.Equal(2, result.Succeeded);
        Assert.Equal(1, result.Failed);
        Assert.Equal("P701791", Assert.Single(result.Rows!, r => r.State == "failed").ProjectCode);
        source.History = original;
        Assert.Equal(2, (await Jobs.QueryAsync(query, created.Id, "retry", default))!.Processed);
        Assert.True(await Jobs.ProcessNextAsync(Resolve, default));
        var done = (await Jobs.QueryAsync(query, created.Id, null, default))!;
        Assert.Equal("completed", done.Status);
        Assert.All(done.Rows!, row => Assert.Equal("done", row.State));
        foreach (var item in confirmed.Projects)
        {
            Assert.Equal(2, (await repo.ListProjectBomHeaderBindingsAsync(item.ProjectId, default)).Count);
            Assert.Single(await repo.ListProjectAuditAsync(item.ProjectId, 100, default), e => e.Action == "bom.header.history.sync");
        }
    }

    [Fact]
    public async Task RejectsOutsideScopesAndRevocationStopsAlreadySubmittedConfirmation()
    {
        TenantContext.Set(await Resolve((await repo.FindUserAsync("admin", default))!, Company, default));
        var request = await PrepareAsync(2);
        await Assert.ThrowsAsync<PdmRuleException>(() => Jobs.StartAsync(request with { BatchSize = 61 }, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => Jobs.StartAsync(request with { Action = "confirm" }, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Jobs.StartAsync(request with { ProjectId = request.Projects[0].ProjectId }, default));
        var rows = await history.RunAsync(new(Company, request.Projects), false, "admin", UserRole.Administrator, default);
        var created = await Jobs.StartAsync(request with { Action = "confirm",
            Projects = rows.Select(r => new HistoricalBomSelection(r.ProjectId, r.Stamp)).ToArray() }, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Jobs.QueryAsync(new(Guid.NewGuid()), created.Id, null, default));
        var actor = TenantContext.Current!;
        await PermissionTestUsers.Ensure(repo, ("other", UserRole.Administrator));
        TenantContext.Set(await Resolve((await repo.FindUserAsync("other", default))!, Company, default));
        Assert.Null(await Jobs.QueryAsync(query, null, null, default));
        await Assert.ThrowsAsync<PdmNotFoundException>(() => Jobs.QueryAsync(query, created.Id, "pause", default));
        TenantContext.Set(actor);
        await PermissionTestUsers.Revoke(repo, "Administrator", PermissionCodes.HistoricalBomSync);
        Assert.True(await Jobs.ProcessNextAsync(Resolve, default));
        Assert.Equal("failed", (await repo.FindHistoryJobAsync(Company, actor.UserId, null, created.Id, default))!.Status);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Jobs.QueryAsync(query, created.Id, null, default));
        foreach (var item in request.Projects) Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(item.ProjectId, default));
    }

    [Fact]
    public async Task PauseDuringClaimAndRecoverExpiredBatch()
    {
        TenantContext.Set(await Resolve((await repo.FindUserAsync("admin", default))!, Company, default));
        var request = await PrepareAsync(2, 1);
        var created = await Jobs.StartAsync(request, default);
        var actor = TenantContext.Current!;
        Assert.True(await Jobs.ProcessNextAsync(async (u, c, ct) =>
        {
            TenantContext.Set(actor);
            Assert.Equal("pausing", (await Jobs.QueryAsync(query, created.Id, "pause", ct))!.Status);
            Assert.False(await Jobs.ProcessNextAsync(Resolve, ct));
            return await Resolve(u, c, ct);
        }, default));
        var paused = (await Jobs.QueryAsync(query, created.Id, null, default))!;
        Assert.Equal("paused", paused.Status);
        Assert.Equal(1, paused.Processed);
        await Jobs.QueryAsync(query, created.Id, "resume", default);
        var job = (await repo.PendingHistoryJobAsync(DateTimeOffset.UtcNow, default))!;
        var stale = job with { Status = "running", Version = job.Version + 1, LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(-1) };
        Assert.True(await repo.SaveHistoryJobAsync(stale, null, null, false, null, default));
        Assert.True(await Jobs.ProcessNextAsync(Resolve, default));
        Assert.Equal(2, (await Jobs.QueryAsync(query, created.Id, null, default))!.Succeeded);
        Assert.False(await Jobs.ProcessNextAsync(Resolve, default));
    }

    [Fact]
    public async Task CompareLegacyAndResumableRuns()
    {
        TenantContext.Set(await Resolve((await repo.FindUserAsync("admin", default))!, Company, default));
        var request = await PrepareAsync(601);
        foreach (var warm in new[] { false, true })
        {
            var watch = Stopwatch.StartNew();
            foreach (var batch in request.Projects.Chunk(request.BatchSize))
                await history.RunAsync(new(Company, batch), false, "admin", UserRole.Administrator, default);
            var baseline = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var job = await Jobs.StartAsync(request, default);
            var start = watch.Elapsed.TotalMilliseconds;
            var batches = 0;
            while (await Jobs.ProcessNextAsync(Resolve, default)) batches++;
            var execution = watch.Elapsed.TotalMilliseconds;
            var final = (await Jobs.QueryAsync(query, job.Id, null, default))!;
            var total = watch.Elapsed.TotalMilliseconds;
            Assert.Equal(11, batches);
            Assert.Equal(request.Projects.Length, final.Succeeded);
            output.WriteLine($"内存库、模拟 U9，预热={warm}，601 项，11 批，结果 {JsonSerializer.SerializeToUtf8Bytes(final).Length} B。原分批 {baseline:F1} ms，后台共 {total:F1} ms，入队 {start:F1}、处理 {execution-start:F1}、读取 {total-execution:F1} ms。");
        }
    }

    [PrivateHistoryJobFact]
    public async Task MySqlMigrationConcurrentClaimAndResumableResults()
    {
        var pipe = Environment.GetEnvironmentVariable(PrivateHistoryJobFactAttribute.Variable)!;
        var db = new MySqlConnectionStringBuilder
        {
            Server = ".", UserID = "root", PipeName = pipe, ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
            GuidFormat = MySqlGuidFormat.Binary16, AllowUserVariables = true, SslMode = MySqlSslMode.Disabled
        };
        await using var sql = new MySqlConnection(db.ConnectionString);
        await sql.OpenAsync();
        Assert.Equal(1, await sql.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var directory = await sql.QuerySingleAsync<string>("SELECT @@datadir");
        Assert.EndsWith($"/tmp/history-jobs-{pipe[^32..]}/data", directory.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        db.Database = $"jobs_{Guid.NewGuid():N}";
        await sql.ExecuteAsync($"CREATE DATABASE `{db.Database}`");
        var opts = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = db.ConnectionString });
        var runner = new MySqlMigrationRunner(opts, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
        await runner.RunAsync(default);
        await runner.RunAsync(default);
        var store = new MySqlPdmRepository(opts, TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        var job = new HistoricalBomJob(Guid.NewGuid(), Company, null, Guid.NewGuid(), "admin", "preview", 60, 601, now);
        var inputs = Enumerable.Range(1, job.Total).Select(i => new HistoricalBomInput(new(Guid.NewGuid(), null,
            new() { ["Master"] = "03020004716" }), $"P{701790+i}", $"设备 {i}")).ToArray();
        var entry = new AuditEntry(Guid.NewGuid(), now, job.Actor, "bom.header.history.job.start", nameof(HistoricalBomJob), job.Id.ToString(), "测试核对");
        var watch = Stopwatch.StartNew();
        Assert.True(await store.SaveHistoryJobAsync(job, inputs, null, false, entry, default));
        var created = watch.Elapsed.TotalMilliseconds;
        Assert.False(await store.SaveHistoryJobAsync(job with { Id = Guid.NewGuid() }, inputs, null, false, null, default));
        Assert.Equal(job, await store.FindHistoryJobAsync(Company, job.UserId, null, null, default));
        Assert.Null(await store.FindHistoryJobAsync(Company, Guid.NewGuid(), null, job.Id, default));
        Assert.Equal(job, await store.PendingHistoryJobAsync(now.AddSeconds(1), default));
        Assert.Equal(inputs.Select(i => i.Selection.ProjectId), await store.HistoryJobIdsAsync(job.Id, default));
        var claim = job with { Version = 2, Status = "running", LeaseUntil = now.AddMinutes(5) };
        var concurrent = await Task.WhenAll(Enumerable.Range(1,4).Select(_ => store.SaveHistoryJobAsync(claim, null, null, false, null, default)));
        Assert.Single(concurrent, result => result);
        Assert.Null(await store.PendingHistoryJobAsync(now, default));
        Assert.Equal(claim, await store.PendingHistoryJobAsync(now.AddMinutes(6), default));
        watch.Restart();
        var current = claim;
        for (var i = 0; i < job.Total; i += job.BatchSize)
        {
            var batch = await store.NextHistoryInputsAsync(job.Id, job.BatchSize, default);
            Assert.Equal("03020004716", batch[0].Selection.Choices!["Master"]);
            var results = batch.Select(p => new HistoricalBomRow(p.Selection.ProjectId, p.ProjectCode, p.Name,
                p.ProjectCode == "P701791" ? "failed" : "ready", "核对", [], [], 0, null)).ToArray();
            current = current with { Version = current.Version+1, Processed = current.Processed + batch.Length, Failed = 1 };
            Assert.True(await store.SaveHistoryJobAsync(current, null, results, false, null, default));
        }
        var processed = watch.Elapsed.TotalMilliseconds;
        var rows = await store.HistoryJobRowsAsync(job.Id, 0, current.Version, default);
        Assert.Equal(601, rows.Length);
        Assert.Equal("设备 601", rows[^1].Name);
        var read = watch.Elapsed.TotalMilliseconds - processed;
        Assert.Single(await store.HistoryJobRowsAsync(job.Id, current.Version - 1, current.Version, default));
        Assert.True(await store.SaveHistoryJobAsync(current with { Version = current.Version+1, Status = "queued", Failed = 0,
            Processed = 600, LeaseUntil = null }, null, null, true, null, default));
        Assert.Equal("P701791", Assert.Single(await store.NextHistoryInputsAsync(job.Id, 60, default)).ProjectCode);
        Assert.True(await store.SaveHistoryJobAsync(current with { Version = current.Version+2, Status = "failed",
            LeaseUntil = null }, null, null, false, null, default));
        output.WriteLine($"隔离 MySQL 601 项，11 批，首轮入队 {created:F1} ms，读写批次共 {processed:F1} ms，读取 {read:F1} ms。");
        await VerifySqlQueueAsync(opts);
    }

    private async Task VerifySqlQueueAsync(IOptions<PdmDatabaseOptions> opts)
    {
        await using var db = new MySqlConnection(opts.Value.ConnectionString);
        await db.OpenAsync();
        var projects = Enumerable.Range(0, 2871).Select(i => new { Id = Guid.NewGuid(), Code = $"P{701791+i}" }).ToArray();
        var rights = await repo.GetAuthorizationSettingsAsync(default);
        await db.ExecuteAsync("""
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('authorization_center_v1',@Rights,UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE setting_value=@Rights,updated_at=UTC_TIMESTAMP(6);
            INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,
                updated_at,organization_id,bom_item_category_code)
            SELECT UUID_TO_BIN(j.pid),j.pcode,'隔离设备','jobs-test','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),@Company,'0302'
            FROM JSON_TABLE(@Items,'$[*]' COLUMNS(pid CHAR(36) PATH '$.Id',pcode VARCHAR(20) PATH '$.Code')) AS j;
            INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json)
            SELECT UUID_TO_BIN(UUID()),UTC_TIMESTAMP(6),'jobs-test','project.history.import','Project',BIN_TO_UUID(id),JSON_OBJECT()
            FROM project WHERE owner='jobs-test' AND organization_id=@Company
            """, new { Rights = JsonSerializer.Serialize(rights, JsonSerializerOptions.Web), Company, Items = JsonSerializer.Serialize(projects) });
        var store = new MySqlPdmRepository(opts, TimeProvider.System);
        var user = new UserAccount(Guid.NewGuid(), "jobs-test", "任务验收", "unused", UserRole.Administrator, true, CompanyId: Company);
        await store.CreateUserAsync(user, default);
        TenantContext.Set(await Resolve(user, Company, default));
        var materials = new InMemoryMaterialRepository(TimeProvider.System, store);
        var config = new U9MaterialIntegrationConfiguration("http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:test-secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, user.Username, DateTimeOffset.UtcNow,
            UnitCodeMappings: new Dictionary<string,string>());
        await materials.SaveIntegrationConfigurationAsync(config, default);
        var service = new HistoricalBomService(store, materials, source, new BomHeaderServiceTests.TestProtector(), TimeProvider.System);
        var jobs = new HistoricalBomJobs(store, service, TimeProvider.System);
        var request = new HistoricalBomStart(Company, null, "preview", projects.Select(p => new HistoricalBomSelection(p.Id)).ToArray());
        var batches = request.Projects.Chunk(request.BatchSize).ToArray();
        void SourceBatch(int index)
        {
            static U9ItemReference Item(string code, string name, string spec) => new(code, code, name, spec, code[..4], U9UnitCode: "001")
                { CreationAttributes = new Dictionary<string,string?> { ["Effective.IsEffective"] = "true" } };
            var specs = projects.Skip(index*60).Take(60).Select(p => p.Code).ToArray();
            source.History = new(specs.SelectMany(p => new[] { Item("03020" + p[1..], "设备", p), Item("02010" + p[1..], "机械外购件合集", p) }).ToArray(),
                specs.Select(p => new HistoricalBomEdge("03020" + p[1..], "A1", "02010" + p[1..], true)).ToArray());
        }
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < batches.Length; i++)
        {
            SourceBatch(i);
            var result = await service.RunAsync(new(Company,batches[i]), false, user.Username, user.Role, default);
            Assert.All(result, row => Assert.Equal("partial", row.State));
        }
        var baseline = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        var current = await jobs.StartAsync(request, default);
        var enqueue = watch.Elapsed.TotalMilliseconds;
        double polls = 0;
        for (var i = 0; i < batches.Length; i++)
        {
            SourceBatch(i);
            if (i == 1) await materials.SaveIntegrationConfigurationAsync(config with { OrganizationCode = "9" }, default);
            if (i == 2) await materials.SaveIntegrationConfigurationAsync(config, default);
            Assert.True(await jobs.ProcessNextAsync(Resolve, default));
            var read = watch.Elapsed.TotalMilliseconds;
            current = (await jobs.QueryAsync(query with { Incremental = true, KnownVersion = current.Version }, current.Id, null, default))!;
            polls += watch.Elapsed.TotalMilliseconds - read;
            Assert.True(current.Incremental);
            Assert.Equal(batches[i].Length, current.Rows!.Length);
        }
        var processed = watch.Elapsed.TotalMilliseconds - enqueue - polls;
        Assert.Equal(60, current.Failed);
        Assert.Equal("failed", current.Status);
        var retryStart = watch.Elapsed.TotalMilliseconds;
        var retry = (await jobs.QueryAsync(query, current.Id, "retry", default))!;
        Assert.Equal(2811, retry.Processed);
        Assert.Equal("paused", (await jobs.QueryAsync(query, current.Id, "pause", default))!.Status);
        Assert.False(await jobs.ProcessNextAsync(Resolve, default));
        jobs = new HistoricalBomJobs(new MySqlPdmRepository(opts, TimeProvider.System), service, TimeProvider.System);
        await jobs.QueryAsync(query, current.Id, "resume", default);
        SourceBatch(1);
        Assert.True(await jobs.ProcessNextAsync(Resolve, default));
        var retryMs = watch.Elapsed.TotalMilliseconds - retryStart;
        var readStart = watch.Elapsed.TotalMilliseconds;
        var final = (await jobs.QueryAsync(query, null, null, default))!;
        var load = watch.Elapsed.TotalMilliseconds - readStart;
        Assert.Equal("completed", final.Status);
        Assert.Equal(2871, final.Succeeded);
        Assert.All(final.Rows!, row => Assert.Equal("partial", row.State));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM project_bom_header"));
        output.WriteLine($"隔离 MySQL 2871 项，模拟 U9 及料品主档，48 批，结果 {JsonSerializer.SerializeToUtf8Bytes(final).Length} B。" +
            $"原分批 {baseline:F1} ms，入队 {enqueue:F1}、处理 {processed:F1}、48 次增量读取 {polls:F1}、" +
            $"失败 60 项重试含暂停恢复 {retryMs:F1}、全量读取 {load:F1} ms。");
        await VerifyDetailSqlAsync(opts, store, projects[0].Id, user, config);
        await VerifySingleLinkSqlAsync(opts, store, projects.Single(p => p.Code == "P702245").Id, user, config);
    }

    private async Task VerifyDetailSqlAsync(IOptions<PdmDatabaseOptions> opts, MySqlPdmRepository store,
        Guid project, UserAccount actor, U9MaterialIntegrationConfiguration config)
    {
        TenantContext.Set(await Resolve(actor, Company, default));
        var mat = new MySqlMaterialRepository(opts);
        await mat.SaveIntegrationConfigurationAsync(config, default);
        var protector = new BomHeaderServiceTests.TestProtector();
        var history = new HistoricalBomService(store, mat, source, protector, TimeProvider.System);
        var review = new HistoricalBomProtectionService(store, mat, history, source, protector, TimeProvider.System);
        static U9ItemReference Item(string code, string title) => new(code, code, title, "P701791", code[..4], U9UnitCode: "001")
            { CreationAttributes = new Dictionary<string, string?> { ["Effective.IsEffective"] = "true" } };
        const string mother = "02010007092";
        source.BeforeHistoryRead = null;
        source.History = new([Item("03020004716", "设备"), Item(mother, "机械外购件合集")], [new("03020004716", "A1", mother, true)]);
        source.DetailItems = Enumerable.Range(1, 300).Select(n => Item($"0102{n:0000000}", $"外购件{n}")).ToArray();
        var components = source.DetailItems.Select((x, i) => new U9BomComponentReference(i + 1, x.U9ItemId, x.U9ItemCode, x.U9ItemName, null,
            12m, "001", null, 2, 0, true, null, null, "历史备注", null, 0, 0, false, false)).ToArray();
        var remote = new BomHeaderServiceTests.ApprovalAutomationClient
        {
            RootBom = new(mother, mother, "机械外购件合集", "A1", "7", null, 0, 1, "001", null,
                DateTimeOffset.UtcNow, null, 2, 0, 0, "P701791", null, null, false, 0, 0, components)
        };
        var details = new HistoricalDetailService(store, mat, history, review, remote, source, TimeProvider.System);
        var request = new HistoryDetailRequest(Company, project, [BomKind.Standard]);
        var watch = Stopwatch.StartNew();
        var preview = Assert.Single(await details.RunAsync(request, actor.Username, actor.Role, false, default));
        var previewMs = watch.ElapsedMilliseconds;
        Assert.Null(preview.Issue);
        Assert.Equal(300, preview.Rows.Count(r => r.Action == "新增"));
        var command = request with { Choices = [new(preview.Kind, preview.Stamp!, preview.Rows.Select(r => r.Code).ToArray())] };
        var saved = Assert.Single(await details.RunAsync(command, actor.Username, actor.Role, true, default));
        var commitMs = watch.ElapsedMilliseconds - previewMs;
        var persisted = await store.GetBomItemsForUpdateAsync(project, BomKind.Standard, default);
        Assert.Equal(300, persisted.Count);
        Assert.All(persisted, r => { Assert.True(HistoricalDetailService.Unchanged(r)); Assert.Equal(12, r.TotalDemand(3)); });
        var check = Assert.Single(await details.RunAsync(request, actor.Username, actor.Role, false, default));
        Assert.All(check.Rows, r => Assert.Equal("一致", r.Action));
        var checkMs = watch.ElapsedMilliseconds - previewMs - commitMs;
        await details.UndoAsync(request with { BatchId = saved.LastBatchId }, actor.Username, actor.Role, default);
        Assert.Empty(await store.GetBomAsync(project, BomKind.Standard, default));
        Assert.Equal(0, remote.BomWriteCount);
        output.WriteLine($"历史明细 300 行 {JsonSerializer.SerializeToUtf8Bytes(components).Length} B，预览 {previewMs} ms，复核及事务 {commitMs} ms，复开及再核对 {checkMs} ms，含撤销合计 {watch.ElapsedMilliseconds} ms");
        source.DetailItems = [];
    }

    private async Task VerifySingleLinkSqlAsync(IOptions<PdmDatabaseOptions> opts, MySqlPdmRepository store,
        Guid project, UserAccount actor, U9MaterialIntegrationConfiguration config)
    {
        // 仅在上方强制校验过的隔离库运行。用真实存储、模拟的只读 U9 数据核验事务。
        TenantContext.Set(await Resolve(actor, Company, default));
        var mat = new MySqlMaterialRepository(opts);
        await mat.SaveIntegrationConfigurationAsync(config, default);
        var protector = new BomHeaderServiceTests.TestProtector();
        var historyService = new HistoricalBomService(store, mat, source, protector, TimeProvider.System);
        var review = new HistoricalBomProtectionService(store, mat, historyService, source, protector, TimeProvider.System);
        const string master = "03020006658", standard = "02010010366", electrical = "02010010361", nonStandard = "02010010370";
        static U9ItemReference Header(string code, string title) => new(code, code, title, "P702245", code[..4], U9UnitCode: "001")
            { CreationAttributes = new Dictionary<string, string?> { ["Effective.IsEffective"] = "true" } };
        var baseline = new HistoricalBomSnapshot([Header(master, "设备"), Header(standard, "标准件BOM"), Header(electrical, "电气件BOM")],
            [new(master, "A1", standard, true), new(master, "A1", electrical, true)]);
        source.History = baseline;
        var row = Assert.Single(await historyService.RunAsync(new(Company, [new(project)]), false, actor.Username, actor.Role, default));
        Assert.Equal(3, row.Count);
        await historyService.RunAsync(new(Company, [new(project, row.Stamp)]), true, actor.Username, actor.Role, default);
        var initial = await store.ListProjectBomHeaderBindingsAsync(project, default);
        Assert.Equal(3, initial.Count);
        var package = new ReleasePackage(Guid.NewGuid(), project, "RP-P702245-TEST", ReleasePackageState.Published, null,
            "", "", [], DateTimeOffset.UtcNow, null, null) { Scope = ReleaseScope.StandardFormal, PublishedAt = DateTimeOffset.UtcNow, PublishedPath = "qa" };
        await store.CreateReleasePackageAsync(package, default);
        source.History = new([.. baseline.Items, Header(nonStandard, "非标机加件合集")], [.. baseline.Edges, new(master, "A1", nonStandard, true)]);
        Task<HistoricalBomReviewRow[]> Inspect() => review.ReviewAsync(new(Company, project), false, actor.Username, actor.Role, default);
        var watch = Stopwatch.StartNew();
        var candidate = Assert.Single(await Inspect(), r => r.Stamp != null);
        var preview = watch.Elapsed.TotalMilliseconds;
        Assert.Equal(("NonStandard", nonStandard), (candidate.Kind, candidate.SourceCode));
        var request = new HistoricalBomReview(Company, project, candidate.Kind, candidate.Stamp, true) { LinkCode = nonStandard };
        async Task<bool> Commit()
        {
            try
            {
                await review.ReviewAsync(request, true, actor.Username, actor.Role, default);
                return true;
            }
            catch (PdmConflictException) { return false; }
        }
        watch.Restart();
        var committed = await Task.WhenAll(Commit(), Commit());
        var commit = watch.Elapsed.TotalMilliseconds;
        Assert.Single(committed, ok => ok);
        watch.Restart();
        var final = await store.ListProjectBomHeaderBindingsAsync(project, default);
        Assert.Equal(4, final.Count);
        Assert.All(initial, b => Assert.Contains(b, final));
        Assert.All(await Inspect(), r => Assert.Equal("linked", r.State));
        Assert.False(await Commit());
        Assert.Single(await store.ListProjectAuditAsync(project, 100, default), a =>
            a.Action == "bom.header.history.sync" && a.Detail.Contains(nonStandard, StringComparison.Ordinal));
        Assert.Empty(await mat.ListSyncTasksAsync(default));
        output.WriteLine($"隔离 MySQL 单项复核 {preview:F1} ms，双提交 {commit:F1} ms，回读和重放 {watch.Elapsed.TotalMilliseconds:F1} ms。");
    }
}

public sealed class PrivateHistoryJobFactAttribute : FactAttribute
{
    public const string Variable = "UPLM_HISTORY_JOBS_TEST_PIPE";
    public PrivateHistoryJobFactAttribute()
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(Environment.GetEnvironmentVariable(Variable) ?? "", "^UPLM_HISTORY_JOBS_[a-f0-9]{32}$"))
            Skip = "须使用本机隔离的历史 BOM 任务测试库。";
    }
}
