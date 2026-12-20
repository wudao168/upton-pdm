using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectFolderPermissionTests
{
    [Fact]
    public async Task ManagerNeedsUnifiedActionAndDirectoryPermissionToCreateFolder()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        Assert.IsType<InMemoryPdmRepository>(repository);
        var project = (await repository.ListProjectsAsync(default)).First();
        const string manager = "folder-manager";
        await repository.CreateUserAsync(new(Guid.NewGuid(), manager, "目录测试经理", "unused", UserRole.Engineer, true, RoleCode: "ProjectManager", CompanyId: project.OrganizationId), default);
        await repository.SetMainProjectStaffingAsync(project.Id, new(manager, [], []), "admin", default);
        await repository.SetRolePermissionsAsync("ProjectManager", [FunctionPermissionCatalog.SchemaMarker, "project.file.create"], default);
        var settings = (await repository.GetProjectPermissionSettingsAsync(default)).Normalize();
        var rules = settings.Rules.ToDictionary(item => item.Key, item => item.Value);
        rules[ProjectPermissionPositions.MainManager] = ["project.file.view"];
        rules[ProjectPermissionPositions.Other] = [];
        await repository.UpdateProjectPermissionSettingsAsync(new(rules, [], 2), default);
        var folder = (await repository.ListProjectFoldersAsync(project.Id, "admin", UserRole.Administrator, default)).Single(item => item.TemplateKey == "project-files");
        await repository.SetProjectFolderPermissionsAsync(project.Id, folder.Id,
            [new(FolderPrincipalType.Role, "ProjectManager", FolderAccess.View | FolderAccess.Edit)], "admin", UserRole.Administrator, default);
        Authorize(client, manager);
        var url = $"/api/projects/{project.Id}/folders/{folder.Id}/children";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url, new { name = "岗位尚未授权" })).StatusCode);

        await ApiTestAuthorization.GrantRoleAsync(repository, "ProjectManager", "project.file.create", "project.file.view", ProjectCenterPermissions.Tab("files"), ProjectCenterPermissions.Write);
        var created = await client.PostAsJsonAsync(url, new { name = "经理创建目录" });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        Assert.Contains(await repository.ListProjectFoldersAsync(project.Id, manager, UserRole.Engineer, default), item => item.Name == "经理创建目录");

        await repository.SetProjectFolderPermissionsAsync(project.Id, folder.Id,
            [new(FolderPrincipalType.Role, "ProjectManager", FolderAccess.View)], "admin", UserRole.Administrator, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url, new { name = "目录未授权" })).StatusCode);
        await repository.SetProjectFolderPermissionsAsync(project.Id, folder.Id,
            [new(FolderPrincipalType.Role, "ProjectManager", FolderAccess.View | FolderAccess.Edit)], "admin", UserRole.Administrator, default);
        await repository.SetRolePermissionsAsync("ProjectManager", [FunctionPermissionCatalog.SchemaMarker, "project.file.view"], default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url, new { name = "角色未授权" })).StatusCode);
    }

    [Fact]
    public async Task TemplateUpdatesExistingFoldersAndInheritedChildrenButPreservesIndependentRules()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        Assert.IsType<InMemoryPdmRepository>(repository);
        var project = (await repository.ListProjectsAsync(default)).First();
        var folders = await repository.ListProjectFoldersAsync(project.Id, "admin", UserRole.Administrator, default);
        var inherited = folders.Single(item => item.TemplateKey == "project-files");
        var independent = folders.Single(item => item.TemplateKey == "purchase");
        var child = await repository.CreateProjectFolderAsync(project.Id, inherited.Id, "沿用上级权限", default);
        await repository.SetProjectFolderPermissionsAsync(project.Id, independent.Id,
            [new(FolderPrincipalType.Role, "Engineer", FolderAccess.View | FolderAccess.Edit)], "admin", UserRole.Administrator, default);
        var originalRules = (await repository.ListProjectFoldersAsync(project.Id, "admin", UserRole.Administrator, default)).Single(item => item.Id == independent.Id).Permissions;
        var template = await repository.ListFolderTemplateAsync(default);
        var jwt = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new Claim(ClaimTypes.Name, "admin"), new Claim(ClaimTypes.Role, "Administrator")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: Credentials());
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        foreach (var access in new[] { FolderAccess.View, FolderAccess.View | FolderAccess.Upload | FolderAccess.Edit, FolderAccess.None })
        {
            var nodes = template.Select(node => new SaveFolderTemplateNodeCommand(node.FolderKey, node.Name, node.SortOrder, node.InheritPermissions,
                node.FolderKey is "project-files" or "purchase" ? [new(FolderPrincipalType.Role, "Engineer", access)] : node.Permissions.Select(rule => new SaveFolderPermissionCommand(rule.PrincipalType, rule.PrincipalKey, rule.Access)).ToArray())).ToArray();
            var saved = await client.PutAsJsonAsync("/api/folder-template", new { nodes });
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
            var updated = await repository.ListProjectFoldersAsync(project.Id, "engineer", UserRole.Engineer, default);
            Assert.Equal(access, updated.Single(item => item.Id == inherited.Id).EffectiveAccess);
            Assert.Equal(access, updated.Single(item => item.Id == child.Id).EffectiveAccess);
            var preserved = updated.Single(item => item.Id == independent.Id);
            Assert.Equal(FolderAccess.View | FolderAccess.Edit, preserved.EffectiveAccess);
            Assert.Equal(originalRules, preserved.Permissions);
        }
    }

    [Fact]
    public async Task HardwareEngineerCanUploadOnlyToElectricalRootAndRevocationStopsCompletion()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await repository.FindProjectAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"), default)
            ?? throw new InvalidOperationException("项目夹具不存在。");
        const string hardware = "electrical-drawing-hardware";
        const string electrical = "electrical-drawing-reader";
        await ApiTestAuthorization.CreateUserAsync(repository,
            new(Guid.NewGuid(), hardware, "硬件测试工程师", "unused", UserRole.Engineer, true, RoleCode: "HardwareEngineer", CompanyId: project.OrganizationId), default);
        await ApiTestAuthorization.CreateUserAsync(repository,
            new(Guid.NewGuid(), electrical, "电气测试工程师", "unused", UserRole.Engineer, true, RoleCode: "ElectricalEngineer", CompanyId: project.OrganizationId), default);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.ElectricalDrawingUploadDefaultsApplied);
        Assert.Equal(new[] { "Administrator", "HardwareEngineer" }, settings.Templates
            .Where(role => role.Grants.Any(grant => grant.Permission == PermissionCodes.ElectricalDrawingUpload))
            .Select(role => role.RoleCode).OrderBy(code => code).ToArray());

        var folderPath = $"/api/projects/{project.Id}/folders";
        Authorize(client, hardware);
        var folders = (await client.GetFromJsonAsync<ProjectFolder[]>(folderPath))!;
        var folder = Assert.Single(folders, item => item.Purpose == ProjectFolderPurpose.ElectricalRoot);
        Assert.True(folder.CanUploadElectricalDrawings);
        var electricalChild = Assert.Single(folders, item => item.TemplateKey == "electrical.project" && item.TargetProjectId == project.Id);
        Assert.Equal(folder.Id, electricalChild.ParentFolderId);
        var standard = Assert.Single(folders, item => item.TemplateKey == "project-files");
        Assert.False(standard.CanUploadElectricalDrawings);

        var content = new byte[1024 * 1024];
        Encoding.UTF8.GetBytes("电气图纸上传权限验证").CopyTo(content, 0);
        var input = new { fileName = "电气接线图.dwg", totalLength = content.Length, sha256 = Convert.ToHexString(SHA256.HashData(content)) };
        var uploadPath = $"/api/projects/{project.Id}/folders/{folder.Id}/electrical-drawing-uploads";
        Authorize(client, electrical);
        var readOnlyFolders = (await client.GetFromJsonAsync<ProjectFolder[]>(folderPath))!;
        Assert.False(readOnlyFolders.Single(item => item.Id == folder.Id).CanUploadElectricalDrawings);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(uploadPath, input)).StatusCode);

        Authorize(client, hardware);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(folderPath + $"/{standard.Id}/electrical-drawing-uploads", input)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(folderPath + $"/{electricalChild.Id}/electrical-drawing-uploads", input)).StatusCode);
        var otherProject = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand("ELECTRICAL-FOLDER-TEST", "另一主项目", "admin", factory.VaultRoot, factory.VaultRoot), "admin", default);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/projects/{otherProject.Id}/folders/{folder.Id}/electrical-drawing-uploads", input)).StatusCode);

        await repository.SetProjectFolderPermissionsAsync(project.Id, folder.Id,
            [new(FolderPrincipalType.Role, "HardwareEngineer", FolderAccess.View)], "admin", UserRole.Administrator, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(uploadPath, input)).StatusCode);
        await repository.SetProjectFolderPermissionsAsync(project.Id, folder.Id, [], "admin", UserRole.Administrator, default);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var sessionId = await StartAndUploadAsync();
        var uploadMs = stopwatch.Elapsed.TotalMilliseconds;
        var completed = await client.PostAsJsonAsync($"/api/project-file-uploads/{sessionId}/complete", new { comment = "电气图纸" });
        Assert.True(completed.IsSuccessStatusCode, await completed.Content.ReadAsStringAsync());
        var saved = (await completed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var listed = await client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{project.Id}/files?folderId={folder.Id}");
        Assert.Contains(listed!, item => item.GetProperty("id").GetGuid() == saved && item.GetProperty("fileName").GetString() == input.fileName);
        Console.WriteLine($"图纸字节数 {content.Length}，授权和分片 {uploadMs:F1} 毫秒，提交及读取 {stopwatch.Elapsed.TotalMilliseconds - uploadMs:F1} 毫秒");

        var pending = await StartAndUploadAsync();
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(role => role.RoleCode != "HardwareEngineer" ? role : role with
            {
                Grants = role.Grants.Where(grant => grant.Permission != PermissionCodes.ElectricalDrawingUpload).ToArray()
            }).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/project-file-uploads/{pending}/complete", new { comment = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(uploadPath, input)).StatusCode);
        Assert.False((await client.GetFromJsonAsync<ProjectFolder[]>(folderPath))!.Single(item => item.Id == folder.Id).CanUploadElectricalDrawings);

        async Task<Guid> StartAndUploadAsync()
        {
            using var begin = await client.PostAsJsonAsync(uploadPath, input);
            Assert.True(begin.IsSuccessStatusCode, await begin.Content.ReadAsStringAsync());
            var id = (await begin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            using var chunk = new ByteArrayContent(content);
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsync($"/api/project-file-uploads/{id}/chunks/0", chunk)).StatusCode);
            return id;
        }
    }

    private static SigningCredentials Credentials() => new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256);
    private static void Authorize(HttpClient client, string username)
    {
        var jwt = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, "Engineer")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: Credentials());
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
    }
}
