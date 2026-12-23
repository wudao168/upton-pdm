using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class StockAlertNotificationApiTests
{
    [Fact]
    public async Task GroupsUseBusinessDateAndKeepEarlierImportantMessagesAndNewArrivals()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        const string inbox = "/api/notifications/mine?take=200&includePopups=true&groupStockAlerts=true";
        const string details = "/api/notifications/stock-alerts/2026-01-05";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(details)).StatusCode);
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var otherCompany = directory.Organizations.First(item => item.Id != company).Id;
        const string actor = "stock-alert-reader";
        const string password = "StockGroupTest1";
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "库存提醒验收", passwords.Hash(password), UserRole.Engineer, true, CompanyId: company), default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [], "admin", default);
        await ApiTestAuthorization.GrantRoleAsync(repository, nameof(UserRole.Engineer), AuthorizationActions.BusinessNotifications);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = actor, password, clientType = "web", clientInstanceId = actor });
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await login.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());

        var midnight = new DateTimeOffset(2026, 1, 5, 0, 0, 0, TimeSpan.FromHours(8));
        UserNotification Stock(string code, DateTimeOffset at, Guid scope) => new(Guid.NewGuid(), actor, StockAlertNotifications.Category,
            "常备件低于安全库存", $"{code} · 物料：现存量2，安全库存量5，缺口3。", null, null,
            StockAlertNotifications.CompanyPrefix(scope) + Guid.NewGuid().ToString("N"), at, null);
        var earlierDay = Stock("OLD", midnight.AddSeconds(-1), company);
        var foreign = Stock("FOREIGN", midnight, otherCompany);
        var important = new UserNotification(Guid.NewGuid(), actor, "System", "独立系统告警", "原始提示", null, null, "critical-test", midnight.AddMinutes(-2), null);
        var dayNotices = Enumerable.Range(0, 205).Select(index => Stock($"M{index:D3}", midnight.AddSeconds(index), company)).ToArray();
        var repeated = Stock("M001", midnight.AddMinutes(10), company);
        await repository.CreateUserNotificationsAsync([earlierDay, foreign, important, repeated, ..dayNotices], default);

        var result = (await client.GetFromJsonAsync<NotificationInboxWithPopups>(inbox))!;
        Assert.Contains(result.Notifications, item => item.Id == important.Id);
        Assert.DoesNotContain(result.Notifications, item => item.Id == foreign.Id);
        Assert.Equal(2, result.StockAlertGroups!.Count);
        var group = result.StockAlertGroups.First();
        Assert.Equal(new DateOnly(2026, 1, 5), group.Day);
        Assert.Equal(205, group.MaterialCount);
        Assert.Equal(205, group.UnreadCount);
        var mobile = (await client.GetFromJsonAsync<NotificationInboxWithPopups>(inbox.Replace("includePopups=true", "includePopups=false")))!;
        Assert.Equal(group, mobile.StockAlertGroups!.First());
        Assert.DoesNotContain(mobile.Notifications, StockAlertNotifications.IsStockAlert);
        Assert.Contains(mobile.Notifications, item => item.Id == important.Id);
        var original = (await client.GetFromJsonAsync<UserNotification[]>(details))!;
        Assert.Equal(206, original.Length);
        Assert.All(original, item => Assert.Null(item.ReadAt));
        Assert.Equal(repeated.Id, original[0].Id);

        async Task<UserNotification[]> Mark(DateTimeOffset through, string? material = null)
        {
            using var response = await client.PostAsJsonAsync(details + "/read", new StockAlertReadRequest(through, material));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<UserNotification[]>())!;
        }
        Assert.Equal(2, (await Mark(group.LatestAt, "M001")).Count(item => item.ReadAt.HasValue));
        var newAlert = Stock("M001", midnight.AddMinutes(12), company);
        await repository.CreateUserNotificationsAsync([newAlert], default);
        Assert.Equal(newAlert.Id, Assert.Single(await Mark(group.LatestAt), item => item.ReadAt is null).Id);
        Assert.DoesNotContain(await Mark(newAlert.CreatedAt), item => item.ReadAt is null);
        var after = (await client.GetFromJsonAsync<NotificationInboxWithPopups>(inbox))!;
        Assert.Equal(0, after.StockAlertGroups!.Single(item => item.Day == group.Day).UnreadCount);
        Assert.Equal(1, after.StockAlertGroups!.Single(item => item.Day != group.Day).UnreadCount);
        Assert.Null(after.Notifications.Single(item => item.Id == important.Id).ReadAt);
        Assert.Null((await repository.ListStockAlertsForDayAsync(actor, otherCompany, group.Day, default)).Single().ReadAt);

        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", otherCompany.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(details)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Select(t => t.RoleCode != "Engineer" ? t
            : t with { Grants = t.Grants.Where(grant => grant.Permission != AuthorizationActions.BusinessNotifications).ToArray() }).ToArray() }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(details)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(details + "/read", new StockAlertReadRequest(group.LatestAt))).StatusCode);
    }
}
