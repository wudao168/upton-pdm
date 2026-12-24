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

public sealed class AuthorizationCenterApiTests
{
    private static void Login(HttpClient client, string name, string role = "Engineer")
    {
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }
    private static AuthorizationTemplate Template(string key, params string[] codes) => new(key, key, "", codes.Select(c => new AuthorizationGrant(c, ["company"])).ToArray());

    [Fact]
    public async Task ScopePreviewRejectsUnknownScopesStaleRevisionsAndUnauthorizedUsers()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var initial = await repository.GetAuthorizationSettingsAsync(default);
        var admin = initial.Templates.Single(t => t.RoleCode == nameof(UserRole.Administrator));
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var change = new AuthorizationScopeChange(admin.Key, PermissionCodes.ProjectView, [AuthorizationRoleProjectScope.AssignedProjects], initial.Revision);
        const string uri = "/api/authorization-center/scope-preview";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(uri, change)).StatusCode);
        Login(client, "engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(uri, change)).StatusCode);
        Login(client, "admin", nameof(UserRole.Administrator));
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(uri, change with { Revision = -1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(uri, change with { Scopes = ["unknown"] })).StatusCode);
        var response = await client.PostAsJsonAsync(uri, change);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<AuthorizationScopePreview>();
        Assert.Empty(preview!.Added);
        var ids = (await repository.ListProjectHeadersAsync(default)).Where(p => p.OrganizationId == company).Select(p => p.Id);
        Assert.All(preview.Removed, project => Assert.Contains(project.ProjectId, ids));
        Assert.Equal(initial.Revision, (await repository.GetAuthorizationSettingsAsync(default)).Revision);
    }

    [Fact]
    public async Task SavingAnotherRolePreservesDormantPermissionAndRejectsChangesToIt()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Login(client, "admin", "Administrator");
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var initial = await repository.GetAuthorizationSettingsAsync(default);
        var admin = initial.Templates.Single(role => role.RoleCode == nameof(UserRole.Administrator));
        var dormant = new AuthorizationGrant("project.customer-factory.manage", ["company"]);
        var stored = await repository.SaveAuthorizationSettingsAsync(initial with
        {
            Templates = [.. initial.Templates.Select(role => role.Key == admin.Key
                ? role with { Grants = [.. role.Grants, dormant] } : role),
                Template("dormant-permission-test-role", PermissionCodes.ProjectView)]
        }, initial.Revision, default);
        var editor = (await client.GetFromJsonAsync<JsonElement>("/api/authorization-center")).GetProperty("settings")
            .Deserialize<AuthorizationSettings>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.DoesNotContain(editor.Templates.Single(role => role.Key == admin.Key).Grants, grant => grant.Permission == dormant.Permission);

        AuthorizationSettings WithGrant(AuthorizationSettings state, string roleKey, AuthorizationGrant grant) =>
            state with { Templates = state.Templates.Select(role => role.Key == roleKey ? role with { Grants = [.. role.Grants, grant] } : role).ToArray() };
        var roleChange = editor with { Templates = editor.Templates.Select(role => role.Key == "dormant-permission-test-role"
            ? role with { Description = "修订角色说明" } : role).ToArray() };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/authorization-center",
            WithGrant(roleChange, admin.Key, dormant with { Scopes = [] }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/authorization-center",
            WithGrant(roleChange, "dormant-permission-test-role", dormant))).StatusCode);

        // An editor already open before the update can still save an unchanged legacy grant.
        var response = await client.PutAsJsonAsync("/api/authorization-center", WithGrant(roleChange, admin.Key, dormant));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var result = (await response.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        Assert.DoesNotContain(result.Templates.Single(role => role.Key == admin.Key).Grants, grant => grant.Permission == dormant.Permission);
        var persisted = await repository.GetAuthorizationSettingsAsync(default);
        Assert.Equal(stored.Revision + 1, persisted.Revision);
        Assert.Equal(dormant, Assert.Single(persisted.Templates.Single(role => role.Key == admin.Key).Grants, grant => grant.Permission == dormant.Permission));
        Assert.Equal("修订角色说明", persisted.Templates.Single(role => role.Key == "dormant-permission-test-role").Description);
    }

    [Fact]
    public async Task RetiringRiskPermissionsPreservesOtherGrantsAndAssignments()
    {
        await using var factory = new PdmApiFactory();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var legacy = settings with
        {
            ProjectRiskPermissionsRetired = false,
            Templates = [.. settings.Templates, Template("legacy-risk", "project.risk.manage", "project.risk.close-others", PermissionCodes.ProjectView)]
        };

        var migrated = AuthorizationMigration.RetireProjectRiskPermissions(legacy);

        Assert.True(migrated.ProjectRiskPermissionsRetired);
        Assert.Same(legacy.Assignments, migrated.Assignments);
        Assert.Equal(legacy.Templates.Take(settings.Templates.Count).SelectMany(role => role.Grants),
            migrated.Templates.Take(settings.Templates.Count).SelectMany(role => role.Grants));
        Assert.Equal(PermissionCodes.ProjectView, Assert.Single(migrated.Templates[^1].Grants).Permission);
        Assert.Same(migrated, AuthorizationMigration.RetireProjectRiskPermissions(migrated));
    }

    [Theory]
    [InlineData(AuthorizationRoleProjectScope.DirectProjects, true)]
    [InlineData(AuthorizationRoleProjectScope.AssignedProjects, false)]
    public async Task ProjectStaffingScopeRoundTripsAsProjectOnly(string scope, bool requiresRolePosition)
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var before = await repository.GetAuthorizationSettingsAsync(default);
        var role = before.Templates.Single(item => item.RoleCode == nameof(UserRole.Engineer));
        const string endpoint = "/api/authorization-center";
        var permission = ProjectCenterPermissions.Tab("budget");
        AuthorizationSettings Change(AuthorizationSettings settings, IReadOnlyList<string>? keys, string code, params string[] scopes) => settings with
        {
            Templates = settings.Templates.Select(item => item.Key != role.Key ? item : item with
            {
                ProjectPositionKeys = keys,
                Grants = [..item.Grants.Where(grant => grant.Permission != code), new(code, scopes.Length == 0 ? [scope] : scopes)],
            }).ToArray(),
        };
        Login(client, "admin", nameof(UserRole.Administrator));
        string[] keys = requiresRolePosition ? [AuthorizationRoleProjectScope.Designer] : [];
        if (requiresRolePosition)
        {
            using var missing = await client.PutAsJsonAsync(endpoint, Change(before, [], permission));
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        }
        else
        {
            using var mixed = await client.PutAsJsonAsync(endpoint, Change(before, [], permission, scope, "company"));
            Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
        }
        using var companyOperation = await client.PutAsJsonAsync(endpoint, Change(before, keys, PermissionCodes.RoleSettingsView));
        Assert.Equal(HttpStatusCode.BadRequest, companyOperation.StatusCode);
        using var save = await client.PutAsJsonAsync(endpoint, Change(before, keys, permission));
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
        var after = (await save.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        using var stale = await client.PutAsJsonAsync(endpoint, Change(before, keys, permission));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var oldClient = await client.PutAsJsonAsync(endpoint, Change(after, null, permission));
        Assert.True(oldClient.IsSuccessStatusCode, await oldClient.Content.ReadAsStringAsync());
        var saved = (await repository.GetAuthorizationSettingsAsync(default)).Templates.Single(item => item.Key == role.Key);
        Assert.Equal(keys, saved.ProjectPositionKeys);
        Assert.Equal([scope], saved.Grants.Single(item => item.Permission == permission).Scopes);
    }

    [Fact]
    public async Task CurrentCompanyGrantMustBeRevokedBeforeBroadeningWithoutChangingOtherCompanies()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var admin = (await repository.FindUserAsync("admin", default))!;
        var engineer = (await repository.FindUserAsync("engineer", default))!;
        var company = admin.CompanyId!.Value;
        var otherCompany = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.IsActive && item.Id != company).Id;
        var existing = await repository.GetAuthorizationSettingsAsync(default);
        var role = existing.Templates.Single(template => template.RoleCode == nameof(UserRole.Engineer));
        var otherPermission = ProjectCenterPermissions.Tab("files");
        AuthorizationSettings ChangeGrants(AuthorizationSettings settings, params AuthorizationGrant[] updates) => settings with
        {
            Templates = settings.Templates.Select(template => template.Key != role.Key ? template : template with
            {
                Grants = [..template.Grants.Where(grant => updates.All(update => update.Permission != grant.Permission)), ..updates]
            }).ToArray()
        };

        var companyGrant = new AuthorizationGrant(PermissionCodes.ProductionAssign, [AuthorizationActions.CompanyScope(company)]);
        var otherGrant = new AuthorizationGrant(otherPermission, [AuthorizationActions.CompanyScope(otherCompany)]);
        var before = await repository.SaveAuthorizationSettingsAsync(ChangeGrants(existing, companyGrant, otherGrant), existing.Revision, default);
        var shared = companyGrant with { Scopes = ["company"] };
        var desired = ChangeGrants(before, shared);
        const string endpoint = "/api/authorization-center";
        var engineerInOtherCompany = engineer with { CompanyId = otherCompany };
        Assert.True(AuthorizationPolicy.GlobalAllows(before, engineer, company, companyGrant.Permission));
        Assert.False(AuthorizationPolicy.GlobalAllows(before, engineerInOtherCompany, otherCompany, companyGrant.Permission));

        Login(client, engineer.Username);
        using var denied = await client.PutAsJsonAsync(endpoint, desired);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        Login(client, admin.Username, nameof(UserRole.Administrator));
        using var foreignChange = await client.PutAsJsonAsync(endpoint, ChangeGrants(before, shared, otherGrant with { Scopes = ["company"] }));
        Assert.Equal(HttpStatusCode.Forbidden, foreignChange.StatusCode);
        Assert.Equal(before.Revision, (await repository.GetAuthorizationSettingsAsync(default)).Revision);

        using var forbiddenExpansion = await client.PutAsJsonAsync(endpoint, desired);
        Assert.Equal(HttpStatusCode.BadRequest, forbiddenExpansion.StatusCode);
        Assert.Equal(before.Revision, (await repository.GetAuthorizationSettingsAsync(default)).Revision);

        using var revoke = await client.PutAsJsonAsync(endpoint, ChangeGrants(before, companyGrant with { Scopes = [] }));
        Assert.True(revoke.IsSuccessStatusCode, await revoke.Content.ReadAsStringAsync());
        var revoked = (await revoke.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        using var save = await client.PutAsJsonAsync(endpoint, ChangeGrants(revoked, shared));
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
        var after = (await save.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        Assert.Equal(before.Revision + 2, after.Revision);
        var grants = after.Templates.Single(template => template.Key == role.Key).Grants;
        Assert.Equal(shared.Scopes, grants.Single(grant => grant.Permission == shared.Permission).Scopes.ToArray());
        Assert.Equal(otherGrant.Scopes, grants.Single(grant => grant.Permission == otherGrant.Permission).Scopes.ToArray());
        Assert.True(AuthorizationPolicy.GlobalAllows(after, engineer, company, shared.Permission));
        Assert.True(AuthorizationPolicy.GlobalAllows(after, engineerInOtherCompany, otherCompany, shared.Permission));
        using var stale = await client.PutAsJsonAsync(endpoint, desired);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact]
    public async Task UserMembershipCleanupAllowsInactiveAccountsAndRequiresConfirmedDepartmentsForDeletion()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var admin = (await repository.FindUserAsync("admin", default))!;
        var company = admin.CompanyId!.Value;
        Login(client, admin.Username, nameof(UserRole.Administrator));
        var first = await repository.SaveOrganizationUnitAsync(new(null, company, null, "QA-CLEAR-A", "清理测试部",
            OrganizationUnitKind.BusinessDivision, true, 100), default);
        var second = await repository.SaveOrganizationUnitAsync(new(null, company, null, "QA-CLEAR-B", "清理测试二部",
            OrganizationUnitKind.BusinessDivision, true, 101), default);
        const string inactive = "qa-membership-inactive";
        const string manager = "qa-membership-manager";
        const string removable = "qa-membership-removable";
        const string history = "qa-membership-history";
        foreach (var name in new[] { inactive, manager, removable, history })
        {
            await repository.CreateUserAsync(new(Guid.NewGuid(), name, name, "unused", UserRole.Engineer, name != inactive, CompanyId: company), default);
            await repository.SetOrganizationMembershipsAsync(name, [first.Id], first.Id, default);
        }
        await repository.SetOrganizationUnitManagersAsync(first.Id, manager, [], default);
        await repository.AppendAuditAsync(new(Guid.NewGuid(), DateTimeOffset.UtcNow, history, "qa.inspect", "Project", "qa", "保留审计"), default);
        var access = await client.GetFromJsonAsync<ManagedAccountAccessDirectory>($"/api/users/management-access?companyId={company}");
        Assert.True(access!.Accounts.Single(row => row.Username == inactive).CanClearMemberships);
        Assert.False(access.Accounts.Single(row => row.Username == inactive).CanEditMemberships);

        var users = await client.GetFromJsonAsync<JsonElement>("/api/users?includeAccountOperations=true");
        JsonElement Row(string name) => users.EnumerateArray().Single(user => user.GetProperty("username").GetString() == name);
        Assert.False(Row(removable).GetProperty("canDelete").GetBoolean());
        Assert.True(Row(removable).GetProperty("canCheckDelete").GetBoolean());
        async Task<JsonElement> CheckDeletion(string name) => (await client.GetFromJsonAsync<JsonElement>(
            $"/api/users?includeAccountOperations=true&deletionUsername={name}"))[0];
        var checkedRemovable = await CheckDeletion(removable);
        Assert.True(checkedRemovable.GetProperty("canDelete").GetBoolean());
        Assert.Equal(first.Id, checkedRemovable.GetProperty("deleteMemberships")[0].GetProperty("unitId").GetGuid());
        Assert.Contains("主负责人", Row(manager).GetProperty("deleteReason").GetString());
        Assert.Contains(first.Name, Row(manager).GetProperty("deleteReason").GetString());
        Assert.Contains("审计", (await CheckDeletion(history)).GetProperty("deleteReason").GetString());

        Task<HttpResponseMessage> Clear(string name) => client.PutAsJsonAsync($"/api/organization-users/{name}/memberships",
            new { unitIds = Array.Empty<Guid>(), primaryUnitId = (Guid?)null });
        using var blockedClear = await Clear(manager);
        Assert.False(blockedClear.IsSuccessStatusCode);
        var problem = await blockedClear.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("主负责人", string.Join(" ", problem.EnumerateObject().Where(property => property.Value.ValueKind == JsonValueKind.String).Select(property => property.Value.GetString())));
        using var cleared = await Clear(inactive);
        Assert.True(cleared.IsSuccessStatusCode, await cleared.Content.ReadAsStringAsync());
        var after = await repository.GetOrganizationDirectoryAsync(default);
        Assert.DoesNotContain(after.Memberships, membership => membership.Username == inactive);
        Assert.False((await repository.FindUserAsync(inactive, default))!.IsActive);

        Assert.False((await client.DeleteAsync($"/api/users/{removable}")).IsSuccessStatusCode);
        await repository.SetOrganizationMembershipsAsync(removable, [first.Id, second.Id], first.Id, default);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/users/{removable}?detachUnitIds={first.Id}")).StatusCode);
        Assert.False((await client.DeleteAsync($"/api/users/{history}?detachUnitIds={first.Id}")).IsSuccessStatusCode);
        after = await repository.GetOrganizationDirectoryAsync(default);
        Assert.Equal(2, after.Memberships.Count(item => item.Username == removable));
        Assert.Contains(after.Memberships, membership => membership.Username == history);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/api/users/{removable}?detachUnitIds={first.Id}&detachUnitIds={second.Id}")).StatusCode);
        Assert.Null(await repository.FindUserAsync(removable, default));
        Assert.DoesNotContain((await repository.GetOrganizationDirectoryAsync(default)).Memberships, item => item.Username == removable);
    }

    [Fact]
    public async Task AccountActionsEnforceCompanyGrantAndReferencesAtTheEndpoint()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var admin = (await repository.FindUserAsync("admin", default))!;
        var company = admin.CompanyId!.Value;
        const string unused = "qa-account-unused";
        const string referenced = "qa-account-referenced";
        const string foreign = "qa-account-other-company";

        Login(client, admin.Username, nameof(UserRole.Administrator));
        var created = await client.PostAsJsonAsync("/api/users", new
        {
            username = unused, displayName = "未引用账号", password = "AccountTest123", role = nameof(UserRole.Engineer), isActive = true
        });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        await repository.CreateUserAsync(new(Guid.NewGuid(), referenced, "有授权账号", "unused", UserRole.Engineer, true, CompanyId: company), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), foreign, "其他公司账号", "unused", UserRole.Engineer, true, CompanyId: Guid.NewGuid()), default);
        var original = await repository.GetAuthorizationSettingsAsync(default);
        var template = original.Templates.First(item => item.IsActive && item.RoleCode == nameof(UserRole.Engineer));
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), referenced, template.Key, company, "company");
        await repository.SaveAuthorizationSettingsAsync(original with { Assignments = [..original.Assignments, assignment] }, original.Revision, default);

        var quickUsers = await client.GetFromJsonAsync<JsonElement>("/api/users?includeAccountOperations=true&checkDeleteReferences=false");
        var quickUnused = quickUsers.EnumerateArray().Single(user => user.GetProperty("username").GetString() == unused);
        Assert.True(quickUnused.GetProperty("canDeactivate").GetBoolean());
        Assert.False(quickUnused.GetProperty("canDelete").GetBoolean());

        var users = await client.GetFromJsonAsync<JsonElement>("/api/users?includeAccountOperations=true");
        JsonElement Row(string name) => users.EnumerateArray().Single(user => user.GetProperty("username").GetString() == name);
        Assert.True(Row(unused).GetProperty("canDelete").GetBoolean());
        Assert.True(Row(referenced).GetProperty("canDeactivate").GetBoolean());
        Assert.False(Row(referenced).GetProperty("canDelete").GetBoolean());
        Assert.Contains("授权", Row(referenced).GetProperty("deleteReason").GetString());
        Assert.False(Row(admin.Username).GetProperty("canDeactivate").GetBoolean());
        Assert.False((await client.DeleteAsync($"/api/users/{referenced}")).IsSuccessStatusCode);
        Assert.False((await client.DeleteAsync($"/api/users/{foreign}")).IsSuccessStatusCode);
        Assert.False((await client.PutAsync($"/api/users/{foreign}/deactivate", null)).IsSuccessStatusCode);
        Assert.False((await client.PutAsync($"/api/users/{admin.Username}/deactivate", null)).IsSuccessStatusCode);

        Login(client, "engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/users/{unused}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsync($"/api/users/{referenced}/deactivate", null)).StatusCode);

        Login(client, admin.Username, nameof(UserRole.Administrator));
        var before = (await repository.FindUserAsync(referenced, default))!;
        var stopped = await client.PutAsync($"/api/users/{referenced}/deactivate", null);
        Assert.True(stopped.IsSuccessStatusCode, await stopped.Content.ReadAsStringAsync());
        var after = (await repository.FindUserAsync(referenced, default))!;
        Assert.False(after.IsActive);
        Assert.True(after.TokenVersion > before.TokenVersion);
        Assert.Equal(before.EffectiveRoleCodes, after.EffectiveRoleCodes);
        Assert.Contains(assignment, (await repository.GetAuthorizationSettingsAsync(default)).Assignments);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/users/{unused}")).StatusCode);
        Assert.Null(await repository.FindUserAsync(unused, default));

        var current = await repository.GetAuthorizationSettingsAsync(default);
        var revoked = current with
        {
            Templates = current.Templates.Select(role => role with
            {
                Grants = role.Grants.Where(grant => grant.Permission is not (PermissionCodes.UserDeactivate or PermissionCodes.UserDelete)).ToArray()
            }).ToArray()
        };
        await repository.SaveAuthorizationSettingsAsync(revoked, current.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/users/{referenced}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsync($"/api/users/{referenced}/deactivate", null)).StatusCode);

        const string editTarget = "qa-account-edit-target";
        await repository.CreateUserAsync(new(Guid.NewGuid(), editTarget, "编辑停用校验", "unused", UserRole.Engineer, true, CompanyId: company), default);
        var legacyStop = await client.PutAsJsonAsync($"/api/users/{editTarget}", new
        {
            displayName = "编辑停用校验", role = nameof(UserRole.Engineer), isActive = false
        });
        Assert.Equal(HttpStatusCode.Forbidden, legacyStop.StatusCode);
        Assert.True((await repository.FindUserAsync(editTarget, default))!.IsActive);
    }

    [Fact]
    public async Task SavedConfigurationControlsEndpointsPreviewAndRevocationWithoutRelogin()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        var customer = Guid.Parse("c0046500-0000-0000-0000-000000000001");
        var a = await repo.CreateNumberedProjectAsync(new(company, "P", 2, customer, "授权测试项目", null, null, 1, "permission-admin", @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        var b = await repo.CreateNumberedProjectAsync(new(company, "P", 2, customer, "未授权项目", null, null, 1, "permission-admin", @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        await repo.CreateUserAsync(new(Guid.NewGuid(), "permission-admin", "权限管理员", "unused", UserRole.Engineer, true, RoleCode: "permission-admin", CompanyId: company), default);
        await repo.CreateUserAsync(new(Guid.NewGuid(), "permission-worker", "项目人员", "unused", UserRole.Engineer, true, RoleCode: "permission-worker", CompanyId: company), default);
        var existing = await repo.GetAuthorizationSettingsAsync(default);
        var manager = Template("manager", PermissionCodes.RoleSettingsView, PermissionCodes.RoleSettingsEdit, PermissionCodes.ProjectView, PermissionCodes.ProjectContentView) with { RoleCode = "permission-admin" };
        var viewer = Template("viewer", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, "project.tab.information.view", "project.templates.assign",
            "project.record.manage", PermissionCodes.DingTalkSelfBind) with { ProjectAssignable = true };
        var settings = await repo.SaveAuthorizationSettingsAsync(existing with { Templates = [manager, viewer], Assignments = [new(Guid.NewGuid(), "permission-worker", "viewer", company, "project", a.Id)] }, existing.Revision, default);
        Login(client, "permission-worker");
        var workerToken = client.DefaultRequestHeaders.Authorization;
        var visibleProject = await client.GetFromJsonAsync<Project>($"/api/projects/{a.Id}");
        Assert.Equal(a.Id, visibleProject!.Id);
        Assert.True(visibleProject.CanReadContent);
        Assert.Contains((await client.GetAsync($"/api/projects/{b.Id}")).StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/authorization-center")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/me/dingtalk-binding")).StatusCode);
        var retiredProjectAuthorization = $"/api/authorization-center/projects/{a.Id}";
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(retiredProjectAuthorization)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(retiredProjectAuthorization, new { settings.Revision, Assignments = Array.Empty<AuthorizationAssignment>() })).StatusCode);
        Assert.Equal(settings.Revision, (await repo.GetAuthorizationSettingsAsync(default)).Revision);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/projects/{a.Id}/nameplate")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{b.Id}/nameplate")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{a.Id}/plan")).StatusCode);
        var workbench = await client.GetFromJsonAsync<ProjectWorkbench>("/api/workbench?scope=company&summaryOnly=true");
        var authorizedProject = Assert.Single(workbench!.Projects);
        Assert.Equal(a.Id, authorizedProject.Project.Id);
        Assert.True(authorizedProject.CanMaintainRecord);
        Login(client, "permission-admin");
        Assert.True(await repo.HasUserPermissionAsync("permission-admin", UserRole.Engineer, PermissionCodes.RoleSettingsView, default));
        var centerResponse = await client.GetAsync("/api/authorization-center");
        Assert.True(centerResponse.IsSuccessStatusCode, await centerResponse.Content.ReadAsStringAsync());
        var center = await centerResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(center.GetProperty("permissions").EnumerateArray(), permission => permission.GetProperty("code").GetString() == "project.templates.assign");
        Assert.DoesNotContain(center.GetProperty("permissions").EnumerateArray(), permission => permission.GetProperty("code").GetString() is "project.risk.manage" or "project.risk.close-others");
        var current = center.GetProperty("settings").Deserialize<AuthorizationSettings>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Contains(current.Assignments, assignment => assignment.TemplateKey == viewer.Key && assignment.TargetId == a.Id);
        var preview = await client.GetFromJsonAsync<AuthorizationDecision[]>($"/api/authorization-center/preview?username=permission-worker&projectId={a.Id}");
        Assert.DoesNotContain(preview!, d => d.Permission == "project.templates.assign");
        Assert.True(preview!.Single(d => d.Permission == "project.record.manage").Allowed);
        Assert.False(preview!.Single(d => d.Permission == PermissionCodes.DingTalkSelfBind).Allowed);
        var savedResponse = await client.PutAsJsonAsync("/api/authorization-center", current with { Assignments = [] });
        Assert.True(savedResponse.IsSuccessStatusCode, await savedResponse.Content.ReadAsStringAsync());
        var retained = (await savedResponse.Content.ReadFromJsonAsync<AuthorizationSettings>())!.Templates.Single(template => template.Key == viewer.Key);
        Assert.True(retained.ProjectAssignable);
        Assert.Equal(["company"], retained.Grants.Single(grant => grant.Permission == "project.templates.assign").Scopes);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync("/api/authorization-center", current)).StatusCode);
        client.DefaultRequestHeaders.Authorization = workerToken;
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{a.Id}/nameplate")).StatusCode);
        Assert.Contains((await client.GetAsync($"/api/projects/{a.Id}")).StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.False((await client.PutAsJsonAsync("/api/project-permissions", new { rules = new { } })).IsSuccessStatusCode);
    }

    [Fact]
    public async Task ScopedAssignmentRejectsSystemActionsAndLegacyProjectAssignableDoesNotBlockRoleSave()
    {
        await using var factory = new PdmApiFactory(); using var client = factory.CreateClient();
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        await repo.CreateUserAsync(new(Guid.NewGuid(), "permission-owner", "权限负责人", "unused", UserRole.Administrator, true, CompanyId: company), default);
        var settings = await repo.GetAuthorizationSettingsAsync(default); Login(client, "permission-owner", "Administrator");
        var empty = settings with { Templates = settings.Templates.Select(t => t with { Grants = [] }).ToArray() };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/authorization-center", empty)).StatusCode);
        var legacy = Template("legacy-project-template", PermissionCodes.RoleSettingsEdit) with { ProjectAssignable = true };
        var withLegacy = settings with { Templates = [.. settings.Templates, legacy] };
        var response = await client.PutAsJsonAsync("/api/authorization-center", withLegacy);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var saved = (await response.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        Assert.True(saved.Templates.Single(template => template.Key == legacy.Key).ProjectAssignable);

        var customer = (await repo.ListCustomersAsync(false, default)).First();
        var project = await repo.CreateNumberedProjectAsync(new(company, "P", 2, customer.Id, "测试范围授权", null, null, 1, "permission-owner", @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        var invalid = saved with { Assignments = [.. saved.Assignments, new(Guid.NewGuid(), "permission-owner", legacy.Key, company, "project", project.Id)] };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/authorization-center", invalid)).StatusCode);
        Assert.Equal(saved.Revision, (await repo.GetAuthorizationSettingsAsync(default)).Revision);
    }

    [Fact]
    public async Task BudgetAssessmentFollowsExplicitAuthorizationWithoutProjectStaffing()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        const string username = "budget-admin";
        await repo.CreateUserAsync(new(Guid.NewGuid(), username, "预算管理员", "unused", UserRole.Administrator, true, CompanyId: company), default);
        var customer = (await repo.ListCustomersAsync(false, default)).First();
        var first = await repo.CreateNumberedProjectAsync(new(company, "P", 2, customer.Id, "可授权预算项目", null, null, 1, username, @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        var second = await repo.CreateNumberedProjectAsync(new(company, "P", 2, customer.Id, "范围外预算项目", null, null, 1, username, @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        Login(client, username, "Administrator");
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        var adminRole = Assert.Single(settings.Templates, role => role.RoleCode == "Administrator");
        Assert.DoesNotContain(adminRole.Grants, grant => grant.Permission == PermissionCodes.ProjectBudgetAssessmentEdit);
        var financeGrants = adminRole.Grants.Select(grant => grant.Permission is AuthorizationActions.FinancialBudgetRead or AuthorizationActions.FinancialBudgetMaintain
            ? grant with { Scopes = ["company"] } : grant).ToArray();
        settings = await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(role => role.Key == adminRole.Key ? role with { Grants = financeGrants } : role).ToArray()
        }, settings.Revision, default);

        var center = await client.GetFromJsonAsync<JsonElement>("/api/authorization-center");
        Assert.Contains(center.GetProperty("permissions").EnumerateArray(), permission =>
            permission.GetProperty("code").GetString() == PermissionCodes.ProjectBudgetAssessmentEdit);
        var path = $"/api/projects/{first.Id}/budget/assessments";
        var command = new SaveBudgetAssessmentCommand([new(Guid.NewGuid(), "外购设备", "Equipment", null,
            [new(Guid.NewGuid(), "测试设备", Quantity: 1, UnitPrice: 25)])], 0);
        Assert.False((await client.GetFromJsonAsync<BudgetAssessmentDirectory>(path))!.Sheets.Single().CanEdit);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, command)).StatusCode);

        var scopedRole = Template("budget-assessment-scope", PermissionCodes.ProjectBudgetAssessmentEdit) with { ProjectAssignable = true };
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), username, scopedRole.Key, company, "project", first.Id);
        var grantedResponse = await client.PutAsJsonAsync("/api/authorization-center", settings with
        {
            Templates = [.. settings.Templates, scopedRole],
            Assignments = [assignment]
        });
        Assert.True(grantedResponse.IsSuccessStatusCode, await grantedResponse.Content.ReadAsStringAsync());
        var granted = (await grantedResponse.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        var preview = (await client.GetFromJsonAsync<AuthorizationDecision[]>($"/api/authorization-center/preview?username={username}&projectId={first.Id}"))!;
        Assert.True(preview.Single(decision => decision.Permission == PermissionCodes.ProjectBudgetAssessmentEdit).Allowed);
        Assert.True((await client.GetFromJsonAsync<BudgetAssessmentDirectory>(path))!.Sheets.Single().CanEdit);
        var saved = await client.PutAsJsonAsync(path, command);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        Assert.Equal(25m, (await saved.Content.ReadFromJsonAsync<BudgetAssessmentDirectory>())!.Sheets.Single().Total);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{second.Id}/budget/assessments", command)).StatusCode);

        var revoked = await client.PutAsJsonAsync("/api/authorization-center", granted with { Assignments = [] });
        Assert.True(revoked.IsSuccessStatusCode, await revoked.Content.ReadAsStringAsync());
        Assert.False((await client.GetFromJsonAsync<BudgetAssessmentDirectory>(path))!.Sheets.Single().CanEdit);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, command with { ExpectedRowVersion = 1 })).StatusCode);
    }

    [Fact]
    public async Task PurchaseCorrectionUsesIndependentProjectGrantAndPreservesOriginalAssessment()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var store = factory.Services.GetRequiredService<IProjectBudgetRepository>();
        var companies = (await repo.GetOrganizationDirectoryAsync(default)).Organizations.Where(company => company.IsActive).ToArray();
        var company = companies[0].Id;
        const string purchaser = "purchase-price-reviewer";
        const string permission = PermissionCodes.ProjectBudgetPurchaseCorrectionEdit;
        await repo.CreateUserAsync(new(Guid.NewGuid(), purchaser, "采购纠偏测试", "unused", UserRole.Administrator, true, CompanyId: company), default);
        var customer = (await repo.ListCustomersAsync(false, default)).First();
        Task<Project> Create(Guid org, string name) => repo.CreateNumberedProjectAsync(new(org, "P", 2, customer.Id, name, null, null, 1,
            purchaser, @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        var project = await Create(company, "采购纠偏评估项目");
        var other = await Create(company, "项目权限外");
        var foreign = await Create(companies[1].Id, "公司权限外");
        var line = new BudgetAssessmentItem(Guid.NewGuid(), "机构", Quantity: 10, UnitPrice: 100m);
        var group = new BudgetAssessmentGroup(Guid.NewGuid(), "标准件", "Standard", null, [line]);
        var laborLine = new BudgetAssessmentItem(Guid.NewGuid(), "设计", Quantity: 1, UnitPrice: 50m, LaborCategory: "MechanicalDesign");
        var labor = new BudgetAssessmentGroup(Guid.NewGuid(), "设计工时", "Labor", null, [laborLine]);
        await store.SaveAsync(new(project.Id, [], AssessmentGroups: [group, labor]), 0, default);
        Login(client, purchaser, "Administrator");
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.BudgetPurchaseCorrectionDefaultsApplied);
        Assert.Contains(settings.Templates.Single(role => role.RoleCode == "Administrator").Grants, grant => grant.Permission == permission);
        Assert.DoesNotContain(settings.Templates.Where(role => role.RoleCode != "Administrator").SelectMany(role => role.Grants), grant => grant.Permission == permission);

        var correctionRole = Template("purchase-price-scope", permission) with { ProjectAssignable = true };
        var designRole = Template("purchase-design-scope", PermissionCodes.ProjectBudgetAssessmentEdit) with { ProjectAssignable = true };
        var correctionAssignment = new AuthorizationAssignment(Guid.NewGuid(), purchaser, correctionRole.Key, company, "project", project.Id);
        var designAssignment = correctionAssignment with { Id = Guid.NewGuid(), TemplateKey = designRole.Key };
        var templates = settings.Templates.Select(role => role.RoleCode != "Administrator" ? role : role with {
            Grants = role.Grants.Where(grant => grant.Permission != permission).Select(grant => grant.Permission is AuthorizationActions.FinancialBudgetRead or AuthorizationActions.FinancialBudgetMaintain
                ? grant with { Scopes = ["company"] } : grant).ToArray()
        }).ToArray();
        settings = await repo.SaveAuthorizationSettingsAsync(settings with { Templates = [..templates, correctionRole, designRole], Assignments = [designAssignment] }, settings.Revision, default);
        var path = $"/api/projects/{project.Id}/budget/assessments";
        var input = new SaveBudgetAssessmentCommand(null, 1, [new(group.Id, line.Id, 85m)]);
        var view = (await client.GetFromJsonAsync<BudgetAssessmentDirectory>(path))!;
        Assert.True(view.Sheets.Single().CanEdit);
        Assert.False(view.Sheets.Single().CanCorrectPurchasePrices);
        Assert.Equal(1000m, view.Amounts["Standard"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, input)).StatusCode);
        var forgedGroup = group with { Items = [line with { PurchaseCorrection = new(1m, null, "伪造", DateTimeOffset.UtcNow) }] };
        Assert.True((await client.PutAsJsonAsync(path, new SaveBudgetAssessmentCommand([forgedGroup, labor], 1))).IsSuccessStatusCode);
        Assert.Null((await store.FindAsync(project.Id, default))!.AssessmentGroups![0].Items[0].PurchaseCorrection);

        settings = await repo.SaveAuthorizationSettingsAsync(settings with { Assignments = [correctionAssignment] }, settings.Revision, default);
        view = (await client.GetFromJsonAsync<BudgetAssessmentDirectory>(path))!;
        Assert.False(view.Sheets.Single().CanEdit);
        Assert.True(view.Sheets.Single().CanCorrectPurchasePrices);
        input = input with { ExpectedRowVersion = 2 };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, input with { Groups = [group] })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{other.Id}/budget/assessments", input)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{foreign.Id}/budget/assessments", input)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, input with { PurchaseCorrections = [new(labor.Id, laborLine.Id, 1m)] })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, input with { PurchaseCorrections = [new(group.Id, line.Id, 1.001m)] })).StatusCode);
        var changed = await client.PutAsJsonAsync(path, input);
        Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());
        view = (await changed.Content.ReadFromJsonAsync<BudgetAssessmentDirectory>())!;
        Assert.Equal(850m, view.Amounts["Standard"]);
        Assert.Equal(50m, view.Amounts["MechanicalDesign"]);
        var savedLine = view.Sheets.Single().Groups[0].Items[0];
        Assert.Equal(100m, savedLine.UnitPrice);
        Assert.Equal(85m, savedLine.PurchaseCorrection!.UnitPrice);
        Assert.Equal(purchaser, savedLine.PurchaseCorrection.UpdatedBy);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, input)).StatusCode);
        var zero = await client.PutAsJsonAsync(path, new SaveBudgetAssessmentCommand(null, 3, [new(group.Id, line.Id, 0m)]));
        Assert.Equal(0m, (await zero.Content.ReadFromJsonAsync<BudgetAssessmentDirectory>())!.Amounts["Standard"]);
        var clear = new SaveBudgetAssessmentCommand(null, 4, [new(group.Id, line.Id, null)]);
        view = (await (await client.PutAsJsonAsync(path, clear)).Content.ReadFromJsonAsync<BudgetAssessmentDirectory>())!;
        Assert.Equal(1000m, view.Amounts["Standard"]);
        Assert.Equal(0m, view.Sheets.Single().Groups[0].Items[0].PurchaseCorrection!.PreviousUnitPrice);
        Assert.Null(view.Sheets.Single().Groups[0].Items[0].PurchaseCorrection!.UnitPrice);
        var unchanged = await client.PutAsJsonAsync(path, clear with { ExpectedRowVersion = 5 });
        Assert.Equal(5, (await unchanged.Content.ReadFromJsonAsync<BudgetAssessmentDirectory>())!.Sheets.Single().RowVersion);

        await repo.SaveAuthorizationSettingsAsync(settings with { Assignments = [] }, settings.Revision, default);
        Assert.False((await client.GetFromJsonAsync<BudgetAssessmentDirectory>(path))!.Sheets.Single().CanCorrectPurchasePrices);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, clear with { ExpectedRowVersion = 5 })).StatusCode);
    }

    [Fact]
    public async Task ExpenseBonusAndStockEndpointsHonorProjectAndCompanyGrants()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.Where(company => company.IsActive).ToArray();
        var company = companies[0].Id;
        var otherCompany = companies[1];
        const string owner = "module-permission-admin";
        const string worker = "module-permission-worker";
        await repository.CreateUserAsync(new(Guid.NewGuid(), owner, "权限维护测试", "unused", UserRole.Administrator, true, CompanyId: company), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), worker, "项目授权测试", "unused", UserRole.ProductionViewer, true, CompanyId: company), default);
        var customer = (await repository.ListCustomersAsync(false, default)).First();
        Task<Project> CreateProject(Guid companyId, string name) => repository.CreateNumberedProjectAsync(new(companyId, "P", 2,
            customer.Id, name, null, null, 1, owner, @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        var project = await CreateProject(company, "已授权项目");
        var second = await CreateProject(company, "本公司范围外项目");
        var foreign = await CreateProject(otherCompany.Id, "其他公司项目");
        var expenses = $"/api/projects/{project.Id}/expense-requests";
        var bonus = $"/api/projects/{project.Id}/bonus";
        const string stock = "/api/stocked-materials/";
        var draft = new SaveExpenseRequest("SitePurchase", "Procurement", null, "权限测试", [], 0, false);

        Login(client, worker, "ProductionViewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(expenses)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(bonus)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(stock)).StatusCode);

        Login(client, owner, "Administrator");
        var original = await repository.GetAuthorizationSettingsAsync(default);
        var projectRole = Template("module-project-scope", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            ProjectCenterPermissions.Tab("budget"), ProjectCenterPermissions.Write, PermissionCodes.ProjectExpenseView,
            PermissionCodes.ProjectExpenseSubmit, PermissionCodes.ProjectBonusView, PermissionCodes.ProjectBonusManage) with { ProjectAssignable = true };
        var companyRole = Template("module-company-scope", PermissionCodes.StandardLibraryView, PermissionCodes.StockView, PermissionCodes.StockSettingsManage);
        var response = await client.PutAsJsonAsync("/api/authorization-center", original with
        {
            Templates = [.. original.Templates, projectRole, companyRole],
            Assignments = [new(Guid.NewGuid(), worker, projectRole.Key, company, "project", project.Id), new(Guid.NewGuid(), worker, companyRole.Key, company, "company")]
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var granted = (await response.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        Login(client, worker, "ProductionViewer");
        Assert.True((await client.GetFromJsonAsync<ExpenseDirectory>(expenses))!.CanCreate);
        var savedDraft = await client.PutAsJsonAsync($"{expenses}/{Guid.NewGuid()}", draft);
        Assert.True(savedDraft.IsSuccessStatusCode, await savedDraft.Content.ReadAsStringAsync());
        Assert.True((await client.GetFromJsonAsync<ProjectBonusView>(bonus))!.CanCreate);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{bonus}/history")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(stock + "settings")).StatusCode);
        foreach (var denied in new[] { second, foreign })
        {
            Assert.False((await client.GetAsync($"/api/projects/{denied.Id}/bonus")).IsSuccessStatusCode);
            Assert.False((await client.PutAsJsonAsync($"/api/projects/{denied.Id}/expense-requests/{Guid.NewGuid()}", draft)).IsSuccessStatusCode);
        }
        using var foreignStockRequest = new HttpRequestMessage(HttpMethod.Get, stock + "settings");
        foreignStockRequest.Headers.Add("X-Company-Id", otherCompany.Id.ToString());
        Assert.False((await client.SendAsync(foreignStockRequest)).IsSuccessStatusCode);

        Login(client, owner, "Administrator");
        var revoked = await client.PutAsJsonAsync("/api/authorization-center", granted with { Assignments = [] });
        Assert.True(revoked.IsSuccessStatusCode, await revoked.Content.ReadAsStringAsync());
        Login(client, worker, "ProductionViewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{expenses}/{Guid.NewGuid()}", draft)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(bonus)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(stock + "settings")).StatusCode);
    }

    [Fact]
    public async Task RoleCreatedInCenterCanBeAssignedRenamedAndDeletedAfterUnassignment()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        await repo.CreateUserAsync(new(Guid.NewGuid(), "role-owner", "角色维护人", "unused", UserRole.Administrator, true, CompanyId: company), default);
        Login(client, "role-owner", "Administrator");

        var original = await repo.GetAuthorizationSettingsAsync(default);
        Assert.All(original.Templates.Where(role => role.AutomaticRelationship is null), role => Assert.NotNull(role.RoleCode));
        var custom = Template("drawing-reader", PermissionCodes.RoleSettingsView) with { Name = "图档查阅员" };
        var optedOut = Template("opted-out") with { Grants = [new(PermissionCodes.DingTalkSelfBind, [])], ProjectAssignable = true };
        async Task<AuthorizationSettings> Save(AuthorizationSettings settings)
        {
            using var response = await client.PutAsJsonAsync("/api/authorization-center", settings);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        }

        var saved = await Save(original with { Templates = [.. original.Templates, custom, optedOut] });
        var created = Assert.Single(saved.Templates, role => role.Key == custom.Key);
        Assert.Contains(created.Grants, grant => grant.Permission == PermissionCodes.DingTalkSelfBind && grant.Scopes.Contains("company"));
        Assert.Empty(Assert.Single(saved.Templates, role => role.Key == optedOut.Key).Grants);
        var code = created.RoleCode;
        Assert.NotNull(code);
        var directory = await client.GetFromJsonAsync<JsonElement>("/api/role-permissions");
        Assert.Contains(directory.GetProperty("roles").EnumerateArray(), role =>
            role.GetProperty("role").GetString() == code && role.GetProperty("name").GetString() == custom.Name);

        var assigned = await client.PostAsJsonAsync("/api/users", new
        {
            username = "new-role-reader", displayName = "查阅测试", password = "test1234",
            companyId = company, role = code, roles = new[] { code }
        });
        Assert.True(assigned.IsSuccessStatusCode, await assigned.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = null;
        using var firstLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            username = "new-role-reader", password = "test1234"
        });
        Assert.True(firstLogin.IsSuccessStatusCode, await firstLogin.Content.ReadAsStringAsync());
        var session = await firstLogin.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new("Bearer", session.GetProperty("accessToken").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/authorization-center")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/authorization-center", saved)).StatusCode);
        Login(client, "role-owner", "Administrator");

        var renamed = await Save(saved with { Templates = saved.Templates.Select(role => role.Key == custom.Key ? role with { Name = "工程资料查阅" } : role).ToArray() });
        Assert.Equal("工程资料查阅", (await repo.GetRolePermissionDirectoryAsync(default)).Roles.Single(role => role.Role == code).Name);
        var removed = renamed with { Templates = renamed.Templates.Where(role => role.Key != custom.Key).ToArray() };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync("/api/authorization-center", removed)).StatusCode);
        var unassigned = await client.PutAsJsonAsync("/api/users/new-role-reader", new
        {
            displayName = "查阅测试", companyId = company, role = "ProductionViewer", roles = new[] { "ProductionViewer" }
        });
        Assert.True(unassigned.IsSuccessStatusCode, await unassigned.Content.ReadAsStringAsync());
        await Save(removed);
        Assert.DoesNotContain((await repo.GetRolePermissionDirectoryAsync(default)).Roles, role => role.Role == code);
    }

    [Fact]
    public async Task AdministratorCanRemoveLegacyBudgetRoleAndAssignBudgetPermissionsInOneSave()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var original = await repository.GetAuthorizationSettingsAsync(default);
        var legacy = new AuthorizationTemplate("project-application-budget-division-manager", "立项预算 · 事业部负责人", "",
            [new(PermissionCodes.ProjectApplicationBudgetView, [AuthorizationActions.CompanyDivisionManager]),
                new(PermissionCodes.ProjectApplicationBudgetEdit, [AuthorizationActions.CompanyDivisionManager])])
        {
            AutomaticRelationship = AuthorizationActions.CompanyDivisionManager
        };
        var protectedRole = legacy with { Key = "other-automatic", Name = "其他自动关系" };
        var saved = await repository.SaveAuthorizationSettingsAsync(original with
        {
            Templates = [.. original.Templates, legacy, protectedRole]
        }, original.Revision, default);
        var planning = Assert.Single(saved.Templates, role => role.RoleCode == nameof(UserRole.PlanningManager));
        var grant = legacy.Grants.Select(current => current with { Scopes = ["company"] });
        var next = saved with
        {
            Templates = saved.Templates.Where(role => role.Key != legacy.Key).Select(role => role.Key == planning.Key
                ? role with { Grants = [.. role.Grants, .. grant] }
                : role).ToArray()
        };

        Login(client, "engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/authorization-center", next)).StatusCode);
        Login(client, "admin", nameof(UserRole.Administrator));
        var response = await client.GetFromJsonAsync<JsonElement>("/api/authorization-center");
        var removable = response.GetProperty("removableLegacyRoleKeys").EnumerateArray().Select(key => key.GetString()).ToArray();
        Assert.Contains(legacy.Key, removable);
        Assert.DoesNotContain(protectedRole.Key, removable);
        var invalid = await client.PutAsJsonAsync("/api/authorization-center", next with
        {
            Templates = next.Templates.Where(role => role.Key != protectedRole.Key).ToArray()
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var committed = await client.PutAsJsonAsync("/api/authorization-center", next);
        Assert.True(committed.IsSuccessStatusCode, await committed.Content.ReadAsStringAsync());
        var actual = await repository.GetAuthorizationSettingsAsync(default);
        Assert.Equal(saved.Revision + 1, actual.Revision);
        Assert.DoesNotContain(actual.Templates, role => role.Key == legacy.Key);
        Assert.Contains(actual.Templates, role => role.Key == protectedRole.Key && role.AutomaticRelationship == protectedRole.AutomaticRelationship);
        Assert.Same(actual, AuthorizationMigration.EnableProjectApplicationBudgetDefaults(actual));
        var admin = (await repository.FindUserAsync("admin", default))!;
        var company = admin.CompanyId!.Value;
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var planner = new UserAccount(Guid.NewGuid(), "planner-budget", "计划预算测试", "unused", UserRole.PlanningManager, true, CompanyId: company);
        Assert.True(AuthorizationPolicy.ProjectApplicationBudget(actual, planner, company, directory).Edit);
        Assert.True(AuthorizationPolicy.ProjectApplicationBudget(actual, admin, company, directory).Edit);
    }

    [Fact]
    public async Task RoleCategoriesUseEditableDefaultsAndSurviveLegacyPermissionSaves()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        const string path = "/api/authorization-center";
        Login(client, "admin", nameof(UserRole.Administrator));
        var original = await repository.GetAuthorizationSettingsAsync(default);
        var response = await client.GetFromJsonAsync<JsonElement>(path);
        var loaded = response.GetProperty("settings").Deserialize<AuthorizationSettings>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(new[] { "管理", "营销", "财务", "事业部", "生产", "采购", "质量" }, loaded.RoleCategories!.Select(item => item.Name));
        Assert.Null((await repository.GetAuthorizationSettingsAsync(default)).RoleCategories);
        var planner = loaded.Templates.Single(role => role.RoleCode == nameof(UserRole.PlanningManager));
        var custom = new AuthorizationRoleCategory("custom-planning", " 计划管理 ");
        var changed = loaded with
        {
            RoleCategories = [custom],
            Templates = loaded.Templates.Select(role => role.Key == planner.Key ? role with { CategoryId = custom.Id } : role).ToArray()
        };

        var duplicate = await client.PutAsJsonAsync(path, changed with { RoleCategories = [custom, new("duplicate", "计划管理")] });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        var dangling = await client.PutAsJsonAsync(path, changed with { RoleCategories = [] });
        Assert.Equal(HttpStatusCode.BadRequest, dangling.StatusCode);
        Assert.Equal(original.Revision, (await repository.GetAuthorizationSettingsAsync(default)).Revision);
        var committed = await client.PutAsJsonAsync(path, changed);
        Assert.True(committed.IsSuccessStatusCode, await committed.Content.ReadAsStringAsync());
        var saved = (await committed.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        Assert.Equal(custom with { Name = "计划管理" }, Assert.Single(saved.RoleCategories!));

        var legacy = saved with { RoleCategories = null, Templates = saved.Templates.Select(role => role with { CategoryId = null }).ToArray() };
        var legacyResponse = await client.PutAsJsonAsync(path, legacy);
        Assert.True(legacyResponse.IsSuccessStatusCode, await legacyResponse.Content.ReadAsStringAsync());
        var preserved = (await legacyResponse.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        Assert.Equal(saved.RoleCategories, preserved.RoleCategories);
        Assert.Equal(custom.Id, preserved.Templates.Single(role => role.Key == planner.Key).CategoryId);

        var cleared = await client.PutAsJsonAsync(path, preserved with { RoleCategories = [], Templates = legacy.Templates });
        Assert.True(cleared.IsSuccessStatusCode, await cleared.Content.ReadAsStringAsync());
        var refreshed = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(0, refreshed.GetProperty("settings").GetProperty("roleCategories").GetArrayLength());
        var actual = await repository.GetAuthorizationSettingsAsync(default);
        Assert.Equal(original.Assignments, actual.Assignments);
        Assert.Equal(original.Templates.Select(role => role.Key), actual.Templates.Select(role => role.Key));
    }
}
