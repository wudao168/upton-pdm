using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class ProjectApplicationEndpoints
{
    public static void MapProjectApplicationEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/project-applications").RequireAuthorization();
        api.MapPut("/projects/{projectId:guid}/order-date", async (Guid projectId, ProjectOrderDateInput input, HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.UpdateOrderDateAsync(projectId, input, Actor(context), Role(context), ct)));
        // The main project locates the source application. The application still defines the authorization scope.
        api.MapGet("/projects/{mainProjectId:guid}/contract", async (Guid mainProjectId, HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ReadContractByProjectAsync(mainProjectId, Actor(context), Role(context), ct)));
        api.MapGet("", async (HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetAsync(Actor(context), Role(context), ct)));
        api.MapGet("/{id:guid}", async (Guid id, HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.DetailAsync(id, Actor(context), Role(context), ct)));
        api.MapPost("", async (SaveProjectApplicationInput input, HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.SaveAsync(null, input, Actor(context), Role(context), ct)));
        api.MapPut("/{id:guid}", async (Guid id, SaveProjectApplicationInput input, HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.SaveAsync(id, input, Actor(context), Role(context), ct)));
        MapPresalesUploads(api.MapGroup("/presales-uploads"));
        MapPresalesUploads(api.MapGroup("/{applicationId:guid}/presales-uploads"));
        api.MapPut("/{id:guid}/presales", async (Guid id, SaveProjectApplicationPresalesChecklist input, HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.SavePresalesChecklistAsync(id, input, Actor(context), Role(context), ct)));
        api.MapPost("/{id:guid}/presales/{key}/supplement", async (Guid id, string key, SupplementProjectApplicationPresalesItem input,
            HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.SupplementPresalesItemAsync(id, key, input, Actor(context), Role(context), ct)));
        api.MapGet("/{id:guid}/presales/files/{fileId:guid}", async (Guid id, Guid fileId, HttpContext context, ProjectApplicationPresalesService service, CancellationToken ct) =>
        {
            var file = await service.DownloadAsync(id, fileId, Actor(context), Role(context), ct);
            return Results.File(file.Content, "application/octet-stream", file.FileName);
        });
        api.MapPut("/{id:guid}/contract", async (Guid id, SupplementProjectApplicationContractInput input, HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.SupplementContractAsync(id, input, Actor(context), Role(context), ct)));
        api.MapPost("/{id:guid}/withdraw", async (Guid id, ProjectApplicationActionInput input, HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.WithdrawAsync(id, input, Actor(context), Role(context), ct)));
        api.MapPost("/{id:guid}/return", async (Guid id, ProjectApplicationActionInput input, HttpContext context, ProjectApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ReturnAsync(id, input, Actor(context), Role(context), ct)));
        api.MapPost("/{id:guid}/approve", async (Guid id, ProjectApplicationApprovalInput input, HttpContext context, ProjectApplicationService service,
            DingTalkConfigurationService dingTalk, CancellationToken ct) =>
        {
            var actor = Actor(context);
            var role = Role(context);
            var result = await service.ApproveAsync(id, input, actor, role, ct);
            if (result.ProjectId is Guid projectId) await dingTalk.EnsureProjectBindingCommandAsync(projectId, ct);
            return Results.Ok(result);
        });
    }

    private static void MapPresalesUploads(RouteGroupBuilder uploads)
    {
        uploads.MapPost("", async (Guid? applicationId, StartProjectFileUploadRequest input, HttpContext context, ProjectApplicationPresalesService service, CancellationToken ct) =>
        {
            var session = await service.StartAsync(input.FileName, input.TotalLength, input.Sha256, Actor(context), Role(context), ct, applicationId);
            return Results.Ok(new { session.Id, session.ChunkSize });
        });
        uploads.MapPut("/{id:guid}/chunks/{index:int}", async (Guid? applicationId, Guid id, int index, HttpContext context, ProjectApplicationPresalesService service, CancellationToken ct) =>
        {
            await service.WriteAsync(id, index, context.Request.Body, Actor(context), Role(context), ct, applicationId);
            return Results.NoContent();
        });
        uploads.MapPost("/{id:guid}/complete", async (Guid? applicationId, Guid id, HttpContext context, ProjectApplicationPresalesService service, CancellationToken ct) =>
            Results.Ok(await service.CompleteAsync(id, Actor(context), Role(context), ct, applicationId)));
        uploads.MapDelete("/{id:guid}", async (Guid? applicationId, Guid id, HttpContext context, ProjectApplicationPresalesService service, CancellationToken ct) =>
        {
            await service.CancelAsync(id, Actor(context), Role(context), ct, applicationId);
            return Results.NoContent();
        });
    }
    private static string Actor(HttpContext context) => context.User.Identity?.Name ?? throw new UnauthorizedAccessException("登录信息无效。");
    private static UserRole Role(HttpContext context) => Enum.Parse<UserRole>(context.User.FindFirstValue(ClaimTypes.Role) ?? throw new UnauthorizedAccessException("角色信息无效。"));
}
