using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectDetailsExportApiTests
{
    [Fact]
    public async Task ExportIncludesAuthorizedFamiliesAndRechecksPermissionOnEveryDownload()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        var companies = (await repository.GetOrganizationDirectoryAsync(default)).Organizations;
        var company = companies[0].Id;
        var customer = (await repository.ListCustomersAsync(true, default))[0].Id;
        const string actor = "project-details-exporter";
        const string role = "project-details-export-test";
        const string password = "ProjectExportTest123";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "项目明细测试员", passwords.Hash(password),
            UserRole.Engineer, true, RoleCode: role, CompanyId: company), default);
        async Task<Project> Create(string name, Guid organization) => await repository.CreateNumberedProjectAsync(
            new(organization, "P", 2, customer, name, null, new(2026, 12, 23), 1, actor, factory.VaultRoot,
                Path.Combine(factory.VaultRoot, "release")), default);

        var main = await Create("主项目明细样本", company);
        await repository.SetMainProjectStaffingAsync(main.Id, new(actor, [], []), actor, default);
        var child = await repository.CreateSubprojectAsync(new(main.Id, "=子项目明细样本", null, 2), default);
        var unselected = await Create("未选项目", company);
        var outsideCompany = await Create("其他公司项目", companies[1].Id);
        var current = await repository.GetAuthorizationSettingsAsync(default);
        var view = new AuthorizationGrant[] { new(PermissionCodes.ProjectView, ["company"]), new(PermissionCodes.ProjectContentView, ["company"]) };
        var template = new AuthorizationTemplate(role, "项目导出验收", "", view, role);
        var settings = await repository.SaveAuthorizationSettingsAsync(current with { Templates = [template] }, current.Revision, default);
        const string path = "/api/projects/details/export";
        Task<HttpResponseMessage> Export(params Guid[] ids) => client.PostAsJsonAsync(path, new { mainProjectIds = ids });
        using (var anonymous = await Export(main.Id)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = actor, password });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        using (var denied = await Export(main.Id)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var allowed = template with { Grants = [..view, new(ProjectCenterPermissions.Export, ["company"])] };
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [allowed] }, settings.Revision, default);
        using (var empty = await Export()) Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        using (var childOnly = await Export(child.Id)) Assert.Equal(HttpStatusCode.Forbidden, childOnly.StatusCode);
        using (var otherCompany = await Export(main.Id, outsideCompany.Id)) Assert.Equal(HttpStatusCode.Forbidden, otherCompany.StatusCode);

        using var download = await Export(main.Id, main.Id);
        Assert.True(download.IsSuccessStatusCode, await download.Content.ReadAsStringAsync());
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", download.Content.Headers.ContentType?.MediaType);
        Assert.Matches($@"^{main.Code}_项目明细_\d{{4}}-\d{{2}}-\d{{2}}\.xlsx$", download.Content.Headers.ContentDisposition!.FileNameStar!);
        using var zip = new ZipArchive(await download.Content.ReadAsStreamAsync());
        using var sheet = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var rows = XDocument.Load(sheet).Descendants(ns + "row").Skip(7)
            .Select(row => row.Elements(ns + "c").Select(cell => cell.Value).ToArray()).ToArray();
        Assert.Collection(rows, parent =>
        {
            Assert.Equal(main.Code, parent[0]);
            Assert.Equal("主项目", parent[2]);
            Assert.Equal(main.Code, parent[3]);
            Assert.Equal("项目明细测试员", parent[10]);
            Assert.Equal("2026-12-23", parent[13]);
        }, subproject =>
        {
            Assert.Equal(main.Code, subproject[0]);
            Assert.Equal(main.Code, subproject[1]);
            Assert.Equal("子项目", subproject[2]);
            Assert.Equal(child.Code, subproject[3]);
            Assert.Equal("=子项目明细样本", subproject[4]);
            Assert.Equal("2", subproject[14]);
        });
        Assert.NotNull(zip.GetEntry("xl/media/uplm-company-logo.png"));

        using var batch = await Export(main.Id, unselected.Id);
        Assert.True(batch.IsSuccessStatusCode);
        Assert.StartsWith("多项目_项目明细_", batch.Content.Headers.ContentDisposition!.FileNameStar);
        var scoped = new AuthorizationTemplate("export-one-family", "指定项目导出", "",
            [new(ProjectCenterPermissions.Export, ["company"])], ProjectAssignable: true);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [template, scoped],
            Assignments = [new(Guid.NewGuid(), actor, scoped.Key, company, "project", main.Id)]
        }, settings.Revision, default);
        using (var authorized = await Export(main.Id)) Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
        using (var otherProject = await Export(unselected.Id)) Assert.Equal(HttpStatusCode.Forbidden, otherProject.StatusCode);
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [template], Assignments = [] }, settings.Revision, default);
        using (var revoked = await Export(main.Id)) Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
    }
}
