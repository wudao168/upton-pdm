using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public interface IInboxWorkStore
{
    Task<IReadOnlyList<UserNotification>> OpenInboxWorkAsync(string actor, CancellationToken ct);
    Task<bool> FinishOwnTodoAsync(UserNotification expected, DateTimeOffset now, CancellationToken ct);
}

public static class InboxWork
{
    public static readonly string[] Categories = [
        "ProjectTodo", "ProjectBonusPending", "ExpenseApprovalPending", "OplResponsePending", "ProjectStaffingPending", "QualityReviewPending",
        "ReleaseApprovalRejected", "ReleaseDrawingChangesRequested", "DrawingReviewChangesRequested",
        "DrawingReviewAssigned", "DrawingReviewSupervisorApproval", "DrawingReviewResubmitted",
        "MaterialMasterRejected", "MaterialCodeApplicationRejected",
        "EditLockRequested", "EditLockEscalated", "EditLockHandoff", "EditLockOverdue",
        "ReleaseManagementRisk", "ReleasePreviewResult", "ReleaseDeliveryResult", "project-plan-approval"
    ];

    public static bool AllowPopup(UserNotification n) => n.Category is
        UnreleasedMaterials.Category or "EditLockHandoff" or "ReleaseApprovalRejected" or "DrawingReviewChangesRequested"
        or "ReleaseDrawingChangesRequested" or "System" or "PreviewHostAlert" || n.Category == "project-plan" && !n.IsPlanDeadlineReminder;

    public static string? Kind(UserNotification n)
    {
        if (n.IsSenderReceipt || n.ResolvedAt != null) return null;
        return n.Category switch
        {
            "ProjectTodo" or "OplResponsePending" or "ProjectStaffingPending" => "todo",
            "ProjectBonusPending" when n.Title is "项目奖金待评分" or "项目奖金待确认分配" or "项目奖金待登记发放" => "todo",
            "ProjectBonusPending" or "ExpenseApprovalPending" => "approval",
            "QualityReviewPending" => n.SourceKey.Contains(":approval:") ? "approval" : "rework",
            "ReleaseApprovalRejected" or "ReleaseDrawingChangesRequested" or "DrawingReviewChangesRequested"
                or "MaterialMasterRejected" or "MaterialCodeApplicationRejected" => "rework",
            "DrawingReviewAssigned" or "DrawingReviewSupervisorApproval" or "DrawingReviewResubmitted" => "approval",
            "EditLockRequested" or "EditLockEscalated" or "EditLockHandoff" or "EditLockOverdue" => "lock",
            "ReleaseManagementRisk" => "exception",
            "ReleasePreviewResult" when n.SourceKey.EndsWith(":failed") || n.Title is "图纸转换多次失败" or "图纸转换失败，自动重试已暂停" or "图纸转换需要处理" => "exception",
            "ReleaseDeliveryResult" when n.SourceKey.EndsWith(":archive") => "exception",
            "project-plan-approval" when n.SourceKey.StartsWith("project-plan-approval:")
                || n.SourceKey.StartsWith("project-plan-change-approval:") => "approval",
            "project-plan-approval" when n.SourceKey.StartsWith("project-plan-decision:") => "decision",
            _ => null
        };
    }

    public static bool IsNotice(UserNotification n)
    {
        if (n.IsSenderReceipt || n.ResolvedAt != null && n.ReadAt != null && !n.IsPlanDeadlineReminder && n.Category != "stocked-material") return true;
        if (n.IsPlanDeadlineReminder || n.Category is "work-hours" or "ReleasePreviewPending" or "stocked-material"
            or "ReleaseApprovalPending" or "ReleaseDrawingResubmitted" or "ExpenseApprovalPending" or "ProjectBonusPending") return false;
        if (n.Category == "project-application") return n.Title == "立项申请已批准";
        if (n.Category == "project-plan-approval" && n.SourceKey.StartsWith("project-plan-decision:"))
            return n.Title != "首版项目计划已退回";
        return Kind(n with { ResolvedAt = null }) is null;
    }

    public static bool OwnManual(UserNotification n, string actor, Guid company) =>
        n.Recipient.Equals(actor, StringComparison.OrdinalIgnoreCase) && n.Category == "ProjectTodo"
        && n.ResolvedAt is null && !n.IsSenderReceipt && (n.ProjectId.HasValue
            ? n.SourceKey.StartsWith("project-todo:") || n.SourceKey.StartsWith("project-short-term-goal:")
            : n.SourceKey.StartsWith($"calendar-todo:{company:N}:", StringComparison.OrdinalIgnoreCase));

    public static async Task CompleteAsync(IPdmRepository repo, ProjectWorkGate gate, Guid id, string actor, Guid company,
        DateTimeOffset createdAt, TimeProvider time, CancellationToken ct)
    {
        if (repo is not IInboxWorkStore store || !await NotificationRecipientPolicy.CanReceiveAsync(repo, actor, ct))
            throw new UnauthorizedAccessException("没有办理本人待办的权限。");
        var expected = (await store.OpenInboxWorkAsync(actor, ct)).SingleOrDefault(n => n.Id == id);
        if (expected is null || !OwnManual(expected, actor, company) || expected.CreatedAt != createdAt)
            throw new PdmConflictException("待办已完成或内容已变更，请刷新后核对。");
        if (expected.ProjectId is Guid projectId)
        {
            var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repo, projectId, actor, ct);
            if (grant is null || grant.Resource.Project.OrganizationId != company || !grant.Resource.Project.IsActive
                || !grant.Allows(PermissionCodes.ProjectView)) throw new UnauthorizedAccessException("无权办理该项目待办。");
            await gate.RequireRunningAsync(projectId, ct);
        }
        var now = time.GetUtcNow();
        if (!await store.FinishOwnTodoAsync(expected, now, ct)) throw new PdmConflictException("待办已变更，请刷新后重试。");
        await repo.AppendAuditAsync(new(Guid.NewGuid(), now, actor, "project.todo.complete", "UserNotification", id.ToString(), "本人完成待办"), ct);
    }

    public static async Task<IReadOnlyList<UserNotification>> ApplicationsAsync(IPdmRepository repository,
        IProjectApplicationRepository applications, string actor, UserRole role, Guid company, CancellationToken ct)
    {
        var apply = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationSubmit, ct);
        var approve = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationApprove, ct);
        var confirm = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationPresalesConfirm, ct)
            || await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationPresalesMaintain, ct);
        if (!apply && !approve && !confirm) return [];
        var result = new List<UserNotification>();
        foreach (var a in await applications.ListApplicationsAsync(company, approve ? null : actor, ct, confirm, !apply && !approve))
        {
            if (a.CompanyId != company) continue;
            var own = apply && a.IsApplicant(actor);
            var assigned = confirm && ProjectApplicationPresalesChecklist.CanCollaborate(a, actor);
            void Add(string kind, string title, string detail = "", DateOnly? due = null, int? count = null)
            {
                var source = $"project-application:{a.Id:N}:{a.RowVersion}:{title}";
                result.Add(new UserNotification(WorkId(source), actor, "project-application", title,
                    $"{a.Number} · {a.Data.Input.ProjectName}{detail}", a.ProjectId, null, source, a.UpdatedAt, null, due)
                    { WorkKind = kind, WorkCount = count });
            }
            if (approve && a.CanDecide(actor)) Add("approval", "立项申请待审批");
            if (own && a.Status == ProjectApplicationService.Returned) Add("rework", "立项退回待修改");
            if (own && a.Status == ProjectApplicationService.PendingContract) Add("todo", "特殊立项待补合同");
            if (!own && !assigned) continue;
            var lines = a.PresalesItems ?? [];
            if (ProjectApplicationPresalesChecklist.CanConfirm(a) && lines.Any(i => i.Status == ProjectApplicationPresalesChecklist.Unconfirmed))
                Add("todo", "售前资料待确认");
            if (!a.HasApprovedProject()) continue;
            var missing = lines.Where(i => i.Status == ProjectApplicationPresalesChecklist.Pending &&
                actor.Equals(i.Responsible, StringComparison.OrdinalIgnoreCase)).OrderBy(i => i.DueDate).ToArray();
            if (missing.Length > 0) Add("todo", $"售前资料待补 · {missing.Length} 项", " · " + string.Join("、", missing.Select(i => i.Name)),
                missing[0].DueDate, missing.Length);
        }
        return result;
    }

    public static Guid WorkId(string key) => new(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes("inbox-work:" + key)).AsSpan(0, 16));

    public static async Task<IReadOnlyList<UserNotification>> ProjectAsync(IPdmRepository repository, NotificationInboxService inbox,
        ProjectWorkGate gate, IProjectApplicationRepository applications, IProjectPlanningRepository planning,
        IMaterialRepository materials, IReleaseDeliveryStore releases, StockedMaterialService stock,
        string actor, UserRole role, Guid company, CancellationToken ct, IProjectBudgetRepository? budgets = null)
    {
        var work = (await ApplicationsAsync(repository, applications, actor, role, company, ct)).ToList();
        var shortage = await stock.ShortageWorkAsync(actor, role, company, ct);
        if (shortage != null) work.Add(shortage);
        if (repository is not IInboxWorkStore store) return work;
        var raw = (await store.OpenInboxWorkAsync(actor, ct)).Where(n => Kind(n) != null).ToArray();
        var candidates = new List<UserNotification>();
        var canManage = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ReleaseManage, ct);
        var deliveries = (await releases.InboxDeliveriesAsync(company,
            raw.Where(n => n.Category is "ReleaseManagementRisk" or "ReleaseDeliveryResult")
                .Select(n => n.ReleasePackageId).OfType<Guid>().Distinct().ToArray(), canManage, ct))
            .ToDictionary(r => r.State.ReleasePackageId, r => r.State);
        if (canManage)
        {
            foreach (var s in deliveries.Values)
            {
                var reasons = new List<string>();
                if (s.RequiresU9 && s.U9.Values.Any(t => t.State == "Failed")) reasons.Add("U9 同步失败");
                if (s.Deliveries.Any(t => t.State == "Unknown" || t.State == "Failed" && t.Attempts >= 5)) reasons.Add("部门通知待核对");
                if (reasons.Count == 0) continue;
                var key = $"release-package:{s.ReleasePackageId:N}:blocked";
                candidates.Add(new UserNotification(WorkId(key), actor, "ReleaseBlocked", "发布异常待处理",
                    $"{s.ProjectCode} · {s.PackageNumber} · {string.Join("、", reasons)}", s.ProjectId, s.ReleasePackageId,
                    key, s.PublishedAt, null) { WorkKind = "exception" });
            }
        }
        var adjustments = budgets is null ? [] : await budgets.PendingAdjustmentsAsync(company, ct);
        var projects = (await repository.FindProjectsAsync(raw.Concat(candidates).Select(n => n.ProjectId).OfType<Guid>()
            .Concat(adjustments.Select(item => item.ProjectId)).Distinct().ToArray(), ct))
            .Where(p => p.IsActive && p.OrganizationId == company).ToDictionary(p => p.Id);
        var stopped = await gate.ReadAsync(projects.Values, ct);
        var missing = projects.Values.Select(ProjectWorkGate.RootId).Distinct().Except(projects.Keys).ToArray();
        if (missing.Length > 0)
            foreach (var root in await repository.FindProjectsAsync(missing, ct))
                if (root.IsActive && root.OrganizationId == company) projects[root.Id] = root;
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, projects.Keys.ToArray(), projects.Values, actor, ct);
        bool Allowed(Guid id, params string[] codes) => !stopped.ContainsKey(id) && projects.ContainsKey(id)
            && grants.TryGetValue(id, out var grant) && grant.Allows(PermissionCodes.ProjectView) && codes.All(c => grant.Allows(c));
        candidates.RemoveAll(n => !Allowed(n.ProjectId!.Value, PermissionCodes.ProjectContentView,
            ProjectCenterPermissions.Tab("release"), PermissionCodes.ReleaseManage, "release.view"));
        foreach (var item in adjustments)
        {
            if (item.CompanyId != company || !Allowed(item.ProjectId) || projects[item.ProjectId].SourceApplicationId != item.ApplicationId
                || !BudgetAdditions.CanAdjust(grants[item.ProjectId], item.IncludesReserve)) continue;
            var project = projects[item.ProjectId];
            var source = $"budget-adjustment:{project.Id:N}:{item.LatestId:N}";
            var latest = grants[item.ProjectId].Allows(PermissionCodes.ProjectBudgetReserve) ? $"，最新立项 ¥{item.Total:N2}" : "";
            candidates.Add(new UserNotification(WorkId(source), actor, "BudgetAdjustmentPending", "立项预算追加 · 待调整",
                $"{project.Code} · {project.Name} · {item.Count} 笔净变动 ¥{item.Delta:N2}{latest} · {item.Reason}",
                project.Id, null, source, item.At, null) { WorkKind = "todo" });
        }
        var tasks = raw.Where(n => n.ProjectId is Guid pid ? Allowed(pid)
            : OwnManual(n, actor, company) || n.Category is "MaterialMasterRejected" or "MaterialCodeApplicationRejected" or "QualityReviewPending").ToArray();
        var stale = (await inbox.ReviewAsync(tasks.Where(n => n.Category.StartsWith("DrawingReview") || n.Category.StartsWith("EditLock")
            || n.Category.StartsWith("Release") || n.Category == "project-plan-approval").ToArray(), ct))
            .Select(d => d.Notification.Id).ToHashSet();
        var materialCache = new Dictionary<Guid, IReadOnlyList<MaterialCodeApplication>>();
        OrganizationDirectory? directory = null;
        foreach (var n in tasks.OrderByDescending(n => n.CreatedAt))
        {
            if (stale.Contains(n.Id)) continue;
            var id = n.ProjectId.GetValueOrDefault();
            var kind = Kind(n);
            var parts = n.SourceKey.Split(':');
            Guid.TryParse(parts.ElementAtOrDefault(1), out var key);
            if (n.Category == "ProjectTodo" && !OwnManual(n, actor, company)) continue;
            if (n.Category == "ProjectStaffingPending")
            {
                var project = projects[id];
                if (!Allowed(id, PermissionCodes.ProjectStaffingManage) || project.ExecutionUnitId is not Guid division || !string.IsNullOrWhiteSpace(project.PrimaryProjectManager)
                    || n.SourceKey != $"project-assignment:{id:N}:{division:N}:manager") continue;
                directory ??= await repository.GetOrganizationDirectoryAsync(ct);
                if (!directory.Managers.Any(m => m.UnitId == division && m.CollaborativeManagers.Prepend(m.PrimaryManager)
                    .Contains(actor, StringComparer.OrdinalIgnoreCase))) continue;
            }
            if (n.Category == "project-plan-approval")
            {
                if (!Allowed(id, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("project-plan"), ProjectPlanPermissions.View)) continue;
                if (kind == "decision")
                {
                    var plan = await planning.FindPlanAsync(id, ct);
                    if (plan == null || plan.Id != key || plan.ApprovalStatus != ProjectPlanApprovalStatus.Rejected
                        || !actor.Equals(plan.SubmittedBy, StringComparison.OrdinalIgnoreCase)) continue;
                    kind = "rework";
                }
            }
            if (n.Category == "MaterialCodeApplicationRejected")
            {
                var a = await materials.FindMaterialCodeApplicationAsync(key, ct);
                if (a?.Status != MaterialCodeApplicationStatus.Rejected || !actor.Equals(a.RequestedBy, StringComparison.OrdinalIgnoreCase)
                    || a.CompanyId is Guid sourceCompany && sourceCompany != company) continue;
                if (!materialCache.TryGetValue(a.ProjectId, out var rows))
                    materialCache[a.ProjectId] = rows = await materials.ListMaterialCodeApplicationsAsync(a.ProjectId, null, ct);
                if (rows.Any(x => x.RequestedAt > a.RequestedAt && (a.BomItemId != null && x.BomItemId == a.BomItemId
                    || a.BomHeaderKind != null && x.BomHeaderKind == a.BomHeaderKind))) continue;
            }
            if (n.Category == "MaterialMasterRejected")
            {
                if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialView, ct)) continue;
                var m = await materials.FindMaterialAsync(key, ct);
                if (m is not { IsArchived: true } || !actor.Equals(m.CreatedBy, StringComparison.OrdinalIgnoreCase)
                    || !n.SourceKey.EndsWith($":v{m.RowVersion}")) continue;
            }
            if (kind == "exception" && n.ReleasePackageId is Guid packageId)
            {
                if (!Allowed(id, PermissionCodes.ProjectContentView)) continue;
                var state = deliveries.GetValueOrDefault(packageId);
                if (n.Category == "ReleaseManagementRisk" && state?.ReadyEventCreated == true && ReleaseDeliveryService.Ready(state)
                    && !tasks.Any(t => t.ReleasePackageId == packageId && t.Category == "ReleaseDeliveryResult")) continue;
                if (n.Category == "ReleasePreviewResult")
                {
                    var package = await repository.FindReleasePackageAsync(packageId, ct);
                    if (package is null || package.PreviewState != ReleasePreviewState.Failed
                        || package.PreviewAttempts < ReleasePreviewService.MaxAttempts && ReleasePreviewService.NextPreviewAttempt(package) != null) continue;
                }
            }
            candidates.Add(n with { WorkKind = kind });
        }
        work.AddRange(candidates.DistinctBy(n => n.WorkKind == "exception" && n.ReleasePackageId.HasValue
            ? $"release:{n.ReleasePackageId}" : n.SourceKey));
        return work;
    }
}
