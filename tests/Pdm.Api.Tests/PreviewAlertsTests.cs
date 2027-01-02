using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class PreviewAlertsTests
{
    [Fact]
    public async Task SustainedOutageReachesSystemAdministratorOnceAndClearsOnRecovery()
    {
        var clock = new ManualClock();
        var repository = new InMemoryPdmRepository(clock);
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var company = directory.Organizations[0].Id;
        var otherCompany = directory.Organizations[1].Id;
        const string admin = "preview-admin";
        const string otherAdmin = "preview-other-admin";
        await repository.CreateUserAsync(new(Guid.NewGuid(), admin, "本公司系统管理员", "unused", UserRole.Administrator, true, CompanyId: company), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), otherAdmin, "其它公司系统管理员", "unused", UserRole.Administrator, true, CompanyId: otherCompany), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "inactive-admin", "停用管理员", "unused", UserRole.Administrator, false, CompanyId: company), default);
        Assert.False(await NotificationRecipientPolicy.CanReceiveAsync(repository, admin, default));

        var server = new PreviewAgentServer("验收转图机", "http://preview-qa.test", "", CompanyId: company);
        var disabled = new PreviewAgentServer("停用转图机", "http://preview-disabled.test", "", CompanyId: company) { Disabled = true };
        await repository.UpdatePreviewConversionAsync(settings => settings with
        {
            Mode = PreviewConversionMode.Remote,
            Servers = [server, disabled]
        }, default);

        await using var services = new ServiceCollection().AddSingleton<IPdmRepository>(repository).BuildServiceProvider();
        using var clients = new FakePreviewClients();
        using var alerts = new PreviewAlerts(services.GetRequiredService<IServiceScopeFactory>(), clients, NullLogger<PreviewAlerts>.Instance, clock);

        await alerts.CheckAsync(default);
        clock.Advance(TimeSpan.FromMinutes(1));
        await alerts.CheckAsync(default);
        Assert.Empty(await repository.ListUserNotificationsAsync(admin, 100, default));

        clock.Advance(TimeSpan.FromMinutes(1));
        await alerts.CheckAsync(default);
        var notice = Assert.Single(await repository.ListUnreadUserNotificationsAsync(admin, default));
        Assert.Equal("System", notice.Category);
        Assert.Contains("验收转图机", notice.Content);
        Assert.Contains("离线", notice.Content);
        Assert.Empty(await repository.ListUnreadUserNotificationsAsync(otherAdmin, default));
        Assert.Empty(await repository.ListUnreadUserNotificationsAsync("inactive-admin", default));

        clock.Advance(TimeSpan.FromMinutes(1));
        await alerts.CheckAsync(default);
        Assert.Equal(notice.Id, Assert.Single(await repository.ListUnreadUserNotificationsAsync(admin, default)).Id);
        Assert.Equal(4, clients.Probes);

        // Restarting the monitor during the same outage preserves the existing incident.
        using var restarted = new PreviewAlerts(services.GetRequiredService<IServiceScopeFactory>(), clients, NullLogger<PreviewAlerts>.Instance, clock);
        await restarted.CheckAsync(default);
        clock.Advance(TimeSpan.FromMinutes(2));
        await restarted.CheckAsync(default);
        Assert.Equal(notice.Id, Assert.Single(await repository.ListUnreadUserNotificationsAsync(admin, default)).Id);

        clients.Healthy = true;
        clock.Advance(TimeSpan.FromMinutes(1));
        await restarted.CheckAsync(default);
        Assert.Empty(await repository.ListUnreadUserNotificationsAsync(admin, default));
        Assert.NotNull(Assert.Single(await repository.ListUserNotificationsAsync(admin, 100, default)).ResolvedAt);

        clients.Healthy = false;
        clock.Advance(TimeSpan.FromMinutes(1));
        await restarted.CheckAsync(default);
        clock.Advance(TimeSpan.FromMinutes(2));
        await restarted.CheckAsync(default);
        var second = Assert.Single(await repository.ListUnreadUserNotificationsAsync(admin, default));
        Assert.NotEqual(notice.Id, second.Id);
        Assert.NotEqual(notice.SourceKey, second.SourceKey);
        Assert.True(second.CreatedAt > notice.CreatedAt);
        Assert.NotNull(Assert.Single(await repository.ListUserNotificationsAsync(admin, 100, default), item => item.Id == notice.Id).ResolvedAt);

        await repository.UpdatePreviewConversionAsync(settings => settings with { Servers = [server with { Disabled = true }, disabled] }, default);
        var lastProbeCount = clients.Probes;
        await restarted.CheckAsync(default);
        Assert.Equal(lastProbeCount, clients.Probes);
        Assert.Empty(await repository.ListUnreadUserNotificationsAsync(admin, default));
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 23, 2, 46, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class FakePreviewClients : IHttpClientFactory, IDisposable
    {
        private readonly Handler handler;
        public FakePreviewClients() => handler = new Handler(this);
        public int Probes { get; private set; }
        public bool Healthy { get; set; }
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
        public void Dispose() => handler.Dispose();

        private sealed class Handler(FakePreviewClients owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Assert.Equal("http://preview-qa.test/health", request.RequestUri!.AbsoluteUri);
                owner.Probes++;
                if (!owner.Healthy) throw new HttpRequestException("模拟离线");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { workerExists = true })
                });
            }
        }
    }
}
