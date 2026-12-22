using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static class ElectricalDrawingReleaseEndpoints
{
    internal static void MapElectricalDrawingReleases(this RouteGroupBuilder api)
    {
        var routes = api.MapGroup("/projects/{projectId:guid}/electrical-drawing-releases");
        routes.MapGet("", async (Guid projectId, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            return Results.Ok(await workflow.ReadElectricalDrawingReleasesAsync(projectId, actor, role, ct));
        });
        routes.MapGet("/{id:guid}/drawings", async (Guid projectId, Guid id, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            var (folderId, files) = await workflow.ReadPublishedElectricalDrawingsAsync(projectId, id, actor, role, ct);
            return Results.Ok(new { ProjectId = projectId, FolderId = folderId, Files = files.Select(ProjectFileEndpointExtensions.MapFile) });
        });
        routes.MapPost("", async (Guid projectId, DrawingDraft request, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            var draft = await workflow.CreateElectricalDrawingDraftAsync(projectId, request.VersionIds, request.Note, actor, role, ct);
            return Results.Ok(new { draft.Id });
        });
        routes.MapPost("/{id:guid}/{action}", async (Guid projectId, Guid id, string action, DrawingAction request,
            HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, ReleasePublishingCoordinator publishing, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, ElectricalDrawingReleasePermissions.Submit, ct);
            var package = await repository.FindReleasePackageAsync(id, ct);
            if (package?.ProjectId != projectId || package.Scope != ReleaseScope.ElectricalDrawing)
                throw new PdmNotFoundException("该项目没有此电气图纸发布包。");
            switch (action)
            {
                case "submit": await workflow.SubmitReleasePackageAsync(id, actor, role, ct); break;
                case "withdraw": await workflow.WithdrawReleasePackageAsync(id, actor, role, request.Comment ?? "", ct); break;
                case "delete": await workflow.DeleteReleasePackageDraftAsync(id, actor, role, ct); break;
                case "retry":
                    await workflow.QueueElectricalDrawingReleaseRetryAsync(package, actor, ct);
                    publishing.TryStart("ElectricalDrawingRetry");
                    break;
                default: return Results.NotFound();
            }
            return Results.NoContent();
        });
    }

    internal sealed record DrawingDraft(IReadOnlyList<Guid>? VersionIds, string? Note);
    internal sealed record DrawingAction(string? Comment);
}
