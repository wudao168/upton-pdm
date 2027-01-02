using System.Data.Common;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Domain;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IInboxWorkStore
{
    public async Task<IReadOnlyList<string>> ListOpenPreviewHostAlertSourcesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT DISTINCT source_key FROM user_notification
            WHERE resolved_at IS NULL AND source_key LIKE @pattern
            """, new { pattern = NotificationReminderRules.PreviewHostAlertPrefix + "%" }, cancellationToken: cancellationToken))).ToArray();
    }

    public async Task<IReadOnlyList<UserNotification>> OpenInboxWorkAsync(string actor, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<UserNotificationRow>(new CommandDefinition(
            """
            SELECT id,recipient_username,category,title,content,project_id,release_package_id,source_key,created_at,read_at,due_date,resolved_at,is_sender_receipt
            FROM user_notification WHERE recipient_username=@actor AND resolved_at IS NULL
              AND is_sender_receipt=0 AND category IN @categories
            """, new { actor, categories = InboxWork.Categories }, cancellationToken: ct));
        return rows.Select(MapUserNotification).ToArray();
    }

    public async Task<bool> FinishOwnTodoAsync(UserNotification expected, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(new CommandDefinition(
            """
            UPDATE user_notification SET resolved_at=@at,read_at=COALESCE(read_at,@at)
            WHERE id=@Id AND recipient_username=@Recipient AND category='ProjectTodo'
              AND source_key=@SourceKey AND created_at=@Created AND is_sender_receipt=0 AND resolved_at IS NULL
            """, new { expected.Id, expected.Recipient, expected.SourceKey, Created = expected.CreatedAt.UtcDateTime, at = now.UtcDateTime },
            cancellationToken: ct)) == 1;
    }

    public async Task<IReadOnlyList<UserNotification>> ListPendingProjectRecordTodosAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<UserNotificationRow>(new CommandDefinition("""
            SELECT id,recipient_username,category,title,content,project_id,release_package_id,source_key,created_at,read_at,due_date,resolved_at,is_sender_receipt
            FROM user_notification
            WHERE project_id IN @ProjectIds AND category='ProjectTodo' AND source_key LIKE 'project-todo:%'
              AND resolved_at IS NULL AND is_sender_receipt=0
            """, new { ProjectIds = projectIds }, cancellationToken: ct));
        return rows.Select(MapUserNotification).ToArray();
    }

    public async Task<IReadOnlyList<UserNotification>> ListUnreadUserNotificationsAsync(string? recipient, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<UserNotificationRow>(new CommandDefinition("""
            SELECT id,recipient_username,category,title,content,project_id,release_package_id,source_key,created_at,read_at,due_date,resolved_at,is_sender_receipt
            FROM user_notification
            WHERE (read_at IS NULL OR (category=@Resubmitted AND resolved_at IS NULL))
              AND (@Recipient IS NULL OR recipient_username=@Recipient)
              AND NOT (category='project-plan' AND (source_key LIKE 'project-plan:%' OR source_key LIKE '%:overdue:%'))
            """, new { Recipient = recipient, Resubmitted = ReleaseDrawingReworkNotifications.ResubmittedCategory }, cancellationToken: cancellationToken));
        return rows.Select(MapUserNotification).ToArray();
    }

    public async Task ResolveUserNotificationAsync(Guid notificationId, string recipient, DateTimeOffset resolvedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("UPDATE user_notification SET resolved_at=COALESCE(resolved_at,@ResolvedAt),read_at=COALESCE(read_at,@ResolvedAt) WHERE id=@Id AND recipient_username=@Recipient AND (category<>'ProjectStaffingPending' OR resolved_at IS NOT NULL)",
            new { Id = notificationId, Recipient = recipient, ResolvedAt = resolvedAt.UtcDateTime }, cancellationToken: cancellationToken));
    }
    public async Task<IReadOnlyList<UserNotification>> ListUnreadReleaseNotificationsAsync(string? recipient, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<UserNotificationRow>(new CommandDefinition("""
            SELECT id,recipient_username,category,title,content,project_id,release_package_id,source_key,created_at,read_at,due_date,resolved_at,is_sender_receipt
            FROM user_notification WHERE read_at IS NULL AND release_package_id IS NOT NULL
              AND (@Recipient IS NULL OR recipient_username=@Recipient)
              AND category IN ('ReleasePreviewPending','ReleasePreviewResult','ReleaseDeliveryResult','ReleaseApprovalRejected','ReleaseApprovalPending','ReleaseManagementRisk')
            """, new { Recipient = recipient }, cancellationToken: cancellationToken));
        return rows.Select(MapUserNotification).ToArray();
    }

    public async Task UpsertUserNotificationsAsync(IReadOnlyList<UserNotification> notifications, CancellationToken cancellationToken)
    {
        notifications = await NotificationRecipientPolicy.FilterAsync(this, notifications, cancellationToken);
        if (notifications.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await UpsertNotificationsAsync(connection, notifications, null, cancellationToken);
    }

    internal static Task UpsertNotificationsAsync(System.Data.IDbConnection connection,
        IReadOnlyList<UserNotification> notifications, System.Data.IDbTransaction? transaction, CancellationToken cancellationToken) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO user_notification(id,recipient_username,category,title,content,project_id,release_package_id,source_key,created_at,read_at,due_date,resolved_at,is_sender_receipt)
            VALUES(@Id,@Recipient,@Category,@Title,@Content,@ProjectId,@ReleasePackageId,@SourceKey,@CreatedAt,@ReadAt,@DueDate,@ResolvedAt,@IsSenderReceipt)
            ON DUPLICATE KEY UPDATE read_at=IF(resolved_at IS NOT NULL AND VALUES(resolved_at) IS NULL,NULL,read_at),
              created_at=IF(resolved_at IS NOT NULL AND VALUES(resolved_at) IS NULL,VALUES(created_at),created_at),
              category=VALUES(category),title=VALUES(title),content=VALUES(content),resolved_at=VALUES(resolved_at),is_sender_receipt=VALUES(is_sender_receipt),
              project_id=VALUES(project_id),due_date=VALUES(due_date)
            """, notifications.Select(item => new
        {
            item.Id, item.Recipient, item.Category, item.Title, item.Content, item.ProjectId, item.ReleasePackageId, item.SourceKey,
            CreatedAt = item.CreatedAt.UtcDateTime, ReadAt = item.ReadAt?.UtcDateTime, DueDate = item.DueDate?.ToDateTime(TimeOnly.MinValue), ResolvedAt = item.ResolvedAt?.UtcDateTime, item.IsSenderReceipt,
        }), transaction, cancellationToken: cancellationToken));

    public async Task ResolveUserNotificationsAsync(IReadOnlyList<string> sourceKeys, DateTimeOffset resolvedAt, CancellationToken cancellationToken)
    {
        if (sourceKeys.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("UPDATE user_notification SET resolved_at=@ResolvedAt,read_at=COALESCE(read_at,@ResolvedAt) WHERE source_key IN @SourceKeys AND resolved_at IS NULL",
            new { SourceKeys = sourceKeys, ResolvedAt = resolvedAt.UtcDateTime }, cancellationToken: cancellationToken));
    }
    public async Task ResolveWorkHoursNotificationsAsync(string recipient, Guid companyId, DateTimeOffset readAt, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("UPDATE user_notification SET read_at=@readAt WHERE recipient_username=@recipient AND category='work-hours' AND source_key LIKE @prefix AND read_at IS NULL",
            new { recipient, readAt = readAt.UtcDateTime, prefix = $"work-hours:{companyId:N}:%" }, cancellationToken: ct));
    }
    public async Task<IReadOnlyList<string>> ListNotificationRecipientsAsync(string sourceKey, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT DISTINCT recipient_username FROM user_notification WHERE source_key=@SourceKey",
            new { SourceKey = sourceKey }, cancellationToken: cancellationToken))).ToArray();
    }

    public async Task<DateTimeOffset?> FindNotificationCreatedAtAsync(string recipient, string sourceKey, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var createdAt = await connection.QuerySingleOrDefaultAsync<DateTime?>(new CommandDefinition(
            "SELECT created_at FROM user_notification WHERE recipient_username=@Recipient AND source_key=@SourceKey",
            new { Recipient = recipient, SourceKey = sourceKey }, cancellationToken: cancellationToken));
        return createdAt is DateTime time ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)) : null;
    }

    public async Task<IReadOnlyList<UserNotification>> ListDatedUserTodosAsync(string recipient, Guid companyId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var systemOnly = !await NotificationRecipientPolicy.CanReceiveAsync(this, recipient, ct);
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<UserNotificationRow>(new CommandDefinition(
            """
            SELECT n.id,n.recipient_username,n.category,n.title,n.content,n.project_id,n.release_package_id,n.source_key,n.created_at,n.read_at,n.due_date,n.resolved_at,n.is_sender_receipt
            FROM user_notification n LEFT JOIN project p ON p.id=n.project_id
            WHERE n.recipient_username=@Recipient AND n.category='ProjectTodo' AND n.due_date BETWEEN @From AND @To
              AND (@SystemOnly=0 OR n.is_sender_receipt=1)
              AND (n.source_key LIKE @Prefix OR p.organization_id=@CompanyId)
            ORDER BY n.due_date,n.created_at,n.id
            """, new { Recipient = recipient, SystemOnly = systemOnly, CompanyId = companyId, Prefix = $"calendar-todo:{companyId:N}:%", From = from.ToDateTime(TimeOnly.MinValue), To = to.ToDateTime(TimeOnly.MinValue) }, cancellationToken: ct));
        return rows.Select(MapUserNotification).ToArray();
    }

    public async Task<IReadOnlyList<UserNotification>> ListProjectActivityNotificationsAsync(string recipient, DateTimeOffset since, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<UserNotificationRow>(new CommandDefinition("""
            SELECT n.id,n.recipient_username,n.category,n.title,n.content,n.project_id,n.release_package_id,n.source_key,n.created_at,n.read_at,n.due_date,n.resolved_at,n.is_sender_receipt
            FROM user_notification n JOIN project p ON p.id=n.project_id
            WHERE n.recipient_username=@Recipient AND p.organization_id=@CompanyId AND n.created_at>=@Since
                AND (n.category LIKE 'ProjectActivity.%' OR n.category='ReleaseDepartment')
            ORDER BY n.created_at DESC,n.id DESC
            """, new { Recipient = recipient, CompanyId = TenantContext.CompanyId, Since = since.UtcDateTime }, cancellationToken: ct));
        return rows.Select(MapUserNotification).ToArray();
    }

    public async Task<IReadOnlyList<UserNotification>> ListUserNotificationsAsync(string recipient, int take, CancellationToken cancellationToken,
        bool excludeStockAlerts = false, NotificationPopupQuery? popups = null)
    {
        var systemOnly = !await NotificationRecipientPolicy.CanReceiveAsync(this, recipient, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var popupJoin = popups is null ? "" : """
            LEFT JOIN notification_popup_state s ON s.notification_id=n.id
                AND s.company_id=@PopupCompany AND s.user_id=@PopupUser
            """;
        var popupFilter = popups is null ? "" : """
              AND s.dismissed_at IS NULL
              AND (s.notification_id IS NOT NULL OR (n.read_at IS NULL AND n.resolved_at IS NULL AND n.is_sender_receipt=0
                  AND n.created_at>=@PopupStarted AND n.category IN @PopupCategories))
            """;
        var rows = await connection.QueryAsync<UserNotificationRow>(new CommandDefinition(
            $"""
            SELECT n.id,n.recipient_username,n.category,n.title,n.content,n.project_id,n.release_package_id,n.source_key,n.created_at,n.read_at,n.due_date,n.resolved_at,n.is_sender_receipt
            FROM user_notification n {popupJoin}
            WHERE recipient_username=@Recipient AND n.category NOT LIKE 'ProjectActivity.%'
              AND (@SystemOnly=0 OR (n.category='System' AND n.project_id IS NULL AND n.release_package_id IS NULL) OR (n.is_sender_receipt=1 AND n.read_at IS NOT NULL))
              AND (n.category NOT IN ('ReleasePreviewPending','ReleasePreviewResult') OR EXISTS (
                  SELECT 1 FROM release_package conversion_package WHERE conversion_package.id=n.release_package_id
                    AND (conversion_package.release_scope IN ('NonStandardLongLead','NonStandardWithDrawing','NonStandardSupplement')
                      OR (conversion_package.release_scope='LegacyCombined' AND conversion_package.locks_documents=1))))
              AND (n.source_key NOT LIKE 'calendar-todo:%' OR n.source_key LIKE @CalendarPrefix)
              AND (n.category NOT IN ('work-hours','work-hours-correction') OR n.source_key LIKE @HoursPrefix OR n.source_key LIKE @CorrectionPrefix)
              AND (n.category<>'stocked-material' OR n.source_key LIKE @StockedPrefix)
              AND (@ExcludeStockAlerts=0 OR n.category<>'stocked-material' OR n.source_key NOT LIKE 'stocked-low:%')
              AND NOT (n.category='project-plan' AND (n.source_key LIKE 'project-plan:%' OR n.source_key LIKE '%:overdue:%'))
            {popupFilter}
            ORDER BY (n.read_at IS NULL) DESC,n.created_at DESC,n.id DESC
            {(popups is null ? "LIMIT @Take" : "")}
            """,
            new { Recipient = recipient, SystemOnly = systemOnly, ExcludeStockAlerts = excludeStockAlerts, Take = Math.Clamp(take, 1, 200), CalendarPrefix = $"calendar-todo:{TenantContext.CompanyId:N}:%",
                HoursPrefix = TenantContext.CompanyId is Guid company ? $"work-hours:{company:N}:%" : "work-hours:%",
                CorrectionPrefix = TenantContext.CompanyId is Guid correctionCompany ? $"work-hours-correction:{correctionCompany:N}:%" : "work-hours-correction:%",
                StockedPrefix = TenantContext.CompanyId is Guid stockedCompany ? $"stocked-low:{stockedCompany:N}:%" : "stocked-low:%",
                PopupCompany = popups?.CompanyId, PopupUser = popups?.UserId, PopupStarted = popups?.StartedAt.UtcDateTime,
                PopupCategories = popups?.Categories ?? [] },
            cancellationToken: cancellationToken));
        return rows.Select(MapUserNotification).ToArray();
    }

    private const string StockAlertScope = "recipient_username=@Recipient AND category=@Category AND source_key LIKE @CompanyPrefix";
    private const string StockAlertMaterialKey = "COALESCE(NULLIF(CASE WHEN LOCATE(@Separator,content)>1 THEN TRIM(SUBSTRING_INDEX(content,@Separator,1)) END,''),source_key)";

    public async Task<IReadOnlyList<StockAlertGroup>> ListStockAlertGroupsAsync(string recipient, Guid company, int take, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<(DateTime Day, DateTime LatestAt, int Materials, int Unread)>(new CommandDefinition($"""
            WITH daily AS (
                SELECT DATE(DATE_ADD(created_at, INTERVAL @UtcOffset HOUR)) AS stock_day, MAX(created_at) AS latest_at,
                    COUNT(DISTINCT {StockAlertMaterialKey}) AS material_count,
                    COUNT(DISTINCT CASE WHEN read_at IS NULL THEN {StockAlertMaterialKey} END) AS unread_count
                FROM user_notification WHERE {StockAlertScope} GROUP BY stock_day
            ), ranked AS (
                SELECT daily.*, ROW_NUMBER() OVER (PARTITION BY unread_count > 0 ORDER BY stock_day DESC) AS day_rank FROM daily
            )
            SELECT stock_day,latest_at,material_count,unread_count FROM ranked
            WHERE unread_count > 0 OR day_rank <= @Take ORDER BY latest_at DESC
            """, new { Recipient = recipient, Category = StockAlertNotifications.Category, CompanyPrefix = StockAlertNotifications.CompanyPrefix(company) + "%",
                Separator = StockAlertNotifications.MaterialSeparator, UtcOffset = StockAlertNotifications.BusinessUtcOffsetHours, Take = take }, cancellationToken: ct));
        return rows.Select(row => new StockAlertGroup(DateOnly.FromDateTime(row.Day), AsUtc(row.LatestAt), row.Materials, row.Unread)).ToArray();
    }

    public async Task<IReadOnlyList<UserNotification>> ListStockAlertsForDayAsync(string recipient, Guid company, DateOnly day, CancellationToken ct)
    {
        var start = StockAlertNotifications.Start(day);
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<UserNotificationRow>(new CommandDefinition($"""
            SELECT id,recipient_username,category,title,content,project_id,release_package_id,source_key,created_at,read_at,due_date,resolved_at,is_sender_receipt
            FROM user_notification WHERE {StockAlertScope} AND created_at>=@Start AND created_at<@End
            ORDER BY created_at DESC,id DESC
            """, new { Recipient = recipient, Category = StockAlertNotifications.Category, CompanyPrefix = StockAlertNotifications.CompanyPrefix(company) + "%",
                Start = start.UtcDateTime, End = start.AddDays(1).UtcDateTime }, cancellationToken: ct));
        return rows.Select(MapUserNotification).ToArray();
    }

    public async Task MarkStockAlertsReadAsync(string recipient, Guid company, DateOnly day, DateTimeOffset through, string? materialKey, DateTimeOffset readAt, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition($"""
            UPDATE user_notification SET read_at=@ReadAt WHERE {StockAlertScope} AND read_at IS NULL AND created_at>=@Start AND created_at<=@Through
                AND (@MaterialKey IS NULL OR {StockAlertMaterialKey}=@MaterialKey)
            """, new { Recipient = recipient, Category = StockAlertNotifications.Category, CompanyPrefix = StockAlertNotifications.CompanyPrefix(company) + "%",
                Start = StockAlertNotifications.Start(day).UtcDateTime, Through = through.UtcDateTime, MaterialKey = materialKey,
                Separator = StockAlertNotifications.MaterialSeparator, ReadAt = readAt.UtcDateTime }, cancellationToken: ct));
    }

    public async Task CreateUserNotificationsAsync(IReadOnlyList<UserNotification> notifications, CancellationToken cancellationToken)
    {
        if (notifications.Count == 0) return;
        notifications = await NotificationRecipientPolicy.FilterAsync(this, notifications, cancellationToken);
        if (notifications.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await InsertUserNotificationsAsync(connection, null, notifications, cancellationToken);
    }

    public async Task<DateTimeOffset> SaveLinkedProjectTodoAsync(AuditEntry audit, IReadOnlyList<UserNotification> notifications, CancellationToken ct)
    {
        notifications = await NotificationRecipientPolicy.FilterAsync(this, notifications, ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            // The deterministic audit primary key serializes retries of this same submission.
            await InsertAuditAsync(connection, transaction, AuditParameters(audit), ct);
        }
        catch (MySqlException error) when (error.Number == 1062)
        {
            var prior = await connection.QuerySingleAsync<DateTime>(new CommandDefinition(
                "SELECT occurred_at FROM audit_entry WHERE id=@Id FOR SHARE", new { audit.Id }, transaction, cancellationToken: ct));
            await transaction.CommitAsync(ct);
            return AsUtc(prior);
        }
        if (notifications.Count > 0) await InsertUserNotificationsAsync(connection, transaction, notifications, ct);
        await transaction.CommitAsync(ct);
        return audit.OccurredAt;
    }

    internal static Task InsertUserNotificationsAsync(DbConnection connection, DbTransaction? transaction,
        IReadOnlyList<UserNotification> notifications, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT IGNORE INTO user_notification(
                id,recipient_username,category,title,content,project_id,release_package_id,source_key,created_at,read_at,due_date,is_sender_receipt,resolved_at)
            VALUES(
                @Id,@Recipient,@Category,@Title,@Content,@ProjectId,@ReleasePackageId,@SourceKey,@CreatedAt,@ReadAt,@DueDate,@IsSenderReceipt,@ResolvedAt)
            """,
            notifications.Select(item => new
            {
                item.Id,
                item.Recipient,
                item.Category,
                item.Title,
                item.Content,
                item.ProjectId,
                item.ReleasePackageId,
                item.SourceKey,
                CreatedAt = item.CreatedAt.UtcDateTime,
                ReadAt = item.ReadAt?.UtcDateTime,
                ResolvedAt = item.ResolvedAt?.UtcDateTime,
                item.IsSenderReceipt,
                DueDate = item.DueDate?.ToDateTime(TimeOnly.MinValue)
            }),
            transaction, cancellationToken: ct));

    public async Task MarkUserNotificationReadAsync(Guid notificationId, string recipient, DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE user_notification SET read_at=COALESCE(read_at,@ReadAt) WHERE id=@Id AND recipient_username=@Recipient",
            new { Id = notificationId, Recipient = recipient, ReadAt = readAt.UtcDateTime },
            cancellationToken: cancellationToken));
    }

    public async Task MarkAllUserNotificationsReadAsync(string recipient, DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        var systemOnly = !await NotificationRecipientPolicy.CanReceiveAsync(this, recipient, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE user_notification SET read_at=@ReadAt WHERE recipient_username=@Recipient AND read_at IS NULL AND (category<>'ProjectStaffingPending' OR resolved_at IS NOT NULL) AND (@SystemOnly=0 OR (category='System' AND project_id IS NULL AND release_package_id IS NULL))",
            new { Recipient = recipient, SystemOnly = systemOnly, ReadAt = readAt.UtcDateTime },
            cancellationToken: cancellationToken));
    }

    private static UserNotification MapUserNotification(UserNotificationRow row) => new(
        row.Id,
        row.RecipientUsername,
        row.Category,
        row.Title,
        row.Content,
        row.ProjectId,
        row.ReleasePackageId,
        row.SourceKey,
        AsUtc(row.CreatedAt),
        row.ReadAt.HasValue ? AsUtc(row.ReadAt.Value) : null,
        row.DueDate.HasValue ? DateOnly.FromDateTime(row.DueDate.Value) : null,
        row.ResolvedAt.HasValue ? AsUtc(row.ResolvedAt.Value) : null,
        row.IsSenderReceipt);

    private sealed class UserNotificationRow
    {
        public Guid Id { get; init; }
        public string RecipientUsername { get; init; } = string.Empty;
        public string Category { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Content { get; init; } = string.Empty;
        public Guid? ProjectId { get; init; }
        public Guid? ReleasePackageId { get; init; }
        public string SourceKey { get; init; } = string.Empty;
        public DateTime CreatedAt { get; init; }
        public DateTime? ReadAt { get; init; }
        public DateTime? DueDate { get; init; }
        public DateTime? ResolvedAt { get; init; }
        public bool IsSenderReceipt { get; init; }
    }
}
