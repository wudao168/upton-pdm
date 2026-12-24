using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class StockedMaterialApiTests
{
    [Fact]
    public async Task MaterialPickerPagesKeepReadPermissionAndApplyTheirOwnEligibility()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        const string bom = "/api/materials/page?picker=bomReference&bomKind=Standard&query=ADN-32";
        const string stocked = "/api/materials/page?picker=stockedMaterial&query=ADN-32";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(bom)).StatusCode);

        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.IsActive).Id;
        const string actor = "picker-engineer";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "选料测试", "unused", UserRole.Engineer, true, CompanyId: company), default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [], "admin", default);
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        Authenticate(client, actor, "Engineer");
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(template => template.RoleCode != "Engineer" ? template : template with
            {
                Grants = template.Grants.Where(grant => grant.Permission is not (PermissionCodes.MaterialView
                    or PermissionCodes.BomEdit or PermissionCodes.StandardLibraryView)).ToArray()
            }).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(stocked)).StatusCode);

        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", PermissionCodes.MaterialView);
        var materials = factory.Services.GetRequiredService<IMaterialRepository>();
        var category = (await materials.FindCategoryAsync("0102", default))!;
        var now = DateTimeOffset.UtcNow;
        const string prefixCode = "01020000991";
        const string exactCode = "01020000992";
        foreach (var (code, model, confirmed) in new[] { (prefixCode, "ADN-32-25", true), (exactCode, "ADN-32", false) })
            await materials.CreateMaterialAsync(new(Guid.NewGuid(), code, "测试气缸", MaterialKind.Standard, MaterialSupplyMode.Purchase,
                "001", model, null, null, "FESTO", null, null, null, null, MaterialApprovalStatus.Approved, actor, now,
                "0102", null, code, MaterialSyncStatus.Succeeded, actor, now, actor, now, 1, "0102", U9SyncConfirmed: confirmed), category, default);
        var bomPage = await client.GetFromJsonAsync<JsonElement>(bom + "&pageSize=1&sortBy=materialCode&sortOrder=asc&brand=FES");
        Assert.Equal(2, bomPage.GetProperty("total").GetInt32());
        Assert.Equal(exactCode, bomPage.GetProperty("items")[0].GetProperty("materialCode").GetString());
        Assert.Equal("FESTO", bomPage.GetProperty("brandOptions")[0].GetString());
        var stockedPage = await client.GetFromJsonAsync<JsonElement>(stocked + "&pageSize=1&brand=FESTO");
        Assert.Equal(1, stockedPage.GetProperty("total").GetInt32());
        Assert.Equal(prefixCode, stockedPage.GetProperty("items")[0].GetProperty("materialCode").GetString());
    }

    [Fact]
    public async Task RemovalDoesNotReturnSuccessOrDeleteMembershipWhenU9CannotBeReadBack()
    {
        using var factory = new PdmApiFactory(); using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.IsActive).Id;
        await repository.CreateUserAsync(new(Guid.NewGuid(), "cancel-admin", "取消常备管理员", "unused", UserRole.Administrator, true, CompanyId: company), default);
        await repository.SetUserCompanyScopeAsync("cancel-admin", company, false, [], "admin", default);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Administrator", PermissionCodes.StockManage);
        var materials = factory.Services.GetRequiredService<IMaterialRepository>();
        var config = await materials.GetIntegrationConfigurationAsync(default);
        await materials.SaveIntegrationConfigurationAsync(config with { BaseUrl = "http://u9.test", ClientSecretCiphertext = "protected:test", WriteEnabled = true }, default);
        var now = DateTimeOffset.UtcNow;
        var material = await materials.CreateMaterialAsync(new(Guid.NewGuid(), "01020009211", "取消常备测试", MaterialKind.Standard, MaterialSupplyMode.Purchase,
            "001", "M1", null, null, "品牌", null, null, null, null, MaterialApprovalStatus.Approved, "admin", now,
            "0102", "u9-item", "01020009211", MaterialSyncStatus.Succeeded, "admin", now, "admin", now, 1, "0102", U9SyncConfirmed: true),
            (await materials.FindCategoryAsync("0102", default))!, default);
        var scope = new StockedMaterialScope(company, config.EnterpriseCode, config.OrganizationCode);
        var store = factory.Services.GetRequiredService<IStockedMaterialStore>();
        await store.SaveAsync(new(scope, 0, new(), [new(StandardLibraryDefaults.UncategorizedId, material.Id, "admin", now)],
            [new(material.Id, new(config.EnterpriseCode, config.OrganizationCode, material.MaterialCode, 15, 50, true, "001", "个", now))]), 0, default);
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString()); Authenticate(client, "cancel-admin", "Administrator");
        var response = await client.DeleteAsync($"/api/stocked-materials/{material.Id}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("U9C未返回唯一", await response.Content.ReadAsStringAsync());
        var retained = await store.ReadAsync(scope, default);
        Assert.Single(retained.Memberships); Assert.Equal(15, Assert.Single(retained.Snapshots).Plan!.SafetyStockQuantity);
        Assert.Equal(0, factory.Services.GetRequiredService<TestU9OpenApiClient>().PostCallCount);
    }

    [Fact]
    public async Task EndpointsEnforceAuthenticationAndManagementAndReturnDefaultSettings()
    {
        using var factory = new PdmApiFactory(); using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/stocked-materials/")).StatusCode);
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.IsActive).Id;
        foreach (var (username, role) in new[] { ("stock-admin", UserRole.Administrator), ("stock-engineer", UserRole.Engineer) })
        {
            await repository.CreateUserAsync(new(Guid.NewGuid(), username, username, "unused", role, true, CompanyId: company), default);
            await repository.SetUserCompanyScopeAsync(username, company, false, [], "admin", default);
        }
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", PermissionCodes.StockView);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Administrator", PermissionCodes.StockManage, PermissionCodes.StockSettingsManage);
        Authenticate(client, "stock-engineer", "Engineer");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/stocked-materials/")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/stocked-materials/memberships", new { categoryIds = new[] { Guid.NewGuid() }, materialIds = new[] { Guid.NewGuid() } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/stocked-materials/settings")).StatusCode);
        Authenticate(client, "stock-admin", "Administrator");
        var view = await client.GetFromJsonAsync<JsonElement>("/api/stocked-materials/settings");
        Assert.Equal(240, view.GetProperty("settings").GetProperty("syncIntervalMinutes").GetInt32());
        Assert.True(view.GetProperty("settings").GetProperty("useStandardAssistant").GetBoolean());
        var invalid = await client.PutAsJsonAsync("/api/stocked-materials/settings", new { settings = new { syncIntervalMinutes = 0, notifyLowStock = false, useStandardAssistant = true, recipients = Array.Empty<string>() }, expectedRowVersion = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("回读间隔", await invalid.Content.ReadAsStringAsync());
    }
    [Fact]
    public async Task CyclesRequireIndependentCompanyAccessAndExcludeOtherScopesAndCosts()
    {
        using var factory = new PdmApiFactory(); using var client = factory.CreateClient();
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repo.GetOrganizationDirectoryAsync(default)).Organizations.First(x => x.IsActive).Id;
        const string actor = "stock-cycle-test";
        await repo.CreateUserAsync(new(Guid.NewGuid(), actor, "统计测试", "unused", UserRole.Engineer, true, CompanyId:company), default);
        await repo.SetUserCompanyScopeAsync(actor, company, false, [], "admin", default);
        await ApiTestAuthorization.GrantRoleAsync(repo, "Engineer", PermissionCodes.StockPurchaseCycleView);
        var config = await factory.Services.GetRequiredService<IMaterialRepository>().GetIntegrationConfigurationAsync(default);
        var scope = new StockedMaterialScope(company,config.EnterpriseCode,config.OrganizationCode);
        var store = factory.Services.GetRequiredService<IStockedMaterialStore>();
        using var serviceScope = factory.Services.CreateScope();
        var purchases = serviceScope.ServiceProvider.GetRequiredService<IPurchaseAnalysisStore>();
        var now = DateTimeOffset.UtcNow;
        var day = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(8)).Date);
        var items = Enumerable.Range(1,607).Select(i=>new StockedManagementMaterial(Guid.NewGuid(),"010402"+i,"周期测试",null,null,"001","010402","工具",null)).ToArray();
        Assert.True(await store.SaveAsync(new(scope,0,new(),
            items.Select(m=>new StandardLibraryMembership(StandardLibraryDefaults.UncategorizedId,m.Id,actor,now)).ToArray(),
            items.Select(m=>new StockedMaterialSnapshot(m.Id,new(scope.EnterpriseCode,scope.OrganizationCode,m.MaterialCode,15,50,true,"001","个",now), StockQuantity:10)).ToArray(),
            ManagementMaterials:items),0,default));
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        Authenticate(client,actor,"Engineer");
        const string listRoute = "/api/stocked-materials/?pageSize=1";
        const string purchaseRoute = "/api/purchase-analysis/query";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(purchaseRoute, new PurchaseAnalysisFilter())).StatusCode);
        async Task<JsonElement> ReadList() => await client.GetFromJsonAsync<JsonElement>(listRoute);
        async Task<string?> Reason() => (await ReadList()).GetProperty("cycles").GetProperty("insufficientReason").GetString();
        Assert.Contains("当前组织不在采购采集范围", await Reason());
        await purchases.SaveSettingsAsync(company,new(0,["another"]),default);
        await purchases.ReplaceAsync(company,1,new(new(now,now,day.AddYears(-2),day,CollectedOrganizations:["another"]),[]),default);
        await purchases.SaveSettingsAsync(company,new(1,[scope.OrganizationCode, "another"]),default);
        Assert.Contains("当前组织尚未完成采购采集", await Reason());
        await purchases.FailureAsync(company, now, "无法连接U9C，请检查服务器网络和U9C服务状态。", default);
        Assert.Contains("最近一次采购采集失败。无法连接U9C", await Reason());
        await purchases.ReplaceAsync(company,2,new(new(now,now,day.AddYears(-2),day,CollectedOrganizations:[scope.OrganizationCode,"another"]),[]),default);
        var empty = await ReadList();
        Assert.False(empty.GetProperty("cycles").TryGetProperty("insufficientReason", out _));
        Assert.Contains("只有 0 个有效采购日期，至少需要 3 个", empty.GetProperty("items")[0].GetProperty("cycle").GetProperty("insufficientReason").GetString());
        var lines = items.SelectMany(m=>Enumerable.Range(0,24).Select(i=>new PurchaseAnalysisLine(Guid.NewGuid().ToString(),
            scope.OrganizationCode, i.ToString(),"PO",1,day.AddDays(-30*i),"PO","采购",m.MaterialCode,"材料","","","","","","保密供应商",
            "","姓名待补充","","","001","个",10,"CNY",99999))).ToArray();
        await purchases.ReplaceAsync(company,2,new(new(now,now,day.AddYears(-2),day),[..lines,lines[0] with {Organization="another",Quantity=1000}]),default);
        const string route = "/api/stocked-materials/?cycle=frequent&page=2&pageSize=50";
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var response = await client.GetAsync(route);
        var text = await response.Content.ReadAsStringAsync();
        Console.WriteLine($"607 个常备件，{lines.Length} 行采购明细，筛选与响应耗时 {timer.ElapsedMilliseconds} 毫秒，响应 {System.Text.Encoding.UTF8.GetByteCount(text)} 字节。");
        Assert.True(response.IsSuccessStatusCode,text[..Math.Min(text.Length,300)]);
        var page = JsonDocument.Parse(text).RootElement;
        Assert.Equal(607,page.GetProperty("total").GetInt32());
        Assert.Equal(607,page.GetProperty("cycles").GetProperty("counts").GetProperty("frequent").GetInt32());
        Assert.Equal(50,page.GetProperty("items").GetArrayLength());
        var item = page.GetProperty("items")[0].GetProperty("cycle");
        Assert.Equal(10,item.GetProperty("history")[0].GetProperty("quantity").GetInt32());
        Assert.DoesNotContain("netAmount",text); Assert.DoesNotContain("保密供应商",text);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PutAsJsonAsync($"/api/stocked-materials/{items[0].Id}/plan",new SaveStockedPlan(20,60,now))).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(repo, "Engineer", PurchaseAnalysisPermissions.View);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(settings with {Templates = settings.Templates.Select(t => t.RoleCode != "Engineer" ? t :
            t with { Grants = t.Grants.Select(g => g.Permission == PermissionCodes.StockPurchaseCycleView
                ? g with { Scopes = [AuthorizationActions.CompanyScope(Guid.NewGuid())] } : g).ToArray() }).ToArray()},settings.Revision,default);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(purchaseRoute, new PurchaseAnalysisFilter())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(route)).StatusCode);
        var hidden = await client.GetFromJsonAsync<JsonElement>("/api/stocked-materials/");
        Assert.True(!hidden.TryGetProperty("cycles",out var metrics) || metrics.ValueKind == JsonValueKind.Null);
        Assert.DoesNotContain("monthlyEstimate",hidden.GetRawText());
        settings = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(settings with {Templates = settings.Templates.Select(t => t.RoleCode != "Engineer" ? t :
            t with { Grants = t.Grants.Where(g => g.Permission != PermissionCodes.StockPurchaseCycleView).ToArray() }).ToArray()},settings.Revision,default);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(route)).StatusCode);
    }

    private static void Authenticate(HttpClient client, string actor, string role)
    {
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new(ClaimTypes.Name, actor), new(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256)));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
    }

    [Fact]
    public async Task ImmediateSynchronizationRequiresAssistantRoleOrSettingsAdministrationAndExposesListCapability()
    {
        using var factory = new PdmApiFactory(); using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.IsActive).Id;
        var roles = await ApiTestAuthorization.CreateRoleAsync(repository, "普通标准库维护", "同步权限测试", "StandardizationAssistant", default);
        var managerRole = roles.Roles.Single(item => item.Name == "普通标准库维护").Role;
        await repository.SetRolePermissionsAsync(managerRole, [PermissionCodes.StandardLibraryManage, PermissionCodes.StockView], default);
        await ApiTestAuthorization.GrantRoleAsync(repository, "StandardizationAssistant", PermissionCodes.StockView, AuthorizationActions.StockSynchronize);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Administrator", PermissionCodes.StockView, PermissionCodes.StockSettingsManage, AuthorizationActions.StockSynchronize);
        foreach (var (name, role, code) in new[] { ("sync-manager", UserRole.Engineer, managerRole), ("sync-assistant", UserRole.Engineer, "StandardizationAssistant"), ("sync-admin", UserRole.Administrator, "Administrator") })
        {
            await repository.CreateUserAsync(new(Guid.NewGuid(), name, name, "unused", role, true, RoleCode: code, CompanyId: company), default);
            await repository.SetUserCompanyScopeAsync(name, company, false, [], "admin", default);
        }
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        Authenticate(client, "sync-manager", "Engineer");
        Assert.True(await repository.HasUserPermissionAsync("sync-manager", UserRole.Engineer, PermissionCodes.StandardLibraryManage, default));
        var manager = await client.GetFromJsonAsync<JsonElement>("/api/stocked-materials/");
        Assert.False(manager.GetProperty("canSynchronize").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/stocked-materials/refresh", null)).StatusCode);
        Authenticate(client, "sync-assistant", "Engineer");
        var assistant = await client.GetFromJsonAsync<JsonElement>("/api/stocked-materials/");
        Assert.True(assistant.GetProperty("canSynchronize").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/stocked-materials/refresh", null)).StatusCode); // 授权通过，测试环境尚未配置U9C密钥。
        Authenticate(client, "sync-admin", "Administrator");
        var admin = await client.GetFromJsonAsync<JsonElement>("/api/stocked-materials/");
        Assert.True(admin.GetProperty("canSynchronize").GetBoolean());
        Assert.True(admin.GetProperty("canManageSettings").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/stocked-materials/refresh", null)).StatusCode);
    }
}
