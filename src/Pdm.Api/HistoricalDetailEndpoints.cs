using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

public static class HistoricalDetailEndpoints
{
    public sealed record TargetRequest(Guid CompanyId, Guid? ProjectId);
    public sealed record BatchRequest(Guid CompanyId, HistoryDetailRequest[] Projects);
    public sealed record ProgressRequest(Guid CompanyId, Guid? Id, string? Command);
    public static void MapHistoricalDetailEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/bom-history/details").RequireAuthorization();
        group.MapPost("/targets", async (TargetRequest body, HistoricalDetailService service, HttpContext ctx, CancellationToken ct) =>
        {
            var (actor, role) = BomHeaderEndpointExtensions.CurrentUser(ctx.User);
            return Results.Ok(await service.TargetsAsync(body.CompanyId, body.ProjectId, actor, role, ct));
        });
        foreach (var action in new[] { "preview", "confirm", "undo" })
            group.MapPost("/" + action, async (HistoryDetailRequest body, HistoricalDetailService service, HttpContext ctx, CancellationToken ct) =>
            {
                var (actor, role) = BomHeaderEndpointExtensions.CurrentUser(ctx.User);
                if (action != "undo") return Results.Ok(await service.RunAsync(body, actor, role, action == "confirm", ct));
                await service.UndoAsync(body, actor, role, ct);
                return Results.Ok(new { message = "已撤销本次明细同步，保留料品主档和审计记录。" });
            });
        group.MapPost("/jobs", async (BatchRequest request, HistoricalBomJobs jobs, HistoricalBomJobWorker worker, CancellationToken ct) =>
        {
            var job = await jobs.StartDetailsAsync(request.CompanyId, request.Projects, ct);
            worker.Notify();
            return Results.Ok(job);
        });
        group.MapPost("/progress", async (ProgressRequest request, HistoricalBomJobs jobs, HistoricalBomJobWorker worker, CancellationToken ct) =>
        {
            var job = await jobs.DetailProgressAsync(request.CompanyId, request.Id, request.Command, ct);
            if (request.Command is not null && job?.Status == "queued") worker.Notify();
            return Results.Ok(new { job });
        });
    }
}
