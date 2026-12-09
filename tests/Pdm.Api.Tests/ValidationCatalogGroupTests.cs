using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ValidationCatalogGroupTests(PdmApiFactory factory) : IClassFixture<PdmApiFactory>
{
    private const string Catalog = "/api/validation-check-catalog";
    private const string QualityCatalog = "/api/quality/validation-check-catalog";

    [Fact]
    public async Task LifecyclePreservesLegacyAssignmentsAndBlocksDeleteWhileReferenced()
    {
        using var admin = CreateClient("admin", UserRole.Administrator);
        var group = await CreateGroupAsync(admin, Catalog, "  检查项分组测试  ");
        Assert.Equal("检查项分组测试", group.Name);
        using var duplicate = await admin.PostAsJsonAsync($"{Catalog}/groups", new { name = group.Name });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        using var add = await admin.PostAsJsonAsync($"{Catalog}/categories",
            new { name = "历史验证分类", sortOrder = 78, isActive = false });
        var original = await ReadAsync<ValidationCheckCategory>(add);
        Assert.Null(original.GroupId);
        using var assign = await admin.PutAsJsonAsync($"{Catalog}/categories/{original.Id}", new
        {
            original.Name, original.SortOrder, original.IsActive, expectedRowVersion = original.RowVersion, groupId = group.Id
        });
        var linked = await ReadAsync<ValidationCheckCategory>(assign);
        Assert.Equal(group.Id, linked.GroupId);

        using var legacy = await admin.PutAsJsonAsync($"{Catalog}/categories/{linked.Id}",
            new { linked.Name, linked.SortOrder, linked.IsActive, expectedRowVersion = linked.RowVersion });
        var current = await ReadAsync<ValidationCheckCategory>(legacy);
        Assert.Equal(group.Id, current.GroupId);
        Assert.Equal(78, current.SortOrder);
        var catalog = await admin.GetFromJsonAsync<ValidationCheckCatalog>($"{Catalog}?includeInactive=true");
        Assert.Equal(1, Assert.Single(catalog!.Groups, item => item.Id == group.Id).CategoryCount);

        using var blocked = await admin.DeleteAsync(GroupUrl(Catalog, group));
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("调整分类归属", await blocked.Content.ReadAsStringAsync());
        using var rename = await admin.PutAsJsonAsync($"{Catalog}/groups/{group.Id}",
            new { name = "已重命名一级", expectedRowVersion = group.RowVersion });
        var renamed = await ReadAsync<ValidationCheckGroup>(rename);
        Assert.Equal(group.RowVersion + 1, renamed.RowVersion);
        Assert.Equal(1, renamed.CategoryCount);
        using var stale = await admin.DeleteAsync(GroupUrl(Catalog, group));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        using var clear = await admin.PutAsJsonAsync($"{Catalog}/categories/{current.Id}", new
        {
            current.Name, current.SortOrder, current.IsActive, expectedRowVersion = current.RowVersion, groupId = (Guid?)null
        });
        Assert.Null((await ReadAsync<ValidationCheckCategory>(clear)).GroupId);
        using var deleted = await admin.DeleteAsync(GroupUrl(Catalog, renamed));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var retried = await admin.DeleteAsync(GroupUrl(Catalog, renamed));
        Assert.Equal(HttpStatusCode.NotFound, retried.StatusCode);
    }

    [Fact]
    public async Task StandardSeedsAreIndependentFromTheQualityCatalog()
    {
        using var admin = CreateClient("admin", UserRole.Administrator);
        var validated = await admin.GetFromJsonAsync<ValidationCheckCatalog>(Catalog);
        Assert.NotNull(validated);
        foreach (var name in new[] { "整体外观", "设备安全", "装配工艺", "测漏", "氦检" })
            Assert.Contains(validated.Groups, group => group.Name == name);
        var quality = await admin.GetFromJsonAsync<ValidationCheckCatalog>(QualityCatalog);
        Assert.NotNull(quality);
        Assert.Empty(quality.Groups);

        var standardGroup = Assert.Single(validated.Groups, group => group.Name == "设备安全");
        using var forbiddenLink = await admin.PostAsJsonAsync($"{QualityCatalog}/categories",
            new { name = "质量验收分类", sortOrder = 1, isActive = true, groupId = standardGroup.Id });
        Assert.Equal(HttpStatusCode.NotFound, forbiddenLink.StatusCode);
        var qualityGroup = await CreateGroupAsync(admin, QualityCatalog, standardGroup.Name);
        using var allowedLink = await admin.PostAsJsonAsync($"{QualityCatalog}/categories",
            new { name = "质量验收分类", sortOrder = 1, isActive = true, groupId = qualityGroup.Id });
        Assert.Equal(qualityGroup.Id, (await ReadAsync<ValidationCheckCategory>(allowedLink)).GroupId);
        var refreshed = await admin.GetFromJsonAsync<ValidationCheckCatalog>(Catalog);
        Assert.DoesNotContain(refreshed!.Groups, group => group.Id == qualityGroup.Id);
    }

    [Fact]
    public async Task GroupMutationsRequireTheExistingCatalogManagementPermission()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var username = $"catalog-reader-{Guid.NewGuid():N}";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), username, "验证目录查看", "test-hash", UserRole.Engineer, true), default);
        await ApiTestAuthorization.GrantRoleAsync(repository, UserRole.Engineer.ToString(), PermissionCodes.ProjectContentView);
        using var readOnly = CreateClient(username, UserRole.Engineer);
        using var admin = CreateClient("admin", UserRole.Administrator);
        var group = await CreateGroupAsync(admin, Catalog, "权限回归一级");
        var catalog = await readOnly.GetFromJsonAsync<ValidationCheckCatalog>(Catalog);
        Assert.Contains(catalog!.Groups, item => item.Id == group.Id);
        using var add = await readOnly.PostAsJsonAsync($"{Catalog}/groups", new { name = "无权新建" });
        using var update = await readOnly.PutAsJsonAsync($"{Catalog}/groups/{group.Id}", new { name = "无权改名", expectedRowVersion = group.RowVersion });
        using var delete = await readOnly.DeleteAsync(GroupUrl(Catalog, group));
        Assert.Equal(HttpStatusCode.Forbidden, add.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, update.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
    }

    private HttpClient CreateClient(string username, UserRole role)
    {
        var client = factory.CreateClient();
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role.ToString())],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return client;
    }

    private static async Task<ValidationCheckGroup> CreateGroupAsync(HttpClient client, string scope, string name)
    {
        using var response = await client.PostAsJsonAsync($"{scope}/groups", new { name });
        return await ReadAsync<ValidationCheckGroup>(response);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static string GroupUrl(string scope, ValidationCheckGroup group) =>
        $"{scope}/groups/{group.Id}?expectedRowVersion={group.RowVersion}";
}
