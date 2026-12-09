using System.Data.Common;
using Microsoft.AspNetCore.Mvc;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal sealed class ProjectRecordAuditRead
{
    private const int RecentLimit = 200;
    private const int BatchLimit = 64;
    private static readonly string RecordsPermission = ProjectCenterPermissions.Tab("records");

    public static async Task<IResult> HandleAsync(Guid projectId, [FromQuery] Guid[] projectIds,
        HttpContext http, IPdmRepository repository, ILogger<ProjectRecordAuditRead> logger, CancellationToken ct)
    {
        if (projectIds.Length is 0 or > BatchLimit || projectIds.Contains(Guid.Empty))
            return Results.BadRequest(new { message = "请选择同一项目系列内的有效项目后重试。" });

        var actor = http.User.Identity?.Name ?? "";
        var ids = projectIds.Distinct().ToArray();
        var cachedAnchor = AuthorizationPolicy.TryGetRequestProjectGrant(projectId, actor, out var anchor);
        if (cachedAnchor && (anchor is null || !CanRead(anchor))) return Results.Forbid();
        var lookup = cachedAnchor ? ids.Where(id => id != projectId).ToArray() : ids.Append(projectId).Distinct().ToArray();
        var projects = await repository.FindProjectsAsync(lookup, ct);
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, lookup, projects, actor, ct, anchor?.Resource.Directory);
        if (!cachedAnchor) grants.TryGetValue(projectId, out anchor);
        if (anchor is null || !CanRead(anchor)) return Results.Forbid();

        var active = anchor.Resource.Project;
        var rootId = active.RootProjectId ?? active.ParentProjectId ?? active.Id;
        var results = new ProjectRecordAuditResult[ids.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, ids.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (index, token) =>
            {
                var id = ids[index];
                var grant = id == projectId ? anchor : grants.GetValueOrDefault(id);
                if (grant is null || !CanRead(grant) || !IsFamily(grant.Resource, active.OrganizationId, rootId, projectId))
                {
                    results[index] = new(id, StatusCodes.Status403Forbidden, []);
                    return;
                }

                try
                {
                    var recent = await repository.ListProjectRecordAuditAsync(id, RecentLimit, token);
                    results[index] = new(id, StatusCodes.Status200OK, recent.Where(IsDisplayedRecord).ToArray());
                }
                catch (Exception error) when (!token.IsCancellationRequested && (error is DbException or TimeoutException))
                {
                    logger.LogWarning(error, "暂时无法读取项目 {ProjectId} 的记录。", id);
                    results[index] = new(id, StatusCodes.Status503ServiceUnavailable, []);
                }
            });
        return Results.Ok(results);
    }

    private static bool CanRead(AuthorizationPolicy.ProjectGrantSnapshot grant) =>
        grant.Allows(PermissionCodes.ProjectView) && grant.Allows(RecordsPermission);

    private static bool IsFamily(AuthorizationPolicy.Context resource, Guid? companyId, Guid rootId, Guid anchorId) =>
        resource.Project.OrganizationId == companyId && (resource.Project.Id == anchorId || resource.Project.Id == rootId
            || resource.Project.RootProjectId == rootId || resource.Ancestors?.Contains(rootId) == true);

    private static bool IsDisplayedRecord(AuditEntry entry) =>
        entry.Action is "project.manager-note" or "project.todo.create" or "release-package.publish" or "project-plan.bom-release"
        || entry.Action == "project-plan.progress" && entry.Detail.EndsWith("；100%", StringComparison.Ordinal);
}

public sealed record ProjectRecordAuditResult(Guid ProjectId, int Status, IReadOnlyList<AuditEntry> Entries);
