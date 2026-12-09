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
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectWorkbenchApiTests(PdmApiFactory factory) : IClassFixture<PdmApiFactory>
{
    [Fact]
    public async Task ReviewScopesRespectContentPermissionsAndDepartmentAuthority()
    {
        using var client = factory.CreateClient();
        Authorize(client, "engineer", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/workbench?scope=division")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/workbench?scope=unknown")).StatusCode);
        var response = await client.GetAsync("/api/workbench?scope=company");
        response.EnsureSuccessStatusCode();
        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using var services = factory.Services.CreateScope();
        var repository = services.ServiceProvider.GetRequiredService<IPdmRepository>();
        foreach (var item in data.RootElement.GetProperty("projects").EnumerateArray())
        {
            var id = item.GetProperty("project").GetProperty("id").GetGuid();
            Assert.True(await repository.HasProjectContentReadAccessAsync(id, "engineer", UserRole.Engineer, default));
        }
        Assert.Contains("company", data.RootElement.GetProperty("scopes").EnumerateArray().Select(value => value.GetString()));
        (await client.GetAsync("/api/workbench?scope=personal")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task WorkbenchRequiresLoginAndRejectsUnauthorizedViews()
    {
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var authorization = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(authorization with { Templates = authorization.Templates.Select(t => t.RoleCode == "Engineer"
            ? t with { Grants = t.Grants.Where(g => g.Permission != "workbench.view.manager").ToArray() } : t).ToArray() }, authorization.Revision, default);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/workbench")).StatusCode);
        Authorize(client, "engineer", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/workbench?view=manager")).StatusCode);
        var response = await client.GetAsync("/api/workbench?view=engineer");
        response.EnsureSuccessStatusCode();
        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("engineer", data.RootElement.GetProperty("view").GetString());
        Assert.All(data.RootElement.GetProperty("projects").EnumerateArray(), item => Assert.Equal(JsonValueKind.Null, item.GetProperty("budget").ValueKind));
    }

    [Theory]
    [InlineData("workbench.view.quality", "quality")]
    [InlineData("workbench.all", "division")]
    public async Task WorkbenchViewUsesTheActualProjectGrantIncludingCompanyScopeAndRevocation(string permission, string view)
    {
        await using var isolatedFactory = new PdmApiFactory();
        using var client = isolatedFactory.CreateClient();
        var repository = isolatedFactory.Services.GetRequiredService<IPdmRepository>();
        var organizations = (await repository.GetOrganizationDirectoryAsync(default)).Organizations;
        var company = organizations[0].Id;
        var otherCompany = organizations.First(item => item.Id != company).Id;
        var customer = (await repository.ListCustomersAsync(true, default))[0].Id;
        const string actor = "workbench-scoped-reader";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "指定工作台范围", "unused", UserRole.Engineer, true, CompanyId: company), default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [company], "admin", default);
        await repository.SetRolePermissionsAsync("Engineer", [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView], default);
        Task<Project> Create(Guid organization, string name) => repository.CreateNumberedProjectAsync(new(organization, "P", 0, customer,
            name, null, new DateOnly(2026, 12, 9), 1, "admin", @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        var allowed = await Create(company, "工作台已授权主项目");
        var unrelated = await Create(company, "同公司仅可查看的主项目");
        var foreign = await Create(otherCompany, "跨公司项目");
        var child = await repository.CreateSubprojectAsync(new(allowed.Id, "仅可查看的子项目", null, 1), default);
        var risk = new ProjectWorkbenchRisk(Guid.NewGuid(), child.Id, "未授予岗位视角的项目风险", "工作台回归", actor,
            new DateOnly(2026, 12, 9), "warning", actor, DateTimeOffset.UtcNow);
        await isolatedFactory.Services.GetRequiredService<IProjectWorkbenchRiskRepository>().SaveAsync(risk, default);

        const string templateKey = "workbench-scoped-role";
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var template = new AuthorizationTemplate(templateKey, "指定单项岗位视角", "", [new(permission, ["company"])], ProjectAssignable: true);
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), actor, templateKey, company, "project", allowed.Id);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [.. settings.Templates, template],
            Assignments = [.. settings.Assignments, assignment]
        }, settings.Revision, default);
        Authorize(client, actor, "Engineer");
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        async Task<ProjectWorkbench> Read(string query)
            => (await client.GetFromJsonAsync<ProjectWorkbench>("/api/workbench" + query))!;

        var explicitCompany = await Read($"?view={view}&scope=company");
        Assert.Equal(view, explicitCompany.View);
        Assert.Equal(allowed.Id, Assert.Single(explicitCompany.Projects).Project.Id);
        Assert.NotNull(explicitCompany.Projects[0].Quality);
        Assert.DoesNotContain(explicitCompany.Risks, item => item.Id == risk.Id);
        Assert.Equal(allowed.Id, Assert.Single((await Read($"?view={view}")).Projects).Project.Id);
        Assert.Equal(allowed.Id, Assert.Single((await Read("")).Projects).Project.Id);
        Assert.Empty((await Read($"?view={view}&scope=company&projectId={unrelated.Id}")).Projects);

        var ordinary = await Read("?view=&scope=company");
        Assert.Contains(ordinary.Projects, item => item.Project.Id == allowed.Id);
        Assert.Null(Assert.Single(ordinary.Projects, item => item.Project.Id == unrelated.Id).Quality);
        Assert.Null(Assert.Single(ordinary.Projects, item => item.Project.Id == child.Id).Quality);
        Assert.DoesNotContain(ordinary.Projects, item => item.Project.Id == foreign.Id);
        Assert.Contains(ordinary.Risks, item => item.Id == risk.Id);

        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Assignments = settings.Assignments.Select(item => item.Id == assignment.Id ? item with { TargetId = child.Id } : item).ToArray()
        }, settings.Revision, default);
        var childView = await Read($"?view={view}&scope=company");
        Assert.Equal(child.Id, Assert.Single(childView.Projects).Project.Id);
        Assert.Contains(childView.Risks, item => item.Id == risk.Id);

        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Assignments = settings.Assignments.Where(item => item.Id != assignment.Id).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/workbench?view={view}&scope=company")).StatusCode);
        Assert.Contains((await Read("?scope=company")).Projects, item => item.Project.Id == allowed.Id);
    }

    [Fact]
    public async Task RiskLifecycleValidatesInputPersistsAndClosesWithAudit()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var companyId = directory.Organizations[0].Id;
        var unit = await repository.SaveOrganizationUnitAsync(new(null, companyId, null, "WBTEST", "工作台测试部门", OrganizationUnitKind.Department, true, 0), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "workbench-owner", "风险负责人", "unused", UserRole.Engineer, true, CompanyId: companyId), default);
        await repository.SetOrganizationMembershipsAsync("workbench-owner", [unit.Id], unit.Id, default);
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var project = await repository.CreateNumberedProjectAsync(new(companyId, "P", 0, customer.Id, "工作台风险接口测试", null,
            new DateOnly(2026, 10, 5), 1, "admin", @"D:\PDM\Vault", @"D:\PDM\Release"), default);
        var owner = "workbench-owner";
        using var client = factory.CreateClient();
        Authorize(client, "admin", "Administrator");
        client.DefaultRequestHeaders.Add("X-Company-Id", companyId.ToString());
        var command = new { title = "工作台接口验收风险", impact = "核对交付节点", owner, dueDate = "2026-10-10", severity = "warning" };
        var invalid = await client.PostAsJsonAsync($"/api/projects/{project.Id}/risks", command with { title = "" });
        Assert.False(invalid.IsSuccessStatusCode);
        var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/risks", command);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = body.RootElement.GetProperty("id").GetGuid();
        var view = await client.GetFromJsonAsync<ProjectWorkbench>("/api/workbench?view=division");
        Assert.Contains(view!.Risks, risk => risk.Id == id && risk.CanClose && !risk.Closed);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/workbench/risks/{id}/close", null)).StatusCode);
        var risk = await scope.ServiceProvider.GetRequiredService<IProjectWorkbenchRiskRepository>().FindAsync(id, default);
        Assert.True(risk!.Closed);
        Assert.Equal("admin", risk.ClosedBy);
    }

    [Fact]
    public async Task CalendarEndpointRequiresLoginAndOnlyReturnsAuthorizedProjects()
    {
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/project-calendar")).StatusCode);
        Authorize(client, "engineer", "Engineer");
        var response = await client.GetAsync("/api/project-calendar"); response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<ProjectWorkbench>();
        using var scope = factory.Services.CreateScope(); var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        foreach (var item in data!.Projects)
        {
            Assert.True(await repository.HasProjectContentReadAccessAsync(item.Project.Id, "engineer", UserRole.Engineer, default));
            Assert.Null(item.Budget);
        }
    }

    [Fact]
    public async Task ShortTermGoalCreatesAndUpdatesOneProjectManagerTodo()
    {
        using var scope = factory.Services.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var company = (await projects.GetOrganizationDirectoryAsync(default)).Organizations[0].Id;
        var customer = (await projects.ListCustomersAsync(true, default))[0];
        var project = await projects.CreateNumberedProjectAsync(new(company, "P", 0, customer.Id, "短期目标验收", null,
            new DateOnly(2026, 12, 31), 1, "admin", @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        await projects.SetMainProjectStaffingAsync(project.Id, new("engineer", [], []), "admin", default);
        var path = $"/api/projects/{project.Id}/short-term-goal";
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var input = new { content = "确认设计验收", dueDate = "2026-12-22", expectedRowVersion = 0L };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync(path, input)).StatusCode);
        Authorize(client, "admin", "Administrator");
        var initial = await client.GetAsync(path);
        initial.EnsureSuccessStatusCode();
        using var initialJson = JsonDocument.Parse(await initial.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, initialJson.RootElement.GetProperty("goal").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, input with { dueDate = "0001-01-01" })).StatusCode);

        var saved = await client.PutAsJsonAsync(path, input);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var goal = (await saved.Content.ReadFromJsonAsync<ProjectShortTermGoal>())!;
        Assert.Equal("engineer", goal.Recipient);
        Assert.Equal(1, goal.RowVersion);
        var beforeUpdate = Assert.Single(await projects.ListUserNotificationsAsync("engineer", 200, default),
            todo => todo.SourceKey == ProjectShortTermGoalRules.TodoKey(project.Id));
        Assert.Equal(goal.DueDate, beforeUpdate.DueDate);

        var updatedInput = input with { content = "完成设计验收", dueDate = "2026-12-24", expectedRowVersion = goal.RowVersion };
        var update = await client.PutAsJsonAsync(path, updatedInput);
        update.EnsureSuccessStatusCode();
        var updated = (await update.Content.ReadFromJsonAsync<ProjectShortTermGoal>())!;
        Assert.Equal(2, updated.RowVersion);
        (await client.PutAsJsonAsync(path, updatedInput)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, input)).StatusCode);
        var todo = Assert.Single(await projects.ListUserNotificationsAsync("engineer", 200, default), item => item.SourceKey == beforeUpdate.SourceKey);
        Assert.Equal(beforeUpdate.Id, todo.Id);
        Assert.Equal(updated.Content, todo.Content);
        Assert.Equal(updated.DueDate, todo.DueDate);
        var lookup = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(updated.Content, lookup.GetProperty("goal").GetProperty("content").GetString());
    }

    private static void Authorize(HttpClient client, string username, string role)
    {
        var jwt = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
    }
}
