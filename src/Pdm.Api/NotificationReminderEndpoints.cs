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
    ProjectWorkGate workGate, TimeProvider clock, ILogger<NotificationReminderService> logger)
{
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
        if (tenant is null || !visibleNotifications.Any(NotificationReminderRules.IsPopupCandidate))
            return new(visibleNotifications, [], []);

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
            return new(visibleNotifications, [], []);
        }

        selected = await FilterBomPublicationPopupsAsync(tenant, selected, null, ct);
        var codes = await ReadHandoffProjectCodesAsync(tenant, selected, ct);
        return new(visibleNotifications, selected.Select(notice => notice.Id).ToArray(),
            NotificationPopupDetails.ForInbox(selected, codes, returnComments));
    }

    public async Task<NotificationInboxWithPopups> PersistentPopupInboxAsync(CurrentTenant? tenant,
        IReadOnlyList<UserNotification> inbox, IReadOnlyList<UserNotification> materialReminders,
        IReadOnlyDictionary<Guid, string> returnComments, CancellationToken ct)
    {
        if (tenant is null) return new(inbox, []) { ActivePopupNotifications = [] };
        var now = clock.GetUtcNow();
        var (started, open) = await popupState.ReadAsync(tenant, now, ct);
        var (company, personal) = await store.ReadAsync(tenant.CompanyId, NotificationReminderRules.PopupChannel, tenant.UserId, ct);
        var rule = personal.Rule ?? company.Rule ?? NotificationReminderRules.DefaultPopup;
        if (open.Length == 0 && (!rule.Enabled || rule.MessageTypes.Count == 0))
            return new(inbox, []) { ActivePopupNotifications = [] };

        var openIds = open.Select(popup => popup.Id).ToHashSet();
        var candidates = await repository.ListUserNotificationsAsync(tenant.Username, 200, ct,
            popups: new(tenant.CompanyId, tenant.UserId, started, openIds));
        var materialIds = materialReminders.Select(notice => notice.Id).ToHashSet();
        var known = candidates.Concat(materialReminders).ToDictionary(notice => notice.Id);
        var newNotices = await workGate.ExcludeStoppedNoticesAsync(NotificationReminderRules.PopupNotifications(
            known.Values.Where(notice => !openIds.Contains(notice.Id)).ToArray(), rule), ct);
        var mayReceiveBusiness = tenant.HasPermission(AuthorizationActions.BusinessNotifications);
        // Calculated reminders can disappear from the current work list. Keep a minimal card for their
        // authorized project, while rendering current details only from the permission-filtered source.
        var restored = open.Where(popup => popup.SyntheticProjectId.HasValue && !known.ContainsKey(popup.Id)
                && mayReceiveBusiness)
            .Select(popup => new UserNotification(popup.Id, tenant.Username, UnreleasedMaterials.Category,
                "未发布物料提醒", "原提醒已更新，请查看项目当前的待发布物料。", popup.SyntheticProjectId, null, "",
                popup.OpenedAt, null)).ToArray();
        var visible = known.Values.Where(notice => openIds.Contains(notice.Id)).Concat(restored).Concat(newNotices).ToArray();
        var projectIds = visible.Select(notice => notice.ProjectId).OfType<Guid>().Distinct().ToArray();
        var projects = projectIds.Length == 0 ? [] : (await repository.FindProjectsAsync(projectIds, ct))
            .Where(project => project.OrganizationId == tenant.CompanyId).ToArray();
        var grants = projects.Length == 0 ? null : await AuthorizationPolicy.ReadProjectGrantsAsync(repository,
            projects.Select(project => project.Id).ToArray(), projects, tenant.Username, ct);
        bool CanView(UserNotification notice)
        {
            if (notice.ProjectId is not Guid projectId)
                return notice.ReleasePackageId is null && !ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(notice.Category);
            var grant = grants?.GetValueOrDefault(projectId);
            return grant?.Allows(PermissionCodes.ProjectContentView) == true
                && (!ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(notice.Category)
                    || grant.Allows("release.view") && grant.Allows("project.tab.documents.view"));
        }
        var allowed = await FilterBomPublicationPopupsAsync(tenant, visible.Where(CanView).ToArray(), grants, ct);
        var admitted = await popupState.AdmitAsync(tenant, allowed.Where(notice => !openIds.Contains(notice.Id))
            .Select(notice => new OpenNotificationPopup(notice.Id, now, materialIds.Contains(notice.Id) ? notice.ProjectId : null))
            .ToArray(), ct);
        var active = allowed.Where(notice => openIds.Contains(notice.Id) || admitted.Contains(notice.Id))
            .OrderByDescending(notice => notice.CreatedAt).ThenByDescending(notice => notice.Id).ToArray();
        var codes = projects.Where(project => grants?.GetValueOrDefault(project.Id)?.Allows(PermissionCodes.ProjectContentView) == true)
            .ToDictionary(project => project.Id, project => project.Code);
        return new(inbox, active.Select(notice => notice.Id).ToArray(), NotificationPopupDetails.ForInbox(active, codes, returnComments))
        {
            ActivePopupNotifications = active
        };
    }

    public Task DismissPopupAsync(CurrentTenant tenant, Guid id, CancellationToken ct) =>
        popupState.DismissAsync(tenant, id, clock.GetUtcNow(), ct);

    private async Task<IReadOnlyList<UserNotification>> FilterBomPublicationPopupsAsync(CurrentTenant tenant,
        IReadOnlyList<UserNotification> notices, IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot>? grants, CancellationToken ct)
    {
        var publications = notices.Where(NotificationReminderRules.IsReleasePublication).ToArray();
        if (publications.Length == 0) return notices;

        var allowed = new HashSet<Guid>();
        if (tenant.HasPermission(AuthorizationActions.BusinessNotifications))
        {
            if (grants is null)
            {
                var ids = publications.Select(notice => notice.ProjectId!.Value).Distinct().ToArray();
                var projects = (await repository.FindProjectsAsync(ids, ct)).Where(project => project.OrganizationId == tenant.CompanyId).ToArray();
                grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, projects.Select(project => project.Id).ToArray(), projects, tenant.Username, ct);
            }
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

    private async Task<Dictionary<Guid, string>> ReadHandoffProjectCodesAsync(CurrentTenant tenant,
        IReadOnlyList<UserNotification> notifications, CancellationToken ct)
    {
        var projects = notifications.Where(notice => notice.Category == "EditLockHandoff")
            .Select(notice => notice.ProjectId).OfType<Guid>().Distinct().ToArray();
        if (projects.Length == 0) return [];

        try
        {
            var resources = (await repository.FindProjectsAsync(projects, ct))
                .Where(project => project.OrganizationId == tenant.CompanyId).ToArray();
            if (resources.Length == 0) return [];
            var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, resources.Select(project => project.Id).ToArray(),
                resources, tenant.Username, ct);
            return resources.Where(project => grants.GetValueOrDefault(project.Id)?.Allows(PermissionCodes.ProjectContentView) == true)
                .ToDictionary(project => project.Id, project => project.Code);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is (DbException or DataException or JsonException))
        {
            logger.LogWarning(error, "读取消息提醒关联项目失败，公司 {CompanyId}", tenant.CompanyId);
            return [];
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
