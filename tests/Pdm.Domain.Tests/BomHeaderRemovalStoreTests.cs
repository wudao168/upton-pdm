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

public sealed class BomHeaderRemovalStoreTests(ITestOutputHelper output)
{
    [Fact]
    public async Task InMemoryRetryRemovalKeepsFailedTasksAndDiscardsOnlyCommittedChecks()
    {
        var queue = new BomU9AutomationRetryQueue();
        var repository = new InMemoryPdmRepository(queue, TimeProvider.System);
        var id = (await repository.ListProjectsAsync(default)).First().Id;
        var now = DateTimeOffset.UtcNow;
        var applied = 0;
        await queue.ScheduleAsync(id, ProjectBomHeaderKind.Master, "等待回查", now, default);
        await queue.ScheduleAsync(id, ProjectBomHeaderKind.Standard, BomU9AutomationRetry.StartupCheck, now, default);
        Assert.False(queue.TryRemoveHeader(id, ProjectBomHeaderKind.Master, () => applied++));
        Assert.True(queue.TryRemoveHeader(id, ProjectBomHeaderKind.Standard));
        Assert.Throws<PdmRuleException>(() => queue.TryRemoveHeader(id, ProjectBomHeaderKind.Standard,
            () => throw new PdmRuleException("模拟回滚")));
        Assert.Equal(2, (await queue.TakeDueAsync(now.AddHours(1), 10, default)).Count);
        Assert.True(queue.TryRemoveHeader(id, ProjectBomHeaderKind.Standard, () => applied++));
        Assert.Equal(1, applied);
        Assert.Equal(ProjectBomHeaderKind.Master, Assert.Single(await queue.TakeDueAsync(now.AddHours(2), 10, default)).Kind);
    }

    [PrivateBomMySqlFact]
    public async Task IsolatedHeaderRemovalChecksReferencesAndDetachesReceiptsAtomically()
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
        var schema = $"bom_header_removal_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            cs.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = cs.ConnectionString });
            var runner = new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
            await runner.RunAsync(default);
            await using var db = new MySqlConnection(cs.ConnectionString);
            await db.OpenAsync();
            Assert.Equal(1, await db.ExecuteAsync("DELETE FROM plm_schema_migration WHERE version='272_bom_header_removal'"));
            await runner.RunAsync(default);
            var company = await db.QueryFirstAsync<Guid>("SELECT id FROM project_organization WHERE is_active=1 LIMIT 1");
            var project = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at,organization_id)
                VALUES(@project,'HDR-QA','隔离验收','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),@company)
                """, new { project, company });
            var repository = new MySqlPdmRepository(options, TimeProvider.System);
            var materials = new MySqlMaterialRepository(options);
            await db.ExecuteAsync("UPDATE u9_material_integration_setting SET updated_at=UTC_TIMESTAMP(6) WHERE id=1");
            var config = await materials.GetIntegrationConfigurationAsync(default);
            var master = new BomHeaderRemovalTarget(company, project, ProjectBomHeaderKind.Master, Guid.NewGuid(), 1, "03029999998", 1,
                ExpectedConfiguration: config);
            var child = master with { Kind = ProjectBomHeaderKind.Standard, MaterialId = Guid.NewGuid(), MaterialCode = "02019999998" };
            var history = master with { Kind = ProjectBomHeaderKind.Electrical, MaterialId = Guid.NewGuid(), MaterialCode = "02019999997", UnlinkOnly = true };
            var ordinary = master with { MaterialId = Guid.NewGuid(), MaterialCode = "01019999998" };
            foreach (var target in new[] { master, child, history, ordinary })
            {
                var source = target.UnlinkOnly ? "U9C" : "Pdm";
                await db.ExecuteAsync("""
                    INSERT INTO material_master(id,material_code,name,material_kind,supply_mode,unit_code,approval_status,
                       sync_status,created_by,created_at,updated_by,updated_at,row_version,source_system,master_owner,
                       u9_sync_confirmed,u9_item_code,category_code)
                    VALUES(@MaterialId,@MaterialCode,'隔离料品','Product','Manufacture','001','Approved',
                       'Succeeded','qa',UTC_TIMESTAMP(6),'qa',UTC_TIMESTAMP(6),1,@source,@source,1,@MaterialCode,@category)
                    """, new { target.MaterialId, target.MaterialCode, source, category = target.MaterialCode[..4] });
                if (target != ordinary)
                    await repository.SaveProjectBomHeaderBindingAsync(project, target.Kind, target.MaterialId, 0, "qa", default);
            }

            var task = Guid.NewGuid();
            var batch = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO material_code_application(id,project_id,bom_header_kind,status,requested_by,requested_at,material_id,material_code)
                VALUES(UUID_TO_BIN(UUID()),@project,'Master','Approved','qa',UTC_TIMESTAMP(6),@MaterialId,@MaterialCode);
                INSERT INTO u9_material_sync_task(id,material_id,operation,status,correlation_id,payload_json,payload_sha256,created_at,updated_at)
                VALUES(@task,@MaterialId,'Create','Succeeded','qa-test',JSON_OBJECT(),REPEAT('A',64),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                INSERT INTO u9_material_sync_batch(id,status,requested_by,requested_role,total_count,created_at)
                VALUES(@batch,'Running','qa','Engineer',1,UTC_TIMESTAMP(6));
                INSERT INTO u9_material_sync_batch_item(id,batch_id,task_id,ordinal_no,status)
                VALUES(UUID_TO_BIN(UUID()),@batch,@task,1,'Running');
                """, new { project, master.MaterialId, master.MaterialCode, task, batch });
            Task<string[]> Check(BomHeaderRemovalTarget target) => repository.CheckBomHeaderRemovalAsync(target, materials, default);
            var audit = new AuditEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "qa", "bom.header.remove", nameof(Project),
                project.ToString(), "隔离删除测试");
            var calls = 0;
            Task Apply(BomHeaderRemovalTarget target, Func<CancellationToken, Task>? remote = null) =>
                repository.RemoveBomHeaderAsync(target, materials, audit with { Id = Guid.NewGuid() },
                    remote ?? (_ => { Interlocked.Increment(ref calls); return Task.CompletedTask; }), default);

            Assert.True(await materials.HasMaterialReferencesAsync(master.MaterialId, default));
            Assert.True(await materials.HasMaterialReferencesAsync(child.MaterialId, default));
            await Assert.ThrowsAsync<PdmRuleException>(() => materials.DeleteLocalMaterialAsync(child.MaterialId, 1, true, default));
            Assert.False(await materials.HasMaterialReferencesAsync(ordinary.MaterialId, default));
            await materials.DeleteLocalMaterialAsync(ordinary.MaterialId, 1, true, default);
            Assert.Null(await materials.FindMaterialAsync(ordinary.MaterialId, default));
            Assert.Contains(await Check(child), s => s.Contains("上级"));
            Assert.Contains(await Check(master), s => s.Contains("同步任务"));
            await Assert.ThrowsAsync<PdmRuleException>(() => Apply(master));
            await db.ExecuteAsync("UPDATE u9_material_sync_batch_item SET status='Succeeded'; UPDATE u9_material_sync_batch SET status='Succeeded'");
            Assert.Empty(await Check(master));
            await Assert.ThrowsAsync<PdmConflictException>(() => Apply(master with { BindingVersion = 2 }));
            await Assert.ThrowsAsync<PdmConflictException>(() => Apply(master with { CompanyId = Guid.NewGuid() }));
            await Assert.ThrowsAsync<PdmConflictException>(() => Apply(master with { ExpectedConfiguration = config with { OrganizationCode = "changed" } }));
            await Assert.ThrowsAsync<PdmConflictException>(() => Apply(master with { ExpectedConfiguration = config with { UpdatedAt = config.UpdatedAt!.Value.AddTicks(10) } }));
            await Assert.ThrowsAsync<PdmConflictException>(() => Apply(history with { UnlinkOnly = false }));
            Assert.Equal(0, calls);

            var queue = new MySqlBomU9AutomationRetryStore(options);
            var now = DateTimeOffset.UtcNow;
            await queue.ScheduleAsync(project, master.Kind, BomU9AutomationRetry.StartupCheck, now, default, seedDueAt: now.AddMinutes(1));
            Assert.Empty(await Check(master));
            await queue.ScheduleAsync(project, master.Kind, BomU9AutomationRetry.WaitingForFirstComponent, now.AddSeconds(1), default);
            Assert.Empty(await Check(master));
            await queue.ScheduleAsync(project, master.Kind, BomU9AutomationRetry.WaitingForFirstRelease, now.AddSeconds(2), default);
            await queue.ScheduleAsync(project, child.Kind, "等待回查", now, default);
            Assert.Empty(await Check(master));
            Assert.Contains(await Check(child), s => s.Contains("物料清单同步任务"));
            await Assert.ThrowsAsync<PdmRuleException>(() => Apply(master, _ => throw new PdmRuleException("模拟 U9C 拒绝")));
            Assert.Equal(2, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM u9_bom_automation_retry WHERE project_id=@project", new { project }));
            Assert.Equal(3, (await repository.ListProjectBomHeaderBindingsAsync(project, default)).Count);
            Assert.NotNull(await materials.FindMaterialAsync(master.MaterialId, default));
            Assert.Equal(master.MaterialId, Assert.Single(await materials.ListMaterialCodeApplicationsAsync(project, null, default)).MaterialId);
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM audit_entry WHERE action_name='bom.header.remove'"));

            var watch = Stopwatch.StartNew();
            await db.ExecuteAsync("""
                INSERT INTO material_master(id,material_code,name,material_kind,supply_mode,unit_code,approval_status,
                    sync_status,created_by,created_at,updated_by,updated_at,row_version)
                WITH RECURSIVE seq(n) AS (SELECT 0 UNION ALL SELECT n+1 FROM seq WHERE n<179)
                SELECT UUID_TO_BIN(UUID()),CONCAT('QA-',a.n,'-',b.n),'模拟料品','Standard','Purchase','001','Approved',
                    'Succeeded','qa',UTC_TIMESTAMP(6),'qa',UTC_TIMESTAMP(6),1 FROM seq a CROSS JOIN seq b
                """);
            output.WriteLine($"32,400 fixture materials: {watch.Elapsed.TotalMilliseconds:F2} ms");
            watch.Restart();
            for (var i = 0; i < 10; i++) Assert.True(await materials.HasMaterialReferencesAsync(master.MaterialId, default));
            output.WriteLine($"10 ordinary checks: {watch.Elapsed.TotalMilliseconds:F2} ms");
            watch.Restart();
            for (var i = 0; i < 10; i++) Assert.Empty(await Check(master));
            output.WriteLine($"10 header checks: {watch.Elapsed.TotalMilliseconds:F2} ms");
            watch.Restart();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Apply(master, async ct =>
            {
                Interlocked.Increment(ref calls);
                started.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = Apply(master);
            finish.SetResult();
            await first;
            await Assert.ThrowsAsync<PdmConflictException>(() => second);
            output.WriteLine($"Concurrent submit: {watch.Elapsed.TotalMilliseconds:F2} ms");
            Assert.Equal(1, calls);
            Assert.Null(await materials.FindMaterialAsync(master.MaterialId, default));
            Assert.Equal("Standard", await db.QuerySingleAsync<string>("SELECT bom_kind FROM u9_bom_automation_retry WHERE project_id=@project", new { project }));
            var request = Assert.Single(await materials.ListMaterialCodeApplicationsAsync(project, null, default));
            Assert.Null(request.MaterialId);
            Assert.Equal(master.MaterialCode, request.MaterialCode);
            Assert.Equal(MaterialCodeWorkflowState.Completed, request.WorkflowState);
            var receipt = await materials.FindSyncTaskAsync(task, default);
            Assert.Equal(master.MaterialId, receipt!.MaterialId);
            Assert.Equal(master.MaterialCode, receipt.MaterialCode);
            Assert.Equal(MaterialSyncStatus.Succeeded, receipt.Status);
            Assert.Equal(task, Assert.Single((await materials.FindSyncBatchAsync(batch, default))!.Items).TaskId);
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM audit_entry WHERE action_name='bom.header.remove'"));
            Assert.Empty(await Check(history));
            await Apply(history);
            Assert.Equal(1, calls);
            Assert.NotNull(await materials.FindMaterialAsync(history.MaterialId, default));
            Assert.Equal(child.MaterialId, Assert.Single(await repository.ListProjectBomHeaderBindingsAsync(project, default)).MaterialId);

            Assert.Contains(await Check(child), s => s.Contains("物料清单同步任务"));
            await db.ExecuteAsync("DELETE FROM u9_bom_automation_retry WHERE project_id=@project", new { project });
            await db.ExecuteAsync("""
                INSERT INTO material_stock_plan(enterprise_code,organization_code,material_code,safety_stock_quantity,is_effective,synced_at)
                VALUES ('test','qa',@MaterialCode,2,1,UTC_TIMESTAMP(6))
                """, new { child.MaterialCode });
            Assert.Contains(await Check(child), s => s.Contains("库存"));
            await db.ExecuteAsync("DELETE FROM material_stock_plan WHERE material_code=@MaterialCode", new { child.MaterialCode });
            Assert.Empty(await Check(child));
            var key = new U9BomLedgerKey(project, ProjectBomHeaderKind.Master, "qa", "qa", master.MaterialCode, "A1");
            await repository.SaveBomLedgerAsync(new U9BomLedger(key, 1, [],
                [new U9BomIdentity(child.MaterialId, child.MaterialCode, child.MaterialCode, "001")], null, DateTimeOffset.UtcNow, null), 0, default);
            Assert.Contains(await Check(child), s => s.Contains("同步历史"));
            await db.ExecuteAsync("""
                INSERT INTO bom_version(id,project_id,bom_kind,mother_material_id,version_number,version_label,state,
                     snapshot_json,created_by,created_at,updated_by,updated_at)
                VALUES(UUID_TO_BIN(UUID()),@project,'Standard',@MaterialId,1,'V1','Draft',JSON_ARRAY(),'qa',UTC_TIMESTAMP(6),'qa',UTC_TIMESTAMP(6))
                """, new { project, child.MaterialId });
            Assert.Contains(await Check(child), s => s.Contains("版本"));
            await Assert.ThrowsAsync<PdmRuleException>(() => Apply(child));
            Assert.Equal(1, calls);
        }
        finally { await server.ExecuteAsync($"DROP DATABASE `{schema}`"); }
    }
}
