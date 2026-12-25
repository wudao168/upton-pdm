using System.Text.Json.Serialization;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static class BomFinalizationEndpoints
{
    private sealed record FinalizeRequest([property: JsonConverter(typeof(JsonStringEnumConverter<BomKind>))] BomKind Kind,
        Guid ReleasePackageId, Guid? ExpectedId);

    internal static void MapBomFinalizations(this RouteGroupBuilder api)
    {
        var routes = api.MapGroup("/projects/{projectId:guid}/bom-finalizations");
        routes.MapGet("", async (Guid projectId, HttpContext context, IPdmRepository repository, TimeProvider clock, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            return Results.Ok(await new BomFinalizationService(repository, clock).ReadAsync(projectId, actor, role, ct));
        });
        routes.MapPost("", async (Guid projectId, FinalizeRequest request, HttpContext context, IPdmRepository repository,
            TimeProvider clock, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            return Results.Ok(await new BomFinalizationService(repository, clock).SetAsync(projectId, request.Kind,
                request.ReleasePackageId, request.ExpectedId, actor, role, ct));
        });
    }
}
