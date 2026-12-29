using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static class ElectricalApprovalEndpoints
{
    // 待办权限不授予浏览全部项目资料、下载图纸或发起通用发布的权限。
    internal static void MapElectricalApprovals(this RouteGroupBuilder api)
    {
        api.MapGet("/electrical-approval-tasks/{taskId:guid}", async (Guid taskId, HttpContext context,
            IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, _) = PdmEndpointExtensions.CurrentUser(context.User);
            var package = await repository.FindReleasePackageByApprovalTaskAsync(taskId, ct);
            if (package is null || await ElectricalApprovalPolicy.ReadPendingProjectAsync(repository, package, taskId, actor, ct) is not { } project)
                throw new UnauthorizedAccessException("该电气审批已处理或未分配给你，请刷新待办。");
            var task = package.ApprovalTasks.Single(t => t.Id == taskId);
            var submitter = await repository.FindUserAsync(task.Participants!.ElectricalApproval!.Submitter, ct);
            var ids = package.SelectedBomItemIds.ToHashSet();
            static object Line(BomItem i) => new
            {
                i.Id, i.Kind, i.Sequence, i.DrawingNumber, i.Name, i.Material, i.Specification,
                i.Brand, i.Quantity, i.Unit, i.Revision, i.Remark
            };
            var frozen = package.ElectricalBomSnapshot.Where(i => i.Kind == BomKind.Electrical && i.ProjectId == package.ProjectId
                && (ids.Count > 0 ? ids.Contains(i.Id) : package.ConfirmedRemovedBomItemIds.Count == 0)).ToArray();
            object[] removedItems = [];
            if (package.ConfirmedRemovedBomItemIds.Count > 0 && package.ElectricalBomVersionId is Guid versionId
                && await repository.FindBomVersionAsync(package.ProjectId, versionId, ct) is { Kind: BomKind.Electrical, BaseVersionId: Guid baseId } bound
                && bound.ProjectId == package.ProjectId
                && await repository.FindBomVersionAsync(package.ProjectId, baseId, ct) is { Kind: BomKind.Electrical, State: BomVersionState.Released } baseline
                && baseline.ProjectId == package.ProjectId)
            {
                var removed = package.ConfirmedRemovedBomItemIds.ToHashSet();
                removedItems = baseline.Items.Where(i => i.ProjectId == package.ProjectId && i.Kind == BomKind.Electrical
                    && removed.Contains(i.Id)).Select(Line).ToArray();
            }
            context.Response.Headers.CacheControl = "private, no-store";
            var progress = package.Scope == ReleaseScope.ElectricalDrawing
                ? (await ElectricalReviewProgress.ReadAsync(repository, [package], actor, ct))[package.Id] : null;
            return Results.Ok(new
            {
                taskId, package.ProjectId, ProjectCode = project.Code, ProjectName = project.Name,
                ApprovalProgress = progress,
                PackageNumber = package.Number, Stage = task.Stage.ToString(), task.StepName,
                SubmitterName = string.IsNullOrWhiteSpace(submitter?.DisplayName) ? "姓名待补充" : submitter.DisplayName,
                package.CreatedAt, Scope = package.Scope.ToString(), package.ChangeReason, package.WholeSetMultiplier,
                SetSelection = AssignedApprovalEndpoints.ApprovalSelection(package, frozen),
                package.DrawingRequiredOn, package.DrawingPriority, package.ConfirmedRemovedBomItemIds,
                RequireOpinion = task.Participants.Policy?.RequireOpinion == true, items = frozen.Select(Line).ToArray(), removedItems,
                Release = package.Scope == ReleaseScope.ElectricalDrawing ? null : AssignedApprovalEndpoints.BomApprovalRelease(package, task, frozen),
                DrawingFiles = package.ElectricalDrawingFiles
            });
        });

        api.MapGet("/electrical-approval-tasks/{taskId:guid}/drawings/{versionId:guid}", async (Guid taskId, Guid versionId,
            HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, _) = PdmEndpointExtensions.CurrentUser(context.User);
            var package = await repository.FindReleasePackageByApprovalTaskAsync(taskId, ct);
            if (package?.Scope != ReleaseScope.ElectricalDrawing
                || await ElectricalApprovalPolicy.ReadPendingProjectAsync(repository, package, taskId, actor, ct) is not { } project)
                throw new UnauthorizedAccessException("该电气图纸审批已处理或未分配给你，请刷新待办。");
            var file = package.ElectricalDrawingFiles.SingleOrDefault(item => item.VersionId == versionId)
                ?? throw new PdmNotFoundException("该图纸版本未包含在本次审批中。");
            var vault = StorageLocationPolicy.Normalize(project.VaultLocation);
            var path = StorageLocationPolicy.ResolveUnder(vault, Path.Combine(".release-staging", package.Number, file.FileName));
            if (!await ReleaseDeliveryFiles.MatchesAsync(path, file.FileLength, file.Sha256, ct))
                throw new PdmConflictException("图纸暂存文件校验失败，请联系发布人核对。");
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(path, "application/pdf", file.FileName);
        });

        api.MapPost("/electrical-approval-tasks/{taskId:guid}/decision", async (Guid taskId, DecisionInput input,
            HttpContext context, IPdmRepository repository, PdmWorkflowService workflow,
            ReleasePublishingCoordinator publishing, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            var decision = input.Decision switch
            {
                nameof(ApprovalDecision.Approved) => ApprovalDecision.Approved,
                nameof(ApprovalDecision.Rejected) => ApprovalDecision.Rejected,
                _ => throw new PdmRuleException("请选择通过或退回。")
            };
            var updated = await workflow.DecideAsync(taskId, actor, role, decision,
                input.Comment, ct, publishImmediately: false, electricalOnly: true);
            if (updated.State == ReleasePackageState.Publishing) publishing.TryStart("FinalApproval");
            return Results.NoContent();
        });
    }

    internal sealed record DecisionInput(string? Decision, string? Comment);

    internal static async Task AppendPendingAsync(IPdmRepository repository, string actor, IReadOnlyList<Project> projects,
        ILookup<Guid, PendingApprovalTask> pending, List<MyApprovalTaskResponse> results, CancellationToken ct)
    {
        if (!pending.Any(group => group.Any(t => t.ElectricalApproval && t.Participants?.CanSign(actor) == true))) return;
        var user = await repository.FindUserAsync(actor, ct);
        if (user is not { IsActive: true }) return;
        var settings = await repository.GetAuthorizationSettingsAsync(ct);
        OrganizationDirectory? directory = null;
        foreach (var project in projects)
        {
            if (project.OrganizationId is not Guid companyId || companyId != TenantContext.CompanyId) continue;
            foreach (var task in pending[project.Id])
            {
                if (!task.ElectricalApproval || task.Participants?.CanSign(actor) != true) continue;
                if (ElectricalApprovalPolicy.NeedsManagerCheck(task))
                    directory ??= await repository.GetOrganizationDirectoryAsync(ct);
                if (!ElectricalApprovalPolicy.CanDecide(task, user, settings, companyId, directory)) continue;
                results.Add(new MyApprovalTaskResponse(task.Id, project.Id, project.Code, project.Name, task.ReleasePackageId,
                    task.ReleasePackageNumber, task.Stage, task.PackageState, task.CreatedAt, true)
                {
                    Submitter = task.SubmittedBy,
                    ElectricalApproval = true,
                    ElectricalDrawingApproval = task.Scope == ReleaseScope.ElectricalDrawing,
                    StepName = task.Stage == ApprovalStage.HardwareSupervisor ? "硬件主管审核" : "标准化主管终审"
                });
            }
        }
    }
}
