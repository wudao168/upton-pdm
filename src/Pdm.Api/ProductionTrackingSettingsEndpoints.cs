using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

public static class ProductionTrackingSettingsEndpoints
{
    public static void MapProductionTrackingSettingsEndpoints(this WebApplication app)
    {
        const string path = "/api/production-tracking/settings";
        app.MapGet(path, async (HttpContext context, ProductionTrackingService service, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            return Results.Ok(await service.ReadTrackingSettingsAsync(actor, role, ct));
        }).RequireAuthorization();
        app.MapPut(path, async (SaveProductionTrackingSettings input, HttpContext context, ProductionTrackingService service, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            return Results.Ok(await service.SaveTrackingSettingsAsync(input, actor, role, ct));
        }).RequireAuthorization();
    }
}
