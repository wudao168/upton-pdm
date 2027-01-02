using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository : IInboxWorkStore
{
    private readonly Dictionary<Guid, UserNotification> userNotifications = [];

    public Task<IReadOnlyList<UserNotification>> OpenInboxWorkAsync(string actor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate) return Task.FromResult<IReadOnlyList<UserNotification>>(userNotifications.Values
            .Where(n => n.Recipient.Equals(actor, StringComparison.OrdinalIgnoreCase) && n.ResolvedAt is null
                && !n.IsSenderReceipt && InboxWork.Categories.Contains(n.Category)).ToArray());
    }

    public Task<bool> FinishOwnTodoAsync(UserNotification expected, DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (!userNotifications.TryGetValue(expected.Id, out var row) || row.Category != "ProjectTodo"
                || row.Recipient != expected.Recipient || row.IsSenderReceipt || row.ResolvedAt is not null
                || row.SourceKey != expected.SourceKey || row.CreatedAt != expected.CreatedAt) return Task.FromResult(false);
            userNotifications[row.Id] = row with { ResolvedAt = now, ReadAt = row.ReadAt ?? now };
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<UserNotification>> ListPendingProjectRecordTodosAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ids = projectIds.ToHashSet();
        lock (gate) return Task.FromResult<IReadOnlyList<UserNotification>>(userNotifications.Values
            .Where(item => item.ProjectId is Guid id && ids.Contains(id) && item.Category == "ProjectTodo"
                && item.SourceKey.StartsWith("project-todo:", StringComparison.Ordinal)
                && item.ResolvedAt is null && !item.IsSenderReceipt).ToArray());
    }

    public Task<IReadOnlyList<UserNotification>> ListUnreadUserNotificationsAsync(string? recipient, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<UserNotification>>(userNotifications.Values
            .Where(item => !item.IsPlanDeadlineReminder && (item.ReadAt is null || item.Category == ReleaseDrawingReworkNotifications.ResubmittedCategory && item.ResolvedAt is null)
                && (recipient is null || item.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase))).ToArray());
    }

    public Task ResolveUserNotificationAsync(Guid notificationId, string recipient, DateTimeOffset resolvedAt, CancellationToken cancellationToken)
    {
        lock (gate)
            if (userNotifications.TryGetValue(notificationId, out var item) && item.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase))
                userNotifications[item.Id] = item with { ResolvedAt = item.ResolvedAt ?? resolvedAt, ReadAt = item.ReadAt ?? resolvedAt };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UserNotification>> ListUnreadReleaseNotificationsAsync(string? recipient, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<UserNotification>>(userNotifications.Values.Where(item => item.ReadAt is null
            && (recipient is null || item.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase))
            && item.ReleasePackageId is not null
            && item.Category is "ReleasePreviewPending" or "ReleasePreviewResult" or "ReleaseDeliveryResult" or "ReleaseApprovalRejected" or "ReleaseApprovalPending" or "ReleaseManagementRisk").ToArray());
    }

    public async Task UpsertUserNotificationsAsync(IReadOnlyList<UserNotification> notifications, CancellationToken cancellationToken)
    {
        notifications = await NotificationRecipientPolicy.FilterAsync(this, notifications, cancellationToken);
        lock (gate) foreach (var notification in notifications) UpsertNotification(notification);
    }

    internal void SyncOplAssignment(OplIssue issue, UserNotification? assignment)
    {
        lock (gate)
        {
            var key = ProjectOplService.AssignmentKey(issue.Id);
            foreach (var item in userNotifications.Values.Where(item => item.SourceKey == key && item.ResolvedAt is null
                && !item.Recipient.Equals(assignment?.Recipient, StringComparison.OrdinalIgnoreCase)).ToArray())
                userNotifications[item.Id] = item with { ResolvedAt = issue.UpdatedAt, ReadAt = item.ReadAt ?? issue.UpdatedAt };
            if (assignment is not null) UpsertNotification(assignment with { Title = $"OPL #{issue.Number} 待回填" });
        }
    }

    private void UpsertNotification(UserNotification notification)
    {
        var prior = userNotifications.Values.FirstOrDefault(item => item.Recipient.Equals(notification.Recipient, StringComparison.OrdinalIgnoreCase) && item.SourceKey == notification.SourceKey);
        userNotifications[prior?.Id ?? notification.Id] = prior is null ? notification : notification with
        {
            Id = prior.Id, CreatedAt = prior.ResolvedAt is not null && notification.ResolvedAt is null ? notification.CreatedAt : prior.CreatedAt,
            ReadAt = prior.ResolvedAt is not null && notification.ResolvedAt is null ? null : prior.ReadAt,
        };
    }

    public Task ResolveUserNotificationsAsync(IReadOnlyList<string> sourceKeys, DateTimeOffset resolvedAt, CancellationToken cancellationToken)
    {
        lock (gate) foreach (var item in userNotifications.Values.Where(item => sourceKeys.Contains(item.SourceKey) && item.ResolvedAt is null).ToArray())
            userNotifications[item.Id] = item with { ResolvedAt = resolvedAt, ReadAt = item.ReadAt ?? resolvedAt };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListOpenPreviewHostAlertSourcesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate) return Task.FromResult<IReadOnlyList<string>>(userNotifications.Values
            .Where(notice => notice.ResolvedAt is null && NotificationReminderRules.IsPreviewHostAlert(notice))
            .Select(notice => notice.SourceKey).Distinct(StringComparer.Ordinal).ToArray());
    }
    public Task ResolveWorkHoursNotificationsAsync(string recipient, Guid companyId, DateTimeOffset readAt, CancellationToken ct)
    {
        lock (gate)
            foreach (var notice in userNotifications.Values.Where(x => x.ReadAt is null && x.Category == "work-hours" && x.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase) && x.SourceKey.StartsWith($"work-hours:{companyId:N}:", StringComparison.Ordinal)).ToArray())
                userNotifications[notice.Id] = notice with { ReadAt = readAt };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListNotificationRecipientsAsync(string sourceKey, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<string>>(userNotifications.Values
            .Where(item => item.SourceKey == sourceKey).Select(item => item.Recipient).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public Task<DateTimeOffset?> FindNotificationCreatedAtAsync(string recipient, string sourceKey, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(userNotifications.Values.FirstOrDefault(item =>
            item.SourceKey == sourceKey && item.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase))?.CreatedAt);
    }

    public Task<IReadOnlyList<UserNotification>> ListDatedUserTodosAsync(string recipient, Guid companyId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var systemOnly = !HasUserPermission(recipient, UserRole.ProductionViewer, AuthorizationActions.BusinessNotifications);
        lock (gate) return Task.FromResult<IReadOnlyList<UserNotification>>(userNotifications.Values.Where(item =>
            item.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase) && (!systemOnly || item.IsSenderReceipt) && item.Category == "ProjectTodo" && item.DueDate >= from && item.DueDate <= to
            && (item.SourceKey.StartsWith($"calendar-todo:{companyId:N}:", StringComparison.Ordinal)
                || item.ProjectId is Guid id && projects.TryGetValue(id, out var project) && project.OrganizationId == companyId)).OrderBy(item => item.DueDate).ThenBy(item => item.CreatedAt).ToArray());
    }

    public Task<IReadOnlyList<UserNotification>> ListProjectActivityNotificationsAsync(string recipient, DateTimeOffset since, CancellationToken ct)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<UserNotification>>(userNotifications.Values
            .Where(item => item.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase) && item.CreatedAt >= since && ProjectActivityFeed.IsCandidate(item)
                && item.ProjectId is Guid id && projects.TryGetValue(id, out var project) && project.OrganizationId == TenantContext.CompanyId)
            .OrderByDescending(item => item.CreatedAt).ToArray());
    }

    public Task<IReadOnlyList<UserNotification>> ListUserNotificationsAsync(string recipient, int take, CancellationToken cancellationToken,
        bool excludeStockAlerts = false, NotificationPopupQuery? popups = null)
    {
        lock (gate)
        {
            var systemOnly = !HasUserPermission(recipient, UserRole.ProductionViewer, AuthorizationActions.BusinessNotifications);
            return Task.FromResult<IReadOnlyList<UserNotification>>(userNotifications.Values
                .Where(item => string.Equals(item.Recipient, recipient, StringComparison.OrdinalIgnoreCase))
                .Where(item => !systemOnly || NotificationRecipientPolicy.IsSystemMessage(item) || item.IsSenderReceipt && item.ReadAt is not null)
                .Where(item => item.Category is not ("ReleasePreviewPending" or "ReleasePreviewResult")
                    || item.ReleasePackageId is Guid packageId && packages.TryGetValue(packageId, out var package) && ReleasePreviewPolicy.RequiresConversion(package))
                .Where(item => !item.SourceKey.StartsWith("calendar-todo:", StringComparison.Ordinal) || TenantContext.CompanyId is Guid company && item.SourceKey.StartsWith($"calendar-todo:{company:N}:", StringComparison.Ordinal))
                .Where(item => item.Category is not ("work-hours" or "work-hours-correction") || TenantContext.CompanyId is not Guid hoursCompany || item.SourceKey.StartsWith($"{item.Category}:{hoursCompany:N}:", StringComparison.Ordinal))
                .Where(item => item.Category != "stocked-material" || TenantContext.CompanyId is not Guid stockedCompany || item.SourceKey.StartsWith($"stocked-low:{stockedCompany:N}:", StringComparison.Ordinal))
                .Where(item => !excludeStockAlerts || !StockAlertNotifications.IsStockAlert(item))
                .Where(item => !item.IsPlanDeadlineReminder && !item.Category.StartsWith(ProjectActivityFeed.Prefix, StringComparison.Ordinal))
                .Where(item => popups is null || popups.OpenIds.Contains(item.Id)
                    || item.CreatedAt >= popups.StartedAt && popups.Categories.Contains(item.Category)
                        && NotificationReminderRules.IsPopupCandidate(item))
                .OrderBy(item => item.ReadAt is not null)
                .ThenByDescending(item => item.CreatedAt)
                .ThenByDescending(item => item.Id)
                .Take(popups is null ? Math.Clamp(take, 1, 200) : int.MaxValue)
                .ToArray());
        }
    }

    private IEnumerable<UserNotification> StockAlerts(string recipient, Guid company) => userNotifications.Values.Where(item =>
        item.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase) && StockAlertNotifications.IsStockAlert(item)
        && item.SourceKey.StartsWith(StockAlertNotifications.CompanyPrefix(company), StringComparison.Ordinal));

    public Task<IReadOnlyList<StockAlertGroup>> ListStockAlertGroupsAsync(string recipient, Guid company, int take, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var groups = StockAlerts(recipient, company).GroupBy(n => StockAlertNotifications.Day(n.CreatedAt))
                .Select(group => StockAlertNotifications.Summarize(group.Key, group.ToArray())).OrderByDescending(group => group.LatestAt).ToArray();
            return Task.FromResult<IReadOnlyList<StockAlertGroup>>(groups.Where(group => group.UnreadCount > 0)
                .Concat(groups.Where(group => group.UnreadCount == 0).Take(take)).OrderByDescending(group => group.LatestAt).ToArray());
        }
    }

    public Task<IReadOnlyList<UserNotification>> ListStockAlertsForDayAsync(string recipient, Guid company, DateOnly day, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate) return Task.FromResult<IReadOnlyList<UserNotification>>(StockAlerts(recipient, company)
            .Where(n => StockAlertNotifications.Day(n.CreatedAt) == day).OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id).ToArray());
    }

    public Task MarkStockAlertsReadAsync(string recipient, Guid company, DateOnly day, DateTimeOffset through, string? materialKey, DateTimeOffset readAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            foreach (var item in StockAlerts(recipient, company).Where(n => n.ReadAt is null && n.CreatedAt <= through
                && StockAlertNotifications.Day(n.CreatedAt) == day
                && (materialKey is null || materialKey.Equals(StockAlertNotifications.MaterialKey(n), StringComparison.OrdinalIgnoreCase))).ToArray())
                userNotifications[item.Id] = item with { ReadAt = readAt };
        }
        return Task.CompletedTask;
    }

    public async Task CreateUserNotificationsAsync(IReadOnlyList<UserNotification> notifications, CancellationToken cancellationToken)
    {
        notifications = await NotificationRecipientPolicy.FilterAsync(this, notifications, cancellationToken);
        InsertFilteredUserNotifications(notifications);
    }

    internal void InsertFilteredUserNotifications(IReadOnlyList<UserNotification> notifications)
    {
        lock (gate) InsertUserNotifications(notifications);
    }

    public async Task<DateTimeOffset> SaveLinkedProjectTodoAsync(AuditEntry audit, IReadOnlyList<UserNotification> notifications, CancellationToken ct)
    {
        notifications = await NotificationRecipientPolicy.FilterAsync(this, notifications, ct);
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var prior = audits.FirstOrDefault(entry => entry.Id == audit.Id);
            if (prior is not null) return prior.OccurredAt;
            InsertUserNotifications(notifications);
            audits.Enqueue(audit);
            return audit.OccurredAt;
        }
    }

    private void InsertUserNotifications(IReadOnlyList<UserNotification> notifications)
    {
        foreach (var notification in notifications)
        {
            if (userNotifications.Values.Any(item =>
                string.Equals(item.Recipient, notification.Recipient, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.SourceKey, notification.SourceKey, StringComparison.Ordinal))) continue;
            userNotifications[notification.Id] = notification;
        }
    }

    public Task MarkUserNotificationReadAsync(Guid notificationId, string recipient, DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (userNotifications.TryGetValue(notificationId, out var notification)
                && string.Equals(notification.Recipient, recipient, StringComparison.OrdinalIgnoreCase)
                && (notification.Category != "ProjectStaffingPending" || notification.ResolvedAt is not null))
                userNotifications[notificationId] = notification with { ReadAt = readAt };
        }
        return Task.CompletedTask;
    }

    public Task MarkAllUserNotificationsReadAsync(string recipient, DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var systemOnly = !HasUserPermission(recipient, UserRole.ProductionViewer, AuthorizationActions.BusinessNotifications);
            foreach (var notification in userNotifications.Values
                .Where(item => item.ReadAt is null && (item.Category != "ProjectStaffingPending" || item.ResolvedAt is not null) && string.Equals(item.Recipient, recipient, StringComparison.OrdinalIgnoreCase))
                .Where(item => !systemOnly || NotificationRecipientPolicy.IsSystemMessage(item))
                .ToArray())
                userNotifications[notification.Id] = notification with { ReadAt = readAt };
        }
        return Task.CompletedTask;
    }
}
