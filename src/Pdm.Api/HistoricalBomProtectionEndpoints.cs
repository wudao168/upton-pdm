using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

public static class HistoricalBomProtectionEndpoints
{
    public static void MapHistoricalBomProtectionEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/materials/bom-headers/history/protection").RequireAuthorization();
        foreach (var action in new[] { "preview", "confirm" })
            group.MapPost("/" + action, async (HistoricalBomReview body, HistoricalBomProtectionService service,
                HttpContext ctx, CancellationToken ct) =>
            {
                var (actor, role) = BomHeaderEndpointExtensions.CurrentUser(ctx.User);
                return Results.Ok(await service.ReviewAsync(body, action == "confirm", actor, role, ct));
            });
    }
}
