using System.IdentityModel.Tokens.Jwt;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class PurchaseAnalysisApiTests
{
    [Fact]
    public async Task CatalogueScopeCostExportAndRevocationAreEnforcedAtDirectEndpoints()
    {
        await using var factory = new PdmApiFactory(); using var client = factory.CreateClient();
        const string path = "/api/purchase-analysis"; var filter = new PurchaseAnalysisFilter { FrequentOrders = 2 };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path + "/query", filter)).StatusCode);
        var repo = factory.Services.GetRequiredService<IPdmRepository>(); var store = (IPurchaseAnalysisStore)repo;
        var directory = await repo.GetOrganizationDirectoryAsync(default); var company = directory.Organizations[0].Id; var other = directory.Organizations[1].Id;
        var customer = (await repo.ListCustomersAsync(true, default)).First().Id;
        const string actor = "purchase-analysis-qa"; const string role = "purchase-analysis-qa-role";
        await repo.CreateUserAsync(new(Guid.NewGuid(), actor, "采购分析验收", "unused", UserRole.Engineer, true, RoleCode: role, CompanyId: company), default);
        await repo.SetUserCompanyScopeAsync(actor, company, false, [], "admin", default);
        var storage = Path.Combine(AppContext.BaseDirectory, ".data", "purchase-analysis-tests", Guid.NewGuid().ToString("N"));
        var system = await repo.GetSystemSettingsAsync(default); await repo.UpdateSystemSettingsAsync(system with { VaultRoot = storage }, default);
        var first = await repo.CreateNumberedProjectAsync(new(company, "P", 2, customer, "可查看项目", null, null, 1, actor, storage, Path.Combine(storage, "release")), default);
        var second = await repo.CreateNumberedProjectAsync(new(company, "P", 2, customer, "范围外项目", null, null, 1, actor, storage, Path.Combine(storage, "release")), default);
        await store.SaveSettingsAsync(company, new(0, ["ORG1"]), default); await store.SaveSettingsAsync(other, new(0, ["ORG2"]), default);
        var now = DateTimeOffset.UtcNow; var day = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(8)).Date);
        PurchaseAnalysisLine Line(string id, string project, string org = "ORG1") => new(id, org, id, "PO-" + id, 1, day, "PO01", "标准采购", "M-" + id,
            "物料" + id, "规格", "品牌", "0102", "外购件", "S-" + id, "供应商" + id, "B1", "姓名待补充", project, "", "001", "个", 10, "人民币", 200);
        await store.ReplaceAsync(company, 1, new(new(now, now, day.AddYears(-2), day, CollectedOrganizations: ["ORG1"]),
            [Line("1", first.Code), Line("2", second.Code), Line("3", "")]), default);
        await store.ReplaceAsync(other, 1, new(new(now, now, day.AddYears(-2), day), [Line("FOREIGN", "", "ORG2")]), default);
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, actor), new(ClaimTypes.Role, "Engineer")],
            expires: DateTime.UtcNow.AddMinutes(30), signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256)));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        var common = new AuthorizationTemplate(role, "分析验收目录", "", [new(PermissionCodes.RoleSettingsView, ["company"])], role);
        settings = await repo.SaveAuthorizationSettingsAsync(settings with { Templates = [..settings.Templates, common] }, settings.Revision, default);
        var catalogue = await client.GetFromJsonAsync<JsonElement>("/api/role-permissions");
        Assert.Contains(catalogue.GetProperty("permissions").EnumerateArray(), p => p.GetProperty("code").GetString() == PurchaseAnalysisPermissions.View);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/query", filter)).StatusCode);
        var template = new AuthorizationTemplate("analysis-project", "指定项目采购分析", "", Grants(PurchaseAnalysisPermissions.View, PurchaseAnalysisPermissions.Export));
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), actor, template.Key, company, "project", first.Id);
        settings = await repo.SaveAuthorizationSettingsAsync(settings with { Templates = [..settings.Templates, template], Assignments = [..settings.Assignments, assignment] }, settings.Revision, default);
        var result = await Query(); var line = Assert.Single(result.Details); Assert.Equal("M-1", line.MaterialCode); Assert.Null(line.NetAmount);
        Assert.Null(result.Status.CollectedOrganizations);
        Assert.Empty(result.Amounts); Assert.Empty(result.Spend); Assert.Single(result.Options["suppliers"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/query", filter with { MinAmount = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path + "/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path + "/synchronize", null)).StatusCode);
        var export = await client.PostAsJsonAsync(path + "/export", filter); Assert.True(export.IsSuccessStatusCode);
        using (var zip = new ZipArchive(new MemoryStream(await export.Content.ReadAsByteArrayAsync()))) {
            Assert.NotNull(zip.GetEntry("xl/media/uplm-company-logo.png")); using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var xml = await reader.ReadToEndAsync(); Assert.Contains("M-1", xml); Assert.DoesNotContain("M-2", xml); Assert.DoesNotContain("未税单价", xml);
            var sheets = zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet") && e.FullName.EndsWith(".xml")).ToArray();
            Assert.Equal(4, sheets.Length);
            foreach (var sheet in sheets) { using var contents = new StreamReader(sheet.Open()); var content = await contents.ReadToEndAsync();
                Assert.DoesNotContain("M-2", content); Assert.DoesNotContain("未税金额", content); Assert.DoesNotContain("加权均价", content); }
        }
        settings = await repo.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Select(t => t.Key == template.Key ? t with { Grants = Grants(PurchaseAnalysisPermissions.View, PurchaseAnalysisPermissions.Cost, PurchaseAnalysisPermissions.Export) } : t).ToArray() }, settings.Revision, default);
        Assert.Equal(200, Assert.Single((await Query()).Details).NetAmount);
        using (var zip = new ZipArchive(new MemoryStream(await (await client.PostAsJsonAsync(path + "/export", filter)).Content.ReadAsByteArrayAsync())))
            Assert.Equal(7, zip.Entries.Count(e => e.FullName.StartsWith("xl/worksheets/sheet") && e.FullName.EndsWith(".xml")));
        settings = await repo.SaveAuthorizationSettingsAsync(settings with { Assignments = settings.Assignments.Select(a => a.Id == assignment.Id ? a with { Scope = "company", TargetId = null } : a).ToArray() }, settings.Revision, default);
        Assert.Equal(3, (await Query()).DetailCount);
        client.DefaultRequestHeaders.Remove("X-Company-Id"); client.DefaultRequestHeaders.Add("X-Company-Id", other.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path + "/query", filter)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path + "/status")).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Company-Id"); client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        await repo.SaveAuthorizationSettingsAsync(settings with { Assignments = settings.Assignments.Where(a => a.Id != assignment.Id).ToArray() }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/query", filter)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/export", filter)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path + "/settings", new PurchaseAnalysisSettings(1, ["ORG3"]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path + "/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/u9-material-full-sync/status")).StatusCode);

        settings = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.Key == role
                ? t with { Grants = [..t.Grants, new(PermissionCodes.StorageSettingsManage, ["company"])] }
                : t).ToArray()
        }, settings.Revision, default);
        var configuration = await client.GetFromJsonAsync<PurchaseAnalysisSettings>(path + "/settings");
        Assert.Equal(new[] { "ORG1" }, configuration!.Organizations);
        var activity = await client.GetFromJsonAsync<JsonElement>(path + "/status");
        Assert.False(activity.GetProperty("canSynchronize").GetBoolean());
        Assert.True(activity.GetProperty("status").TryGetProperty("lastSuccess", out _));
        Assert.False(activity.TryGetProperty("lines", out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path + "/synchronize", null)).StatusCode);
        var save = await client.PutAsJsonAsync(path + "/settings", configuration with { HistoryMonths = 12 });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var saved = await save.Content.ReadFromJsonAsync<PurchaseAnalysisSettings>();
        Assert.Equal(configuration.Revision + 1, saved!.Revision);
        Assert.Equal(12, (await store.SettingsAsync(company, default)).HistoryMonths);
        Assert.Equal(new[] { "ORG2" }, (await store.SettingsAsync(other, default)).Organizations);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/query", filter)).StatusCode);
        async Task<PurchaseAnalysisResult> Query() {
            var response = await client.PostAsJsonAsync(path + "/query", filter); Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(); return json.GetProperty("data").Deserialize<PurchaseAnalysisResult>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SynchronizePublishesOnlyAfterTokenRenewalAndCompleteRead(bool expiresAgain)
    {
        using var handler = new ExpiringPurchaseHandler(expiresAgain);
        using var mockU9Http = new HttpClient(handler);
        await using var baseFactory = new PdmApiFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IU9OpenApiClient>();
            services.AddSingleton<IU9OpenApiClient>(new U9OpenApiClient(mockU9Http));
        }));
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetOrganizationDirectoryAsync(default)).Organizations[0].Id;
        const string actor = "purchase-renewal-qa";
        const string role = "purchase-renewal-role";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "采购采集验收", "unused", UserRole.Engineer, true, RoleCode: role, CompanyId: company), default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [], "admin", default);
        var authorization = await repository.GetAuthorizationSettingsAsync(default);
        var template = new AuthorizationTemplate(role, "采购采集验收", "",
            Grants(PurchaseAnalysisPermissions.View, PurchaseAnalysisPermissions.Synchronize, PermissionCodes.StorageSettingsManage), role);
        await repository.SaveAuthorizationSettingsAsync(authorization with { Templates = [..authorization.Templates, template] }, authorization.Revision, default);
        var store = scope.ServiceProvider.GetRequiredService<IPurchaseAnalysisStore>();
        await store.SaveSettingsAsync(company, new(0, ["7"], HistoryMonths: 1, AutoSync: false), default);
        var settings = await store.SettingsAsync(company, default);
        var previousAt = DateTimeOffset.UtcNow.AddHours(-1);
        var previousDay = DateOnly.FromDateTime(previousAt.ToOffset(TimeSpan.FromHours(8)).Date);
        var previousLine = new PurchaseAnalysisLine("old", "7", "old-po", "PO-OLD", 1, previousDay,
            "PO01", "标准采购", "M-OLD", "原有物料", "", "", "", "", "", "", "", "", "", "", "001", "个", 1, "CNY", 1);
        await store.ReplaceAsync(company, settings.Revision, new(
            new(previousAt, previousAt, previousDay, previousDay, null, 1), [previousLine]), default);

        var materials = scope.ServiceProvider.GetRequiredService<IMaterialRepository>();
        var configuration = await materials.GetIntegrationConfigurationAsync(default);
        await materials.SaveIntegrationConfigurationAsync(configuration with
        {
            BaseUrl = "http://u9.test/U9", EnterpriseCode = "1", UserCode = "test", ClientId = "test",
            ClientSecretCiphertext = scope.ServiceProvider.GetRequiredService<IU9SecretProtector>().Protect("test-secret")
        }, default);

        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new(ClaimTypes.Name, actor), new(ClaimTypes.Role, "Engineer")],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256)));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var start = await client.PostAsync("/api/purchase-analysis/synchronize", null);
        Assert.True(start.IsSuccessStatusCode, await start.Content.ReadAsStringAsync());
        Assert.True((await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("started").GetBoolean());
        const string statusPath = "/api/purchase-analysis/status";
        try
        {
            var activity = await client.GetFromJsonAsync<JsonElement>(statusPath);
            Assert.True(activity.GetProperty("canSynchronize").GetBoolean());
            Assert.True(activity.GetProperty("running").GetBoolean());
            Assert.Equal(previousAt, activity.GetProperty("status").GetProperty("lastSuccess").GetDateTimeOffset());
            using var duplicate = await client.PostAsync("/api/purchase-analysis/synchronize", null);
            duplicate.EnsureSuccessStatusCode();
            Assert.False((await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("started").GetBoolean());
        }
        finally { handler.Release(); }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        JsonElement finished;
        while (true)
        {
            var activity = await client.GetFromJsonAsync<JsonElement>(statusPath, timeout.Token);
            if (!activity.GetProperty("running").GetBoolean())
            {
                finished = activity.GetProperty("status");
                break;
            }
            await Task.Delay(20, timeout.Token);
        }
        var completed = await store.ReadAsync(company, timeout.Token);
        Assert.Equal(completed.Status.SourceCount, finished.GetProperty("sourceCount").GetInt32());
        Assert.Equal(2, handler.Logins);
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
        var line = Assert.Single(completed.Lines);
        if (expiresAgain)
        {
            Assert.Equal(2, handler.Bodies.Count);
            Assert.Contains("U9C认证在续期后仍已过期", finished.GetProperty("error").GetString());
            Assert.Equal(completed.Status.Error, finished.GetProperty("error").GetString());
            Assert.Equal(previousAt, completed.Status.LastSuccess);
            Assert.Equal(previousLine, line);
        }
        else
        {
            Assert.Null(completed.Status.Error);
            Assert.True(completed.Status.LastSuccess > previousAt);
            Assert.Equal("new", line.Id);
        }
    }

    private sealed class ExpiringPurchaseHandler(bool expiresAgain) : HttpMessageHandler
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Logins { get; private set; }
        public List<string> Bodies { get; } = [];
        public void Release() => ready.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await ready.Task.WaitAsync(ct);
            if (request.Method == HttpMethod.Get)
            {
                Assert.EndsWith("/webapi/OAuth2/AuthLogin", request.RequestUri!.AbsolutePath);
                Assert.Contains("orgcode=7", request.RequestUri.Query);
                return Reply(JsonSerializer.Serialize(new { ResCode = 0, Data = "token-" + ++Logins }));
            }

            Assert.EndsWith("/webapi/CommonEntity/Query", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadAsStringAsync(ct);
            Bodies.Add(body);
            Assert.Equal(Bodies.Count == 1 ? "token-1" : "token-2", request.Headers.GetValues("token").Single());
            if (Bodies.Count == 1 || expiresAgain) return Reply("""{"ResCode":402,"ResMsg":"token 已过期"}""");
            if (Bodies.Count > 2) return Reply("""{"ResCode":0,"Data":[]}""");
            using var parsed = JsonDocument.Parse(body);
            var date = parsed.RootElement.GetProperty("Filters")[1].GetProperty("Value").GetString()!.Split(',')[0];
            return Reply(JsonSerializer.Serialize(new {
                ResCode = 0,
                Data = new[] { new
                {
                    ID = "new", PurchaseOrder = new { ID = "PO-NEW", Org = new { Code = "7" }, BusinessDate = date },
                    Status = "已核准", ItemInfo = new { ItemCode = "M-NEW" }, PurQtyTU = 1, TradeUOM = new { Code = "001" }
                } }
            }));
        }

        private static HttpResponseMessage Reply(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }


    private static AuthorizationGrant[] Grants(params string[] permissions) => permissions.Select(p => new AuthorizationGrant(p, ["company"])).ToArray();
}
