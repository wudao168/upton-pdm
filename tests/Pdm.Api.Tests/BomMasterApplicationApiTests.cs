using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class BomMasterApplicationApiTests
{
    [Fact]
    public async Task PermissionCenterPreviewsMovingFromCompanyToLeadOnlyForMasterApplications()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        HistoricalProjectImportApiTests.Authenticate(client, "admin", UserRole.Administrator);
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        var engineer = settings.Templates.Single(t => t.RoleCode == nameof(UserRole.Engineer));
        Assert.DoesNotContain(engineer.Grants, g => g.Permission == PermissionCodes.BomMasterApply);
        var updated = engineer with { Grants = [..engineer.Grants, new(PermissionCodes.BomMasterApply, ["company"])] };
        settings = await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.Key == updated.Key ? updated : t).ToArray()
        }, settings.Revision, default);
        var paths = await repo.GetSystemSettingsAsync(default);
        var root = await repo.CreateNumberedProjectAsync(new(
            company, "P", 2, Guid.Parse("c0046500-0000-0000-0000-000000000001"), "授权范围预览", null,
            new DateOnly(2026, 12, 28), 1, "admin", paths.VaultRoot, paths.ReleaseRoot, "0301"), default);
        var child = Assert.Single(await repo.CreateSubprojectsAsync(new(root.Id, [new("测试", null, 1)]), "admin", default));
        const string uri = "/api/authorization-center/scope-preview";
        var request = new AuthorizationScopeChange(engineer.Key, PermissionCodes.BomMasterApply,
            [ProjectPermissionPositions.MainDesigner], settings.Revision);
        async Task<AuthorizationScopePreview> Preview()
        {
            using var response = await client.PostAsJsonAsync(uri, request);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<AuthorizationScopePreview>())!;
        }
        var before = await Preview();
        Assert.Contains(before.Removed, p => p.ProjectId == root.Id);
        Assert.Contains(before.Removed, p => p.ProjectId == child.Id);
        await repo.SetMainProjectStaffingAsync(root.Id, new("admin", [], ["engineer"]), "admin", default);
        var after = await Preview();
        Assert.DoesNotContain(after.Removed, p => p.ProjectId == root.Id || p.ProjectId == child.Id);
        using var other = await client.PostAsJsonAsync(uri, request with { Permission = PermissionCodes.BomEdit });
        Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        using var mixed = await client.PostAsJsonAsync(uri, request with { Scopes = ["company", ProjectPermissionPositions.MainDesigner] });
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
        Assert.Equal(settings.Revision, (await repo.GetAuthorizationSettingsAsync(default)).Revision);
    }

    [Fact]
    public async Task PermissionCenterCanRevokeAndRestoreOnlyTheLeadAssignmentScope()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        HistoricalProjectImportApiTests.Authenticate(client, "admin", UserRole.Administrator);
        const string endpoint = "/api/authorization-center";
        const string code = PermissionCodes.BomMasterApply;
        var editor = await client.GetFromJsonAsync<JsonElement>(endpoint);
        var entry = Assert.Single(editor.GetProperty("permissions").EnumerateArray(), item => item.GetProperty("code").GetString() == code);
        Assert.Equal("申请一级 BOM 料号", entry.GetProperty("name").GetString());
        var settings = editor.GetProperty("settings").Deserialize<AuthorizationSettings>(JsonSerializerOptions.Web)!;
        var engineer = settings.Templates.Single(t => t.RoleCode == nameof(UserRole.Engineer));
        Assert.DoesNotContain(engineer.Grants, g => g.Permission == code);
        var administrator = Assert.Single(settings.Templates, t => t.Grants.Any(g => g.Permission == code));
        Assert.Equal(nameof(UserRole.Administrator), administrator.RoleCode);
        var withLead = engineer with { Grants = [..engineer.Grants, new(code, [ProjectPermissionPositions.MainDesigner])] };
        async Task Save(AuthorizationTemplate changed)
        {
            using var response = await client.PutAsJsonAsync(endpoint, settings with
            {
                Templates = settings.Templates.Select(t => t.Key == changed.Key ? changed : t).ToArray()
            });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            settings = (await response.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        }
        await Save(withLead);
        var added = settings.Templates.Single(t => t.Key == engineer.Key).Grants.Single(g => g.Permission == code);
        Assert.Equal(ProjectPermissionPositions.MainDesigner, Assert.Single(added.Scopes));
        await Save(engineer);
        Assert.DoesNotContain(settings.Templates.Single(t => t.Key == engineer.Key).Grants, g => g.Permission == code);
        await Save(withLead);
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var saved = (await repo.GetAuthorizationSettingsAsync(default)).Templates.Single(t => t.Key == engineer.Key);
        Assert.Equal(ProjectPermissionPositions.MainDesigner, Assert.Single(saved.Grants.Single(g => g.Permission == code).Scopes));
    }

    [Fact]
    public async Task LeadCanApplyWithoutBomEditButCannotApplyAfterReassignment()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var paths = await repo.GetSystemSettingsAsync(default);
        var root = await repo.CreateNumberedProjectAsync(new(
            Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "主设范围核对", null,
            new DateOnly(2026, 12, 28), 1, "admin", paths.VaultRoot, paths.ReleaseRoot, "0301"), default);
        var child = Assert.Single(await repo.CreateSubprojectsAsync(new(root.Id,
            [new("输送", null, 1)]), "admin", default));
        const string actor = "engineer";
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.RoleCode == "Engineer"
                ? t with { Grants = [..t.Grants.Where(g => g.Permission != PermissionCodes.BomEdit),
                    new(PermissionCodes.BomMasterApply, [ProjectPermissionPositions.MainDesigner])] } : t).ToArray()
        }, settings.Revision, default);
        HistoricalProjectImportApiTests.Authenticate(client, actor, UserRole.Engineer);
        await repo.SetChildProjectDesignersAsync(child.Id, [actor], "admin", default);
        Task<HttpResponseMessage> Apply() => client.PostAsJsonAsync($"/api/projects/{child.Id}/bom-headers/apply-master", new { includeChildren = true });
        using var designer = await Apply();
        Assert.Equal(HttpStatusCode.Forbidden, designer.StatusCode);
        await repo.SetMainProjectStaffingAsync(root.Id, new("admin", [], [actor]), "admin", default);
        Assert.False(await AuthorizationPolicy.CanAsync(repo, child.Id, actor, PermissionCodes.BomEdit, default));
        using var lead = await Apply();
        Assert.True(lead.IsSuccessStatusCode, await lead.Content.ReadAsStringAsync());
        var applied = Assert.Single((await lead.Content.ReadFromJsonAsync<BomMasterApplicationResult>())!.Items);
        Assert.Equal(child.Id, applied.ProjectId);
        Assert.Equal("Queued", applied.Status);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(root.Id, default));
        await repo.SetMainProjectStaffingAsync(root.Id, new("admin", [], ["admin"]), "admin", default);
        using var formerLead = await Apply();
        Assert.Equal(HttpStatusCode.Forbidden, formerLead.StatusCode);
    }

    [Fact]
    public async Task SingleAndBatchUseOnlyTheAuthorizedProjectHeadersEvenWithoutBomLines()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var materials = scope.ServiceProvider.GetRequiredService<IMaterialRepository>();
        var paths = await repo.GetSystemSettingsAsync(default);
        var root = await repo.CreateNumberedProjectAsync(new(
            Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "装配线", null,
            new DateOnly(2026, 12, 28), 1, "admin", paths.VaultRoot, paths.ReleaseRoot, "0301"), default);
        var children = await repo.CreateSubprojectsAsync(new(root.Id,
            [new("装配", null, 1), new("输送", null, 1), new("检测", null, 1)]), "admin", default);
        static string Url(Guid id) => $"/api/projects/{id}/bom-headers";
        async Task<BomMasterApplicationItem[]> Apply(Guid id, bool includeChildren)
        {
            using var response = await client.PostAsJsonAsync(Url(id) + "/apply-master", new { includeChildren });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<BomMasterApplicationResult>())!.Items.ToArray();
        }

        var endpoint = Url(root.Id) + "/apply-master";
        using var anonymous = await client.PostAsJsonAsync(endpoint, new { includeChildren = true });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        HistoricalProjectImportApiTests.Authenticate(client, "viewer", UserRole.ProductionViewer);
        using var viewer = await client.PostAsJsonAsync(endpoint, new { includeChildren = true });
        Assert.Equal(HttpStatusCode.Forbidden, viewer.StatusCode);
        HistoricalProjectImportApiTests.Authenticate(client, "admin", UserRole.Administrator);
        var visible = await client.GetFromJsonAsync<Project[]>("/api/projects");
        foreach (var id in children.Select(child => child.Id).Append(root.Id))
        {
            var row = Assert.Single(visible!, project => project.Id == id);
            Assert.True(row.CanReadContent);
            foreach (var permission in new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
                ProjectCenterPermissions.Tab("bom"), ProjectCenterPermissions.Write, PermissionCodes.BomMasterApply })
                Assert.Contains(permission, row.EffectiveProjectPermissions);
        }
        using var old = await client.PostAsync(Url(root.Id) + "/generate-hierarchy", null);
        Assert.Equal(HttpStatusCode.Gone, old.StatusCode);
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(null, null, default));

        var first = Assert.Single(await Apply(children[0].Id, false));
        Assert.Equal(children[0].Id, first.ProjectId);
        Assert.Equal("Queued", first.Status);
        var batch = await Apply(root.Id, true);
        Assert.Equal(4, batch.Length);
        Assert.Equal(3, batch.Count(i => i.Status == "Queued"));
        Assert.Equal(first.ProjectId, Assert.Single(batch, i => i.Status == "Processing").ProjectId);
        Assert.All(await Apply(root.Id, true), i => Assert.Equal("Processing", i.Status));
        var overview = await client.GetFromJsonAsync<BomHierarchyProject[]>(Url(root.Id) + "/overview");
        Assert.Equal(4, overview!.Length);
        Assert.All(overview, project =>
        {
            Assert.Null(project.Error);
            var applied = Assert.Single(project.Headers, header => header.ApplicationId.HasValue);
            Assert.Equal(ProjectBomHeaderKind.Master, applied.Kind);
            Assert.Equal(project.ProjectId == root.Id ? "0301" : "0302", applied.CategoryCode);
        });
        var applications = await materials.ListMaterialCodeApplicationsAsync(null, null, default);
        Assert.Equal(4, applications.Count);
        Assert.All(applications, app => Assert.Equal(ProjectBomHeaderKind.Master, app.BomHeaderKind));
        Assert.Empty(await materials.ListSyncTasksAsync(default));
    }
}
