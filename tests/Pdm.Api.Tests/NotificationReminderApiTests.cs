using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class NotificationReminderApiTests
{
    private const string Settings = "/api/notification-reminders/popup";
    private const string Inbox = "/api/notifications/mine?take=200";

    [Fact]
    public async Task PersistentPopupsSurviveReadingAndInboxLimitsUntilTheRecipientClosesThem()
    {
        await using var factory = new PdmApiFactory();
        using var employee = factory.CreateClient();
        using var secondSession = factory.CreateClient();
        using var colleague = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        const string username = "popup-owner";
        const string other = "popup-colleague";
        const string password = "PopupFixture1";
        foreach (var account in new[] { username, other })
            await repository.CreateUserAsync(new(Guid.NewGuid(), account, "提醒验收人员", passwords.Hash(password),
                UserRole.Engineer, true, CompanyId: company), default);
        async Task SignIn(HttpClient client, string account)
        {
            using var login = await client.PostAsJsonAsync("/api/auth/login", new
            {
                username = account, password, clientType = "web", clientInstanceId = Guid.NewGuid().ToString("N")
            });
            login.EnsureSuccessStatusCode();
            client.DefaultRequestHeaders.Authorization = new("Bearer", (await login.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
        }
        await SignIn(employee, username);
        await SignIn(colleague, other);
        (await employee.PutAsJsonAsync(Settings + "/personal", new SaveNotificationReminderSettings(company, 0, new(true, ["system"])))).EnsureSuccessStatusCode();
        UserNotification Notice(string recipient, DateTimeOffset createdAt)
        {
            var id = Guid.NewGuid();
            return new(id, recipient, "System", "常驻提醒验收", "验收内容", null, null, id.ToString("N"), createdAt, null);
        }
        var old = Notice(username, DateTimeOffset.UtcNow.AddDays(-1));
        await repository.CreateUserNotificationsAsync([old], default);
        const string url = "/api/notifications/mine?take=1&includePopups=true&persistentPopups=true";
        async Task<NotificationInboxWithPopups> Read(HttpClient client) => (await client.GetFromJsonAsync<NotificationInboxWithPopups>(url))!;
        Assert.Empty((await Read(employee)).ActivePopupNotifications!);
        var message = Notice(username, DateTimeOffset.UtcNow);
        var concurrent = Notice(username, DateTimeOffset.UtcNow);
        await repository.CreateUserNotificationsAsync([message, concurrent], default);
        var reads = await Task.WhenAll(Read(employee), Read(employee));
        Assert.All(reads, result => Assert.Equal(2, result.ActivePopupNotifications!.Count));
        (await employee.PostAsync($"/api/notifications/{message.Id}/read", null)).EnsureSuccessStatusCode();
        await repository.ResolveUserNotificationAsync(message.Id, username, DateTimeOffset.UtcNow, default);
        (await colleague.PostAsync($"{Settings}/{message.Id}/dismiss", null)).EnsureSuccessStatusCode();
        await SignIn(secondSession, username);
        var restored = await Read(secondSession);
        Assert.Single(restored.Notifications);
        Assert.Equal(2, restored.ActivePopupNotifications!.Count);
        Assert.NotNull(Assert.Single(restored.ActivePopupNotifications, row => row.Id == message.Id).ReadAt);
        Assert.NotNull(Assert.Single(restored.ActivePopupNotifications, row => row.Id == message.Id).ResolvedAt);
        var dismiss = $"{Settings}/{message.Id}/dismiss";
        foreach (var response in await Task.WhenAll(secondSession.PostAsync(dismiss, null), secondSession.PostAsync(dismiss, null)))
            response.EnsureSuccessStatusCode();
        Assert.Equal(concurrent.Id, Assert.Single((await Read(employee)).ActivePopupNotifications!).Id);
        Assert.Contains(await employee.GetFromJsonAsync<UserNotification[]>(Inbox) ?? [], row => row.Id == message.Id);
        (await employee.PostAsync("/api/notifications/read-all", null)).EnsureSuccessStatusCode();
        Assert.NotNull(Assert.Single((await Read(secondSession)).ActivePopupNotifications!).ReadAt);
    }

    [Fact]
    public async Task CompanyDefaultsAndPersonalSettingsFilterExistingInboxWithoutExpandingRecipients()
    {
        await using var factory = new PdmApiFactory();
        using var admin = factory.CreateClient();
        using var employee = factory.CreateClient();
        using var otherCompany = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync(Settings)).StatusCode);

        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetOrganizationDirectoryAsync(default)).Organizations;
        var primary = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var secondary = companies.First(company => company.Id != primary).Id;
        var passwordService = factory.Services.GetRequiredService<IPasswordService>();
        const string password = "ReminderFixture1";

        async Task SignIn(HttpClient client, string username, UserRole role, Guid companyId)
        {
            await repository.CreateUserAsync(new(Guid.NewGuid(), username, "消息设置验收",
                passwordService.Hash(password), role, true, CompanyId: companyId), default);
            using var response = await client.PostAsJsonAsync("/api/auth/login", new
            {
                username, password, clientType = "web", clientInstanceId = Guid.NewGuid().ToString("N")
            });
            response.EnsureSuccessStatusCode();
            client.DefaultRequestHeaders.Authorization = new("Bearer", (await response.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
        }

        await SignIn(admin, "reminder-admin", UserRole.Administrator, primary);
        await SignIn(employee, "reminder-reader", UserRole.Engineer, primary);
        await SignIn(otherCompany, "reminder-other", UserRole.Administrator, secondary);

        var defaultTypes = NotificationReminderRules.DefaultPopup.MessageTypes;
        var initial = (await employee.GetFromJsonAsync<NotificationReminderSettings>(Settings))!;
        Assert.Equal(defaultTypes, initial.Company.Rule!.MessageTypes);
        Assert.Equal(8, initial.MessageTypes.Select(type => type.Group).Distinct().Count());
        Assert.False(Assert.Single(initial.MessageTypes, type => type.Code == "project-deadline").CanPopup);
        Assert.True(Assert.Single(initial.MessageTypes, type => type.Code == "system").CanPopup);
        await ApiTestAuthorization.GrantRoleAsync(repository, nameof(UserRole.Engineer),
            AuthorizationActions.BusinessNotifications, PermissionCodes.StorageSettingsManage);
        var companyChange = new SaveNotificationReminderSettings(primary, 0, new(true, ["system"]));
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.PutAsJsonAsync(Settings + "/company", companyChange)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await otherCompany.PutAsJsonAsync(Settings + "/company", companyChange)).StatusCode);
        var invalid = companyChange with { Rule = new(true, ["unknown"]) };
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Settings + "/company", invalid)).StatusCode);
        (await admin.PutAsJsonAsync(Settings + "/company", companyChange)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync(Settings + "/company", companyChange)).StatusCode);
        Assert.Equal(defaultTypes, (await otherCompany.GetFromJsonAsync<NotificationReminderSettings>(Settings))!.Company.Rule!.MessageTypes);

        var now = DateTimeOffset.UtcNow;
        UserNotification Notice(string recipient, DateTimeOffset? readAt = null) =>
            new(Guid.NewGuid(), recipient, "System", "系统验收通知", "设置验收", null, null, Guid.NewGuid().ToString("N"), now, readAt);
        var own = Notice("reminder-reader");
        var alreadyRead = Notice("reminder-reader", now);
        var addressedElsewhere = Notice("reminder-admin");
        await repository.CreateUserNotificationsAsync([own, alreadyRead, addressedElsewhere], default);

        async Task<NotificationInboxWithPopups> ReadInbox() =>
            (await employee.GetFromJsonAsync<NotificationInboxWithPopups>(Inbox + "&includePopups=true"))!;

        var inherited = await ReadInbox();
        Assert.Equal(own.Id, Assert.Single(inherited.PopupNotificationIds));
        var popup = Assert.Single(inherited.PopupDetails!);
        Assert.Equal(own.Id, popup.NotificationId);
        Assert.Null(popup.Requirement);
        Assert.Equal(own.Content, Assert.Single(inherited.Notifications, notice => notice.Id == own.Id).Content);
        Assert.Equal(2, inherited.Notifications.Count);
        Assert.DoesNotContain(inherited.Notifications, message => message.Id == addressedElsewhere.Id);
        Assert.Equal(2, (await employee.GetFromJsonAsync<UserNotification[]>(Inbox))!.Length);

        var host = own with { Id = Guid.NewGuid(), Category = "PreviewHostAlert", SourceKey = $"preview-host:{primary:N}:local" };
        var foreignHost = host with { Id = Guid.NewGuid(), SourceKey = $"preview-host:{secondary:N}:external" };
        var historicalHours = own with { Id = Guid.NewGuid(), Category = "work-hours", SourceKey = $"work-hours:{primary:N}:old", CreatedAt = now.AddDays(-2) };
        await repository.CreateUserNotificationsAsync([host, foreignHost, historicalHours], default);
        var systemPopups = (await ReadInbox()).PopupNotificationIds;
        Assert.Contains(host.Id, systemPopups);
        Assert.DoesNotContain(foreignHost.Id, systemPopups);
        Assert.DoesNotContain(historicalHours.Id, systemPopups);

        var personalChange = new SaveNotificationReminderSettings(primary, 0, new(false, ["system"]));
        (await employee.PutAsJsonAsync(Settings + "/personal", personalChange)).EnsureSuccessStatusCode();
        var muted = await ReadInbox();
        Assert.Empty(muted.PopupNotificationIds);
        Assert.Empty(muted.PopupDetails!);
        Assert.Contains(muted.Notifications, notice => notice.Id == host.Id);
        Assert.DoesNotContain(muted.Notifications, notice => notice.Id == foreignHost.Id);
        Assert.True((await admin.GetFromJsonAsync<NotificationReminderSettings>(Settings))!.Company.Rule!.Enabled);
        Assert.Null((await admin.GetFromJsonAsync<NotificationReminderSettings>(Settings))!.Personal.Rule);

        var optIn = new SaveNotificationReminderSettings(primary, 1, new(true, ["work-hours"]));
        (await employee.PutAsJsonAsync(Settings + "/personal", optIn)).EnsureSuccessStatusCode();
        var hours = historicalHours with { Id = Guid.NewGuid(), SourceKey = $"work-hours:{primary:N}:new", CreatedAt = DateTimeOffset.UtcNow.AddSeconds(1) };
        await repository.CreateUserNotificationsAsync([hours], default);
        var optedIn = await ReadInbox();
        Assert.Equal(hours.Id, Assert.Single(optedIn.PopupNotificationIds));
        Assert.Contains(optedIn.Notifications, notice => notice.Id == historicalHours.Id);
        (await employee.PutAsJsonAsync(Settings + "/personal", personalChange with { ExpectedRowVersion = 2, Rule = null }))
            .EnsureSuccessStatusCode();
        Assert.Equal(new[] { own.Id, host.Id }.Order(), (await ReadInbox()).PopupNotificationIds.Order());

        var persistentUrl = Inbox + "&includePopups=true&persistentPopups=true";
        var started = (await employee.GetFromJsonAsync<NotificationInboxWithPopups>(persistentUrl))!;
        Assert.DoesNotContain(started.ActivePopupNotifications!, notice => notice.Id == host.Id);
        var nextHost = host with { Id = Guid.NewGuid(), SourceKey = $"preview-host:{primary:N}:second", CreatedAt = DateTimeOffset.UtcNow };
        await repository.CreateUserNotificationsAsync([nextHost], default);
        var active = (await employee.GetFromJsonAsync<NotificationInboxWithPopups>(persistentUrl))!;
        Assert.Equal(nextHost.Id, Assert.Single(active.ActivePopupNotifications!).Id);

        var preference = (await employee.GetFromJsonAsync<NotificationReminderSettings>(Settings))!.Personal;
        (await employee.PutAsJsonAsync(Settings + "/personal", personalChange with { ExpectedRowVersion = preference.RowVersion }))
            .EnsureSuccessStatusCode();
        var mutedWhileOpen = (await employee.GetFromJsonAsync<NotificationInboxWithPopups>(persistentUrl))!;
        Assert.Empty(mutedWhileOpen.ActivePopupNotifications!);
        Assert.Contains(mutedWhileOpen.Notifications, notice => notice.Id == nextHost.Id);

        var mutedVersion = (await employee.GetFromJsonAsync<NotificationReminderSettings>(Settings))!.Personal.RowVersion;
        (await employee.PutAsJsonAsync(Settings + "/personal", personalChange with { ExpectedRowVersion = mutedVersion, Rule = null }))
            .EnsureSuccessStatusCode();
        await repository.ResolveUserNotificationsAsync([nextHost.SourceKey], DateTimeOffset.UtcNow, default);
        var recovered = (await employee.GetFromJsonAsync<NotificationInboxWithPopups>(persistentUrl))!;
        Assert.Empty(recovered.ActivePopupNotifications!);
        Assert.NotNull(Assert.Single(recovered.Notifications, notice => notice.Id == nextHost.Id).ResolvedAt);
    }

    [Fact]
    public async Task HandoffProjectRowsFollowCurrentProjectGrantsAndCompany()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var primary = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var secondary = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(company => company.Id != primary).Id;
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        const string username = "handoff-fixture";
        const string password = "ReminderFixture2";
        await repository.CreateUserAsync(new(Guid.NewGuid(), username, "交接验收人员", passwords.Hash(password),
            UserRole.Engineer, true, CompanyId: primary), default);
        await ApiTestAuthorization.GrantRoleAsync(repository, nameof(UserRole.Engineer), PermissionCodes.ProjectContentView,
            AuthorizationActions.BusinessNotifications);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new("POPUP-LOCAL", "交接验收", "admin", "", ""), "admin", default);
        const string otherUser = "handoff-other-company";
        await repository.CreateUserAsync(new(Guid.NewGuid(), otherUser, "其他公司验收人员", passwords.Hash(password),
            UserRole.Engineer, true, CompanyId: secondary), default);
        var external = await ApiTestAuthorization.CreateProjectAsync(repository, new("POPUP-EXTERNAL", "交接验收", otherUser, "", ""), otherUser, default);

        var now = DateTimeOffset.UtcNow;
        UserNotification Notice(string category, string content, Guid? projectId, DateTimeOffset at) =>
            new(Guid.NewGuid(), username, category, "提醒验收", content, projectId, null, Guid.NewGuid().ToString("N"), at, null);
        var handoff = Notice("EditLockHandoff", "张三已将A.SLDPRT存档并交接给您，请在5分钟内从PLM获取最新版本并编辑。", project.Id, now);
        var otherHandoff = handoff with { Id = Guid.NewGuid(), SourceKey = Guid.NewGuid().ToString("N"), ProjectId = external.Id };
        var approval = Notice("ReleaseApprovalPending", "POPUP-LOCAL · REL-1 待您审批，请查看发布包并处理。", project.Id, now.AddSeconds(-1));
        await repository.CreateUserNotificationsAsync([approval, handoff, otherHandoff], default);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username, password, clientType = "web", clientInstanceId = "handoff-fixture" });
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await login.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);

        async Task<IReadOnlyList<NotificationPopupDetails>> Popups() =>
            (await client.GetFromJsonAsync<NotificationInboxWithPopups>(Inbox + "&includePopups=true"))!.PopupDetails!;

        var allowed = await Popups();
        var own = Assert.Single(allowed, item => item.NotificationId == handoff.Id);
        Assert.Contains(new NotificationPopupField("项目", $"{project.Code} · {project.Name}"), own.Fields);
        // 常规审批自统一待办后在待审批中办理，交接提醒仍需弹出。
        Assert.DoesNotContain(allowed, popup => popup.NotificationId == approval.Id);
        Assert.All(allowed, popup => Assert.True(popup.Important));
        Assert.DoesNotContain(allowed.SelectMany(item => item.Fields), field => field.Value.Contains(external.Code, StringComparison.Ordinal));

        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var projectPermissions = RolePermissionCatalog.Permissions.Where(permission => permission.Scope == "project")
            .Select(permission => permission.Code).ToHashSet();
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(role => role.RoleCode == nameof(UserRole.Engineer)
                ? role with { Grants = role.Grants.Where(grant => !projectPermissions.Contains(grant.Permission)).ToArray() }
                : role).ToArray()
        }, settings.Revision, default);
        Assert.False(await AuthorizationPolicy.CanAsync(repository, project.Id, username, PermissionCodes.ProjectContentView, default));
        var revoked = Assert.Single(await Popups(), item => item.NotificationId == handoff.Id);
        Assert.DoesNotContain(revoked.Fields, field => field.Label == "项目");
        Assert.Contains(new NotificationPopupField("图档", "A.SLDPRT"), revoked.Fields);
        var inboxAfterRevocation = (await client.GetFromJsonAsync<UserNotification[]>(Inbox))!;
        Assert.Equal(handoff.Content, Assert.Single(inboxAfterRevocation, item => item.Id == handoff.Id).Content);
    }
}
