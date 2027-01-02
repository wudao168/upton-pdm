using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

// 与转图线程隔离。复用主机监控协议，不领取任务，不发送图纸。
public sealed class PreviewAlerts(IServiceScopeFactory scopes, IHttpClientFactory clients,
    ILogger<PreviewAlerts> logger, TimeProvider clock) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AlertDelay = TimeSpan.FromMinutes(2);
    private sealed record Observation(DateTimeOffset Since, string Source, string? Sent = null);
    private readonly Dictionary<string, Observation> observations = new(StringComparer.Ordinal);
    private Dictionary<string, string[]>? openSources;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(CheckInterval, clock);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { await CheckAsync(ct); }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "转图主机巡检失败，将在下一轮重试。");
            }
        }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        openSources ??= (await repository.ListOpenPreviewHostAlertSourcesAsync(ct))
            .GroupBy(source => string.Join(':', source.Split(':').Take(3)), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var settings = (await repository.GetSystemSettingsAsync(ct)).PreviewConversion;
        using var http = clients.CreateClient("preview-workbench");
        PreviewAgentServer[] servers = settings.Mode == PreviewConversionMode.Remote
            ? settings.GetConfiguredServers().Where(server => !server.Disabled).ToArray() : [];
        var states = await Task.WhenAll(servers.Select(server => PreviewWorkbenchEndpoints.ReadServerAsync(http, server, true, ct)));
        var now = clock.GetUtcNow();
        var unhealthy = new HashSet<string>(StringComparer.Ordinal);
        var notices = new List<UserNotification>();
        var delivered = new List<(string Key, Observation Observation)>();
        OrganizationDirectory? directory = null;
        AuthorizationSettings? authorization = null;

        for (var i = 0; i < servers.Length; i++)
        {
            var host = states[i];
            var company = servers[i].CompanyId;
            var key = $"{NotificationReminderRules.PreviewHostAlertPrefix}{company:N}:{host.Key}";
            if (host.State is "等待检测" or "更新中")
            {
                unhealthy.Add(key);
                continue;
            }
            var reason = host.State is "离线" or "响应异常" or "缺少转换程序" or "故障隔离" ? host.State :
                host.Monitor switch
                {
                    { DiskBlocked: true } or { DiskLow: true } => "可用空间不足",
                    { Stalled: true } => "处理长时间无进展",
                    { StartupIssue: true } => "转换程序启动异常",
                    { ConsecutiveFailures: >= 3 } => "连续失败至少 3 次",
                    _ => null
                };
            if (reason is null) continue;
            unhealthy.Add(key);
            if (!observations.TryGetValue(key, out var entry))
            {
                var source = openSources.GetValueOrDefault(key)?.FirstOrDefault() ?? $"{key}:{Guid.NewGuid():N}";
                observations[key] = new(now, source);
                continue;
            }
            if (now - entry.Since < AlertDelay || entry.Sent == reason) continue;

            directory ??= await repository.GetOrganizationDirectoryAsync(ct);
            authorization ??= await repository.GetAuthorizationSettingsAsync(ct);
            var noticeCount = notices.Count;
            foreach (var user in directory.Users)
            {
                if (!user.IsActive || (company.HasValue && user.CompanyId != company) ||
                    !NotificationRecipientPolicy.CanReceive(authorization, user, PermissionCodes.StorageSettingsManage, company))
                    continue;

                var isAdministrator = NotificationRecipientPolicy.HasSystemAdministrator(user.EffectiveRoleCodes);
                if (!isAdministrator && !NotificationRecipientPolicy.CanReceive(authorization, user, company: company)) continue;

                notices.Add(new UserNotification(Guid.NewGuid(), user.Username, isAdministrator ? "System" : "PreviewHostAlert",
                    "转图主机持续异常",
                    $"{host.Name} 持续异常，已达到 {AlertDelay.TotalMinutes:0} 分钟告警阈值（{reason}）。请在「编号与存储 → 图纸转换」核对服务器连接，或在转图工作台查看主机状态。",
                    null, null, entry.Source, now, null));
            }
            if (notices.Count > noticeCount) delivered.Add((key, entry with { Sent = reason }));
        }

        if (notices.Count != 0)
        {
            await repository.UpsertUserNotificationsAsync(notices, ct);
            foreach (var (key, observation) in delivered)
            {
                observations[key] = observation;
                openSources.TryAdd(key, [observation.Source]);
            }
        }

        var recovered = openSources.Keys.Where(key => !unhealthy.Contains(key)).ToArray();
        if (recovered.Length != 0)
            await repository.ResolveUserNotificationsAsync(recovered.SelectMany(key => openSources[key]).ToArray(), now, ct);
        foreach (var key in recovered) openSources.Remove(key);
        foreach (var key in observations.Keys.Where(key => !unhealthy.Contains(key)).ToArray()) observations.Remove(key);
    }
}
