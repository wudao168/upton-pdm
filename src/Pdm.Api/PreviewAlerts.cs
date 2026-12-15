using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

// 与转图线程隔离。每分钟复用主机监控协议，不领取任务，不发送图纸。
internal sealed class PreviewAlerts(IServiceScopeFactory scopes, IHttpClientFactory clients,
    ILogger<PreviewAlerts> logger, TimeProvider clock) : BackgroundService
{
    private readonly Dictionary<string, (DateTimeOffset Since, string? Sent)> observations = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
                var settings = (await repository.GetSystemSettingsAsync(ct)).PreviewConversion;
                using var http = clients.CreateClient("preview-workbench");
                var servers = settings.GetConfiguredServers().Where(s => !s.Disabled && settings.Mode == PreviewConversionMode.Remote).ToArray();
                var states = await Task.WhenAll(servers.Select(s => PreviewWorkbenchEndpoints.ReadServerAsync(http, s, true, ct)));
                var now = clock.GetUtcNow();
                var seen = new HashSet<string>();
                for (int i = 0; i < servers.Length; i++)
                {
                    var host = states[i];
                    var company = servers[i].CompanyId;
                    var key = $"preview-host:{company:N}:{host.Key}";
                    seen.Add(key);
                    if (host.State is "等待检测" or "更新中") continue;
                    var reason = host.State is "离线" or "响应异常" or "缺少转换程序" or "故障隔离" ? host.State :
                        host.Monitor switch {
                            { DiskBlocked: true } or { DiskLow: true } => "可用空间不足",
                            { Stalled: true } => "处理长时间无进展",
                            { StartupIssue: true } => "转换程序启动异常",
                            { ConsecutiveFailures: >= 3 } => "连续失败至少 3 次",
                            _ => null
                        };
                    if (reason is null)
                    {
                        if ((!observations.TryGetValue(key, out var previous) || previous.Sent != null))
                            await repository.ResolveUserNotificationsAsync([key], now, ct);
                        observations[key] = (default, null);
                        continue;
                    }
                    if (!observations.TryGetValue(key, out var entry) || entry.Since == default)
                    {
                        observations[key] = (now, null);
                        continue;
                    }
                    if (now - entry.Since < TimeSpan.FromMinutes(2) || entry.Sent == reason) continue;
                    var directory = await repository.GetOrganizationDirectoryAsync(ct);
                    var authorization = await repository.GetAuthorizationSettingsAsync(ct);
                    var notices = directory.Users.Where(u => u.IsActive && (company == null || company == u.CompanyId)
                        && NotificationRecipientPolicy.CanReceive(authorization, u, company: company)
                        && NotificationRecipientPolicy.CanReceive(authorization, u, PermissionCodes.StorageSettingsManage, company))
                        .Select(u => new UserNotification(Guid.NewGuid(), u.Username, "PreviewHostAlert", "转图主机持续异常",
                            $"{host.Name} 持续异常超过 2 分钟（{reason}）。请在转图工作台核对主机状态、磁盘与运行记录。",
                            null, null, key, now, null)).ToArray();
                    await repository.UpsertUserNotificationsAsync(notices, ct);
                    observations[key] = (entry.Since, reason);
                }
                var removed = observations.Keys.Except(seen).ToArray();
                if (removed.Length != 0) await repository.ResolveUserNotificationsAsync(removed, now, ct);
                foreach (var key in removed) observations.Remove(key);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "转图主机巡检失败，将在下一轮重试。");
            }
        }
    }
}
