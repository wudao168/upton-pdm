using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class BomPublicationReminderApiTests
{
    [Fact]
    public async Task PublishedBomReachesOptedInRecipientThroughTheActualReleaseWorkflow()
    {
        await using var factory = new PdmApiFactory();
        using var recipient = factory.CreateClient();
        using var submitter = factory.CreateClient();
        using var reviewer = factory.CreateClient();
        var fixture = await BomPublicationReminderFixture.PrepareAsync(factory, recipient, submitter, reviewer);

        var initially = await fixture.ReadInboxAsync(recipient);
        Assert.Empty(initially.ActivePopupNotifications!);
        var package = await fixture.PublishAsync(submitter, reviewer);
        var disabled = await fixture.ReadInboxAsync(recipient);
        Assert.Contains(disabled.Notifications, row => row.ReleasePackageId == package.Id && NotificationReminderRules.IsReleasePublication(row));
        Assert.Empty(disabled.ActivePopupNotifications!);

        await fixture.EnableAsync(recipient);
        var inbox = await fixture.ReadInboxAsync(recipient);
        var popup = Assert.Single(inbox.ActivePopupNotifications!);
        Assert.Equal(package.Id, popup.ReleasePackageId);
        Assert.Equal("BOM已正式发布", popup.Title);
        var detail = Assert.Single(inbox.PopupDetails!);
        Assert.Equal("查看发布单", detail.ViewLabel);
        var project = $"{fixture.Project.Code} · {fixture.Project.Name}";
        Assert.Contains(new NotificationPopupField("项目", project), detail.Fields);
        Assert.StartsWith($"{project} · {package.Number}", Assert.Single(inbox.Notifications, row => row.Id == popup.Id).Content);
        Assert.Contains(detail.Fields, field => field.Label == "发布单" && field.Value == package.Number);
        (await recipient.PostAsync($"/api/notifications/{popup.Id}/read", null)).EnsureSuccessStatusCode();
        Assert.Equal(popup.Id, Assert.Single((await fixture.ReadInboxAsync(recipient)).ActivePopupNotifications!).Id);
        (await recipient.PostAsync($"/api/notification-reminders/popup/{popup.Id}/dismiss", null)).EnsureSuccessStatusCode();
        Assert.Empty((await fixture.ReadInboxAsync(recipient)).ActivePopupNotifications!);
    }
}

internal sealed record BomPublicationReminderFixture(IPdmRepository Repository, Guid CompanyId, Project Project, Guid ItemId)
{
    internal const string Receiver = "bom-popup-receiver";
    internal const string Sender = "bom-popup-sender";
    internal const string Reviewer = "bom-popup-reviewer";
    internal const string Password = "LocalBomPopupFixture29!";

    internal static async Task<BomPublicationReminderFixture> PrepareAsync(PdmApiFactory factory, HttpClient recipient, HttpClient submitter, HttpClient reviewer)
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        foreach (var user in new[] { Receiver, Sender, Reviewer })
            await repository.CreateUserAsync(new(Guid.NewGuid(), user, user == Receiver ? "BOM 验收接收人" : "BOM 流程验收人员",
                passwords.Hash(Password), user == Receiver ? UserRole.Engineer : UserRole.Administrator, true, CompanyId: company), default);
        await ApiTestAuthorization.GrantRoleAsync(repository, nameof(UserRole.Engineer), PermissionCodes.ProjectContentView,
            AuthorizationActions.BusinessNotifications, "release.view");
        await SignInAsync(recipient, Receiver);
        await SignInAsync(submitter, Sender);
        await SignInAsync(reviewer, Reviewer);

        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new("POPUP-BOM-TEST", "BOM 发布提醒验收", Sender, factory.VaultRoot, Path.Combine(factory.VaultRoot, "release")), Sender, default);
        project = await repository.SetMainProjectStaffingAsync(project.Id, new(Receiver, [], [Sender]), Sender, default);
        var sample = (await repository.GetBomAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"), BomKind.Standard, default)).First();
        var row = sample with { Id = Guid.NewGuid(), ProjectId = project.Id, SourceDocumentId = null, Source = "Manual", Quantity = 1 };
        await repository.ReplaceBomAsync(project.Id, BomKind.Standard, [row], default);

        var settings = await repository.GetSystemSettingsAsync(default);
        var standard = settings.ApprovalWorkflows.Standard! with
        {
            Layout = null,
            Steps = [new(ApprovalStage.MechanicalEngineer, "提交人自检", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.MechanicalSupervisor, "验收终审", ApprovalAssigneeSource.FixedUser, Reviewer)]
        };
        await repository.UpdateSystemSettingsAsync(settings with
        {
            ApprovalWorkflows = settings.ApprovalWorkflows with { Standard = standard }
        }, default);
        return new(repository, company, project, row.Id);
    }

    internal async Task<NotificationInboxWithPopups> ReadInboxAsync(HttpClient recipient) => (await recipient.GetFromJsonAsync<NotificationInboxWithPopups>(
        "/api/notifications/mine?take=1&includePopups=true&persistentPopups=true"))!;

    internal async Task EnableAsync(HttpClient recipient)
    {
        using var response = await recipient.PutAsJsonAsync("/api/notification-reminders/popup/personal",
            new SaveNotificationReminderSettings(CompanyId, 0, new(true, [NotificationReminderRules.BomPublication])));
        response.EnsureSuccessStatusCode();
    }

    internal async Task<ReleasePackage> PublishAsync(HttpClient submitter, HttpClient reviewer)
    {
        using var draft = await submitter.PostAsJsonAsync("/api/release-packages", new CreateReleasePackageRequest(Project.Id,
            Scope: ReleaseScope.StandardFormal, SelectedBomItemIds: [ItemId], DrawingRequiredOn: DateOnly.FromDateTime(DateTime.Today.AddDays(2))));
        Assert.True(draft.IsSuccessStatusCode, await draft.Content.ReadAsStringAsync());
        var package = (await draft.Content.ReadFromJsonAsync<ReleasePackage>())!;
        using var submitted = await submitter.PostAsync($"/api/release-packages/{package.Id}/submit", null);
        Assert.True(submitted.IsSuccessStatusCode, await submitted.Content.ReadAsStringAsync());
        package = (await submitted.Content.ReadFromJsonAsync<ReleasePackage>())!;
        var task = Assert.Single(package.ApprovalTasks, task => task.Decision is null);
        await ReleaseReviewTestClient.ViewAsync(reviewer, task.Id);
        using var decision = await reviewer.PostAsJsonAsync($"/api/approval-tasks/{task.Id}/decision", new ApprovalRequest(ApprovalDecision.Approved, "测试 BOM 明细核对通过"));
        Assert.True(decision.IsSuccessStatusCode, await decision.Content.ReadAsStringAsync());
        var timeout = DateTimeOffset.UtcNow.AddSeconds(25);
        while (DateTimeOffset.UtcNow < timeout)
        {
            package = (await Repository.FindReleasePackageAsync(package.Id, default))!;
            if (package.State == ReleasePackageState.Published && (await Repository.ListUserNotificationsAsync(Receiver, 20, default))
                .Any(row => row.ReleasePackageId == package.Id && NotificationReminderRules.IsReleasePublication(row))) return package;
            if (package.State == ReleasePackageState.PublishFailed) break;
            await Task.Delay(100);
        }
        var observed = await Repository.ListUserNotificationsAsync(Receiver, 20, default);
        throw new InvalidOperationException($"发布单 {package.Number} 状态 {package.State}，{package.PublishError} {package.PreviewError}，发布阶段 {ReleasePublishingProgress.Describe(package.Id)}，接收人消息 {string.Join(", ", observed.Select(row => row.SourceKey))}");
    }

    private static async Task SignInAsync(HttpClient client, string user)
    {
        using var signedIn = await client.PostAsJsonAsync("/api/auth/login", new { username = user, password = Password,
            clientType = "web", clientInstanceId = Guid.NewGuid().ToString("N") });
        signedIn.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await signedIn.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
    }
}
