using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class DesignToolsApiTests
{
    private const string Schemes = CycleTimeSchemeRoutes.Collection;
    private const string Batch = Schemes + "/batch";
    [Fact]
    public async Task BatchEditsAreAtomicAndKeepExistingSchemeContents()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authenticate(client, "admin", UserRole.Administrator);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var project = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var firstSavedAt = await SaveTestScheme(client, first, "第一套方案", project, customer);
        var secondSavedAt = await SaveTestScheme(client, second, "第二套方案", project, customer);
        var requestItems = new[] { new { id = first, expectedSavedAt = firstSavedAt }, new { id = second, expectedSavedAt = secondSavedAt } };
        var replacements = new { items = requestItems, changes = new { productName = "新产品名称", requiredCycleTime = "20", notes = "批量更新备注" } };

        using var singleEdit = await client.PostAsJsonAsync(Schemes, SchemeRevision(second, "第二套方案已保存", project, customer, secondSavedAt));
        Assert.Equal(HttpStatusCode.OK, singleEdit.StatusCode);
        using var blocked = await client.PatchAsJsonAsync(Batch, replacements);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var unchanged = await client.GetFromJsonAsync<JsonElement>($"{Schemes}/{first}");
        Assert.Equal("定位组件", unchanged.GetProperty("productName").GetString());

        var latest = await singleEdit.Content.ReadFromJsonAsync<JsonElement>();
        requestItems[1] = new { id = second, expectedSavedAt = latest.GetProperty("savedAt").GetDateTimeOffset() };
        using var update = await client.PatchAsJsonAsync(Batch, replacements);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal(2, (await update.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetInt32());
        var after = await client.GetFromJsonAsync<JsonElement>($"{Schemes}/{first}");
        Assert.Equal("新产品名称", after.GetProperty("productName").GetString());
        Assert.Equal("20", after.GetProperty("requiredCycleTime").GetString());
        Assert.Equal("第一套方案", after.GetProperty("projectName").GetString());
        var snapshot = after.GetProperty("scheme");
        Assert.Equal("批量更新备注", snapshot.GetProperty("project").GetProperty("notes").GetString());
        Assert.Equal(project, snapshot.GetProperty("project").GetProperty("projectId").GetGuid());
        Assert.Equal(customer, snapshot.GetProperty("project").GetProperty("customerId").GetGuid());
        Assert.Equal(unchanged.GetProperty("scheme").GetProperty("steps").GetRawText(), snapshot.GetProperty("steps").GetRawText());

        using var retry = await client.PatchAsJsonAsync(Batch, replacements);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(0, (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetInt32());
        var page = await client.GetFromJsonAsync<JsonElement>(Schemes);
        Assert.Equal(2, page.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task DeleteUsesItsOwnPermissionAndChecksCompanyAndLatestRevision()
    {
        const string deletePermission = "design-tools.cycle-time.schemes.delete";
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        var project = Guid.NewGuid();
        var customer = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync(DeletePath(id, DateTimeOffset.UtcNow))).StatusCode);
        Authenticate(client, "engineer", UserRole.Engineer);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(DeletePath(id, DateTimeOffset.UtcNow))).StatusCode);
        Authenticate(client, "admin", UserRole.Administrator);
        var firstSavedAt = await SaveTestScheme(client, id, "待测试删除方案", project, customer);
        using var revision = await client.PostAsJsonAsync(Schemes, SchemeRevision(id, "已修改删除方案", project, customer, firstSavedAt));
        Assert.Equal(HttpStatusCode.OK, revision.StatusCode);
        var latest = (await revision.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("savedAt").GetDateTimeOffset();
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync(DeletePath(id, firstSavedAt))).StatusCode);

        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId;
        var otherCompany = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(org => org.Id != company).Id;
        const string teammate = "cycle-time-delete-teammate";
        const string outsider = "cycle-time-delete-outsider";
        await repository.CreateUserAsync(new(Guid.NewGuid(), teammate, "同公司验收人员", "unused", UserRole.Administrator, true, CompanyId: company), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), outsider, "异公司验收人员", "unused", UserRole.Administrator, true, CompanyId: otherCompany), default);
        Authenticate(client, outsider, UserRole.Administrator);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(DeletePath(id, latest))).StatusCode);
        Authenticate(client, teammate, UserRole.Administrator);
        var list = await client.GetFromJsonAsync<JsonElement>(Schemes);
        Assert.Empty(list.GetProperty("items").EnumerateArray());
        Assert.Equal(0, list.GetProperty("total").GetInt32());
        var forbidden = await client.PatchAsJsonAsync(Batch, new
        {
            items = new[] { new { id, expectedSavedAt = latest } }, changes = new { productName = "不可覆盖" }
        });
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(DeletePath(id, latest))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Schemes}/{id}")).StatusCode);

        Authenticate(client, "admin", UserRole.Administrator);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Schemes}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(DeletePath(id, latest))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Schemes}/{id}")).StatusCode);
        var retained = Guid.NewGuid();
        var retainedSavedAt = await SaveTestScheme(client, retained, "删除权限撤销验证", project, customer);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.CycleTimeSchemeDeleteDefaultsApplied);
        Assert.Equal(nameof(UserRole.Administrator), Assert.Single(settings.Templates,
            role => role.Grants.Any(grant => grant.Permission == deletePermission)).RoleCode);
        var revoked = settings with
        {
            Templates = settings.Templates.Select(role => role with
                { Grants = role.Grants.Where(grant => grant.Permission != deletePermission).ToArray() }).ToArray()
        };
        await repository.SaveAuthorizationSettingsAsync(revoked, settings.Revision, default);
        Assert.Same(revoked, AuthorizationMigration.EnableCycleTimeSchemeDeleteDefaults(revoked));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(DeletePath(retained, retainedSavedAt))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Schemes}/{retained}")).StatusCode);
    }

    private static string DeletePath(Guid id, DateTimeOffset savedAt) =>
        $"{Schemes}/{id}?expectedSavedAt={Uri.EscapeDataString(savedAt.ToString("O"))}";

    private static async Task<DateTimeOffset> SaveTestScheme(HttpClient client, Guid id, string name, Guid project, Guid customer)
    {
        using var response = await client.PostAsJsonAsync(Schemes, Request(id, name, project, customer));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("savedAt").GetDateTimeOffset();
    }

    [Fact]
    public async Task CycleTimeRequiresPermissionAndRevocationSurvivesDefaultUpgrade()
    {
        const string route = "/api/design-tools/cycle-time";
        const string permission = PermissionCodes.DesignToolsCycleTimeUse;
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);

        Authenticate(client, "engineer", UserRole.Engineer);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);

        Authenticate(client, "admin", UserRole.Administrator);
        using var response = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());

        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.DesignToolsDefaultsApplied);
        Assert.Equal(nameof(UserRole.Administrator), Assert.Single(settings.Templates,
            role => role.Grants.Any(grant => grant.Permission == permission)).RoleCode);
        var revoked = settings with
        {
            Templates = settings.Templates.Select(role => role with
            {
                Grants = role.Grants.Where(grant => grant.Permission != permission).ToArray()
            }).ToArray()
        };
        await repository.SaveAuthorizationSettingsAsync(revoked, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
        Assert.Same(revoked, AuthorizationMigration.EnableDesignToolsDefaults(revoked));
    }

    [Fact]
    public async Task SchemeSnapshotsSupportDraftsFilteringPagingAndConcurrentRetry()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authenticate(client, "admin", UserRole.Administrator);
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var admin = await repository.FindUserAsync("admin", default);
        Assert.NotNull(admin);
        var id = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var request = Request(id, "视觉检测", projectId, customerId);
        var saves = await Task.WhenAll(client.PostAsJsonAsync(Schemes, request), client.PostAsJsonAsync(Schemes, request));
        foreach (var save in saves) Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var first = await saves[0].Content.ReadFromJsonAsync<JsonElement>();
        var second = await saves[1].Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(first.GetRawText(), second.GetRawText());
        Assert.Equal(admin!.DisplayName, first.GetProperty("author").GetString());
        Assert.Equal("28.5", first.GetProperty("requiredCycleTime").GetString());

        var detail = await client.GetFromJsonAsync<JsonElement>($"{Schemes}/{id}");
        var scheme = detail.GetProperty("scheme");
        var project = scheme.GetProperty("project");
        Assert.True(scheme.GetProperty("draft").GetBoolean());
        Assert.Equal("", scheme.GetProperty("steps")[0].GetProperty("duration").GetString());
        Assert.Equal("定位组件", project.GetProperty("productName").GetString());
        Assert.Equal(projectId, project.GetProperty("projectId").GetGuid());
        Assert.Equal(customerId, project.GetProperty("customerId").GetGuid());
        Assert.Equal(admin.DisplayName, project.GetProperty("author").GetString());

        var different = await client.PostAsJsonAsync(Schemes, Request(id, "不同方案", projectId, customerId));
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        var invalid = await client.PostAsJsonAsync(Schemes, Request(Guid.NewGuid(), "错误节拍", projectId, customerId, -1));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var many = await client.PostAsJsonAsync(Schemes, Request(Guid.NewGuid(), "另一工站", projectId, customerId));
        Assert.Equal(HttpStatusCode.OK, many.StatusCode);
        var list = await client.GetFromJsonAsync<JsonElement>($"{Schemes}?page=2&pageSize=1");
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        Assert.Equal(2, list.GetProperty("page").GetInt32());
        Assert.Single(list.GetProperty("items").EnumerateArray());
        var search = await client.GetFromJsonAsync<JsonElement>($"{Schemes}?q={Uri.EscapeDataString("视觉检测")}");
        Assert.Equal(id, Assert.Single(search.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var empty = await client.GetFromJsonAsync<JsonElement>($"{Schemes}?page=3&pageSize=1");
        Assert.Equal(2, empty.GetProperty("total").GetInt32());
        Assert.Empty(empty.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{Schemes}?pageSize=200")).StatusCode);
    }

    [Fact]
    public async Task SchemeEditsKeepOneRecordAndAreSafeToRetry()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authenticate(client, "admin", UserRole.Administrator);
        var id = Guid.NewGuid();
        var project = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var original = SchemeRevision(id, "原方案", project, customer, null);
        using var create = await client.PostAsJsonAsync(Schemes, original);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var initial = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("savedAt").GetDateTimeOffset();
        var open = await client.GetFromJsonAsync<JsonElement>($"{Schemes}/{id}");
        Assert.True(open.GetProperty("canUpdate").GetBoolean());
        Assert.Equal(initial, open.GetProperty("savedAt").GetDateTimeOffset());

        var edit = SchemeRevision(id, "更新后方案", project, customer, initial);
        using var firstEdit = await client.PostAsJsonAsync(Schemes, edit);
        Assert.Equal(HttpStatusCode.OK, firstEdit.StatusCode);
        var updated = await firstEdit.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(id, updated.GetProperty("id").GetGuid());
        var editedAt = updated.GetProperty("savedAt").GetDateTimeOffset();
        Assert.True(editedAt > initial);
        using var retry = await client.PostAsJsonAsync(Schemes, edit);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(updated.GetRawText(), (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetRawText());
        using var lateCreate = await client.PostAsJsonAsync(Schemes, original);
        Assert.Equal(HttpStatusCode.Conflict, lateCreate.StatusCode);

        var competing = await Task.WhenAll(
            client.PostAsJsonAsync(Schemes, SchemeRevision(id, "并行方案甲", project, customer, editedAt)),
            client.PostAsJsonAsync(Schemes, SchemeRevision(id, "并行方案乙", project, customer, editedAt)));
        using var winner = Assert.Single(competing, result => result.StatusCode == HttpStatusCode.OK);
        using var stale = Assert.Single(competing, result => result.StatusCode == HttpStatusCode.Conflict);
        var latest = await winner.Content.ReadFromJsonAsync<JsonElement>();
        var latestName = latest.GetProperty("projectName").GetString();
        var listed = await client.GetFromJsonAsync<JsonElement>(Schemes);
        Assert.Equal(1, listed.GetProperty("total").GetInt32());
        Assert.Equal(latest.GetRawText(), Assert.Single(listed.GetProperty("items").EnumerateArray()).GetRawText());
        var detail = await client.GetFromJsonAsync<JsonElement>($"{Schemes}/{id}");
        Assert.Equal(latestName, detail.GetProperty("scheme").GetProperty("project").GetProperty("name").GetString());

        var copyId = Guid.NewGuid();
        using var copy = await client.PostAsJsonAsync(Schemes, SchemeRevision(copyId, latestName!, project, customer, null));
        Assert.Equal(HttpStatusCode.OK, copy.StatusCode);
        Assert.Equal(copyId, (await copy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        Assert.Equal(2, (await client.GetFromJsonAsync<JsonElement>(Schemes)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task SchemeEditsRequireOwnershipAndCompanyScope()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authenticate(client, "admin", UserRole.Administrator);
        var id = Guid.NewGuid();
        var project = Guid.NewGuid();
        var customer = Guid.NewGuid();
        using var saved = await client.PostAsJsonAsync(Schemes, Request(id, "旧版记录", project, customer));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var previous = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("savedAt").GetDateTimeOffset();

        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var admin = (await repository.FindUserAsync("admin", default))!;
        var company = admin.CompanyId;
        var anotherCompany = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(org => org.Id != company).Id;
        const string teammate = "cycle-time-teammate";
        const string outsider = "cycle-time-outsider";
        await repository.CreateUserAsync(new(Guid.NewGuid(), teammate, admin.DisplayName, "unused", UserRole.Administrator, true,
            CompanyId: company), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), outsider, "其他公司验收人员", "unused", UserRole.Administrator, true,
            CompanyId: anotherCompany), default);

        var edit = SchemeRevision(id, "已修改项目", project, customer, previous);
        Authenticate(client, teammate, UserRole.Administrator);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Schemes}/{id}")).StatusCode);
        var teammateId = Guid.NewGuid();
        _ = await SaveTestScheme(client, teammateId, "旧版记录", project, customer);
        var matching = $"{Schemes}?q={Uri.EscapeDataString("旧版记录")}&customer={Uri.EscapeDataString("验收客户")}&pageSize=1";
        var teammateList = await client.GetFromJsonAsync<JsonElement>(matching);
        Assert.Equal(1, teammateList.GetProperty("total").GetInt32());
        Assert.Equal(teammateId, Assert.Single(teammateList.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var nextPage = await client.GetFromJsonAsync<JsonElement>(matching + "&page=2");
        Assert.Equal(1, nextPage.GetProperty("total").GetInt32());
        Assert.Empty(nextPage.GetProperty("items").EnumerateArray());
        using var attempt = await client.PostAsJsonAsync(Schemes, edit);
        Assert.Equal(HttpStatusCode.NotFound, attempt.StatusCode);
        Authenticate(client, outsider, UserRole.Administrator);
        using var crossCompany = await client.PostAsJsonAsync(Schemes, edit);
        Assert.Equal(HttpStatusCode.NotFound, crossCompany.StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>(Schemes)).GetProperty("total").GetInt32());

        Authenticate(client, "admin", UserRole.Administrator);
        using var update = await client.PostAsJsonAsync(Schemes, edit);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>(Schemes)).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Schemes}/{teammateId}")).StatusCode);
    }

    [Fact]
    public async Task SchemePermissionsAndCompanyIsolationAreEnforced()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        var request = Request(id, "隔离验证", Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Schemes)).StatusCode);

        Authenticate(client, "engineer", UserRole.Engineer);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Schemes)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Schemes, request)).StatusCode);

        Authenticate(client, "admin", UserRole.Administrator);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Schemes, request)).StatusCode);
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetOrganizationDirectoryAsync(default)).Organizations;
        var admin = await repository.FindUserAsync("admin", default);
        var otherCompany = companies.First(company => company.Id != admin!.CompanyId).Id;
        const string otherUser = "cycle-time-other-company";
        await repository.CreateUserAsync(new(Guid.NewGuid(), otherUser, "其他公司验收", "unused", UserRole.Administrator, true,
            CompanyId: otherCompany), default);
        Authenticate(client, otherUser, UserRole.Administrator);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Schemes}/{id}")).StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>(Schemes)).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Schemes, request)).StatusCode);
        Assert.Equal("其他公司验收", (await client.GetFromJsonAsync<JsonElement>($"{Schemes}/{id}")).GetProperty("author").GetString());

        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.CycleTimeSchemeDefaultsApplied);
        Assert.Equal(nameof(UserRole.Administrator), Assert.Single(settings.Templates,
            role => role.Grants.Any(grant => grant.Permission == PermissionCodes.DesignToolsCycleTimeSchemesSave)).RoleCode);
        var revoked = settings with
        {
            Templates = settings.Templates.Select(role => role with
            {
                Grants = role.Grants.Where(grant => grant.Permission != PermissionCodes.DesignToolsCycleTimeSchemesView).ToArray()
            }).ToArray()
        };
        await repository.SaveAuthorizationSettingsAsync(revoked, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{Schemes}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Schemes, request)).StatusCode);
        Assert.Same(revoked, AuthorizationMigration.EnableCycleTimeSchemeDefaults(revoked));
    }

    [Fact]
    public async Task FeedQuantityAndGanttOrderPersistWithLegacyRetryCompatibility()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authenticate(client, "admin", UserRole.Administrator);
        var id = Guid.NewGuid();
        var request = JsonSerializer.SerializeToNode(Request(id, "投料测试方案", Guid.NewGuid(), Guid.NewGuid()))!.AsObject();
        var scheme = request["scheme"]!.AsObject();
        var project = scheme["project"]!.AsObject();
        project["customer"] = "手工录入客户";
        project["customerId"] = "";
        using var legacy = await client.PostAsJsonAsync(Schemes, request);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        var summary = await legacy.Content.ReadFromJsonAsync<JsonElement>();
        var originalSavedAt = summary.GetProperty("savedAt").GetDateTimeOffset();
        scheme["feedQuantity"] = 1;
        scheme["ganttRowOrder"] = JsonSerializer.SerializeToNode(new { module = Array.Empty<string>(), step = Array.Empty<string>() });
        using var retry = await client.PostAsJsonAsync(Schemes, request);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(originalSavedAt, (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("savedAt").GetDateTimeOffset());

        request["expectedSavedAt"] = originalSavedAt;
        request["overwrite"] = true;
        foreach (var invalid in new JsonNode?[] { JsonValue.Create(0), JsonValue.Create(2.5), JsonValue.Create(150001), JsonValue.Create(""), null })
        {
            scheme["feedQuantity"] = invalid;
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Schemes, request)).StatusCode);
        }
        scheme["feedQuantity"] = "3";
        scheme["ganttRowOrder"] = JsonSerializer.SerializeToNode(new { module = new[] { " 模组乙 ", "模组甲", " 模组乙 " }, step = new[] { "第二行", "第一行" } });
        using var save = await client.PostAsJsonAsync(Schemes, request);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var savedAt = (await save.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("savedAt").GetDateTimeOffset();
        using var batch = await client.PatchAsJsonAsync(Batch, new
        {
            items = new[] { new { id, expectedSavedAt = savedAt } }, changes = new { notes = "批量更新保留投料和甘特图设置" }
        });
        Assert.Equal(HttpStatusCode.OK, batch.StatusCode);
        var detail = (await client.GetFromJsonAsync<JsonElement>($"{Schemes}/{id}")).GetProperty("scheme");
        Assert.Equal(3, detail.GetProperty("feedQuantity").GetInt32());
        Assert.Equal("手工录入客户", detail.GetProperty("project").GetProperty("customer").GetString());
        Assert.Equal("", detail.GetProperty("project").GetProperty("customerId").GetString());
        var order = detail.GetProperty("ganttRowOrder");
        Assert.Equal(new[] { " 模组乙 ", "模组甲" }, order.GetProperty("module").EnumerateArray().Select(row => row.GetString()));
        Assert.Equal(new[] { "第二行", "第一行" }, order.GetProperty("step").EnumerateArray().Select(row => row.GetString()));
    }

    [Fact]
    public async Task SchemeCustomerFilterSearchesOnlyCustomerAndCombinesBeforePaging()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authenticate(client, "admin", UserRole.Administrator);
        const string customerName = "Café_50% 项目客户";
        var matching = Guid.NewGuid();
        var differentProject = Guid.NewGuid();
        foreach (var record in new[]
        {
            Request(matching, "目标工位", Guid.NewGuid(), Guid.NewGuid(), customer: customerName),
            Request(differentProject, "另一个工作台", Guid.NewGuid(), Guid.NewGuid(), customer: customerName),
            Request(Guid.NewGuid(), "目标工位 Café_50%", Guid.NewGuid(), Guid.NewGuid(), customer: "CafeX50 工业集团")
        })
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Schemes, record)).StatusCode);

        var filter = Uri.EscapeDataString("  CAFE_50%  ");
        var customerOnly = await client.GetFromJsonAsync<JsonElement>($"{Schemes}?customer={filter}");
        Assert.Equal(2, customerOnly.GetProperty("total").GetInt32());
        Assert.Contains(customerOnly.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetGuid() == differentProject);

        var search = Uri.EscapeDataString("目标工位");
        var searchOnly = await client.GetFromJsonAsync<JsonElement>($"{Schemes}?q={search}");
        Assert.Equal(2, searchOnly.GetProperty("total").GetInt32());
        var combined = await client.GetFromJsonAsync<JsonElement>($"{Schemes}?q={search}&customer={filter}&pageSize=1");
        Assert.Equal(1, combined.GetProperty("total").GetInt32());
        Assert.Equal(matching, Assert.Single(combined.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var next = await client.GetFromJsonAsync<JsonElement>($"{Schemes}?q={search}&customer={filter}&page=2&pageSize=1");
        Assert.Equal(1, next.GetProperty("total").GetInt32());
        Assert.Empty(next.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.GetAsync($"{Schemes}?customer={new string('x', CycleTimeSchemeQuery.MaximumSearchLength + 1)}")).StatusCode);
    }

    private static SaveCycleTimeSchemeRequest SchemeRevision(Guid id, string projectName, Guid projectId, Guid customerId,
        DateTimeOffset? previous) => new(id, JsonSerializer.SerializeToElement(Request(id, projectName, projectId, customerId))
            .GetProperty("scheme"), Overwrite: true, ExpectedSavedAt: previous);

    private static object Request(Guid id, string projectName, Guid projectId, Guid customerId, object? required = null, string customer = "验收客户") => new
    {
        id,
        scheme = new
        {
            version = 2,
            project = new { number = "CT-100", name = projectName, customer, userId = Guid.NewGuid(), author = "伪造姓名",
                notes = "保留备注", productName = "定位组件", requiredCycleTime = required ?? "28.5", projectId, customerId },
            resources = Array.Empty<string>(),
            steps = new[] { new { id = "第一工序", name = "", duration = "", preds = Array.Empty<string>() } },
            quantity = "",
            feed = 0,
            stations = 1,
            sharedResources = Array.Empty<string>(),
            draft = true
        }
    };

    private static void Authenticate(HttpClient client, string actor, UserRole role) =>
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            "upton-pdm", "upton-pdm-clients", [new Claim(ClaimTypes.Name, actor), new Claim(ClaimTypes.Role, role.ToString())],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256))));
}
