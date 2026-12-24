using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectOplImportApiTests
{
    [Fact]
    public async Task PreviewSkipsExistingNumbersAndCommitOnlyAddsOnce()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var projects = factory.Services.GetRequiredService<IPdmRepository>();
        var issues = factory.Services.GetRequiredService<IProjectOplRepository>();
        var company = (await projects.FindUserAsync("admin", default))!.CompanyId!.Value;
        var customer = Guid.Parse("c0046500-0000-0000-0000-000000000001");
        var root = await projects.CreateNumberedProjectAsync(new(company, "P", 2, customer, "OPL导入验收项目", null,
            null, 1, "admin", @"C:\PDM\Vault", @"C:\PDM\Release"), default);
        var child = await projects.CreateSubprojectAsync(new(root.Id, "OPL导入验收子项目", null, 1), default);
        var now = DateTimeOffset.UtcNow;
        var original = await issues.SaveAsync(new(Guid.NewGuid(), root.Id, 0, "原有问题", "高", "已完成", "", null, "",
            "admin", now, now, "admin", now, 0, []), 0, default);
        var path = $"/api/projects/{root.Id}/opl/import";
        var rows = new[] { new Dictionary<string, string>
        {
            ["A"] = original.Number.ToString(CultureInfo.InvariantCulture), ["E"] = "导出后被改过的问题",
        }, new Dictionary<string, string>
        {
            ["B"] = child.Code, ["E"] = "新问题\n现场记录", ["G"] = "检查间隙", ["H"] = "2026-12-26", ["M"] = "2026/12/28",
        } };

        using var anonymous = await Upload(client, path, root.Code, "", rows);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var settings = await projects.GetAuthorizationSettingsAsync(default);
        var role = new AuthorizationTemplate("opl-import-readonly", "OPL只读验收", "",
            [new(PermissionCodes.ProjectView, ["company"]), new(PermissionCodes.ProjectContentView, ["company"]),
             new(ProjectCenterPermissions.Tab("opl"), ["company"]), new("project.opl.view", ["company"])])
        { RoleCode = "opl-import-readonly" };
        await projects.SaveAuthorizationSettingsAsync(settings with { Templates = [.. settings.Templates, role] }, settings.Revision, default);
        await projects.CreateUserAsync(new(Guid.NewGuid(), "opl-import-viewer", "只读验收账号", "test", UserRole.Engineer, true,
            RoleCode: role.RoleCode, CompanyId: company), default);
        SignIn(client, "opl-import-viewer", "Engineer");
        using var unauthorised = await Upload(client, path, root.Code, "", rows);
        Assert.Equal(HttpStatusCode.Forbidden, unauthorised.StatusCode);
        SignIn(client, "admin", "Administrator");
        using var wrongWorkbook = await Upload(client, path, "OTHER-PROJECT", "", rows);
        Assert.Equal(HttpStatusCode.BadRequest, wrongWorkbook.StatusCode);
        using var wrongScope = await Upload(client, $"/api/projects/{child.Id}/opl/import", root.Code, child.Code,
            [new() { ["B"] = "项目整体", ["E"] = "子项目不能导入项目整体" }]);
        Assert.True(wrongScope.IsSuccessStatusCode, await wrongScope.Content.ReadAsStringAsync());
        Assert.False((await wrongScope.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("canCommit").GetBoolean());

        using var unresolved = await Upload(client, path, root.Code, "", [new() { ["A"] = "99999", ["E"] = "不存在的序号" }]);
        Assert.True(unresolved.IsSuccessStatusCode, await unresolved.Content.ReadAsStringAsync());
        var invalid = await unresolved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(invalid.GetProperty("canCommit").GetBoolean());
        using var rejected = await client.PostAsync($"{path}/{invalid.GetProperty("previewId").GetGuid()}/commit", null);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        using var preview = await Upload(client, path, root.Code, "", rows);
        Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        var body = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("canCommit").GetBoolean());
        Assert.Equal(new[] { "skip", "add" }, body.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("state").GetString()));
        Assert.Single(await issues.ListAsync(root.Id, default));

        var commitPath = $"{path}/{body.GetProperty("previewId").GetGuid()}/commit";
        var results = await Task.WhenAll(client.PostAsync(commitPath, null), client.PostAsync(commitPath, null));
        foreach (var result in results)
        {
            using (result)
            {
                Assert.True(result.IsSuccessStatusCode, await result.Content.ReadAsStringAsync());
                var saved = await result.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(1, saved.GetProperty("added").GetInt32());
                Assert.Equal(1, saved.GetProperty("skipped").GetInt32());
            }
        }
        var imported = await issues.ListAsync(root.Id, default);
        Assert.Equal(2, imported.Count);
        Assert.Equal("原有问题", imported.Single(issue => issue.Id == original.Id).Description);
        var newIssue = imported.Single(issue => issue.Id != original.Id);
        Assert.Equal(child.Id, newIssue.RelatedProjectId);
        Assert.Equal(original.Number + 1, newIssue.Number);
        Assert.Equal("待处理", newIssue.Status);
        Assert.Equal("普通", newIssue.Priority);
        Assert.Equal("admin", newIssue.CreatedBy);
        Assert.Equal("新问题\n现场记录", newIssue.Description);
        Assert.Equal(new DateOnly(2026, 12, 26), newIssue.DueDate);
        Assert.Equal(new DateOnly(2026, 12, 28), newIssue.ExpectedCompletionDate);
    }

    private static void SignIn(HttpClient client, string username, string role)
    {
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, username), new(ClaimTypes.Role, role)],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, string path, string main, string child, Dictionary<string, string>[] data)
    {
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XElement Row(int line, IDictionary<string, string> values) => new(ns + "row", new XAttribute("r", line),
            values.Select(cell => new XElement(ns + "c", new XAttribute("r", cell.Key + line), new XAttribute("t", "inlineStr"),
                new XElement(ns + "is", new XElement(ns + "t", cell.Value)))));
        string[] headers = ["序号", "子项目", "优先级", "实施状态", "问题描述", "附件", "解决措施", "需求日期", "负责人", "完成日期", "提交日期", "提交人", "预计完成日期"];
        var sheet = new XElement(ns + "worksheet", new XElement(ns + "sheetData",
            Row(3, new Dictionary<string, string> { ["A"] = "主项目号", ["B"] = main }),
            Row(4, new Dictionary<string, string> { ["A"] = "子项目号", ["B"] = child }),
            Row(7, headers.Select((text, i) => (text, key: ((char)('A' + i)).ToString())).ToDictionary(cell => cell.key, cell => cell.text)),
            data.Select((row, i) => Row(i + 8, row))));
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(archive.CreateEntry("xl/worksheets/sheet1.xml").Open())) sheet.Save(writer);
        using var upload = new MultipartFormDataContent();
        upload.Add(new ByteArrayContent(bytes.ToArray()), "file", "OPL测试.xlsx");
        return await client.PostAsync($"{path}/preview", upload);
    }
}
