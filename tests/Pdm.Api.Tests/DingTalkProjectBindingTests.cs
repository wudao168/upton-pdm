using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed partial class DingTalkConfigurationTests
{
    [Fact]
    public async Task ProjectCommandBindsOnlyItsProjectAndCannotBeReusedOrOverwriteAnotherBinding()
    {
        var callbackLog = new BindingCallbackLog();
        using var baseFactory = new PdmApiFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddHttpClient<DingTalkOplIntegration>().ConfigurePrimaryHttpMessageHandler(() => new BotHandler());
            services.AddSingleton<ILogger<DingTalkConfigurationService>>(callbackLog);
        }));
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindProjectAsync(RootId, default))!.OrganizationId!.Value;
        await repository.CreateUserAsync(new(Guid.NewGuid(), "command-admin", "项目管理员", "unused", UserRole.Administrator, true), default);
        await repository.SetUserCompanyScopeAsync("command-admin", company, false, [], "command-admin", default);
        await ApiTestAuthorization.GrantRoleAsync(repository, nameof(UserRole.Administrator), AuthorizationActions.ProjectDingTalkBindingManage);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("command-admin", "Administrator"));
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/settings/dingtalk", new { enabled = true, corpId = "test-corp", appKey = "test-key", appSecret = "private-app-secret", robotCode = "robot-test", publicUrl = "http://192.168.2.8:5173", expectedRowVersion = 0 })).StatusCode);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<DingTalkConfigurationService>();
        async Task<string> Command(Guid project) => (await (await client.PostAsync($"/api/projects/{project}/dingtalk/binding-command", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("command").GetString()!;
        static JsonElement Message(string command, string conversation = "cid-direct", string robot = "robot-test",
            string corp = "test-corp", string title = "目标项目群", object? conversationType = null) => JsonSerializer.SerializeToElement(new
        {
            conversationType = conversationType ?? "2", chatbotCorpId = corp, robotCode = robot, conversationId = conversation,
            conversationTitle = title, isInAtList = true, msgtype = "text", text = new { content = command }
        });
        static JsonElement RichMessage(params object[] segments) => JsonSerializer.SerializeToElement(new
        {
            conversationType = 2, chatbotCorpId = "test-corp", robotCode = "robot-test", conversationId = "cid-corrected",
            conversationTitle = "目标项目群", isInAtList = true, msgtype = "richText", content = new { richText = segments }
        });
        var oldCommand = await Command(RootId);
        var command = await Command(RootId);
        var unboundView = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{RootId}/dingtalk");
        Assert.Equal(command, unboundView.GetProperty("bindingCommand").GetString());
        Assert.Equal(JsonValueKind.String, unboundView.GetProperty("bindingCommandExpiresAt").ValueKind);
        Assert.StartsWith("绑定项目 ", command);
        Assert.DoesNotContain("@UPLM", command);
        Assert.NotEqual(oldCommand, command);
        var otherCompany = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.Id != company).Id;
        using var crossCompany = new HttpRequestMessage(HttpMethod.Get, $"/api/projects/{RootId}/dingtalk");
        crossCompany.Headers.Add("X-Company-Id", otherCompany.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(crossCompany)).StatusCode);
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message("日常群消息"), default));
        Assert.Empty(callbackLog.Entries);
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message("绑定项目"), default));
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message(command, title: ""), default));
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message(oldCommand), default));
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message(command, robot: "wrong-robot"), default));
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message(command, corp: "wrong-corp"), default));
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message(command, conversationType: 1), default));
        Assert.Null(await service.BindProjectGroupAsync(Guid.NewGuid(), "test-corp", "test-key", "robot-test", Message(command), default));
        var frame = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "CALLBACK", headers = new { topic = "/v1.0/im/bot/messages/get", messageId = "fake-callback-id" },
            data = Message("  " + command).GetRawText()
        });
        Guid? bound = null;
        using var ack = JsonDocument.Parse((await DingTalkStreamService.HandleFrameAsync(frame, async body =>
        {
            bound = await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", body, default);
        }, default))!);
        Assert.Equal(200, ack.RootElement.GetProperty("code").GetInt32());
        Assert.NotNull(bound);
        Assert.Null(TenantContext.Current);
        var rootView = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{RootId}/dingtalk");
        Assert.Equal(bound, rootView.GetProperty("groupId").GetGuid());
        Assert.Equal(JsonValueKind.Null, rootView.GetProperty("bindingCommand").ValueKind);
        Assert.Single(rootView.GetProperty("groups").EnumerateArray());
        Assert.Contains("直接绑定", rootView.GetProperty("bindingMessage").GetString());
        Assert.True((await scope.ServiceProvider.GetRequiredService<DingTalkOplIntegration>().PublishEntryAsync(bound.Value, default, company)).Sent);
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message(command, "cid-replay"), default));

        var second = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("DING-DIRECT-2", "另一个项目", "command-admin", "unused", "unused"), "command-admin", default);
        var secondCommand = await Command(second.Id);
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message(secondCommand), default));
        var secondView = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{second.Id}/dingtalk");
        Assert.Equal(JsonValueKind.Null, secondView.GetProperty("groupId").ValueKind);
        Assert.Empty(secondView.GetProperty("groups").EnumerateArray());
        Assert.Contains("其他主项目", secondView.GetProperty("bindingMessage").GetString());
        var rootCommand = await Command(RootId);
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message(rootCommand, "cid-other-group"), default));
        rootView = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{RootId}/dingtalk");
        Assert.Equal(bound, rootView.GetProperty("groupId").GetGuid());
        Assert.Contains("解除原绑定", rootView.GetProperty("bindingMessage").GetString());

        var cancelledCommand = await Command(RootId);
        var unbind = await client.PutAsJsonAsync($"/api/projects/{RootId}/dingtalk", new { groupId = (Guid?)null, expectedRowVersion = rootView.GetProperty("rowVersion").GetInt64() });
        Assert.Equal(HttpStatusCode.OK, unbind.StatusCode);
        var replacementCommand = (await unbind.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bindingCommand").GetString();
        Assert.StartsWith("绑定项目 ", replacementCommand);
        Assert.NotEqual(cancelledCommand, replacementCommand);
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test", Message(cancelledCommand, "cid-cancelled"), default));
        rootView = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{RootId}/dingtalk");
        Assert.Equal(JsonValueKind.Null, rootView.GetProperty("groupId").ValueKind);
        Assert.Empty(rootView.GetProperty("groups").EnumerateArray());
        Assert.Equal(replacementCommand, rootView.GetProperty("bindingCommand").GetString());
        command = await Command(RootId);
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test",
            RichMessage(new { text = command }, new { type = "picture", downloadCode = "fake-download" }), default));
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test",
            RichMessage(new { text = command, url = "https://example.test" }), default));
        Assert.NotNull(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test",
            RichMessage(new { text = "\u200B@UPLM\u2060\u00a0" }, new { type = "text", text = command }), default));
        Assert.Null(await service.BindProjectGroupAsync(company, "test-corp", "test-key", "robot-test",
            Message(command, "cid-replay-two", conversationType: 2), default));
        foreach (var outcome in new[] { "指令格式错误", "群信息缺失或格式错误", "群聊类型不匹配", "企业标识不匹配", "机器人标识不匹配",
            "未找到当前有效的绑定码", "绑定完成", "业务校验未通过" })
            Assert.Contains(callbackLog.Entries, entry => entry.Contains(outcome, StringComparison.Ordinal));
        Assert.DoesNotContain(callbackLog.Entries, entry => entry.Contains(command, StringComparison.Ordinal)
            || entry.Contains(oldCommand, StringComparison.Ordinal) || entry.Contains("cid-direct", StringComparison.Ordinal)
            || entry.Contains("目标项目群", StringComparison.Ordinal) || entry.Contains("wrong-corp", StringComparison.Ordinal)
            || entry.Contains("wrong-robot", StringComparison.Ordinal));
        await repository.CreateUserAsync(new(Guid.NewGuid(), "command-reader", "普通用户", "unused", UserRole.Engineer, true), default);
        await repository.SetUserCompanyScopeAsync("command-reader", company, false, [], "command-admin", default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("command-reader", "Engineer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/api/projects/{RootId}/dingtalk/binding-command", null)).StatusCode);
    }

    private sealed class BindingCallbackLog : ILogger<DingTalkConfigurationService>
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue(formatter(state, exception));
    }

    internal sealed class BindingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    [Fact]
    public async Task BindingCodesExpireInvalidatePreviousCodesAndAllowOnlyOneConsumer()
    {
        var clock = new BindingClock();
        var codes = new DingTalkProjectBindingCodes(clock);
        var tenant = new CurrentTenant(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "manager", "Engineer", false, new HashSet<string>());
        var prepared = codes.Prepare(RootId, "P700014", tenant.CompanyId, "app", "robot")!;
        Assert.Null(prepared.Issuer);
        Assert.Null(codes.Take(tenant.CompanyId, "P700014", prepared.Code));
        clock.Now = clock.Now.AddMinutes(3);
        var activated = codes.GetOrIssue(RootId, "P700014", tenant, "app", "robot")!;
        Assert.Equal(prepared.Code, activated.Code);
        Assert.Equal(clock.Now.AddMinutes(15), activated.ExpiresAt);
        Assert.Equal(tenant.UserId, activated.Issuer!.UserId);
        Assert.Equal(activated, codes.Take(tenant.CompanyId, "P700014", activated.Code));
        codes.Complete(activated, "已完成测试绑定。");

        var old = codes.Issue(RootId, "P700014", tenant, "app", "robot");
        var current = codes.Issue(RootId, "P700014", tenant, "app", "robot");
        Assert.Null(codes.Take(tenant.CompanyId, "P700014", old.Code));
        Assert.Null(codes.Take(Guid.NewGuid(), "P700014", current.Code));
        Assert.Null(codes.Take(tenant.CompanyId, "P700015", current.Code));
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => codes.Take(tenant.CompanyId, "P700014", current.Code))));
        Assert.Single(results, item => item is not null);
        Assert.Null(codes.GetOrIssue(RootId, "P700014", tenant, "app", "robot"));
        codes.Complete(current, "已完成测试绑定。");
        var expired = codes.Issue(RootId, "P700014", tenant, "app", "robot");
        clock.Now = clock.Now.AddMinutes(16);
        Assert.Null(codes.Take(tenant.CompanyId, "P700014", expired.Code));
        Assert.Contains("过期", codes.Message(tenant.CompanyId, RootId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreatesBindingCommandAlongsideProjectAndRefreshesOnlyAfterItExpires(bool creatorCanManage)
    {
        var clock = new BindingClock();
        using var baseFactory = new PdmApiFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindProjectAsync(RootId, default))!.OrganizationId!.Value;
        if (!creatorCanManage)
        {
            var authorization = await repository.GetAuthorizationSettingsAsync(default);
            await repository.SaveAuthorizationSettingsAsync(authorization with
            {
                Templates = authorization.Templates.Select(role => role.RoleCode == nameof(UserRole.Administrator) ? role with
                {
                    Grants = role.Grants.Where(grant => grant.Permission != AuthorizationActions.ProjectDingTalkBindingManage).ToArray()
                } : role).ToArray()
            }, authorization.Revision, default);
        }
        await repository.CreateUserAsync(new(Guid.NewGuid(), "creation-admin", "项目管理员", "unused", UserRole.Administrator, true), default);
        await repository.SetUserCompanyScopeAsync("creation-admin", company, false, [], "creation-admin", default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("creation-admin", "Administrator"));
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/settings/dingtalk", new { enabled = true, corpId = "test-corp", appKey = "test-key", appSecret = "private-app-secret", robotCode = "robot-test", publicUrl = "http://192.168.2.8:5173", expectedRowVersion = 0 })).StatusCode);
        var createdAt = clock.Now;
        var timer = Stopwatch.StartNew();
        var created = await client.PostAsJsonAsync("/api/projects", new
        {
            organizationId = company, projectTypeCode = "P", equipmentTypeCode = 2,
            customerId = "c0046500-0000-0000-0000-000000000001", name = "自动绑定指令项目", quantity = 1
        });
        var createMs = timer.Elapsed.TotalMilliseconds;
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var project = (await created.Content.ReadFromJsonAsync<Project>())!;
        var path = $"/api/projects/{project.Id}/dingtalk";
        clock.Now = createdAt.AddMinutes(3);
        var prepared = factory.Services.GetRequiredService<DingTalkProjectBindingCodes>()
            .Prepare(project.Id, project.Code, company, "test-key", "robot-test")!;
        Assert.Null(prepared.Issuer);
        Assert.Equal(createdAt.AddMinutes(15), prepared.ExpiresAt);
        if (!creatorCanManage)
        {
            var unauthorizedView = await client.GetFromJsonAsync<JsonElement>(path);
            Assert.False(unauthorizedView.GetProperty("canManage").GetBoolean());
            Assert.Equal(JsonValueKind.Null, unauthorizedView.GetProperty("bindingCommand").ValueKind);
            Assert.Equal(JsonValueKind.Null, unauthorizedView.GetProperty("bindingCommandExpiresAt").ValueKind);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path + "/binding-command", null)).StatusCode);
            await ApiTestAuthorization.GrantRoleAsync(repository, nameof(UserRole.Administrator), AuthorizationActions.ProjectDingTalkBindingManage);
        }
        timer.Restart();
        var view = await client.GetFromJsonAsync<JsonElement>(path);
        var activateMs = timer.Elapsed.TotalMilliseconds;
        var command = view.GetProperty("bindingCommand").GetString();
        Assert.Equal($"绑定项目 {project.Code} {prepared.Code}", command);
        Assert.Equal(clock.Now.AddMinutes(15), view.GetProperty("bindingCommandExpiresAt").GetDateTimeOffset());
        timer.Restart();
        Assert.Equal(command, (await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("bindingCommand").GetString());
        output.WriteLine($"隔离内存 API：建项 {createMs:F1} 毫秒，首次有权读取 {activateMs:F1} 毫秒，再次读取 {timer.Elapsed.TotalMilliseconds:F1} 毫秒。建项账号有绑定权限：{creatorCanManage}。");
        clock.Now = createdAt.AddMinutes(19);
        var refreshed = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.NotEqual(command, refreshed.GetProperty("bindingCommand").GetString());
        Assert.Equal(clock.Now.AddMinutes(15), refreshed.GetProperty("bindingCommandExpiresAt").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/settings/dingtalk", new { enabled = false, corpId = "test-corp", appKey = "test-key", appSecret = "private-app-secret", robotCode = "robot-test", publicUrl = "http://192.168.2.8:5173", expectedRowVersion = 1 })).StatusCode);
        var disabled = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(JsonValueKind.Null, disabled.GetProperty("bindingCommand").ValueKind);
        Assert.Equal(JsonValueKind.Null, disabled.GetProperty("bindingCommandExpiresAt").ValueKind);
    }
}
