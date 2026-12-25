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

public sealed class ProjectCenterPermissionApiTests
{
    [Fact]
    public async Task NonStandardMaterialCopyRequiresScopedCreateAndRechecksRevocation()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetOrganizationDirectoryAsync(default)).Organizations;
        var company = companies[0].Id;
        var customer = (await repository.ListCustomersAsync(true, default))[0].Id;
        const string actor = "engineer";
        Task<Project> Create(Guid org, string name) => repository.CreateNumberedProjectAsync(new(org, "P", 0, customer, name, null,
            new DateOnly(2026, 12, 29), 1, "admin", "C:/test/vault", "C:/test/release"), default);
        var own = await Create(company, "非标副本授权项目");
        var other = await Create(company, "未授权项目");
        var foreign = await Create(companies.First(item => item.Id != company).Id, "其他公司");
        await repository.SetMainProjectStaffingAsync(own.Id, new(actor, [], []), "admin", default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [company], "admin", default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor, nameof(UserRole.Engineer)));
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var command = new CreateBomMaterialCopyRequest(Guid.NewGuid(), "定位板", "A-100", "铝合金", "氧化", "无", 2, Guid.NewGuid());
        async Task<HttpStatusCode> Copy(Guid id) =>
            (await client.PostAsJsonAsync($"/api/projects/{id}/boms/non-standard/copies", command)).StatusCode;
        string[] edit = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("bom"),
            ProjectCenterPermissions.Write, PermissionCodes.BomMechanicalEdit, "bom.mechanical.row.view"];
        await repository.SetRolePermissionsAsync("Engineer", edit, default);
        Assert.Equal(HttpStatusCode.Forbidden, await Copy(own.Id));
        var previous = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(previous with
        {
            Templates = previous.Templates.Select(template => template.RoleCode == "Engineer"
                ? template with { Grants = [.. template.Grants, new("bom.mechanical.row.create", ["MainManager"])] }
                : template).ToArray()
        }, previous.Revision, default);
        // 有权创建后才查找原件。测试项目为空，不能在其他项目推断原件是否存在。
        Assert.Equal(HttpStatusCode.NotFound, await Copy(own.Id));
        Assert.Equal(HttpStatusCode.Forbidden, await Copy(other.Id));
        Assert.Equal(HttpStatusCode.Forbidden, await Copy(foreign.Id));
        await repository.SetRolePermissionsAsync("Engineer", edit, default);
        Assert.Equal(HttpStatusCode.Forbidden, await Copy(own.Id));
        Assert.Empty(await repository.GetBomAsync(own.Id, BomKind.NonStandard, default));
    }

    [Fact]
    public async Task U9HistoryAndPreflightEnforceSeparateTabsAndCategoryPermissions()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var projectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        const string actor = "engineer";
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor, nameof(UserRole.Engineer)));
        client.DefaultRequestHeaders.Add("X-Company-Id", "70000000-0000-0000-0000-000000000001");
        string[] basePermissions = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView];
        var bom = ProjectCenterPermissions.Tab("bom");
        var release = ProjectCenterPermissions.Tab("release");
        const string mechanical = "bom.mechanical.row.view";
        var root = $"/api/projects/{projectId}";
        var draft = new ReleasePackage(Guid.NewGuid(), projectId, "PREVIEW-1", ReleasePackageState.Draft,
            Guid.NewGuid(), "BOM", "BOM", [], DateTimeOffset.UtcNow, null, null)
        { Scope = ReleaseScope.StandardFormal, StandardBomSnapshot = [
            new(Guid.NewGuid(), projectId, BomKind.Standard, 1, "TEST-X", "核对测试物料", 1, "001", null, null, "W1", true)] };
        await repository.CreateReleasePackageAsync(draft, default);
        var preview = $"{root}/u9-sync-blockers?releasePackageId={draft.Id}";
        await repository.SetRolePermissionsAsync("Engineer", [..basePermissions, bom], default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{root}/u9-sync-history")).StatusCode);
        await repository.SetRolePermissionsAsync("Engineer", [..basePermissions, bom, mechanical], default);
        (await client.GetAsync($"{root}/u9-sync-history")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(preview)).StatusCode);
        await repository.SetRolePermissionsAsync("Engineer", [..basePermissions, release, "release.view", mechanical], default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{root}/u9-sync-history")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{root}/u9-sync-blockers")).StatusCode);
        var warnings = await client.GetFromJsonAsync<U9SyncBlocker[]>(preview);
        Assert.Contains(warnings!, w => w.MaterialCode == "TEST-X" && w.ReleasePackageId == draft.Id);
        await repository.SetRolePermissionsAsync("Engineer", [..basePermissions, release, "release.view", "bom.electrical.row.view"], default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(preview)).StatusCode);
    }

    [Fact]
    public async Task MechanicalClassificationCheckEnforcesTabAndRowScopeOnEveryRead()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetOrganizationDirectoryAsync(default)).Organizations;
        var company = companies[0].Id;
        var customer = (await repository.ListCustomersAsync(true, default))[0].Id;
        const string actor = "engineer";
        const string permission = "bom.mechanical.row.view";
        Task<Project> Create(Guid org, string name) => repository.CreateNumberedProjectAsync(new(org, "P", 0, customer, name, null,
            new DateOnly(2026, 12, 29), 1, "admin", "C:/test/vault", "C:/test/release"), default);
        var own = await Create(company, "分类权限本人项目");
        var other = await Create(company, "分类权限同公司其他项目");
        var foreign = await Create(companies.First(item => item.Id != company).Id, "分类权限跨公司项目");
        await repository.SetMainProjectStaffingAsync(own.Id, new(actor, [], []), "admin", default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [company], "admin", default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor, nameof(UserRole.Engineer)));
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        string Url(Guid id) => $"/api/projects/{id}/bom-classification-check";
        string[] read = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("bom")];
        await repository.SetRolePermissionsAsync("Engineer", read, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(own.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{own.Id}/bom-source-data")).StatusCode);
        var previous = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(previous with
        {
            Templates = previous.Templates.Select(template => template.RoleCode == "Engineer"
                ? template with { Grants = [.. template.Grants, new(permission, ["MainManager"])] }
                : template).ToArray()
        }, previous.Revision, default);
        (await client.GetAsync($"/api/projects/{own.Id}/bom-source-data")).EnsureSuccessStatusCode();
        var report = await client.GetFromJsonAsync<BomClassificationReport>(Url(own.Id));
        Assert.Empty(report!.Items);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{other.Id}/bom-source-data")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(other.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(foreign.Id))).StatusCode);
        await repository.SetRolePermissionsAsync("Engineer", read, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(own.Id))).StatusCode);
    }

    [Theory]
    [InlineData(PermissionCodes.ProjectContentReset)]
    [InlineData(ProjectCenterPermissions.Write)]
    [InlineData(PermissionCodes.ProjectContentView)]
    public async Task ResetAndRestoreRequireCurrentAccessToEveryIncludedProject(string restricted)
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var store = factory.Services.GetRequiredService<IProjectContentResetStore>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var otherCompany = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(o => o.Id != company).Id;
        var customer = (await repository.ListCustomersAsync(false, default)).First().Id;
        Task<Project> CreateProject(Guid companyId) => repository.CreateNumberedProjectAsync(
            new(companyId, "P", 2, customer, "重置范围测试", null, null, 1, "admin", @"C:\qa-reset", @"C:\qa-release"), default);
        var root = await CreateProject(company);
        var child = await repository.CreateSubprojectAsync(new(root.Id, "子项目", null, 1), default);
        var foreign = await CreateProject(otherCompany);
        const string actor = "reset-scope";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), actor, "重置测试", "unused", UserRole.Engineer, true, CompanyId: company), default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor, nameof(UserRole.Engineer)));
        var authorization = await repository.GetAuthorizationSettingsAsync(default);
        var codes = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Write, PermissionCodes.ProjectContentReset };
        var role = new AuthorizationTemplate("Engineer", "工程师", "",
            codes.Where(code => code != restricted).Select(code => new AuthorizationGrant(code, ["company"])).ToArray(), "Engineer");
        var scoped = new AuthorizationTemplate("reset-project", "按项目授权", "", [new(restricted, ["company"])], ProjectAssignable: true);
        async Task SetAccess(params Guid[] ids)
        {
            var assignments = ids.Select(id => new AuthorizationAssignment(Guid.NewGuid(), actor, scoped.Key, company, "project", id));
            authorization = await repository.SaveAuthorizationSettingsAsync(authorization with
            {
                Templates = [role, scoped], Assignments = assignments.ToArray()
            }, authorization.Revision, default);
        }
        var snapshot = await store.ResetAsync(root.Id, root.Code, [root.Id, child.Id], "测试快照", actor, DateTimeOffset.UtcNow, false, default);
        var wrongCompany = await store.ResetAsync(root.Id, root.Code, [root.Id, foreign.Id], "跨公司快照", actor, DateTimeOffset.UtcNow, false, default);
        var path = $"/api/projects/{root.Id}/content-reset";
        var readiness = path + "/readiness?includeChildren=true";
        var restore = path + $"/{snapshot.Id}/restore";
        var confirm = new { confirmation = root.Code };
        await SetAccess(root.Id, child.Id);
        var preview = await client.GetFromJsonAsync<ProjectContentResetReadiness>(readiness);
        Assert.Equal(2, preview!.IncludedProjects.Count);
        Assert.Equal(snapshot.Id, Assert.Single(preview.RestorableSnapshots).Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + $"/{wrongCompany.Id}/restore", confirm)).StatusCode);

        await SetAccess(root.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(readiness)).StatusCode);
        var single = await client.GetFromJsonAsync<ProjectContentResetReadiness>(path + "/readiness?includeChildren=false");
        Assert.Empty(single!.RestorableSnapshots);
        foreach (var force in new[] { false, true })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path,
                new { includeChildren = true, reason = "重置验收", confirmation = root.Code, force })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(restore, confirm)).StatusCode);
        Assert.Null((await store.FindSnapshotAsync(snapshot.Id, default))!.RestoredAt);
        await SetAccess(root.Id, child.Id);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(restore, confirm)).StatusCode);
    }

    [Fact]
    public async Task OverviewRecordsMatchTheExistingRecentAuditWindow()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var projects = await repository.ListProjectsAsync(default);
        var root = projects.First(project => project.ParentProjectId is null);
        var family = projects.Where(project => project.Id == root.Id || project.ParentProjectId == root.Id || project.RootProjectId == root.Id).ToArray();
        var now = DateTimeOffset.UtcNow;
        // An old note outside the recent 200 entries must remain outside the overview.
        await repository.AppendAuditAsync(new(Guid.NewGuid(), now.AddDays(-1), "admin", "project.manager-note", "Project", root.Id.ToString(), "旧记录"), default);
        for (var index = 0; index < 200; index++)
            await repository.AppendAuditAsync(new(Guid.NewGuid(), now.AddSeconds(index), "admin", index == 199 ? "project.manager-note" : "project.update", "Project", root.Id.ToString(), "近期记录"), default);
        var expected = await repository.ListProjectOverviewRecordsAsync(family.Select(project => project.Id).ToArray(), 200, default);
        var actual = await client.GetFromJsonAsync<AuditEntry[]>($"/api/projects/{root.Id}/overview-records");
        Assert.Equal(expected, actual);
        Assert.DoesNotContain(actual!, entry => entry.Detail == "旧记录");
        Assert.Contains(actual!, entry => entry.Detail == "近期记录");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{Guid.NewGuid()}/overview-records")).StatusCode);
    }

    [Fact]
    public async Task ProjectDetailUsesTheSameVisibilityAndCapabilitiesAsProjectList()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
        using var projects = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/projects"));
        foreach (var item in projects.RootElement.EnumerateArray().Take(3))
        {
            var id = item.GetProperty("id").GetGuid();
            var detail = await client.GetStringAsync($"/api/projects/{id}");
            Assert.Equal(item.GetRawText(), detail);
        }
    }

    [Fact]
    public async Task ShortTermGoalChecksReadWriteAndManagerScopeOnTheActualProject()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetOrganizationDirectoryAsync(default)).Organizations;
        var company = companies[0].Id;
        var customer = (await repository.ListCustomersAsync(true, default))[0].Id;
        const string actor = "engineer";
        Task<Project> Create(Guid org, string name) => repository.CreateNumberedProjectAsync(new(org, "P", 0, customer, name, null,
            new DateOnly(2026, 12, 29), 1, "admin", "C:/test/vault", "C:/test/release"), default);
        var own = await Create(company, "目标权限本人项目");
        var other = await Create(company, "目标权限同公司其他项目");
        var foreign = await Create(companies.First(item => item.Id != company).Id, "目标权限跨公司项目");
        await repository.SetMainProjectStaffingAsync(own.Id, new(actor, [], []), "admin", default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [company], "admin", default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor, nameof(UserRole.Engineer)));
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        string Url(Guid id) => $"/api/projects/{id}/short-term-goal";
        var input = new { content = "确定装配验收状态", dueDate = "2026-12-22", expectedRowVersion = 0 };
        string[] readOnly = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("overview"),
            ProjectCenterPermissions.Write, AuthorizationActions.BusinessNotifications];
        await repository.SetRolePermissionsAsync("Engineer", readOnly, default);
        (await client.GetAsync(Url(own.Id))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url(own.Id), input)).StatusCode);

        var previous = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(previous with
        {
            Templates = previous.Templates.Select(template => template.RoleCode == "Engineer"
                ? template with { Grants = [.. template.Grants, new("project.record.manage", ["MainManager"])] }
                : template).ToArray()
        }, previous.Revision, default);
        (await client.PutAsJsonAsync(Url(own.Id), input)).EnsureSuccessStatusCode();
        (await client.GetAsync(Url(other.Id))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url(other.Id), input)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(foreign.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url(foreign.Id), input)).StatusCode);

        await repository.SetRolePermissionsAsync("Engineer", readOnly, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url(own.Id), input)).StatusCode);
        (await client.GetAsync(Url(own.Id))).EnsureSuccessStatusCode();
    }
    [Theory]
    [InlineData("AssemblySupervisor")]
    [InlineData("AssemblyFitter")]
    [InlineData("ElectricalSupervisor")]
    [InlineData("AssemblyElectrician")]
    public async Task AssemblyRolesCanReadButCannotWriteDownloadOrReadHiddenTabs(string roleCode)
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = (await repository.ListProjectsAsync(default)).First();
        const string actor = "assembly-permission-test";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "装配权限测试", "unused", UserRole.ProductionViewer, true, RoleCode: roleCode), default);
        if (project.OrganizationId is Guid company)
            await repository.SetUserCompanyScopeAsync(actor, company, true, [company], "admin", default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor));
        var permissions = await repository.GetUserPermissionsAsync(actor, UserRole.ProductionViewer, default);
        Assert.Equal(8, permissions.Count(code => code.StartsWith("project.tab.")));
        Assert.DoesNotContain(ProjectCenterPermissions.Write, permissions);
        Assert.DoesNotContain(PermissionCodes.ProductionIssue, permissions);
        foreach (var suffix in new[] { "documents", "plan", "opl", "boms/Standard", "bom-headers/overview", "release-packages", "quality-upload-access" })
        {
            var response = await client.GetAsync($"/api/projects/{project.Id}/{suffix}");
            Assert.True(response.IsSuccessStatusCode, suffix + ": " + await response.Content.ReadAsStringAsync());
        }
        foreach (var suffix in new[] { "contact-information", "nameplate", "files", "folders", "budget", "audit", "overview-records", "boms/Standard/export", "export-metadata" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{project.Id}/{suffix}")).StatusCode);
        foreach (var suffix in new[] { "opl", "manager-notes", "todos", "plan/submit", "procurement-tracking/refresh", "release-preview-items/archive" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/projects/{project.Id}/{suffix}", new { })).StatusCode);
        foreach (var suffix in new[] { "plan", $"plan/tasks/{Guid.NewGuid()}/progress", "details" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{project.Id}/{suffix}", new { })).StatusCode);
        var document = Guid.NewGuid(); var version = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/documents/{document}/versions/{version}/file?download=false&preview=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/documents/{document}/versions/{version}/preview?download=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/release-packages/{Guid.NewGuid()}/department-acknowledgements", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/quality-inspections/{Guid.NewGuid()}/download")).StatusCode);
        // 在线预览走真实业务读取：不存在的文件返回404，而非被下载权限误拦截。
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/quality-inspections/{Guid.NewGuid()}/download?preview=true")).StatusCode);
    }

    [Fact]
    public async Task ContactEditCapabilityTracksProjectWriteScopeAndRevocation()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var root = await repository.CreateNumberedProjectAsync(new(company, "P", 2, Guid.Parse("c0046500-0000-0000-0000-000000000001"),
            "客户信息权限验证", null, new(2026, 12, 3), 1, "admin", "D:/test", "D:/release"), default);
        var child = await repository.CreateSubprojectAsync(new(root.Id, "子项目", null, 1), default);
        const string actor = "contact-permission-test";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "客户信息权限测试", "unused", UserRole.Engineer, true, CompanyId: company), default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor, nameof(UserRole.Engineer)));

        var scope = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProjectContactEdit, ProjectCenterPermissions.Tab("information") };
        await repository.SetRolePermissionsAsync("Engineer", scope, default);
        string Url(Guid id) => $"/api/projects/{id}/contact-information";
        var readOnly = await client.GetFromJsonAsync<ProjectContactInformationView>(Url(root.Id));
        Assert.False(readOnly!.CanEdit);
        var change = new SaveProjectContactInformationCommand("联系人", "", "", "", "", readOnly.Information.RowVersion);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url(root.Id), change)).StatusCode);

        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", ProjectCenterPermissions.Write);
        Assert.True((await client.GetFromJsonAsync<ProjectContactInformationView>(Url(root.Id)))!.CanEdit);
        var updated = await client.PutAsJsonAsync(Url(root.Id), change);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("联系人", (await updated.Content.ReadFromJsonAsync<ProjectContactInformationView>())!.Information.CustomerContact);

        var otherCompany = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.Id != company).Id;
        var foreign = await repository.CreateNumberedProjectAsync(new(otherCompany, "P", 2, Guid.Parse("c0046500-0000-0000-0000-000000000001"),
            "其他公司客户信息", null, new(2026, 12, 3), 1, "admin", "D:/test", "D:/release"), default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(foreign.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url(foreign.Id), change)).StatusCode);

        await repository.SetChildProjectManagerAsync(child.Id, actor, "admin", default);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(template => template.RoleCode == "Engineer"
                ? template with { Grants = template.Grants.Select(grant => grant.Permission == ProjectCenterPermissions.Write
                    ? grant with { Scopes = ["ChildManager"] } : grant).ToArray() }
                : template).ToArray()
        }, settings.Revision, default);
        Assert.False((await client.GetFromJsonAsync<ProjectContactInformationView>(Url(root.Id)))!.CanEdit);
        var childView = await client.GetFromJsonAsync<ProjectContactInformationView>(Url(child.Id));
        Assert.Equal(root.Id, childView!.Information.ProjectId);
        Assert.False(childView.CanEdit);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url(child.Id), change with
        {
            CustomerContact = "范围外修改", ExpectedRowVersion = childView.Information.RowVersion
        })).StatusCode);
        Assert.Equal("联系人", (await client.GetFromJsonAsync<ProjectContactInformationView>(Url(root.Id)))!.Information.CustomerContact);
    }

    [Fact]
    public async Task ReadOnlyBudgetDoesNotAdvertiseEditsRequiringProjectWrite()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var project = await repository.CreateNumberedProjectAsync(new(company, "P", 2, Guid.Parse("c0046500-0000-0000-0000-000000000001"),
            "预算权限验证", null, new(2026, 12, 3), 1, "admin", "D:/test", "D:/release"), default);
        const string actor = "budget-readonly-test";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), actor, "预算权限测试", "unused", UserRole.Engineer, true, CompanyId: project.OrganizationId), default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor, nameof(UserRole.Engineer)));
        var permissions = new[] { ProjectCenterPermissions.Tab("budget"), PermissionCodes.ProjectBudgetView, PermissionCodes.ProjectBudgetEdit,
            PermissionCodes.ProjectBudgetActualEdit, PermissionCodes.ProjectBudgetSettlementEdit, PermissionCodes.ProjectBudgetBonusRateEdit,
            PermissionCodes.ProjectMaterialBudgetAmountEdit, PermissionCodes.ProjectLaborBudgetAmountEdit,
            AuthorizationActions.FinancialBudgetRead, AuthorizationActions.FinancialActualRead, AuthorizationActions.FinancialBudgetMaintain,
            AuthorizationActions.LaborRatesManage };
        await repository.SetRolePermissionsAsync("Engineer", [], default);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", permissions);
        await Revoke(ProjectCenterPermissions.Write);

        var url = $"/api/projects/{project.Id}/budget";
        var response = await client.GetAsync(url);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var view = (await response.Content.ReadFromJsonAsync<ProjectBudgetView>())!;
        Assert.False(view.CanEdit);
        Assert.False(view.CanEditBudget);
        Assert.False(view.CanEditActual);
        Assert.False(view.CanEditSettlement);
        Assert.False(view.CanEditBonus);
        Assert.False(view.CanAddNote);
        Assert.True(view.CanViewSettlement);
        Assert.Equal(.005m, view.BonusRate);
        var settlement = new SaveProjectSettlementCommand([new("设备金额", "台", 1, 100)], view.RowVersion);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url + "/settlement", settlement)).StatusCode);
        var note = new AddProjectBudgetNoteCommand("Assessment", "预算评估补充", view.RowVersion);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url + "/notes", note)).StatusCode);
        var assessment = (await client.GetFromJsonAsync<BudgetAssessmentDirectory>(url + "/assessments"))!;
        Assert.False(assessment.CanEditLaborRates);
        Assert.False(Assert.Single(assessment.Sheets).CanAddNote);
        var rates = new SaveAssessmentLaborRatesCommand(new Dictionary<string, decimal?> { ["MechanicalDesign"] = 100 }, assessment.RatesRowVersion);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url + "/assessments/labor-rates", rates)).StatusCode);

        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", ProjectCenterPermissions.Write);
        view = (await client.GetFromJsonAsync<ProjectBudgetView>(url))!;
        Assert.True(view.CanEditBudget);
        Assert.True(view.CanEditActual);
        Assert.False(view.CanEditSettlement);
        Assert.True(view.CanEditBonus);
        Assert.True(view.CanAddNote);
        var settled = await client.PutAsJsonAsync(url + "/settlement", settlement);
        Assert.Equal(HttpStatusCode.Forbidden, settled.StatusCode);
        Assert.Contains("需要立项申请权限", await settled.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(url + "/notes", note with { ExpectedRowVersion = view.RowVersion })).StatusCode);
        assessment = (await client.GetFromJsonAsync<BudgetAssessmentDirectory>(url + "/assessments"))!;
        Assert.True(assessment.CanEditLaborRates);
        Assert.True(Assert.Single(assessment.Sheets).CanAddNote);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(url + "/assessments/labor-rates", rates)).StatusCode);

        await Revoke(PermissionCodes.ProjectBudgetExecutionEdit);
        view = (await client.GetFromJsonAsync<ProjectBudgetView>(url))!;
        Assert.False(view.CanEditBudget);
        Assert.False(view.CanEditMaterialBudgetAmount);
        Assert.False(view.CanEditLaborBudgetAmount);
        Assert.True(view.CanEditActual);
        Assert.True((await client.GetFromJsonAsync<BudgetAssessmentDirectory>(url + "/assessments"))!.CanEditLaborRates);
        var updatedBudget = new SaveProjectBudgetCommand(view.Rows.Select(row => row.Input.Category == "Standard"
            ? row.Input with { BudgetAmount = 200m } : row.Input).ToArray(), view.RowVersion);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url, updatedBudget)).StatusCode);
        Assert.Equal(view.RowVersion, (await client.GetFromJsonAsync<ProjectBudgetView>(url))!.RowVersion);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", PermissionCodes.ProjectBudgetExecutionEdit);
        using var updated = await client.PutAsJsonAsync(url, updatedBudget);
        Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync());
        Assert.Equal(200m, (await updated.Content.ReadFromJsonAsync<ProjectBudgetView>())!.Rows.Single(row => row.Input.Category == "Standard").Input.BudgetAmount);

        async Task Revoke(string code)
        {
            var settings = await repository.GetAuthorizationSettingsAsync(default);
            await repository.SaveAuthorizationSettingsAsync(settings with
            {
                Templates = settings.Templates.Select(role => role.RoleCode == nameof(UserRole.Engineer)
                    ? role with { Grants = role.Grants.Where(grant => grant.Permission != code).ToArray() }
                    : role).ToArray()
            }, settings.Revision, default);
        }
    }

    [Fact]
    public async Task SavingRoleCanDisableOneTabWithoutLegacyExpansionRestoringIt()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var response = await client.PutAsJsonAsync("/api/authorization-center", AuthorizationPolicy.UpdateRole(settings, "AssemblyFitter",
            [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("documents"), "document.view"]));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var permissions = await repository.GetRolePermissionDirectoryAsync(default);
        var role = permissions.Roles.Single(item => item.Role == "AssemblyFitter");
        Assert.Contains(ProjectCenterPermissions.Tab("documents"), role.Permissions);
        Assert.DoesNotContain(ProjectCenterPermissions.Tab("budget"), role.Permissions);
        Assert.DoesNotContain(ProjectCenterPermissions.Write, role.Permissions);
    }

    private static string Token(string actor, string role = "ProductionViewer") => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        "upton-pdm", "upton-pdm-clients", [new Claim(ClaimTypes.Name, actor), new Claim(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddMinutes(10),
        signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256)));
}
