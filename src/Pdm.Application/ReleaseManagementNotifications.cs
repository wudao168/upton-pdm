using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class ReleaseManagementNotifications
{
    internal static string RiskSource(Guid id) => $"release-package:{id:N}:management-risk";

    internal static async Task<IReadOnlyList<string>> ManagersAsync(IPdmRepository repository, Project project, OrganizationDirectory directory,
        CancellationToken ct, AuthorizationSettings? authorization = null)
    {
        var root = project;
        if (project.RootProjectId is Guid rootId && rootId != project.Id) root = await repository.FindProjectAsync(rootId, ct) ?? project;
        else while (root.ParentProjectId is Guid parentId)
        {
            var parent = await repository.FindProjectAsync(parentId, ct);
            if (parent is null) break;
            root = parent;
        }
        var names = root.CollaborativeProjectManagers.Concat(project.CollaborativeProjectManagers)
            .Append(root.PrimaryProjectManager).Append(project.PrimaryProjectManager)
            .Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notificationAuthorization = authorization ?? await repository.GetAuthorizationSettingsAsync(ct);
        return directory.Users.Where(user => names.Contains(user.Username) && user.IsActive
            && NotificationRecipientPolicy.CanReceive(notificationAuthorization, user)
            && (project.OrganizationId is null || user.CompanyId == project.OrganizationId || user.CompanyId is null
                && directory.Memberships.Any(member => member.Username.Equals(user.Username, StringComparison.OrdinalIgnoreCase)
                    && directory.Units.Any(unit => unit.Id == member.UnitId && unit.OrganizationId == project.OrganizationId && unit.IsActive))))
            .Select(user => user.Username).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static Task<IReadOnlyList<string>> ReadersAsync(IPdmRepository repository, Project project, OrganizationDirectory directory,
        AuthorizationSettings authorization, IEnumerable<string> usernames, CancellationToken ct)
    {
        var names = usernames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return AuthorizationPolicy.FilterProjectUsersAsync(repository, project, directory, authorization,
            directory.Users.Where(user => names.Contains(user.Username)), [PermissionCodes.ProjectContentView], ct);
    }

    public static async Task NotifyPublishedAsync(IPdmRepository repository, ReleasePackage package, Project project, DateTimeOffset now, CancellationToken ct)
    {
        package = await repository.FindReleasePackageAsync(package.Id, ct) ?? package;
        if (package.State != ReleasePackageState.Published) return;
        var directory = await repository.GetOrganizationDirectoryAsync(ct);
        var authorization = await repository.GetAuthorizationSettingsAsync(ct);
        var recipients = await ReadersAsync(repository, project, directory, authorization, await ManagersAsync(repository, project, directory, ct, authorization), ct);
        var outside = package.Scope == ReleaseScope.PlannedOutsidePurchase;
        var changed = package.Scope is ReleaseScope.StandardSupplement or ReleaseScope.NonStandardSupplement or ReleaseScope.ElectricalSupplement;
        await ProjectActivityFeed.EmitAsync(repository, project, "Release", outside ? "计划外购买已批准" : changed ? "BOM增补/减少已发布" : "BOM已发布",
            $"{package.Number} · 请查看本次发布明细", package.ApprovalTasks.OrderBy(task => task.StepOrder).FirstOrDefault()?.Assignee ?? "", package.Id.ToString("N"), now, ct, package.Id);
        var early = package.Scope is ReleaseScope.StandardLongLead or ReleaseScope.NonStandardLongLead or ReleaseScope.ElectricalLongLead;
        await repository.CreateUserNotificationsAsync(recipients.Select(name => new UserNotification(Guid.NewGuid(), name, "ReleaseDepartment",
            outside ? "计划外购买已批准" : changed ? "BOM增补/变更已发布" : early ? "BOM已先行发布" : "BOM已正式发布",
            $"{project.Code} · {package.Number} 已发布，请在发布页核对本次内容及后续采购、制造安排。",
            project.Id, package.Id, WorkflowNotificationFlows.ReleaseSourceKey(package.Id, changed ? "Changed" : "Published"), now, null)).ToArray(), ct);
    }

    public static Task ReconcileRiskAsync(IPdmRepository repository, Guid packageId, DateTimeOffset now, CancellationToken ct,
        bool archiveFailed = false, bool archiveVerified = false) => ReconcileRiskAsync(repository, packageId, now, ct,
            archiveFailed, archiveVerified, null, null, null);

    internal static async Task ReconcileRiskAsync(IPdmRepository repository, Guid packageId, DateTimeOffset now, CancellationToken ct,
        bool archiveFailed, bool archiveVerified, OrganizationDirectory? directory, AuthorizationSettings? authorization, IReadOnlyList<string>? technical)
    {
        var package = await repository.FindReleasePackageAsync(packageId, ct);
        if (package is null) return;
        var project = await repository.FindProjectAsync(package.ProjectId, ct);
        if (project is null) return;
        var needsConversion = ReleasePreviewPolicy.RequiresConversion(package);
        var failed = needsConversion && (package.PreviewState == ReleasePreviewState.Failed
            || package.PreviewAttempts >= ReleasePreviewService.MaxAttempts && package.PreviewState != ReleasePreviewState.Succeeded);
        if (!project.IsActive || package.State is not (ReleasePackageState.Published or ReleasePackageState.Publishing))
        {
            await repository.ResolveUserNotificationsAsync([RiskSource(package.Id)], now, ct);
            return;
        }
        if (archiveFailed || failed)
        {
            directory ??= await repository.GetOrganizationDirectoryAsync(ct);
            authorization ??= await repository.GetAuthorizationSettingsAsync(ct);
            technical ??= await ReleasePreviewNotifications.RecipientsAsync(repository, directory, authorization, package, project, ct);
            var managers = (await ManagersAsync(repository, project, directory, ct, authorization)).Except(technical, StringComparer.OrdinalIgnoreCase);
            var recipients = await ReadersAsync(repository, project, directory, authorization, managers, ct);
            await repository.UpsertUserNotificationsAsync(recipients.Select(name => new UserNotification(Guid.NewGuid(), name, "ReleaseManagementRisk",
                "生产资料未齐，需协调", $"{project.Code} · {package.Number} 生产资料尚未齐套，请协调发布人与技术助理处理，并在发布页核对后续投放。",
                project.Id, package.Id, RiskSource(package.Id), now, null)).ToArray(), ct);
        }
        else if (archiveVerified && (!needsConversion || package.PreviewState is ReleasePreviewState.None or ReleasePreviewState.Succeeded))
            await repository.ResolveUserNotificationsAsync([RiskSource(package.Id)], now, ct);
    }

    public static async Task<int> ArchiveLegacyAsync(IPdmRepository repository, string? recipient, DateTimeOffset now, CancellationToken ct)
    {
        var notices = await repository.ListUnreadReleaseNotificationsAsync(recipient, ct);
        var decisions = await ReviewLegacyAsync(repository, notices, ct);
        foreach (var decision in decisions)
            if (decision.Resolved) await repository.ResolveUserNotificationAsync(decision.Notification.Id, decision.Notification.Recipient, now, ct);
            else await repository.MarkUserNotificationReadAsync(decision.Notification.Id, decision.Notification.Recipient, now, ct);
        foreach (var id in notices.Select(item => item.ReleasePackageId!.Value).Distinct()) await ReconcileRiskAsync(repository, id, now, ct);
        return decisions.Count;
    }

    public static async Task<IReadOnlyList<NotificationCleanupDecision>> ReviewLegacyAsync(IPdmRepository repository, IReadOnlyList<UserNotification> notices, CancellationToken ct)
    {
        if (notices.Count == 0) return [];
        var directory = await repository.GetOrganizationDirectoryAsync(ct);
        var authorization = await repository.GetAuthorizationSettingsAsync(ct);
        var decisions = new List<NotificationCleanupDecision>();
        foreach (var group in notices.GroupBy(item => item.ReleasePackageId!.Value))
        {
            var package = await repository.FindReleasePackageAsync(group.Key, ct);
            if (package is null) continue;
            var project = await repository.FindProjectAsync(package.ProjectId, ct);
            if (project is null) continue;
            var managers = (await ManagersAsync(repository, project, directory, ct, authorization)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var technical = (await ReleasePreviewNotifications.RecipientsAsync(repository, directory, authorization, package, project, ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var submitters = ReleasePreviewNotifications.Submitters(package).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool IsCompletion(UserNotification notice) => notice.Category == "ReleasePreviewResult"
                && (notice.SourceKey == ReleasePreviewNotifications.Source(package.Id, "completed") || notice.Title == "图纸转换已完成");
            var completed = group.Any(IsCompletion)
                ? (await ReleasePreviewNotifications.RecipientsAsync(repository, directory, authorization, package, project, ct, completed: true)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            var currentPendingIds = group.Where(item => item.Category == "ReleaseApprovalPending")
                .GroupBy(item => item.Recipient, StringComparer.OrdinalIgnoreCase)
                .Select(items => items.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id).First().Id).ToHashSet();
            var current = package.ApprovalTasks.OrderBy(task => task.StepOrder).FirstOrDefault(task => task.Decision is null);
            var electrical = ElectricalApprovalPolicy.IsManaged(package);
            var pending = electrical ? ElectricalApprovalPolicy.Current(package) : null;
            bool CanHandle(UserNotification notice)
            {
                if (current is null || package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval)) return false;
                if (!electrical) return current.Participants?.CanSign(notice.Recipient)
                    ?? current.Assignee.Equals(notice.Recipient, StringComparison.OrdinalIgnoreCase);
                if (pending is null || project.OrganizationId is not Guid companyId
                    || notice.SourceKey?.Contains($":approval:{pending.Id:N}:", StringComparison.OrdinalIgnoreCase) != true) return false;
                var user = directory.Users.FirstOrDefault(item => item.Username.Equals(notice.Recipient, StringComparison.OrdinalIgnoreCase));
                return user is not null && ElectricalApprovalPolicy.CanDecide(pending,
                    new(Guid.Empty, user.Username, user.DisplayName, "", user.Role, user.IsActive, RoleCode: user.EffectiveRoleCode,
                        CompanyId: user.CompanyId, RoleCodes: user.EffectiveRoleCodes), authorization, companyId, directory);
            }
            foreach (var notice in group)
            {
                var keep = notice.Category == "ReleaseApprovalPending"
                    ? currentPendingIds.Contains(notice.Id) && CanHandle(notice)
                    : notice.Category == "ReleaseApprovalRejected" ? submitters.Contains(notice.Recipient)
                    : notice.Category == "ReleaseManagementRisk" ? managers.Contains(notice.Recipient) && !technical.Contains(notice.Recipient)
                    : IsCompletion(notice) ? completed?.Contains(notice.Recipient) == true : technical.Contains(notice.Recipient);
                var finished = notice.Category == "ReleaseApprovalPending" && (package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval)
                        || electrical && !keep)
                    || notice.Category == "ReleaseApprovalRejected" && package.State != ReleasePackageState.Rejected
                    || notice.Category == "ReleasePreviewPending" && package.PreviewState is ReleasePreviewState.Succeeded or ReleasePreviewState.None
                    || notice.Category == "ReleasePreviewResult" && package.PreviewState == ReleasePreviewState.Succeeded
                        && (notice.SourceKey == ReleasePreviewNotifications.Source(package.Id, "failed") || notice.Title is "图纸转换多次失败" or "图纸转换失败，自动重试已暂停");
                if (finished) { decisions.Add(new(notice, true, "本轮发布办理或资料处理已结束")); continue; }
                if (keep) continue;
                decisions.Add(new(notice, false, "不属于当前办理人、资料处理人或项目管理职责"));
            }
        }
        return decisions;
    }
}
