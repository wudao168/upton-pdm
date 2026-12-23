using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

internal static class ProjectDetailsExport
{
    internal sealed record ExportRequest(IReadOnlyList<Guid>? MainProjectIds);

    public static async Task<IResult> HandleAsync(ExportRequest request, HttpContext context,
        IPdmRepository repository, TimeProvider timeProvider, CancellationToken ct)
    {
        var selected = request.MainProjectIds?.ToHashSet() ?? [];
        if (selected.Count == 0 || selected.Contains(Guid.Empty))
            return Results.Problem(detail: "请勾选需要导出的主项目。", statusCode: StatusCodes.Status400BadRequest);

        var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
        var projects = (await repository.ListProjectNavigationForUserAsync(actor, role, ct))
            .Where(project => project.CanReadContent && project.EffectiveProjectPermissions.Contains(ProjectCenterPermissions.Export))
            .ToArray();
        var mainProjects = projects.Where(project => project.ParentProjectId is null && selected.Contains(project.Id)).ToArray();
        if (mainProjects.Length != selected.Count) return Results.Forbid();

        var rows = projects.Where(project => selected.Contains(project.ParentProjectId is Guid parentId
            ? project.RootProjectId ?? parentId : project.Id)).ToArray();
        var directory = await repository.GetOrganizationDirectoryAsync(ct);
        var now = timeProvider.GetUtcNow().ToOffset(TimeSpan.FromHours(8));
        var bytes = ProjectDetailsWorkbook.Write(rows, mainProjects, directory, actor, now, ct);
        context.Response.Headers.CacheControl = "no-store";
        return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ProjectDetailsWorkbook.FileName(mainProjects, now));
    }
}
