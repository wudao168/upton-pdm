using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
namespace Upton.Pdm.Api.Tests;
public sealed class ProjectStaffAssignmentApiTests
{
    [Fact]
    public async Task ExistingPhaseOwnerEndpointPersistsIndependentProjectAssignmentsAndClearing()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var root = await repository.CreateNumberedProjectAsync(new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2, Guid.Parse("c0046500-0000-0000-0000-000000000001"), "HTTP岗位独立分配", null, new(2026, 10, 19), 1, "admin", "D:/test", "D:/release"), default);
        var child = await repository.CreateSubprojectAsync(new(root.Id, "HTTP独立子项目", null, 1), default);
        var unit = await repository.SaveOrganizationUnitAsync(new(null, root.OrganizationId!.Value, null, "HTTP-STAFF", "HTTP岗位测试事业部", OrganizationUnitKind.BusinessDivision, true, 1, true), default);
        var assistingUnit = await repository.SaveOrganizationUnitAsync(new(null, root.OrganizationId.Value, null, "HTTP-ASSIST", "HTTP协助事业部", OrganizationUnitKind.BusinessDivision, true, 2, true), default);
        foreach (var username in new[] { "staff-pm", "staff-worker", "staff-outsider" }) {
            await repository.CreateUserAsync(new(Guid.NewGuid(), username, username, "unused", UserRole.Engineer, true), default);
            var memberUnit = username == "staff-pm" ? unit.Id : assistingUnit.Id;
            await repository.SetOrganizationMembershipsAsync(username, [memberUnit], memberUnit, default);
        }
        await repository.CreateUserAsync(new(Guid.NewGuid(), "staff-disabled", "停用人员", "unused", UserRole.Engineer, false, CompanyId: root.OrganizationId), default);
        var otherCompany = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.Id != root.OrganizationId);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "staff-other-company", "其他公司员工", "unused", UserRole.Engineer, true, CompanyId: otherCompany.Id), default);
        await repository.SetProjectExecutionUnitAsync(root.Id, unit.Id, "admin", default);
        await repository.SetMainProjectStaffingAsync(root.Id, new("staff-pm", [], ["staff-worker"]), "admin", default);
        await repository.SetRolePermissionsAsync("Engineer", [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProjectDesignerAssign], default);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", ProjectCenterPermissions.Write, ProjectCenterPermissions.Tab("information"), AuthorizationActions.ProjectPhaseOwnersManage);
        const string customPosition = "custom-" + "22222222" + "22222222" + "22222222" + "22222222";
        var positionSettings = await repository.GetProjectPermissionSettingsAsync(default);
        var positionRules = positionSettings.Rules.ToDictionary(pair => pair.Key, pair => pair.Value);
        positionRules[customPosition] = [];
        await repository.UpdateProjectPermissionSettingsAsync(positionSettings with
        {
            Rules = positionRules,
            CustomPositions = [new(customPosition, "项目协调员", "测试岗位")]
        }, default);
        var authorization = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(authorization with { Templates = authorization.Templates.Select(t => t.RoleCode == "Engineer"
            ? t with { Grants = t.Grants.Select(g => g.Permission switch
            {
                AuthorizationActions.ProjectPhaseOwnersManage => g with { Scopes = ["root-primary-manager"] },
                PermissionCodes.ProjectDesignerAssign => g with { Scopes = ["root-primary-manager", "MainDesigner"] },
                _ => g
            }).ToArray() } : t).ToArray() }, authorization.Revision, default);
        void Authenticate(string username) {
            var jwt = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, username), new(ClaimTypes.Role, "Engineer")], expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
            client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        }
        Authenticate("staff-pm");
        var keys = new[] { "ElectricalEngineer", "ElectricalHardware", "SoftwareEngineer", "MechanicalAssembly", "ElectricalAssembly" };
        foreach (var project in new[] { root, child }) {
            var owner = project.Id == root.Id ? "staff-pm" : "staff-worker";
            var owners = keys.ToDictionary(key => key, _ => owner);
            owners["Acceptance"] = "staff-pm";
            var response = await client.PutAsJsonAsync($"/api/projects/{project.Id}/phase-owners", new { phaseOwners = owners });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var saved = (await client.GetFromJsonAsync<Project>($"/api/projects/{project.Id}"))!;
            Assert.All(keys, key => Assert.Equal(owner, saved.PhaseOwners[key]));
        }
        var childOwners = keys.ToDictionary(key => key, _ => "staff-worker");
        childOwners["ElectricalEngineer"] = "";
        childOwners["Acceptance"] = "staff-pm";
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/projects/{child.Id}/phase-owners", new { phaseOwners = childOwners })).StatusCode);
        var cleared = (await client.GetFromJsonAsync<Project>($"/api/projects/{child.Id}"))!;
        Assert.False(cleared.PhaseOwners.ContainsKey("ElectricalEngineer"));
        Assert.Equal("staff-worker", cleared.PhaseOwners["ElectricalHardware"]);
        Assert.Equal("staff-pm", cleared.PhaseOwners["Acceptance"]);
        Assert.Equal("staff-pm", (await client.GetFromJsonAsync<Project>($"/api/projects/{root.Id}"))!.PhaseOwners["ElectricalEngineer"]);
        var scope = $"/api/projects/{child.Id}/phase-owners/MechanicalAssembly";
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(scope, new { phaseOwners = new Dictionary<string, string> { ["MechanicalAssembly"] = "staff-pm" } })).StatusCode);
        Assert.Equal("staff-pm", (await repository.FindProjectAsync(child.Id, default))!.PhaseOwners["MechanicalAssembly"]);
        Assert.False((await client.PutAsJsonAsync(scope, new { phaseOwners = childOwners })).IsSuccessStatusCode);
        var clear = new { phaseOwners = new Dictionary<string, string> { ["MechanicalAssembly"] = "" } };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(scope, clear)).StatusCode);
        var afterClear = (await repository.FindProjectAsync(child.Id, default))!;
        Assert.False(afterClear.PhaseOwners.ContainsKey("MechanicalAssembly"));
        Assert.Equal("staff-worker", afterClear.PhaseOwners["ElectricalHardware"]);
        Assert.Equal("staff-pm", afterClear.PhaseOwners["Acceptance"]);
        Assert.Equal("staff-pm", (await repository.FindProjectAsync(root.Id, default))!.PhaseOwners["MechanicalAssembly"]);
        var patch = $"/api/projects/{child.Id}/phase-owners";
        var selected = new { phaseOwners = new Dictionary<string, string> { ["MECHANICALASSEMBLY"] = "staff-pm", ["ElectricalAssembly"] = "" } };
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync(patch, selected)).StatusCode);
        var afterPatch = (await repository.FindProjectAsync(child.Id, default))!;
        Assert.Equal("staff-pm", afterPatch.PhaseOwners["MechanicalAssembly"]);
        Assert.False(afterPatch.PhaseOwners.ContainsKey("ElectricalAssembly"));
        Assert.Equal("staff-worker", afterPatch.PhaseOwners["ElectricalHardware"]);
        Assert.Equal("staff-pm", afterPatch.PhaseOwners["Acceptance"]);
        var softwareScope = $"{patch}/SoftwareEngineer";
        foreach (var ineligible in new[] { "staff-other-company", "staff-disabled" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(softwareScope,
                new { phaseOwners = new Dictionary<string, string> { ["SoftwareEngineer"] = ineligible } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(softwareScope,
            new { phaseOwners = new Dictionary<string, string> { ["SoftwareEngineer"] = "" } })).StatusCode);
        Assert.False((await repository.FindProjectAsync(child.Id, default))!.PhaseOwners.ContainsKey("SoftwareEngineer"));
        Assert.Equal("staff-pm", (await repository.FindProjectAsync(root.Id, default))!.PhaseOwners["SoftwareEngineer"]);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync(patch,
            new { phaseOwners = new { softwareengineer = "staff-worker" } })).StatusCode);
        Assert.Equal("staff-worker", (await client.GetFromJsonAsync<Project>($"/api/projects/{child.Id}"))!.PhaseOwners["SoftwareEngineer"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync(patch, new { phaseOwners = new Dictionary<string, string>() })).StatusCode);
        var invalid = new { phaseOwners = new Dictionary<string, string> { ["ElectricalHardware"] = "", ["Unknown"] = "" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync(patch, invalid)).StatusCode);
        Assert.Equal("staff-worker", (await repository.FindProjectAsync(child.Id, default))!.PhaseOwners["ElectricalHardware"]);
        Authenticate("staff-outsider");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync(patch, selected)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(scope, clear)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(softwareScope,
            new { phaseOwners = new Dictionary<string, string> { ["SoftwareEngineer"] = "staff-outsider" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{root.Id}/phase-owners", new { phaseOwners = childOwners })).StatusCode);

        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", PermissionCodes.ProjectExecutionAssign, PermissionCodes.ProjectStaffingManage);
        Authenticate("staff-pm");
        var independent = (await client.GetFromJsonAsync<Project>($"/api/projects/{child.Id}"))!;
        Assert.False(independent.CanAssignChildProjectManager);
        Assert.False(independent.CanAssignCustomProjectPositions);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{child.Id}/manager", new { projectManager = "staff-pm" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{child.Id}/position-members",
            new { members = new Dictionary<string, string[]> { [customPosition] = ["staff-outsider"] } })).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", PermissionCodes.ProjectChildManagerAssign, PermissionCodes.ProjectCustomPositionAssign);
        var accessible = (await client.GetFromJsonAsync<Project>($"/api/projects/{root.Id}"))!;
        Assert.True(accessible.CanAssignExecutionUnit);
        Assert.True(accessible.CanManageMainStaffing);
        Assert.False(accessible.CanReassignPrimaryManager);
        Assert.True(accessible.CanAssignDesigners);
        Assert.True(accessible.CanManagePhaseOwners);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/projects/{root.Id}/designers", new { designers = new[] { "staff-worker" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = new[] { "staff-outsider" } })).StatusCode);
        Assert.Equal(["staff-worker"], (await repository.FindProjectAsync(root.Id, default))!.Designers);
        Assert.Equal(["staff-outsider"], (await repository.FindProjectAsync(child.Id, default))!.Designers);
        var nonLeadChild = (await client.GetFromJsonAsync<Project>($"/api/projects/{child.Id}"))!;
        Assert.True(nonLeadChild.CanAssignChildProjectManager);
        var childManagerUrl = $"/api/projects/{child.Id}/manager";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(childManagerUrl, new { projectManager = "staff-disabled" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(childManagerUrl, new { projectManager = "staff-other-company" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(childManagerUrl, new { projectManager = "staff-outsider" })).StatusCode);
        Assert.Equal("staff-outsider", (await repository.FindProjectAsync(child.Id, default))!.DirectStaffing!.PrimaryManager);
        Assert.True(nonLeadChild.CanAssignCustomProjectPositions);
        var assignedPositions = new Dictionary<string, string[]> { [customPosition] = ["staff-outsider"] };
        var positionReply = await client.PutAsJsonAsync($"/api/projects/{child.Id}/position-members", new { members = assignedPositions });
        Assert.Equal(HttpStatusCode.OK, positionReply.StatusCode);
        Assert.Equal("staff-outsider", Assert.Single((await positionReply.Content.ReadFromJsonAsync<Project>())!.CustomPositionMembers[customPosition]));

        Authenticate("staff-worker");
        var leadChild = (await client.GetFromJsonAsync<Project>($"/api/projects/{child.Id}"))!;
        Assert.True(leadChild.CanAssignDesigners);
        Assert.False(leadChild.CanManagePhaseOwners);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = new[] { "staff-outsider" } })).StatusCode);
        Authenticate("staff-outsider");
        Assert.False((await client.GetFromJsonAsync<Project>($"/api/projects/{child.Id}"))!.CanAssignDesigners);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = Array.Empty<string>() })).StatusCode);

        // 协同经理可配置主设计，但即使有转让权限，也不能经同一个请求替换现任主经理。
        await repository.SetMainProjectStaffingAsync(root.Id, new("staff-pm", ["staff-worker"], ["staff-worker"]), "admin", default);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", "project.staffing.replace-self");
        authorization = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(authorization with
        {
            Templates = authorization.Templates.Select(t => t.RoleCode == "Engineer"
                ? t with { Grants = t.Grants.Select(g => g.Permission == PermissionCodes.ProjectStaffingManage
                    ? g with { Scopes = ["project-manager"] } : g).ToArray() } : t).ToArray()
        }, authorization.Revision, default);
        var staffing = $"/api/projects/{root.Id}/staffing";
        var transfer = new { primaryProjectManager = "staff-worker", collaborativeProjectManagers = new[] { "staff-pm" }, designLeads = new[] { "staff-outsider" } };
        Authenticate("staff-worker");
        var collaborator = (await client.GetFromJsonAsync<Project>($"/api/projects/{root.Id}"))!;
        Assert.True(collaborator.CanManageMainStaffing);
        Assert.False(collaborator.CanReassignPrimaryManager);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(staffing, transfer)).StatusCode);
        var unchanged = (await repository.FindProjectAsync(root.Id, default))!;
        Assert.Equal("staff-pm", unchanged.PrimaryProjectManager);
        Assert.Equal("staff-worker", Assert.Single(unchanged.DesignLeads));
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(staffing, new
        {
            primaryProjectManager = "staff-pm", collaborativeProjectManagers = new[] { "staff-worker" },
            designLeads = new[] { "staff-worker", "staff-outsider" }
        })).StatusCode);
        Authenticate("staff-pm");
        Assert.True((await client.GetFromJsonAsync<Project>($"/api/projects/{root.Id}"))!.CanReassignPrimaryManager);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(staffing, transfer)).StatusCode);
        Assert.Equal("staff-worker", (await repository.FindProjectAsync(root.Id, default))!.PrimaryProjectManager);
        Assert.Equal("staff-outsider", (await repository.FindProjectAsync(child.Id, default))!.PrimaryProjectManager);
        Assert.False((await client.GetFromJsonAsync<Project>($"/api/projects/{root.Id}"))!.CanReassignPrimaryManager);

        authorization = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(authorization with
        {
            Templates = authorization.Templates.Select(template => template.RoleCode == "Engineer"
                ? template with { Grants = template.Grants.Where(grant => grant.Permission != ProjectCenterPermissions.Write).ToArray() }
                : template).ToArray()
        }, authorization.Revision, default);
        Authenticate("staff-worker");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = Array.Empty<string>() })).StatusCode);
        Authenticate("staff-pm");
        var readOnly = (await client.GetFromJsonAsync<Project>($"/api/projects/{root.Id}"))!;
        Assert.False(readOnly.CanAssignExecutionUnit);
        Assert.False(readOnly.CanManageMainStaffing);
        Assert.False(readOnly.CanAssignDesigners);
        Assert.False((await client.GetFromJsonAsync<Project>($"/api/projects/{child.Id}"))!.CanAssignDesigners);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{root.Id}/phase-owners", new { phaseOwners = childOwners })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{child.Id}/position-members", new { members = assignedPositions })).StatusCode);
    }
}
