using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProductionTrackingSettingsTests : IDisposable
{
    private static readonly string[] Codes =
        [PermissionCodes.ProductionTrackingManage, PermissionCodes.ProductionPackageCancel, PermissionCodes.ProductionTrackingSettings];
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    public void Dispose() => TenantContext.Clear();

    private static AuthorizationSettings WithoutDefaults(AuthorizationSettings settings) => settings with
    {
        Templates = settings.Templates.Select(role => role with
        {
            Grants = role.Grants.Where(grant => !Codes.Contains(grant.Permission)).ToArray()
        }).ToArray()
    };

    private static void CheckDefaults(AuthorizationSettings settings)
    {
        Assert.True(settings.ProductionPackageControlDefaultsApplied);
        foreach (var code in Codes)
        {
            var definition = Assert.Single(RolePermissionCatalog.Permissions, p => p.Code == code);
            Assert.False(definition.Hidden);
            Assert.True(definition.Sensitive);
            Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(code));
            if (code == PermissionCodes.ProductionTrackingSettings) Assert.Equal("company", definition.Scope);
            else
            {
                Assert.Equal("project", definition.Scope);
                Assert.Contains(PermissionCodes.ProjectContentView, definition.Dependencies);
            }
            var administrator = Assert.Single(settings.Templates, role => role.Grants.Any(g => g.Permission == code));
            Assert.Equal(nameof(UserRole.Administrator), administrator.RoleCode);
            Assert.Equal(["company"], Assert.Single(administrator.Grants, g => g.Permission == code).Scopes);
        }
    }

    [Fact]
    public async Task AdministratorDefaultsApplyOnceAndExplicitSettingsAreCompanyScoped()
    {
        var repo = new InMemoryPdmRepository(TimeProvider.System);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        CheckDefaults(settings);
        var old = WithoutDefaults(settings) with { ProductionPackageControlDefaultsApplied = false };
        var upgraded = AuthorizationMigration.EnableProductionPackageControlDefaults(old);
        CheckDefaults(upgraded);
        Assert.Equal(JsonSerializer.Serialize(old.Templates), JsonSerializer.Serialize(WithoutDefaults(upgraded).Templates));
        var revoked = await repo.SaveAuthorizationSettingsAsync(WithoutDefaults(settings), settings.Revision, default);
        Assert.Same(revoked, AuthorizationMigration.EnableProductionPackageControlDefaults(revoked));
        var company = Guid.NewGuid();
        var user = new UserAccount(Guid.NewGuid(), "operator", "生产跟踪维护人", "unused", UserRole.Engineer, true, CompanyId: company);
        var template = new AuthorizationTemplate("control", "制造跟踪", "", [new(PermissionCodes.ProductionTrackingSettings, ["company"])]);
        var assigned = revoked with { Templates = [.. revoked.Templates, template],
            Assignments = [new(Guid.NewGuid(), user.Username, template.Key, company, "company")] };
        Assert.True(AuthorizationPolicy.GlobalAllows(assigned, user, company, PermissionCodes.ProductionTrackingSettings));
        Assert.False(AuthorizationPolicy.GlobalAllows(assigned, user, Guid.NewGuid(), PermissionCodes.ProductionTrackingSettings));
        Assert.False(AuthorizationPolicy.GlobalAllows(revoked, user, company, PermissionCodes.ProductionTrackingSettings));
    }

    [Fact]
    public async Task DelayedTrackingUsesPublicationTimeAndRemindersRespectIndividualStates()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var store = new InMemoryProductionTrackingStore(clock.Now.AddHours(-1));
        var repo = new InMemoryPdmRepository(clock, productionTracking: store);
        var company = (await repo.GetProjectNumberingOptionsAsync(default)).Organizations.First(x => x.IsActive).Id;
        TenantContext.Set(new(Guid.NewGuid(), company, company, "admin", "Administrator", false, new HashSet<string>()));
        await ProductionTestAuthorization.EnableAsync(repo, company);
        var service = new ProductionTrackingService(repo, store, clock, new ProductionDrawingService(repo));
        Task<ProductionTrackingSettings> Set(bool enabled, long version) =>
            service.SaveTrackingSettingsAsync(new(enabled, version), "admin", UserRole.Administrator, default);
        Assert.Equal(new ProductionTrackingSettings(true, 0), await service.ReadTrackingSettingsAsync("admin", UserRole.Administrator, default));
        Assert.Equal(new ProductionTrackingSettings(true, 0), await Set(true, 0));
        Assert.Empty(await store.TrackingHistoryAsync(company, default));
        Assert.Equal(new ProductionTrackingSettings(false, 1), await Set(false, 0));
        await Assert.ThrowsAsync<PdmConflictException>(() => Set(true, 0));
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Equal(new ProductionTrackingSettings(true, 2), await Set(true, 1));
        var history = await store.TrackingHistoryAsync(company, default);
        Assert.Equal(2, history.Count);
        Assert.Empty(await store.TrackingHistoryAsync(Guid.NewGuid(), default));
        await CheckReminders(repo, store, company, history, () => repo.ListProjectsForUserAsync("admin", UserRole.Administrator, default));
        await CheckCapacity(store, company);
    }

    private static async Task CheckReminders(IPdmRepository repo, IProductionTrackingStore store, Guid company,
        IReadOnlyList<ProductionTrackingSettingChange> history, Func<Task<IReadOnlyList<Project>>> list)
    {
        var service = new ProductionTrackingService(repo, store, TimeProvider.System, new ProductionDrawingService(repo));
        var before = history[0].EffectiveAt.AddSeconds(-1);
        var off = history[0].EffectiveAt;
        var on = history[1].EffectiveAt;
        var policy = ProductionTrackingPolicy.ForReleases(history);
        Assert.True(policy(before));
        Assert.False(policy(off.ToOffset(TimeSpan.FromHours(8))));
        Assert.False(policy(on.AddMicroseconds(-1)));
        Assert.True(policy(on));
        async Task<ReleasePackage> Publish(string code, DateTimeOffset at)
        {
            var project = await repo.CreateProjectAsync(new(code, "制造提醒验证", "admin", "vault", "release"), "admin", default);
            var line = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, code, "模拟件", 1, "件", "钢", "图号", "A", true);
            return await repo.CreateReleasePackageAsync(new(Guid.NewGuid(), project.Id, "RP-" + code, ReleasePackageState.Published,
                null, "A", "A", [], at, at, "release") { Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [line],
                SelectedBomItemIds = [line.Id] }, default);
        }
        var old = await Publish("PRE", before);
        var closed = await Publish("OFF", off);
        var reopened = await Publish("ON", on);
        async Task Check(bool oldDot, bool closedDot, bool newDot)
        {
            var rows = (await list()).ToDictionary(item => item.Id);
            Assert.Equal(oldDot, rows[old.ProjectId].HasUnreceivedNonStandardRelease);
            Assert.Equal(closedDot, rows[closed.ProjectId].HasUnreceivedNonStandardRelease);
            Assert.Equal(newDot, rows[reopened.ProjectId].HasUnreceivedNonStandardRelease);
        }
        await Check(true, false, true);
        foreach (var package in new[] { old, closed, reopened })
        {
            await service.PublishedAsync(package.Id, default);
            var created = (await store.FindAsync(package.Id, default))!;
            Assert.Equal(company, created.State.CompanyId);
            Assert.Equal(package.Id == closed.Id ? "Offline" : "Active", created.State.FlowStatus);
        }
        await Check(true, false, true);
        async Task Set(ReleasePackage package, string status, DateTimeOffset? receivedAt = null)
        {
            var tracked = (await store.FindAsync(package.Id, default))!;
            Assert.True(await store.SaveAsync(tracked with { State = tracked.State with
                { FlowStatus = status, ReceivedAt = receivedAt } }, tracked.RowVersion, default));
        }
        await Set(old, "Paused");
        await Set(closed, "Active");
        await Set(reopened, "Cancelled");
        await service.PublishedAsync(closed.Id, default);
        await Check(false, true, false);
        await Set(old, "Active", on);
        await Set(closed, "Offline");
        await Check(false, false, false);
    }

    private static async Task CheckCapacity(IProductionTrackingStore store, Guid company)
    {
        var day = new DateOnly(2027, 1, 1);
        Assert.True(await store.SaveCapacityAsync(new(company, [new("机加", day, 8)]), 0, default));
        Task<ProductionTrackingRecord> Create(string status) => store.CreateAsync(new(Guid.NewGuid(), Guid.NewGuid(), company,
            "QA", "排程", "排程", ReleaseScope.NonStandardWithDrawing, DateTimeOffset.UtcNow, [],
            [new(Guid.NewGuid(), Guid.NewGuid(), "Self", 1, null, null, day, "机加", day, 6) { Schedule = [new("机加", day, 6)] }],
            []) { FlowStatus = status }, default);
        var offline = await Create("Offline");
        await Create("Cancelled");
        var paused = await Create("Paused");
        Assert.True(await store.SaveScheduleAsync(paused, paused.RowVersion, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => store.SaveScheduleAsync(
            offline with { State = offline.State with { FlowStatus = "Active" } }, offline.RowVersion, default));
        Assert.Equal("Offline", (await store.FindAsync(offline.State.ReleasePackageId, default))!.State.FlowStatus);
    }

    [PrivateBomMySqlFact]
    public async Task PrivateMySqlKeepsGrantsRevocationPublicationBoundariesAndCapacity()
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
        cs.Database = $"tracking_settings_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{cs.Database}`");
        var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = cs.ConnectionString });
        var runner = new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
        await runner.RunAsync(default);
        await using var db = new MySqlConnection(cs.ConnectionString);
        await db.OpenAsync();
        MySqlPdmRepository Open() => new(options, TimeProvider.System);
        var fresh = await Open().GetAuthorizationSettingsAsync(default);
        CheckDefaults(fresh);
        var old = WithoutDefaults(fresh) with { ProductionPackageControlDefaultsApplied = false };
        await db.ExecuteAsync("""
            UPDATE pdm_system_setting SET setting_value=JSON_REMOVE(@old,'$.productionPackageControlDefaultsApplied')
            WHERE setting_key='authorization_center_v1'
            """, new { old = JsonSerializer.Serialize(old, new JsonSerializerOptions(JsonSerializerDefaults.Web)) });
        var upgraded = await Task.WhenAll(Open().GetAuthorizationSettingsAsync(default), Open().GetAuthorizationSettingsAsync(default));
        foreach (var settings in upgraded)
        {
            CheckDefaults(settings);
            Assert.Equal(old.Revision + 1, settings.Revision);
            Assert.Equal(JsonSerializer.Serialize(old.Templates), JsonSerializer.Serialize(WithoutDefaults(settings).Templates));
        }
        await Open().SaveAuthorizationSettingsAsync(WithoutDefaults(upgraded[0]), upgraded[0].Revision, default);
        var company = (await Open().ListActiveProjectOrganizationsAsync(default)).First().Id;
        await Open().CreateUserAsync(new(Guid.NewGuid(), "admin", "制造跟踪测试", "unused",
            UserRole.Administrator, true, CompanyId: company), default);
        var store = new MySqlProductionTrackingStore(options);
        var at = (await store.ActivationAtAsync(default)).AddMinutes(1);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(i =>
            store.AppendTrackingSettingAsync(company, new(false, 1, at, $"test-{i}"), default)));
        Assert.Single(results, success => success);
        Assert.True(await store.AppendTrackingSettingAsync(company, new(true, 2, at.AddMinutes(1), "test"), default));
        await runner.RunAsync(default);
        var reopened = new MySqlProductionTrackingStore(options);
        Assert.DoesNotContain((await Open().GetAuthorizationSettingsAsync(default)).Templates.SelectMany(t => t.Grants), g => Codes.Contains(g.Permission));
        var history = await reopened.TrackingHistoryAsync(company, default);
        Assert.Equal(2, history.Count);
        Assert.Equal(at, history[0].EffectiveAt);
        Assert.Empty(await reopened.TrackingHistoryAsync(Guid.NewGuid(), default));
        TenantContext.Set(new(Guid.NewGuid(), company, company, "admin", "Administrator", false, new HashSet<string>()));
        await CheckReminders(Open(), reopened, company, history, () => Open().ListProjectsAsync(default));
        await CheckCapacity(reopened, company);

        var release = Guid.NewGuid();
        var project = Guid.NewGuid();
        var day = SupplyRules.Day(at);
        var initial = await store.CreateAsync(new(release, project, company, "Q", "版本复验", "RP",
            ReleaseScope.NonStandardWithDrawing, at, [], [], []), default);
        var stamp = await reopened.ManufacturingStampAsync(project, company, day, default);
        Assert.Equal(ManufacturingRevision.Stamp([new(release, initial.RowVersion)], day), stamp);
        Assert.Equal(ManufacturingRevision.Stamp([], day), await reopened.ManufacturingStampAsync(project, Guid.NewGuid(), day, default));
        Assert.NotEqual(stamp, await reopened.ManufacturingStampAsync(project, company, day.AddDays(1), default));
        Assert.True(await store.SaveAsync(initial with { RowVersion = initial.RowVersion + 1 }, initial.RowVersion, default));
        Assert.NotEqual(stamp, await reopened.ManufacturingStampAsync(project, company, day, default));
    }
}
