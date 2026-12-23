using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

// 与转图线程隔离。复用主机监控协议，不领取任务，不发送图纸。
public sealed class PreviewAlerts(IServiceScopeFactory scopes, IHttpClientFactory clients,
    ILogger<PreviewAlerts> logger, TimeProvider clock) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AlertDelay = TimeSpan.FromMinutes(2);
    private readonly Dictionary<string, (DateTimeOffset Since, string? Sent)> observations = new();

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
        var settings = (await repository.GetSystemSettingsAsync(ct)).PreviewConversion;
        using var http = clients.CreateClient("preview-workbench");
        PreviewAgentServer[] servers = settings.Mode == PreviewConversionMode.Remote
            ? settings.GetConfiguredServers().Where(server => !server.Disabled).ToArray() : [];
        var states = await Task.WhenAll(servers.Select(server => PreviewWorkbenchEndpoints.ReadServerAsync(http, server, true, ct)));
        var now = clock.GetUtcNow();
        var seen = new HashSet<string>();
        var resolved = new List<string>();
        var notices = new List<UserNotification>();
        var delivered = new List<(string Key, DateTimeOffset Since, string Reason)>();
        OrganizationDirectory? directory = null;
        AuthorizationSettings? authorization = null;

        for (var i = 0; i < servers.Length; i++)
        {
            var host = states[i];
            var company = servers[i].CompanyId;
            var key = $"preview-host:{company:N}:{host.Key}";
            seen.Add(key);
            if (host.State is "等待检测" or "更新中") continue;
            var reason = host.State is "离线" or "响应异常" or "缺少转换程序" or "故障隔离" ? host.State :
                host.Monitor switch
                {
                    { DiskBlocked: true } or { DiskLow: true } => "可用空间不足",
                    { Stalled: true } => "处理长时间无进展",
                    { StartupIssue: true } => "转换程序启动异常",
                    { ConsecutiveFailures: >= 3 } => "连续失败至少 3 次",
                    _ => null
                };
            if (reason is null)
            {
                if (!observations.TryGetValue(key, out var previous) || previous.Since != default)
                    resolved.Add(key);
                continue;
            }
            if (!observations.TryGetValue(key, out var entry) || entry.Since == default)
            {
                observations[key] = (now, null);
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
                    null, null, key, now, null));
            }
            if (notices.Count > noticeCount) delivered.Add((key, entry.Since, reason));
        }

        if (notices.Count != 0)
        {
            await repository.UpsertUserNotificationsAsync(notices, ct);
            foreach (var entry in delivered) observations[entry.Key] = (entry.Since, entry.Reason);
        }

        var removed = observations.Keys.Except(seen).ToArray();
        resolved.AddRange(removed);
        if (resolved.Count != 0) await repository.ResolveUserNotificationsAsync(resolved, now, ct);
        foreach (var key in resolved)
        {
            if (seen.Contains(key)) observations[key] = (default, null);
            else observations.Remove(key);
        }
    }
}
