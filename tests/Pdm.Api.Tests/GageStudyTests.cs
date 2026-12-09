using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class GageStudyTests
{
    [Fact]
    public async Task PersonalSnapshotsScopeRetryRevocationAndInvalidInputs()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var db = factory.Services.GetRequiredService<IPdmRepository>();
        var url = DesignToolsPermissions.GageRoute;
        Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync(url)).StatusCode);
        void Login(string name,string role) => client.DefaultRequestHeaders.Authorization = TestToken(name,role);
        Login("engineer","Engineer");
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(url)).StatusCode);
        Login("admin","Administrator");
        Assert.Equal(HttpStatusCode.NoContent,(await client.GetAsync(url)).StatusCode);
        var id=Guid.NewGuid();
        var payload=new {id,revision=1,values=Enumerable.Range(0,50).Select(i=>(10m+(i%5)*.001m).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray(),
            reference="10", tolerance="0.1",percent="20",sigma="6",cgMin="1.33",cgkMin="3",company="客户端填写的公司",tester="客户端填写的人员",decision="",@params=Array.Empty<object>()};
        var excluded=await client.PostAsJsonAsync(url+"/records?id="+id,new {id,values=new[]{"无效"}});
        Assert.False(excluded.IsSuccessStatusCode);
        var timer=Stopwatch.StartNew();
        var retry=await Task.WhenAll(Enumerable.Range(0,2).Select(_=>client.PostAsJsonAsync(url+"/records?id="+id,payload)));
        foreach(var response in retry)Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        var detail=await client.GetFromJsonAsync<JsonElement>(url+"/records/"+id);
        var list=await client.GetFromJsonAsync<JsonElement>(url+"/records?offset=0");
        Assert.Equal(1,list.GetProperty("items").GetArrayLength());
        var queryUrl=url+"/records?page=1&pageSize=20";
        var queried=await client.GetFromJsonAsync<JsonElement>(queryUrl+"&q=CG-"+id);
        Assert.Equal(1,queried.GetProperty("total").GetInt32());
        Assert.Equal(id,queried.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(0,(await client.GetFromJsonAsync<JsonElement>(queryUrl+"&customer=不匹配")).GetProperty("total").GetInt32());
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>(url+"/records?page=2&pageSize=20")).GetProperty("items").EnumerateArray());
        var snapshot=JsonDocument.Parse(detail.GetProperty("content").GetString()!).RootElement;
        Assert.False(string.IsNullOrWhiteSpace(snapshot.GetProperty("company").GetString()));
        Assert.NotEqual(payload.company,snapshot.GetProperty("company").GetString());
        Assert.Equal(detail.GetProperty("summary").GetProperty("author").GetString(),snapshot.GetProperty("tester").GetString());
        Assert.NotEqual(payload.tester,snapshot.GetProperty("tester").GetString());
        Assert.Equal("量具能力分析",detail.GetProperty("summary").GetProperty("title").GetString());
        Assert.Equal(50,JsonDocument.Parse(detail.GetProperty("content").GetString()!).RootElement.GetProperty("values").GetArrayLength());
        Assert.Equal(HttpStatusCode.NoContent,(await client.GetAsync(url+"/print")).StatusCode);
        Console.WriteLine($"50 条读数，隔离内存 API 并发保存重试、读取、列表及打印授权总计 {timer.ElapsedMilliseconds} ms");
        var directory = await client.GetFromJsonAsync<JsonElement>("/api/authorization-center/");
        var toolPermission = Assert.Single(directory.GetProperty("permissions").EnumerateArray(),
            entry => entry.GetProperty("code").GetString()!.StartsWith("design-tools.", StringComparison.Ordinal));
        Assert.Equal(DesignToolsPermissions.Use, toolPermission.GetProperty("code").GetString());
        // 仅在隔离宿主内模拟项目转到其他公司。已保存的本人记录也必须重新校验项目可见性。
        var projectId=Guid.Parse("11111111-1111-1111-1111-111111111111");
        var linkedId=Guid.NewGuid();
        var linked=JsonSerializer.SerializeToNode(payload)!.AsObject();
        linked["decision"]="同意"; linked["id"]=linkedId.ToString(); linked["projectId"]=projectId.ToString();
        var linkedResponse=await client.PostAsJsonAsync(url+"/records?id="+linkedId,linked);
        Assert.True(linkedResponse.IsSuccessStatusCode,await linkedResponse.Content.ReadAsStringAsync());
        var projectUrl=$"/api/projects/{projectId}/quality-acceptance/gage-records";
        var shared=await client.GetFromJsonAsync<JsonElement>(projectUrl);
        var entry=Assert.Single(shared.GetProperty("items").EnumerateArray());
        Assert.Equal(linkedId,entry.GetProperty("id").GetGuid());
        var ownerId=entry.GetProperty("ownerId").GetGuid();
        var reportUrl=$"{projectUrl}/{ownerId}/{linkedId}";
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync($"{projectUrl}/{ownerId}/{id}")).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(db,"Engineer",PermissionCodes.ProjectView,PermissionCodes.ProjectContentView,ProjectCenterPermissions.Tab("validation-plan"));
        Login("engineer","Engineer");
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync(reportUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(url)).StatusCode);
        var readConfig=await db.GetAuthorizationSettingsAsync(default);
        var qualityTab=ProjectCenterPermissions.Tab("validation-plan");
        await db.SaveAuthorizationSettingsAsync(readConfig with {Templates=readConfig.Templates.Select(t=>t.RoleCode=="Engineer"
            ? t with {Grants=t.Grants.Where(g=>g.Permission!=qualityTab).ToArray()}:t).ToArray()},readConfig.Revision,default);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(reportUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(projectUrl)).StatusCode);
        Login("admin","Administrator");
        var projects=(System.Collections.Concurrent.ConcurrentDictionary<Guid,Project>)typeof(Upton.Pdm.Infrastructure.InMemoryPdmRepository)
            .GetField("projects",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(db)!;
        projects[projectId]=projects[projectId] with {OrganizationId=Guid.NewGuid()};
        Assert.False((await client.GetAsync(reportUrl)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync(url+"/records/"+linkedId)).StatusCode);
        Assert.Equal(1,(await client.GetFromJsonAsync<JsonElement>(queryUrl)).GetProperty("total").GetInt32());
        Assert.Equal(1,(await client.GetFromJsonAsync<JsonElement>(url+"/records?offset=0")).GetProperty("items").GetArrayLength());
        var otherId=Guid.NewGuid();linked["id"]=otherId.ToString();
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsJsonAsync(url+"/records?id="+otherId,linked)).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(db,"Engineer",DesignToolsPermissions.Use);
        Login("engineer","Engineer");
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync(url+"/records/"+id)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await client.GetAsync(url+"/print")).StatusCode);
        var settings=await db.GetAuthorizationSettingsAsync(default);
        var revoked=settings with {Templates=settings.Templates.Select(r=>r.RoleCode=="Administrator"?r with {Grants=r.Grants.Where(g=>g.Permission!=DesignToolsPermissions.Use).ToArray()}:r).ToArray()};
        await db.SaveAuthorizationSettingsAsync(revoked,settings.Revision,default);
        Login("admin","Administrator");
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(url+"/print")).StatusCode);
        Assert.DoesNotContain(AuthorizationMigration.UnifyDesignTools(await db.GetAuthorizationSettingsAsync(default)).Templates.Single(r=>r.RoleCode=="Administrator").Grants,g=>g.Permission==DesignToolsPermissions.Use);
    }

    [Fact]
    public async Task SingleGrantEnablesBothToolsAndAllCycleTimeOperations()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var db = factory.Services.GetRequiredService<IPdmRepository>();
        var exportRoutes = new[]
        {
            DesignToolsPermissions.CycleTimeRoute + "/print",
            DesignToolsPermissions.GageRoute + "/print"
        };
        var routes = DesignToolsPermissions.Definition.Routes.Concat(exportRoutes.Select(path => new FunctionRoute("POST", path)));
        foreach (var path in exportRoutes)
        {
            using var anonymous = await client.PostAsJsonAsync(path, new { markup = "" });
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }
        var id = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = TestToken("engineer", "Engineer");
        async Task AssertForbidden()
        {
            foreach (var route in routes)
            {
                using var request = new HttpRequestMessage(new HttpMethod(route.Method),
                    route.Path.Replace("{id:guid}", id.ToString()) + (route.Path.EndsWith("/records") ? "?offset=0" : ""));
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }
        }
        await AssertForbidden();
        await ApiTestAuthorization.GrantRoleAsync(db, "Engineer", DesignToolsPermissions.Use);

        var timer = Stopwatch.StartNew();
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(DesignToolsPermissions.CycleTimeRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(DesignToolsPermissions.GageRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(DesignToolsPermissions.GageRoute + "/print")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(DesignToolsPermissions.GageRoute + "/records?offset=0")).StatusCode);
        foreach (var path in exportRoutes)
        {
            using var badContent = await client.PostAsJsonAsync(path, new { markup = "" });
            Assert.Equal(HttpStatusCode.BadRequest, badContent.StatusCode);
            var problem = await badContent.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("报告内容格式无效，请刷新页面后重新导出。", problem.GetProperty("title").GetString());
            using var wrongCompany = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { markup = "" }) };
            wrongCompany.Headers.Add("X-Company-Id", Guid.NewGuid().ToString());
            using var denied = await client.SendAsync(wrongCompany);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        var collection = CycleTimeSchemeRoutes.Collection;
        var detail = collection + "/" + id;
        var scheme = new { id, scheme = new { version = 2, project = new { number = "QA-01", name = "节拍验证" }, steps = Array.Empty<object>() } };
        using var saved = await client.PostAsJsonAsync(collection, scheme);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var record = await saved.Content.ReadFromJsonAsync<CycleTimeSchemeSummary>();
        Assert.Equal(id, record!.Id);
        using var retry = await client.PostAsJsonAsync(collection, scheme);
        Assert.Equal(record.SavedAt, (await retry.Content.ReadFromJsonAsync<CycleTimeSchemeSummary>())!.SavedAt);
        Assert.Equal(1, (await client.GetFromJsonAsync<CycleTimeSchemePage>(collection))!.Total);

        client.DefaultRequestHeaders.Authorization = TestToken("admin", "Administrator");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(detail)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(detail + "?expectedSavedAt=" + Uri.EscapeDataString(record.SavedAt.ToString("O")))).StatusCode);
        client.DefaultRequestHeaders.Authorization = TestToken("engineer", "Engineer");

        var changes = new { items = new[] { new { id, expectedSavedAt = record.SavedAt } }, changes = new { productName = "已编辑" } };
        using var edited = await client.PatchAsJsonAsync(CycleTimeSchemeRoutes.Batch, changes);
        Assert.True(edited.IsSuccessStatusCode, await edited.Content.ReadAsStringAsync());
        var updated = await client.GetFromJsonAsync<CycleTimeSchemeSummary>(detail);
        Assert.Equal("已编辑", updated!.ProductName);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync(detail + "?expectedSavedAt=" + Uri.EscapeDataString(record.SavedAt.ToString("O")))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(detail + "?expectedSavedAt=" + Uri.EscapeDataString(updated.SavedAt.ToString("O")))).StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<CycleTimeSchemePage>(collection))!.Total);
        Console.WriteLine($"节拍方案 1 项，隔离内存 API 使用两种工具、查存、重试、批量编辑、隔离和删除总计 {timer.ElapsedMilliseconds} ms");

        var settings = await db.GetAuthorizationSettingsAsync(default);
        var revoked = settings with
        {
            Templates = settings.Templates.Select(role => role.RoleCode == "Engineer"
                ? role with { Grants = role.Grants.Where(grant => grant.Permission != DesignToolsPermissions.Use).ToArray() }
                : role).ToArray()
        };
        await db.SaveAuthorizationSettingsAsync(revoked, settings.Revision, default);
        await AssertForbidden();
    }

    [Fact]
    public void MigrationCarriesOnlyExistingEntryScopesAndRunsOnce()
    {
        var company = Guid.NewGuid();
        var secondCompany = Guid.NewGuid();
        var thirdCompany = Guid.NewGuid();
        var engineer = new UserAccount(Guid.NewGuid(), "engineer", "工程师", "unused", UserRole.Engineer, true, CompanyId: company);
        var settings = new AuthorizationSettings(5,
        [
            new("engineer", "工程师", "",
            [
                new("design-tools.cycle-time.use", [AuthorizationActions.CompanyScope(company)]),
                new("design-tools.gage.use", [AuthorizationActions.CompanyScope(secondCompany)]),
                new("design-tools.cycle-time.schemes.delete", ["company"])
            ], "Engineer"),
            new("viewer", "查看员", "", [new("design-tools.gage.history", ["company"])], "ProductionViewer"),
            new("administrator", "系统管理员", "", [], "Administrator")
        ], [], [], DateTimeOffset.UtcNow);
        var migrated = AuthorizationMigration.UnifyDesignTools(settings);
        Assert.True(migrated.DesignToolsUnifiedApplied);
        Assert.True(AuthorizationPolicy.GlobalAllows(migrated, engineer, company, DesignToolsPermissions.Use));
        Assert.True(AuthorizationPolicy.GlobalAllows(migrated, engineer, secondCompany, DesignToolsPermissions.Use));
        Assert.False(AuthorizationPolicy.GlobalAllows(migrated, engineer, thirdCompany, DesignToolsPermissions.Use));
        Assert.Empty(migrated.Templates[1].Grants);
        Assert.Equal(DesignToolsPermissions.Use, Assert.Single(migrated.Templates[2].Grants).Permission);
        var revoked = migrated with { Templates = [migrated.Templates[0] with { Grants = [] }, .. migrated.Templates.Skip(1)] };
        Assert.Same(revoked, AuthorizationMigration.UnifyDesignTools(revoked));
        Assert.False(AuthorizationPolicy.GlobalAllows(revoked, engineer, company, DesignToolsPermissions.Use));
    }
    private static System.Net.Http.Headers.AuthenticationHeaderValue TestToken(string name,string role)
    {
        var token=new System.IdentityModel.Tokens.Jwt.JwtSecurityToken("upton-pdm","upton-pdm-clients",
            [new(System.Security.Claims.ClaimTypes.Name,name),new(System.Security.Claims.ClaimTypes.Role,role)],expires:DateTime.UtcNow.AddMinutes(5),
            signingCredentials:new(new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")),Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256));
        return new("Bearer",new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(token));
    }
}
