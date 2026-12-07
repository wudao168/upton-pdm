using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ServerStorageApiTests
{
    [Fact]
    public void FreshInstallDefaults_SeparateMachineWorkAndBusinessRoots()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-fresh-profile");
        var business = Path.Combine(root, "Business");
        var programData = Path.Combine(root, "ProgramData");
        var machine = Path.Combine(programData, "UPTON-PLM");
        var backup = Path.Combine(root, "Backups");
        var defaults = FreshServerStorageDefaults.Create(business, backup, programData);

        Assert.Equal(Path.Combine(business, "Vault"), defaults.VaultRoot);
        Assert.Equal(Path.Combine(business, "Release"), defaults.ReleaseRoot);
        Assert.Equal(Path.Combine(business, "MaterialAttachments"), defaults.MaterialAttachmentRoot);
        Assert.Equal(Path.Combine(business, "StandardStructures"), defaults.StandardStructureRoot);
        Assert.Equal(defaults.VaultRoot, defaults.Settings.ProjectFileRoot);
        Assert.Equal(defaults.VaultRoot, defaults.Settings.OplAttachmentRoot);
        Assert.Equal(defaults.VaultRoot, defaults.Settings.LegacyOplAttachmentRoot);
        Assert.Equal(Path.Combine(business, "ProgramTemplates"), defaults.Settings.ProgramTemplateRoot);
        Assert.Equal(Path.Combine(machine, "Work", "Uploads"), defaults.Settings.UploadTempRoot);
        Assert.Equal(Path.Combine(machine, "Work", "BrowserCadArchives"), defaults.Settings.BrowserCadArchiveRoot);
        Assert.Equal(Path.Combine(machine, "Work", "Conversion"), defaults.Settings.ConversionWorkRoot);
        Assert.Equal(Path.Combine(machine, "Logs", "Clients"), defaults.Settings.ClientLogRoot);
        Assert.True(defaults.Settings.UsesFixedRuntimeDirectories);
        Assert.Equal(backup, defaults.Settings.BackupRoot);
        Assert.Empty(defaults.Settings.HistoricalRoots);
        Assert.Empty(defaults.Settings.DatabaseDataTarget);
        Assert.Empty(defaults.Settings.SecretsTarget);
        Assert.Empty(defaults.Settings.PreviewAgentWorkTarget);
        Assert.Empty(FreshServerStorageDefaults.Create(business, null, programData).Settings.BackupRoot);
    }

    [Fact]
    public void FreshInstallDefaults_RejectUnsafeRootLayouts()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-fresh-profile");
        var programData = Path.Combine(root, "ProgramData");
        var business = Path.Combine(root, "Business");
        Assert.Throws<PdmRuleException>(() => FreshServerStorageDefaults.Create(null, null, programData));
        Assert.Throws<PdmRuleException>(() => FreshServerStorageDefaults.Create("relative", null, programData));
        Assert.Throws<PdmRuleException>(() => FreshServerStorageDefaults.Create(Path.Combine(root, "wwwroot", "files"), null, programData));
        Assert.Throws<PdmRuleException>(() => FreshServerStorageDefaults.Create(programData, null, programData));
        Assert.Throws<PdmRuleException>(() => FreshServerStorageDefaults.Create(business, Path.Combine(business, "backups"), programData));
        Assert.Throws<PdmRuleException>(() => FreshServerStorageDefaults.Create(business, root, programData));
    }

    [Fact]
    public async Task Settings_FreshRuntimeDirectoriesAreFixedWhileBusinessSettingsRemainEditable()
    {
        const string route = "/api/system-settings/storage";
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authorize(client, "admin", "Administrator");
        var original = (await client.GetFromJsonAsync<View>(route))!.Settings;
        var store = factory.Services.GetRequiredService<ServerStorageSettingsStore>();
        var fixedSettings = await store.SaveAsync(original with { UsesFixedRuntimeDirectories = true }, original.Version, default);
        var target = Path.Combine(Path.GetTempPath(), "pdm-fresh-fixed-roots");
        var untrusted = fixedSettings with { UsesFixedRuntimeDirectories = false };

        foreach (var change in new[]
        {
            untrusted with { UploadTempRoot = target }, untrusted with { BrowserCadArchiveRoot = target },
            untrusted with { ConversionWorkRoot = target }, untrusted with { ClientLogRoot = target }
        })
        {
            using var blocked = await client.PutAsJsonAsync(route, change);
            Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
            Assert.Contains("首装配置固定", await blocked.Content.ReadAsStringAsync());
        }

        using var save = await client.PutAsJsonAsync(route, untrusted with { ProgramTemplateRoot = target });
        save.EnsureSuccessStatusCode();
        var settings = (await save.Content.ReadFromJsonAsync<View>())!.Settings;
        Assert.True(settings.UsesFixedRuntimeDirectories);
        Assert.Equal(target, settings.ProgramTemplateRoot);
        Assert.Equal(fixedSettings.UploadTempRoot, settings.UploadTempRoot);
        Assert.Equal(fixedSettings.BrowserCadArchiveRoot, settings.BrowserCadArchiveRoot);
        Assert.Equal(fixedSettings.ConversionWorkRoot, settings.ConversionWorkRoot);
        Assert.Equal(fixedSettings.ClientLogRoot, settings.ClientLogRoot);
    }

    [Fact]
    public async Task FreshInstallAccess_VerifiesOnlyFreshRuntimeAndBusinessDirectories()
    {
        await using var factory = new PdmApiFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var verifier = services.GetRequiredService<ServerStorageAdministration>();
        await Assert.ThrowsAsync<PdmRuleException>(() => verifier.VerifyFreshInstallAccessAsync(default));
        var root = Path.Combine(Path.GetTempPath(), "pdm-fresh-probe-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(root, "backup");
        var defaults = FreshServerStorageDefaults.Create(Path.Combine(root, "business"), backup, Path.Combine(root, "machine"));
        var store = services.GetRequiredService<ServerStorageSettingsStore>();
        var original = (await store.ReadAsync(default))!;
        await store.SaveAsync(defaults.Settings, original.Version, default);
        var repository = services.GetRequiredService<IPdmRepository>();
        var system = await repository.GetSystemSettingsAsync(default);
        await repository.UpdateSystemSettingsAsync(system with
        {
            VaultRoot = defaults.VaultRoot, ReleaseRoot = defaults.ReleaseRoot, MaterialAttachmentRoot = defaults.MaterialAttachmentRoot
        }, default);
        services.GetRequiredService<IOptions<PdmStorageOptions>>().Value.StandardStructureRoot = defaults.StandardStructureRoot;

        try
        {
            await verifier.VerifyFreshInstallAccessAsync(default);
            foreach (var path in new[]
            {
                defaults.VaultRoot, defaults.ReleaseRoot, defaults.MaterialAttachmentRoot, defaults.StandardStructureRoot,
                defaults.Settings.ProgramTemplateRoot, defaults.Settings.UploadTempRoot, defaults.Settings.BrowserCadArchiveRoot,
                defaults.Settings.ConversionWorkRoot, defaults.Settings.ClientLogRoot
            }) Assert.Empty(Directory.EnumerateFileSystemEntries(path));
            Assert.False(Directory.Exists(backup));

            Directory.Delete(defaults.StandardStructureRoot);
            await File.WriteAllTextAsync(defaults.StandardStructureRoot, "占用目录的文件");
            var error = await Assert.ThrowsAsync<IOException>(() => verifier.VerifyFreshInstallAccessAsync(default));
            Assert.Contains("标准结构", error.Message);
            Assert.Empty(Directory.GetDirectories(root, ".uplm-install-*", SearchOption.AllDirectories));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ChangingPhysicalUploadRoot_PreservesProjectFolderTreeAndFileOwnership()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authorize(client, "admin", "Administrator");
        var projectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var before = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/folders");
        var folder = before.EnumerateArray().First(f => f.GetProperty("purpose").ValueKind == JsonValueKind.Number
            ? f.GetProperty("purpose").GetInt32() == (int)ProjectFolderPurpose.Standard : f.GetProperty("purpose").GetString() == "Standard");
        var folderId = folder.GetProperty("id").GetGuid();
        var settings = (await client.GetFromJsonAsync<View>("/api/system-settings/storage"))!.Settings;
        var target = Path.Combine(Path.GetTempPath(), "pdm-project-root-" + Guid.NewGuid().ToString("N"));
        try
        {
            (await client.PutAsJsonAsync("/api/system-settings/storage", settings with { ProjectFileRoot = target })).EnsureSuccessStatusCode();
            var after = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/folders");
            Assert.Equal(before.GetRawText(), after.GetRawText());
            var bytes = "project-file-root-test"u8.ToArray();
            var upload = await client.PostAsJsonAsync($"/api/projects/{projectId}/folders/{folderId}/file-uploads",
                new { fileName = "客户资料.pdf", totalLength = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
            upload.EnsureSuccessStatusCode();
            var session = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            (await client.PutAsync($"/api/project-file-uploads/{session}/chunks/0", new ByteArrayContent(bytes))).EnsureSuccessStatusCode();
            var complete = await client.PostAsJsonAsync($"/api/project-file-uploads/{session}/complete", new { comment = "目录与物理根路径分离验证" });
            complete.EnsureSuccessStatusCode();
            var file = await complete.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(folderId, file.GetProperty("folderId").GetGuid());
            Assert.Single(Directory.GetFiles(target, "客户资料.pdf", SearchOption.AllDirectories));
            var downloaded = await client.GetByteArrayAsync($"/api/projects/{projectId}/files/{file.GetProperty("id").GetGuid()}/content");
            Assert.Equal(bytes, downloaded);
        }
        finally
        {
            if (Directory.Exists(target))
            {
                foreach (var file in Directory.GetFiles(target, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(target, true);
            }
        }
    }

    [Fact]
    public async Task Settings_PreserveHistoricalRootsAndLeaveBackupUnconfigured()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authorize(client, "admin", "Administrator");
        var original = (await client.GetFromJsonAsync<View>("/api/system-settings/storage"))!.Settings;
        Assert.False(original.UsesFixedRuntimeDirectories);
        var target = Path.Combine(Path.GetTempPath(), "pdm-storage-api-" + Guid.NewGuid().ToString("N"));
        var response = await client.PutAsJsonAsync("/api/system-settings/storage", original with
        {
            ProgramTemplateRoot = Path.Combine(target, "templates"), UploadTempRoot = Path.Combine(target, "uploads"),
            OplAttachmentRoot = Path.Combine(target, "opl"), HistoricalRoots = new Dictionary<string, string[]>(),
            DatabaseDataTarget = Path.Combine(target, "database"), SecretsTarget = Path.Combine(target, "keys")
        });
        response.EnsureSuccessStatusCode();
        var saved = (await response.Content.ReadFromJsonAsync<View>())!.Settings;
        Assert.Equal("", saved.BackupRoot);
        Assert.False(saved.UsesFixedRuntimeDirectories);
        Assert.Equal(original.LegacyOplAttachmentRoot, saved.LegacyOplAttachmentRoot);
        Assert.Contains(original.ProgramTemplateRoot, saved.HistoricalRoots["programTemplates"]);
        Assert.Contains(original.UploadTempRoot, saved.HistoricalRoots["uploads"]);
        Assert.False(Directory.Exists(target)); // Saving is configuration, never a migration or a backup.
        var stale = await client.PutAsJsonAsync("/api/system-settings/storage", original);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var plan = await client.GetFromJsonAsync<Plan>("/api/system-settings/storage/backup-plan");
        Assert.Equal("", plan!.BackupRoot);
        Assert.Contains("待确认", plan.Message);
        Assert.Contains(plan.Sources, s => s.Path.Equals(original.ProgramTemplateRoot, StringComparison.OrdinalIgnoreCase));
        var active = factory.Services.GetRequiredService<IOptions<PdmStorageOptions>>().Value;
        Assert.Equal(saved.ProgramTemplateRoot, active.ProgramTemplateRoot);
    }

    [Fact]
    public async Task Settings_RejectBackupInsideArchiveAndForbidUnprivilegedAccess()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authorize(client, "admin", "Administrator");
        var settings = (await client.GetFromJsonAsync<View>("/api/system-settings/storage"))!.Settings;
        var response = await client.PutAsJsonAsync("/api/system-settings/storage", settings with { BackupRoot = Path.Combine(settings.ProgramTemplateRoot, "backup") });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("备份目标", await response.Content.ReadAsStringAsync());
        Authorize(client, "engineer", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/system-settings/storage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/system-settings/storage/backup-plan")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/system-settings/storage", settings)).StatusCode);
    }

    private static void Authorize(HttpClient client, string username, string role)
    {
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role)],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }
    private sealed record View(ServerStorageSettings Settings);
    private sealed record Plan(string BackupRoot, string Message, StorageBackupSource[] Sources);
}
