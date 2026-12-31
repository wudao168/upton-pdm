using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Xunit.Abstractions;

namespace Upton.Pdm.Api.Tests;

public sealed class ElectricalDrawingReleaseApiTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Drawing_release_freezes_approved_file_and_completes_only_the_matching_plan()
    {
        await using var factory = new PdmApiFactory();
        using var admin = As("admin");
        using var terminal = As("electrical-terminal");
        using var viewer = As("viewer");
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var projects = scope.ServiceProvider.GetRequiredService<IProjectPlanningRepository>();
        var files = scope.ServiceProvider.GetRequiredService<IProjectFileRepository>();
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var type = Guid.Parse("c0046500-0000-0000-0000-000000000001");
        var project = await repository.CreateNumberedProjectAsync(new(company, "P", 2, type, "电气图纸发布测试", null,
            new(2026, 10, 1), 1, "admin", factory.VaultRoot, Path.Combine(factory.VaultRoot, "release")), default);
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), "electrical-terminal", "标准化主管测试",
            "unused", UserRole.Approver, true, RoleCode: nameof(UserRole.Approver), CompanyId: company), default);
        await ApiTestAuthorization.GrantRoleAsync(repository, nameof(UserRole.Approver),
            AuthorizationActions.BusinessNotifications, PermissionCodes.ProjectContentView);
        var systemSettings = (await admin.GetFromJsonAsync<PdmSystemSettings>("/api/system-settings"))!;
        var drawingWorkflow = systemSettings.ApprovalWorkflows.ElectricalDrawing!;
        const string copyMessage = "电气图纸终审已通过";
        var savedSettings = await admin.PutAsJsonAsync("/api/system-settings", systemSettings with
        {
            ApprovalWorkflows = systemSettings.ApprovalWorkflows with
            {
                ElectricalDrawing = drawingWorkflow with { Steps = [drawingWorkflow.Steps[0], drawingWorkflow.Steps[1] with
                {
                    CopyOnApproval = new("User", "electrical-terminal", copyMessage)
                }] }
            }
        });
        Assert.True(savedSettings.IsSuccessStatusCode, await savedSettings.Content.ReadAsStringAsync());
        var sourceFolder = (await repository.FindProjectFolderByKeyAsync(project.Id, "electrical", default))!;
        Directory.CreateDirectory(factory.VaultRoot);
        using var document = new PdfSharp.Pdf.PdfDocument();
        document.AddPage();
        document.AddPage();
        var data = new PdfSharp.Pdf.PdfDictionary(document);
        data.CreateStream(new byte[2 * 1024 * 1024]);
        document.Internals.AddObject(data);
        document.Internals.Catalog.Elements["/TestPayload"] = data;
        using var pdf = new MemoryStream();
        document.Save(pdf, false);
        var original = pdf.ToArray();
        async Task<ProjectFileVersion> SaveDrawing(string storageName, byte[] content)
        {
            await File.WriteAllBytesAsync(Path.Combine(factory.VaultRoot, storageName), content);
            var saved = await files.AddVersionAsync(new(Guid.NewGuid(), project.Id, sourceFolder.Id, "电气图纸.pdf",
                factory.VaultRoot, storageName, content.Length, Convert.ToHexString(SHA256.HashData(content)), DateTimeOffset.UtcNow),
                "admin", null, default);
            return saved.CurrentVersion!;
        }
        var version = await SaveDrawing("electrical-v1.pdf", original);
        var path = $"/api/projects/{project.Id}/electrical-drawing-releases";
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(path)).StatusCode);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.Contains(settings.Templates, template => template.RoleCode == "HardwareEngineer"
            && template.Grants.Any(grant => grant.Permission == ElectricalDrawingReleasePermissions.Submit));
        var invalid = await admin.PostAsJsonAsync(path, new { versionIds = new[] { Guid.NewGuid() } });
        Assert.True(invalid.StatusCode == HttpStatusCode.Conflict, await invalid.Content.ReadAsStringAsync());
        var clock = Stopwatch.StartNew();
        var created = await admin.PostAsJsonAsync(path, new { versionIds = new[] { version.Id } });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var publishedDrawingsPath = $"{path}/{id}/drawings";
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(publishedDrawingsPath)).StatusCode);
        var draftElapsed = clock.ElapsedMilliseconds;
        clock.Restart();
        var submitted = await admin.PostAsJsonAsync($"{path}/{id}/submit", new { });
        Assert.True(submitted.IsSuccessStatusCode, await submitted.Content.ReadAsStringAsync());
        var submitElapsed = clock.ElapsedMilliseconds;
        var package = (await repository.FindReleasePackageAsync(id, default))!;
        Assert.Equal(ReleasePackageState.Approval, package.State);
        Assert.Equal(new[] { ApprovalStage.HardwareEngineer, ApprovalStage.StandardizationSupervisor }, package.ApprovalTasks.Select(task => task.Stage));
        Assert.Equal("admin", package.ApprovalTasks[0].DecisionBy);
        Assert.Equal("electrical-terminal", Assert.Single(package.ApprovalTasks[1].Participants!.CopyOnApproval!.Recipients));
        Assert.DoesNotContain(await repository.ListUserNotificationsAsync("electrical-terminal", 50, default),
            notice => notice.ReleasePackageId == id && notice.Category == "ApprovalNodeCopy");
        Assert.Null(await projects.FindPlanAsync(project.Id, default));
        var approval = $"/api/electrical-approval-tasks/{package.ApprovalTasks[1].Id}";
        await SaveDrawing("electrical-v2.pdf", Encoding.UTF8.GetBytes("%PDF-1.4\n% electrical drawing V2"));
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(approval)).StatusCode);
        var review = (await terminal.GetFromJsonAsync<System.Text.Json.JsonElement>(approval)).GetProperty("approvalProgress");
        Assert.Equal(2, review.GetArrayLength());
        Assert.Equal("approved", review[0].GetProperty("status").GetString());
        Assert.False(review[0].GetProperty("signedByMe").GetBoolean());
        Assert.True(review[1].GetProperty("myTurn").GetBoolean());
        Assert.False(review[1].TryGetProperty("assignee", out _));
        Assert.False(review[1].TryGetProperty("id", out _));
        var summary = (await admin.GetFromJsonAsync<System.Text.Json.JsonElement>(path)).GetProperty("packages")[0].GetProperty("approvalProgress");
        Assert.True(summary[0].GetProperty("signedByMe").GetBoolean());
        Assert.False(summary[1].GetProperty("myTurn").GetBoolean());
        Assert.Equal("current", summary[1].GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await terminal.GetAsync($"{approval}/drawings/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(original, await terminal.GetByteArrayAsync($"{approval}/drawings/{version.Id}"));
        var revoked = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(template => template.RoleCode != nameof(UserRole.Approver) ? template
                : template with { Grants = template.Grants.Where(grant => grant.Permission != ElectricalDrawingReleasePermissions.Final).ToArray() }).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await terminal.PostAsJsonAsync($"{approval}/decision", new { decision = "Approved" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await terminal.GetAsync(approval)).StatusCode);
        Assert.DoesNotContain((await repository.GetAuthorizationSettingsAsync(default)).Templates
            .Single(template => template.RoleCode == nameof(UserRole.Approver)).Grants,
            grant => grant.Permission == ElectricalDrawingReleasePermissions.Final);
        await repository.SaveAuthorizationSettingsAsync(settings with { Revision = revoked.Revision }, revoked.Revision, default);

        var now = DateTimeOffset.UtcNow;
        var date = DateOnly.FromDateTime(now.LocalDateTime);
        var task = new ProjectPlanTask(Guid.NewGuid(), "电气图纸发布", ProjectPlanStage.Design, null, 1, date, date,
            null, null, null, null, 0, ProjectPlanTaskStatus.NotStarted, [], 1, true, true, 1);
        await projects.SavePlanAsync(new(Guid.NewGuid(), project.Id, Guid.NewGuid(), "测试", ProjectPlanStage.Design,
            null, null, date, date, date, 0, [task], "admin", now, "admin", now, 0)
            { ApprovalStatus = ProjectPlanApprovalStatus.Approved }, null, null, default);
        clock.Restart();
        await ReleaseReviewTestClient.ViewAsync(terminal,package.ApprovalTasks[1].Id);
        var decision = await terminal.PostAsJsonAsync($"{approval}/decision", new { decision = "Approved", comment = "图纸已核对" });
        Assert.True(decision.StatusCode == HttpStatusCode.NoContent, await decision.Content.ReadAsStringAsync());
        Assert.Equal(copyMessage, Assert.Single(await repository.ListUserNotificationsAsync("electrical-terminal", 50, default),
            notice => notice.ReleasePackageId == id && notice.Category == "ApprovalNodeCopy").Content);
        var deadline = DateTime.UtcNow.AddSeconds(12);
        ProjectPlanTask completed;
        ReleasePackage published;
        do
        {
            published = (await repository.FindReleasePackageAsync(id, default))!;
            completed = (await projects.FindPlanAsync(project.Id, default))!.Tasks.Single();
            if (published.State == ReleasePackageState.Published && completed.CompletionPercent == 100
                || published.State == ReleasePackageState.PublishFailed) break;
            await Task.Delay(25);
        } while (DateTime.UtcNow < deadline);
        output.WriteLine($"1 PDF, {original.Length} bytes. Draft {draftElapsed} ms, submit and freeze {submitElapsed} ms, final decision through archive and plan writeback {clock.ElapsedMilliseconds} ms.");
        Assert.True(published.State == ReleasePackageState.Published, $"{published.State}: {published.PublishError}");
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(published.PublishedPath!, version.FileName)));
        var releaseFolder = (await repository.FindProjectFolderByKeyAsync(project.Id, "electrical.release", default))!;
        var archived = Assert.Single(await files.ListAsync(project.Id, releaseFolder.Id, false, default));
        var firstVersion = archived.CurrentVersion!;
        var newer = Encoding.UTF8.GetBytes("%PDF-1.4\n% newer published electrical drawing");
        await File.WriteAllBytesAsync(Path.Combine(factory.VaultRoot, "newer-archive.pdf"), newer);
        await files.ArchiveReleaseAsync(project.Id, releaseFolder.Id, factory.VaultRoot, "another-release",
            [new(version.FileName, "newer-archive.pdf", newer.Length, Convert.ToHexString(SHA256.HashData(newer)))],
            "admin", firstVersion.UploadedAt.AddMinutes(1), default);
        var contentPath = $"/api/projects/{project.Id}/files/{archived.Id}";
        Assert.Equal(newer, await admin.GetByteArrayAsync(contentPath + "/preview"));
        clock.Restart();
        var located = await admin.GetFromJsonAsync<JsonElement>(publishedDrawingsPath);
        var lookupElapsed = clock.ElapsedMilliseconds;
        Assert.Equal(releaseFolder.Id, located.GetProperty("folderId").GetGuid());
        Assert.Equal(firstVersion.Id, Assert.Single(located.GetProperty("files").EnumerateArray()).GetProperty("currentVersion").GetProperty("id").GetGuid());
        Assert.Equal(original, await admin.GetByteArrayAsync(contentPath + $"/preview?versionId={firstVersion.Id}"));
        Assert.Equal(original, await admin.GetByteArrayAsync(contentPath + $"/content?versionId={firstVersion.Id}&download=true"));
        output.WriteLine($"Published drawing lookup {lookupElapsed} ms for 1 PDF with 2 archived versions.");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(publishedDrawingsPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{path}/{Guid.NewGuid()}/drawings")).StatusCode);

        const string consumer = "electrical-drawing-consumer";
        const string consumerRole = "electrical-drawing-consumer-role";
        using var reader = As(consumer);
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), consumer, "电气图纸使用部门测试",
            "unused", UserRole.ProductionViewer, true, RoleCode: consumerRole, CompanyId: company), default);
        var viewPermissions = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("files"),
            ProjectCenterPermissions.Tab("release"), "project.file.view", ElectricalDrawingReleasePermissions.View, AuthorizationActions.FolderView };
        var config = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(config with { Templates = [.. config.Templates,
            new AuthorizationTemplate(consumerRole, "电气图纸使用部门", "", viewPermissions.Select(permission => new AuthorizationGrant(permission, ["company"])).ToArray()) { RoleCode = consumerRole }] }, config.Revision, default);
        await repository.SetProjectFolderPermissionsAsync(project.Id, releaseFolder.Id,
            [new(FolderPrincipalType.User, consumer, FolderAccess.View)], "admin", UserRole.Administrator, default);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync(publishedDrawingsPath)).StatusCode);
        Assert.Equal(original, await reader.GetByteArrayAsync(contentPath + $"/preview?versionId={firstVersion.Id}"));
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync(contentPath + $"/content?versionId={firstVersion.Id}&download=true")).StatusCode);
        await repository.SetProjectFolderPermissionsAsync(project.Id, releaseFolder.Id,
            [new(FolderPrincipalType.User, consumer, FolderAccess.None)], "admin", UserRole.Administrator, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync(publishedDrawingsPath)).StatusCode);
        Assert.False((await reader.GetAsync(contentPath + $"/preview?versionId={firstVersion.Id}")).IsSuccessStatusCode);
        Assert.Equal(100, completed.CompletionPercent);
        Assert.Equal(date, completed.ActualFinish);
        Assert.Equal(HttpStatusCode.Forbidden, (await terminal.GetAsync(approval)).StatusCode);

        HttpClient As(string username)
        {
            var client = factory.CreateClient();
            var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, username), new(ClaimTypes.Role, nameof(UserRole.Engineer))],
                expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
            client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
            return client;
        }
    }
}
