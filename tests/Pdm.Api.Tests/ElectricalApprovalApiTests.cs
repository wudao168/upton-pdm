using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ElectricalApprovalApiTests
{
    [Fact]
    public async Task New_permissions_default_only_once_and_do_not_enable_general_release()
    {
        await using var factory = new PdmApiFactory();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.ElectricalApprovalDefaultsApplied);
        foreach (var key in ElectricalApprovalPermissions.Codes)
        {
            Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(key));
            Assert.Equal("Administrator", Assert.Single(settings.Templates, t => t.Grants.Any(g=>g.Permission==key)).RoleCode);
            var definition = Assert.Single(RolePermissionCatalog.Permissions, d=>d.Code==key);
            Assert.False(definition.Hidden);
            Assert.Null(definition.LegacyPermission);
            Assert.Empty(definition.Dependencies);
        }
        var removed = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            ElectricalApprovalDefaultsApplied = false,
            Templates = settings.Templates.Select(t=>t with { Grants=t.Grants.Where(g=>!ElectricalApprovalPermissions.Codes.Contains(g.Permission)).ToArray() }).ToArray()
        },settings.Revision,default);
        Assert.True(removed.ElectricalApprovalDefaultsApplied);
        Assert.DoesNotContain(AuthorizationMigration.EnableElectricalApprovalDefaults(removed).Templates.SelectMany(t=>t.Grants),
            g=>ElectricalApprovalPermissions.Codes.Contains(g.Permission));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Peers_share_only_current_electrical_task_then_lose_access_and_final_approver_can_return(bool selectedLineExists)
    {
        await using var factory = new PdmApiFactory();
        using var bootstrap = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await repository.CreateNumberedProjectAsync(new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "电气互审测试", null, new(2026, 10, 1), 1, "admin", factory.VaultRoot, Path.Combine(factory.VaultRoot,"release")),default);
        const string submitter="electric-lead", one="peer-1", two="peer-2", other="peer-other", last="electric-final";
        const string hardware="HardwareEngineer", standard="ProcessReviewer";
        foreach (var actor in new[] {submitter,one,two,other,last})
            await ApiTestAuthorization.CreateUserAsync(repository,new(Guid.NewGuid(), actor, actor==submitter?"硬件主管":"审核测试","unused",UserRole.Engineer,true,
                RoleCode:actor==last?standard:hardware,CompanyId:project.OrganizationId),default);
        var config = await repository.GetAuthorizationSettingsAsync(default);
        AuthorizationGrant[] Grants(string code) => [new(AuthorizationActions.BusinessNotifications,["company"]),new(code,["company"])];
        await repository.SaveAuthorizationSettingsAsync(config with
        {
            Templates=config.Templates.Select(t=>t.RoleCode switch
            {
                hardware => t with {Grants=Grants(ElectricalApprovalPermissions.Supervisor)},
                standard => t with {Grants=Grants(ElectricalApprovalPermissions.Final)},
                _ => t
            }).ToArray()
        },config.Revision,default);

        HttpClient As(string actor)
        {
            var client=factory.CreateClient();
            var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, actor), new(ClaimTypes.Role, "Engineer")],
                expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
            client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
            return client;
        }
        var packageId=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        var self=new ApprovalTask(Guid.NewGuid(),packageId,ApprovalStage.HardwareEngineer,submitter,submitter,ApprovalDecision.Approved,"自检",now){StepOrder=1};
        var review=new ApprovalTask(Guid.NewGuid(),packageId,ApprovalStage.HardwareSupervisor,one,null,null,null,null)
        {
            StepOrder=2,StepName="主管审核",
            Participants=new([one,two],false,[]){ElectricalApproval=new(submitter,[hardware],true)}
        };
        var final=new ApprovalTask(Guid.NewGuid(),packageId,ApprovalStage.StandardizationSupervisor,last,null,null,null,null)
        {
            StepOrder=3,StepName="标准化批准",
            Participants=new([last],false,[]){ElectricalApproval=new(submitter,[hardware],false)}
        };
        var line=new BomItem(Guid.NewGuid(),project.Id,BomKind.Electrical,1,"E01","电源",1,"件",null,null,"A",true);
        if (selectedLineExists)
            await repository.ReplaceBomAsync(project.Id, BomKind.Electrical, [line], default);
        await repository.CreateReleasePackageAsync(new(packageId,project.Id,"QA-EC",ReleasePackageState.Approval,null,"","E0",
            [self,review,final],now,null,null)
        {
            Scope=ReleaseScope.ElectricalLongLead,ElectricalBomSnapshot=[line,line with {Id=Guid.NewGuid(),Name="未选中物料"}],
            StandardBomSnapshot=[line with {Id=Guid.NewGuid(),Kind=BomKind.Standard,Name="非本单机械物料"}],
            SelectedBomItemIds=[line.Id],LocksDocuments=false,CreatesManufacturingBaseline=false,WorkflowCode="electrical-release",WorkflowVersion=9
        },default);
        var url=$"/api/electrical-approval-tasks/{review.Id}";
        var terminal=$"/api/electrical-approval-tasks/{final.Id}";
        using var author=As(submitter);using var a=As(one);using var b=As(two);using var c=As(other);using var z=As(last);
        const string mine="/api/approval-tasks/mine";
        foreach(var client in new[]{a,b})
        {
            var tasks=await client.GetFromJsonAsync<JsonElement[]>(mine);
            var task=Assert.Single(tasks!,x=>x.GetProperty("id").GetGuid()==review.Id);
            Assert.True(task.GetProperty("electricalApproval").GetBoolean());
            Assert.True(task.GetProperty("canDecide").GetBoolean());
            var response=await client.GetAsync(url);
            var text=await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode,text);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var detail=JsonDocument.Parse(text).RootElement;
            Assert.Equal(1,detail.GetProperty("items").GetArrayLength());
            Assert.Equal("ElectricalLongLead",detail.GetProperty("scope").GetString());
            Assert.Equal("HardwareSupervisor",detail.GetProperty("stage").GetString());
            Assert.Equal("硬件主管",detail.GetProperty("submitterName").GetString());
            Assert.False(detail.TryGetProperty("standardBomSnapshot",out _));
            var release = detail.GetProperty("release");
            Assert.Equal(packageId, release.GetProperty("id").GetGuid());
            var frozen = Assert.Single(release.GetProperty("electricalBomSnapshot").EnumerateArray());
            Assert.Equal(line.Id, frozen.GetProperty("id").GetGuid());
            Assert.Empty(release.GetProperty("standardBomSnapshot").EnumerateArray());
            Assert.False(release.TryGetProperty("versionBindings", out _));
            Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync($"/api/projects/{project.Id}/release-packages")).StatusCode);
        }
        var approve=new{decision="Approved",comment="符合要求"};
        foreach(var denied in new[]{author,c,z})
        {
            Assert.Equal(HttpStatusCode.Forbidden,(await denied.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await denied.PostAsJsonAsync(url+"/decision",approve)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden,(await z.GetAsync(terminal)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await a.PostAsJsonAsync(url+"/decision",new{comment="未选择意见"})).StatusCode);
        if (selectedLineExists)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await b.PostAsJsonAsync(url+"/decision",approve)).StatusCode);
            await ReleaseReviewTestClient.ViewAsync(b,review.Id);
        }
        var signed=await b.PostAsJsonAsync(url+"/decision",approve);
        if (!selectedLineExists)
        {
            Assert.Equal(HttpStatusCode.Conflict, signed.StatusCode);
            Assert.Contains("E01", await signed.Content.ReadAsStringAsync());
            var unchanged = await repository.FindReleasePackageAsync(packageId, default);
            Assert.Equal(ReleasePackageState.Approval, unchanged!.State);
            Assert.Null(unchanged.ApprovalTasks.Single(t => t.Id == review.Id).DecisionBy);
            Assert.Equal(HttpStatusCode.Forbidden, (await z.GetAsync(terminal)).StatusCode);
            return;
        }
        Assert.True(signed.StatusCode==HttpStatusCode.NoContent,await signed.Content.ReadAsStringAsync());
        foreach(var client in new[]{a,b})
        {
            Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(url)).StatusCode);
            Assert.DoesNotContain((await client.GetFromJsonAsync<JsonElement[]>(mine))!,x=>x.GetProperty("id").GetGuid()==review.Id);
        }
        Assert.False((await a.PostAsJsonAsync(url+"/decision",approve)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.OK,(await z.GetAsync(terminal)).StatusCode);
        var rejected=await z.PostAsJsonAsync(terminal+"/decision",new{decision="Rejected",comment="需要核对"});
        Assert.Equal(HttpStatusCode.NoContent,rejected.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await z.GetAsync(terminal)).StatusCode);
        var saved=await repository.FindReleasePackageAsync(packageId,default);
        Assert.Equal(ReleasePackageState.Rejected,saved!.State);
        Assert.Equal(two,saved.ApprovalTasks.Single(t=>t.Id==review.Id).DecisionBy);
    }
}
