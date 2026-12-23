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
        Assert.Equal(defaultTypes, (await employee.GetFromJsonAsync<NotificationReminderSettings>(Settings))!.Company.Rule!.MessageTypes);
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
        Assert.Equal(2, inherited.Notifications.Count);
        Assert.DoesNotContain(inherited.Notifications, message => message.Id == addressedElsewhere.Id);
        Assert.Equal(2, (await employee.GetFromJsonAsync<UserNotification[]>(Inbox))!.Length);

        var personalChange = new SaveNotificationReminderSettings(primary, 0, new(false, ["system"]));
        (await employee.PutAsJsonAsync(Settings + "/personal", personalChange)).EnsureSuccessStatusCode();
        Assert.Empty((await ReadInbox()).PopupNotificationIds);
        Assert.Equal(2, (await ReadInbox()).Notifications.Count);
        Assert.True((await admin.GetFromJsonAsync<NotificationReminderSettings>(Settings))!.Company.Rule!.Enabled);
        Assert.Null((await admin.GetFromJsonAsync<NotificationReminderSettings>(Settings))!.Personal.Rule);

        (await employee.PutAsJsonAsync(Settings + "/personal", personalChange with { ExpectedRowVersion = 1, Rule = null }))
            .EnsureSuccessStatusCode();
        Assert.Equal(own.Id, Assert.Single((await ReadInbox()).PopupNotificationIds));
    }
}
