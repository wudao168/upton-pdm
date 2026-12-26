using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static class ReleaseReviewEndpoints
{
    internal static void MapReleaseReview(this RouteGroupBuilder api)
    {
        // The assigned inbox grants access to the current frozen task only. It is not a project-wide permission.
        api.MapPost("/release-review-progress/{taskId:guid}", async (Guid taskId, ReviewPulse pulse, HttpContext context,
            IPdmRepository repository, PdmWorkflowService workflow, ReleaseReviewService service, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            var package = await ((IReleaseReviewStore)repository).ReadReviewPackageAsync(taskId, ct)
                ?? throw new UnauthorizedAccessException("该审批已处理或当前不可办理，请刷新待办。");
            if (pulse.Emergency)
            {
                if (ElectricalApprovalPolicy.IsManaged(package)
                    || !await ApprovalEmergencyPolicy.CanAsync(repository, package.ProjectId, package.EmergencyRoleCodes, actor, role, ct))
                    throw new UnauthorizedAccessException("当前账号没有紧急代批权限。");
            }
            else await workflow.EnsureApprovalTaskActorAsync(package, taskId, actor, ct, pulse.Assigned && package.DrawingReview == null);
            if (!ElectricalApprovalPolicy.IsManaged(package) && (pulse.Emergency || !pulse.Assigned || package.DrawingReview != null))
            {
                var access = await ProjectBomAccess.ReadAsync(repository, package.ProjectId, actor, ct);
                if (!access.CanReadRelease(package))
                    throw new UnauthorizedAccessException("当前账号无权查看本次发布审批资料。");
                var visible = access.VisibleSnapshot(package);
                if (visible.NonStandardBomSnapshot.Count != package.NonStandardBomSnapshot.Count ||
                    visible.StandardBomSnapshot.Count != package.StandardBomSnapshot.Count ||
                    visible.ElectricalBomSnapshot.Count != package.ElectricalBomSnapshot.Count)
                    throw new UnauthorizedAccessException("缺少本次审核所需的物料查看权限，请联系管理员核对。");
            }
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(await service.PulseAsync(package, taskId, actor, pulse, ct));
        });

        api.MapGet("/release-packages/{releasePackageId:guid}/review-history", async (Guid releasePackageId,
            HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, _) = PdmEndpointExtensions.CurrentUser(context.User);
            var package = await repository.FindReleasePackageAsync(releasePackageId, ct)
                ?? throw new PdmNotFoundException("找不到发布包。");
            var access = await ProjectBomAccess.ReadAsync(repository, package.ProjectId, actor, ct);
            if (!access.CanReadRelease(package))
                throw new UnauthorizedAccessException("当前账号不能查看此发布记录。");
            var approvals = package.ApprovalTasks.SelectMany(Signed).ToArray();
            var store = (IReleaseReviewStore)repository;
            var names = approvals.Length == 0 ? null :
                await repository.ApprovalDisplayNamesAsync(approvals.Select(a => a.Actor).Distinct().ToArray(), ct);
            var result = new List<object>();
            foreach (var entry in approvals)
            {
                var data = await store.ReadReviewAsync(entry.Id, entry.Actor, ct);
                if (data.StartedAt == null) continue;
                var name = names?.GetValueOrDefault(entry.Actor);
                result.Add(new { taskId = entry.Id, reviewer = string.IsNullOrWhiteSpace(name) || name == entry.Actor
                    ? "姓名待补充" : name, data.StartedAt, entry.SignedAt, data.ElapsedMs, data.Seen, data.Total });
            }
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(result);
        });
    }

    private static IEnumerable<(Guid Id, string Actor, DateTimeOffset SignedAt)> Signed(ApprovalTask task)
    {
        var actors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var signature in task.Participants?.Signatures ?? [])
            if (actors.Add(signature.Actor)) yield return (task.Id,signature.Actor,signature.SignedAt);
        if (task.DecisionBy is { } actor && task.DecidedAt is { } at && actors.Add(actor)) yield return (task.Id,actor,at);
    }
}
