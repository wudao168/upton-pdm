using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectGalleryApiTests
{
    [Fact]
    public async Task GalleryPagesRealFileFoldersAndStreamsOnlyCurrentVisibleVersions()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var fileRepo = scope.ServiceProvider.GetRequiredService<IProjectFileRepository>();
        using var sample = new TemporaryMedia();
        var project = await AddProject(repository, sample.Path);
        var other = await AddProject(repository, sample.Path);
        var root = (await repository.FindProjectFolderByKeyAsync(project.Id, ProjectGalleryMedia.FolderKey, default))!;
        var nonMediaFolder = (await repository.FindProjectFolderByKeyAsync(project.Id, "acceptance", default))!;
        var nested = await repository.CreateProjectFolderAsync(project.Id, root.Id, "现场调试", default);
        var original = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        var video = await sample.SeedAsync(fileRepo, project.Id, root.Id, "设备.mp4", original);
        var photo = await sample.SeedAsync(fileRepo, project.Id, nested.Id, "现场.png", SamplePng());
        await sample.SeedAsync(fileRepo, project.Id, root.Id, "验收.pdf", [1, 2, 3]);
        var outside = await sample.SeedAsync(fileRepo, project.Id, nonMediaFolder.Id, "其他项目资料.png", SamplePng());
        var deleted = await sample.SeedAsync(fileRepo, project.Id, root.Id, "已删除.png", SamplePng());
        await fileRepo.SetDeletedAsync(deleted.Id, true, "admin", default);

        var path = $"/api/projects/{project.Id:D}/gallery";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        Authorize(client, "admin", UserRole.Administrator);
        using var list = await client.GetAsync(path + "?pageSize=1");
        Assert.True(list.IsSuccessStatusCode, await list.Content.ReadAsStringAsync());
        var cookieHeader = Assert.Single(list.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookieHeader, StringComparison.OrdinalIgnoreCase);
        var cookie = cookieHeader.Split(';')[0];
        var firstPage = (await list.Content.ReadFromJsonAsync<ProjectGalleryPage>())!;
        Assert.Equal(root.Id, firstPage.FolderId);
        Assert.Equal(2, firstPage.Total);
        var mainCard = Assert.Single(firstPage.Items);
        Assert.True(mainCard.CanRename);
        Assert.True(mainCard.CanDelete);
        Assert.True(firstPage.CanUpload);
        Assert.Equal(2L * 1024 * 1024 * 1024, firstPage.MaxUploadBytes);
        Assert.Contains(".mp4", firstPage.AcceptedUploadExtensions);
        Assert.DoesNotContain(".pdf", firstPage.AcceptedUploadExtensions);
        Assert.DoesNotContain(".wav", firstPage.AcceptedUploadExtensions);
        Assert.True(firstPage.MediaExpiresAt > DateTimeOffset.UtcNow);
        var secondPage = (await client.GetFromJsonAsync<ProjectGalleryPage>(path + "?page=2&pageSize=1"))!;
        Assert.NotEqual(firstPage.Items[0].Id, Assert.Single(secondPage.Items).Id);
        var images = (await client.GetFromJsonAsync<ProjectGalleryPage>(path + "?kind=image"))!;
        var image = Assert.Single(images.Items);
        Assert.Equal(photo.Id, image.Id);
        Assert.EndsWith("现场调试", image.FolderPath);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(path + "?kind=document")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MediaUrl(path, outside))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MediaUrl(path, deleted))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MediaUrl($"/api/projects/{other.Id:D}/gallery", video))).StatusCode);

        var thumbnail = await client.GetAsync(MediaUrl(path, photo, "thumbnail"));
        Assert.Equal(HttpStatusCode.OK, thumbnail.StatusCode);
        Assert.StartsWith("image/", thumbnail.Content.Headers.ContentType!.MediaType!);
        // Undecodable samples use the placeholder while the original bytes remain available.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MediaUrl(path, video, "thumbnail"))).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        using var range = new HttpRequestMessage(HttpMethod.Get, MediaUrl(path, video));
        range.Headers.TryAddWithoutValidation("Cookie", cookie);
        range.Headers.Range = new RangeHeaderValue(8, 27);
        using var streamed = await client.SendAsync(range);
        Assert.True(streamed.StatusCode == HttpStatusCode.PartialContent, await streamed.Content.ReadAsStringAsync());
        Assert.Equal("bytes 8-27/128", streamed.Content.Headers.ContentRange!.ToString());
        Assert.Equal("video/mp4", streamed.Content.Headers.ContentType!.MediaType);
        Assert.Equal(original[8..28], await streamed.Content.ReadAsByteArrayAsync());
        using var wrongPath = new HttpRequestMessage(HttpMethod.Get, MediaUrl($"/api/projects/{other.Id:D}/gallery", video));
        wrongPath.Headers.TryAddWithoutValidation("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrongPath)).StatusCode);
        using var wrongCompany = new HttpRequestMessage(HttpMethod.Get, MediaUrl(path, video));
        wrongCompany.Headers.TryAddWithoutValidation("Cookie", cookie);
        wrongCompany.Headers.TryAddWithoutValidation("X-Company-Id", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrongCompany)).StatusCode);
        using var malformed = new HttpRequestMessage(HttpMethod.Get, MediaUrl(path, video));
        malformed.Headers.TryAddWithoutValidation("Cookie", "pdm-gallery=!");
        using var uncached = factory.CreateClient(new() { HandleCookies = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await uncached.SendAsync(malformed)).StatusCode);

        Authorize(client, "admin", UserRole.Administrator);
        await sample.SeedAsync(fileRepo, project.Id, root.Id, "设备.mp4", [42, 43, 44]);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MediaUrl(path, video))).StatusCode);
    }

    [Fact]
    public async Task GalleryViewDoesNotGrantDownloadRestrictedFoldersOrCrossCompanyAndCanBeRevoked()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var fileRepo = scope.ServiceProvider.GetRequiredService<IProjectFileRepository>();
        using var sample = new TemporaryMedia();
        var project = await AddProject(repository, sample.Path);
        var root = (await repository.FindProjectFolderByKeyAsync(project.Id, ProjectGalleryMedia.FolderKey, default))!;
        var restricted = await repository.CreateProjectFolderAsync(project.Id, root.Id, "限制目录", default);
        var readOnly = await repository.CreateProjectFolderAsync(project.Id, root.Id, "只读目录", default);
        const string actor = "gallery-readonly";
        const string roleCode = "gallery-test-reader";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), actor, "图库验收人员", "unused",
            UserRole.ProductionViewer, true, RoleCode: roleCode), default);
        var read = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, AuthorizationActions.FolderView, ProjectCenterPermissions.GalleryView };
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var role = new AuthorizationTemplate(roleCode, "图库验收", "", read.Select(permission => new AuthorizationGrant(permission, ["company"])).ToArray()) { RoleCode = roleCode };
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [.. settings.Templates, role] }, settings.Revision, default);
        await repository.SetProjectFolderPermissionsAsync(project.Id, restricted.Id,
            [new(FolderPrincipalType.User, actor, FolderAccess.None)], "admin", UserRole.Administrator, default);
        await repository.SetProjectFolderPermissionsAsync(project.Id, readOnly.Id,
            [new(FolderPrincipalType.User, actor, FolderAccess.View)], "admin", UserRole.Administrator, default);
        var visible = await sample.SeedAsync(fileRepo, project.Id, root.Id, "开放.png", SamplePng());
        var locked = await sample.SeedAsync(fileRepo, project.Id, readOnly.Id, "可看不可改.png", SamplePng());
        var blocked = await sample.SeedAsync(fileRepo, project.Id, restricted.Id, "限制.png", SamplePng());
        var path = $"/api/projects/{project.Id:D}/gallery";
        Authorize(client, actor, UserRole.ProductionViewer);
        using var list = await client.GetAsync(path);
        Assert.True(list.IsSuccessStatusCode, await list.Content.ReadAsStringAsync());
        var cookie = Assert.Single(list.Headers.GetValues("Set-Cookie")).Split(';')[0];
        var first = (await list.Content.ReadFromJsonAsync<ProjectGalleryPage>())!;
        Assert.Equal(2, first.Total);
        Assert.Contains(first.Items, item => item.Id == visible.Id);
        Assert.False(first.CanUpload);
        Assert.False(first.CanPin);
        Assert.False(first.CanBatchRecycle);
        Assert.All(first.Items, item => { Assert.False(item.CanRename); Assert.False(item.CanDelete); });
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(MediaUrl(path, visible))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MediaUrl(path, blocked))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{project.Id}/files/{visible.Id}/content")).StatusCode);

        using var editor = factory.CreateClient();
        Authorize(editor, "admin", UserRole.Administrator);
        Assert.Equal(1, (await PostBatch(editor, path + "/pin", new(FileIds: [visible.Id]))).Changed);
        var shared = (await client.GetFromJsonAsync<ProjectGalleryPage>(path + "?pageSize=1"))!;
        Assert.False(shared.CanPin);
        var sharedFirst = Assert.Single(shared.Items);
        Assert.Equal(visible.Id, sharedFirst.Id);
        Assert.True(sharedFirst.IsPinned);
        Assert.Equal(1, (await PostBatch(editor, path + "/unpin", new(FileIds: [visible.Id]))).Changed);
        var afterUnpin = (await client.GetFromJsonAsync<ProjectGalleryPage>(path))!;
        Assert.False(Assert.Single(afterUnpin.Items, item => item.Id == visible.Id).IsPinned);

        var admin = (await repository.FindUserAsync("admin", default))!;
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var otherCompany = directory.Organizations.First(company => company.Id != admin.CompanyId).Id;
        Project foreign;
        TenantContext.Set(new(Guid.Empty, otherCompany, otherCompany, "admin", "fixture", false, new HashSet<string>()));
        try { foreign = await AddProject(repository, sample.Path); }
        finally { TenantContext.Clear(); }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{foreign.Id}/gallery")).StatusCode);

        settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Select(template => template.Key != roleCode
            ? template : template with { Grants = [.. template.Grants, new(PermissionCodes.ProjectGalleryPin, ["company"])] }).ToArray() }, settings.Revision, default);
        var pinOnly = (await client.GetFromJsonAsync<ProjectGalleryPage>(path))!;
        Assert.True(pinOnly.CanPin);
        Assert.False(pinOnly.CanUpload);
        Assert.False(pinOnly.CanBatchRecycle);
        Assert.All(pinOnly.Items, item => { Assert.True(item.CanPin); Assert.False(item.CanRename); Assert.False(item.CanDelete); });
        Assert.Equal(new(2, 2, 1), await PostBatch(client, path + "/pin", new(FileIds: [visible.Id, locked.Id, blocked.Id])));
        Assert.Equal(new(1, 1, 1), await PostBatch(client, path + "/unpin", new(FileIds: [locked.Id, blocked.Id])));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/recycle", new ProjectGallerySelection(FileIds: [locked.Id]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/projects/{foreign.Id}/gallery/pin", new ProjectGallerySelection(FileIds: [visible.Id]))).StatusCode);

        settings = await repository.GetAuthorizationSettingsAsync(default);
        var writes = new[] { ProjectCenterPermissions.Tab("files"), ProjectCenterPermissions.Write, "project.file.view",
            "project.file.rename", "project.file.recycle", "project.file.upload" };
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Select(template => template.Key != roleCode
            ? template : template with { Grants = [.. template.Grants.Where(grant => grant.Permission != PermissionCodes.ProjectGalleryPin),
                .. writes.Select(permission => new AuthorizationGrant(permission, ["company"]))] }).ToArray() }, settings.Revision, default);
        await repository.SetProjectFolderPermissionsAsync(project.Id, root.Id,
            [new(FolderPrincipalType.User, actor, FolderAccess.View | FolderAccess.Upload | FolderAccess.Edit | FolderAccess.Delete)],
            "admin", UserRole.Administrator, default);
        var editable = (await client.GetFromJsonAsync<ProjectGalleryPage>(path))!;
        Assert.True(editable.CanUpload);
        Assert.True(editable.CanBatchRecycle);
        Assert.False(editable.CanPin);
        var permitted = Assert.Single(editable.Items, item => item.Id == visible.Id);
        Assert.True(permitted.CanRename);
        Assert.True(permitted.CanDelete);
        var denied = Assert.Single(editable.Items, item => item.Id == locked.Id);
        Assert.False(denied.CanRename);
        Assert.False(denied.CanDelete);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/projects/{project.Id}/files/{locked.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/pin", new ProjectGallerySelection(FileIds: [visible.Id]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync($"/api/projects/{project.Id}/files/{visible.Id}", new { name = "重新命名.png" })).StatusCode);
        Assert.Equal(new(1, 1, 2), await PostBatch(client, path + "/recycle", new(FileIds: [visible.Id, blocked.Id, locked.Id])));
        Assert.NotNull((await fileRepo.FindAsync(visible.Id, default))!.DeletedAt);

        settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Select(template => template.Key != roleCode
            ? template : template with { Grants = template.Grants.Where(grant => grant.Permission != ProjectCenterPermissions.GalleryView).ToArray() }).ToArray() }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        using var revoked = new HttpRequestMessage(HttpMethod.Get, MediaUrl(path, locked));
        revoked.Headers.TryAddWithoutValidation("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(revoked)).StatusCode);
    }

    private static Task<Project> AddProject(IPdmRepository repository, string directory) => ApiTestAuthorization.CreateProjectAsync(repository,
        new($"GALLERY-{Guid.NewGuid():N}", "图库验收", "admin", directory, directory), "admin", default);

    [Fact]
    public async Task PinOrderIsProjectScopedAndSurvivesRenameVersionAndConcurrentRetry()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var fileRepo = scope.ServiceProvider.GetRequiredService<IProjectFileRepository>();
        using var sample = new TemporaryMedia();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var main = await repository.CreateNumberedProjectAsync(new(company, "P", 2, Guid.Parse("c0046500-0000-0000-0000-000000000001"),
            "图库置顶验收", null, new(2026, 12, 4), 1, "admin", sample.Path, sample.Path), default);
        var child = await repository.CreateSubprojectAsync(new(main.Id, "共享图库子项目", null, 1), default);
        var folder = (await repository.FindProjectFolderByKeyAsync(main.Id, ProjectGalleryMedia.FolderKey, default))!;
        var old = await sample.SeedAsync(fileRepo, main.Id, folder.Id, "较早.png", SamplePng());
        var latest = await sample.SeedAsync(fileRepo, main.Id, folder.Id, "较晚.png", SamplePng());
        var outside = (await repository.FindProjectFolderByKeyAsync(main.Id, "acceptance", default))!;
        var outsideFile = await sample.SeedAsync(fileRepo, main.Id, outside.Id, "其它目录.png", SamplePng());
        Authorize(client, "admin", UserRole.Administrator);
        var path = $"/api/projects/{main.Id:D}/gallery";
        var initial = (await client.GetFromJsonAsync<ProjectGalleryPage>(path))!;
        Assert.True(initial.CanPin);
        Assert.Equal(latest.Id, initial.Items[0].Id);
        var pin = new ProjectGallerySelection(FileIds: [old.Id, outsideFile.Id], OperationId: Guid.NewGuid());
        var attempts = await Task.WhenAll(PostBatch(client, path + "/pin", pin), PostBatch(client, path + "/pin", pin));
        Assert.All(attempts, response => Assert.Equal(new ProjectGalleryBatchResult(1, 1, 1), response));
        var pinned = (await client.GetFromJsonAsync<ProjectGalleryPage>(path + "?kind=image&pageSize=1"))!;
        var first = Assert.Single(pinned.Items);
        Assert.Equal(old.Id, first.Id);
        Assert.True(first.IsPinned);
        Assert.Equal(old.UpdatedAt, (await fileRepo.FindAsync(old.Id, default))!.UpdatedAt);

        var childList = (await client.GetFromJsonAsync<ProjectGalleryPage>($"/api/projects/{child.Id:D}/gallery"))!;
        Assert.Contains(childList.Items, item => item.Id == old.Id && !item.IsPinned);
        var renamed = await client.PatchAsJsonAsync($"/api/projects/{main.Id}/files/{old.Id}", new { name = "更名后图片.png" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var replaced = await sample.SeedAsync(fileRepo, main.Id, folder.Id, "更名后图片.png", SamplePng());
        Assert.Equal(old.Id, replaced.Id);
        var versionList = (await client.GetFromJsonAsync<ProjectGalleryPage>(path + "?pageSize=1"))!;
        Assert.Equal(replaced.CurrentVersion!.Id, Assert.Single(versionList.Items).VersionId);
        Assert.True(versionList.Items[0].IsPinned);

        Assert.Equal(1, (await PostBatch(client, path + "/pin", new(FileIds: [latest.Id]))).Changed);
        Assert.Equal(1, (await PostBatch(client, path + "/pin", pin)).Changed);
        var newestPin = (await client.GetFromJsonAsync<ProjectGalleryPage>(path))!;
        Assert.Equal(latest.Id, newestPin.Items[0].Id);
        Assert.Equal(1, (await PostBatch(client, path + "/unpin", new(FileIds: [latest.Id]))).Changed);
        var unpinned = (await client.GetFromJsonAsync<ProjectGalleryPage>(path))!;
        Assert.Equal(old.Id, unpinned.Items[0].Id);
        Assert.False(unpinned.Items[1].IsPinned);
    }

    [Fact]
    public async Task FilteredRecycleExcludesNewVersionsAndNeverReappliesAConfirmedOperation()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var fileRepo = scope.ServiceProvider.GetRequiredService<IProjectFileRepository>();
        using var sample = new TemporaryMedia();
        var project = await AddProject(repository, sample.Path);
        var folder = (await repository.FindProjectFolderByKeyAsync(project.Id, ProjectGalleryMedia.FolderKey, default))!;
        var selected = await sample.SeedAsync(fileRepo, project.Id, folder.Id, "可回收.png", SamplePng());
        var excluded = await sample.SeedAsync(fileRepo, project.Id, folder.Id, "排除.png", SamplePng());
        var changed = await sample.SeedAsync(fileRepo, project.Id, folder.Id, "待更新.png", SamplePng());
        var video = await sample.SeedAsync(fileRepo, project.Id, folder.Id, "保持.mp4", [7, 8, 9]);
        Authorize(client, "admin", UserRole.Administrator);
        var path = $"/api/projects/{project.Id:D}/gallery";
        var snapshot = (await client.GetFromJsonAsync<ProjectGalleryPage>(path + "?kind=image&pageSize=1"))!;
        Assert.Equal(3, snapshot.Total);
        await Task.Delay(25);
        var added = await sample.SeedAsync(fileRepo, project.Id, folder.Id, "新上传.png", SamplePng());
        var newVersion = await sample.SeedAsync(fileRepo, project.Id, folder.Id, "待更新.png", SamplePng());
        Assert.Equal(changed.Id, newVersion.Id);
        var selection = new ProjectGallerySelection(AllMatching: true, ExcludedIds: [excluded.Id], Kind: "image",
            SelectionAsOf: snapshot.SelectionAsOf, OperationId: Guid.NewGuid());
        var result = await PostBatch(client, path + "/recycle", selection);
        Assert.Equal(new(1, 1, 0), result);
        Assert.NotNull((await fileRepo.FindAsync(selected.Id, default))!.DeletedAt);
        foreach (var item in new[] { excluded, changed, added, video })
            Assert.Null((await fileRepo.FindAsync(item.Id, default))!.DeletedAt);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{project.Id}/files/{selected.Id}/restore", new { })).StatusCode);
        Assert.Equal(result, await PostBatch(client, path + "/recycle", selection));
        Assert.Null((await fileRepo.FindAsync(selected.Id, default))!.DeletedAt);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path + "/pin", selection)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path + "/recycle", selection with { OperationId = null, SelectionAsOf = null })).StatusCode);
    }

    private static async Task<ProjectGalleryBatchResult> PostBatch(HttpClient client, string path, ProjectGallerySelection selection)
    {
        using var response = await client.PostAsJsonAsync(path, selection);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ProjectGalleryBatchResult>())!;
    }

    private static string MediaUrl(string path, ProjectFile file, string action = "media") => $"{path}/{file.Id:D}/{file.CurrentVersion!.Id:D}/{action}";

    private static void Authorize(HttpClient client, string actor, UserRole role)
    {
        var jwt = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, actor), new(ClaimTypes.Role, role.ToString())],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
    }

    private static byte[] SamplePng() => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+kvhoAAAAASUVORK5CYII=");

    private sealed class TemporaryMedia : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"pdm-gallery-{Guid.NewGuid():N}");

        public async Task<ProjectFile> SeedAsync(IProjectFileRepository files, Guid project, Guid folder, string name, byte[] content)
        {
            Directory.CreateDirectory(Path);
            var version = Guid.NewGuid();
            var relative = $"{version:N}-{name}";
            await File.WriteAllBytesAsync(System.IO.Path.Combine(Path, relative), content);
            return await files.AddVersionAsync(new(version, project, folder, name, Path, relative, content.LongLength,
                Convert.ToHexString(SHA256.HashData(content)), DateTimeOffset.UtcNow), "admin", null, default);
        }

        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
