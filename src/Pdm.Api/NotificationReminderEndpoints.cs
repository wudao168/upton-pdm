using System.Data;
using System.Data.Common;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed record SaveNotificationReminderSettings(Guid CompanyId, long ExpectedRowVersion, NotificationReminderRule? Rule);

public sealed class NotificationReminderService(
    NotificationReminderSettingsStore store, NotificationPopupStateStore popupState, IPdmRepository repository,
    ProjectWorkGate workGate, QualityReviewService quality, TimeProvider clock, ILogger<NotificationReminderService> logger)
{
    private static readonly IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot> NoProjectGrants =
        new Dictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot>();

    public async Task<NotificationReminderSettings> ReadPopupSettingsAsync(CurrentTenant tenant, CancellationToken ct)
    {
        var (company, personal) = await store.ReadAsync(tenant.CompanyId, NotificationReminderRules.PopupChannel, tenant.UserId, ct);
        return new(tenant.CompanyId, NotificationReminderRules.Types,
            company with { Rule = company.Rule ?? NotificationReminderRules.DefaultPopup }, personal);
    }

    public async Task<NotificationReminderSettings> SavePopupSettingsAsync(CurrentTenant tenant, SaveNotificationReminderSettings input,
        bool companyDefault, CancellationToken ct)
    {
        if (input.CompanyId != tenant.CompanyId) throw new PdmConflictException("当前公司已切换，请重新读取消息提醒设置。");
        if (input.ExpectedRowVersion < 0) throw new PdmRuleException("消息提醒设置版本无效，请重新读取。");
        if (companyDefault && !tenant.HasPermission(PermissionCodes.NotificationRemindersManage))
            throw new UnauthorizedAccessException("无权维护当前公司的消息提醒设置。");
        if (companyDefault && input.Rule is null) throw new PdmRuleException("请提交公司的默认弹窗设置。");

        var rule = input.Rule is null ? null : NotificationReminderRules.Validate(input.Rule);
        if (rule is not null)
        {
            var (company, personal) = await store.ReadAsync(tenant.CompanyId, NotificationReminderRules.PopupChannel, tenant.UserId, ct);
            var previous = (companyDefault ? company.Rule : personal.Rule ?? company.Rule) ?? NotificationReminderRules.DefaultPopup;
            rule = NotificationReminderRules.ApplyActivationTimes(rule, previous, clock.GetUtcNow());
        }
        await store.SaveAsync(tenant.CompanyId, NotificationReminderRules.PopupChannel, companyDefault ? Guid.Empty : tenant.UserId,
            rule, input.ExpectedRowVersion, ct);
        if (companyDefault)
            await repository.AppendAuditAsync(new(Guid.NewGuid(), clock.GetUtcNow(), tenant.Username, "notification-reminders.configure",
                nameof(NotificationReminderSettings), tenant.CompanyId.ToString(), "更新公司默认弹窗设置"), ct);
        return await ReadPopupSettingsAsync(tenant, ct);
    }

    public async Task<NotificationInboxWithPopups> PopupInboxAsync(CurrentTenant? tenant,
        IReadOnlyList<UserNotification> visibleNotifications, IReadOnlyDictionary<Guid, string> returnComments, CancellationToken ct)
    {
        var grants = await ReadDisplayGrantsAsync(tenant, visibleNotifications, ct);
        var projects = ProjectLabels(grants);
        var inbox = FormatInbox(visibleNotifications, projects);
        if (tenant is null || !visibleNotifications.Any(NotificationReminderRules.IsPopupCandidate))
            return new(inbox, [], []);

        IReadOnlyList<UserNotification> selected;
        try
        {
            var (company, personal) = await store.ReadAsync(tenant.CompanyId, NotificationReminderRules.PopupChannel, tenant.UserId, ct);
            selected = NotificationReminderRules.PopupNotifications(visibleNotifications,
                personal.Rule ?? company.Rule ?? NotificationReminderRules.DefaultPopup);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is (DbException or DataException or JsonException))
        {
            logger.LogWarning(error, "读取弹窗设置失败，公司 {CompanyId}", tenant.CompanyId);
            return new(inbox, [], []);
        }

        selected = await FilterBomPublicationPopupsAsync(tenant, selected.Where(notice =>
            notice.Category == "EditLockHandoff" || CanViewPopup(tenant, notice, grants)).ToArray(), grants, ct);
        return new(inbox, selected.Select(notice => notice.Id).ToArray(),
            CreatePopupDetails(selected, projects, returnComments));
    }

    public async Task<IReadOnlyList<UserNotification>> DisplayInboxAsync(CurrentTenant? tenant,
        IReadOnlyList<UserNotification> inbox, CancellationToken ct) =>
        FormatInbox(inbox, ProjectLabels(await ReadDisplayGrantsAsync(tenant, inbox, ct)));

    public async Task<IReadOnlyList<UserNotification>> FilterInboxAsync(CurrentTenant? tenant,
        IReadOnlyList<UserNotification> notices, string actor, UserRole role, CancellationToken ct)
    {
        if (tenant is not null)
            notices = notices.Where(notice => NotificationReminderRules.CanDisplayHostAlert(
                notice, tenant.CompanyId, tenant.HasPermission(PermissionCodes.StorageSettingsManage))).ToArray();
        notices = await workGate.ExcludeStoppedNoticesAsync(notices, ct);
        notices = await quality.FilterNotificationsAsync(notices, actor, ct);
        var readableReworkProjects = new HashSet<Guid>();
        foreach (var projectId in notices.Where(notice => ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(notice.Category))
            .Select(notice => notice.ProjectId).OfType<Guid>().Distinct())
            if (await ReleaseDrawingReworkNotifications.CanReadAsync(repository, projectId, actor, ct)) readableReworkProjects.Add(projectId);
        var actionableOplProjects = new HashSet<Guid>();
        foreach (var projectId in notices.Where(notice => notice.Category == ProjectOplService.AssignmentCategory)
            .Select(notice => notice.ProjectId).OfType<Guid>().Distinct())
            if (await ProjectOplService.CanRespondAsync(repository, projectId, actor, ct)) actionableOplProjects.Add(projectId);
        notices = await ApprovalCopyPresentation.EnrichAsync(repository, notices.Where(notice =>
            (!ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(notice.Category) ||
                notice.ProjectId is Guid rework && readableReworkProjects.Contains(rework))
            && (notice.Category != ProjectOplService.AssignmentCategory ||
                notice.ProjectId is Guid opl && actionableOplProjects.Contains(opl))).ToArray(), actor, role, ct);
        return notices.Select(notice => notice.Category is "ExpenseApprovalPending" or "ExpenseApprovalResult" or "ExpenseApprovalCopy" or "WorkflowExpenseCopy"
            ? notice with { Content = "费用申请状态已更新，请进入费用申请查看并处理。金额按当前权限显示。" } : notice).ToArray();
    }

    public async Task<NotificationInboxWithPopups> PersistentPopupInboxAsync(CurrentTenant? tenant, UserRole role,
        IReadOnlyList<UserNotification> inbox, IReadOnlyList<UserNotification> materialReminders,
        IReadOnlyDictionary<Guid, string> returnComments, CancellationToken ct)
    {
        if (tenant is null) return new(inbox, []) { ActivePopupNotifications = [] };
        var now = clock.GetUtcNow();
        var (started, open) = await popupState.ReadAsync(tenant, now, ct);
        var (company, personal) = await store.ReadAsync(tenant.CompanyId, NotificationReminderRules.PopupChannel, tenant.UserId, ct);
        var rule = personal.Rule ?? company.Rule ?? NotificationReminderRules.DefaultPopup;
        if (open.Length == 0 && (!rule.Enabled || rule.MessageTypes.Count == 0))
            return new(await DisplayInboxAsync(tenant, inbox, ct), []) { ActivePopupNotifications = [] };

        var openIds = open.Select(popup => popup.Id).ToHashSet();
        var candidates = await repository.ListUserNotificationsAsync(tenant.Username, 200, ct,
            popups: new(tenant.CompanyId, tenant.UserId, started, openIds, NotificationReminderRules.StoredPopupCategories(rule)));
        var existing = inbox.DistinctBy(notice => notice.Id).ToDictionary(notice => notice.Id);
        var candidateOnly = candidates.Where(notice => !existing.ContainsKey(notice.Id)).ToArray();
        var extra = candidateOnly.Length == 0 ? [] : await FilterInboxAsync(tenant, candidateOnly, tenant.Username, role, ct);
        var materialIds = materialReminders.Select(notice => notice.Id).ToHashSet();
        var known = candidates.Where(notice => existing.ContainsKey(notice.Id)).Select(notice => existing[notice.Id])
            .Concat(extra).Concat(materialReminders).ToDictionary(notice => notice.Id);
        foreach (var recoveredHost in known.Values.Where(notice => openIds.Contains(notice.Id)
            && NotificationReminderRules.IsPreviewHostAlert(notice) && notice.ResolvedAt.HasValue))
            await popupState.DismissAsync(tenant, recoveredHost.Id, now, ct);
        var newNotices = NotificationReminderRules.PopupNotifications(
            known.Values.Where(notice => !openIds.Contains(notice.Id)).ToArray(), rule);
        var mayReceiveBusiness = tenant.HasPermission(AuthorizationActions.BusinessNotifications);
        // Calculated reminders can disappear from the current work list. Keep a minimal card for their
        // authorized project, while rendering current details only from the permission-filtered source.
        var restored = open.Where(popup => popup.SyntheticProjectId.HasValue && !known.ContainsKey(popup.Id)
                && mayReceiveBusiness)
            .Select(popup => new UserNotification(popup.Id, tenant.Username, UnreleasedMaterials.Category,
                "未发布物料提醒", "原提醒已更新，请查看项目当前的待发布物料。", popup.SyntheticProjectId, null, "",
                popup.OpenedAt, null)).ToArray();
        var visible = known.Values.Where(notice => openIds.Contains(notice.Id)).Concat(restored).Concat(newNotices).ToArray();
        var grants = await ReadProjectGrantsAsync(tenant, visible.Concat(inbox), ct);
        var showHostPopups = rule.Enabled && rule.MessageTypes.Contains("system");
        var allowed = await FilterBomPublicationPopupsAsync(tenant,
            visible.Where(notice => CanViewPopup(tenant, notice, grants)
                && (!NotificationReminderRules.IsPreviewHostAlert(notice) || showHostPopups && notice.ResolvedAt is null)).ToArray(), grants, ct);
        var admitted = await popupState.AdmitAsync(tenant, allowed.Where(notice => !openIds.Contains(notice.Id))
            .Select(notice => new OpenNotificationPopup(notice.Id, now, materialIds.Contains(notice.Id) ? notice.ProjectId : null))
            .ToArray(), ct);
        var active = allowed.Where(notice => openIds.Contains(notice.Id) || admitted.Contains(notice.Id))
            .OrderByDescending(notice => notice.CreatedAt).ThenByDescending(notice => notice.Id).ToArray();
        var projects = ProjectLabels(grants);
        return new(FormatInbox(inbox, projects), active.Select(notice => notice.Id).ToArray(),
            CreatePopupDetails(active, projects, returnComments))
        {
            ActivePopupNotifications = active
        };
    }

    public Task DismissPopupAsync(CurrentTenant tenant, Guid id, CancellationToken ct) =>
        popupState.DismissAsync(tenant, id, clock.GetUtcNow(), ct);

    private static bool CanViewPopup(CurrentTenant tenant, UserNotification notice,
        IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot> grants)
    {
        if (!NotificationReminderRules.CanDisplayHostAlert(notice, tenant.CompanyId, tenant.HasPermission(PermissionCodes.StorageSettingsManage))
            || notice.Category == StockAlertNotifications.Category && !tenant.HasPermission(PermissionCodes.StockLowInventoryNotify))
            return false;
        if (notice.ProjectId is not Guid projectId)
            return notice.ReleasePackageId is null && !ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(notice.Category);
        var grant = grants.GetValueOrDefault(projectId);
        return grant?.Allows(PermissionCodes.ProjectContentView) == true
            && (!ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(notice.Category)
                || grant.Allows("release.view") && grant.Allows("project.tab.documents.view"))
            && (notice.ReleasePackageId is null || grant.Allows("release.view") || grant.Allows(ElectricalReleasePermissions.View));
    }

    private async Task<IReadOnlyList<UserNotification>> FilterBomPublicationPopupsAsync(CurrentTenant tenant,
        IReadOnlyList<UserNotification> notices, IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot> grants, CancellationToken ct)
    {
        var publications = notices.Where(NotificationReminderRules.IsReleasePublication).ToArray();
        if (publications.Length == 0) return notices;

        var allowed = new HashSet<Guid>();
        if (tenant.HasPermission(AuthorizationActions.BusinessNotifications))
        {
            foreach (var group in publications.GroupBy(notice => notice.ReleasePackageId!.Value))
            {
                var qualified = group.Where(notice => grants.TryGetValue(notice.ProjectId!.Value, out var grant)
                    && grant.Allows(PermissionCodes.ProjectContentView)
                    && (grant.Allows("release.view") || grant.Allows(ElectricalReleasePermissions.View))).ToArray();
                if (qualified.Length == 0) continue;
                var package = await repository.FindReleasePackageAsync(group.Key, ct);
                if (package?.State != ReleasePackageState.Published || !NotificationReminderRules.IsBomPublicationScope(package.Scope)) continue;
                foreach (var notice in qualified)
                    if (ProjectBomAccess.CanReadRelease(grants[notice.ProjectId!.Value], package)) allowed.Add(notice.Id);
            }
        }
        return notices.Where(notice => !NotificationReminderRules.IsReleasePublication(notice) || allowed.Contains(notice.Id)).ToArray();
    }

    private static IReadOnlyDictionary<Guid, NotificationProjectLabel> ProjectLabels(
        IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot> grants) => grants.Values
        .Where(grant => grant.Allows(PermissionCodes.ProjectContentView))
        .ToDictionary(grant => grant.Resource.Project.Id, grant => NotificationProjectLabel.FromProject(grant.Resource.Project));

    private static IReadOnlyList<UserNotification> FormatInbox(IReadOnlyList<UserNotification> inbox,
        IReadOnlyDictionary<Guid, NotificationProjectLabel> projects) => projects.Count == 0 ? inbox : inbox.Select(notice =>
        notice.ProjectId is Guid id && projects.TryGetValue(id, out var project) ? project.FormatInboxNotice(notice) : notice).ToArray();

    private static IReadOnlyList<NotificationPopupDetails> CreatePopupDetails(
        IReadOnlyList<UserNotification> notices, IReadOnlyDictionary<Guid, NotificationProjectLabel> projects,
        IReadOnlyDictionary<Guid, string> returnComments)
    {
        var projectCodes = projects.ToDictionary(entry => entry.Key, entry => entry.Value.Code);
        var details = NotificationPopupDetails.ForInbox(notices, projectCodes, returnComments);
        if (projects.Count == 0) return details;

        var byId = notices.ToLookup(notice => notice.Id);
        return details.Select(detail =>
        {
            var notice = byId[detail.NotificationId].FirstOrDefault();
            if (notice?.ProjectId is not Guid id || !projects.TryGetValue(id, out var project)
                || string.IsNullOrWhiteSpace(project.Display)) return detail;

            var field = new NotificationPopupField("项目", project.Display);
            var fields = detail.Fields.Any(value => value.Label == field.Label)
                ? detail.Fields.Select(value => value.Label == field.Label ? field : value).ToArray()
                : [.. detail.Fields, field];
            return detail with { Fields = fields, Requirement = detail.Requirement ?? notice.Content.Trim() };
        }).ToArray();
    }

    private sealed record NotificationProjectLabel(string Code, string Name)
    {
        private const string Separator = " · ";

        public static NotificationProjectLabel FromProject(Project project) =>
            new(project.Code.Trim(), project.Name?.Trim() ?? "");

        public string Display => string.IsNullOrWhiteSpace(Name) || string.Equals(Code, Name, StringComparison.OrdinalIgnoreCase)
            ? Code : string.IsNullOrWhiteSpace(Code) ? Name : Code + Separator + Name;

        public UserNotification FormatInboxNotice(UserNotification notice)
        {
            var display = Display;
            if (display == Code || notice.Content.Contains(display, StringComparison.OrdinalIgnoreCase)) return notice;
            var content = notice.Content.StartsWith(Code + Separator, StringComparison.OrdinalIgnoreCase)
                ? display + notice.Content[Code.Length..]
                : string.IsNullOrWhiteSpace(notice.Content) ? display : $"项目：{display}\n{notice.Content}";
            return notice with { Content = content };
        }
    }

    private async Task<IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot>> ReadProjectGrantsAsync(
        CurrentTenant tenant, IEnumerable<UserNotification> notifications, CancellationToken ct)
    {
        var ids = notifications.Select(notice => notice.ProjectId).OfType<Guid>().Distinct().ToArray();
        if (ids.Length == 0) return NoProjectGrants;
        var resources = (await repository.FindProjectsAsync(ids, ct))
            .Where(project => project.OrganizationId == tenant.CompanyId).ToArray();
        return await AuthorizationPolicy.ReadProjectGrantsAsync(repository,
            resources.Select(project => project.Id).ToArray(), resources, tenant.Username, ct);
    }

    private async Task<IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot>> ReadDisplayGrantsAsync(CurrentTenant? tenant,
        IReadOnlyList<UserNotification> notifications, CancellationToken ct)
    {
        if (tenant is null) return NoProjectGrants;
        try
        {
            return await ReadProjectGrantsAsync(tenant, notifications, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is (DbException or DataException or JsonException))
        {
            logger.LogWarning(error, "读取消息提醒关联项目失败，公司 {CompanyId}", tenant.CompanyId);
            return NoProjectGrants;
        }
    }
}

public static class NotificationReminderEndpoints
{
    public static void MapNotificationReminderSettings(this WebApplication app)
    {
        var api = app.MapGroup("/api/notification-reminders/popup").RequireAuthorization();
        api.MapGet("", async (NotificationReminderService service, CancellationToken ct) =>
            Results.Ok(await service.ReadPopupSettingsAsync(Tenant(), ct)));
        api.MapPut("/personal", async (SaveNotificationReminderSettings input, NotificationReminderService service, CancellationToken ct) =>
            Results.Ok(await service.SavePopupSettingsAsync(Tenant(), input, companyDefault: false, ct)));
        api.MapPut("/company", async (SaveNotificationReminderSettings input, NotificationReminderService service, CancellationToken ct) =>
            Results.Ok(await service.SavePopupSettingsAsync(Tenant(), input, companyDefault: true, ct)));
        api.MapPost("/{id:guid}/dismiss", async (Guid id, NotificationReminderService service, CancellationToken ct) =>
        {
            await service.DismissPopupAsync(Tenant(), id, ct);
            return Results.NoContent();
        });
    }

    private static CurrentTenant Tenant() =>
        TenantContext.Current ?? throw new UnauthorizedAccessException("请登录并选择所属公司。");
}
