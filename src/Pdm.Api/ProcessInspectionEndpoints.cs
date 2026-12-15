using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class ProcessInspectionEndpoints
{
    public static void MapProcessInspectionEndpoints(this WebApplication app)
    {
        static string Actor(ClaimsPrincipal user) => user.Identity?.Name ?? throw new UnauthorizedAccessException("请先登录。");
        static UserRole Role(ClaimsPrincipal user) => Enum.TryParse<UserRole>(user.FindFirstValue(ClaimTypes.Role), out var role)
            ? role : throw new UnauthorizedAccessException("会话已失效，请重新登录。");

        var api = app.MapGroup("/api/production-mobile/inspections").RequireAuthorization();
        api.MapGet("/projects", (ClaimsPrincipal user, ProcessInspectionService service, CancellationToken ct) =>
            service.AssemblyProjectsAsync(Actor(user), Role(user), ct));
        api.MapGet("/incoming", (ClaimsPrincipal user, ProcessInspectionService service, CancellationToken ct) =>
            service.PendingAsync(Actor(user), Role(user), ct));
        var project = api.MapGroup("/projects/{projectId:guid}");
        project.MapGet("", (Guid projectId, bool? mobile, ClaimsPrincipal user, ProcessInspectionService service, CancellationToken ct) =>
            service.PageAsync(projectId, mobile == true, Actor(user), Role(user), ct));
        project.MapPut("/templates", (Guid projectId, InspectionTemplate input, ClaimsPrincipal user, ProcessInspectionService service, CancellationToken ct) =>
            service.SaveTemplateAsync(projectId, input, Actor(user), ct));
        project.MapPost("/records", (Guid projectId, SubmitInspection input, ClaimsPrincipal user, ProcessInspectionService service, CancellationToken ct) =>
            service.SubmitAsync(projectId, input, Actor(user), Role(user), ct))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16 * 1024 * 1024));
        project.MapPost("/records/{id:guid}/link-issue", (Guid projectId, Guid id, ClaimsPrincipal user, ProcessInspectionService service, CancellationToken ct) =>
            service.RetryLinkAsync(projectId, id, Actor(user), Role(user), ct));
        project.MapGet("/records/{recordId:guid}/files/{fileId:guid}", async (Guid projectId, Guid recordId, Guid fileId,
            ClaimsPrincipal user, ProcessInspectionService service, HttpContext context, CancellationToken ct) =>
        {
            var (bytes, name) = await service.DownloadAsync(projectId, recordId, fileId, Actor(user), ct);
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(bytes, "application/octet-stream", name);
        });
    }
}
