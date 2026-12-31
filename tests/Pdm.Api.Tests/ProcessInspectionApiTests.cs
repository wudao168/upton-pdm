using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ProcessInspectionApiTests(PdmApiFactory factory) : IClassFixture<PdmApiFactory>
{
    [Fact]
    public async Task InspectionFromPhoneThroughRecheckAndProduction()
    {
        var repo = (InMemoryPdmRepository)factory.Services.GetRequiredService<IPdmRepository>();
        var store = factory.Services.GetRequiredService<IProductionTrackingStore>();
        var initial = await repo.GetAuthorizationSettingsAsync(default);
        foreach (var permission in ProcessInspectionPermissions.Codes)
            Assert.Equal(["Administrator"], initial.Templates.Where(t => t.Grants.Any(g => g.Permission == permission)).Select(t=>t.RoleCode!).ToArray());
        var revoked = initial with { Templates = initial.Templates.Select(t => t with { Grants = t.Grants.Where(g => !ProcessInspectionPermissions.Codes.Contains(g.Permission)).ToArray() }).ToArray() };
        Assert.Same(revoked, AuthorizationMigration.EnableProcessInspectionDefaults(revoked));
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        var dir = await ApiTestAuthorization.CreateRoleAsync(repo, "装配检验验收", "接口测试", "ProductionViewer", default);
        var role = dir.Roles.Single(i=>i.Name == "装配检验验收").Role;
        var permissions = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProductionInspect,
            ProjectCenterPermissions.Tab("validation-plan"), ProjectCenterPermissions.Download, ProjectCenterPermissions.Write,
            ProductionMobilePermissions.Use, ProcessInspectionPermissions.Assemble, ProcessInspectionPermissions.Manage, ProcessInspectionPermissions.ReportIssue };
        const string actor = "process-inspect-api";
        await repo.SetRolePermissionsAsync(role, permissions, default);
        await repo.CreateUserAsync(new(Guid.NewGuid(), actor, "现场验收人员", "unused", UserRole.ProductionViewer, true, CompanyId: company, RoleCode: role), default);
        TenantContext.Set(new(Guid.NewGuid(), company, company, actor, role, false, permissions.ToHashSet()));
        Project project;
        try { project = await ApiTestAuthorization.CreateProjectAsync(repo, new("CHECK-" + Guid.NewGuid().ToString("N"), "质检样例", actor, "vault", "release"), actor, default); }
        finally { TenantContext.Clear(); }
        using var client = factory.CreateClient();
        const string api = "/api/production-mobile/inspections";
        var path = $"{api}/projects/{project.Id}";
        var records = path + "/records";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new Claim(ClaimTypes.Name, actor), new Claim(ClaimTypes.Role, "ProductionViewer")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        async Task<T> Read<T>(HttpResponseMessage response)
        {
            Assert.True(response.IsSuccessStatusCode, response.StatusCode + " " + await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
        var projects = await Read<InspectionProject[]>(await client.GetAsync(api + "/projects"));
        Assert.Contains(projects, x => x.Id == project.Id);
        var template = new InspectionTemplate(null,"装配验收","01","assembly",0,
            [new("导轨平行度","max",null,0.03m,"mm",true), new("托盘一致性","spread",null,0.1m,"mm",false),
             new("转盘跳动","range",0,0.05m,"mm",false),new("装配外观","check",null,null,"",false)]);
        var form = await Read<InspectionTemplate>(await client.PutAsJsonAsync(path + "/templates",template));
        var input = new SubmitInspection(Guid.NewGuid(), "assembly", form.Id, form.Version, null,"01",
            [new([0.01m],null,[]),new([2m,2.10m],null,[]),new([0.06m],null,[]),new([],true,[])],[], "转盘超差", null,null,null,1,1,"rework");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(records,input)).StatusCode);
        input.Values![0] = new([0.01m],null,[new("测量.txt",[1,2,3])]);
        var first = await Read<InspectionResult>(await client.PostAsJsonAsync(records,input));
        Assert.False(first.Qualified);
        Assert.True(first.Values[1].Qualified);
        Assert.NotNull(first.IssueId);
        Assert.Equal(first.IssueId, (await Read<InspectionResult>(await client.PostAsJsonAsync(records,input))).IssueId);
        Assert.False((await client.PostAsJsonAsync(records,input with { Remark = "不一致" })).IsSuccessStatusCode);
        var url = $"/records/{first.Id}/files/{first.Values[0].Files[0].Id}";
        Assert.Equal(new byte[]{1,2,3}, await client.GetByteArrayAsync(path + url));
        Assert.False((await client.GetAsync(api + "/projects/11111111-1111-1111-1111-111111111111" + url)).IsSuccessStatusCode);
        await Read<InspectionTemplate>(await client.PutAsJsonAsync(path + "/templates",form with { Name="标准已调整" }));
        Assert.False((await client.PutAsJsonAsync(path + "/templates",form)).IsSuccessStatusCode);
        Assert.False((await client.PostAsJsonAsync(records,input with {RequestId=Guid.NewGuid()})).IsSuccessStatusCode);
        input.Values[0] = new([0.01m],null,[]);
        input.Values[2] = new([0.04m],null,[]);
        var recheck = input with {OriginalId=first.Id,RequestId=Guid.NewGuid(),Remark="",Disposition="",FailedQuantity=0};
        var second = await Read<InspectionResult>(await client.PostAsJsonAsync(records,recheck));
        Assert.True(second.Qualified);
        Assert.Equal(first.IssueId, second.IssueId);
        Assert.Equal(first.Values[0].Files[0], second.Values[0].Files[0]);
        Assert.False((await client.PostAsJsonAsync(records,recheck with { RequestId = Guid.NewGuid() })).IsSuccessStatusCode);
        var line = new ProductionLine(Guid.NewGuid(), "material", [], "70006036-10", "连接块", "A", "件", 10, "Normal", null, null, null, null, null);
        var lot = new ProductionLot(Guid.NewGuid(), line.Id, "External", 10, "协作厂", null, null, null, null, 0);
        var release = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-INSPECT", ReleasePackageState.Published, null, "A", "A", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release")
            { Scope = ReleaseScope.NonStandardWithDrawing };
        await repo.CreateReleasePackageAsync(release, default);
        var state = new ProductionTrackingState(release.Id, project.Id, company, project.Code, project.Name, release.Number,
            release.Scope, DateTimeOffset.UtcNow, [line], [lot], [new(Guid.NewGuid(), Guid.NewGuid(), lot.Id, "ExternalDelivered", 10, actor, DateTimeOffset.UtcNow),
                new(Guid.NewGuid(), Guid.NewGuid(), lot.Id, "QualityReceived", 10, actor, DateTimeOffset.UtcNow)])
            { ReceivedAt = DateTimeOffset.UtcNow, ReceivedBy = actor };
        await store.CreateAsync(state, default);
        var station = new ProductionWorkstation(Guid.NewGuid(), "质检台", "", true);
        var catalog = await store.ScanCatalogAsync(company, default);
        Assert.True(await store.SaveScanCatalogAsync(new(company, [station], [new(Guid.NewGuid(), "User", actor, "Inspection", [station.Id], true)]), catalog.RowVersion, default));
        var pending = await Read<InspectionPending[]>(await client.GetAsync(api + "/incoming"));
        Assert.Contains(pending,p=>p.LotId == lot.Id && p.RemainingQuantity==10);
        var incoming = new SubmitInspection(Guid.NewGuid(),"incoming",null,0,null,"质检台",[],[],"返工",release.Id,lot.Id,station.Id,10,2,"rework");
        Assert.False((await client.PostAsJsonAsync(records,incoming with {Quantity=11})).IsSuccessStatusCode);
        Assert.Equal(2,(await store.FindAsync(release.Id,default))!.State.Movements.Count);
        var pair = await Task.WhenAll(client.PostAsJsonAsync(records,incoming),client.PostAsJsonAsync(records,incoming));
        foreach (var r in pair) Assert.NotNull((await Read<InspectionResult>(r)).IssueId);
        var updated = (await store.FindAsync(release.Id,default))!.State;
        Assert.Equal(4,updated.Movements.Count);
        Assert.Equal(8,ProductionQuantityFlow.Qualified(updated,lot));
        Assert.Equal(8,ProductionQuantityFlow.Remaining(updated,lot,"Issue"));
        Assert.Equal(0,ProductionQuantityFlow.Remaining(updated,lot,"ReworkCompleted"));
        Assert.Equal(2,ProductionQuantityFlow.Remaining(updated,lot,"ReworkDelivered"));
        var next = incoming with { RequestId = Guid.NewGuid(), OriginalId = incoming.RequestId,
            Quantity = 2, FailedQuantity = 0, Disposition = "", Remark = "", SourceKind = "ReworkReceived" };
        async Task AddReturn(string kind)
        {
            var current = (await store.FindAsync(release.Id, default))!;
            var movement = new ProductionMovement(Guid.NewGuid(), Guid.NewGuid(), lot.Id, kind, 2, actor, DateTimeOffset.UtcNow);
            Assert.True(await store.SaveAsync(new(current.State with { Movements = [..current.State.Movements, movement] },
                current.RowVersion + 1), current.RowVersion, default));
        }
        await AddReturn("ReworkDelivered");
        Assert.False((await client.PostAsJsonAsync(records,next)).IsSuccessStatusCode);
        await AddReturn("ReworkReceived");
        Assert.True((await Read<InspectionResult>(await client.PostAsJsonAsync(records,next))).Qualified);
        Assert.Equal(10, ProductionQuantityFlow.Qualified((await store.FindAsync(release.Id,default))!.State, lot));
        var page = await Read<InspectionPage>(await client.GetAsync(path));
        Assert.Equal(4,page.Records.Length);
        var self = lot with { Id = Guid.NewGuid(), Route = "Self", Supplier = null };
        var record = (await store.FindAsync(release.Id, default))!;
        var selfState = record.State with { Lots = [lot, self], Movements = [..record.State.Movements,
            new(Guid.NewGuid(), Guid.NewGuid(), self.Id, "QualityReceived", 10, actor, DateTimeOffset.UtcNow)] };
        Assert.True(await store.SaveAsync(record with { State = selfState },record.RowVersion, default));
        var allGood = incoming with { RequestId=Guid.NewGuid(), LotId=self.Id, FailedQuantity=0, Disposition="", Remark="" };
        var passed = await Read<InspectionResult>(await client.PostAsJsonAsync(records,allGood));
        Assert.True(passed.Qualified);
        Assert.Equal("Self",passed.Route);
        Assert.Null(passed.IssueId);
        var passedState = (await store.FindAsync(release.Id,default))!.State;
        Assert.Equal(10, ProductionQuantityFlow.Remaining(passedState,self,"Issue"));
        Assert.DoesNotContain(passedState.Movements,m=>m.Kind=="Issue");
        await repo.SetRolePermissionsAsync(role, permissions.Except(ProcessInspectionPermissions.Codes).ToArray(), default);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsJsonAsync(records,recheck)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PutAsJsonAsync(path+"/templates",form)).StatusCode);
        // Retaining the assembly action would also restore its prerequisite when configuring this test role.
        await repo.SetRolePermissionsAsync(role, permissions.Except([ProductionMobilePermissions.Use, ProcessInspectionPermissions.Assemble]).ToArray(), default);
        Assert.DoesNotContain((await repo.GetAuthorizationSettingsAsync(default)).Templates.Single(t=>t.RoleCode==role).Grants, x=>x.Permission==ProductionMobilePermissions.Use);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsJsonAsync(records,incoming)).StatusCode);
    }
}
