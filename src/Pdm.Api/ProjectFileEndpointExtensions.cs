using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class ProjectFileEndpointExtensions
{
    public static void MapProjectFileEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        const string workbookMimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
        foreach (var kind in ProjectFileFormPermissions.Kinds)
        {
            var path = "/projects/{projectId:guid}/files/" + kind;
            api.MapGet(path, async (Guid projectId, HttpContext context, ProjectFileFormService service, CancellationToken ct) =>
            {
                var (actor, role) = CurrentUser(context.User);
                return Results.Ok(await service.ListAsync(projectId, kind, actor, role, ct));
            });
            api.MapGet(path + "/template", async (Guid projectId, HttpContext context, ProjectFileFormService service, CancellationToken ct) =>
            {
                var (actor, role) = CurrentUser(context.User);
                var result = await service.DownloadTemplateAsync(projectId, kind, actor, role, ct);
                context.Response.Headers.CacheControl = "no-store";
                return Results.File(result.Content, workbookMimeType, result.FileName);
            });
            api.MapGet(path + "/{formId:guid}", async (Guid projectId, Guid formId, HttpContext context, ProjectFileFormService service, CancellationToken ct) =>
            {
                var (actor, role) = CurrentUser(context.User);
                return Results.Ok(await service.ReadAsync(projectId, kind, formId, actor, role, ct));
            });
            api.MapPut(path + "/{formId:guid}", async (Guid projectId, Guid formId, SaveProjectFileForm input, HttpContext context, ProjectFileFormService service, CancellationToken ct) =>
            {
                var (actor, role) = CurrentUser(context.User);
                return Results.Ok(await service.SaveAsync(projectId, kind, formId, input, actor, role, ct));
            });
            if (ProjectFileFormPermissions.IsAcceptance(kind))
            {
                api.MapGet(path + "/{formId:guid}/excel", async (Guid projectId, Guid formId, HttpContext context, ProjectFileFormService service, CancellationToken ct) =>
                {
                    var (actor, role) = CurrentUser(context.User);
                    var result = await service.ExportAcceptanceAsync(projectId, kind, formId, actor, role, ct);
                    return Results.File(result.Content, workbookMimeType, result.FileName);
                });
            }
            api.MapPost(path + "/{formId:guid}/archive", async (Guid projectId, Guid formId, ArchiveProjectFileFormRequest input, HttpContext context, ProjectFileFormService service, CancellationToken ct) =>
            {
                var (actor, role) = CurrentUser(context.User);
                return Results.Ok(await service.ArchiveAsync(projectId, kind, formId, input.ExpectedRowVersion, actor, role, ct));
            });
        }
        api.MapGet("/projects/{projectId:guid}/files", async (Guid projectId, Guid? folderId, bool? includeDeleted, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.ListAsync(projectId, folderId, includeDeleted ?? false, actor, role, cancellationToken)).Select(MapFile));
        });
        api.MapPost("/projects/{projectId:guid}/folders/{folderId:guid}/children", async (Guid projectId, Guid folderId, CreateProjectFolderRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapFolder(await service.CreateFolderAsync(projectId, folderId, request.Name, actor, role, cancellationToken)));
        });
        api.MapPatch("/projects/{projectId:guid}/folders/{folderId:guid}", async (Guid projectId, Guid folderId, RenameProjectEntryRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapFolder(await service.RenameFolderAsync(projectId, folderId, request.Name, actor, role, cancellationToken)));
        });
        api.MapPost("/projects/{projectId:guid}/folders/{folderId:guid}/move", async (Guid projectId, Guid folderId, MoveProjectEntryRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapFolder(await service.MoveFolderAsync(projectId, folderId, request.FolderId, actor, role, cancellationToken)));
        });
        api.MapDelete("/projects/{projectId:guid}/folders/{folderId:guid}", async (Guid projectId, Guid folderId, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await service.DeleteFolderAsync(projectId, folderId, actor, role, cancellationToken);
            return Results.NoContent();
        });
        api.MapPost("/projects/{projectId:guid}/folders/{folderId:guid}/file-uploads", async (Guid projectId, Guid folderId, StartProjectFileUploadRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.StartUploadAsync(projectId, folderId, request.FileName, request.TotalLength, request.Sha256, actor, role, cancellationToken));
        });
        api.MapPost("/projects/{projectId:guid}/folders/{folderId:guid}/electrical-drawing-uploads", async (Guid projectId, Guid folderId, StartProjectFileUploadRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.StartUploadAsync(projectId, folderId, request.FileName, request.TotalLength,
                request.Sha256, actor, role, cancellationToken, electricalDrawings: true));
        });
        api.MapPut("/project-file-uploads/{sessionId:guid}/chunks/{chunkIndex:int}", async (Guid sessionId, int chunkIndex, HttpRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            return Results.Ok(await service.WriteChunkAsync(sessionId, chunkIndex, request.Body, actor, cancellationToken));
        });
        api.MapPost("/project-file-uploads/{sessionId:guid}/complete", async (Guid sessionId, CompleteProjectFileUploadRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapFile(await service.CompleteUploadAsync(sessionId, request.Comment, actor, role, cancellationToken)));
        });
        api.MapDelete("/project-file-uploads/{sessionId:guid}", async (Guid sessionId, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            await service.CancelUploadAsync(sessionId, actor, cancellationToken);
            return Results.NoContent();
        });
        api.MapGet("/projects/{projectId:guid}/files/{fileId:guid}/versions", async (Guid projectId, Guid fileId, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.ListVersionsAsync(projectId, fileId, actor, role, cancellationToken)).Select(MapVersion));
        });
        api.MapGet("/projects/{projectId:guid}/files/{fileId:guid}/content", async (Guid projectId, Guid fileId, Guid? versionId, bool? download, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var result = await service.OpenDownloadAsync(projectId, fileId, versionId, actor, role, cancellationToken);
            var contentType = result.Version.DownloadOnly ? "application/octet-stream" : ContentType(result.Version.FileName);
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (result.Version.DownloadOnly) context.Response.Headers.CacheControl = "private, no-store";
            var fileName = download == false && contentType != "application/octet-stream" ? null : result.File.FileName;
            return Results.File(result.Content, contentType, fileName, enableRangeProcessing: true);
        });
        api.MapGet("/projects/{projectId:guid}/files/{fileId:guid}/preview", async (Guid projectId, Guid fileId, Guid? versionId,
            Guid? expectedVersionId, int? sheet, int? firstRow, int? firstColumn, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (sheet is int sheetIndex)
                return (IResult)Results.Ok(await service.ReadSpreadsheetPreviewAsync(projectId, fileId, versionId, expectedVersionId,
                    sheetIndex, firstRow ?? 1, firstColumn ?? 1, actor, role, cancellationToken));
            var (file, contentType) = await service.OpenPreviewAsync(projectId, fileId, versionId, actor, role, cancellationToken);
            return Results.File(file.Content, contentType, enableRangeProcessing: true);
        });
        api.MapPatch("/projects/{projectId:guid}/files/{fileId:guid}", async (Guid projectId, Guid fileId, RenameProjectEntryRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapFile(await service.RenameAsync(projectId, fileId, request.Name, actor, role, cancellationToken)));
        });
        api.MapPut("/projects/{projectId:guid}/files/{fileId:guid}/description", async (Guid projectId, Guid fileId, UpdateProjectFileDescriptionRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapFile(await service.UpdateDescriptionAsync(projectId, fileId, request.Description, actor, role, cancellationToken)));
        });
        api.MapPost("/projects/{projectId:guid}/files/{fileId:guid}/move", async (Guid projectId, Guid fileId, MoveProjectEntryRequest request, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapFile(await service.MoveAsync(projectId, fileId, request.FolderId, actor, role, cancellationToken)));
        });
        api.MapDelete("/projects/{projectId:guid}/files/{fileId:guid}", async (Guid projectId, Guid fileId, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapFile(await service.SetDeletedAsync(projectId, fileId, true, actor, role, cancellationToken)));
        });
        api.MapPost("/projects/{projectId:guid}/files/{fileId:guid}/restore", async (Guid projectId, Guid fileId, HttpContext context, ProjectFileService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapFile(await service.SetDeletedAsync(projectId, fileId, false, actor, role, cancellationToken)));
        });
    }

    internal static object MapFile(ProjectFile file) => new { file.Id, file.RootProjectId, file.FolderId, file.FileName, file.Description, file.CreatedBy, file.CreatedAt, file.UpdatedBy, file.UpdatedAt, file.DeletedAt, file.DeletedBy, CurrentVersion = file.CurrentVersion is null ? null : MapVersion(file.CurrentVersion) };
    private static object MapVersion(ProjectFileVersion version) => new { version.Id, version.ProjectFileId, version.VersionNumber, version.FileName, version.FileLength, version.Sha256, version.UploadedBy, version.UploadedAt, version.Comment, version.DownloadOnly };
    private static object MapFolder(ProjectFolder folder) => new { folder.Id, folder.RootProjectId, folder.ParentFolderId, folder.TargetProjectId, folder.FolderKey, folder.TemplateKey, folder.Name, Purpose = folder.Purpose.ToString(), folder.SortOrder, folder.IsSystem, folder.InheritPermissions };
    private static string ContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch { ".pdf" => "application/pdf", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".txt" or ".csv" or ".md" => "text/plain; charset=utf-8", ".mp4" => "video/mp4", _ => "application/octet-stream" };
    private static (string Actor, UserRole Role) CurrentUser(ClaimsPrincipal principal)
    {
        var actor = principal.Identity?.Name ?? throw new UnauthorizedAccessException("登录信息无效。");
        var role = principal.FindFirstValue(ClaimTypes.Role) ?? throw new UnauthorizedAccessException("角色信息无效。");
        return (actor, Enum.Parse<UserRole>(role));
    }
}

public sealed record ArchiveProjectFileFormRequest(long ExpectedRowVersion);
