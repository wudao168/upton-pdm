using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static class U9SyncPolicyDefaults
{
    internal static U9SyncTimingPolicy Procurement(U9ProcurementSyncSettings settings) =>
        new() { Schedule = new(Every: settings.UpdatedAt.HasValue ? settings.SyncIntervalMinutes : 60) };

    internal static U9SyncTimingPolicy PurchaseAnalysis { get; } =
        new() { Schedule = new("Weekly", 1, At: new(3, 0)), TimeoutMinutes = 120 };
}

internal static class U9SyncPolicyEndpoints
{
    public static void MapU9SyncPolicies(this WebApplication app)
    {
        var endpoints = app.MapGroup("/api/u9-sync-policy").RequireAuthorization();
        endpoints.MapGet("/{job}", async (string job, HttpContext http, IU9SyncPolicyStore store, CancellationToken ct) =>
        {
            var company = await AuthorizeAsync(job, http, ct);
            var saved = await store.ReadAsync(job, company, ct);
            return Results.Ok(saved ?? await DefaultsAsync(job, company, http.RequestServices, ct));
        });
        endpoints.MapPut("/{job}", async (string job, U9SyncTimingPolicy input, HttpContext http,
            IU9SyncPolicyStore store, IPdmRepository repository, TimeProvider clock, CancellationToken ct) =>
        {
            var company = await AuthorizeAsync(job, http, ct);
            if (job == "procurement")
                input = input with
                {
                    AutomaticStartProjectCode = string.IsNullOrWhiteSpace(input.AutomaticStartProjectCode)
                        ? null : input.AutomaticStartProjectCode.Trim().ToUpperInvariant()
                };
            await store.SaveAsync(job, company, input, ct);
            await repository.AppendAuditAsync(new(Guid.NewGuid(), clock.GetUtcNow(), http.User.Identity!.Name!,
                "u9.sync-policy.update", "U9SyncTimingPolicy", job, "更新 U9C 同步时间设置。"), ct);
            return Results.Ok(input);
        });
        endpoints.MapGet("/{job}/attempts", async (string job, HttpContext http, IU9SyncAttemptStore attempts, CancellationToken ct) =>
        {
            var company = await AuthorizeAsync(job, http, ct);
            return Results.Ok(await attempts.ListAsync(new(job, company), 15, ct, allLanes: true));
        });
    }

    private static async Task<Guid?> AuthorizeAsync(string job, HttpContext http, CancellationToken ct)
    {
        if (job is not ("procurement" or "inventory" or "materials" or "purchase-analysis" or "purchase-cost"))
            throw new PdmNotFoundException("同步任务不存在。");
        var (actor, role) = PdmEndpointExtensions.CurrentUser(http.User);
        var repository = http.RequestServices.GetRequiredService<IPdmRepository>();
        var permission = job == "purchase-cost" ? PurchaseCostPermissions.Manage : PermissionCodes.StorageSettingsManage;
        if (!await repository.HasUserPermissionAsync(actor, role, permission, ct))
            throw new UnauthorizedAccessException("当前账号没有维护此同步任务的权限。");
        return job is "purchase-cost" or "purchase-analysis"
            ? TenantContext.CompanyId ?? throw new UnauthorizedAccessException("请先选择公司。")
            : null;
    }

    private static async Task<U9SyncTimingPolicy> DefaultsAsync(string job, Guid? company, IServiceProvider services, CancellationToken ct)
    {
        switch (job)
        {
            case "procurement":
                return U9SyncPolicyDefaults.Procurement(await services.GetRequiredService<IU9ProcurementRepository>().GetSettingsAsync(ct));
            case "materials":
                var materials = await services.GetRequiredService<U9MaterialFullSyncService>().GetSettingsAsync(ct);
                var tuning = services.GetRequiredService<U9MaterialSyncTuning>();
                return new()
                {
                    Schedule = materials.SyncIntervalHours == 24 ? new("Daily", 1, At: materials.ScheduleTime)
                        : new("Interval", materials.SyncIntervalHours * 60, At: materials.ScheduleTime),
                    TimeoutMinutes = tuning.IdleMinutes, FullCheckHours = tuning.FullIntervalHours, ProgressSeconds = tuning.ProgressSeconds
                };
            case "inventory":
                var inventory = await services.GetRequiredService<IU9InventoryRepository>().GetSettingsAsync(ct);
                return new() { Schedule = new(Every: inventory.SyncIntervalMinutes) };
            case "purchase-analysis":
                return U9SyncPolicyDefaults.PurchaseAnalysis;
            default:
                var cost = await services.GetRequiredService<PurchaseCostService>().SettingsAsync(company!.Value, ct);
                return new()
                {
                    Schedule = cost.IntervalMinutes % 1440 == 0 ? new("Daily", cost.IntervalMinutes / 1440, At: cost.StartTime)
                        : new("Interval", cost.IntervalMinutes, At: cost.StartTime),
                    TimeoutMinutes = 30
                };
        }
    }
}
