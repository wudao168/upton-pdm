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

public sealed class EmbeddedSubprojectCreationApiTests
{
    private static readonly Guid OrganizationId = Guid.Parse("70000000-0000-0000-0000-000000000001");

    [Fact]
    public async Task PreviewReusesReleasedMainAndMissingChildNumbersWithoutReservation()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", UserRole.Administrator));

        var createFirst = await client.PostAsJsonAsync("/api/projects", Body("释放主项目号", null));
        Assert.Equal(HttpStatusCode.Created, createFirst.StatusCode);
        var first = (await createFirst.Content.ReadFromJsonAsync<Project>())!;
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/projects", Body("后续主项目", null))).StatusCode);
        await repository.DeleteProjectAsync(first.Id, default);

        var previewUrl = $"/api/projects/numbering/preview?organizationId={OrganizationId}&projectTypeCode=P&childCount=3";
        var previewResponse = await client.GetAsync(previewUrl);
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        Assert.True(previewResponse.Headers.CacheControl?.NoStore);
        var preview = (await previewResponse.Content.ReadFromJsonAsync<ProjectCodePreview>())!;
        Assert.Equal(first.Code, preview.ProjectCode);
        Assert.Equal(new[] { $"{first.Code}-1", $"{first.Code}-2", $"{first.Code}-3" }, preview.ChildCodes);
        var repeated = (await client.GetFromJsonAsync<ProjectCodePreview>(previewUrl))!;
        Assert.Equal(preview.ProjectCode, repeated.ProjectCode);
        Assert.Equal(preview.ChildCodes.ToArray(), repeated.ChildCodes.ToArray());

        var create = await client.PostAsJsonAsync("/api/projects", Body("复用主项目号",
            [new { name = "子一", quantity = 1 }, new { name = "子二", quantity = 1 }, new { name = "子三", quantity = 1 }]));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var main = (await create.Content.ReadFromJsonAsync<Project>())!;
        Assert.Equal(preview.ProjectCode, main.Code);
        var children = (await repository.ListProjectsAsync(default)).Where(project => project.ParentProjectId == main.Id)
            .OrderBy(project => project.ChildSequence).ToArray();
        Assert.Equal(preview.ChildCodes, children.Select(project => project.Code));
        await repository.DeleteProjectAsync(children[1].Id, default);

        var childPreviewUrl = $"/api/projects/{main.Id}/children/numbering/preview?childCount=2";
        var childPreview = (await client.GetFromJsonAsync<ProjectCodePreview>(childPreviewUrl))!;
        Assert.Equal(main.Code, childPreview.ProjectCode);
        Assert.Equal(new[] { $"{main.Code}-2", $"{main.Code}-4" }, childPreview.ChildCodes);
        var append = await client.PostAsJsonAsync($"/api/projects/{main.Id}/children",
            new { items = new[] { new { name = "补齐子二", quantity = 1 }, new { name = "追加子四", quantity = 1 } } });
        Assert.Equal(HttpStatusCode.Created, append.StatusCode);
        var appended = (await append.Content.ReadFromJsonAsync<Project[]>())!;
        Assert.Equal(childPreview.ChildCodes, appended.Select(project => project.Code));

        var overCapacity = await client.GetAsync($"/api/projects/{main.Id}/children/numbering/preview?childCount=96");
        Assert.Equal(HttpStatusCode.BadRequest, overCapacity.StatusCode);
        Assert.Contains("还可创建95个子项目", await overCapacity.Content.ReadAsStringAsync());

        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("engineer", UserRole.Engineer));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(childPreviewUrl)).StatusCode);
    }

    [Fact]
    public async Task MainAndChildrenAreCreatedTogetherAndInvalidRowsLeaveNoMainProject()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", UserRole.Administrator));

        var invalid = await client.PostAsJsonAsync("/api/projects", Body("无效行主项目",
            [new { name = "本行有效", quantity = 1 }, new { name = "本行数量无效", quantity = 0 }]));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("第2行", await invalid.Content.ReadAsStringAsync());
        Assert.DoesNotContain(await repository.ListProjectsAsync(default), project => project.Name == "无效行主项目");

        var response = await client.PostAsJsonAsync("/api/projects", Body("带子项目的主项目",
            [new { name = " 子项目甲 ", projectAlias = " 别名甲 ", quantity = 3 }, new { name = "子项目乙", quantity = 1 }]));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var main = await response.Content.ReadFromJsonAsync<Project>();
        Assert.NotNull(main);
        Assert.Null(main.ParentProjectId);
        Assert.Equal($"/api/projects/{main.Id}", response.Headers.Location?.OriginalString);
        var children = (await repository.ListProjectsAsync(default)).Where(project => project.ParentProjectId == main.Id)
            .OrderBy(project => project.ChildSequence).ToArray();
        Assert.Equal(new[] { $"{main.Code}-1", $"{main.Code}-2" }, children.Select(project => project.Code));
        Assert.Equal(new[] { "子项目甲", "子项目乙" }, children.Select(project => project.Name));
        Assert.Equal("别名甲", children[0].ProjectAlias);
        Assert.Equal(new[] { 3, 1 }, children.Select(project => project.Quantity));
        Assert.Equal(6, children.SelectMany(project => project.SerialNumbers).Concat(main.SerialNumbers).Distinct().Count());
        var folders = await repository.ListProjectFoldersAsync(main.Id, "admin", UserRole.Administrator, default);
        Assert.All(children, project => Assert.Contains(folders, folder => folder.TargetProjectId == project.Id));
    }

    [Fact]
    public async Task ParentCreationPermissionCannotBypassNewParentChildScope()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        await repository.SetRolePermissionsAsync(nameof(UserRole.Engineer),
            [FunctionPermissionCatalog.SchemaMarker, PermissionCodes.ProjectView, PermissionCodes.ProjectCreate, PermissionCodes.ProjectChildCreate], default);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var templates = settings.Templates.Select(template => template.RoleCode == nameof(UserRole.Engineer)
            ? template with { Grants = template.Grants.Select(grant => grant.Permission == PermissionCodes.ProjectChildCreate
                ? grant with { Scopes = ["MainManager"] }
                : grant).ToArray() }
            : template).ToArray();
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = templates }, settings.Revision, default);
        Assert.True(await repository.HasUserPermissionAsync("engineer", UserRole.Engineer, PermissionCodes.ProjectChildCreate, default));
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("engineer", UserRole.Engineer));

        var projectCount = (await repository.ListProjectsAsync(default)).Count;
        var counter = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.Single(item => item.Id == OrganizationId);
        var denied = await client.PostAsJsonAsync("/api/projects", Body("尚无子项目范围的主项目", [new { name = "无权限子项目", quantity = 1 }]));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var deniedPreview = await client.GetAsync($"/api/projects/numbering/preview?organizationId={OrganizationId}&projectTypeCode=P&childCount=1");
        Assert.Equal(HttpStatusCode.Forbidden, deniedPreview.StatusCode);
        Assert.Equal(projectCount, (await repository.ListProjectsAsync(default)).Count);
        var current = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.Single(item => item.Id == OrganizationId);
        Assert.Equal(counter.CurrentProjectSequence, current.CurrentProjectSequence);
        Assert.Equal(counter.CurrentSerialSequence, current.CurrentSerialSequence);

        var allowed = await client.PostAsJsonAsync("/api/projects", Body("只建立主项目", null));
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
    }

    [Fact]
    public async Task ParentAndChildrenDetailsAreSavedTogetherWithStableCodesAndQuantityProtections()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", UserRole.Administrator));
        var created = await client.PostAsJsonAsync("/api/projects", Body("待编辑主项目",
            [new { name = "子一", quantity = 1 }, new { name = "子二", quantity = 2 }]));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var main = (await created.Content.ReadFromJsonAsync<Project>())!;
        var children = (await repository.ListProjectsAsync(default)).Where(item => item.ParentProjectId == main.Id)
            .OrderBy(item => item.ChildSequence).ToArray();
        var first = children[0];
        var second = children[1];
        await repository.RegisterDocumentAsync(new(second.Id, "PART", "归档零件", "part.SLDPRT", DocumentKind.Part), "admin", default);
        var endpoint = $"/api/projects/{main.Id}/details";
        var firstEdit = new ChildProjectDetailsEdit(first.Id, "更新子一", "别名一", 3, Snapshot(first));
        var secondEdit = new ChildProjectDetailsEdit(second.Id, "更新子二", null, 1, Snapshot(second));
        var body = new
        {
            organizationId = main.OrganizationId, projectTypeCode = main.ProjectTypeCode, equipmentTypeCode = main.EquipmentTypeCode,
            name = "更新主项目", quantity = main.Quantity, signedDate = new DateOnly(2026, 12, 25),
            expected = Snapshot(main), children = new[] { firstEdit, secondEdit }
        };
        var protectedUpdate = await client.PutAsJsonAsync(endpoint, body);
        Assert.Equal(HttpStatusCode.Conflict, protectedUpdate.StatusCode);
        Assert.Contains(second.Code, await protectedUpdate.Content.ReadAsStringAsync());
        Assert.Equal(main.Name, (await repository.FindProjectAsync(main.Id, default))!.Name);
        Assert.Equal(first.SerialNumbers, (await repository.FindProjectAsync(first.Id, default))!.SerialNumbers);

        var otherMain = (await (await client.PostAsJsonAsync("/api/projects", Body("另一主项目", null))).Content.ReadFromJsonAsync<Project>())!;
        var outsider = await repository.CreateSubprojectAsync(new(otherMain.Id, "其他子项目", null, 1), default);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(endpoint, body with
        {
            children = [firstEdit, secondEdit with { ProjectId = outsider.Id, Expected = Snapshot(outsider) }]
        })).StatusCode);
        Assert.Equal(first.Name, (await repository.FindProjectAsync(first.Id, default))!.Name);

        var valid = body with { children = [firstEdit, secondEdit with { Quantity = second.Quantity }] };
        var attempts = await Task.WhenAll(client.PutAsJsonAsync(endpoint, valid), client.PutAsJsonAsync(endpoint, valid));
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }, attempts.Select(response => response.StatusCode).OrderBy(status => status));
        var savedMain = (await repository.FindProjectAsync(main.Id, default))!;
        var savedFirst = (await repository.FindProjectAsync(first.Id, default))!;
        var savedSecond = (await repository.FindProjectAsync(second.Id, default))!;
        Assert.Equal("更新主项目", savedMain.Name);
        Assert.Equal(new[] { main.Code, first.Code, second.Code }, new[] { savedMain.Code, savedFirst.Code, savedSecond.Code });
        Assert.Equal("更新子一", savedFirst.Name);
        Assert.Equal("别名一", savedFirst.ProjectAlias);
        Assert.Equal(3, savedFirst.SerialNumbers.Count);
        Assert.Equal(first.SerialNumbers[0], savedFirst.SerialNumbers[0]);
        Assert.Equal(second.SerialNumbers, savedSecond.SerialNumbers);
        Assert.Equal(savedMain.SignedDate, savedFirst.SignedDate);
        Assert.Equal(savedMain.SignedDate, savedSecond.SignedDate);
    }

    [Fact]
    public async Task FamilySaveAddsConfirmedChildrenAndRollsBackForStalePreviewOrInvalidRows()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", UserRole.Administrator));
        var created = await client.PostAsJsonAsync("/api/projects", Body("批量编辑主项目", [new { name = "已有子项目", quantity = 1 }]));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var root = (await created.Content.ReadFromJsonAsync<Project>())!;
        var child = Assert.Single(await repository.ListProjectsAsync(default), item => item.ParentProjectId == root.Id);
        var previewPath = $"/api/projects/{root.Id}/children/numbering/preview?childCount=2";
        var preview = (await client.GetFromJsonAsync<ProjectCodePreview>(previewPath))!;
        var added = new[] { new CreateSubprojectItem("检测 工位", null, 2), new CreateSubprojectItem("装配工位", null, 1) };
        var updated = new
        {
            organizationId = root.OrganizationId, projectTypeCode = root.ProjectTypeCode, equipmentTypeCode = root.EquipmentTypeCode,
            name = "更新主项目", quantity = root.Quantity, signedDate = new DateOnly(2026, 12, 26), expected = Snapshot(root),
            children = new[] { new ChildProjectDetailsEdit(child.Id, "更新已有子项目", "新别名", 3, Snapshot(child)) },
            newChildren = new NewChildProjectsInEdit(added, preview.ChildCodes)
        };
        var endpoint = $"/api/projects/{root.Id}/details";
        var competing = await repository.CreateSubprojectAsync(new(root.Id, "并发创建", null, 1), default);
        Assert.Equal(preview.ChildCodes[0], competing.Code);
        var stale = await client.PutAsJsonAsync(endpoint, updated);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("子项目号预览已变化", await stale.Content.ReadAsStringAsync());
        Assert.Equal(child.Name, (await repository.FindProjectAsync(child.Id, default))!.Name);
        Assert.Equal(root.Name, (await repository.FindProjectAsync(root.Id, default))!.Name);

        var current = (await client.GetFromJsonAsync<ProjectCodePreview>(previewPath))!;
        var valid = updated with { newChildren = new(added, current.ChildCodes) };
        var invalid = valid with { newChildren = new([added[0], added[1] with { Quantity = 0 }], current.ChildCodes) };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(endpoint, invalid)).StatusCode);
        Assert.Equal(2, (await repository.ListProjectsAsync(default)).Count(item => item.ParentProjectId == root.Id));
        Assert.Equal(child.SerialNumbers, (await repository.FindProjectAsync(child.Id, default))!.SerialNumbers);

        var saved = await client.PutAsJsonAsync(endpoint, valid);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(endpoint, valid)).StatusCode);
        var children = (await repository.ListProjectsAsync(default)).Where(item => item.ParentProjectId == root.Id).OrderBy(item => item.ChildSequence).ToArray();
        Assert.Equal(4, children.Length);
        Assert.Equal(child.Code, children[0].Code);
        Assert.Equal("更新已有子项目", children[0].Name);
        Assert.Equal("新别名", children[0].ProjectAlias);
        Assert.Equal(3, children[0].SerialNumbers.Count);
        Assert.Equal(current.ChildCodes, children.Skip(2).Select(item => item.Code));
        Assert.Equal(added.Select(item => item.Name), children.Skip(2).Select(item => item.Name));
        Assert.All(children, item => Assert.Equal(new DateOnly(2026, 12, 26), item.SignedDate));
        var folders = await repository.ListProjectFoldersAsync(root.Id, "admin", UserRole.Administrator, default);
        Assert.All(children.Skip(2), item => Assert.Contains(folders, folder => folder.TargetProjectId == item.Id));
        var savedRoot = (await repository.FindProjectAsync(root.Id, default))!;
        var nextPath = $"/api/projects/{root.Id}/children/numbering/preview?childCount=1";
        var next = (await client.GetFromJsonAsync<ProjectCodePreview>(nextPath))!;
        var addOnly = valid with
        {
            name = savedRoot.Name, quantity = savedRoot.Quantity, expected = Snapshot(savedRoot),
            children = [], newChildren = new([new("只新增子项目", null, 1)], next.ChildCodes)
        };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(endpoint, addOnly)).StatusCode);
        Assert.Contains(await repository.ListProjectsAsync(default), item => item.ParentProjectId == root.Id
            && item.Code == next.ChildCodes[0] && item.Name == "只新增子项目");
    }

    private static ProjectDetailsSnapshot Snapshot(Project project) =>
        new(project.Code, project.Name, project.ProjectAlias, project.Quantity, project.SignedDate);

    private static object Body(string name, object[]? children) => new
    {
        organizationId = OrganizationId, projectTypeCode = "P", equipmentTypeCode = 2,
        customerId = "c0046500-0000-0000-0000-000000000001", name, quantity = 2, children
    };

    private static string Token(string actor, UserRole role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        "upton-pdm", "upton-pdm-clients", [new Claim(ClaimTypes.Name, actor), new Claim(ClaimTypes.Role, role.ToString())],
        expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256)));
}
