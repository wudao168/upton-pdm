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

public sealed class CurrentApprovalTests
{
    [Fact]
    public async Task OnlyCurrentExplicitAssigneesCanSeeAndSignWithoutAnyRoleGrant()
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
        AuthorizationGrant[] Grants(string code) => [];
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
        var expenseStore = factory.Services.GetRequiredService<IExpenseRequestRepository>();
        var stepId = Guid.NewGuid();
        var finalId = Guid.NewGuid();
        var recordId = Guid.NewGuid();
        var expense = new ExpenseRequest(recordId, project.Id, project.Code, project.Name, submitter, "SitePurchase","SupplyChain",null,"核对",
            [new("Service", null, "调试项目",null,null,"项",1,2000,null)], "Pending",null,
            [new(stepId,"标准化审核",new([one,two],false,[])),new(finalId,"供应链审批",new([last],false,[]))],0,DateTimeOffset.UtcNow);
        var savedExpense = await expenseStore.SaveAsync(expense,0,[],default);
        var url=$"/api/assigned-approvals/expense/{recordId}/{stepId}";
        var finalUrl=$"/api/assigned-approvals/expense/{recordId}/{finalId}";
        using var a=As(one);using var b=As(two);using var outsider=As(other);using var end=As(last);
        Assert.False(AuthorizationPolicy.PotentialPermissions(await repository.GetAuthorizationSettingsAsync(default),
            (await repository.FindUserAsync(one,default))!,project.OrganizationId).Contains(PermissionCodes.ProjectExpenseApprove));
        Assert.Contains((await a.GetFromJsonAsync<JsonElement[]>("/api/approval-tasks/mine"))!,row=>row.GetProperty("id").GetGuid()==stepId);
        Assert.Equal(HttpStatusCode.Forbidden,(await outsider.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await end.GetAsync(finalUrl)).StatusCode);
        var sheet=await a.GetFromJsonAsync<JsonElement>(url);
        Assert.Contains("2,000",sheet.GetProperty("note").GetString());
        var body=new{approve=true,version=savedExpense.RowVersion,comment="核对通过"};
        Assert.Equal(HttpStatusCode.Forbidden,(await outsider.PostAsJsonAsync(url+"/decision",body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await a.PostAsJsonAsync(url+"/decision",body with{version=0})).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await a.PostAsJsonAsync(url+"/decision",body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await b.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await a.GetAsync(url)).StatusCode);
        var lastSheet=await end.GetFromJsonAsync<JsonElement>(finalUrl);
        Assert.Equal(HttpStatusCode.NoContent,(await end.PostAsJsonAsync(finalUrl+"/decision",new{approve=false,version=lastSheet.GetProperty("version").GetInt64(),comment="请补充"})).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await end.GetAsync(finalUrl)).StatusCode);
        Assert.Equal("Rejected",(await expenseStore.FindAsync(recordId,default))!.Status);
    }
}