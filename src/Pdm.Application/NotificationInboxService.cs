using System.Globalization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record NotificationCleanupDecision(UserNotification Notification, bool Resolved, string Reason);

public sealed class NotificationInboxService(IPdmRepository repository, IProjectPlanningRepository plans,
    IProjectApplicationRepository applications, IValidationPlanRepository validations, TimeProvider clock, ProjectWorkGate? workGate = null)
{
    private static readonly HashSet<string> ReleaseCategories = ["ReleasePreviewPending", "ReleasePreviewResult", "ReleaseDeliveryResult", "ReleaseApprovalPending", "ReleaseApprovalRejected", "ReleaseManagementRisk"];

    public async Task<int> ReconcileAsync(string? recipient, CancellationToken ct, Dictionary<Guid, string>? popupReturnComments = null)
    {
        var notices = await repository.ListUnreadUserNotificationsAsync(recipient, ct);
        var decisions = await ReviewAsync(notices, ct, popupReturnComments);
        var now = clock.GetUtcNow();
        foreach (var decision in decisions)
            if (decision.Resolved) await repository.ResolveUserNotificationAsync(decision.Notification.Id, decision.Notification.Recipient, now, ct);
            else await repository.MarkUserNotificationReadAsync(decision.Notification.Id, decision.Notification.Recipient, now, ct);
        foreach (var id in notices.Where(item => ReleaseCategories.Contains(item.Category) && item.ReleasePackageId is not null).Select(item => item.ReleasePackageId!.Value).Distinct())
            await ReleaseManagementNotifications.ReconcileRiskAsync(repository, id, now, ct);
        return decisions.Count;
    }

    public async Task<IReadOnlyList<NotificationCleanupDecision>> ReviewAsync(IReadOnlyList<UserNotification> notices, CancellationToken ct,
        Dictionary<Guid, string>? popupReturnComments = null)
    {
        if (notices.Count == 0) return [];
        var stopped = workGate is null ? new Dictionary<Guid, string>() : await workGate.ReadAsync(
            notices.Where(ProjectWorkGate.IsTaskNotice).Select(item => item.ProjectId!.Value), ct);
        var decisions = (await ReleaseManagementNotifications.ReviewLegacyAsync(repository,
            notices.Where(item => ReleaseCategories.Contains(item.Category) && item.ReleasePackageId is not null).ToArray(), ct)).ToDictionary(item => item.Notification.Id);
        OrganizationDirectory? directory = null;
        var receiving = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var drawingCache = new Dictionary<Guid, DrawingReviewPackage?>();
        var reworkPackages = new Dictionary<Guid, ReleasePackage?>();
        var baselineProjects = notices.Where(n => n.ProjectId.HasValue && n.SourceKey?.StartsWith("project-plan-baseline:", StringComparison.Ordinal) == true)
            .Select(n => n.ProjectId!.Value).Distinct().ToArray();
        var auxiliaryPlans = (await plans.ListAuxiliaryPlansAsync(baselineProjects, ct)).ToDictionary(p => (p.ProjectId, p.Id));
        var planCache = new Dictionary<Guid, ProjectPlan?>();
        var applicationCache = new Dictionary<Guid, ProjectApplication?>();
        var userCache = new Dictionary<string, UserAccount?>(StringComparer.OrdinalIgnoreCase);
        var documentCache = new Dictionary<Guid, PdmDocument?>();
        IReadOnlyList<EditHandoff>? handoffs = null;
        foreach (var notice in notices)
        {
            if (ProjectWorkGate.IsTaskNotice(notice) && stopped.TryGetValue(notice.ProjectId!.Value, out var stop))
            {
                if (ProjectWorkGate.IsClosed(stop)) decisions[notice.Id] = new(notice, true, "项目已取消或终止");
                else decisions.Remove(notice.Id);
                continue;
            }
            if (decisions.ContainsKey(notice.Id)) continue;
            if (notice.IsSenderReceipt) { decisions[notice.Id] = new(notice, false, "发送回执属于发起记录"); continue; }
            if (!userCache.TryGetValue(notice.Recipient, out var user)) userCache[notice.Recipient] = user = await repository.FindUserAsync(notice.Recipient, ct);
            if (!receiving.TryGetValue(notice.Recipient, out var canReceive))
                receiving[notice.Recipient] = canReceive = user is { IsActive: true } &&
                    AuthorizationPolicy.GlobalAllows(await repository.GetAuthorizationSettingsAsync(ct), user, user.CompanyId, AuthorizationActions.BusinessNotifications);
            if (user is null || !user.IsActive || !canReceive && !NotificationRecipientPolicy.IsSystemMessage(notice))
            { decisions[notice.Id] = new(notice, false, "账号已停用或未获准接收业务消息"); continue; }

            var key = notice.SourceKey.Split(':');
            if (ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(notice.Category) && notice.ReleasePackageId is Guid packageId)
            {
                if (!reworkPackages.TryGetValue(packageId, out var package))
                    reworkPackages[packageId] = package = await repository.FindReleasePackageAsync(packageId, ct);
                if (!ReleaseDrawingReworkNotifications.IsPending(notice, package, out var activeReturn))
                    decisions[notice.Id] = new(notice, true, notice.Category == ReleaseDrawingReworkNotifications.ResubmittedCategory
                        ? "该图纸已复审、再次退回或审批节点已变化" : "图纸已存档复审、已撤回退回或审批已结束");
                else if (activeReturn is not null && !string.IsNullOrWhiteSpace(activeReturn.Comment))
                    popupReturnComments?.TryAdd(notice.Id, activeReturn.Comment);
            }
            else if (notice.Category.StartsWith("DrawingReview", StringComparison.Ordinal) && TryId(key, 1, out var drawingId))
            {
                if (!drawingCache.TryGetValue(drawingId, out var drawing)) drawingCache[drawingId] = drawing = await repository.FindDrawingReviewPackageAsync(drawingId, ct);
                if (drawing is null)
                {
                    if (notice.ProjectId is Guid id && await repository.FindProjectAsync(id, ct) is not null) decisions[notice.Id] = new(notice, true, "原审核单已不存在");
                    continue;
                }
                var waitingForReview = notice.Category is "DrawingReviewAssigned" or "DrawingReviewResubmitted";
                if (waitingForReview)
                {
                    if (drawing.State != DrawingReviewPackageState.InReview) decisions[notice.Id] = new(notice, true, "本轮审图已结束或已进入后续节点");
                    else if (user is null || !await AuthorizationPolicy.CanAsync(repository, drawing.ProjectId, user.Username, PermissionCodes.DrawingReviewDecide, ct))
                        decisions[notice.Id] = new(notice, false, "未获得当前项目的2D图纸审核权限");
                    else if (!drawing.AllowsReviewer(notice.Recipient)) decisions[notice.Id] = new(notice, false, "当前审核任务已由其他人受理");
                    else if (drawing.AssignedReviewers.Count == 0 && user is not null)
                    {
                        var project = await repository.FindProjectAsync(drawing.ProjectId, ct);
                        if (!await NotificationRecipientPolicy.InBusinessCompanyAsync(repository, user, project?.OrganizationId, ct)
                            || !await NotificationRecipientPolicy.HasBusinessPermissionAsync(repository, user, PermissionCodes.DrawingReviewDecide, ct))
                            decisions[notice.Id] = new(notice, false, "不属于当前公共审图受理岗位");
                    }
                }
                else if (notice.Category == "DrawingReviewSupervisorApproval")
                {
                    if (drawing.State != DrawingReviewPackageState.PendingSupervisorApproval) decisions[notice.Id] = new(notice, true, "本轮主管批准已结束");
                    else if (user is null || !await AuthorizationPolicy.CanAsync(repository, drawing.ProjectId, user.Username, PermissionCodes.DrawingReviewDecide, ct))
                        decisions[notice.Id] = new(notice, false, "未获得当前项目的2D图纸批准权限");
                    else if (!string.Equals(drawing.Supervisor, notice.Recipient, StringComparison.OrdinalIgnoreCase)) decisions[notice.Id] = new(notice, false, "不是当前指定主管");
                    else if (drawing.Items.Max(item => item.DrawingReviewedAt) is { } reviewedAt && notice.CreatedAt < reviewedAt)
                        decisions[notice.Id] = new(notice, true, "上一轮批准提醒已由本轮提醒替代");
                }
                else if (notice.Category == "DrawingReviewChangesRequested")
                {
                    var changesRemain = drawing.State == DrawingReviewPackageState.ChangesRequested || drawing.State == DrawingReviewPackageState.InReview
                        && drawing.Items.Any(item => item.DrawingState == DrawingReviewTargetState.ChangesRequested || item.ModelState == DrawingReviewTargetState.ChangesRequested);
                    if (!changesRemain) decisions[notice.Id] = new(notice, true, "退回事项已重新处理或审核单已结束");
                    else if (!drawing.CreatedBy.Equals(notice.Recipient, StringComparison.OrdinalIgnoreCase)) decisions[notice.Id] = new(notice, false, "修改事项由本轮提交人办理");
                }
                else if (notice.Category is "DrawingReviewWritebackAbandoned" or "DrawingReviewWritebackTimedOut"
                    && !drawing.CreatedBy.Equals(notice.Recipient, StringComparison.OrdinalIgnoreCase)) decisions[notice.Id] = new(notice, false, "审核标记结果仅反馈本轮提交人");
            }
            else if (notice.Category is "project-plan" or "project-plan-approval" && notice.ProjectId is Guid projectId)
            {
                ProjectPlan? plan = null;
                if (key[0] == "project-plan-baseline" && TryId(key, 1, out var requestedPlan))
                    plan = auxiliaryPlans.GetValueOrDefault((projectId, requestedPlan));
                if (plan is null && !planCache.TryGetValue(projectId, out plan)) planCache[projectId] = plan = await plans.FindPlanAsync(projectId, ct, includeDeleted: true);
                if (plan is null)
                {
                    if (await repository.FindProjectAsync(projectId, ct) is not null) decisions[notice.Id] = new(notice, true, "本轮项目计划已不存在");
                    continue;
                }
                if (key[0] == "project-plan-approval")
                {
                    if (plan.IsDeleted || plan.ApprovalStatus != ProjectPlanApprovalStatus.Pending || !TryId(key, 1, out var planId) || plan.Id != planId)
                        decisions[notice.Id] = new(notice, true, "本轮首版计划审批已结束");
                    else if (!string.Equals(plan.ApprovalAssignee, notice.Recipient, StringComparison.OrdinalIgnoreCase)) decisions[notice.Id] = new(notice, false, "不是当前计划审批人");
                }
                else if (key[0] == "project-plan-baseline")
                {
                    var effective = plan.ChangeDraftSource ?? plan;
                    if (plan.IsDeleted || !TryId(key, 1, out var baselinePlanId) || plan.Id != baselinePlanId
                        || key.Length < 4 || !int.TryParse(key[2], out var version) || effective.BaselineVersion != version)
                        decisions[notice.Id] = new(notice, true, "该计划基线已结束或被新基线替代");
                    else if (!string.Equals(effective.Auxiliary?.Owner, notice.Recipient, StringComparison.OrdinalIgnoreCase)
                        && !effective.Tasks.Any(task => string.Equals(task.Assignee, notice.Recipient, StringComparison.OrdinalIgnoreCase)))
                        decisions[notice.Id] = new(notice, false, "已不再负责该计划的任务");
                }
                else if (key[0] == "project-plan-change-approval")
                {
                    if (plan.IsDeleted || plan.ChangeRequest?.Status != ProjectPlanApprovalStatus.Pending || !TryId(key, 1, out var requestId) || plan.ChangeRequest.Id != requestId)
                        decisions[notice.Id] = new(notice, true, "本轮计划变更审批已结束");
                    else if (!plan.ChangeRequest.ApprovalAssignee.Equals(notice.Recipient, StringComparison.OrdinalIgnoreCase)) decisions[notice.Id] = new(notice, false, "不是当前计划变更审批人");
                }
                else if (key[0] is "project-plan-change-decision" or "project-plan-change-complete" or "project-plan-change-stage" && TryId(key, 1, out var changeId))
                {
                    if (plan.IsDeleted || plan.ChangeRequest?.Id != changeId || key[0] == "project-plan-change-decision"
                        && plan.ChangeRequest.Status == ProjectPlanApprovalStatus.Approved && plan.ChangeDraftSource is null)
                        decisions[notice.Id] = new(notice, true, "本轮计划变更事项已结束或被新基线替代");
                    else if (key[0] == "project-plan-change-stage" && key.Length > 2
                        && !(plan.ChangeDraftSource ?? plan).Tasks.Any(task => task.Stage.Equals(key[2], StringComparison.OrdinalIgnoreCase) && string.Equals(task.Assignee, notice.Recipient, StringComparison.OrdinalIgnoreCase)))
                        decisions[notice.Id] = new(notice, false, "不再负责该阶段任务");
                }
            }
            else if (notice.Category == "project-application" && TryId(key, 1, out var applicationId))
            {
                if (!applicationCache.TryGetValue(applicationId, out var application))
                {
                    directory ??= await repository.GetOrganizationDirectoryAsync(ct);
                    foreach (var company in directory.Organizations)
                    {
                        application = await applications.FindApplicationAsync(applicationId, company.Id, ct);
                        if (application is not null) break;
                    }
                    applicationCache[applicationId] = application;
                }
                if (application is null || key.Length < 3 || !long.TryParse(key[2], out var version)) continue;
                if (version != application.RowVersion || application.Status is ProjectApplicationService.Draft or ProjectApplicationService.Withdrawn)
                    decisions[notice.Id] = new(notice, true, "本轮立项事项已被处理或被新一轮替代");
                else if (application.Status == ProjectApplicationService.Pending)
                {
                    if (application.IsApplicant(notice.Recipient))
                        decisions[notice.Id] = new(notice, false, "申请人不能办理本人的审批任务");
                    else if (user is not null && !await NotificationRecipientPolicy.HasBusinessPermissionAsync(repository, user, PermissionCodes.ProjectApplicationApprove, ct))
                        decisions[notice.Id] = new(notice, false, "不属于立项审批业务受理岗位");
                }
                else if (!application.Applicant.Equals(notice.Recipient, StringComparison.OrdinalIgnoreCase)) decisions[notice.Id] = new(notice, false, "申请结果仅反馈本人");
            }
            else if (notice.Category == "WorkflowValidationPlan" && TryId(key, 2, out var validationId))
            {
                var validation = await validations.FindPlanByIdAsync(validationId, ct);
                if (validation is not null && validation.State is ProjectValidationPlanState.Superseded or ProjectValidationPlanState.Rejected)
                    decisions[notice.Id] = new(notice, true, "本轮验证计划已结束或被新版本替代");
            }
            else if (notice.Category == "EditLockWaiting") decisions[notice.Id] = new(notice, false, "编辑申请回执保留在跟踪记录，不作为新的办理事项");
            else if (notice.Category is "EditLockRequested" or "EditLockEscalated" or "EditLockHandoff" or "EditLockOverdue")
            {
                var index = key[0] == "edit-request" ? 2 : 1;
                if (!TryId(key, index, out var documentId)) continue;
                if (!documentCache.TryGetValue(documentId, out var document)) documentCache[documentId] = document = await repository.FindDocumentAsync(documentId, ct);
                if (notice.Category == "EditLockOverdue")
                {
                    if (document?.CheckedOutBy is null
                        || !document.CheckedOutBy.Equals(notice.Recipient, StringComparison.OrdinalIgnoreCase)
                        || notice.SourceKey != EditLockOverdueReminder.SourceKey(document))
                        decisions[notice.Id] = new(notice, true, "本轮占用提醒已结束或由当前提醒规则替代");
                    continue;
                }
                if (document is null) continue;
                var sessionIndex = index + 1;
                var oldSession = TryId(key, sessionIndex, out var session) && document.CheckoutSessionId != session;
                if (notice.Category == "EditLockHandoff")
                {
                    handoffs ??= await repository.ListEditHandoffsAsync(ct);
                    if (!handoffs.Any(item => item.DocumentId == documentId && item.ToUser.Equals(notice.Recipient, StringComparison.OrdinalIgnoreCase) && item.ExpiresAt > clock.GetUtcNow()))
                        decisions[notice.Id] = new(notice, true, "交接预留已接收或已到期");
                }
                else if (document.CheckedOutBy is null || oldSession) decisions[notice.Id] = new(notice, true, "本轮编辑占用已结束或已交接");
                else if (notice.Category == "EditLockRequested" && !document.CheckedOutBy.Equals(notice.Recipient, StringComparison.OrdinalIgnoreCase))
                    decisions[notice.Id] = new(notice, false, "不是当前编辑占用人");
            }
        }
        // 同一审图包的多张图重新提交，合并成一个当前待审提醒。
        foreach (var group in notices.Where(item => !decisions.ContainsKey(item.Id) && item.Category is "DrawingReviewAssigned" or "DrawingReviewResubmitted")
                     .GroupBy(item => $"{item.SourceKey.Split(':').ElementAtOrDefault(1)}:{item.Recipient.ToLowerInvariant()}"))
            foreach (var old in group.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id).Skip(1))
                decisions[old.Id] = new(old, true, "已合并到本轮最新待审提醒");
        return decisions.Values.ToArray();
    }

    private static bool TryId(string[] key, int index, out Guid id) { id = default; return index < key.Length && Guid.TryParse(key[index], out id); }
}
