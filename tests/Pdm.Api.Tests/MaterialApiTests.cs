using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;

namespace Upton.Pdm.Api.Tests;

public sealed partial class MaterialApiTests : IClassFixture<PdmApiFactory>
{
    private readonly HttpClient client;
    private readonly PdmApiFactory factory;

    public MaterialApiTests(PdmApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        ApiTestAuthorization.EnsureUserAsync(factory.Services.GetRequiredService<IPdmRepository>(),
            new(Guid.NewGuid(), "production", "只读验收人员", "unused", Upton.Pdm.Domain.UserRole.ProductionViewer, true), default).GetAwaiter().GetResult();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
    }

    [Fact]
    public async Task BrandSearch_ReturnsDistinctCaseInsensitiveMatchesWithoutArchivedMaterials()
    {
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<MaterialService>();
        var repository = scope.ServiceProvider.GetRequiredService<IMaterialRepository>();
        var marker = $"BRAND-{Guid.NewGuid():N}".ToUpperInvariant();
        for (var index = 0; index < 4; index++)
        {
            var brand = index == 3 ? $"{marker}-停用" : index == 2 ? $"{marker}-施耐德" : $"{marker}-SMC";
            var catalog = scope.ServiceProvider.GetRequiredService<MaterialBrandService>();
            if (!(await catalog.ListAsync("admin", Upton.Pdm.Domain.UserRole.Administrator, default)).Any(item => item.Name == brand))
                await catalog.SaveAsync(null, brand, true, null, "admin", Upton.Pdm.Domain.UserRole.Administrator, default);
            var material = await service.CreateAsync(new(null, $"{marker}-{index}", Upton.Pdm.Domain.MaterialKind.Electrical,
                Upton.Pdm.Domain.MaterialSupplyMode.Purchase, "001", $"MODEL-{index}", null, null, brand, null, null, null,
                CategoryCode: "0101"), "admin", Upton.Pdm.Domain.UserRole.Administrator, default);
            if (index == 3) await repository.UpdateMaterialAsync(material with { IsArchived = true }, material.RowVersion, default);
        }
        var brands = await client.GetFromJsonAsync<string[]>($"/api/materials/brands?query={marker.ToLowerInvariant()}");
        Assert.Equal(2, brands!.Length);
        Assert.Contains($"{marker}-SMC", brands);
        Assert.Contains($"{marker}-施耐德", brands);
        Assert.Single((await client.GetFromJsonAsync<string[]>($"/api/materials/brands?query={Uri.EscapeDataString(marker + "-施")}"))!);
    }

    [Fact]
    public async Task MaterialPage_BindsIndependentNameAndExactSpecificationFilters()
    {
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<MaterialService>();
        var marker = $"FILTER-{Guid.NewGuid():N}";
        var match = await service.CreateAsync(new(null, $"{marker}-压力传感器", Upton.Pdm.Domain.MaterialKind.Electrical,
            Upton.Pdm.Domain.MaterialSupplyMode.Purchase, "001", marker, null, null, "TEST-BRAND", null, null, null,
            CategoryCode: "0101"), "admin", Upton.Pdm.Domain.UserRole.Administrator, default);
        await service.CreateAsync(new(null, $"{marker}-温度传感器", Upton.Pdm.Domain.MaterialKind.Electrical,
            Upton.Pdm.Domain.MaterialSupplyMode.Purchase, "001", $"{marker}-02", null, null, "TEST-BRAND", null, null, null,
            CategoryCode: "0101"), "admin", Upton.Pdm.Domain.UserRole.Administrator, default);

        var name = Uri.EscapeDataString($"{marker}-压力");
        var spec = Uri.EscapeDataString($" {marker.ToLowerInvariant()} ");
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/materials/page?categoryCode=01&nameFilter={name}&specificationFilter={spec}");
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal(match.Id, page.GetProperty("items")[0].GetProperty("id").GetGuid());
        var code = Uri.EscapeDataString(match.MaterialCode);
        var byCode = await client.GetFromJsonAsync<JsonElement>($"/api/materials/page?codeFilter={code}&nameFilter={name}");
        Assert.Equal(match.Id, byCode.GetProperty("items")[0].GetProperty("id").GetGuid());

        var empty = await client.GetFromJsonAsync<JsonElement>($"/api/materials/page?categoryCode=0102&specificationFilter={spec}");
        Assert.Equal(0, empty.GetProperty("total").GetInt32());
        var invalid = await client.GetAsync($"/api/materials/page?nameFilter={new string('X', 129)}");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task MaterialWorkflowApi_PendingMasterAndCreationSortAndCompletePreview()
    {
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<MaterialService>();
        var repository = scope.ServiceProvider.GetRequiredService<IMaterialRepository>();
        var marker = $"WORKFLOW-{Guid.NewGuid():N}";
        var rows = new List<Upton.Pdm.Domain.PdmMaterial>();
        for (var index = 0; index < 3; index++)
        {
            var created = await service.CreateAsync(new(null, $"{marker}-{index}", Upton.Pdm.Domain.MaterialKind.Electrical,
                Upton.Pdm.Domain.MaterialSupplyMode.Purchase, "001", $"{marker}-MODEL-{index}", null, null, "TEST-BRAND", null, null, "统一备注",
                CategoryCode: "0101"), "admin", Upton.Pdm.Domain.UserRole.Administrator, default);
            rows.Add(await repository.UpdateMaterialAsync(created with { CreatedAt = DateTimeOffset.UnixEpoch.AddDays(index) }, created.RowVersion, default));
        }
        foreach (var direction in new[] { "asc", "desc" })
        {
            var response = await client.GetAsync($"/api/materials/page?query={marker}&page=2&pageSize=1&createdAtOrder={direction}");
            response.EnsureSuccessStatusCode();
            using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(3, page.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(rows[1].Id.ToString(), page.RootElement.GetProperty("items")[0].GetProperty("id").GetString());
        }
        var invalid = await client.GetAsync("/api/materials/page?createdAtOrder=invalid");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var pending = JsonDocument.Parse(await client.GetStringAsync("/api/materials/pending-approval"));
        Assert.All(rows, row => Assert.Contains(pending.RootElement.EnumerateArray(), item => item.GetProperty("id").GetString() == row.Id.ToString()));
        var approved = await client.PostAsync($"/api/materials/{rows[0].Id}/approve?expectedRowVersion={rows[0].RowVersion}", null);
        approved.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await approved.Content.ReadAsStringAsync());
        var task = result.RootElement.GetProperty("task");
        Assert.Equal(rows[0].Kind.ToString(), task.GetProperty("materialKind").GetString());
        Assert.Equal(rows[0].Name, task.GetProperty("materialName").GetString());
        Assert.Equal(rows[0].Specification, task.GetProperty("specification").GetString());
        Assert.Equal(rows[0].Brand, task.GetProperty("brand").GetString());
        Assert.Equal(rows[0].Remark, task.GetProperty("remark").GetString());
        Assert.Equal("PreviewReady", task.GetProperty("status").GetString());
        using var refreshed = JsonDocument.Parse(await client.GetStringAsync("/api/materials/pending-approval"));
        Assert.DoesNotContain(refreshed.RootElement.EnumerateArray(), item => item.GetProperty("id").GetString() == rows[0].Id.ToString());
        using var tasks = JsonDocument.Parse(await client.GetStringAsync("/api/material-sync-tasks"));
        var reloaded = Assert.Single(tasks.RootElement.EnumerateArray(), item => item.GetProperty("id").GetString() == task.GetProperty("id").GetString());
        Assert.Equal(rows[0].Kind.ToString(), reloaded.GetProperty("materialKind").GetString());
        Assert.Equal(rows[0].Specification, reloaded.GetProperty("specification").GetString());
        Assert.Equal(rows[0].Brand, reloaded.GetProperty("brand").GetString());
    }

    [Fact]
    public async Task U9IntegrationApi_SavesSecretAndTestsOAuthWithoutReturningToken()
    {
        var settingsResponse = await client.PutAsJsonAsync("/api/u9-material-integration", new
        {
            baseUrl = "http://u9.example.test/U9",
            enterpriseCode = "01",
            organizationCode = "7",
            userCode = "pdm",
            clientId = "PDM",
            clientSecret = "test-secret",
            itemCreatePath = "/webapi/ItemMaster/Create",
            itemQueryPath = "/webapi/ItemMaster/Query",
            writeEnabled = false
        });
        Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);

        var testResponse = await client.PostAsync("/api/u9-material-integration/test", null);
        Assert.Equal(HttpStatusCode.OK, testResponse.StatusCode);
        using var result = JsonDocument.Parse(await testResponse.Content.ReadAsStringAsync());
        Assert.Equal("01", result.RootElement.GetProperty("enterpriseCode").GetString());
        Assert.False(result.RootElement.TryGetProperty("token", out _));
        Assert.Equal("test-secret", factory.Services.GetRequiredService<TestU9OpenApiClient>().LastRequest?.ClientSecret);
    }

    [Fact]
    public async Task U9MaterialFullSyncStatusApi_ReturnsIndependentCategoryScopeCountsAndSchedule()
    {
        var response = await client.GetAsync("/api/u9-material-full-sync/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("02:00", result.RootElement.GetProperty("scheduleTime").GetString());
        Assert.Equal(1, result.RootElement.GetProperty("checkIntervalMinutes").GetInt32());
        Assert.Equal(30, result.RootElement.GetProperty("retryIntervalMinutes").GetInt32());
        var categories = result.RootElement.GetProperty("categories").EnumerateArray().ToArray();
        Assert.Contains(categories, category => category.GetProperty("code").GetString() == "0102");
        Assert.DoesNotContain(categories, category => category.GetProperty("code").GetString() == "01");

        const string statusPath = "/api/u9-material-full-sync/status";
        const string settingsPath = "/api/u9-material-full-sync/settings";
        var updated = new { autoSyncEnabled = false, scheduleTime = "04:15", syncIntervalHours = 6, referencePageSize = 300, detailBatchSize = 20 };
        var saved = await client.PutAsJsonAsync(settingsPath, updated);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var configured = await client.GetFromJsonAsync<JsonElement>(statusPath);
        Assert.Equal("04:15", configured.GetProperty("scheduleTime").GetString());
        Assert.Equal(JsonValueKind.Null, configured.GetProperty("nextRunAt").ValueKind);
        var current = configured.GetProperty("settings");
        Assert.False(current.GetProperty("autoSyncEnabled").GetBoolean());
        Assert.Equal(6, current.GetProperty("syncIntervalHours").GetInt32());
        Assert.Equal(300, current.GetProperty("referencePageSize").GetInt32());
        Assert.Equal(20, current.GetProperty("detailBatchSize").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(settingsPath, updated with { detailBatchSize = 51 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(settingsPath, updated with { scheduleTime = "25:00" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(settingsPath, updated with { syncIntervalHours = 5 })).StatusCode);
        const string runPath = "/api/u9-material-full-sync/run";
        var options = configured.GetProperty("categoryOptions").EnumerateArray().ToArray();
        Assert.Contains(options, category => category.GetProperty("code").GetString() == "01" && category.GetProperty("selectable").GetBoolean());
        var standard = Assert.Single(options, category => category.GetProperty("code").GetString() == "0102");
        Assert.Equal("01", standard.GetProperty("parentCode").GetString());
        Assert.True(standard.GetProperty("selected").GetBoolean());
        Assert.Equal(JsonValueKind.Null, standard.GetProperty("u9Count").ValueKind);
        Assert.True(standard.GetProperty("plmCount").GetInt32() >= 0);
        Assert.Equal(JsonValueKind.Null, standard.GetProperty("differenceCount").ValueKind);
        Assert.Equal(JsonValueKind.Null, standard.GetProperty("checkedAt").ValueKind);
        var scoped = new
        {
            updated.autoSyncEnabled, updated.scheduleTime, updated.syncIntervalHours, updated.referencePageSize,
            updated.detailBatchSize, categoryCodes = new[] { "0102" }
        };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(settingsPath, scoped with { categoryCodes = ["01"] })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(settingsPath, scoped)).StatusCode);
        var legacyResponse = await client.PutAsJsonAsync(settingsPath, updated);
        Assert.Equal("0102", Assert.Single((await legacyResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("categoryCodes").EnumerateArray()).GetString());
        var reloaded = await client.GetFromJsonAsync<JsonElement>(statusPath);
        Assert.Equal("0102", Assert.Single(reloaded.GetProperty("categories").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(settingsPath, scoped with { categoryCodes = [], autoSyncEnabled = true })).StatusCode);
        var empty = await client.GetFromJsonAsync<JsonElement>(statusPath);
        Assert.Empty(empty.GetProperty("settings").GetProperty("categoryCodes").EnumerateArray());
        Assert.Empty(empty.GetProperty("categories").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("nextRunAt").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(runPath, null)).StatusCode);

        using var viewer = factory.CreateClient();
        viewer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("production", "ProductionViewer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(statusPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync(settingsPath, scoped)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync(runPath, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/u9-material-full-sync/by-code", new { materialCodes = new[] { "01040000001" } })).StatusCode);
    }

    [Fact]
    public async Task U9MaterialFullSyncStatusApi_RejectsCrossCompanyAndRevokedStorageAccess()
    {
        await using var isolated = new PdmApiFactory();
        using var operatorClient = isolated.CreateClient();
        const string root = "/api/u9-material-full-sync";
        const string actor = "material-scope-qa";
        const string role = "material-scope-qa-role";
        var repository = isolated.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetOrganizationDirectoryAsync(default)).Organizations;
        var company = companies[0].Id;
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "料品同步验收", "unused", Upton.Pdm.Domain.UserRole.Engineer, true,
            RoleCode: role, CompanyId: company), default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [], "admin", default);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var template = new Upton.Pdm.Domain.AuthorizationTemplate(role, "同步验收角色", "",
            [new(Upton.Pdm.Domain.PermissionCodes.StorageSettingsManage, ["company"])], role);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [.. settings.Templates, template] }, settings.Revision, default);
        operatorClient.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(actor, "Engineer"));
        operatorClient.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var request = new { autoSyncEnabled = false, scheduleTime = "02:00", syncIntervalHours = 24, referencePageSize = 1000, detailBatchSize = 50, categoryCodes = Array.Empty<string>() };
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync(root + "/status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync(root + "/progress")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.GetAsync(root + "/differences/" + Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.PutAsJsonAsync(root + "/settings", request)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await operatorClient.PostAsync(root + "/run", null)).StatusCode);
        operatorClient.DefaultRequestHeaders.Remove("X-Company-Id");
        operatorClient.DefaultRequestHeaders.Add("X-Company-Id", companies[1].Id.ToString());
        await AssertBlockedAsync(HttpStatusCode.Unauthorized);
        operatorClient.DefaultRequestHeaders.Remove("X-Company-Id");
        operatorClient.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.Key == role ? t with { Grants = [] } : t).ToArray()
        }, settings.Revision, default);
        await AssertBlockedAsync(HttpStatusCode.Forbidden);

        async Task AssertBlockedAsync(HttpStatusCode expected)
        {
            Assert.Equal(expected, (await operatorClient.GetAsync(root + "/status")).StatusCode);
            Assert.Equal(expected, (await operatorClient.GetAsync(root + "/progress")).StatusCode);
            Assert.Equal(expected, (await operatorClient.GetAsync(root + "/differences/" + Guid.NewGuid())).StatusCode);
            Assert.Equal(expected, (await operatorClient.PutAsJsonAsync(root + "/settings", request)).StatusCode);
            Assert.Equal(expected, (await operatorClient.PostAsync(root + "/run", null)).StatusCode);
            Assert.Equal(expected, (await operatorClient.PostAsJsonAsync(root + "/by-code", new { materialCodes = new[] { "01040000001" } })).StatusCode);
        }
    }

    [Fact]
    public async Task U9MaterialCodeSyncApi_ImportsUnmappedAndAllowsLocalClassification()
    {
        using var scope = factory.Services.CreateScope();
        var materials = scope.ServiceProvider.GetRequiredService<IMaterialRepository>();
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.example.test/U9", "01", "7", "pdm", "PDM",
            "protected:secret", U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", DateTimeOffset.UtcNow), default);
        var erp = factory.Services.GetRequiredService<TestU9OpenApiClient>();
        var writes = erp.PostCallCount;
        var code = "010400" + Guid.NewGuid().ToString("N")[..8];
        erp.QueryResult = new(0, null, [new("u9-id", code, "未映射辅料", U9CategoryCode: "0104", U9UnitCode: "001")]);
        var result = await client.PostAsJsonAsync("/api/u9-material-full-sync/by-code", new { materialCodes = new[] { code } });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal("Imported", Assert.Single((await result.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()).GetProperty("status").GetString());
        var imported = (await materials.FindMaterialByCodeAsync(code, default))!;
        Assert.Equal("Unclassified", imported.Kind.ToString());
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/materials/page?query={code}&categoryCode=0104");
        var visible = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(code, visible.GetProperty("materialCode").GetString());
        Assert.Equal("Unclassified", visible.GetProperty("kind").GetString());
        var body = new { kind = "Standard", expectedRowVersion = imported.RowVersion };
        using var viewer = factory.CreateClient();
        viewer.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken("production", "ProductionViewer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/materials/{imported.Id}/classify-u9", body)).StatusCode);

        var classified = await client.PostAsJsonAsync($"/api/materials/{imported.Id}/classify-u9", body);
        Assert.Equal(HttpStatusCode.OK, classified.StatusCode);
        var updated = await classified.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Standard", updated.GetProperty("kind").GetString());
        Assert.Equal("0104", updated.GetProperty("u9CategoryCode").GetString());
        Assert.Equal(code, updated.GetProperty("materialCode").GetString());

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/u9-material-full-sync/by-code", new { materialCodes = new[] { code } })).StatusCode);
        var after = (await materials.FindMaterialByCodeAsync(code, default))!;
        Assert.Equal(imported.Id, after.Id);
        Assert.Equal("Standard", after.Kind.ToString());
        Assert.Equal(writes, erp.PostCallCount);
    }

    [Fact]
    public async Task U9MaterialQueryApi_ReturnsSpecificationForCodeAndSpecificationValidation()
    {
        var settingsResponse = await client.PutAsJsonAsync("/api/u9-material-integration", new
        {
            baseUrl = "http://u9.example.test/U9",
            enterpriseCode = "01",
            organizationCode = "7",
            userCode = "pdm",
            clientId = "PDM",
            clientSecret = "query-secret",
            itemCreatePath = U9MaterialContract.CreatePath,
            itemQueryPath = U9MaterialContract.QueryPath,
            writeEnabled = false
        });
        Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);
        var fake = factory.Services.GetRequiredService<TestU9OpenApiClient>();
        fake.QueryResult = new U9ItemQueryResult(0, null,
            [new("u9-2001", "01020000002", "气缸", "CDQ2B32-100")]);

        var queryResponse = await client.GetAsync("/api/u9-material-query/01020000002");

        Assert.Equal(HttpStatusCode.OK, queryResponse.StatusCode);
        using var result = JsonDocument.Parse(await queryResponse.Content.ReadAsStringAsync());
        var item = Assert.Single(result.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("01020000002", item.GetProperty("u9ItemCode").GetString());
        Assert.Equal("CDQ2B32-100", item.GetProperty("u9Specification").GetString());
    }

    [Fact]
    public async Task U9BomQueryApi_UsesSavedOrganizationAndReturnsReadOnlyPreview()
    {
        var settingsResponse = await client.PutAsJsonAsync("/api/u9-material-integration", new
        {
            baseUrl = "http://u9.example.test/U9",
            enterpriseCode = "01",
            organizationCode = "7",
            userCode = "pdm",
            clientId = "PDM",
            clientSecret = "bom-query-secret",
            itemCreatePath = U9MaterialContract.CreatePath,
            itemQueryPath = U9MaterialContract.QueryPath,
            writeEnabled = false
        });
        Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);
        var fake = factory.Services.GetRequiredService<TestU9OpenApiClient>();
        fake.BomResult = new U9BomQueryResult(0, null,
        [
            new("1001", "03010000001", "测试设备", "V1", "7", "昆山工厂", 0, 1, "001", "个",
                null, null, 2, 0, 1, "ASM-001", "测试BOM", null, false, 0, 0,
                [new(10, "2001", "01020000057", "阀岛", null, 2m, "001", "个", 1m,
                    0, true, null, null, null, null, 0, 0, false, false)])
        ]);

        var response = await client.PostAsJsonAsync("/api/u9-boms/query", new
        {
            itemCode = "03010000001",
            bomVersionCode = "V1",
            lot = 1,
            productUomCode = "001"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(U9BomContract.QueryPath, result.RootElement.GetProperty("queryPath").GetString());
        Assert.False(result.RootElement.GetProperty("requestPreview").GetString()!.Contains("token", StringComparison.OrdinalIgnoreCase));
        var bom = Assert.Single(result.RootElement.GetProperty("result").GetProperty("boms").EnumerateArray());
        Assert.Equal("03010000001", bom.GetProperty("itemCode").GetString());
        Assert.Equal("01020000057", Assert.Single(bom.GetProperty("components").EnumerateArray()).GetProperty("itemCode").GetString());
        using var payload = JsonDocument.Parse(fake.LastBomPayload);
        var request = Assert.Single(payload.RootElement.EnumerateArray());
        Assert.Equal("7", request.GetProperty("Org").GetProperty("Code").GetString());
        Assert.Equal("03010000001", request.GetProperty("ItemMaster").GetProperty("Code").GetString());
        Assert.Equal("V1", request.GetProperty("BOMVersionCode").GetString());
    }

    [Fact]
    public async Task U9BomWriteApi_UsesFixedA1AndOnlyAppendsDuringModify()
    {
        var settingsResponse = await client.PutAsJsonAsync("/api/u9-material-integration", new
        {
            baseUrl = "http://u9.example.test/U9",
            enterpriseCode = "01",
            organizationCode = "7",
            userCode = "pdm",
            clientId = "PDM",
            clientSecret = "bom-write-secret",
            itemCreatePath = U9MaterialContract.CreatePath,
            itemQueryPath = U9MaterialContract.QueryPath,
            writeEnabled = true
        });
        Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);
        var fake = factory.Services.GetRequiredService<TestU9OpenApiClient>();
        fake.BomResults.Clear();
        fake.BomResult = new(0, null, []);
        fake.BusinessResult = new(0, null, [new(true, null, "bom-1", "TEST-BOM")]);

        object Command(int operation, params object[] components) => new
        {
            operation,
            itemCode = "02010003168",
            bomVersionCode = "A1",
            productUomCode = "001",
            lot = 1,
            explain = "PLM受控接口测试",
            components
        };

        object Component(int sequence, string itemCode, decimal usageQty) =>
            new { sequence, itemCode, usageQty, issueUomCode = "001", parentQty = 1m };

        U9BomReference Existing(string? marker, IReadOnlyList<U9BomComponentReference> components, string? explain = null) => new(
            "bom-1", "02010003168", "测试母件", "A1", "7", "测试组织", 0, 1, "001", "个",
            null, null, 0, 0, 0, null, explain ?? "PLM受控接口测试", null, false, 0, 0,
            components, marker);

        U9BomComponentReference ExistingComponent(int sequence, string itemCode, decimal usageQty) =>
            new(sequence, $"id-{sequence}", itemCode, "测试子件", null, usageQty, "001", "个", 1m,
                0, true, null, null, null, null, 0, 0, false, false)
            { UsageQtyType = 1, IsSpecialUseItem = true, IsIssueOrgFixed = true, IssueOrgCode = "7", IsCharge = true, CostElementCode = "No101" };

        async Task<JsonDocument> PreviewAsync(object command)
        {
            var response = await client.PostAsJsonAsync("/api/u9-boms/write-preview", command);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
            return JsonDocument.Parse(body);
        }

        async Task<JsonDocument> ExecuteAsync(object command, JsonDocument preview)
        {
            var response = await client.PostAsJsonAsync("/api/u9-boms/write-execute", new
            {
                command,
                requestSha256 = preview.RootElement.GetProperty("requestSha256").GetString(),
                confirmation = preview.RootElement.GetProperty("requiredConfirmation").GetString()
            });
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
            return JsonDocument.Parse(body);
        }

        var originalComponent = Component(10, "01020000057", 2m);
        using var createPreview = await PreviewAsync(Command((int)U9BomWriteOperation.Create, originalComponent));
        Assert.Equal(U9BomContract.CreatePath, createPreview.RootElement.GetProperty("path").GetString());
        Assert.Equal(1, createPreview.RootElement.GetProperty("addedComponentCount").GetInt32());
        Assert.Equal(0, createPreview.RootElement.GetProperty("retainedHistoricalComponentCount").GetInt32());
        using var createPayload = JsonDocument.Parse(createPreview.RootElement.GetProperty("requestPreview").GetString()!);
        var marker = Assert.Single(createPayload.RootElement.EnumerateArray()).GetProperty("OtherID").GetString()!;
        var stampedExplain = Assert.Single(createPayload.RootElement.EnumerateArray()).GetProperty("Explain").GetString()!;
        Assert.StartsWith("pdm-bom-", marker);
        Assert.Contains($"[PDM:{marker}]", stampedExplain, StringComparison.OrdinalIgnoreCase);
        // Confirm absence during request preparation and again immediately before writing.
        fake.BomResults.Enqueue(new(0, null, []));
        fake.BomResults.Enqueue(new(0, null, []));
        var baseline = Existing(null, [ExistingComponent(10, "01020000057", 2m)], stampedExplain);
        fake.BomResults.Enqueue(new(0, null, [baseline]));
        using var createExecution = await ExecuteAsync(Command((int)U9BomWriteOperation.Create, originalComponent), createPreview);
        Assert.Equal(U9BomContract.CreatePath, fake.LastPostPath);
        Assert.Single(createExecution.RootElement.GetProperty("verification").GetProperty("boms").EnumerateArray());

        fake.BomResult = new(0, null, [baseline]);
        var appendedComponent = Component(20, "01020000058", 1m);
        using var modifyPreview = await PreviewAsync(Command((int)U9BomWriteOperation.Modify, appendedComponent));
        Assert.Equal(U9BomContract.ModifyPath, modifyPreview.RootElement.GetProperty("path").GetString());
        Assert.Equal(1, modifyPreview.RootElement.GetProperty("addedComponentCount").GetInt32());
        Assert.Equal(1, modifyPreview.RootElement.GetProperty("retainedHistoricalComponentCount").GetInt32());
        using var modifyPayload = JsonDocument.Parse(modifyPreview.RootElement.GetProperty("requestPreview").GetString()!);
        var modifyRow = Assert.Single(modifyPayload.RootElement.EnumerateArray());
        var appendedPayload = Assert.Single(modifyRow.GetProperty("BOMComponents").EnumerateArray());
        Assert.Equal(20, appendedPayload.GetProperty("Sequence").GetInt32());
        var afterAppend = Existing(null,
            [ExistingComponent(10, "01020000057", 2m), ExistingComponent(20, "01020000058", 1m)], stampedExplain);
        fake.BomResults.Enqueue(new(0, null, [baseline]));
        fake.BomResults.Enqueue(new(0, null, [baseline]));
        fake.BomResults.Enqueue(new(0, null, [afterAppend]));
        using var modifyExecution = await ExecuteAsync(Command((int)U9BomWriteOperation.Modify, appendedComponent), modifyPreview);
        Assert.Equal(U9BomContract.ModifyPath, fake.LastPostPath);
        Assert.Equal(2, modifyExecution.RootElement.GetProperty("verification").GetProperty("boms")[0].GetProperty("components").GetArrayLength());

        var changedExistingResponse = await client.PostAsJsonAsync("/api/u9-boms/write-preview",
            Command((int)U9BomWriteOperation.Modify, Component(10, "01020000057", 3m)));
        Assert.Equal(HttpStatusCode.BadRequest, changedExistingResponse.StatusCode);
        Assert.Contains("原有项次10不能修改", await changedExistingResponse.Content.ReadAsStringAsync());

        var deleteCommand = new
        {
            operation = (int)U9BomWriteOperation.Delete,
            itemCode = "02010003168",
            bomVersionCode = "A1",
            productUomCode = "001",
            lot = 1,
            components = Array.Empty<object>()
        };
        var deleteResponse = await client.PostAsJsonAsync("/api/u9-boms/write-preview", deleteCommand);
        Assert.Equal(HttpStatusCode.BadRequest, deleteResponse.StatusCode);
        Assert.Contains("禁止删除整张BOM", await deleteResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task MaterialApi_CreatesApprovesAndListsPreviewTask()
    {
        await ConfigureReadOnlyU9Async();
        const string newBrand = "API-CREATE-BRAND-REVIEW";
        var createdResponse = await client.PostAsJsonAsync("/api/materials", new
        {
            name = "API测试电气件",
            kind = "Electrical",
            supplyMode = "Purchase",
            unitCode = "001",
            specification = "M12",
            brand = "  api-create-brand-review  "
        });
        Assert.Equal(HttpStatusCode.OK, createdResponse.StatusCode);
        using var created = JsonDocument.Parse(await createdResponse.Content.ReadAsStringAsync());
        var materialId = created.RootElement.GetProperty("id").GetGuid();
        var rowVersion = created.RootElement.GetProperty("rowVersion").GetInt64();
        var materialCode = created.RootElement.GetProperty("materialCode").GetString()!;
        Assert.StartsWith("0101", materialCode);
        Assert.Equal(11, materialCode.Length);
        Assert.Equal(0, created.RootElement.GetProperty("referenceCount").GetInt32());
        Assert.Equal(newBrand, created.RootElement.GetProperty("brand").GetString());
        Assert.Equal("Draft", created.RootElement.GetProperty("approvalStatus").GetString());
        var before = await client.GetFromJsonAsync<List<MaterialBrand>>("/api/material-brands/");
        Assert.DoesNotContain(before!, brand => brand.Name == newBrand);
        var stale = await client.PostAsync($"/api/materials/{materialId}/approve?expectedRowVersion={rowVersion + 1}", null);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var again = await client.GetFromJsonAsync<List<MaterialBrand>>("/api/material-brands/");
        Assert.DoesNotContain(again!, brand => brand.Name == newBrand);

        var approvedResponse = await client.PostAsync($"/api/materials/{materialId}/approve?expectedRowVersion={rowVersion}", null);
        Assert.Equal(HttpStatusCode.OK, approvedResponse.StatusCode);
        using var approved = JsonDocument.Parse(await approvedResponse.Content.ReadAsStringAsync());
        Assert.Equal("0101", approved.RootElement.GetProperty("material").GetProperty("u9CategoryCode").GetString());
        Assert.Equal("PreviewReady", approved.RootElement.GetProperty("task").GetProperty("status").GetString());
        var after = await client.GetFromJsonAsync<List<MaterialBrand>>("/api/material-brands/");
        Assert.Single(after!, brand => brand.Name == newBrand && brand.IsActive);

        var tasksResponse = await client.GetAsync("/api/material-sync-tasks");
        Assert.Equal(HttpStatusCode.OK, tasksResponse.StatusCode);
        using var tasks = JsonDocument.Parse(await tasksResponse.Content.ReadAsStringAsync());
        Assert.Contains(tasks.RootElement.EnumerateArray(), item =>
            item.GetProperty("materialId").GetGuid() == materialId
            && item.GetProperty("payloadJson").GetString()!.Contains("\"MainItemCategory\""));
    }

    [Fact]
    public async Task MaterialRemovalReadinessApi_ReturnsClosedU9ReferenceGate()
    {
        await ConfigureReadOnlyU9Async();
        var createdResponse = await client.PostAsJsonAsync("/api/materials", new
        {
            name = $"删除预检-{Guid.NewGuid():N}",
            kind = "Electrical",
            supplyMode = "Purchase",
            unitCode = "001",
            specification = "M12",
            brand = "API-READINESS"
        });
        Assert.Equal(HttpStatusCode.OK, createdResponse.StatusCode);
        using var created = JsonDocument.Parse(await createdResponse.Content.ReadAsStringAsync());
        var materialId = created.RootElement.GetProperty("id").GetGuid();

        var response = await client.GetAsync($"/api/materials/{materialId}/removal-readiness");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var readiness = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, readiness.RootElement.GetProperty("pdmReferenceCount").GetInt32());
        Assert.True(readiness.RootElement.GetProperty("isPdmMaster").GetBoolean());
        Assert.True(readiness.RootElement.GetProperty("localDeletePreconditionsPassed").GetBoolean());
        Assert.False(readiness.RootElement.GetProperty("u9ReferenceCheckAvailable").GetBoolean());
        Assert.False(readiness.RootElement.GetProperty("synchronizedDeleteAvailable").GetBoolean());
    }

    [Fact]
    public async Task MaterialApi_EditsApprovedUnconfirmedMaterialAndSupersedesOldPreview()
    {
        await ConfigureReadOnlyU9Async();
        var createdResponse = await client.PostAsJsonAsync("/api/materials", new
        {
            name = "API待变更气缸",
            kind = "Standard",
            categoryCode = "0102",
            supplyMode = "Purchase",
            unitCode = "001",
            specification = "CDQ2B32",
            brand = "API-CHANGE"
        });
        using var created = JsonDocument.Parse(await createdResponse.Content.ReadAsStringAsync());
        var materialId = created.RootElement.GetProperty("id").GetGuid();
        var rowVersion = created.RootElement.GetProperty("rowVersion").GetInt64();
        var materialCode = created.RootElement.GetProperty("materialCode").GetString();
        var approvedResponse = await client.PostAsync($"/api/materials/{materialId}/approve?expectedRowVersion={rowVersion}", null);
        using var approved = JsonDocument.Parse(await approvedResponse.Content.ReadAsStringAsync());
        var approvedVersion = approved.RootElement.GetProperty("material").GetProperty("rowVersion").GetInt64();
        var oldTaskId = approved.RootElement.GetProperty("task").GetProperty("id").GetGuid();

        var changeResponse = await client.PostAsJsonAsync($"/api/materials/{materialId}/change", new
        {
            materialCode,
            name = "API待变更气缸新名称",
            kind = "Standard",
            categoryCode = "0102",
            supplyMode = "Purchase",
            unitCode = "001",
            specification = "CDQ2B32-100",
            brand = "API-CHANGE",
            expectedRowVersion = approvedVersion
        });

        Assert.True(changeResponse.IsSuccessStatusCode, await changeResponse.Content.ReadAsStringAsync());
        using var changed = JsonDocument.Parse(await changeResponse.Content.ReadAsStringAsync());
        Assert.Equal("Create", changed.RootElement.GetProperty("task").GetProperty("operation").GetString());
        Assert.Equal("API待变更气缸新名称", changed.RootElement.GetProperty("material").GetProperty("name").GetString());
        var tasksResponse = await client.GetAsync("/api/material-sync-tasks");
        using var tasks = JsonDocument.Parse(await tasksResponse.Content.ReadAsStringAsync());
        var oldTask = Assert.Single(tasks.RootElement.EnumerateArray(), item => item.GetProperty("id").GetGuid() == oldTaskId);
        Assert.Equal("Superseded", oldTask.GetProperty("status").GetString());
    }

    [Fact]
    public async Task MaterialApi_DeletesMaterialBeforeConfirmedU9Write()
    {
        await ConfigureReadOnlyU9Async();
        var createdResponse = await client.PostAsJsonAsync("/api/materials", new
        {
            name = "API待删除料品",
            kind = "Electrical",
            supplyMode = "Purchase",
            unitCode = "001",
            specification = "DELETE-01",
            brand = "API-LOCAL-DELETE"
        });
        using var created = JsonDocument.Parse(await createdResponse.Content.ReadAsStringAsync());
        var materialId = created.RootElement.GetProperty("id").GetGuid();
        var rowVersion = created.RootElement.GetProperty("rowVersion").GetInt64();
        var approvedResponse = await client.PostAsync($"/api/materials/{materialId}/approve?expectedRowVersion={rowVersion}", null);
        using var approved = JsonDocument.Parse(await approvedResponse.Content.ReadAsStringAsync());
        var approvedVersion = approved.RootElement.GetProperty("material").GetProperty("rowVersion").GetInt64();

        var deleteResponse = await client.DeleteAsync($"/api/materials/{materialId}?expectedRowVersion={approvedVersion}");

        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        using var deleted = JsonDocument.Parse(await deleteResponse.Content.ReadAsStringAsync());
        Assert.True(deleted.RootElement.GetProperty("deleted").GetBoolean());
        Assert.False(deleted.RootElement.GetProperty("archived").GetBoolean());
        var materialsResponse = await client.GetAsync($"/api/materials?includeArchived=true&query={Uri.EscapeDataString("API待删除料品")}");
        using var remaining = JsonDocument.Parse(await materialsResponse.Content.ReadAsStringAsync());
        Assert.Empty(remaining.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task MaterialApi_DeletesU9ThenVerifiesAbsenceBeforeDeletingPdm()
    {
        var settingsResponse = await client.PutAsJsonAsync("/api/u9-material-integration", new
        {
            baseUrl = "http://u9.example.test/U9",
            enterpriseCode = "01",
            organizationCode = "7",
            userCode = "pdm",
            clientId = "PDM",
            clientSecret = "delete-secret",
            itemCreatePath = U9MaterialContract.CreatePath,
            itemQueryPath = U9MaterialContract.QueryPath,
            itemModifyPath = U9MaterialContract.ModifyPath,
            itemDeletePath = U9MaterialContract.DeletePath,
            writeEnabled = true
        });
        Assert.True(settingsResponse.IsSuccessStatusCode, await settingsResponse.Content.ReadAsStringAsync());

        var fake = factory.Services.GetRequiredService<TestU9OpenApiClient>();
        fake.QueryResults.Clear();
        fake.QueryResult = new U9ItemQueryResult(0, null, []);
        var createdResponse = await client.PostAsJsonAsync("/api/materials", new
        {
            name = $"API同步删除-{Guid.NewGuid():N}",
            kind = "Electrical",
            supplyMode = "Purchase",
            unitCode = "001",
            specification = "M18",
            brand = "API-U9-DELETE"
        });
        Assert.True(createdResponse.IsSuccessStatusCode, await createdResponse.Content.ReadAsStringAsync());
        using var created = JsonDocument.Parse(await createdResponse.Content.ReadAsStringAsync());
        var materialId = created.RootElement.GetProperty("id").GetGuid();
        var rowVersion = created.RootElement.GetProperty("rowVersion").GetInt64();
        var materialCode = created.RootElement.GetProperty("materialCode").GetString()!;

        fake.QueryResults.Enqueue(new U9ItemQueryResult(0, null, [new("12345", materialCode)]));
        fake.QueryResults.Enqueue(new U9ItemQueryResult(0, null, []));
        fake.BusinessResult = new U9BusinessBatchResult(0, null, [new(true, null, "12345", materialCode)]);

        var readinessResponse = await client.GetAsync($"/api/materials/{materialId}/removal-readiness");
        using var readiness = JsonDocument.Parse(await readinessResponse.Content.ReadAsStringAsync());
        Assert.True(readiness.RootElement.GetProperty("synchronizedDeleteAvailable").GetBoolean());

        var deleteResponse = await client.DeleteAsync($"/api/materials/{materialId}?expectedRowVersion={rowVersion}");

        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        Assert.Equal(U9MaterialContract.DeletePath, fake.LastPostPath);
        using var payload = JsonDocument.Parse(fake.LastPostPayload);
        Assert.Equal(materialCode, payload.RootElement[0].GetProperty("Code").GetString());
        Assert.Equal(12345, payload.RootElement[0].GetProperty("ID").GetInt64());
    }

    [Fact]
    public async Task MaterialSyncApi_QueriesBeforeCreatingAndReturnsCompletedTask()
    {
        var settingsResponse = await client.PutAsJsonAsync("/api/u9-material-integration", new
        {
            baseUrl = "http://u9.example.test/U9",
            enterpriseCode = "01",
            organizationCode = "7",
            userCode = "pdm",
            clientId = "PDM",
            clientSecret = "execute-secret",
            itemCreatePath = U9MaterialContract.CreatePath,
            itemQueryPath = U9MaterialContract.QueryPath,
            writeEnabled = true
        });
        Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);

        var createdResponse = await client.PostAsJsonAsync("/api/materials", new
        {
            name = "API同步测试电气件",
            kind = "Electrical",
            supplyMode = "Purchase",
            unitCode = "001",
            specification = "M12",
            brand = "API-SYNC"
        });
        using var created = JsonDocument.Parse(await createdResponse.Content.ReadAsStringAsync());
        var materialId = created.RootElement.GetProperty("id").GetGuid();
        var rowVersion = created.RootElement.GetProperty("rowVersion").GetInt64();
        var materialCode = created.RootElement.GetProperty("materialCode").GetString()!;
        var approvedResponse = await client.PostAsync($"/api/materials/{materialId}/approve?expectedRowVersion={rowVersion}", null);
        using var approved = JsonDocument.Parse(await approvedResponse.Content.ReadAsStringAsync());
        var taskId = approved.RootElement.GetProperty("task").GetProperty("id").GetGuid();

        var fake = factory.Services.GetRequiredService<TestU9OpenApiClient>();
        fake.QueryResults.Clear();
        fake.QueryResults.Enqueue(new U9ItemQueryResult(0, null, []));
        fake.QueryResults.Enqueue(new U9ItemQueryResult(0, null,
            [new U9ItemReference("u9-1001", materialCode, "API同步测试电气件", "M12", "0101", null, "001")
            {
                U9Brand = "API-SYNC",
                CreationAttributes = new Dictionary<string, string?>
                {
                    ["ItemFormAttribute"] = "9", ["IsPurchaseEnable"] = "true", ["IsBuildEnable"] = "true",
                    ["IsOutsideOperationEnable"] = "true", ["IsMRPEnable"] = "true", ["IsBOMEnable"] = "true",
                    ["IsSalesEnable"] = "true", ["IsInventoryEnable"] = "true", ["IsVarRatio"] = "true",
                    ["Effective.IsEffective"] = "true", ["CostCurrency.Code"] = "C001",
                    ["InventoryInfo.PurchaseControlMode"] = "1", ["InventoryInfo.TurnOverRate"] = "0",
                    ["InventoryInfo.LotControlMode"] = "2", ["InventoryInfo.IsBalanceByProject"] = "true",
                    ["InventoryInfo.IsInvCalculateBySeiban"] = "true", ["MrpInfo.MRPPlanningType"] = "1",
                    ["MrpInfo.ForecastContorlType"] = "1", ["MrpInfo.IsTraceRequirement"] = "true",
                    ["MrpInfo.IsControlByDC"] = "true", ["MrpInfo.DemandRule"] = "0",
                    ["MfgInfo.IsInheritBomMasterNo"] = "true", ["MfgInfo.DesignationRule"] = "1",
                    ["MfgInfo.IsExpandByOrder"] = "true", ["MfgInfo.BuildShrinkageRate"] = "1",
                    ["PurchaseInfo.IsNeedRequest"] = "true", ["PurchaseInfo.ReceiptModeAllowModify"] = "true",
                    ["PurchaseInfo.IsPUTradePathModify"] = "true", ["PurchaseInfo.IsPURtnTradePathModify"] = "true",
                    ["PurchaseInfo.BudgetControlType"] = "1",
                    ["SaleInfo.IsReturnable"] = "true", ["SaleInfo.IsRMAAllowModify"] = "true",
                    ["SaleInfo.IsSDTradePathModify"] = "true", ["SaleInfo.IsSDRtnTradePathModify"] = "true",
                    ["SaleInfo.SupplySource"] = "4", ["SaleInfo.DemandTransType"] = "4", ["SaleInfo.SupplyOrg.Code"] = "7"
                }
            }]));
        fake.BusinessResult = new U9BusinessBatchResult(0, null, [new(true, null, "u9-1001", materialCode)]);
        const string syncOperator = "sync-operator";
        await ApiTestAuthorization.EnsureUserAsync(factory.Services.GetRequiredService<IPdmRepository>(),
            new(Guid.NewGuid(), syncOperator, "同步执行员", "unused", Upton.Pdm.Domain.UserRole.Administrator, true), default);
        using var operatorClient = factory.CreateClient();
        operatorClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(syncOperator, "Administrator"));
        var executeResponse = await operatorClient.PostAsync($"/api/material-sync-tasks/{taskId}/execute", null);

        Assert.Equal(HttpStatusCode.OK, executeResponse.StatusCode);
        using var result = JsonDocument.Parse(await executeResponse.Content.ReadAsStringAsync());
        Assert.True(result.RootElement.GetProperty("created").GetBoolean());
        Assert.Equal("Succeeded", result.RootElement.GetProperty("task").GetProperty("status").GetString());
        Assert.Equal(syncOperator, result.RootElement.GetProperty("task").GetProperty("completedBy").GetString());
        var history = await client.GetFromJsonAsync<JsonElement>("/api/material-sync-tasks?ordinaryOnly=true");
        var completed = Assert.Single(history.EnumerateArray(), task => task.GetProperty("id").GetGuid() == taskId);
        Assert.Equal(syncOperator, completed.GetProperty("completedBy").GetString());
        Assert.Equal("u9-1001", result.RootElement.GetProperty("material").GetProperty("u9ItemId").GetString());
        Assert.True(fake.QueryCallCount >= 2);
        Assert.True(fake.PostCallCount >= 1);
    }

    [Fact]
    public async Task MaterialCategoryApi_MaintainsU9TreeAndGeneratesConfiguredCode()
    {
        await ConfigureReadOnlyU9Async();
        var categoryResponse = await client.PostAsJsonAsync("/api/material-categories", new
        {
            code = "010401",
            name = "劳保用品",
            parentCode = "0104",
            pdmKind = "Electrical",
            defaultSupplyMode = "Purchase",
            allowCreate = true,
            isVisible = true,
            isActive = true,
            numberPrefix = "LB-",
            sequenceLength = 7,
            counterScope = "labor-protection",
            sortOrder = 10401
        });
        Assert.True(categoryResponse.IsSuccessStatusCode, await categoryResponse.Content.ReadAsStringAsync());

        var calibrationResponse = await client.PutAsJsonAsync("/api/material-categories/010401/counter", new
        {
            lastMaterialCode = "LB-1000041"
        });
        Assert.True(calibrationResponse.IsSuccessStatusCode, await calibrationResponse.Content.ReadAsStringAsync());

        var materialResponse = await client.PostAsJsonAsync("/api/materials", new
        {
            name = "API防护手套",
            kind = "Electrical",
            categoryCode = "010401",
            supplyMode = "Purchase",
            unitCode = "001",
            specification = "GLOVE-01",
            brand = "API-GLOVE"
        });
        Assert.True(materialResponse.IsSuccessStatusCode, await materialResponse.Content.ReadAsStringAsync());
        using var material = JsonDocument.Parse(await materialResponse.Content.ReadAsStringAsync());
        Assert.Equal("LB-1000042", material.RootElement.GetProperty("materialCode").GetString());
        Assert.Equal("010401", material.RootElement.GetProperty("categoryCode").GetString());

        var searchResponse = await client.GetAsync("/api/materials?query=LB-1000042");
        Assert.True(searchResponse.IsSuccessStatusCode, await searchResponse.Content.ReadAsStringAsync());
        using var search = JsonDocument.Parse(await searchResponse.Content.ReadAsStringAsync());
        Assert.Single(search.RootElement.EnumerateArray());
    }

    private async Task ConfigureReadOnlyU9Async()
    {
        var response = await client.PutAsJsonAsync("/api/u9-material-integration", new
        {
            baseUrl = "http://u9.example.test/U9",
            enterpriseCode = "01",
            organizationCode = "7",
            userCode = "pdm",
            clientId = "PDM",
            clientSecret = "query-secret",
            itemCreatePath = U9MaterialContract.CreatePath,
            itemQueryPath = U9MaterialContract.QueryPath,
            writeEnabled = false
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var fake = factory.Services.GetRequiredService<TestU9OpenApiClient>();
        fake.QueryResults.Clear();
        fake.QueryResult = new U9ItemQueryResult(0, null, []);
    }

    private static string CreateToken(string username, string role)
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")),
            SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            "upton-pdm",
            "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role)],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
