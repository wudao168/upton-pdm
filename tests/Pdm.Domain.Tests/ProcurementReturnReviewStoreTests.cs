using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProcurementReturnReviewStoreTests
{
    private const string Permission = PermissionCodes.ProjectProcurementReturnEdit;

    [Fact]
    public void ReviewRequiresExplicitAuthorizationForTheProjectAndCompany()
    {
        var definition = Assert.Single(RolePermissionCatalog.Permissions, item => item.Code == Permission);
        Assert.Equal("project", definition.Scope);
        Assert.Equal("edit", definition.Action);
        Assert.True(definition.Sensitive);
        Assert.Equal(new FunctionRoute("PUT", "/api/projects/{projectId}/procurement-tracking/returns"),
            Assert.Single(definition.Routes));
        Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(Permission));
        var company = Guid.NewGuid();
        var user = new UserAccount(Guid.NewGuid(), "reviewer", "采购核实人员", "unused", UserRole.Engineer, true,
            RoleCode: "purchasing", CompanyId: company);
        var project = new Project(Guid.NewGuid(), "P1", "项目", "owner", "vault", "release", true) { OrganizationId = company };
        var context = new AuthorizationPolicy.Context(user, project, project, new([], [], [], [], []));
        string[] codes = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            ProjectCenterPermissions.Tab("procurement"), ProjectCenterPermissions.Write, Permission];
        var template = new AuthorizationTemplate("buyer", "采购", "",
            codes.Select(code => new AuthorizationGrant(code, ["company"])).ToArray());
        var settings = new AuthorizationSettings(1, [template], [new(Guid.NewGuid(), user.Username, template.Key,
            company, "project", project.Id)], ProjectPermissionPositions.BuiltIn, DateTimeOffset.UtcNow);
        Assert.True(AuthorizationPolicy.Decide(settings, context, Permission).Allowed);
        foreach (var missing in codes)
        {
            var restricted = template with { Grants = template.Grants.Where(g => g.Permission != missing).ToArray() };
            Assert.False(AuthorizationPolicy.Decide(settings with { Templates = [restricted] }, context, Permission).Allowed);
        }
        foreach (var other in new[] { project with { Id = Guid.NewGuid() }, project with { OrganizationId = Guid.NewGuid() } })
            Assert.False(AuthorizationPolicy.Decide(settings, context with { Project = other, Root = other }, Permission).Allowed);
    }

    [Fact]
    public async Task InMemoryInstallsAdministratorGrantOnceAndRejectsStaleReviews()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var original = await repository.GetAuthorizationSettingsAsync(default);
        AssertDefaults(original);
        var saved = await repository.SaveAuthorizationSettingsAsync(WithoutReviewGrant(original), original.Revision, default);
        AssertRevoked(AuthorizationMigration.EnableProcurementReturnDefaults(saved));
        await CheckStore(new InMemoryU9ProcurementRepository(), Guid.NewGuid(), Guid.NewGuid());
    }

    private static void AssertDefaults(AuthorizationSettings settings)
    {
        Assert.True(settings.ProcurementReturnDefaultsApplied);
        var role = Assert.Single(settings.Templates, t => t.Grants.Any(g => g.Permission == Permission));
        Assert.Equal(nameof(UserRole.Administrator), role.RoleCode);
        Assert.Equal(new[] { "company" }, Assert.Single(role.Grants, g => g.Permission == Permission).Scopes);
    }

    private static AuthorizationSettings WithoutReviewGrant(AuthorizationSettings current) => current with
    {
        ProcurementReturnDefaultsApplied = false,
        Templates = current.Templates.Select(t => t with { Grants = t.Grants.Where(g => g.Permission != Permission).ToArray() }).ToArray()
    };

    private static void AssertRevoked(AuthorizationSettings settings)
    {
        Assert.True(settings.ProcurementReturnDefaultsApplied);
        Assert.DoesNotContain(settings.Templates.SelectMany(t => t.Grants), g => g.Permission == Permission);
    }

    private static async Task CheckStore(IU9ProcurementRepository store, Guid project, Guid other)
    {
        var firstRun = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.FromHours(8));
        var pr = new U9ProcurementSourceRow("01", "PR", "PR1", null, "PR-1", 1, 2, false, now,
            "M1", "照明灯", null, null, "P1", null, null, 2, 2, 0, 0, null, null, null);
        var po = pr with { RecordKind = "PO", LineId = "PO1", SourcePrLineId = "PR1", DocumentNumber = "PO-1",
            ProjectCode = null, PurchaseQuantity = 2, ArrivedQuantity = 1 };
        U9ProcurementSourceRow[] rows = [pr, po,
            pr with { OrganizationCode = "02", ProjectCode = "P2" },
            po with { OrganizationCode = "02", DocumentNumber = "PO-2" }];
        await store.ReplaceSnapshotAsync(firstRun, rows, now, default);
        foreach (var (code, org) in new[] { ("P1", "01"), ("P2", "02") })
        {
            var items = await store.ListForProjectAsync(code, null, default);
            Assert.Equal(2, items.Count);
            Assert.All(items, item => Assert.Equal(org, item.OrganizationCode));
            Assert.Single(items, item => item.RecordKind == "PO");
        }

        var pending = new ProcurementReturnReview(Guid.NewGuid(), project, "01", "M1", "PO1", "evidence-a",
            "Pending", 1, 0, "待核实", "reviewer", now);
        Assert.True(await store.SaveReturnReviewAsync(pending, null, firstRun, default));
        Assert.False(await store.SaveReturnReviewAsync(pending with { Id = Guid.NewGuid() }, null, firstRun, default));
        Assert.False(await store.SaveReturnReviewAsync(pending, pending.Id, firstRun, default));
        var secondRun = Guid.NewGuid();
        await store.ReplaceSnapshotAsync(secondRun, rows, now.AddMinutes(1), default);
        Assert.Equal(pending, Assert.Single(await store.ListReturnReviewsAsync(project, default)));
        var refund = pending with { Id = Guid.NewGuid(), EvidenceKey = "evidence-b", Status = "Refund",
            ReturnedQuantity = 0.123456789m, Note = "已退货退款", ReviewedAt = now.AddSeconds(-1) };
        Assert.False(await store.SaveReturnReviewAsync(refund, pending.Id, firstRun, default));
        var exchange = refund with { Id = Guid.NewGuid(), Status = "Exchange", Note = "供应商确认补发",
            ConfirmedReplacementQuantity = refund.ReturnedQuantity };
        var attempts = await Task.WhenAll(store.SaveReturnReviewAsync(refund, pending.Id, secondRun, default),
            store.SaveReturnReviewAsync(exchange, pending.Id, secondRun, default));
        Assert.NotEqual(attempts[0], attempts[1]);
        var winner = attempts[0] ? refund : exchange;
        Assert.Equal(winner, Assert.Single(await store.ListReturnReviewsAsync(project, default)));
        Assert.Empty(await store.ListReturnReviewsAsync(other, default));
        var another = pending with { Id = Guid.NewGuid(), ProjectId = other, OrganizationCode = "02", Status = "NoReturn", ReturnedQuantity = 0 };
        Assert.True(await store.SaveReturnReviewAsync(another, null, secondRun, default));
        Assert.Equal(another, Assert.Single(await store.ListReturnReviewsAsync(other, default)));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.SaveReturnReviewAsync(pending with { Id = Guid.NewGuid() }, winner.Id, secondRun, canceled.Token));
        Assert.Equal(winner, Assert.Single(await store.ListReturnReviewsAsync(project, default)));
    }

    [PrivateBomMySqlFact]
    public async Task IsolatedMySqlKeepsHistoryAndRevocationAcrossUpgradeAndReopen()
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
        connection.Database = $"procurement_returns_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{connection.Database}`");
        var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connection.ConnectionString });
        var runner = new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
        await runner.RunAsync(default);
        await using var db = new MySqlConnection(connection.ConnectionString);
        await db.OpenAsync();
        MySqlPdmRepository Open() => new(options, TimeProvider.System);
        var fresh = await Open().GetAuthorizationSettingsAsync(default);
        AssertDefaults(fresh);
        var previous = WithoutReviewGrant(fresh);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await db.ExecuteAsync("""
            UPDATE pdm_system_setting SET setting_value=JSON_REMOVE(@old,'$.procurementReturnDefaultsApplied')
            WHERE setting_key='authorization_center_v1'
            """, new { old = JsonSerializer.Serialize(previous, json) });
        var upgraded = await Task.WhenAll(Open().GetAuthorizationSettingsAsync(default), Open().GetAuthorizationSettingsAsync(default));
        foreach (var settings in upgraded)
        {
            AssertDefaults(settings);
            Assert.Equal(previous.Revision + 1, settings.Revision);
            Assert.Equal(JsonSerializer.Serialize(previous.Templates), JsonSerializer.Serialize(WithoutReviewGrant(settings).Templates));
        }
        var revoked = await Open().SaveAuthorizationSettingsAsync(WithoutReviewGrant(upgraded[0]), upgraded[0].Revision, default);
        AssertRevoked(revoked);
        var project = Guid.NewGuid();
        var other = Guid.NewGuid();
        await db.ExecuteAsync("""
            INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at)
            VALUES(@id,@code,'采购退货验收','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
            """, new[] { new { id = project, code = "P1" }, new { id = other, code = "P2" } });
        await CheckStore(new MySqlU9ProcurementRepository(options), project, other);
        Assert.Equal(3, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM procurement_return_review"));
        Assert.Equal(1, await db.ExecuteAsync("DELETE FROM plm_schema_migration WHERE version='274_procurement_return_review'"));
        await runner.RunAsync(default);
        var reopened = new MySqlU9ProcurementRepository(options);
        Assert.Equal(0.123456789m, Assert.Single(await reopened.ListReturnReviewsAsync(project, default)).ReturnedQuantity);
        Assert.Equal(2, (await reopened.ListForProjectAsync("P1", null, default)).Count);
        AssertRevoked(await Open().GetAuthorizationSettingsAsync(default));
    }
}
