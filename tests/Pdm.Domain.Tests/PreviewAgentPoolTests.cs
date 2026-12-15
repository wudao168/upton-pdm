using System.Net;
using System.Text;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Upton.Pdm.Application;

namespace Upton.Pdm.Domain.Tests;

public sealed class PreviewAgentPoolTests
{
    [Theory]
    [InlineData("busy")]
    [InlineData("offline")]
    public async Task ReleaseTasksReturnWaitingInsteadOfOccupyingTheBatchWhenNoServerIsAvailable(string state)
    {
        var url = $"http://{Guid.NewGuid():N}-{state}";
        using var client = new HttpClient(new HealthHandler());
        var settings = new PreviewConversionSettings { Servers = [new("转图服务器", url, "")] };
        await Assert.ThrowsAsync<PreviewServerUnavailableException>(() =>
            PreviewAgentPool.AcquireAsync(settings, "发布转图", client, default, waitForServer: false).WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task SkipsBusyServerAndDoesNotAssignTheSameServerTwice()
    {
        var prefix = Guid.NewGuid().ToString("N");
        var disabled = new PreviewAgentServer("已停用", $"http://{prefix}-disabled", "disabled") { Disabled = true };
        var busy = new PreviewAgentServer("忙碌", $"http://{prefix}-busy", "one");
        var idle = new PreviewAgentServer("空闲", $"http://{prefix}-idle", "two", 47);
        using var client = new HttpClient(new HealthHandler());
        var settings = new PreviewConversionSettings { Servers = [disabled, busy, idle] };
        using var lease = await PreviewAgentPool.AcquireAsync(settings, "first", client, default);
        Assert.Equal(idle.Name, lease.Name);
        Assert.Equal(idle.AgentUrl, lease.Settings.AgentUrl);
        Assert.Equal(idle.AgentToken, lease.Settings.AgentToken);
        Assert.Equal(idle.TimeoutMinutes, lease.Settings.TimeoutMinutes);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PreviewAgentPool.AcquireAsync(settings, "second", client, cancellation.Token));
        lease.Dispose();
        using var next = await PreviewAgentPool.AcquireAsync(settings, "third", client, default);
        Assert.Equal(idle.AgentUrl, next.Settings.AgentUrl);
    }

    [Fact]
    public async Task OfflineServerFallsBackToAnotherServer()
    {
        var prefix = Guid.NewGuid().ToString("N");
        var settings = new PreviewConversionSettings { Servers = [new("离线", $"http://{prefix}-offline", ""), new("可用", $"http://{prefix}-idle", "")] };
        using var client = new HttpClient(new HealthHandler());
        using var lease = await PreviewAgentPool.AcquireAsync(settings, "job", client, default);
        Assert.EndsWith("-idle", lease.Settings.AgentUrl);
    }

    [Fact]
    public async Task RotatesNewPackagesAndWakesWaitersOnRelease()
    {
        var prefix = Guid.NewGuid().ToString("N");
        using var client = new HttpClient(new HealthHandler());
        var settings = new PreviewConversionSettings { Servers = Enumerable.Range(0, 3)
            .Select(i => new PreviewAgentServer($"主机{i}", $"http://{prefix}-{i}", "")).ToArray() };
        var hosts = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            using var slot = await PreviewAgentPool.AcquireAsync(settings, "独立包", client, default);
            hosts.Add(slot.Name);
        }
        Assert.Equal(3, hosts.Distinct().Count());
        Assert.All(hosts.GroupBy(x=>x), g => Assert.Equal(4, g.Count()));
        using var a = await PreviewAgentPool.AcquireAsync(settings, "A", client, default);
        using var b = await PreviewAgentPool.AcquireAsync(settings, "B", client, default);
        using var c = await PreviewAgentPool.AcquireAsync(settings, "C", client, default);
        Assert.Equal(3, new[]{a.Name,b.Name,c.Name}.Distinct().Count());
        var waiter = PreviewAgentPool.AcquireAsync(settings, "等待", client, default);
        Assert.False(waiter.IsCompleted);
        b.Dispose();
        using var next = await waiter.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(b.Name, next.Name);
    }

    private sealed class HealthHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host.EndsWith("-offline", StringComparison.Ordinal)) throw new HttpRequestException("offline");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent($"{{\"workerExists\":true,\"busy\":{(request.RequestUri.Host.EndsWith("-busy", StringComparison.Ordinal) ? "true" : "false")}}}", Encoding.UTF8, "application/json")
            });
        }
    }
}
