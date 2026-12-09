using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectRecordReadAccessTests(PdmApiFactory factory) : IClassFixture<PdmApiFactory>
{
    [Fact]
    public async Task BatchPreservesPerProjectWindowsAndDoesNotExposeRecordsAcrossScopes()
    {
        await using var isolated = new PdmApiFactory();
        using var admin = isolated.CreateClient();
        using var reader = isolated.CreateClient();
        using var services = isolated.Services.CreateScope();
        var repository = services.ServiceProvider.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.Where(company => company.IsActive).ToArray();
        var companyId = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var customer = (await repository.ListCustomersAsync(false, default)).First();
        Task<Project> ProjectIn(Guid company) => repository.CreateNumberedProjectAsync(new(company, "P", 2,
            customer.Id, "同名记录验收项目", null, null, 1, "admin", @"C:\qa-records", @"C:\qa-release"), default);
        var root = await ProjectIn(companyId);
        var readable = await repository.CreateSubprojectAsync(new(root.Id, "同名子项目", null, 1), default);
        var denied = await repository.CreateSubprojectAsync(new(root.Id, "同名子项目", null, 1), default);
        var unrelated = await ProjectIn(companyId);
        var foreign = await ProjectIn(companies.First(company => company.Id != companyId).Id);
        var username = "batch-record-" + Guid.NewGuid().ToString("N")[..12];
        var roles = await ApiTestAuthorization.CreateRoleAsync(repository, "项目记录批读测试", "项目导航及逐项目授权", "Engineer", default);
        var role = roles.Roles.Single(value => value.Name == "项目记录批读测试").Role;
        await repository.CreateUserAsync(new(Guid.NewGuid(), username, "项目记录测试", "unused", UserRole.Engineer, true, RoleCode: role, CompanyId: companyId), default);

        Authorize(admin, "admin", "Administrator");
        var settings = AuthorizationPolicy.UpdateRole(await repository.GetAuthorizationSettingsAsync(default), role, [PermissionCodes.ProjectView]);
        var recordsRole = new AuthorizationTemplate("qa-records-batch-scope", "指定项目记录查询", "", [new(ProjectCenterPermissions.Tab("records"), ["company"])], ProjectAssignable: true);
        var assignments = new[] { root, readable, unrelated }.Select(project => new AuthorizationAssignment(Guid.NewGuid(), username, recordsRole.Key, companyId, "project", project.Id));
        using var configured = await admin.PutAsJsonAsync("/api/authorization-center", settings with
        {
            Templates = [.. settings.Templates, recordsRole], Assignments = [.. settings.Assignments, .. assignments]
        });
        Assert.True(configured.IsSuccessStatusCode, await configured.Content.ReadAsStringAsync());
        var saved = (await configured.Content.ReadFromJsonAsync<AuthorizationSettings>())!;

        var past = DateTimeOffset.UtcNow.AddDays(-1);
        async Task<AuditEntry> Add(Project project, string action, DateTimeOffset at, string detail)
        {
            var entry = new AuditEntry(Guid.NewGuid(), at, "admin", action, nameof(Project), project.Id.ToString(), detail);
            await repository.AppendAuditAsync(entry, default);
            return entry;
        }
        var expired = await Add(root, "project.manager-note", past, "已落在200条以外");
        for (var i = 1; i <= 205; i++)
            await Add(root, "archive.download", past.AddSeconds(i), "页面无需展示的真实审计类型");
        var parentNote = await Add(root, "project.manager-note", past.AddMinutes(10), "主项目备注");
        var childNote = await Add(readable, "project.todo.create", past.AddMinutes(10), "同名子项目的待办");
        var released = await Add(readable, "release-package.publish", past.AddMinutes(11), "同名子项目发布");
        var completed = new AuditEntry(Guid.NewGuid(), past.AddMinutes(12), "admin", "project-plan.progress", nameof(ProjectPlanTask), Guid.NewGuid().ToString(), "项目启动；100%") { ProjectScopeId = readable.Id };
        await repository.AppendAuditAsync(completed, default);
        await Add(denied, "project.manager-note", past.AddMinutes(12), "不可读取的同名子项目");
        await Add(unrelated, "project.manager-note", past.AddMinutes(12), "同名但不同家族的项目");
        await Add(foreign, "project.manager-note", past.AddMinutes(12), "同名但不同公司的项目");

        var parameters = string.Join('&', new[] { root, readable, denied, unrelated, foreign, readable }.Select(project => $"projectIds={project.Id}"));
        var request = $"/api/projects/{root.Id}/record-audits?{parameters}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await reader.GetAsync(request)).StatusCode);
        Authorize(reader, username, "Engineer");
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/api/projects/{unrelated.Id}/audit?take=200")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync($"/api/projects/{denied.Id}/audit?take=200")).StatusCode);
        var oldWindow = await reader.GetFromJsonAsync<AuditEntry[]>($"/api/projects/{root.Id}/audit?take=200");
        Assert.Equal(200, oldWindow!.Length);
        Assert.DoesNotContain(oldWindow, row => row.Id == expired.Id);
        var rows = (await reader.GetFromJsonAsync<ProjectRecordAuditResult[]>(request))!.ToDictionary(row => row.ProjectId);
        Assert.Equal(5, rows.Count);
        Assert.Equal(parentNote.Id, Assert.Single(rows[root.Id].Entries).Id);
        Assert.Equal(new[] { completed.Id, released.Id, childNote.Id }, rows[readable.Id].Entries.Select(row => row.Id));
        foreach (var project in new[] { denied, unrelated, foreign })
        {
            Assert.Equal(403, rows[project.Id].Status);
            Assert.Empty(rows[project.Id].Entries);
        }

        using var revoked = await admin.PutAsJsonAsync("/api/authorization-center", saved with
        { Assignments = saved.Assignments.Where(assignment => assignment.TargetId != readable.Id).ToArray() });
        Assert.True(revoked.IsSuccessStatusCode, await revoked.Content.ReadAsStringAsync());
        rows = (await reader.GetFromJsonAsync<ProjectRecordAuditResult[]>(request))!.ToDictionary(row => row.ProjectId);
        Assert.Equal(200, rows[root.Id].Status);
        Assert.Equal(403, rows[readable.Id].Status);
        Assert.Empty(rows[readable.Id].Entries);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync($"/api/projects/{readable.Id}/audit?take=200")).StatusCode);
    }

    [Fact]
    public async Task VisibleProjectRecordsAreReadableWithoutContentAuditOrMaintenancePermission()
    {
        using var client = factory.CreateClient();
        var projectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var url = $"/api/projects/{projectId}/audit?take=200";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
        Authorize(client, "admin", "Administrator");
        var roleName = "记录只读测试-" + Guid.NewGuid().ToString("N");
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var directory = await ApiTestAuthorization.CreateRoleAsync(repository, roleName, "只有项目记录查看权限", "Engineer", default);
        var roleCode = directory.Roles.Single(role => role.Name == roleName).Role;
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        (await client.PutAsJsonAsync("/api/authorization-center", AuthorizationPolicy.UpdateRole(settings, roleCode,
            [PermissionCodes.ProjectView, ProjectCenterPermissions.Tab("records")]))).EnsureSuccessStatusCode();
        Assert.IsType<InMemoryPdmRepository>(repository);
        var username = "record-reader-" + Guid.NewGuid().ToString("N");
        await repository.CreateUserAsync(new(Guid.NewGuid(), username, "记录查看人员", "unused", UserRole.Engineer, true, RoleCode: roleCode, CompanyId: Guid.Parse("70000000-0000-0000-0000-000000000001")), default);
        var note = new AuditEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "admin", "project.manager-note", "Project", projectId.ToString(), "其他人员维护的记录");
        await repository.AppendAuditAsync(note, default);
        Authorize(client, username, "Engineer");
        var response = await client.GetAsync(url); response.EnsureSuccessStatusCode();
        var records = await response.Content.ReadFromJsonAsync<List<AuditEntry>>();
        Assert.Contains(records!, item => item.Id == note.Id && item.Detail == note.Detail);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{projectId}/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/projects/{projectId}/manager-notes", new { content = "不允许新增的记录" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/projects/{projectId}/todos", new { content = "不允许推送的待办", recipientUsernames = new[] { username } })).StatusCode);
        Authorize(client, "admin", "Administrator");
        settings = await repository.GetAuthorizationSettingsAsync(default);
        (await client.PutAsJsonAsync("/api/authorization-center", AuthorizationPolicy.UpdateRole(settings, roleCode, []))).EnsureSuccessStatusCode();
        Authorize(client, username, "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
    }

    private static void Authorize(HttpClient client, string username, string role)
    {
        var jwt = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role)],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
    }
}
