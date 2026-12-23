using System.Data;
using System.Data.Common;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed record SaveNotificationReminderSettings(Guid CompanyId, long ExpectedRowVersion, NotificationReminderRule? Rule);

public sealed class NotificationReminderService(
    NotificationReminderSettingsStore store, IPdmRepository repository, TimeProvider clock, ILogger<NotificationReminderService> logger)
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

        var codes = await ReadHandoffProjectCodesAsync(tenant, selected, ct);
        return new(visibleNotifications, selected.Select(notice => notice.Id).ToArray(),
            NotificationPopupDetails.ForInbox(selected, codes, returnComments));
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
    }

    private static CurrentTenant Tenant() =>
        TenantContext.Current ?? throw new UnauthorizedAccessException("请登录并选择所属公司。");
}
