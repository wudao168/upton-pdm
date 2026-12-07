using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Domain;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
namespace Upton.Pdm.Api.Tests;
public sealed class ProjectReportingApiTests
{
 [Fact] public async Task ReportRequiresAuthenticationAndProvidesScopedContract()
 {
  await using var factory=new PdmApiFactory();using var client=factory.CreateClient();
  Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync("/api/project-report")).StatusCode);
  await Initialize(factory,"admin",UserRole.Administrator);
  client.DefaultRequestHeaders.Authorization=new("Bearer",Token("admin","Administrator"));
  var response=await client.GetAsync("/api/project-report");Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
  var view=(await response.Content.ReadFromJsonAsync<ProjectReportingView>())!;Assert.True(view.CanViewCompany);
  Assert.All(view.Details,d=>Assert.Contains(view.Workbench.Projects,p=>p.Project.Id==d.ProjectId));
 }
 [Fact] public async Task ScopeQueryCannotPromoteEngineerToCompanyAccess()
 {
  await using var factory=new PdmApiFactory();using var client=factory.CreateClient();
  await Initialize(factory,"engineer",UserRole.Engineer);
  client.DefaultRequestHeaders.Authorization=new("Bearer",Token("engineer","Engineer"));
  var repository=factory.Services.GetRequiredService<IPdmRepository>();
  Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync("/api/project-report?scope=company&view=division")).StatusCode);
  await ApiTestAuthorization.GrantRoleAsync(repository,"Engineer",AuthorizationActions.ProjectReporting);
  var response=await client.GetAsync("/api/project-report?scope=company&view=division");Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
  var view=(await response.Content.ReadFromJsonAsync<ProjectReportingView>())!;Assert.False(view.CanViewCompany);Assert.DoesNotContain("company",view.Workbench.Scopes!);
  Assert.Empty(view.Workbench.Projects);Assert.Empty(view.Details);Assert.Empty(view.Workbench.Risks);

  var settings=await repository.GetAuthorizationSettingsAsync(default);
  await repository.SaveAuthorizationSettingsAsync(settings with
  {
   Templates=settings.Templates.Select(template=>template.RoleCode=="Engineer"
    ? template with { Grants=template.Grants.Where(grant=>grant.Permission!=AuthorizationActions.ProjectReporting).ToArray() }
    : template).ToArray()
  },settings.Revision,default);
  Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync("/api/project-report")).StatusCode);
 }
 private static async Task Initialize(PdmApiFactory factory,string actor,UserRole role)
 {
  var repository=factory.Services.GetRequiredService<IPdmRepository>();
  var project=(await repository.ListProjectsAsync(default)).First();
  await ApiTestAuthorization.EnsureUserAsync(repository,new(Guid.NewGuid(),actor,actor,"unused",role,true),default);
  if(project.OrganizationId is Guid company)await repository.SetUserCompanyScopeAsync(actor,company,true,[company],"admin",default);
 }

 [Fact]
 public async Task DivisionScopedReportAppearsInMyPermissionsAndReadsOnlyAssignedDivision()
 {
  await using var factory = new PdmApiFactory();
  using var client = factory.CreateClient();
  var repository = factory.Services.GetRequiredService<IPdmRepository>();
  const string actor = "report-division-fixture";
  var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
  await ApiTestAuthorization.EnsureUserAsync(repository,
   new(Guid.NewGuid(), actor, "事业部报表测试", "unused", UserRole.Approver, true, RoleCode: "BusinessUnitManager", CompanyId: company), default);
  var own = await repository.SaveOrganizationUnitAsync(new(null, company, null, "RPT-OWN", "报表所属事业部", OrganizationUnitKind.BusinessDivision, true, 1), default);
  var sibling = await repository.SaveOrganizationUnitAsync(new(null, company, null, "RPT-OTHER", "报表其他事业部", OrganizationUnitKind.BusinessDivision, true, 2), default);
  await repository.SetOrganizationUnitManagersAsync(own.Id, actor, [], default);
  var visible = await ApiTestAuthorization.CreateProjectAsync(repository,
   new("RPT-OWN", "报表可见项目", "admin", @"D:\test-vault", @"D:\test-release"), "admin", default);
  var hidden = await ApiTestAuthorization.CreateProjectAsync(repository,
   new("RPT-OTHER", "报表不可见项目", "admin", @"D:\test-vault", @"D:\test-release"), "admin", default);
  await repository.SetProjectExecutionUnitAsync(visible.Id, own.Id, "admin", default);
  await repository.SetProjectExecutionUnitAsync(hidden.Id, sibling.Id, "admin", default);

  var settings = await repository.GetAuthorizationSettingsAsync(default);
  settings = await repository.SaveAuthorizationSettingsAsync(settings with
  {
   Templates = settings.Templates.Select(template => template.RoleCode == "BusinessUnitManager"
    ? template with { Grants = [.. template.Grants.Where(grant => grant.Permission is not (PermissionCodes.ProjectView or PermissionCodes.ProjectContentView)),
       new(PermissionCodes.ProjectView, ["division-manager", "division-member"]),
       new(PermissionCodes.ProjectContentView, ["division-manager", "division-member"])] }
    : template).ToArray()
  }, settings.Revision, default);
  client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor, "Approver"));
  var mine = await client.GetFromJsonAsync<JsonElement>("/api/authorization-center/mine");
  Assert.Contains(mine.GetProperty("permissions").EnumerateArray(), code => code.GetString() == AuthorizationActions.ProjectReporting);
  var response = await client.GetAsync("/api/project-report?scope=company&view=division");
  Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
  var report = (await response.Content.ReadFromJsonAsync<ProjectReportingView>())!;
  Assert.False(report.CanViewCompany);
  Assert.Contains(report.Workbench.Projects, row => row.Project.Id == visible.Id);
  Assert.DoesNotContain(report.Workbench.Projects, row => row.Project.Id == hidden.Id);

  await repository.SaveAuthorizationSettingsAsync(settings with
  {
   Templates = settings.Templates.Select(template => template.RoleCode == "BusinessUnitManager"
    ? template with { Grants = template.Grants.Where(grant => grant.Permission != PermissionCodes.ProjectView).ToArray() }
    : template).ToArray()
  }, settings.Revision, default);
  Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/project-report")).StatusCode);
 }

 private static string Token(string actor,string role)=>new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("upton-pdm","upton-pdm-clients",[new Claim(ClaimTypes.Name,actor),new Claim(ClaimTypes.Role,role)],expires:DateTime.UtcNow.AddMinutes(10),signingCredentials:new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")),SecurityAlgorithms.HmacSha256)));
}
