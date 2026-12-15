using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class WorkshopLayoutEndpoints
{
    public static void MapWorkshopLayoutEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/workshop-layout").RequireAuthorization();
        api.MapGet("/", (DateOnly? date, WorkshopLayoutService service, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            return service.ReadAsync(date, ct);
        });
        api.MapPut("/plan", (WorkshopPlanInput input, WorkshopLayoutService service, CancellationToken ct) =>
            service.SavePlanAsync(input, ct));
        api.MapPost("/allocations", (WorkshopAllocationInput input, WorkshopLayoutService service, CancellationToken ct) =>
            service.AllocateAsync(input, ct));
        api.MapPost("/release", (WorkshopReleaseInput input, WorkshopLayoutService service, CancellationToken ct) =>
            service.ReleaseAsync(input, ct));
        // Only the service knows whether the current revision represents company-level layout or project-level allocation.
        api.MapPost("/undo", (WorkshopVersion input, WorkshopLayoutService service, CancellationToken ct) =>
                service.UndoAsync(input, ct))
            .WithMetadata(RolePermissionCatalog.Permissions.Single(p => p.Code == WorkshopPermissions.View));
    }
}
