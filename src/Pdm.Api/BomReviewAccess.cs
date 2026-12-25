using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static class BomReviewAccess
{
    private static readonly BomKind[] Kinds = [BomKind.Standard, BomKind.NonStandard, BomKind.Electrical];

    public static async Task<IResult> ReadAsync(IPdmRepository repository, Guid projectId, string actor, CancellationToken ct)
    {
        var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, ct);
        var visible = Kinds.Where(access.CanView).ToArray();
        if (visible.Length == 0) return Results.Forbid();

        var result = new List<object>();
        Dictionary<string, string>? names = null;
        foreach (var package in await repository.ListActiveBomReviewsAsync(projectId, ct))
        {
            if (package.ProjectId != projectId || !BomReleaseLock.ActiveStates.Contains(package.State)) continue;
            var review = BomReleaseLock.From(package);
            var kinds = visible.Where(review.Covers).ToArray();
            if (kinds.Length == 0) continue;
            var details = access.CanReadRelease(package);
            var task = details && package.State != ReleasePackageState.Publishing
                ? package.ApprovalTasks.Where(t => t.Decision is null).OrderBy(t => t.StepOrder).FirstOrDefault()
                : null;
            string[] approverNames = [];
            if (task is not null)
            {
                names ??= (await repository.ListUsersAsync(ct)).ToDictionary(u => u.Username, u => u.DisplayName, StringComparer.OrdinalIgnoreCase);
                approverNames = (task.Participants?.Remaining() ?? [task.Assignee])
                    .Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(a => names.TryGetValue(a, out var name) && !string.IsNullOrWhiteSpace(name) ? name : "姓名待补充").ToArray();
            }
            foreach (var kind in kinds)
            {
                // A release may use a projected row ID. The work table retains the original instance ID.
                var ids = package.Scope == ReleaseScope.LegacyCombined ? new HashSet<Guid>() : review.ItemIds.ToHashSet();
                foreach (var item in review.SelectedItems.Where(item => item.Kind == kind))
                {
                    ids.Add(item.Id);
                    if (item.ReleaseTrackingId != Guid.Empty) ids.Add(item.ReleaseTrackingId);
                }
                if (ids.Count == 0 && !review.LocksAll(kind)) continue;
                result.Add(new
                {
                    itemIds = ids, kind = kind.ToString(), locksAll = review.LocksAll(kind),
                    number = details ? package.Number : "", scope = details ? package.Scope.ToString() : "",
                    state = details ? package.State.ToString() : "", nodeName = task?.StepName, approverNames
                });
            }
        }
        return Results.Ok(result);
    }
}
