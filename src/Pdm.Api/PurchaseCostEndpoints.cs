using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

internal static class PurchaseCostEndpoints
{
    internal static void MapPurchaseCostEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/purchase-cost").RequireAuthorization();
        api.MapGet("/settings", async (PurchaseCostService service, CancellationToken ct) =>
            Results.Ok(await service.ReadAsync(Company(), ct)));
        api.MapPut("/settings", async (PurchaseCostSettings input, HttpContext context, PurchaseCostService service,
            PurchaseCostSyncHostedService worker, CancellationToken ct) =>
        {
            var saved = await service.SaveAsync(Company(), input, Actor(context), ct);
            worker.Wake();
            return Results.Ok(saved);
        });
        api.MapPost("/synchronize", async (HttpContext context, PurchaseCostService service, IPurchaseCostStore store,
            PurchaseCostSyncHostedService worker, CancellationToken ct) =>
        {
            var company = Company();
            _ = (await service.SettingsAsync(company, ct)).Normalize();
            await store.QueueAsync(company, Actor(context), ct);
            worker.Wake();
            return Results.Accepted(value: await service.ReadAsync(company, ct));
        });
    }

    private static Guid Company() => TenantContext.CompanyId ?? throw new UnauthorizedAccessException("请先选择要查看的公司。");
    private static string Actor(HttpContext context) => context.User.Identity?.Name ?? throw new UnauthorizedAccessException("请先登录。");
}
