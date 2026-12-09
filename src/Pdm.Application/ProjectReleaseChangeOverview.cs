using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ReleaseChangeReasonCount(string Reason, int Count);
public sealed record ReleaseChangeOverviewGroup(string Category, int Count, IReadOnlyList<ReleaseChangeReasonCount> Reasons);
public sealed record PublishedSupplementChange(Guid Id, ReleaseScope Scope, string? ChangeReason,
    IReadOnlyList<ReleaseChangeReasonSelection> ChangeReasonSelections);

public sealed class ProjectReleaseChangeOverview(IPdmRepository repository)
{
    public static IReadOnlyDictionary<ReleaseScope, BomKind> Categories { get; } = new Dictionary<ReleaseScope, BomKind>
    {
        [ReleaseScope.StandardSupplement] = BomKind.Standard,
        [ReleaseScope.NonStandardSupplement] = BomKind.NonStandard,
        [ReleaseScope.ElectricalSupplement] = BomKind.Electrical
    }.AsReadOnly();

    public async Task<IReadOnlyList<ReleaseChangeOverviewGroup>> ReadAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var selected = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        if (selected is null || !CanReadRelease(selected) || !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectView, ct))
            throw new UnauthorizedAccessException("当前账号无权查看该项目的发布记录。");

        IReadOnlyList<Guid> readableProjectIds = [projectId];
        if (selected.Resource.Project.ParentProjectId is null)
        {
            var family = (await repository.ListProjectFamilyHeadersAsync(projectId, ct))
                .Where(project => project.OrganizationId == selected.Resource.Project.OrganizationId).ToArray();
            var childIds = family.Where(project => project.Id != projectId).Select(project => project.Id).ToArray();
            var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, childIds, family, actor, ct, selected.Resource.Directory);
            readableProjectIds = family.Where(project => project.Id == projectId ||
                (grants.TryGetValue(project.Id, out var grant) && CanReadRelease(grant))).Select(project => project.Id).ToArray();
        }

        var releases = await repository.ListPublishedSupplementChangesAsync(readableProjectIds, ct);
        var unique = releases.DistinctBy(item => item.Id).ToArray();
        var byCategory = unique.ToLookup(item => Categories[item.Scope]);
        return [
            Summarize("All", unique),
            Summarize(nameof(BomKind.Standard), byCategory[BomKind.Standard]),
            Summarize(nameof(BomKind.NonStandard), byCategory[BomKind.NonStandard]),
            Summarize(nameof(BomKind.Electrical), byCategory[BomKind.Electrical])
        ];
    }

    private static bool CanReadRelease(AuthorizationPolicy.ProjectGrantSnapshot grant) =>
        grant.Allows(PermissionCodes.ProjectView) && grant.Allows(PermissionCodes.ProjectContentView) &&
        grant.Allows(ProjectCenterPermissions.Tab("release")) && grant.Allows("release.view");

    private static ReleaseChangeOverviewGroup Summarize(string category, IEnumerable<PublishedSupplementChange> packages)
    {
        var reasons = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var package in packages)
        {
            count++;
            foreach (var reason in Reasons(package).Distinct(StringComparer.OrdinalIgnoreCase))
                reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
        }
        return new(category, count, reasons.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ReleaseChangeReasonCount(pair.Key, pair.Value)).ToArray());
    }

    private static IEnumerable<string> Reasons(PublishedSupplementChange package)
    {
        if (package.ChangeReasonSelections.Count > 0)
            return package.ChangeReasonSelections.Where(reason => reason.CategoryCode != "FormalSupplement")
                .Select(reason => reason.Reason.Trim()).Where(reason => reason.Length > 0 && reason != "正式补充");

        return (package.ChangeReason ?? "").Split(['；', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(reason =>
            {
                var parts = reason.Split(" / ", 2, StringSplitOptions.TrimEntries);
                return parts[0] == "其他" ? parts[0] : parts[^1];
            }).Where(reason => reason.Length > 0 && reason != "正式补充");
    }
}
