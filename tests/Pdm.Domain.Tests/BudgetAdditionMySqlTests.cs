using System.Diagnostics;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class BudgetAdditionMySqlTests(ITestOutputHelper output)
{
    [PrivateBomMySqlFact]
    public async Task VersionsWorkAndFilesCommitTogetherOnPrivateMySql()
    {
        var connection = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
            PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"), UserID = "root",
            AllowUserVariables = true, GuidFormat = MySqlGuidFormat.Binary16, SslMode = MySqlSslMode.Disabled, Pooling = false
        };
        await using var server = new MySqlConnection(connection.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var schema = $"budget_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            connection.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connection.ConnectionString });
            var runner = new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
            await runner.RunAsync(default);
            await runner.RunAsync(default);
            var roles = new MySqlPdmRepository(options, TimeProvider.System);
            var grants = await roles.GetAuthorizationSettingsAsync(default);
            Assert.True(grants.BudgetAdditionDefaultsApplied);
            var permissions = new[] { PermissionCodes.ProjectApplicationBudgetAdd, PermissionCodes.ProjectBudgetAdjustmentReceive,
                PermissionCodes.ProductCategoryManage };
            foreach (var permission in permissions)
            {
                var administrator = Assert.Single(grants.Templates, t => t.Grants.Any(g => g.Permission == permission));
                Assert.Equal("Administrator", administrator.RoleCode);
            }
            var revised = grants with { Templates = grants.Templates.Select(t => t.RoleCode != "Administrator"
                ? t : t with { Grants = t.Grants.Where(g => !permissions.Contains(g.Permission)).ToArray() }).ToArray() };
            await roles.SaveAuthorizationSettingsAsync(revised, grants.Revision, default);
            var reopened = await new MySqlPdmRepository(options, TimeProvider.System).GetAuthorizationSettingsAsync(default);
            Assert.DoesNotContain(reopened.Templates.SelectMany(t => t.Grants), g => permissions.Contains(g.Permission));

            await using var db = new MySqlConnection(connection.ConnectionString);
            await db.OpenAsync();
            var projectId = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,quantity,created_at,updated_at)
                VALUES(@projectId,'BUDGET-QA','预算测试','qa','vault','release',1,1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                """, new { projectId });
            var store = new MySqlProjectBudgetRepository(options);
            var now = DateTimeOffset.UtcNow;
            var company = Guid.NewGuid();
            var application = Guid.NewGuid();
            var initial = new ProjectBudget(projectId, ProjectBudgetCategories.All.Select(c => new ProjectBudgetLine(c, 5000)).ToArray(),
                UpdatedBy: "qa", UpdatedAt: now);
            var saved = await store.SaveAsync(initial, 0, default);
            var timer = Stopwatch.StartNew();
            const int count = 20;
            for (var i = 0; i < count; i++) saved = await store.SaveAsync(saved, saved.RowVersion, default);
            output.WriteLine($"Plain {count} writes in {timer.Elapsed.TotalMilliseconds:F1} ms");
            var file = new byte[256 * 1024];
            new Random(42).NextBytes(file);
            var firstId = Guid.NewGuid();
            timer.Restart();
            for (var i = 1; i <= count; i++)
            {
                var entry = new BudgetAddition(i == 1 ? firstId : Guid.NewGuid(), "Standard", 100.01m, "追加物料", "测试人员", now, null, "附件.pdf");
                var work = new BudgetAdjustmentWork(company, projectId, application, entry.Id, 100.01m * i, 55000 + 100.01m * i, entry.Reason, now, i, false);
                saved = await store.SaveAsync(saved with { Additions = [..saved.Additions, entry] }, saved.RowVersion, default, new(work, file));
            }
            output.WriteLine($"Additions {count} writes incl. 256 KiB each in {timer.Elapsed.TotalMilliseconds:F1} ms");
            timer.Restart();
            for (var i = 0; i < count; i++) Assert.Equal(count, Assert.Single(await store.PendingAdjustmentsAsync(company, default)).Count);
            output.WriteLine($"Inbox {count} reads in {timer.Elapsed.TotalMilliseconds:F1} ms");
            Assert.Empty(await store.PendingAdjustmentsAsync(Guid.NewGuid(), default));
            var fresh = new MySqlProjectBudgetRepository(options);
            var pending = Assert.Single(await fresh.PendingAdjustmentsAsync(company, default));
            Assert.Equal(file, await fresh.AdditionAttachmentAsync(projectId, firstId, default));
            Assert.Null(await fresh.AdditionAttachmentAsync(Guid.NewGuid(), firstId, default));
            var version = saved.RowVersion;
            await Assert.ThrowsAsync<MySqlException>(() => fresh.SaveAsync(saved, version, default, new(pending with { Count = 99 }, file)));
            Assert.Equal(version, (await fresh.FindAsync(projectId, default))!.RowVersion);
            Assert.Equal(count, Assert.Single(await fresh.PendingAdjustmentsAsync(company, default)).Count);
            var done = saved with { Additions = saved.Additions.Select(e => e with { HandledAt = now, HandledByName = "计划管理" }).ToArray() };
            async Task<bool> Complete()
            {
                try { await fresh.SaveAsync(done, version, default, new(null)); return true; }
                catch (PdmConflictException) { return false; }
            }
            Assert.Single(await Task.WhenAll(Complete(), Complete()), ok => ok);
            Assert.Empty(await store.PendingAdjustmentsAsync(company, default));
            Assert.Equal(version + 1, await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM project_budget_version WHERE project_id=@projectId", new { projectId }));
            Assert.All((await store.FindAsync(projectId, default))!.Additions, entry => Assert.NotNull(entry.HandledAt));
            Assert.Equal(file, await store.AdditionAttachmentAsync(projectId, firstId, default));
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{schema}`");
        }
    }
}
