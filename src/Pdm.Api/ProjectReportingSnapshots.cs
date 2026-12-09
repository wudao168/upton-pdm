using System.Diagnostics;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class ProjectReportingSnapshots(IServiceScopeFactory scopes, TimeProvider clock, IConfiguration configuration,
    IHostApplicationLifetime lifetime, ILogger<ProjectReportingSnapshots> logger) : BackgroundService
{
    private readonly TimeSpan refreshInterval = TimeSpan.FromMinutes(Math.Clamp(
        PlmConfiguration.GetSection(configuration, "ProjectReporting").GetValue("RefreshMinutes", 15), 1, 1440));
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim generationSlots = new(2);
    private readonly object gate = new();
    private readonly Dictionary<(Guid Company, string Permissions), Entry> reports = [];

    private sealed record ReportAccount(Guid UserId, Guid CompanyId, string Username);

    private sealed class Entry(ReportAccount account, string permissionsKey)
    {
        public ReportAccount Account { get; set; } = account;
        public string PermissionsKey { get; } = permissionsKey;
        public DateTimeOffset LastRead { get; set; }
        public DateTimeOffset LastAttempt { get; set; }
        public ProjectReportingView? Complete { get; set; }
        public ProjectReportingView? Incomplete { get; set; }
        public bool Failed { get; set; }
        public Task? Pending { get; set; }
    }

    public async Task<ProjectReportingView?> ReadAsync(ProjectReportingService service, string actor, UserRole role,
        bool refresh, HttpResponse response, CancellationToken ct)
    {
        var tenant = TenantContext.Current ?? throw new UnauthorizedAccessException("请先登录并选择所属公司。");
        var account = new ReportAccount(tenant.UserId, tenant.CompanyId, tenant.Username);
        var authorizationStart = Stopwatch.GetTimestamp();
        var authorized = await service.ReadScopeAsync(actor, role, ct);
        var authorizationMs = Stopwatch.GetElapsedTime(authorizationStart).TotalMilliseconds;
        Entry entry;
        ProjectReportingView? immediate;
        Task? pending;
        lock (gate)
        {
            var key = (tenant.CompanyId, authorized.PermissionsKey);
            if (!reports.TryGetValue(key, out entry!))
                reports[key] = entry = new(account, authorized.PermissionsKey);
            var now = clock.GetUtcNow();
            entry.Account = account;
            entry.LastRead = now;
            var updatedAt = entry.Failed ? entry.LastAttempt : entry.Complete?.GeneratedAt ?? entry.LastAttempt;
            if (refresh || entry.Complete is null || now - updatedAt >= refreshInterval)
                TryStart(entry, now, refresh);
            pending = entry.Pending;
            immediate = View(entry);
        }
        if (immediate is not null && (immediate.GeneratedAt.HasValue || pending is null))
        {
            response.Headers["Server-Timing"] = FormattableString.Invariant($"report_auth;dur={authorizationMs:F1}, report_snapshot;desc=\"{(immediate.GeneratedAt.HasValue ? "hit" : "partial")}\"");
            return authorized.ForReader(immediate, actor);
        }
        if (pending is null) return null;

        var waiting = Stopwatch.GetTimestamp();
        // A disconnected browser stops waiting while other requests can still use the same generation.
        await pending.WaitAsync(ct);
        var waitingMs = Stopwatch.GetElapsedTime(waiting).TotalMilliseconds;
        var recheckStarted = Stopwatch.GetTimestamp();
        var currentKey = await WithTenantAsync(account, async (provider, user) =>
            (await provider.GetRequiredService<ProjectReportingService>().ReadScopeAsync(user.Username, user.Role, ct)).PermissionsKey, ct);
        authorizationMs += Stopwatch.GetElapsedTime(recheckStarted).TotalMilliseconds;
        if (currentKey != authorized.PermissionsKey)
            throw new UnauthorizedAccessException("项目报表权限已变化，请刷新后查看。");
        response.Headers["Server-Timing"] = FormattableString.Invariant($"report_auth;dur={authorizationMs:F1}, report_generation_wait;dur={waitingMs:F1}");
        lock (gate) immediate = View(entry);
        return immediate is null ? null : authorized.ForReader(immediate, actor);
    }

    private static ProjectReportingView? View(Entry entry)
    {
        var view = entry.Complete ?? entry.Incomplete;
        return view is null ? null : view with { SnapshotRefreshing = entry.Pending is not null, SnapshotRefreshFailed = entry.Failed };
    }

    private void TryStart(Entry entry, DateTimeOffset now, bool manual = false)
    {
        if (entry.Pending is not null || !manual && now - entry.LastAttempt < RetryDelay) return;
        entry.LastAttempt = now;
        var account = entry.Account;
        // Scheduled and reader-triggered jobs share the same slot and have their own service scope.
        using (ExecutionContext.SuppressFlow())
            entry.Pending = Task.Run(() => GenerateAsync(entry, account));
    }

    private async Task GenerateAsync(Entry entry, ReportAccount reader)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        var ct = timeout.Token;
        ProjectReportingView? candidate = null;
        try
        {
            await generationSlots.WaitAsync(ct);
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                var started = Stopwatch.GetTimestamp();
                candidate = await WithTenantAsync(reader, async (provider, account) =>
                {
                    var service = provider.GetRequiredService<ProjectReportingService>();
                    var access = await service.ReadScopeAsync(account.Username, account.Role, ct);
                    if (entry.PermissionsKey != access.PermissionsKey) return null;
                    return await service.GenerateAsync(access, account.Username, account.Role, ct);
                }, ct);
                if (candidate is not null)
                    logger.LogInformation("项目报表快照计算 {CompanyId}，项目 {ProjectCount}，耗时 {ElapsedMs:F0} 毫秒，完整 {Complete}",
                        reader.CompanyId, candidate.Workbench.Projects.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds, !candidate.SnapshotRefreshFailed);
            }
            finally { generationSlots.Release(); }
        }
        catch (UnauthorizedAccessException) { /* A different reader can still have the scope. */ }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "项目报表快照刷新失败，公司 {CompanyId}", reader.CompanyId);
        }
        finally
        {
            lock (gate)
            {
                entry.Pending = null;
                entry.Failed = candidate is null || candidate.SnapshotRefreshFailed;
                if (!entry.Failed)
                {
                    entry.Complete = candidate! with { GeneratedAt = candidate.Workbench.UpdatedAt };
                    entry.Incomplete = null;
                }
                else if (candidate is not null && entry.Complete is null) entry.Incomplete = candidate;
            }
        }
    }

    private async Task<T> WithTenantAsync<T>(ReportAccount requested, Func<IServiceProvider, UserAccount, Task<T>> read, CancellationToken ct)
    {
        var previous = TenantContext.Current;
        try
        {
            TenantContext.Clear();
            await using var scope = scopes.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var repository = provider.GetRequiredService<IPdmRepository>();
            var account = await repository.FindUserAsync(requested.Username, ct);
            if (account?.IsActive != true || account.Id != requested.UserId)
                throw new UnauthorizedAccessException("登录信息已变化，请重新登录。");
            var authorization = await repository.GetAuthorizationSettingsAsync(ct);
            var company = await provider.GetRequiredService<CompanySessionService>().ResolveAsync(account, requested.CompanyId.ToString(), ct, authorization);
            var permissions = AuthorizationPolicy.PotentialPermissions(authorization, account, company.ActiveCompanyId);
            TenantContext.Set(new(account.Id, company.ActiveCompanyId, company.PrimaryCompanyId, account.Username,
                account.EffectiveRoleCode, company.CrossCompanyView, permissions, account.EffectiveRoleCodes) { Authorization = authorization });
            return await read(provider, account);
        }
        finally
        {
            if (previous is null) TenantContext.Clear();
            else TenantContext.Set(previous);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idleLifetime = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMinutes(30).Ticks, refreshInterval.Ticks * 2));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            lock (gate)
            {
                var now = clock.GetUtcNow();
                foreach (var (key, entry) in reports)
                {
                    if (now - entry.LastRead >= idleLifetime)
                    {
                        if (entry.Pending is null) reports.Remove(key);
                        continue;
                    }
                    var updatedAt = entry.Failed ? entry.LastAttempt : entry.Complete?.GeneratedAt ?? entry.LastAttempt;
                    if (now - updatedAt >= refreshInterval) TryStart(entry, now);
                }
            }
        }
    }
}
