using System.Net;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ApiSmokeTests : IClassFixture<PdmApiFactory>
{
    private readonly HttpClient client;
    private readonly PdmApiFactory factory;

    public ApiSmokeTests(PdmApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    [Fact]
    public async Task U9SyncTimePoliciesPersistAndRequireSettingsPermission()
    {
        const string path = "/api/u9-sync-policy/procurement";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("viewer", "ProductionViewer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path + "/attempts")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var initial = await client.GetFromJsonAsync<U9SyncTimingPolicy>(path);
        Assert.NotNull(initial);
        Assert.Equal(360, initial.ActiveProjectDays);
        Assert.Equal(720, initial.OrdinaryProjectDays);
        Assert.Equal(new U9SyncSchedule("Daily", 1, At: new(2, 0)), initial.CompletedDocumentSchedule);
        var saved = initial with { ActiveProjectDays = 365, RequestTimeoutSeconds = 75,
            CompletedDocumentSchedule = new("Weekly", 2, 3, At: new(1, 35)),
            AutomaticStartProjectCode = "P702245", Schedule = new("Daily", 1, At: new(6, 5)) };
        var response = await client.PutAsJsonAsync(path, saved);
        response.EnsureSuccessStatusCode();
        Assert.Equal(saved, await client.GetFromJsonAsync<U9SyncTimingPolicy>(path));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PutAsJsonAsync(path, saved with { OrdinaryProjectDays = 364 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PutAsJsonAsync(path, saved with { CompletedDocumentSchedule = new("Daily", 0) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PutAsJsonAsync(path, saved with { AutomaticStartProjectCode = "P702245-1" })).StatusCode);
        Assert.Equal(saved, await client.GetFromJsonAsync<U9SyncTimingPolicy>(path));
        var preview = await client.GetFromJsonAsync<JsonElement>("/api/u9-procurement-sync/scope");
        Assert.Equal("P702245", preview.GetProperty("startProjectCode").GetString());
        Assert.True(preview.GetProperty("excludedByStartProject").GetInt32() >= 0);
        var store = factory.Services.GetRequiredService<IU9SyncAttemptStore>();
        var attempt = new U9SyncAttempt(Guid.NewGuid(), new("procurement", Lane: "ScheduledActive"),
            DateTimeOffset.UtcNow, null, "Running", true, 1, DateTimeOffset.UtcNow, null, []);
        await store.StartAsync(attempt, default);
        await store.CompleteAsync(attempt with { Status = "Succeeded", FinishedAt = DateTimeOffset.UtcNow,
            Stages = [new("请购", 46, 10, 2, 890)] }, default);
        var record = Assert.Single((await client.GetFromJsonAsync<U9SyncAttempt[]>(path + "/attempts"))!);
        Assert.Equal(10, Assert.Single(record.Stages).Rows);
        var collection = await client.GetFromJsonAsync<U9SyncTimingPolicy>("/api/u9-sync-policy/purchase-analysis");
        Assert.NotNull(collection);
        Assert.Equal(new U9SyncSchedule("Weekly", 1, At: new(3, 0)), collection.Schedule);
    }

    [Fact]
    public async Task NewReleaseCannotUseLegacyImplicitScopeOrEmptySelection()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = (await repository.ListProjectsAsync(default)).First();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var before = (await repository.ListReleasePackagesAsync(project.Id, default)).Count;
        var implicitScope = await client.PostAsJsonAsync("/api/release-packages", new CreateReleasePackageRequest(project.Id));
        Assert.Equal(HttpStatusCode.BadRequest, implicitScope.StatusCode);
        Assert.Contains("明确勾选", await implicitScope.Content.ReadAsStringAsync());
        var empty = await client.PostAsJsonAsync("/api/release-packages", new CreateReleasePackageRequest(project.Id, Scope: ReleaseScope.StandardFormal, SelectedBomItemIds: []));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(before, (await repository.ListReleasePackagesAsync(project.Id, default)).Count);
    }

    [Fact]
    public async Task ReadOnlyOpenManifestCanOmitMissingComponentWithoutGrantingAccess()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = Path.Combine(Path.GetTempPath(), "uplm-missing-open-" + Guid.NewGuid().ToString("N"));
        var versionPath = Path.Combine(directory, ".versions", "ROOT.SLDASM");
        Directory.CreateDirectory(Path.GetDirectoryName(versionPath)!);
        var bytes = Encoding.UTF8.GetBytes("archived assembly fixture");
        await File.WriteAllBytesAsync(versionPath, bytes);
        File.SetAttributes(versionPath, FileAttributes.ReadOnly);
        try
        {
            var companyId = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First(item => item.IsActive).Id;
            var passwords = factory.Services.GetRequiredService<IPasswordService>();
            const string password = "MissingFixture1";
            async Task<UserAccount> CreateUserAsync(UserRole role, string? roleCode = null)
            {
                var account = new UserAccount(Guid.NewGuid(), "qa-open-" + Guid.NewGuid().ToString("N"), "缺件查看验收",
                    passwords.Hash(password), role, true, RoleCode: roleCode, CompanyId: companyId);
                await ApiTestAuthorization.CreateUserAsync(repository, account, default);
                return account;
            }
            var admin = await CreateUserAsync(UserRole.Administrator);
            Project project;
            TenantContext.Set(new CurrentTenant(admin.Id, companyId, companyId, admin.Username, admin.EffectiveRoleCode, false, new HashSet<string>()));
            try { project = await ApiTestAuthorization.CreateProjectAsync(repository, new("QA-MISSING-OPEN", "缺件只读打开", "admin", directory, directory), "admin", default); }
            finally { TenantContext.Clear(); }
            var session = Guid.NewGuid();
            var root = await repository.RegisterDocumentAsync(new(project.Id, "ROOT", "总装", "ROOT.SLDASM", DocumentKind.Assembly), "admin", default);
            root = await repository.CheckoutAsync(root.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
            var missing = new DocumentReferenceNode(Guid.NewGuid(), null, "ROOT/MISSING-1", "MISSING.SLDPRT", "缺件",
                DocumentKind.Part, "Default", 1, ReferenceNodeStatus.Missing, null, null, []);
            var node = new DocumentReferenceNode(Guid.NewGuid(), root.Id, "ROOT", root.FileName, root.Name,
                DocumentKind.Assembly, "Default", 1, ReferenceNodeStatus.Normal, root.Revision, null, [missing]);
            var now = DateTimeOffset.UtcNow;
            await repository.CheckInVersionAsync(root.Id, "admin", session,
                new(new StoredFile(Path.Combine(".versions", "ROOT.SLDASM"), bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), now),
                    "缺件回归", new Dictionary<string, string?>(), new CadReferenceSnapshot(Guid.NewGuid(), project.Id, root.Id, now, "admin", node, new string('F', 64)), [], [], IsProjectRoot: true), default);
            var version = Assert.Single(await repository.ListDocumentVersionsAsync(root.Id, default));
            var url = $"/api/documents/{root.Id}/open-manifest";
            var readOnly = new { versionId = version.Id, allowMissingComponents = true };
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(url, readOnly)).StatusCode);
            async Task SignInAsync(UserAccount user)
            {
                client.DefaultRequestHeaders.Authorization = null;
                var response = await client.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password });
                response.EnsureSuccessStatusCode();
                var sessionToken = (await response.Content.ReadFromJsonAsync<LoginSessionResponse>())!.AccessToken;
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);
            }
            await SignInAsync(await CreateUserAsync(UserRole.ProductionViewer, "QA-No-Document-Access"));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url, readOnly)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url, new { forEdit = true, allowMissingComponents = true })).StatusCode);
            await SignInAsync(admin);
            foreach (var versionId in new Guid?[] { null, version.Id })
            {
                var response = await client.PostAsJsonAsync(url, new { versionId, allowMissingComponents = true });
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
                var manifest = (await response.Content.ReadFromJsonAsync<ControlledOpenManifest>())!;
                Assert.Equal(root.Id, Assert.Single(manifest.Files).DocumentId);
                Assert.Equal("MISSING.SLDPRT", Assert.Single(manifest.ReferenceIssues).FileName);
            }
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, new { versionId = version.Id })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, new { forEdit = true })).StatusCode);
            var edit = await client.PostAsJsonAsync(url, new { forEdit = true, allowMissingComponents = true });
            Assert.True(edit.IsSuccessStatusCode, await edit.Content.ReadAsStringAsync());
            var editManifest = (await edit.Content.ReadFromJsonAsync<ControlledOpenManifest>())!;
            Assert.Equal(root.Id, Assert.Single(editManifest.Files).DocumentId);
            Assert.Equal("MISSING.SLDPRT", Assert.Single(editManifest.ReferenceIssues).FileName);
            Assert.Null((await repository.FindDocumentAsync(root.Id, default))!.CheckedOutBy);
        }
        finally
        {
            File.SetAttributes(versionPath, FileAttributes.Normal);
            File.Delete(versionPath);
            Directory.Delete(Path.GetDirectoryName(versionPath)!);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Health_InMemoryHostDoesNotReportFixedPorts()
    {
        var health = await client.GetFromJsonAsync<HealthResponse>("/health");

        Assert.NotNull(health);
        Assert.Equal("ok", health.Status);
        Assert.Equal(0, health.ApiPort);
        Assert.Equal(0, health.MySqlPort);
    }

    [Fact]
    public async Task ArchiveBatchValidatesEveryFileBeforeCommitAndReturnsReplayReceipt()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = Path.Combine(Path.GetTempPath(), "pdm-atomic-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, ".versions"));
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("ATOMIC-" + Guid.NewGuid().ToString("N"), "整批接口", "admin", directory, directory), "admin", default);
        var root = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "ROOT", "ROOT", "ROOT.SLDASM", DocumentKind.Assembly), "admin", default);
        var part = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "PART", "PART", "PART.SLDPRT", DocumentKind.Part), "admin", default);
        var session = Guid.NewGuid();
        root = await repository.CheckoutAsync(root.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
        part = await repository.CheckoutAsync(part.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
        var child = new DocumentReferenceNode(Guid.NewGuid(), part.Id, "ROOT/PART", part.FileName, part.Name, part.Kind, "Default", 1, ReferenceNodeStatus.Normal, part.Revision, "admin", []);
        var parent = new DocumentReferenceNode(Guid.NewGuid(), root.Id, "ROOT", root.FileName, root.Name, root.Kind, "Default", 1, ReferenceNodeStatus.Normal, root.Revision, "admin", [child]);
        object FileRequest(PdmDocument document, DocumentReferenceNode node, bool isRoot, bool bad = false)
        {
            var bytes = Encoding.UTF8.GetBytes(document.FileName); var relative = ".versions/" + document.Id.ToString("N") + "-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(Path.Combine(directory, relative), bytes);
            File.SetAttributes(Path.Combine(directory, relative), FileAttributes.ReadOnly);
            return new { documentId = document.Id, request = new {
                projectId = project.Id, root = node, comment = "整批接口测试", storageRelativePath = relative, fileLength = bytes.Length,
                sha256 = bad ? new string('F', 64) : Convert.ToHexString(SHA256.HashData(bytes)), checkoutSessionId = session, isProjectRoot = isRoot,
                properties = new Dictionary<string, string?>()
            } };
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var invalid = await client.PostAsJsonAsync("/api/archive-batches", new { batchId = Guid.NewGuid(), checkoutSessionId = session,
            files = new[] { FileRequest(part, child, false), FileRequest(root, parent, true, true) } });
        Assert.False(invalid.IsSuccessStatusCode);
        Assert.Empty(await repository.ListDocumentVersionsAsync(part.Id, default));
        Assert.Empty(await repository.ListDocumentVersionsAsync(root.Id, default));
        var batch = Guid.NewGuid(); var payload = new { batchId = batch, checkoutSessionId = session,
            files = new[] { FileRequest(root, parent, true), FileRequest(part, child, false) } };
        var success = await client.PostAsJsonAsync("/api/archive-batches", payload); Assert.True(success.IsSuccessStatusCode, await success.Content.ReadAsStringAsync());
        var replay = await client.PostAsJsonAsync("/api/archive-batches", payload); replay.EnsureSuccessStatusCode();
        Assert.Single(await repository.ListDocumentVersionsAsync(part.Id, default));
        Assert.Single(await repository.ListDocumentVersionsAsync(root.Id, default));
        var receipt = await client.GetAsync("/api/archive-batches/" + batch); receipt.EnsureSuccessStatusCode();

        var savedParent = Assert.Single(await repository.ListDocumentVersionsAsync(root.Id, default));
        var savedChild = Assert.Single(await repository.ListDocumentVersionsAsync(part.Id, default));
        var nextSession = Guid.NewGuid();
        part = await repository.CheckoutAsync(part.Id, "admin", nextSession, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
        var newerBytes = Encoding.UTF8.GetBytes("new independent child geometry");
        var newerPath = Path.Combine(".versions", Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(Path.Combine(directory, newerPath), newerBytes);
        File.SetAttributes(Path.Combine(directory, newerPath), FileAttributes.ReadOnly);
        var now = DateTimeOffset.UtcNow;
        await repository.CheckInVersionAsync(part.Id, "admin", nextSession,
            new(new StoredFile(newerPath, newerBytes.Length, Convert.ToHexString(SHA256.HashData(newerBytes)), now),
                "只更新子件", new Dictionary<string, string?>(), new CadReferenceSnapshot(Guid.NewGuid(), project.Id, part.Id, now,
                    "admin", child with { Revision = part.Revision }, new string('F', 64)), [], []), default);
        var latestChild = (await repository.ListDocumentVersionsAsync(part.Id, default))[0];
        Assert.NotEqual(savedChild.Id, latestChild.Id);
        var openUrl = $"/api/documents/{root.Id}/open-manifest";
        var latestResponse = await client.PostAsJsonAsync(openUrl, new { useLatestModelReferences = true });
        Assert.True(latestResponse.IsSuccessStatusCode, await latestResponse.Content.ReadAsStringAsync());
        var latest = (await latestResponse.Content.ReadFromJsonAsync<ControlledOpenManifest>())!;
        Assert.True(latest.UsesLatestModelReferences);
        Assert.Equal(savedParent.Id, latest.RootVersionId);
        Assert.Equal(latestChild.Id, Assert.Single(latest.Files, file => file.DocumentId == part.Id).VersionId);
        var historicalResponse = await client.PostAsJsonAsync(openUrl, new { versionId = savedParent.Id, useLatestModelReferences = true });
        Assert.True(historicalResponse.IsSuccessStatusCode, await historicalResponse.Content.ReadAsStringAsync());
        var historical = (await historicalResponse.Content.ReadFromJsonAsync<ControlledOpenManifest>())!;
        Assert.False(historical.UsesLatestModelReferences);
        Assert.Equal(savedChild.Id, Assert.Single(historical.Files, file => file.DocumentId == part.Id).VersionId);
        Assert.Equal(savedParent.Id, Assert.Single(await repository.ListDocumentVersionsAsync(root.Id, default)).Id);
    }

    [Fact]
    public async Task HistoricalDrawingKeepsContextAssemblySeparateFromItsDirectModel()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = Path.Combine(Path.GetTempPath(), "pdm-drawing-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, ".versions"));
        var written = new List<string>();
        try
        {
            var project = await ApiTestAuthorization.CreateProjectAsync(repository,
                new("DRAWING-CONTEXT-" + Guid.NewGuid().ToString("N"), "工程图归档上下文验收", "admin", directory, directory), "admin", default);
            Task<PdmDocument> Register(string number, string fileName, DocumentKind kind) =>
                repository.RegisterDocumentAsync(new(project.Id, number, number, fileName, kind), "admin", default);
            DocumentReferenceNode Node(PdmDocument document, RevisionLabel? revision, params DocumentReferenceNode[] children) =>
                new(Guid.NewGuid(), document.Id, document.FileName, document.FileName, document.Name, document.Kind,
                    "Default", 1, ReferenceNodeStatus.Normal, revision, null, children);
            async Task<DocumentVersion> Save(PdmDocument document, string content, params DocumentReferenceNode[] children)
            {
                var session = Guid.NewGuid();
                var locked = await repository.CheckoutAsync(document.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
                var bytes = Encoding.UTF8.GetBytes(content);
                var relative = Path.Combine(".versions", Guid.NewGuid().ToString("N"));
                var path = Path.Combine(directory, relative);
                await File.WriteAllBytesAsync(path, bytes);
                written.Add(path);
                File.SetAttributes(path, FileAttributes.ReadOnly);
                var now = DateTimeOffset.UtcNow;
                await repository.CheckInVersionAsync(document.Id, "admin", session,
                    new(new StoredFile(relative, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), now), "历史版本引用验收",
                        new Dictionary<string, string?>(), new CadReferenceSnapshot(Guid.NewGuid(), project.Id, document.Id, now, "admin",
                            Node(document, locked.Revision, children), new string('C', 64)), [], []), default);
                return (await repository.ListDocumentVersionsAsync(document.Id, default)).First();
            }

            var environmentPart = await Register("SHARED", "SHARED.SLDPRT", DocumentKind.Part);
            var model = await Register("MODEL", "MODEL.SLDPRT", DocumentKind.Part);
            var assembly = await Register("CONTEXT", "CONTEXT.SLDASM", DocumentKind.Assembly);
            var drawing = await Register("DRAWING", "DRAWING.SLDDRW", DocumentKind.Drawing);
            var assemblyDrawing = await Register("ASSEMBLY-DRAWING", "ASSEMBLY-DRAWING.SLDDRW", DocumentKind.Drawing);
            var oldShared = await Save(environmentPart, "历史环境零件");
            var nextShared = await Save(environmentPart, "后续修改环境零件");
            Assert.NotEqual(oldShared.Id, nextShared.Id);
            var archivedAssembly = await Save(assembly, "保留旧快照的装配上下文",
                Node(environmentPart, oldShared.Revision) with { InstancePath = "CONTEXT/SHARED-1" },
                Node(environmentPart, nextShared.Revision) with { InstancePath = "CONTEXT/SHARED-2" });
            var context = Node(assembly, archivedAssembly.Revision) with
            {
                IsContextReference = true,
                Role = ReferenceRole.ExternalFileDependency,
                InstancePath = "design-context/CONTEXT.SLDASM"
            };
            var pinnedModel = await Save(model, "工程图指定的模型版本", context);
            var pinnedDrawing = await Save(drawing, "引用零件模型的工程图", Node(model, pinnedModel.Revision), context);
            await Save(model, "工程图归档之后的模型版本", context);
            var directAssemblyDrawing = await Save(assemblyDrawing, "直接引用装配模型的工程图", Node(assembly, archivedAssembly.Revision));

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
            foreach (var request in new[] { (VersionId: (Guid?)pinnedDrawing.Id, ForEdit: false), (VersionId: (Guid?)null, ForEdit: false), (VersionId: (Guid?)null, ForEdit: true) })
            {
                var response = await client.PostAsJsonAsync($"/api/documents/{drawing.Id}/open-manifest", new { request.VersionId, request.ForEdit });
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
                var manifest = (await response.Content.ReadFromJsonAsync<ControlledOpenManifest>())!;
                Assert.Equal(pinnedDrawing.Id, manifest.RootVersionId);
                Assert.Equal(pinnedModel.Id, Assert.Single(manifest.Files, file => file.DocumentId == model.Id).VersionId);
                Assert.Equal(archivedAssembly.Id, Assert.Single(manifest.Files, file => file.DocumentId == assembly.Id).VersionId);
                Assert.Equal(oldShared.Id, Assert.Single(manifest.Files, file => file.DocumentId == environmentPart.Id).VersionId);
            }

            var ambiguousResponse = await client.PostAsJsonAsync($"/api/documents/{assemblyDrawing.Id}/open-manifest", new { versionId = directAssemblyDrawing.Id });
            Assert.Equal(HttpStatusCode.BadRequest, ambiguousResponse.StatusCode);
            Assert.Contains("不能安全打开", await ambiguousResponse.Content.ReadAsStringAsync());
        }
        finally
        {
            foreach (var path in written)
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            Directory.Delete(Path.Combine(directory, ".versions"));
            Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(DocumentKind.Part, "EXTRA.SLDPRT")]
    [InlineData(DocumentKind.Assembly, "CONTEXT.SLDASM")]
    public async Task NativeFileDependencyIsArchivedWithTheAssemblyWithoutBecomingABomComponent(DocumentKind dependencyKind, string dependencyName)
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = Path.Combine(Path.GetTempPath(), "pdm-native-dependency-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, ".versions"));
        try
        {
            var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("NATIVE-DEP-" + Guid.NewGuid().ToString("N"),
                "原生文件依赖整批验收", "admin", directory, directory), "admin", default);
            var root = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "ROOT", "总装", "ROOT.SLDASM", DocumentKind.Assembly), "admin", default);
            var used = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "USED", "装配零件", "USED.SLDPRT", DocumentKind.Part), "admin", default);
            var extra = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "EXTRA", "原生文件依赖", dependencyName, dependencyKind), "admin", default);
            var session = Guid.NewGuid();
            foreach (var document in new[] { root, used, extra })
                await repository.CheckoutAsync(document.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
            var usedNode = new DocumentReferenceNode(Guid.NewGuid(), used.Id, "ROOT/USED-1", used.FileName, used.Name,
                DocumentKind.Part, "Default", 1, ReferenceNodeStatus.Normal, null, null, []);
            var extraNode = new DocumentReferenceNode(Guid.NewGuid(), extra.Id, "ROOT/native-file/EXTRA.SLDPRT", extra.FileName, extra.Name,
                dependencyKind, "Default", 1, ReferenceNodeStatus.Normal, null, null, [])
                { Role = ReferenceRole.ExternalFileDependency };
            var tree = new DocumentReferenceNode(Guid.NewGuid(), root.Id, "ROOT", root.FileName, root.Name,
                DocumentKind.Assembly, "Default", 1, ReferenceNodeStatus.Normal, root.Revision, null, [usedNode, extraNode]);
            object Input(PdmDocument document, DocumentReferenceNode node, bool bad = false)
            {
                var bytes = Encoding.UTF8.GetBytes(document.FileName);
                var relative = ".versions/" + Guid.NewGuid().ToString("N");
                File.WriteAllBytes(Path.Combine(directory, relative), bytes);
                File.SetAttributes(Path.Combine(directory, relative), FileAttributes.ReadOnly);
                return new { documentId = document.Id, request = new {
                    projectId = project.Id, root = node, comment = "原生文件依赖", storageRelativePath = relative,
                    fileLength = bytes.Length, sha256 = bad ? new string('F', 64) : Convert.ToHexString(SHA256.HashData(bytes)),
                    checkoutSessionId = session, isProjectRoot = document.Id == root.Id,
                    properties = new Dictionary<string, string?>
                    {
                        ["配置:Default/物料分类"] = document.Id == root.Id ? "部件图" : "标准件"
                    }
                } };
            }
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
            var invalid = await client.PostAsJsonAsync("/api/archive-batches", new { batchId = Guid.NewGuid(), checkoutSessionId = session,
                files = new[] { Input(root, tree), Input(used, usedNode), Input(extra, extraNode, true) } });
            Assert.False(invalid.IsSuccessStatusCode);
            foreach (var document in new[] { root, used, extra }) Assert.Empty(await repository.ListDocumentVersionsAsync(document.Id, default));
            var payload = new { batchId = Guid.NewGuid(), checkoutSessionId = session,
                files = new[] { Input(root, tree), Input(used, usedNode), Input(extra, extraNode) } };
            var success = await client.PostAsJsonAsync("/api/archive-batches", payload);
            Assert.True(success.IsSuccessStatusCode, await success.Content.ReadAsStringAsync());
            (await client.PostAsJsonAsync("/api/archive-batches", payload)).EnsureSuccessStatusCode();
            foreach (var document in new[] { root, used, extra }) Assert.Single(await repository.ListDocumentVersionsAsync(document.Id, default));
            var rootVersion = Assert.Single(await repository.ListDocumentVersionsAsync(root.Id, default));
            var dependency = Assert.Single(rootVersion.ReferenceSnapshot.Children, node => node.DocumentId == extra.Id);
            Assert.Equal(ReferenceRole.ExternalFileDependency, dependency.Role);
            Assert.Equal("W1", dependency.Revision?.Display);
            Assert.False(ArchiveSafety.SameReferences(rootVersion.ReferenceSnapshot,
                rootVersion.ReferenceSnapshot with { Children = [usedNode, extraNode with { Role = ReferenceRole.Component }] }));
            var snapshot = await repository.GetLatestReferenceSnapshotAsync(project.Id, default);
            Assert.NotNull(snapshot);
            using var scope = factory.Services.CreateScope();
            var workflow = scope.ServiceProvider.GetRequiredService<PdmWorkflowService>();
            var restored = await workflow.CreateControlledOpenManifestAsync(root.Id, rootVersion.Id, false, false,
                "admin", UserRole.Administrator, default);
            Assert.Equal(3, restored.Files.Count);
            var companion = Assert.Single(restored.Files, file => file.DocumentId == extra.Id);
            Assert.Equal("W1", companion.Revision);
            Assert.Equal(dependencyName, companion.FileName);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dependencyName))), companion.Sha256);
            var treeOnly = await workflow.CreateControlledOpenManifestAsync(root.Id, null, false, false,
                "admin", UserRole.Administrator, default, treeScopeOnly: true);
            Assert.Equal(2, treeOnly.Files.Count);
            Assert.DoesNotContain(treeOnly.Files, file => file.DocumentId == extra.Id);
            Assert.Single(await repository.ListDocumentVersionsAsync(extra.Id, default));
            Assert.Equal(ReferenceRole.ExternalFileDependency, Assert.Single(rootVersion.ReferenceSnapshot.Children, node => node.DocumentId == extra.Id).Role);
            var generate = typeof(PdmWorkflowService).GetMethod("GenerateMechanicalBomFromSnapshotAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(generate);
            var bom = await (Task<BomGenerationResult>)generate.Invoke(workflow,
                [project.Id, snapshot, "admin", CancellationToken.None, false, false])!;
            Assert.Equal(root.Id, Assert.Single(bom.ComponentDrawingItems).SourceDocumentId);
            Assert.Equal(used.Id, Assert.Single(bom.StandardItems).SourceDocumentId);
            Assert.DoesNotContain(bom.StandardItems.Concat(bom.NonStandardItems).Concat(bom.UnclassifiedItems), item => item.SourceDocumentId == extra.Id);
        }
        finally
        {
            foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task SixDrawingsCommitTogetherAndRetriesDoNotCreateAdditionalVersions()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = Path.Combine(Path.GetTempPath(), "pdm-six-drawings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, ".versions"));
        try
        {
            var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("SIX-" + Guid.NewGuid().ToString("N"),
                "六张工程图整批存档", "admin", directory, directory), "admin", default);
            var documents = new List<PdmDocument>();
            foreach (var index in Enumerable.Range(0, 8))
                documents.Add(await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "FILE-" + index, "图档" + index,
                    index == 0 ? "ROOT.SLDASM" : index == 1 ? "PART.SLDPRT" : "DRAWING-" + index + ".SLDDRW",
                    index == 0 ? DocumentKind.Assembly : index == 1 ? DocumentKind.Part : DocumentKind.Drawing), "admin", default));
            var session = Guid.NewGuid();
            foreach (var document in documents)
                await repository.CheckoutAsync(document.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
            var part = new DocumentReferenceNode(Guid.NewGuid(), documents[1].Id, "ROOT/PART-1", documents[1].FileName, documents[1].Name,
                DocumentKind.Part, "CFG-A", 1, ReferenceNodeStatus.Lightweight, null, null, []);
            var root = new DocumentReferenceNode(Guid.NewGuid(), documents[0].Id, "ROOT", documents[0].FileName, documents[0].Name,
                DocumentKind.Assembly, "Default", 1, ReferenceNodeStatus.Normal, documents[0].Revision, null,
                [part, part with { NodeId = Guid.NewGuid(), InstancePath = "ROOT/PART-2", Configuration = "CFG-B", Status = ReferenceNodeStatus.Suppressed }]);
            var baselines = new Dictionary<Guid, Guid>();
            object FileRequest(int index, bool invalid = false)
            {
                var document = documents[index];
                var node = index == 0 ? root : index == 1 ? part : new DocumentReferenceNode(Guid.NewGuid(), document.Id,
                    "DRAWING-" + index, document.FileName, document.Name, DocumentKind.Drawing, "", 1, ReferenceNodeStatus.Normal, document.Revision, null,
                    [part with { NodeId = Guid.NewGuid(), InstancePath = "DRAWING-" + index + "/MODEL", Configuration = index % 2 == 0 ? "CFG-A" : "CFG-B" }]);
                var bytes = Encoding.UTF8.GetBytes(document.FileName);
                var relative = ".versions/" + Guid.NewGuid().ToString("N");
                File.WriteAllBytes(Path.Combine(directory, relative), bytes);
                File.SetAttributes(Path.Combine(directory, relative), FileAttributes.ReadOnly);
                return new { documentId = document.Id, request = new {
                    projectId = project.Id, root = node, comment = "六张图整批测试", storageRelativePath = relative, fileLength = bytes.Length,
                    sha256 = invalid ? new string('F', 64) : Convert.ToHexString(SHA256.HashData(bytes)), checkoutSessionId = session,
                    isProjectRoot = index == 0, properties = new Dictionary<string, string?>(),
                    expectedVersionId = baselines.TryGetValue(document.Id, out var baseline) ? (Guid?)baseline : null
                } };
            }
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
            var invalid = await client.PostAsJsonAsync("/api/archive-batches", new { batchId = Guid.NewGuid(), checkoutSessionId = session,
                files = Enumerable.Range(0, 8).Select(index => FileRequest(index, index == 6)).ToArray() });
            Assert.False(invalid.IsSuccessStatusCode);
            foreach (var document in documents) Assert.Empty(await repository.ListDocumentVersionsAsync(document.Id, default));
            var payload = new { batchId = Guid.NewGuid(), checkoutSessionId = session, files = Enumerable.Range(0, 8).Select(index => FileRequest(index)).ToArray() };
            var success = await client.PostAsJsonAsync("/api/archive-batches", payload);
            Assert.True(success.IsSuccessStatusCode, await success.Content.ReadAsStringAsync());
            (await client.PostAsJsonAsync("/api/archive-batches", payload)).EnsureSuccessStatusCode();
            foreach (var document in documents)
                baselines[document.Id] = Assert.Single(await repository.ListDocumentVersionsAsync(document.Id, default)).Id;
            session = Guid.NewGuid();
            foreach (var document in documents)
                await repository.CheckoutAsync(document.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
            var unchanged = await client.PostAsJsonAsync("/api/archive-batches", new { batchId = Guid.NewGuid(), checkoutSessionId = session,
                files = Enumerable.Range(0, 8).Select(index => FileRequest(index)).ToArray() });
            Assert.True(unchanged.IsSuccessStatusCode, await unchanged.Content.ReadAsStringAsync());
            foreach (var document in documents) Assert.Single(await repository.ListDocumentVersionsAsync(document.Id, default));
        }
        finally
        {
            foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ArchiveRegistrationRejectsWindowsDeviceNameBeforeReservingDocument()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand(
            "DEVICE-" + Guid.NewGuid().ToString("N"), "存档文件名校验", "admin", "vault", "release"), "admin", default);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var response = await client.PostAsJsonAsync($"/api/archive-batches/{Guid.NewGuid()}/projects/{project.Id}/registrations",
            new { sessionId = Guid.NewGuid(), machineName = "QA", document = new { drawingNumber = "QA-DEVICE",
                name = "存档文件名校验", fileName = "COM¹.SLDPRT", kind = DocumentKind.Part, sourceSha256 = new string('A', 64) } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("Windows 保留名称", problem.GetProperty("title").GetString());
        Assert.Empty(await repository.ListDocumentsAsync(project.Id, default));
    }

    [Fact]
    public async Task FirstArchiveBindsPlannedReferencesToCommittedChildrenAndReplaysWithoutNewVersions()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = Path.Combine(Path.GetTempPath(), "pdm-planned-revision-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, ".versions"));
        try
        {
            var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("PLANNED-" + Guid.NewGuid().ToString("N"),
                "首次整批引用", "admin", directory, directory), "admin", default);
            var names = new[] { "F700XX.00.SLDASM", "F700XX.01.SLDASM", "旋转按钮组件.SLDASM", "PSU-08OG-20250301014805833.SLDPRT", "HR-100-20220321105016532.SLDPRT" };
            var documents = new List<PdmDocument>(); var session = Guid.NewGuid(); var batch = Guid.NewGuid();
            foreach (var name in names)
            {
                documents.Add(await repository.ReserveArchiveDocumentAsync(new RegisterDocumentCommand(project.Id, name, name, name,
                    name.EndsWith("SLDASM", StringComparison.Ordinal) ? DocumentKind.Assembly : DocumentKind.Part), "admin",
                    new ArchiveRegistrationContext(batch, session, "QA"), default));
            }
            DocumentReferenceNode Node(int index, params DocumentReferenceNode[] children) => new(Guid.NewGuid(), documents[index].Id,
                names[index], names[index], names[index], documents[index].Kind, "默认", 1, ReferenceNodeStatus.Normal, documents[index].Revision, "admin", children);
            var psu = Node(3) with { Revision = null, InstancePath = "F700XX.00/F700XX.01/PSU-4", Status = ReferenceNodeStatus.Lightweight };
            var hr = Node(4) with { Revision = null, InstancePath = "F700XX.00/旋转按钮组件/HR-1", Status = ReferenceNodeStatus.Suppressed };
            var first = Node(1, psu, psu with { NodeId = Guid.NewGuid(), InstancePath = "F700XX.00/F700XX.01/PSU-5", Configuration = "另一配置", Quantity = 2 });
            var second = Node(2, hr, hr with { NodeId = Guid.NewGuid(), InstancePath = "F700XX.00/旋转按钮组件/HR-2", Status = ReferenceNodeStatus.Hidden });
            var root = Node(0, first with { Revision = null }, second with { Revision = null });
            var nodes = new[] { root, first, second, Node(3), Node(4) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
            async Task<HttpResponseMessage> Preflight(int index, Guid[] planned) => await client.PostAsJsonAsync(
                $"/api/documents/{documents[index].Id}/checkin/preflight", new { projectId = project.Id, root = nodes[index], properties = new { }, checkoutSessionId = session, plannedDocumentIds = planned });
            (await Preflight(3, [])).EnsureSuccessStatusCode();
            (await Preflight(4, [])).EnsureSuccessStatusCode();
            var allIds = documents.Select(document => document.Id).ToArray();
            var parentPreflight = await Preflight(1, allIds);
            Assert.True(parentPreflight.IsSuccessStatusCode, await parentPreflight.Content.ReadAsStringAsync());
            (await Preflight(2, allIds)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.BadRequest, (await Preflight(1, [])).StatusCode);
            var baselines = new Dictionary<Guid, Guid>();
            object FileRequest(int index)
            {
                var bytes = Encoding.UTF8.GetBytes(names[index]);
                var relative = ".versions/" + Guid.NewGuid().ToString("N");
                File.WriteAllBytes(Path.Combine(directory, relative), bytes);
                File.SetAttributes(Path.Combine(directory, relative), FileAttributes.ReadOnly);
                return new { documentId = documents[index].Id, request = new {
                    projectId = project.Id, root = nodes[index], comment = "首次整批引用", storageRelativePath = relative, fileLength = bytes.Length,
                    sha256 = Convert.ToHexString(SHA256.HashData(bytes)), checkoutSessionId = session, isProjectRoot = index == 0,
                    properties = new Dictionary<string, string?>(), expectedVersionId = baselines.TryGetValue(documents[index].Id, out var baseline) ? (Guid?)baseline : null
                } };
            }
            var incomplete = await client.PostAsJsonAsync("/api/archive-batches", new { batchId = Guid.NewGuid(), checkoutSessionId = session,
                files = new[] { FileRequest(0), FileRequest(1), FileRequest(2), FileRequest(3) } });
            Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
            foreach (var document in documents) Assert.Empty(await repository.ListDocumentVersionsAsync(document.Id, default));
            var payload = new { batchId = batch, checkoutSessionId = session, files = Enumerable.Range(0, 5).Select(FileRequest).ToArray() };
            var wrongBatch = await client.PostAsJsonAsync("/api/archive-batches", new { batchId = Guid.NewGuid(), checkoutSessionId = session,
                files = payload.files });
            Assert.False(wrongBatch.IsSuccessStatusCode);
            foreach (var document in documents) Assert.Empty(await repository.ListDocumentVersionsAsync(document.Id, default));
            var success = await client.PostAsJsonAsync("/api/archive-batches", payload);
            Assert.True(success.IsSuccessStatusCode, await success.Content.ReadAsStringAsync());
            (await client.PostAsJsonAsync("/api/archive-batches", payload)).EnsureSuccessStatusCode();
            foreach (var document in documents)
            {
                var version = Assert.Single(await repository.ListDocumentVersionsAsync(document.Id, default));
                baselines[document.Id] = version.Id;
                Assert.All(ArchiveBatchRules.References(version.ReferenceSnapshot), node => Assert.Equal("W1", node.Revision?.Display));
            }
            session = Guid.NewGuid();
            foreach (var document in documents)
                await repository.CheckoutAsync(document.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
            var unchanged = await client.PostAsJsonAsync("/api/archive-batches", new { batchId = Guid.NewGuid(), checkoutSessionId = session,
                files = Enumerable.Range(0, 5).Select(FileRequest).ToArray() });
            Assert.True(unchanged.IsSuccessStatusCode, await unchanged.Content.ReadAsStringAsync());
            foreach (var document in documents) Assert.Single(await repository.ListDocumentVersionsAsync(document.Id, default));
        }
        finally
        {
            if (!Path.GetFullPath(directory).StartsWith(Path.Combine(Path.GetTempPath(), "pdm-planned-revision-"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("验收目录越界。");
            foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task DeferredReferenceRequiresProjectIdentityAndTheSameEditingSession()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        foreach (var mode in new[] { "missing-id", "unknown-id", "other-project", "other-session", "other-user", "outside-plan" })
        {
            var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("DEFERRED-" + Guid.NewGuid().ToString("N"), "延后绑定校验", "admin", "vault", "release"), "admin", default);
            var root = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "ROOT", "ROOT", "ROOT.SLDASM", DocumentKind.Assembly), "admin", default);
            var childProject = mode == "other-project"
                ? await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("DEFERRED-OTHER-" + Guid.NewGuid().ToString("N"), "其他项目", "admin", "vault", "release"), "admin", default)
                : project;
            var part = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(childProject.Id,
                "PART", "PART", "PART.SLDPRT", DocumentKind.Part), "admin", default);
            var session = Guid.NewGuid();
            root = await repository.CheckoutAsync(root.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
            part = await repository.CheckoutAsync(part.Id, mode == "other-user" ? "other" : "admin", mode == "other-session" ? Guid.NewGuid() : session,
                "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
            var child = new DocumentReferenceNode(Guid.NewGuid(), mode == "missing-id" ? null : mode == "unknown-id" ? Guid.NewGuid() : part.Id,
                "ROOT/PART", part.FileName, part.Name, part.Kind, "默认", 1, ReferenceNodeStatus.Normal, null, null, []);
            var tree = new DocumentReferenceNode(Guid.NewGuid(), root.Id, "ROOT", root.FileName, root.Name, root.Kind, "默认", 1, ReferenceNodeStatus.Normal,
                root.Revision, "admin", [child]);
            var response = await client.PostAsJsonAsync($"/api/documents/{root.Id}/checkin/preflight", new {
                projectId = project.Id, root = tree, checkoutSessionId = session, properties = new { },
                plannedDocumentIds = mode == "outside-plan" ? Array.Empty<Guid>() : new[] { child.DocumentId ?? part.Id }
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Empty(await repository.ListDocumentVersionsAsync(root.Id, default));
            Assert.Empty(await repository.ListDocumentVersionsAsync(part.Id, default));
        }
    }

    [Fact]
    public async Task MultiConfigurationPreflightAllowsOnlyOwnedPlannedFilesAndRejectsMissingInstanceIdentity()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("MULTI-" + Guid.NewGuid().ToString("N"), "多配置预检", "admin", "vault", "release"), "admin", default);
        var root = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "ROOT", "总装", "ROOT.SLDASM", DocumentKind.Assembly), "admin", default);
        var part = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "PART", "配置件", "PART.SLDPRT", DocumentKind.Part), "admin", default);
        var session = Guid.NewGuid();
        root = await repository.CheckoutAsync(root.Id, "admin", session, "QA-PC", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
        part = await repository.CheckoutAsync(part.Id, "admin", session, "QA-PC", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
        var child = new DocumentReferenceNode(Guid.NewGuid(), part.Id, "ROOT/PART-1", part.FileName, part.Name, part.Kind,
            "CFG-A", 1, ReferenceNodeStatus.Normal, part.Revision, "admin", []);
        var tree = new DocumentReferenceNode(Guid.NewGuid(), root.Id, "ROOT", root.FileName, root.Name, root.Kind, "Default", 1,
            ReferenceNodeStatus.Normal, root.Revision, "admin", [child, child with { NodeId = Guid.NewGuid(), InstancePath = "ROOT/PART-2", Configuration = "CFG-B", Quantity = 2 }]);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        async Task<HttpResponseMessage> Preflight(DocumentReferenceNode input, Guid[] planned) => await client.PostAsJsonAsync(
            $"/api/documents/{root.Id}/checkin/preflight", new { projectId = project.Id, root = input, properties = new { }, checkoutSessionId = session, plannedDocumentIds = planned });
        Assert.Equal(HttpStatusCode.BadRequest, (await Preflight(tree, [])).StatusCode);
        (await Preflight(tree, [part.Id])).EnsureSuccessStatusCode();
        foreach (var status in new[] { ReferenceNodeStatus.Suppressed, ReferenceNodeStatus.Hidden, ReferenceNodeStatus.Lightweight })
            (await Preflight(tree with { Children = tree.Children.Select(node => node with { Status = status }).ToArray() }, [part.Id])).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await Preflight(tree with { Children = [child, tree.Children[1] with { DocumentId = null }] }, [part.Id])).StatusCode);
        (await Preflight(tree with { Children = [child, tree.Children[1] with { Revision = null }] }, [part.Id])).EnsureSuccessStatusCode();
        var missingRevision = await Preflight(tree with { Children = tree.Children.Select(node => node with { Revision = null }).ToArray() }, []);
        Assert.Equal(HttpStatusCode.BadRequest, missingRevision.StatusCode);
        Assert.Contains("引用版本", await missingRevision.Content.ReadAsStringAsync());
        Assert.Empty(await repository.ListDocumentVersionsAsync(root.Id, default));
        Assert.Empty(await repository.ListDocumentVersionsAsync(part.Id, default));
    }

    [Fact]
    public async Task RegistrationPreflight_ReportsOwnedUnarchivedRetryWithoutCreatingAnotherDocument()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("PENDING-" + Guid.NewGuid().ToString("N"),
            "首次存档重试", "admin", "vault", "release"), "admin", default);
        var document = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "ROOT", "总装", "ROOT.SLDASM",
            DocumentKind.Assembly, SourceSha256: new string('A', 64)), "admin", default);
        await repository.CheckoutAsync(document.Id, "admin", Guid.NewGuid(), "QA-PC", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/documents/registration-preflight", new
        {
            candidates = new[] { new { candidateKey = "root", fileName = document.FileName, kind = 0, sourceSha256 = new string('B', 64) } }
        });
        response.EnsureSuccessStatusCode();
        var matches = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToArray();
        var match = Assert.Single(matches);
        Assert.Equal((int)DocumentRegistrationMatchKind.PendingFirstArchive, match.GetProperty("matchKind").GetInt32());
        Assert.Equal(document.Id, match.GetProperty("existingDocumentId").GetGuid());
        Assert.Empty(await repository.ListDocumentVersionsAsync(document.Id, default));
        Assert.Equal(document.Id, Assert.Single(await repository.ListDocumentsAsync(project.Id, default)).Id);
    }

    [Fact]
    public async Task AutomaticCloseRequiresOwnerGenerationAndPreservedDraftWithoutCreatingVersion()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var key = Guid.NewGuid().ToString("N");
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand($"EDIT-{key}", "自动收尾测试", "admin", "vault", "release"), "admin", default);
        var document = await repository.RegisterDocumentAsync(new RegisterDocumentCommand(project.Id, "EDIT-" + key, "关闭测试", "edit.SLDPRT", DocumentKind.Part), "admin", default);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var sessionId = Guid.NewGuid();
        var checkoutResponse = await client.PostAsJsonAsync($"/api/documents/{document.Id}/checkout", new { sessionId, machineName = "AUTO-CLOSE-TEST" });
        checkoutResponse.EnsureSuccessStatusCode();
        var checkout = (await checkoutResponse.Content.ReadFromJsonAsync<PdmDocument>())!;
        var denied = await client.PostAsJsonAsync($"/api/documents/{document.Id}/close-edit", new { sessionId = Guid.NewGuid(), checkedOutAt = checkout.CheckedOutAt, sha256 = "draft", draftPreserved = true });
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        denied = await client.PostAsJsonAsync($"/api/documents/{document.Id}/close-edit", new { sessionId, checkedOutAt = checkout.CheckedOutAt, sha256 = "draft", draftPreserved = false });
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        var closed = await client.PostAsJsonAsync($"/api/documents/{document.Id}/close-edit", new { sessionId, checkedOutAt = checkout.CheckedOutAt, sha256 = "draft", draftPreserved = true });
        closed.EnsureSuccessStatusCode();
        Assert.Null((await repository.FindDocumentAsync(document.Id, default))!.CheckedOutBy);
        Assert.Empty(await repository.ListDocumentVersionsAsync(document.Id, default));
    }

    [Fact]
    public async Task BomSave_CompactDraftPreservesSnapshotDifferencesAndLegacyResponse()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var key = Guid.NewGuid().ToString("N");
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand($"BOM-{key}", "保存快照测试", "admin", "vault", "release"), "admin", default);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        using var materialScope = factory.Services.CreateScope();
        var master = await materialScope.ServiceProvider.GetRequiredService<MaterialService>().CreateAsync(new(
            null, "原名称", MaterialKind.Standard, MaterialSupplyMode.Purchase, "001", "MODEL", null, null, "TEST", null, null, null,
            CategoryCode: "0102"), "admin", UserRole.Administrator, default);
        var input = new BomItemInput(1, master.MaterialCode, "原名称", 2, "001", null, "MODEL", "W1", true);
        var legacyResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/Standard", new { items = new[] { input } });
        legacyResponse.EnsureSuccessStatusCode();
        var original = Assert.Single((await legacyResponse.Content.ReadFromJsonAsync<BomItem[]>())!);

        // Wear-part flags are not part of release comparison, so the old draft snapshot is retained.
        var response = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/Standard?includeDraft=true",
            new { items = new[] { input with { Id = original.Id, IsWearPart = true } } });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(result.GetProperty("draft").GetProperty("items").EnumerateArray());
        Assert.Equal(original.Id, Assert.Single(result.GetProperty("draftItemIds").EnumerateArray()).GetGuid());
        Assert.True(Assert.Single(result.GetProperty("items").EnumerateArray()).GetProperty("isWearPart").GetBoolean());
        Assert.False(Assert.Single(result.GetProperty("draftItemOverrides").EnumerateArray()).GetProperty("isWearPart").GetBoolean());

        response = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/Standard?includeDraft=true",
            new { items = new[] { input with { Id = original.Id, Name = "新名称", IsWearPart = true } } });
        response.EnsureSuccessStatusCode();
        result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var draft = Assert.Single(await repository.ListBomVersionsAsync(project.Id, BomKind.Standard, default));
        Assert.Equal("新名称", Assert.Single(draft.Items).Name);
        // Compact responses must reconstruct the exact frozen draft, including reconciliation metadata.
        var reconstructed = result.GetProperty("items").Deserialize<BomItem[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!.ToDictionary(item => item.Id);
        foreach (var item in result.GetProperty("draftItemOverrides").Deserialize<BomItem[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!) reconstructed[item.Id] = item;
        var restored = result.GetProperty("draftItemIds").EnumerateArray().Select(id => reconstructed[id.GetGuid()]).ToArray();
        Assert.Equal(JsonSerializer.Serialize(draft.Items), JsonSerializer.Serialize(restored));
    }

    [Fact]
    public async Task ProjectApi_RequiresAuthentication()
    {
        var response = await client.GetAsync("/api/projects");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadSession_EnforcesProjectReadAndSubmissionPermissions(bool canRead)
    {
        using var scope = factory.Services.CreateScope();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var storage = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        var key = Guid.NewGuid().ToString("N");
        var directory = await ApiTestAuthorization.CreateRoleAsync(repository, $"上传权限测试-{key}", "隔离接口测试", "ProductionViewer", CancellationToken.None);
        var role = directory.Roles.Single(item => item.Name == $"上传权限测试-{key}");
        await repository.SetRolePermissionsAsync(role.Role,
            canRead ? [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView] : [], CancellationToken.None);
        var username = $"upload-reader-{key}";
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), username, "上传权限测试", "unused",
            UserRole.ProductionViewer, true, RoleCode: role.Role), CancellationToken.None);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand($"UPLOAD-{key}", "上传隔离测试", "admin",
            Path.GetTempPath(), Path.GetTempPath()), "admin", CancellationToken.None);
        var session = await storage.StartUploadAsync(project.Id, "qa.txt", 3,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("abc"))), CancellationToken.None);
        var path = $"/api/uploads/sessions/{session.Id}";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(username, "ProductionViewer"));

        Assert.Equal(canRead ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsync($"{path}/chunks/0", new StringContent("abc"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{path}/complete",
            new { relativeTargetPath = $"qa-{key}.txt" })).StatusCode);
        Assert.Equal(0, (await storage.GetUploadSessionAsync(session.Id, CancellationToken.None)).ReceivedLength);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync($"{path}/chunks/0", new StringContent("abc"))).StatusCode);
        var completed = await client.PostAsJsonAsync($"{path}/complete", new { relativeTargetPath = $"qa-{key}.txt" });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var storedPath = Path.Combine(project.VaultLocation, $"qa-{key}.txt");
        Assert.Equal("abc", await File.ReadAllTextAsync(storedPath));
        File.Delete(storedPath);
    }

    [Fact]
    public async Task QualityUpload_OwnerCanUploadWithoutCadSubmissionRights_AndOtherUsersCannotTakeOver()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var key = Guid.NewGuid().ToString("N");
        var username = $"quality-uploader-{key}";
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), username, "检验上传测试", "unused",
            UserRole.ProductionViewer, true, RoleCode: "QualityInspector"), CancellationToken.None);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand($"QUALITY-UPLOAD-{key}", "检验上传隔离测试", "admin",
            Path.GetTempPath(), Path.GetTempPath()), "admin", CancellationToken.None);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("abc")));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(username, "ProductionViewer"));
        var started = await client.PostAsJsonAsync($"/api/projects/{project.Id}/quality-inspection-uploads",
            new { fileName = "qa.txt", totalLength = 3, sha256 = hash, kind = "incoming" });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var session = await started.Content.ReadFromJsonAsync<UploadSession>();
        Assert.NotNull(session);
        Assert.Equal(username, session.Owner);
        var path = $"/api/uploads/sessions/{session.Id}";
        var completePath = $"/api/projects/{project.Id}/quality-inspection-uploads/{session.Id}/complete";
        var complete = new { kind = "incoming", title = "QA来料检验" };

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsync($"{path}/chunks/0", new StringContent("abc"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(completePath, complete)).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(username, "ProductionViewer"));
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync($"{path}/chunks/0", new StringContent("abc"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{path}/complete",
            new { relativeTargetPath = "qa-cad.txt" })).StatusCode);
        var completed = await client.PostAsJsonAsync(completePath, complete);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var record = await completed.Content.ReadFromJsonAsync<QualityInspectionRecord>();
        Assert.NotNull(record);
        var storedPath = Path.Combine(project.VaultLocation, record.StorageRelativePath);
        Assert.Equal("abc", await File.ReadAllTextAsync(storedPath));
        File.Delete(storedPath);
    }

    [Theory]
    [InlineData("preAcceptance", "预验收")]
    [InlineData("finalAcceptance", "终验收")]
    public async Task CustomerAcceptanceUpload_ArchivesOriginalAndRetriesWithoutNewVersions(string kind, string label)
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First().Id;
        var customer = (await repository.ListCustomersAsync(true, default)).First().Id;
        var key = Guid.NewGuid().ToString("N");
        var vault = Path.Combine(AppContext.BaseDirectory, ".data", "quality-archive-tests", key);
        const string uploader = "acceptance-uploader";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), uploader, "验收上传测试", "unused", UserRole.Engineer, true,
            RoleCode: "acceptance-test", CompanyId: company), default);
        var project = await repository.CreateNumberedProjectAsync(new(company, "P", 2, customer, "验收资料归档测试", null, null, 1,
            uploader, vault, Path.Combine(vault, "release")), default);
        await repository.SetMainProjectStaffingAsync(project.Id, new(uploader, [], []), uploader, default);
        var uploadPermission = kind == "preAcceptance" ? PermissionCodes.QualityPreAcceptanceUpload : PermissionCodes.QualityFinalAcceptanceUpload;
        var codes = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("files"),
            ProjectCenterPermissions.Tab("validation-plan"), ProjectCenterPermissions.Write, ProjectCenterPermissions.Download,
            "project.file.view", "project.file.download", AuthorizationActions.FolderView, AuthorizationActions.FolderDownload };
        var template = new AuthorizationTemplate("acceptance-test", "验收测试", "", codes.Select(code => new AuthorizationGrant(code, ["MainManager"]))
            .Append(new AuthorizationGrant(uploadPermission, ["company"])).ToArray()) with { RoleCode = "acceptance-test" };
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [template] }, settings.Revision, default);
        var contents = Encoding.UTF8.GetBytes("%PDF-1.4\n原始验收记录");
        var sha256 = Convert.ToHexString(SHA256.HashData(contents));
        const string fileName = "客户验收记录.pdf";
        var uploadPath = $"/api/projects/{project.Id}/quality-inspection-uploads";
        var input = new { fileName, totalLength = contents.Length, sha256, kind };
        client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(uploader, "Engineer"));
        var otherKind = kind == "preAcceptance" ? "finalAcceptance" : "preAcceptance";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(uploadPath, new { fileName, totalLength = contents.Length, sha256, kind = otherKind })).StatusCode);
        var started = await client.PostAsJsonAsync(uploadPath, input);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var session = (await started.Content.ReadFromJsonAsync<UploadSession>())!;
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync($"/api/uploads/sessions/{session.Id}/chunks/0", new ByteArrayContent(contents))).StatusCode);
        var completion = $"{uploadPath}/{session.Id}/complete";
        var completionInput = new { kind, title = label, remark = "已确认" };
        var completed = await client.PostAsJsonAsync(completion, completionInput);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var record = (await completed.Content.ReadFromJsonAsync<QualityInspectionRecord>())!;
        Assert.Equal(kind, record.Kind);
        Assert.Equal("已确认", record.Remark);
        Assert.Contains(label, record.StorageRelativePath);
        var repeat = await client.PostAsJsonAsync(completion, completionInput);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal(record.Id, (await repeat.Content.ReadFromJsonAsync<QualityInspectionRecord>())!.Id);
        Assert.Equal(contents, await client.GetByteArrayAsync($"/api/quality-inspections/{record.Id}/download"));

        var folder = (await repository.FindProjectFolderByKeyAsync(project.Id, "acceptance", default))!;
        var file = Assert.Single((await client.GetFromJsonAsync<ProjectFile[]>($"/api/projects/{project.Id}/files?folderId={folder.Id}"))!);
        Assert.Equal(fileName, file.FileName);
        Assert.Equal(1, file.CurrentVersion!.VersionNumber);
        Assert.Equal(sha256, file.CurrentVersion.Sha256);
        Assert.Equal(contents, await client.GetByteArrayAsync($"/api/projects/{project.Id}/files/{file.Id}/content"));
    }

    [Fact]
    public async Task ProductionDrawingArchive_RejectsUnknownOrInvalidSelection()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"DRAW-ZIP-{Guid.NewGuid():N}", "生产图纸打包权限验证", "admin", Path.GetTempPath(), Path.GetTempPath()),
            "admin", CancellationToken.None);
        var path = $"/api/projects/{project.Id}/production-drawings/archive";
        var anonymous = await client.PostAsJsonAsync(path, new { versionIds = new[] { Guid.NewGuid() }, format = "Pdf" });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var unknown = await client.PostAsJsonAsync(path, new { versionIds = new[] { Guid.NewGuid() }, format = "Pdf" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var source = await client.PostAsJsonAsync(path, new { versionIds = new[] { Guid.NewGuid() }, format = "Source" });
        Assert.Equal(HttpStatusCode.BadRequest, source.StatusCode);
        Assert.Contains("正式 STEP", await source.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var empty = await client.PostAsJsonAsync(path, new { versionIds = Array.Empty<Guid>(), format = "Source" });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task ProjectWithoutReferenceTree_ReturnsNoContentInsteadOfNotFound()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"EMPTY-{Guid.NewGuid():N}", "空引用结构接口验收", "admin", @"D:\PDM\QA", @"D:\PDM\QA-Release"),
            "admin",
            CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var response = await client.GetAsync($"/api/projects/{project.Id}/reference-tree");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task ProjectTodoApi_PushesDueTodoToSelectedActiveUsers()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        if (await repository.FindUserAsync("admin", CancellationToken.None) is null)
            await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), "admin", "系统管理员", "unused", UserRole.Administrator, true), CancellationToken.None);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"TODO-{Guid.NewGuid():N}", "项目待办接口验收", "admin", @"D:\PDM\QA", @"D:\PDM\QA-Release"),
            "admin", CancellationToken.None);
        await repository.SetMainProjectStaffingAsync(project.Id, new SetMainProjectStaffingCommand("admin", [], []), "admin", CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/todos", new
        {
            content = "请确认客户现场准备情况",
            dueDate = "2026-10-01",
            recipientUsernames = new[] { "admin" },
        });

        response.EnsureSuccessStatusCode();
        var notifications = await response.Content.ReadFromJsonAsync<UserNotification[]>();
        var notification = Assert.Single(notifications!);
        Assert.Equal("ProjectTodo", notification.Category);
        Assert.Equal(new DateOnly(2026, 10, 1), notification.DueDate);
        Assert.Equal(project.Id, notification.ProjectId);
        Assert.Contains(await repository.ListProjectAuditAsync(project.Id, 20, CancellationToken.None),
            item => item.Action == "project.todo.create" && item.RelatedProjectNoteId is null);

        const string noteContent = "确认本项目的交付检查安排";
        var noteResponse = await client.PostAsJsonAsync($"/api/projects/{project.Id}/manager-notes", new { content = noteContent });
        noteResponse.EnsureSuccessStatusCode();
        var note = (await noteResponse.Content.ReadFromJsonAsync<AuditEntry>())!;
        var otherActor = note with { Id = Guid.NewGuid(), Actor = "different-actor" };
        var otherProject = note with { Id = Guid.NewGuid(), EntityId = Guid.NewGuid().ToString() };
        await repository.AppendAuditAsync(otherActor, CancellationToken.None);
        await repository.AppendAuditAsync(otherProject, CancellationToken.None);

        var assignee = $"log-recipient-{Guid.NewGuid():N}";
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), assignee,
            "项目日志待办验收", "unused", UserRole.Engineer, true), CancellationToken.None);
        var linkedInput = new { content = noteContent, recipientUsernames = new[] { "admin", assignee }, dueDate = "2026-10-05", sourceNoteId = note.Id };
        var path = $"/api/projects/{project.Id}/todos";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, linkedInput with { sourceNoteId = otherActor.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, linkedInput with { sourceNoteId = otherProject.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, linkedInput with { content = "不能关联不同内容" })).StatusCode);
        var linkedResponses = await Task.WhenAll(client.PostAsJsonAsync(path, linkedInput),
            client.PostAsJsonAsync(path, linkedInput with { recipientUsernames = new[] { assignee, "admin" } }));
        var linkedNotifications = new List<UserNotification[]>();
        foreach (var linkedResponse in linkedResponses)
        {
            linkedResponse.EnsureSuccessStatusCode();
            linkedNotifications.Add((await linkedResponse.Content.ReadFromJsonAsync<UserNotification[]>())!);
        }
        Assert.Equal(2, linkedNotifications[0].Length);
        Assert.Equal(linkedNotifications[0].OrderBy(item => item.Id), linkedNotifications[1].OrderBy(item => item.Id));
        var actualTodo = Assert.Single(await repository.ListUserNotificationsAsync(assignee, 20, CancellationToken.None), item => item.ProjectId == project.Id);
        Assert.Equal(linkedNotifications[0].Single(item => item.Recipient == assignee).Id, actualTodo.Id);
        var logs = await client.GetFromJsonAsync<AuditEntry[]>($"/api/projects/{project.Id}/overview-records");
        Assert.Contains(logs!, entry => entry.Action == "project.manager-note" && entry.Id == note.Id && entry.Detail == noteContent);
        Assert.Single(logs!, entry => entry.Action == "project.todo.create" && entry.RelatedProjectNoteId == note.Id);
    }

    [Fact]
    public async Task ProjectRecordApi_AllowsAnAssignedAdministratorRole()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var username = $"record-admin-{Guid.NewGuid():N}";
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(
            Guid.NewGuid(), username, "记录管理员", "unused", UserRole.Engineer, true,
            RoleCode: nameof(UserRole.Engineer), RoleCodes: [nameof(UserRole.Engineer), nameof(UserRole.Administrator)]), CancellationToken.None);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"RECORD-{Guid.NewGuid():N}", "项目记录权限验收", "admin", @"D:\PDM\QA", @"D:\PDM\QA-Release"),
            "admin", CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(username, nameof(UserRole.Engineer)));

        var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/manager-notes", new { content = "管理员角色可以保存项目记录" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task MarkupApi_StoresAndReadsAnnotationSeparatelyFromDocumentVersion()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var testRoot = Path.Combine(Path.GetTempPath(), "upton-pdm-markup-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var project = await ApiTestAuthorization.CreateProjectAsync(repository,
                new CreateProjectCommand($"MARKUP-{Guid.NewGuid():N}", "批注文件接口验收", "admin", testRoot, Path.Combine(testRoot, "release")),
                "admin",
                CancellationToken.None);
            var document = await repository.RegisterDocumentAsync(
                new RegisterDocumentCommand(project.Id, "MARKUP-001", "批注图档", "MARKUP-001.SLDPRT", DocumentKind.Part),
                "admin",
                CancellationToken.None);
            document = await repository.CheckoutAsync(document.Id, "admin", CancellationToken.None);
            var root = new DocumentReferenceNode(Guid.NewGuid(), document.Id, document.DrawingNumber, document.FileName, document.Name, document.Kind, "Default", 1, ReferenceNodeStatus.Normal, document.Revision, "admin", []);
            var snapshot = new CadReferenceSnapshot(Guid.NewGuid(), project.Id, document.Id, DateTimeOffset.UtcNow, "admin", root, new string('B', 64));
            var checkIn = await repository.CheckInVersionAsync(document.Id, "admin", new DocumentVersionCommit(
                new StoredFile(".versions/MARKUP-001/W1/MARKUP-001.SLDPRT", 128, new string('A', 64), DateTimeOffset.UtcNow),
                "批注接口测试版本", new Dictionary<string, string?>(), snapshot, [], []), CancellationToken.None);
            var version = Assert.IsType<DocumentVersion>(checkIn.Version);
            var content = Encoding.UTF8.GetBytes("standalone-edrawings-markup");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

            using var uploadContent = new ByteArrayContent(content);
            uploadContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var upload = await client.PutAsync($"/api/documents/{document.Id}/versions/{version.Id}/markup", uploadContent);
            Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
            var download = await client.GetAsync($"/api/documents/{document.Id}/versions/{version.Id}/markup");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(content, await download.Content.ReadAsByteArrayAsync());
            var versionFilePath = StorageLocationPolicy.ResolveUnder(project.VaultLocation, version.StorageRelativePath);
            Assert.False(File.Exists(versionFilePath));
        }
        finally
        {
            if (Directory.Exists(testRoot)) Directory.Delete(testRoot, true);
        }
    }

    [Fact]
    public async Task PreviewSourceVersionApi_DoesNotReturnLargeVersionSnapshots()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"PREVIEW-SOURCE-{Guid.NewGuid():N}", "预览轻量版本接口验收", "admin", Path.GetTempPath(), Path.GetTempPath()),
            "admin",
            CancellationToken.None);
        var document = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(project.Id, "PREVIEW-001", "大型装配", "PREVIEW-001.SLDASM", DocumentKind.Assembly),
            "admin",
            CancellationToken.None);
        document = await repository.CheckoutAsync(document.Id, "admin", CancellationToken.None);
        var root = new DocumentReferenceNode(Guid.NewGuid(), document.Id, document.DrawingNumber, document.FileName, document.Name, document.Kind, "Default", 1, ReferenceNodeStatus.Normal, document.Revision, "admin", []);
        var snapshot = new CadReferenceSnapshot(Guid.NewGuid(), project.Id, document.Id, DateTimeOffset.UtcNow, "admin", root, new string('B', 64));
        var largeSnapshotValue = new string('X', 3 * 1024 * 1024);
        var checkIn = await repository.CheckInVersionAsync(document.Id, "admin", new DocumentVersionCommit(
            new StoredFile(".versions/PREVIEW-001/W1/PREVIEW-001.SLDASM", 4096, new string('A', 64), DateTimeOffset.UtcNow),
            "大型快照预览测试", new Dictionary<string, string?> { ["LargeSnapshot"] = largeSnapshotValue }, snapshot, [], []), CancellationToken.None);
        var version = Assert.IsType<DocumentVersion>(checkIn.Version);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var response = await client.GetAsync($"/api/documents/{document.Id}/preview-source-version?versionId={version.Id}");

        response.EnsureSuccessStatusCode();
        var responseText = await response.Content.ReadAsStringAsync();
        Assert.True(responseText.Length < 1024, $"预览版本响应不应包含大型快照，实际长度：{responseText.Length}");
        Assert.DoesNotContain("LargeSnapshot", responseText, StringComparison.Ordinal);
        var previewSource = JsonSerializer.Deserialize<DocumentPreviewSourceVersionResponse>(responseText, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(previewSource);
        Assert.Equal(version.Id, previewSource.Id);
        Assert.Equal(version.FileLength, previewSource.FileLength);
        Assert.Equal(version.Sha256, previewSource.Sha256);
    }

    [Fact]
    public async Task BomMaterialMatches_RequireAuthenticationAndValidateLookupField()
    {
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/materials/matches?field=specification&value=NO-SUCH-MODEL")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("engineer", "Engineer"));
        var response = await client.GetAsync("/api/materials/matches?field=specification&value=NO-SUCH-MODEL");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty((await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
        var names = await client.GetAsync("/api/materials/matches?field=name&value=NO-SUCH-NAME");
        Assert.Equal(HttpStatusCode.OK, names.StatusCode);
        Assert.Empty((await names.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/materials/matches?field=brand&value=INVALID")).StatusCode);
    }

    [Fact]
    public async Task BomPropertyMappings_AreReadableByAuthenticatedPluginUsers()
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken("engineer", "Engineer"));

        var response = await client.GetAsync("/api/bom-property-mappings");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var mappings = await response.Content.ReadFromJsonAsync<List<BomPropertyMappingResponse>>();
        Assert.Contains(mappings!, item =>
            item.PdmPropertyKey == "projectNumber"
            && item.SolidWorksProperty == "项目号");
    }

    [Fact]
    public async Task LegacyInitialPasswordRequirementStillApplies()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        var username = $"initial-password-{Guid.NewGuid():N}";
        const string initialPassword = "11111111";
        const string newPassword = "Abc9!xyZ";
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), username, "首次改密测试",
            passwords.Hash(initialPassword), UserRole.Engineer, true, InitialPasswordChangeRequired: true), default);

        using var loginClient = factory.CreateClient();
        async Task<HttpResponseMessage> SignIn(string password, string? replacement = null, string terminal = "web") =>
            await loginClient.PostAsJsonAsync("/api/auth/login", new { username, password, newPassword = replacement, clientType = terminal });

        foreach (var terminal in new[] { "web", "desktop", "solidworks" })
        {
            using var prompt = await SignIn(initialPassword, terminal: terminal);
            Assert.Equal(HttpStatusCode.Conflict, prompt.StatusCode);
            var body = await prompt.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("initial_password_change_required", body.GetProperty("code").GetString());
            Assert.False(body.TryGetProperty("accessToken", out _));
            Assert.False(body.TryGetProperty("resumeToken", out _));
        }

        using var wrong = await SignIn("Wrong112", newPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        foreach (var invalid in new[] { "12345678", "ABCDEFGH", "abc1234", "xxUPTON12", "AbupTon9" })
        {
            using var denied = await SignIn(initialPassword, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        }

        var parallel = await Task.WhenAll(SignIn(initialPassword, newPassword), SignIn(initialPassword, newPassword));
        using var signedIn = Assert.Single(parallel, result => result.StatusCode == HttpStatusCode.OK);
        using var lost = Assert.Single(parallel, result => result != signedIn);
        Assert.Contains(lost.StatusCode, new[] { HttpStatusCode.Conflict, HttpStatusCode.Unauthorized });
        var session = (await signedIn.Content.ReadFromJsonAsync<LoginSessionResponse>())!;
        Assert.False(string.IsNullOrWhiteSpace(session.ResumeToken));
        loginClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        using var profile = await loginClient.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        using var forbiddenChange = await loginClient.PutAsJsonAsync("/api/auth/password", new { currentPassword = newPassword, password = "NextUPTON42" });
        Assert.Equal(HttpStatusCode.BadRequest, forbiddenChange.StatusCode);
        loginClient.DefaultRequestHeaders.Authorization = null;
        using var oldPassword = await SignIn(initialPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, oldPassword.StatusCode);
        using var nextLogin = await SignIn(newPassword);
        Assert.Equal(HttpStatusCode.OK, nextLogin.StatusCode);
    }

    [Fact]
    public async Task CompanyPasswordChangeScheduleAppliesOnceToExistingAccountsWithoutInterruptingLiveSessions()
    {
        await using var isolated = new PdmApiFactory();
        using var admin = isolated.CreateClient();
        using var participant = isolated.CreateClient();
        var repository = isolated.Services.GetRequiredService<IPdmRepository>();
        var passwordService = isolated.Services.GetRequiredService<IPasswordService>();
        var companyId = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var otherCompany = await repository.SaveProjectOrganizationAsync(new(null, "独立验收公司", "Z", "QA", true), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "other-user", "其他公司员工", "test", UserRole.Engineer, true,
            CompanyId: otherCompany.Id), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "inactive-user", "停用账号", "test", UserRole.Engineer, false,
            CompanyId: companyId), default);

        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        admin.DefaultRequestHeaders.Add("X-Company-Id", companyId.ToString());
        const string endpoint = "/api/users/password-change-schedule";
        const string username = "schedule-user";
        const string password = "Initial982";
        const string newPassword = "Updated567";
        async Task<HttpResponseMessage> Create(string name, string initialPassword) =>
            await admin.PostAsJsonAsync("/api/users", new { username = name, displayName = "验收人员", password = initialPassword, role = "Engineer" });
        async Task<HttpResponseMessage> SignIn(string currentPassword, Guid instance, string? replacement = null) =>
            await participant.PostAsJsonAsync("/api/auth/login", new { username, password = currentPassword, newPassword = replacement,
                clientInstanceId = instance, clientType = "web" });
        async Task<HttpResponseMessage> Resume(string resumeToken, Guid instance) =>
            await participant.PostAsJsonAsync("/api/auth/resume", new { resumeToken, clientInstanceId = instance, clientType = "web" });

        using var unsuitable = await Create("weak-password", "11111111");
        Assert.Equal(HttpStatusCode.BadRequest, unsuitable.StatusCode);
        using var created = await Create(username, password);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.False((await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("initialPasswordChangeRequired").GetBoolean());

        var directory = await admin.GetFromJsonAsync<ManagedAccountAccessDirectory>($"/api/users/management-access?companyId={companyId}");
        var status = Assert.IsType<CompanyPasswordChangeSchedule>(directory!.PasswordChangeSchedule);
        Assert.Equal(0L, status.PendingCount);
        var liveInstance = Guid.NewGuid();
        using var firstLogin = await SignIn(password, liveInstance);
        Assert.Equal(HttpStatusCode.OK, firstLogin.StatusCode);
        var session = (await firstLogin.Content.ReadFromJsonAsync<LoginSessionResponse>())!;
        participant.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        var activation = new { companyId, enabled = true, expectedVersion = status.Version };
        using var denied = await participant.PutAsJsonAsync(endpoint, activation);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var wrongCompany = await admin.PutAsJsonAsync(endpoint, new { companyId = otherCompany.Id, enabled = true, expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, wrongCompany.StatusCode);
        using var enabled = await admin.PutAsJsonAsync(endpoint, activation);
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        var scheduled = (await enabled.Content.ReadFromJsonAsync<CompanyPasswordChangeSchedule>())!;
        Assert.Equal(status.AccountCount, scheduled.PendingCount);
        Assert.False((await repository.FindUserAsync("other-user", default))!.NextLoginPasswordChangeRequired);
        Assert.True((await repository.FindUserAsync("inactive-user", default))!.NextLoginPasswordChangeRequired);
        using var stillActive = await participant.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, stillActive.StatusCode);
        using var renewed = await Resume(session.ResumeToken, liveInstance);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        using var otherInstance = await Resume(session.ResumeToken, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Unauthorized, otherInstance.StatusCode);

        using var createdAfter = await Create("after-schedule", password);
        Assert.Equal(HttpStatusCode.Created, createdAfter.StatusCode);
        Assert.False((await repository.FindUserAsync("after-schedule", default))!.RequiresPasswordChangeAtSignIn);

        using var prompt = await SignIn(password, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Conflict, prompt.StatusCode);
        var problem = await prompt.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("initial_password_change_required", problem.GetProperty("code").GetString());
        Assert.False(problem.TryGetProperty("accessToken", out _));
        using var changed = await SignIn(password, Guid.NewGuid(), newPassword);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        using var nextLogin = await SignIn(newPassword, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, nextLogin.StatusCode);
        using var oldPassword = await SignIn(password, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Unauthorized, oldPassword.StatusCode);

        using var duplicate = await admin.PutAsJsonAsync(endpoint, activation);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var canceled = await admin.PutAsJsonAsync(endpoint, new { companyId, enabled = false, expectedVersion = scheduled.Version });
        Assert.Equal(HttpStatusCode.OK, canceled.StatusCode);
        Assert.Equal(0L, (await canceled.Content.ReadFromJsonAsync<CompanyPasswordChangeSchedule>())!.PendingCount);
        Assert.False((await repository.FindUserAsync("inactive-user", default))!.RequiresPasswordChangeAtSignIn);
    }

    [Fact]
    public async Task PersonalSettings_UpdateProfileAndChangePasswordLikeCrm()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        var username = $"profile-{Guid.NewGuid():N}";
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), username, "个人设置测试", passwords.Hash("OldPassword1"), UserRole.Engineer, true), CancellationToken.None);
        var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new { username, password = "OldPassword1" });
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginSessionResponse>();
        Assert.NotNull(login);
        Assert.False(string.IsNullOrWhiteSpace(login.ResumeToken));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);

        var profileResponse = await client.PutAsJsonAsync("/api/auth/profile", new
        {
            nickname = "设计昵称",
            gender = "female",
            landline = "0512-12345678",
            mobilePhone = "13800000000",
            email = "designer@example.com"
        });
        Assert.Equal(HttpStatusCode.OK, profileResponse.StatusCode);
        var profile = await profileResponse.Content.ReadFromJsonAsync<UserProfileResponse>();
        Assert.NotNull(profile);
        Assert.Equal("设计昵称", profile.Nickname);
        Assert.Equal("female", profile.Gender);
        Assert.Equal("designer@example.com", profile.Email);

        var invalidPassword = await client.PutAsJsonAsync("/api/auth/password", new { currentPassword = "wrong", password = "NewPassword2" });
        Assert.Equal(HttpStatusCode.BadRequest, invalidPassword.StatusCode);
        var changedPassword = await client.PutAsJsonAsync("/api/auth/password", new { currentPassword = "OldPassword1", password = "NewPassword2" });
        Assert.Equal(HttpStatusCode.OK, changedPassword.StatusCode);
        var changedLogin = await changedPassword.Content.ReadFromJsonAsync<LoginSessionResponse>();
        Assert.NotNull(changedLogin);
        Assert.True(passwords.Verify("NewPassword2", (await repository.FindUserAsync(username, CancellationToken.None))!.PasswordHash));

        client.DefaultRequestHeaders.Authorization = null;
        var rejectedResume = await client.PostAsJsonAsync("/api/auth/resume", new { resumeToken = login.ResumeToken });
        Assert.Equal(HttpStatusCode.Unauthorized, rejectedResume.StatusCode);
        var resumed = await client.PostAsJsonAsync("/api/auth/resume", new { resumeToken = changedLogin.ResumeToken });
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", changedLogin.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("c")]
    [InlineData("p")]
    [InlineData("o")]
    [InlineData("g")]
    public async Task PersonalSettings_PersistsAllFiveThemesAndRejectsUnknownTheme(string theme)
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        var username = $"theme-{Guid.NewGuid():N}";
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), username, "主题测试", passwords.Hash("ThemeTest1"), UserRole.Engineer, true), CancellationToken.None);
        var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new { username, password = "ThemeTest1" });
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginSessionResponse>();
        Assert.NotNull(login);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        var response = await client.PutAsJsonAsync("/api/auth/profile", new { theme });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var saved = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(theme, saved.RootElement.GetProperty("theme").GetString());
        using var restored = JsonDocument.Parse(await client.GetStringAsync("/api/auth/me"));
        Assert.Equal(theme, restored.RootElement.GetProperty("theme").GetString());
        var rejected = await client.PutAsJsonAsync("/api/auth/profile", new { theme = "unknown" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task ForgotPassword_HidesAccountExistenceAndCreatesAdminResetTask()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        var username = $"reset-{Guid.NewGuid():N}";
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), username, "重置测试用户", passwords.Hash("OldPassword1"), UserRole.Engineer, true), CancellationToken.None);

        var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new { username, password = "OldPassword1" });
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var oldLogin = await loginResponse.Content.ReadFromJsonAsync<LoginSessionResponse>();
        Assert.NotNull(oldLogin);

        client.DefaultRequestHeaders.Authorization = null;
        var unknown = await client.PostAsJsonAsync("/api/auth/password-reset-request", new { username = $"unknown-{Guid.NewGuid():N}", displayName = "未知用户" });
        var mismatch = await client.PostAsJsonAsync("/api/auth/password-reset-request", new { username, displayName = "姓名不匹配" });
        var matched = await client.PostAsJsonAsync("/api/auth/password-reset-request", new { username, displayName = "重置测试用户" });
        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, mismatch.StatusCode);
        Assert.Equal(HttpStatusCode.OK, matched.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var tasks = await client.GetFromJsonAsync<IReadOnlyList<PasswordResetTaskResponse>>("/api/password-reset-requests");
        var task = Assert.Single(tasks!, item => item.Username == username);
        var reset = await client.PutAsJsonAsync($"/api/password-reset-requests/{task.Id}/reset", new { });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.True(passwords.Verify("11111111", (await repository.FindUserAsync(username, CancellationToken.None))!.PasswordHash));
        Assert.DoesNotContain((await client.GetFromJsonAsync<IReadOnlyList<PasswordResetTaskResponse>>("/api/password-reset-requests"))!, item => item.Username == username);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldLogin.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task PasswordResetTasks_UseEffectiveAdministratorRole()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        var operatorUsername = $"reset-effective-admin-{Guid.NewGuid():N}";
        var ordinaryUsername = $"reset-ordinary-planner-{Guid.NewGuid():N}";
        var targetUsername = $"reset-target-{Guid.NewGuid():N}";
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(
            Guid.NewGuid(), operatorUsername, "附加系统管理员", passwords.Hash("OperatorPassword1"), UserRole.PlanningManager, true,
            RoleCodes: [nameof(UserRole.PlanningManager), nameof(UserRole.Administrator)]), CancellationToken.None);
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(
            Guid.NewGuid(), ordinaryUsername, "普通计划管理员", passwords.Hash("PlannerPassword1"), UserRole.PlanningManager, true), CancellationToken.None);
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(
            Guid.NewGuid(), targetUsername, "待重置用户", passwords.Hash("OldPassword1"), UserRole.Engineer, true), CancellationToken.None);

        client.DefaultRequestHeaders.Authorization = null;
        var requested = await client.PostAsJsonAsync("/api/auth/password-reset-request", new { username = targetUsername, displayName = "待重置用户" });
        Assert.Equal(HttpStatusCode.OK, requested.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(operatorUsername, nameof(UserRole.PlanningManager)));
        var tasksResponse = await client.GetAsync("/api/password-reset-requests");
        Assert.Equal(HttpStatusCode.OK, tasksResponse.StatusCode);
        var task = Assert.Single((await tasksResponse.Content.ReadFromJsonAsync<IReadOnlyList<PasswordResetTaskResponse>>())!, item => item.Username == targetUsername);
        var reset = await client.PutAsJsonAsync($"/api/password-reset-requests/{task.Id}/reset", new { });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.True(passwords.Verify("11111111", (await repository.FindUserAsync(targetUsername, CancellationToken.None))!.PasswordHash));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(ordinaryUsername, nameof(UserRole.PlanningManager)));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/password-reset-requests")).StatusCode);
    }

    [Fact]
    public async Task UserAdministration_CreatesUpdatesAndResetsUser()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        var username = $"managed-{Guid.NewGuid():N}";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var created = await client.PostAsJsonAsync("/api/users", new { username, displayName = "受管用户", password = "Initial123", role = nameof(UserRole.Engineer), isActive = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Contains((await client.GetFromJsonAsync<IReadOnlyList<ManagedUserResponse>>("/api/users"))!, user => user.Username == username && user.Role == "Engineer");

        var updated = await client.PutAsJsonAsync($"/api/users/{username}", new
        {
            displayName = "计划用户",
            role = nameof(UserRole.PlanningManager),
            roles = new[] { nameof(UserRole.PlanningManager), nameof(UserRole.Engineer) },
            isActive = true
        });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var account = await repository.FindUserAsync(username, CancellationToken.None);
        Assert.NotNull(account);
        Assert.Equal("计划用户", account.DisplayName);
        Assert.Equal(UserRole.PlanningManager, account.Role);
        Assert.Equal(new[] { nameof(UserRole.PlanningManager), nameof(UserRole.Engineer) }, account.EffectiveRoleCodes);
        Assert.True(await repository.HasUserPermissionAsync(username, account.Role, PermissionCodes.ProjectExecutionAssign, CancellationToken.None));
        Assert.True(await repository.HasUserPermissionAsync(username, account.Role, PermissionCodes.DocumentEdit, CancellationToken.None));

        var reset = await client.PutAsJsonAsync($"/api/users/{username}/reset-password", new { });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.True(passwords.Verify("11111111", (await repository.FindUserAsync(username, CancellationToken.None))!.PasswordHash));
    }

    [Fact]
    public async Task EditSessionApi_RequiresMatchingSessionForHeartbeatAndRelease()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"LOCK-{Guid.NewGuid():N}", "编辑会话接口验收", "admin", @"D:\PDM\Lock", @"D:\Release\Lock"),
            "admin",
            CancellationToken.None);
        var document = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(project.Id, "LOCK-API", "编辑会话图档", "LOCK-API.SLDPRT", DocumentKind.Part),
            "admin",
            CancellationToken.None);
        var sessionId = Guid.NewGuid();
        var staleSessionId = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var checkout = await client.PostAsJsonAsync($"/api/documents/{document.Id}/checkout", new { sessionId, machineName = "API-TEST" });
        Assert.Equal(HttpStatusCode.OK, checkout.StatusCode);
        var heartbeat = await client.PostAsJsonAsync($"/api/edit-sessions/{sessionId}/heartbeat", new { machineName = "API-TEST", documentIds = new[] { document.Id } });
        Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
        using (var heartbeatJson = JsonDocument.Parse(await heartbeat.Content.ReadAsStringAsync()))
            Assert.Contains(document.Id, heartbeatJson.RootElement.GetProperty("activeDocumentIds").EnumerateArray().Select(item => item.GetGuid()));

        var secondCheckout = await client.PostAsJsonAsync($"/api/documents/{document.Id}/checkout", new { sessionId = staleSessionId, machineName = "API-TEST-2" });
        Assert.Equal(HttpStatusCode.Conflict, secondCheckout.StatusCode);
        var staleDiscard = await client.PostAsJsonAsync($"/api/documents/{document.Id}/discard-checkout", new { checkoutSessionId = staleSessionId });
        Assert.Equal(HttpStatusCode.Conflict, staleDiscard.StatusCode);
        var discard = await client.PostAsJsonAsync($"/api/documents/{document.Id}/discard-checkout", new { checkoutSessionId = sessionId });
        Assert.Equal(HttpStatusCode.OK, discard.StatusCode);
    }

    [Fact]
    public async Task EditSessionApi_ReclaimsLegacySessionWithoutMachine()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"RECLAIM-{Guid.NewGuid():N}", "本机过期会话验收", "admin", @"D:\PDM\Reclaim", @"D:\Release\Reclaim"),
            "admin",
            CancellationToken.None);
        var document = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(project.Id, "RECLAIM-API", "本机恢复图档", "RECLAIM-API.SLDPRT", DocumentKind.Part),
            "admin",
            CancellationToken.None);
        var expiredSessionId = Guid.NewGuid();
        var replacementSessionId = Guid.NewGuid();
        var otherMachineSessionId = Guid.NewGuid();
        await repository.CheckoutAsync(document.Id, "admin", expiredSessionId, string.Empty, DateTimeOffset.UtcNow.AddMinutes(15), CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var reclaim = await client.PostAsJsonAsync($"/api/documents/{document.Id}/checkout", new { sessionId = replacementSessionId, machineName = "api-test" });
        Assert.Equal(HttpStatusCode.OK, reclaim.StatusCode);
        using var reclaimJson = JsonDocument.Parse(await reclaim.Content.ReadAsStringAsync());
        Assert.Equal(replacementSessionId, reclaimJson.RootElement.GetProperty("checkoutSessionId").GetGuid());

        var otherMachine = await client.PostAsJsonAsync($"/api/documents/{document.Id}/checkout", new { sessionId = otherMachineSessionId, machineName = "API-TEST-2" });
        Assert.Equal(HttpStatusCode.Conflict, otherMachine.StatusCode);

        var oldHeartbeat = await client.PostAsJsonAsync($"/api/edit-sessions/{expiredSessionId}/heartbeat", new { machineName = "API-TEST", documentIds = new[] { document.Id } });
        Assert.Equal(HttpStatusCode.OK, oldHeartbeat.StatusCode);
        using var heartbeatJson = JsonDocument.Parse(await oldHeartbeat.Content.ReadAsStringAsync());
        Assert.DoesNotContain(document.Id, heartbeatJson.RootElement.GetProperty("activeDocumentIds").EnumerateArray().Select(item => item.GetGuid()));
    }

    [Fact]
    public async Task BomReconciliation_WriteModeReachesWorkflowValidation()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"BOM-READONLY-{Guid.NewGuid():N}", "BOM只读对账验收", "admin", @"D:\PDM\BomReadonly", @"D:\Release\BomReadonly"),
            "admin",
            CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var response = await client.PostAsync($"/api/projects/{project.Id}/boms/generate?apply=true", new StringContent(string.Empty));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var responseText = await response.Content.ReadAsStringAsync();
        Assert.Contains("尚无已存档的设计树", responseText);
        Assert.DoesNotContain("只读预览", responseText);
    }

    [Fact]
    public async Task BomResolve_AcceptsStringTargetKindFromWebClient()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"BOM-{Guid.NewGuid():N}", "BOM分类接口验收", "admin", @"D:\PDM\Bom", @"D:\Release\Bom"),
            "admin",
            CancellationToken.None);
        var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, "BOM-001", "待分类零件", 1, "件", "6061", null, "W1", false)
        {
            IsPendingClassification = true
        };
        await repository.ReplaceBomAsync(project.Id, BomKind.NonStandard, [item], CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        using var content = new StringContent("""{"action":"classify","targetKind":"Standard"}""", Encoding.UTF8, "application/json");
        var response = await client.PostAsync($"/api/projects/{project.Id}/boms/items/{item.Id}/resolve", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var standard = await repository.GetBomAsync(project.Id, BomKind.Standard, CancellationToken.None);
        var resolved = Assert.Single(standard, candidate => candidate.Id == item.Id);
        Assert.False(resolved.IsPendingClassification);
        Assert.True(resolved.IsManuallyOverridden);
        Assert.Equal(BomKind.Standard, resolved.Kind);
    }

    [Fact]
    public async Task BomBatchUpdate_ValidatesAllRowsAndUpdatesSelectedPropertiesTogether()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"BATCH-{Guid.NewGuid():N}", "BOM批量编辑验收", "admin", @"D:\PDM\Batch", @"D:\Release\Batch"),
            "admin",
            CancellationToken.None);
        var first = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, "BATCH-001", "批量零件一", 1, "件", "6061", null, "W1", false) { IsPendingClassification = true };
        var second = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 2, "BATCH-002", "批量零件二", 1, "件", "6061", null, "W1", false) { IsPendingClassification = true };
        await repository.ReplaceBomAsync(project.Id, BomKind.NonStandard, [first, second], CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        using var content = new StringContent($$"""{"itemIds":["{{first.Id}}","{{second.Id}}"],"fields":["kind","brand"],"targetKind":"Standard","brand":"UPTON"}""", Encoding.UTF8, "application/json");
        var response = await client.PatchAsync($"/api/projects/{project.Id}/boms/items/batch", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var standard = await repository.GetBomAsync(project.Id, BomKind.Standard, CancellationToken.None);
        Assert.Equal(2, standard.Count);
        Assert.All(standard, item =>
        {
            Assert.Equal("UPTON", item.Brand);
            Assert.False(item.IsPendingClassification);
            Assert.Equal(BomKind.Standard, item.Kind);
        });

        using var invalidContent = new StringContent($$"""{"itemIds":["{{first.Id}}","{{Guid.NewGuid()}}"],"fields":["brand"],"brand":"不应保存"}""", Encoding.UTF8, "application/json");
        var invalid = await client.PatchAsync($"/api/projects/{project.Id}/boms/items/batch", invalidContent);
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        var unchanged = await repository.GetBomAsync(project.Id, BomKind.Standard, CancellationToken.None);
        Assert.All(unchanged, item => Assert.Equal("UPTON", item.Brand));
    }

    [Fact]
    public async Task BomBatchDelete_PersistentlyExcludesDrawingRowsAndClassificationRestoresThem()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"DELETE-{Guid.NewGuid():N}", "BOM批量删除验收", "admin", @"D:\PDM\Delete", @"D:\Release\Delete"),
            "admin",
            CancellationToken.None);
        var source = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, "DELETE-001", "图纸来源物料", 1, "件", "6061", null, "W1", true)
        {
            Source = "Auto",
            SourceDocumentId = Guid.NewGuid()
        };
        await repository.ReplaceBomAsync(project.Id, BomKind.NonStandard, [source], CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var deleted = await client.PostAsJsonAsync($"/api/projects/{project.Id}/boms/items/batch-delete", new { itemIds = new[] { source.Id }, reason = "接口回收站测试" });

        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.True(Assert.Single(await repository.GetBomAsync(project.Id, BomKind.NonStandard, CancellationToken.None)).IsManuallyExcluded);

        var restored = await client.PostAsJsonAsync($"/api/projects/{project.Id}/boms/items/batch-restore", new { itemIds = new[] { source.Id }, mode = "AsManual" });

        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var restoredItem = Assert.Single(await repository.GetBomAsync(project.Id, BomKind.NonStandard, CancellationToken.None));
        Assert.False(restoredItem.IsManuallyExcluded);
        Assert.Null(restoredItem.SourceDocumentId);
    }

    [Fact]
    public async Task BomNoPublish_RemainsVisibleAndCanBeRestoredThroughApi()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"NO-PUBLISH-{Guid.NewGuid():N}", "BOM不发布验收", "admin", @"D:\PDM\NoPublish", @"D:\Release\NoPublish"),
            "admin",
            CancellationToken.None);
        var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, "STD-001", "公共件", 2, "001", null, "M1", "W1", true);
        await repository.ReplaceBomAsync(project.Id, BomKind.Standard, [item], CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var excluded = await client.PostAsJsonAsync($"/api/projects/{project.Id}/boms/items/release-exclusion", new { itemIds = new[] { item.Id }, excluded = true, reason = "其他项目已发布" });

        Assert.Equal(HttpStatusCode.OK, excluded.StatusCode);
        var excludedItem = Assert.Single(await repository.GetBomAsync(project.Id, BomKind.Standard, CancellationToken.None));
        Assert.False(excludedItem.IsManuallyExcluded);
        Assert.True(excludedItem.IsReleaseExcluded);
        Assert.Equal("其他项目已发布", excludedItem.ReleaseExclusionReason);

        var restored = await client.PostAsJsonAsync($"/api/projects/{project.Id}/boms/items/release-exclusion", new { itemIds = new[] { item.Id }, excluded = false, reason = "" });

        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var restoredItem = Assert.Single(await repository.GetBomAsync(project.Id, BomKind.Standard, CancellationToken.None));
        Assert.False(restoredItem.IsReleaseExcluded);
        Assert.Null(restoredItem.ReleaseExclusionReason);
    }

    [Fact]
    public async Task Administrator_CreatesNumberedHierarchyAndEngineerCannotDelete()
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var response = await client.PostAsJsonAsync("/api/projects", new
        {
            organizationId = "70000000-0000-0000-0000-000000000001",
            projectTypeCode = "P",
            equipmentTypeCode = 2,
            customerId = "c0046500-0000-0000-0000-000000000001",
            name = "项目创建接口验收",
            projectAlias = "验收别名",
            signedDate = "2026-08-13",
            quantity = 2
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ProjectResponse>();
        Assert.NotNull(created);
        Assert.Matches("^P7[0-9]{5}$", created.Code);
        Assert.Matches("^AK-2-C00465-[0-9]{3}-00$", created.DeviceModel);
        Assert.Equal(2, created.SerialNumbers.Count);
        Assert.Equal(int.Parse(created.SerialNumbers[0]) + 1, int.Parse(created.SerialNumbers[1]));
        Assert.Equal(Path.Combine(factory.VaultRoot, created.Code, created.Code + "-0"), created.VaultLocation);

        var childResponse = await client.PostAsJsonAsync($"/api/projects/{created.Id}/children", new
        {
            name = "子项目一",
            projectAlias = "子项目别名",
            quantity = 2
        });
        Assert.Equal(HttpStatusCode.Created, childResponse.StatusCode);
        var child = await childResponse.Content.ReadFromJsonAsync<ProjectResponse>();
        Assert.NotNull(child);
        Assert.Equal($"{created.Code}-1", child.Code);
        Assert.Matches("^AK-2-C00465-[0-9]{3}-01$", child.DeviceModel);
        Assert.Equal(2, child.SerialNumbers.Count);

        var secondChildResponse = await client.PostAsJsonAsync($"/api/projects/{created.Id}/children", new { name = "子项目二", quantity = 1 });
        var secondChild = await secondChildResponse.Content.ReadFromJsonAsync<ProjectResponse>();
        Assert.Equal($"{created.Code}-2", secondChild!.Code);
        Assert.Matches("^AK-2-C00465-[0-9]{3}-02$", secondChild.DeviceModel);
        Assert.Single(secondChild.SerialNumbers);

        var childUrl = $"/api/projects/{created.Id}/children";
        var invalidBatch = await client.PostAsJsonAsync(childUrl, new
        {
            items = new[] { new { name = "第一行有效但不应保存", quantity = 1 }, new { name = "第二行数量无效", quantity = 0 } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidBatch.StatusCode);

        var validBatch = await client.PostAsJsonAsync(childUrl, new
        {
            items = new[]
            {
                new { name = " 批量子项目甲 ", projectAlias = " 子项目别名甲 ", quantity = 3 },
                new { name = "批量子项目乙", projectAlias = " ", quantity = 1 }
            }
        });
        Assert.Equal(HttpStatusCode.Created, validBatch.StatusCode);
        var children = await validBatch.Content.ReadFromJsonAsync<Project[]>();
        Assert.NotNull(children);
        Assert.Equal(new[] { $"{created.Code}-3", $"{created.Code}-4" }, children.Select(project => project.Code));
        Assert.Equal(new[] { "批量子项目甲", "批量子项目乙" }, children.Select(project => project.Name));
        Assert.Equal("子项目别名甲", children[0].ProjectAlias);
        Assert.Null(children[1].ProjectAlias);
        Assert.Equal(new[] { 3, 1 }, children.Select(project => project.Quantity));
        Assert.Equal(4, children.SelectMany(project => project.SerialNumbers).Distinct().Count());
        Assert.All(children, project => Assert.Equal(created.Id, project.ParentProjectId));

        var registerOnParent = await client.PostAsJsonAsync($"/api/projects/{created.Id}/documents/register", new
        {
            drawingNumber = "MAIN-WITH-CHILD",
            name = "主项目图档",
            fileName = "MAIN-WITH-CHILD.SLDASM",
            kind = DocumentKind.Assembly,
            sourceSha256 = new string('A', 64)
        });
        Assert.Equal(HttpStatusCode.OK, registerOnParent.StatusCode);
        Guid modelDocumentId;
        using (var registered = JsonDocument.Parse(await registerOnParent.Content.ReadAsStringAsync()))
        {
            Assert.NotEqual(Guid.Empty, registered.RootElement.GetProperty("folderId").GetGuid());
            modelDocumentId = registered.RootElement.GetProperty("id").GetGuid();
        }

        var duplicatePreflight = await client.PostAsJsonAsync($"/api/projects/{created.Id}/documents/registration-preflight", new
        {
            candidates = new[]
            {
                new
                {
                    candidateKey = "same-main",
                    fileName = "MAIN-WITH-CHILD.SLDASM",
                    kind = DocumentKind.Assembly,
                    sourceSha256 = new string('A', 64)
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, duplicatePreflight.StatusCode);
        using (var preflight = JsonDocument.Parse(await duplicatePreflight.Content.ReadAsStringAsync()))
        {
            var match = Assert.Single(preflight.RootElement.EnumerateArray());
            Assert.Equal((int)DocumentRegistrationMatchKind.SameNameSameContent, match.GetProperty("matchKind").GetInt32());
            Assert.Equal(modelDocumentId, match.GetProperty("existingDocumentId").GetGuid());
        }

        var registerDrawing = await client.PostAsJsonAsync($"/api/projects/{created.Id}/documents/register", new
        {
            drawingNumber = "MAIN-WITH-CHILD",
            name = "主项目工程图",
            fileName = "MAIN-WITH-CHILD.SLDDRW",
            kind = DocumentKind.Drawing,
            relatedModelDocumentId = modelDocumentId,
            sourceSha256 = new string('B', 64)
        });
        Assert.Equal(HttpStatusCode.OK, registerDrawing.StatusCode);
        using var registeredDrawing = JsonDocument.Parse(await registerDrawing.Content.ReadAsStringAsync());
        var drawingDocumentId = registeredDrawing.RootElement.GetProperty("id").GetGuid();

        var relationResponse = await client.GetAsync($"/api/projects/{created.Id}/document-relations");
        Assert.Equal(HttpStatusCode.OK, relationResponse.StatusCode);
        using var relations = JsonDocument.Parse(await relationResponse.Content.ReadAsStringAsync());
        var relation = Assert.Single(relations.RootElement.EnumerateArray());
        Assert.Equal(modelDocumentId, relation.GetProperty("modelDocumentId").GetGuid());
        Assert.Equal(drawingDocumentId, relation.GetProperty("drawingDocumentId").GetGuid());

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("engineer", "Engineer"));
        var engineerBatchCreate = await client.PostAsJsonAsync(childUrl, new { items = new[] { new { name = "未授权创建", quantity = 1 } } });
        Assert.Equal(HttpStatusCode.Forbidden, engineerBatchCreate.StatusCode);
        var engineerDelete = await client.DeleteAsync($"/api/projects/{created.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, engineerDelete.StatusCode);
    }

    [Fact]
    public async Task Administrator_SynchronizesU9CustomersAndMaintainsRolePermissionsWhileManualCustomerEndpointIsRemoved()
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var manualCustomerResponse = await client.PostAsJsonAsync("/api/customers", new { code = "C00999", name = "手工客户", isActive = true });
        Assert.Equal(HttpStatusCode.MethodNotAllowed, manualCustomerResponse.StatusCode);

        var saveU9Settings = await client.PutAsJsonAsync("/api/u9-material-integration", new
        {
            baseUrl = "http://u9.example.test/U9",
            enterpriseCode = "01",
            organizationCode = "7",
            userCode = "pdm",
            clientId = "PDM",
            clientSecret = "test-secret",
            itemCreatePath = U9MaterialContract.CreatePath,
            itemQueryPath = U9MaterialContract.QueryPath,
            itemModifyPath = U9MaterialContract.ModifyPath,
            itemDeletePath = U9MaterialContract.DeletePath,
            writeEnabled = false
        });
        Assert.True(saveU9Settings.IsSuccessStatusCode, await saveU9Settings.Content.ReadAsStringAsync());

        var saveCrmSettings = await client.PutAsJsonAsync("/api/crm-integration", new
        {
            baseUrl = "",
            username = "",
            password = (string?)null,
            autoSyncEnabled = true,
            autoSyncIntervalMinutes = 30
        });
        Assert.True(saveCrmSettings.IsSuccessStatusCode, await saveCrmSettings.Content.ReadAsStringAsync());
        var crmSettings = await saveCrmSettings.Content.ReadFromJsonAsync<CrmIntegrationSettingsResponse>();
        Assert.NotNull(crmSettings);
        Assert.True(crmSettings.PasswordConfigured);
        Assert.Equal("http://u9.example.test/U9", crmSettings.BaseUrl);
        Assert.Equal("pdm", crmSettings.Username);
        Assert.True(crmSettings.AutoSyncEnabled);
        Assert.Equal(30, crmSettings.AutoSyncIntervalMinutes);
        using (var settingsJson = JsonDocument.Parse(await saveCrmSettings.Content.ReadAsStringAsync()))
            Assert.False(settingsJson.RootElement.TryGetProperty("password", out _));
        var disableAutomaticSync = await client.PutAsJsonAsync("/api/crm-integration", new
        {
            baseUrl = "",
            username = "",
            password = (string?)null,
            autoSyncEnabled = false,
            autoSyncIntervalMinutes = 30
        });
        Assert.True(disableAutomaticSync.IsSuccessStatusCode, await disableAutomaticSync.Content.ReadAsStringAsync());

        var testConnection = await client.PostAsync("/api/crm-integration/test", null);
        Assert.Equal(HttpStatusCode.OK, testConnection.StatusCode);
        var testResult = await testConnection.Content.ReadFromJsonAsync<CrmConnectionTestResponse>();
        Assert.Equal(3, testResult!.CustomerCount);
        Assert.Equal(0, testResult.SkippedCount);

        var syncResponse = await client.PostAsync("/api/crm-integration/sync", null);
        Assert.Equal(HttpStatusCode.OK, syncResponse.StatusCode);
        var syncResult = await syncResponse.Content.ReadFromJsonAsync<CrmCustomerSyncResponse>();
        Assert.Equal(3, syncResult!.CustomerCount);
        Assert.Equal(0, syncResult.SkippedCount);
        var customers = await client.GetFromJsonAsync<List<CustomerResponse>>("/api/customers");
        Assert.Contains(customers!, item => item.Code == "C00999" && item.Name == "U9C接口客户");
        Assert.NotNull(factory.Services.GetRequiredService<TestU9OpenApiClient>().LastRequest);

        var settings = await client.GetFromJsonAsync<SystemSettingsResponse>("/api/system-settings");
        Assert.Equal(factory.VaultRoot, settings!.VaultRoot);
        var equipmentTypes = await client.GetFromJsonAsync<List<EquipmentTypeResponse>>("/api/system-settings/equipment-types");
        Assert.Equal(100, equipmentTypes!.Count);
        var equipmentResponse = await client.PutAsJsonAsync("/api/system-settings/equipment-types/99", new { name = "停用验收类型", isActive = false });
        Assert.Equal(HttpStatusCode.OK, equipmentResponse.StatusCode);
        var numberingOptions = await client.GetFromJsonAsync<NumberingOptionsResponse>("/api/project-numbering/options");
        Assert.DoesNotContain(numberingOptions!.EquipmentTypes, item => item.Code == 99);

        var directory = await client.GetFromJsonAsync<RolePermissionDirectoryResponse>("/api/role-permissions");
        Assert.Contains(directory!.Permissions, permission => permission.Code == PermissionCodes.ProjectDesignerAssign);
        var engineer = Assert.Single(directory.Roles, role => role.Role == nameof(UserRole.Engineer));
        var originalPermissions = engineer.Permissions;
        try
        {
            var response = await SetRolePermissionsThroughCenterAsync("Engineer", [PermissionCodes.DocumentEdit]);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var updated = await client.GetFromJsonAsync<RolePermissionDirectoryResponse>("/api/role-permissions");
            var updatedEngineer = Assert.Single(updated!.Roles, role => role.Role == nameof(UserRole.Engineer));
            Assert.Contains("document.register", updatedEngineer.Permissions);
            Assert.Contains("document.checkout", updatedEngineer.Permissions);
            Assert.Contains("document.archive", updatedEngineer.Permissions);
            Assert.Contains("document.restore", updatedEngineer.Permissions);
            Assert.Contains(PermissionCodes.ProjectContentView, updatedEngineer.Permissions);
            Assert.Contains(PermissionCodes.ProjectView, updatedEngineer.Permissions);
        }
        finally
        {
            (await SetRolePermissionsThroughCenterAsync("Engineer", originalPermissions)).EnsureSuccessStatusCode();
        }

        var removedEndpoint = await client.PutAsJsonAsync("/api/projects/11111111-1111-1111-1111-111111111111/responsibles", new { usernames = new[] { "admin" } });
        Assert.False(removedEndpoint.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Administrator_CreatesAndDeletesOnlyCustomRoles()
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var roleName = $"自定义角色-{Guid.NewGuid():N}";

        var roleCode = await CreateRoleThroughCenterAsync(roleName);
        var createdDirectory = await client.GetFromJsonAsync<RolePermissionDirectoryResponse>("/api/role-permissions");
        var created = Assert.Single(createdDirectory!.Roles, role => role.Name == roleName);
        Assert.False(created.IsSystem);
        Assert.Equal(roleCode, created.Role);
        Assert.Contains(PermissionCodes.ProjectView, created.Permissions);

        var settings = await factory.Services.GetRequiredService<IPdmRepository>().GetAuthorizationSettingsAsync(default);
        var deletedResponse = await client.PutAsJsonAsync("/api/authorization-center", settings with { Templates = settings.Templates.Where(template => template.RoleCode != roleCode).ToArray() });
        Assert.Equal(HttpStatusCode.OK, deletedResponse.StatusCode);
        var deletedDirectory = await client.GetFromJsonAsync<RolePermissionDirectoryResponse>("/api/role-permissions");
        Assert.DoesNotContain(deletedDirectory!.Roles, role => role.Role == created.Role);

        var protectedResponse = await client.DeleteAsync("/api/role-permissions/Administrator");
        Assert.False(protectedResponse.IsSuccessStatusCode);
        Assert.Contains((await client.GetFromJsonAsync<RolePermissionDirectoryResponse>("/api/role-permissions"))!.Roles,
            role => role.Role == nameof(UserRole.Administrator) && role.IsSystem);
    }

    [Fact]
    public async Task ProjectContentVisibility_FollowsRolePermissionSetting()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var username = $"role-content-{Guid.NewGuid():N}";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        await CreateRoleThroughCenterAsync($"内容权限验收-{Guid.NewGuid():N}");
        var createdDirectory = await client.GetFromJsonAsync<RolePermissionDirectoryResponse>("/api/role-permissions");
        var role = Assert.Single(createdDirectory!.Roles, item => item.Name.StartsWith("内容权限验收-", StringComparison.Ordinal));

        var metadataOnly = await SetRolePermissionsThroughCenterAsync(role.Role, [PermissionCodes.ProjectView]);
        Assert.Equal(HttpStatusCode.OK, metadataOnly.StatusCode);
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(
            Guid.NewGuid(), username, "内容权限验收用户", "unused", UserRole.Engineer, true,
            RoleCode: role.Role, CompanyId: Guid.Parse("70000000-0000-0000-0000-000000000001")), CancellationToken.None);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(username, "Engineer"));
        var metadataProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        Assert.False(Assert.Single(metadataProjects!, item => item.Id == Guid.Parse("11111111-1111-1111-1111-111111111111")).CanReadContent);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/projects/11111111-1111-1111-1111-111111111111/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/projects/11111111-1111-1111-1111-111111111111/folder-documents")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var contentEnabled = await SetRolePermissionsThroughCenterAsync(role.Role, [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            ProjectCenterPermissions.Tab("documents"), "document.view"]);
        Assert.Equal(HttpStatusCode.OK, contentEnabled.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(username, "Engineer"));
        var contentProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        Assert.True(Assert.Single(contentProjects!, item => item.Id == Guid.Parse("11111111-1111-1111-1111-111111111111")).CanReadContent);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/projects/11111111-1111-1111-1111-111111111111/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/projects/11111111-1111-1111-1111-111111111111/folder-documents")).StatusCode);
    }

    [Fact]
    public async Task Administrator_DeletesOnlyProjectsWithoutBusinessData()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"DELETE-{Guid.NewGuid():N}", "管理员删除验收", "admin", @"D:\PDM\Delete", @"D:\Release\Delete"),
            "admin",
            CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var deleteResponse = await client.DeleteAsync($"/api/projects/{project.Id}");

        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        Assert.Null(await repository.FindProjectAsync(project.Id, CancellationToken.None));
        var audit = await repository.ListAuditAsync("admin", UserRole.Administrator, 100, CancellationToken.None);
        Assert.Contains(audit, entry => entry.Action == "project.delete" && entry.EntityId == project.Id.ToString());

        var protectedResponse = await client.DeleteAsync("/api/projects/11111111-1111-1111-1111-111111111111");
        Assert.Equal(HttpStatusCode.Conflict, protectedResponse.StatusCode);
        Assert.Contains("受控图档", await protectedResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Engineer_CanReadProjectContentWhenRolePermissionAllows()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var seedProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Assert.True(await repository.HasProjectReadAccessAsync(seedProjectId, "engineer", UserRole.Engineer, CancellationToken.None));
        Assert.True(await repository.HasProjectContentReadAccessAsync(seedProjectId, "engineer", UserRole.Engineer, CancellationToken.None));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("unassigned", "Engineer"));

        var projectsResponse = await client.GetAsync("/api/projects");
        Assert.Equal(HttpStatusCode.OK, projectsResponse.StatusCode);
        var projects = await projectsResponse.Content.ReadFromJsonAsync<List<ProjectResponse>>();
        var visibleProject = Assert.Single(projects!, item => item.Id == seedProjectId);
        Assert.True(visibleProject.CanReadContent);
        Assert.NotNull(visibleProject.DocumentCount);
        Assert.NotNull(visibleProject.BusinessStatus);

        var response = await client.GetAsync("/api/projects/11111111-1111-1111-1111-111111111111");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var project = await response.Content.ReadFromJsonAsync<ProjectResponse>();
        Assert.NotNull(project);
        Assert.Equal(seedProjectId, project.Id);
        Assert.True(project.CanReadContent);

        var documentResponse = await client.GetAsync("/api/documents/22222222-2222-2222-2222-222222222222/versions");
        Assert.Equal(HttpStatusCode.OK, documentResponse.StatusCode);

        var versionsResponse = await client.GetAsync("/api/projects/11111111-1111-1111-1111-111111111111/versions");
        Assert.Equal(HttpStatusCode.OK, versionsResponse.StatusCode);

        var auditResponse = await client.GetAsync("/api/projects/11111111-1111-1111-1111-111111111111/audit?take=20");
        Assert.Equal(HttpStatusCode.OK, auditResponse.StatusCode);

        var counterResponse = await client.PutAsJsonAsync("/api/project-numbering/organizations/70000000-0000-0000-0000-000000000001/counters", new { currentProjectSequence = 2130, currentSerialSequence = 6071 });
        Assert.Equal(HttpStatusCode.Forbidden, counterResponse.StatusCode);
    }

    [Fact]
    public async Task ProjectWorkspaceFeeds_ReturnOnlyAccessibleProjectDataAndAssignedTasks()
    {
        // 仅在当前内存宿主为样例审批人建立独立授权，不借用其他测试修改过的账号或权限。
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var name = $"待办验收-{Guid.NewGuid():N}";
        var roles = await ApiTestAuthorization.CreateRoleAsync(repository, name, "隔离待办测试", "developer", default);
        var code = roles.Roles.Single(role => role.Name == name).Role;
        await ApiTestAuthorization.GrantRoleAsync(repository, code, AuthorizationActions.BusinessNotifications,
            PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Write,
            ProjectCenterPermissions.Tab("release"), ProjectCenterPermissions.Tab("records"), PermissionCodes.ReleaseNodeApprove);
        await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), "赵经理", "赵经理", "unused",
            UserRole.Engineer, true, RoleCode: code), default);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("赵经理", "Engineer"));

        var taskResponse = await client.GetAsync("/api/approval-tasks/mine");
        Assert.Equal(HttpStatusCode.OK, taskResponse.StatusCode);
        var tasks = await taskResponse.Content.ReadFromJsonAsync<List<MyApprovalTaskResponse>>();
        var task = Assert.Single(tasks!);
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), task.ProjectId);
        Assert.Equal("PRJ-2026-018", task.ProjectCode);
        Assert.Equal("RP-2026-018-003", task.ReleasePackageNumber);
        Assert.Equal(ApprovalStage.Approval, task.Stage);

        var versionsResponse = await client.GetAsync("/api/projects/11111111-1111-1111-1111-111111111111/versions");
        Assert.Equal(HttpStatusCode.OK, versionsResponse.StatusCode);
        Assert.NotNull(await versionsResponse.Content.ReadFromJsonAsync<List<ProjectVersionResponse>>());

        var auditResponse = await client.GetAsync("/api/projects/11111111-1111-1111-1111-111111111111/audit?take=20");
        Assert.Equal(HttpStatusCode.OK, auditResponse.StatusCode);
        Assert.NotNull(await auditResponse.Content.ReadFromJsonAsync<List<AuditResponse>>());
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(template => template.RoleCode == code
                ? template with { Grants = template.Grants.Where(grant => grant.Permission != AuthorizationActions.BusinessNotifications).ToArray() }
                : template).ToArray()
        }, settings.Revision, default);
        // 撤销业务通知后只保留本人当前签批节点的待办。
        var assigned = Assert.Single((await client.GetFromJsonAsync<List<MyApprovalTaskResponse>>("/api/approval-tasks/mine"))!);
        Assert.Equal(task.Id, assigned.Id);
        Assert.True(assigned.CanDecide);
        Assert.Equal("release", assigned.AssignedKind);
    }

    [Fact]
    public async Task StaffingApi_RequiresMainProjectStaffingPermissionForCollaborativeManagers()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        if (await repository.FindUserAsync("admin", default) is null)
            await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), "admin", "系统管理员", "unused", UserRole.Administrator, true), default);
        var project = await repository.CreateNumberedProjectAsync(new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "协同项目经理授权验收", null, new(2026, 10, 3), 1, "admin", "D:/test", "D:/release"), default);
        var division = await repository.SaveOrganizationUnitAsync(new(null, project.OrganizationId!.Value, null,
            "STAFFING-QA", "人员分配测试事业部", OrganizationUnitKind.BusinessDivision, true, 1, true), default);
        await repository.SetProjectExecutionUnitAsync(project.Id, division.Id, "admin", default);
        foreach (var user in new[] { "staffing-manager", "staffing-collaborator" })
        {
            await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), user, user, "unused", UserRole.ProductionViewer, true), default);
            await repository.SetOrganizationMembershipsAsync(user, [division.Id], division.Id, default);
        }

        var url = $"/api/projects/{project.Id}/staffing";
        var staffing = new { primaryProjectManager = "staffing-manager", collaborativeProjectManagers = new[] { "staffing-collaborator" }, designLeads = Array.Empty<string>() };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("staffing-collaborator", "ProductionViewer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url, staffing)).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var response = await client.PutAsJsonAsync(url, staffing);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(staffing.collaborativeProjectManagers, (await response.Content.ReadFromJsonAsync<Project>())!.CollaborativeProjectManagers);
    }

    [Fact]
    public async Task OrganizationAndStaffing_EnforcesDivisionAssignmentAndCrossDivisionChildScope()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        foreach (var user in new[]
        {
            new UserAccount(Guid.NewGuid(), "plan-user", "计划管理", "unused", UserRole.PlanningManager, true),
            new UserAccount(Guid.NewGuid(), "division-manager", "事业部负责人", "unused", UserRole.Engineer, true, RoleCode: UserRole.BusinessUnitManager.ToString()),
            new UserAccount(Guid.NewGuid(), "project-manager", "项目经理", "unused", UserRole.Engineer, true, RoleCode: "ProjectManager"),
            new UserAccount(Guid.NewGuid(), "project-manager-2", "协同项目经理", "unused", UserRole.Engineer, true, RoleCode: "ProjectManager"),
            new UserAccount(Guid.NewGuid(), "design-lead", "设计负责人", "unused", UserRole.Engineer, true),
            new UserAccount(Guid.NewGuid(), "design-lead-2", "协同主设", "unused", UserRole.Engineer, true),
            new UserAccount(Guid.NewGuid(), "mechanical-supervisor", "机械主管", "unused", UserRole.Approver, true, RoleCode: "MechanicalManager"),
            new UserAccount(Guid.NewGuid(), "designer-own", "本事业部设计", "unused", UserRole.Engineer, true),
            new UserAccount(Guid.NewGuid(), "designer-other", "跨事业部设计", "unused", UserRole.Engineer, true),
            new UserAccount(Guid.NewGuid(), "production-user", "生产人员", "unused", UserRole.ProductionViewer, true),
            new UserAccount(Guid.NewGuid(), "legacy-procurement", "采购人员", "unused", UserRole.Engineer, true, RoleCode: "ProcurementSpecialist"),
            new UserAccount(Guid.NewGuid(), "staffing-no-membership", "无组织归属人员", "unused", UserRole.ProductionViewer, true, CompanyId: Guid.Parse("70000000-0000-0000-0000-000000000001")),
            new UserAccount(Guid.NewGuid(), "staffing-inactive", "停用人员", "unused", UserRole.Engineer, false, CompanyId: Guid.Parse("70000000-0000-0000-0000-000000000001")),
            new UserAccount(Guid.NewGuid(), "staffing-other-company", "其他公司人员", "unused", UserRole.Engineer, true, CompanyId: Guid.Parse("30000000-0000-0000-0000-000000000001"))
        })
        {
            if (await repository.FindUserAsync(user.Username, CancellationToken.None) is null)
                await ApiTestAuthorization.CreateUserAsync(repository, user, CancellationToken.None);
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        if (await repository.FindUserAsync("admin", CancellationToken.None) is null)
            await ApiTestAuthorization.CreateUserAsync(repository, new UserAccount(Guid.NewGuid(), "admin", "系统管理员", "unused", UserRole.Administrator, true), CancellationToken.None);

        var division = await CreateUnitAsync("DIV-A-" + Guid.NewGuid().ToString("N")[..6], "自动化事业部");
        var otherDivision = await CreateUnitAsync("DIV-B-" + Guid.NewGuid().ToString("N")[..6], "机器人事业部");
        var procurement = await CreateUnitAsync("PROC-" + Guid.NewGuid().ToString("N")[..6], "采购部", OrganizationUnitKind.Department, false, division.Id);
        foreach (var username in new[] { "division-manager", "project-manager", "project-manager-2", "design-lead", "design-lead-2", "mechanical-supervisor", "designer-own", "production-user" })
            await PutMembershipAsync(username, division.Id);
        await PutMembershipAsync("designer-other", otherDivision.Id);
        await PutMembershipAsync("legacy-procurement", procurement.Id);

        var managersResponse = await client.PutAsJsonAsync($"/api/organization-units/{division.Id}/managers", new { primaryManager = "division-manager", collaborativeManagers = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, managersResponse.StatusCode);

        var projectResponse = await client.PostAsJsonAsync("/api/projects", new
        {
            organizationId = "70000000-0000-0000-0000-000000000001",
            projectTypeCode = "P", equipmentTypeCode = 2,
            customerId = "c0046500-0000-0000-0000-000000000001",
            name = "组织权限验收项目", signedDate = "2026-08-14", quantity = 1
        });
        var project = await projectResponse.Content.ReadFromJsonAsync<Project>();
        Assert.Equal(HttpStatusCode.Created, projectResponse.StatusCode);
        Assert.NotNull(project);
        var childResponse = await client.PostAsJsonAsync($"/api/projects/{project.Id}/children", new { name = "分配子项目", quantity = 1 });
        var child = await childResponse.Content.ReadFromJsonAsync<Project>();
        var siblingResponse = await client.PostAsJsonAsync($"/api/projects/{project.Id}/children", new { name = "未分配兄弟子项目", quantity = 1 });
        var sibling = await siblingResponse.Content.ReadFromJsonAsync<Project>();
        Assert.NotNull(child);
        Assert.NotNull(sibling);
        Assert.Empty(child.Designers);
        Assert.Empty(sibling.Designers);

        var administratorProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        var administratorMain = Assert.Single(administratorProjects!, item => item.Id == project.Id);
        Assert.True(administratorMain.CanAssignExecutionUnit);
        Assert.False(administratorMain.CanManageMainStaffing);

        var administratorExecutionResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/execution-unit", new { executionUnitId = division.Id });
        Assert.Equal(HttpStatusCode.OK, administratorExecutionResponse.StatusCode);
        administratorProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        administratorMain = Assert.Single(administratorProjects!, item => item.Id == project.Id);
        Assert.True(administratorMain.CanManageMainStaffing);
        Assert.True(administratorMain.CanAssignDesigners);

        var administratorStaffingResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/staffing", new
        {
            primaryProjectManager = "project-manager", collaborativeProjectManagers = Array.Empty<string>(), designLeads = new[] { "design-lead", "designer-other", "staffing-no-membership" }
        });
        Assert.Equal(HttpStatusCode.OK, administratorStaffingResponse.StatusCode);
        Assert.Equal(new[] { "design-lead", "designer-other", "staffing-no-membership" },
            (await administratorStaffingResponse.Content.ReadFromJsonAsync<Project>())!.DesignLeads);

        foreach (var candidate in new[] { "staffing-inactive", "staffing-other-company" })
        {
            var invalidLead = await client.PutAsJsonAsync($"/api/projects/{project.Id}/staffing", new
            {
                primaryProjectManager = "project-manager", collaborativeProjectManagers = Array.Empty<string>(), designLeads = new[] { candidate }
            });
            Assert.Equal(HttpStatusCode.BadRequest, invalidLead.StatusCode);

            var invalidManager = await client.PutAsJsonAsync($"/api/projects/{project.Id}/staffing", new
            {
                primaryProjectManager = candidate, collaborativeProjectManagers = Array.Empty<string>()
            });
            Assert.Equal(HttpStatusCode.BadRequest, invalidManager.StatusCode);

            var invalidCollaborator = await client.PutAsJsonAsync($"/api/projects/{project.Id}/staffing", new
            {
                primaryProjectManager = "project-manager", collaborativeProjectManagers = new[] { candidate }
            });
            Assert.Equal(HttpStatusCode.BadRequest, invalidCollaborator.StatusCode);
        }
        var companyStaffing = await client.PutAsJsonAsync($"/api/projects/{project.Id}/staffing", new
        {
            primaryProjectManager = "designer-other", collaborativeProjectManagers = new[] { "staffing-no-membership" }
        });
        Assert.Equal(HttpStatusCode.OK, companyStaffing.StatusCode);
        var companyStaffingProject = (await companyStaffing.Content.ReadFromJsonAsync<Project>())!;
        Assert.Equal("designer-other", companyStaffingProject.PrimaryProjectManager);
        Assert.Equal(new[] { "staffing-no-membership" }, companyStaffingProject.CollaborativeProjectManagers);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("plan-user", "PlanningManager"));
        var planningProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        var planningMain = Assert.Single(planningProjects!, item => item.Id == project.Id);
        Assert.True(planningMain.CanAssignExecutionUnit);
        Assert.True(planningMain.CanReadContent);
        Assert.True(await repository.HasProjectReadAccessAsync(project.Id, "plan-user", UserRole.PlanningManager, CancellationToken.None));
        Assert.True(await repository.HasProjectContentReadAccessAsync(project.Id, "plan-user", UserRole.PlanningManager, CancellationToken.None));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/projects/{project.Id}/documents")).StatusCode);
        var executionResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/execution-unit", new { executionUnitId = division.Id });
        Assert.Equal(HttpStatusCode.OK, executionResponse.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("division-manager", "Engineer"));
        var staffingResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/staffing", new
        {
            primaryProjectManager = "project-manager", collaborativeProjectManagers = new[] { "project-manager-2" }, designLeads = new[] { "design-lead", "design-lead-2" }
        });
        Assert.Equal(HttpStatusCode.OK, staffingResponse.StatusCode);
        var staffingProject = await staffingResponse.Content.ReadFromJsonAsync<Project>();
        Assert.Equal(new[] { "design-lead", "design-lead-2" }, staffingProject!.DesignLeads);

        var divisionManagerProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        Assert.True(Assert.Single(divisionManagerProjects!, item => item.Id == project.Id).CanAssignDesigners);
        Assert.True(Assert.Single(divisionManagerProjects!, item => item.Id == child.Id).CanAssignDesigners);
        var divisionManagerMainDesignersResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/designers", new { designers = new[] { "designer-own" } });
        Assert.Equal(HttpStatusCode.OK, divisionManagerMainDesignersResponse.StatusCode);
        var divisionManagerDesignersResponse = await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = new[] { "designer-own" } });
        Assert.Equal(HttpStatusCode.OK, divisionManagerDesignersResponse.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("project-manager", "Engineer"));
        var projectManagerProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        Assert.True(Assert.Single(projectManagerProjects!, item => item.Id == project.Id).CanAssignDesigners);
        Assert.True(Assert.Single(projectManagerProjects!, item => item.Id == child.Id).CanAssignDesigners);
        var projectManagerDesignersResponse = await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = new[] { "designer-own" } });
        Assert.Equal(HttpStatusCode.OK, projectManagerDesignersResponse.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("design-lead", "Engineer"));
        var mainDesignersResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/designers", new { designers = new[] { "staffing-no-membership" } });
        Assert.Equal(HttpStatusCode.OK, mainDesignersResponse.StatusCode);
        Assert.Equal(new[] { "staffing-no-membership" }, (await mainDesignersResponse.Content.ReadFromJsonAsync<Project>())!.Designers);
        var companyDesigners = new[] { "production-user", "legacy-procurement", "staffing-no-membership" };
        var companyDesignersResponse = await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = companyDesigners });
        Assert.Equal(HttpStatusCode.OK, companyDesignersResponse.StatusCode);
        Assert.Equal(companyDesigners, (await companyDesignersResponse.Content.ReadFromJsonAsync<Project>())!.Designers);
        foreach (var candidate in new[] { "staffing-inactive", "staffing-other-company" })
        {
            var invalidDesigners = await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = new[] { "designer-own", candidate } });
            Assert.Equal(HttpStatusCode.BadRequest, invalidDesigners.StatusCode);
            Assert.Equal(companyDesigners, (await repository.FindProjectAsync(child.Id, default))!.Designers);
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("project-manager", "Engineer"));
        var managerUrl = $"/api/projects/{child.Id}/manager";
        var assignment = new { projectManager = "project-manager-2" };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(managerUrl, assignment)).StatusCode);
        var originalSettings = await repository.GetAuthorizationSettingsAsync(default);
        try
        {
            await ApiTestAuthorization.GrantRoleAsync(repository, "ProjectManager", PermissionCodes.ProjectChildManagerAssign);
            var childManagerResponse = await client.PutAsJsonAsync(managerUrl, assignment);
            Assert.Equal(HttpStatusCode.OK, childManagerResponse.StatusCode);
            Assert.Equal("project-manager-2", (await childManagerResponse.Content.ReadFromJsonAsync<Project>())!.PrimaryProjectManager);
        }
        finally
        {
            var current = await repository.GetAuthorizationSettingsAsync(default);
            await repository.SaveAuthorizationSettingsAsync(originalSettings, current.Revision, default);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(managerUrl, new { projectManager = "project-manager" })).StatusCode);
        var childAfterManagerUpdate = Assert.Single((await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects"))!, item => item.Id == child.Id);
        Assert.Equal("project-manager-2", childAfterManagerUpdate.PrimaryProjectManager);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("design-lead", "Engineer"));
        var designLeadProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        Assert.True(Assert.Single(designLeadProjects!, item => item.Id == project.Id).CanAssignDesigners);
        Assert.True(Assert.Single(designLeadProjects!, item => item.Id == child.Id).CanAssignDesigners);
        var designLeadMainDesignersResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/designers", new { designers = new[] { "designer-own" } });
        Assert.Equal(HttpStatusCode.OK, designLeadMainDesignersResponse.StatusCode);
        var designersResponse = await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = new[] { "designer-own", "designer-other" } });
        Assert.Equal(HttpStatusCode.OK, designersResponse.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("mechanical-supervisor", "Approver"));
        var mechanicalSupervisorProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        Assert.True(Assert.Single(mechanicalSupervisorProjects!, item => item.Id == project.Id).CanAssignDesigners);
        var mechanicalSupervisorResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/designers", new { designers = new[] { "designer-own" } });
        Assert.Equal(HttpStatusCode.OK, mechanicalSupervisorResponse.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("designer-own", "Engineer"));
        var unrelatedEngineerProjects = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        Assert.False(Assert.Single(unrelatedEngineerProjects!, item => item.Id == project.Id).CanAssignDesigners);
        var unrelatedEngineerResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/designers", new { designers = new[] { "designer-own" } });
        Assert.Equal(HttpStatusCode.Forbidden, unrelatedEngineerResponse.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("design-lead-2", "Engineer"));
        var secondDesignLeadResponse = await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = new[] { "designer-own", "designer-other" } });
        Assert.Equal(HttpStatusCode.OK, secondDesignLeadResponse.StatusCode);
        Assert.True(await repository.HasProjectContentReadAccessAsync(project.Id, "designer-other", UserRole.Engineer, CancellationToken.None));
        Assert.True(await repository.HasProjectContentReadAccessAsync(child.Id, "designer-other", UserRole.Engineer, CancellationToken.None));
        Assert.True(await repository.HasProjectContentReadAccessAsync(sibling.Id, "designer-other", UserRole.Engineer, CancellationToken.None));
        Assert.True(await repository.HasProjectReadAccessAsync(project.Id, "project-manager", UserRole.Engineer, CancellationToken.None));
        Assert.True(await repository.HasProjectContentReadAccessAsync(project.Id, "project-manager", UserRole.Engineer, CancellationToken.None));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("project-manager", "Engineer"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/projects/{project.Id}/documents")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("designer-other", "Engineer"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/projects/{sibling.Id}/documents")).StatusCode);
        var visible = await client.GetFromJsonAsync<List<ProjectResponse>>("/api/projects");
        Assert.NotNull(visible);
        Assert.Contains(visible, item => item.Id == project.Id);
        Assert.Contains(visible, item => item.Id == child.Id);
        Assert.Contains(visible, item => item.Id == sibling.Id);
        var visibleMain = Assert.Single(visible, item => item.Id == project.Id);
        Assert.True(visibleMain.CanReadContent);
        Assert.Equal(0, visibleMain.DocumentCount);
        Assert.Equal(0, visibleMain.ModelDocumentCount);
        Assert.Equal(0, visibleMain.DrawingDocumentCount);
        Assert.Equal("正常", visibleMain.BusinessStatus);
        var visibleChild = Assert.Single(visible, item => item.Id == child.Id);
        Assert.True(visibleChild.CanReadContent);
        Assert.Equal(0, visibleChild.DocumentCount);
        Assert.Equal(0, visibleChild.ModelDocumentCount);
        Assert.Equal(0, visibleChild.DrawingDocumentCount);
        Assert.Equal("正常", visibleChild.BusinessStatus);
        var visibleSibling = Assert.Single(visible, item => item.Id == sibling.Id);
        Assert.True(visibleSibling.CanReadContent);
        Assert.Equal(0, visibleSibling.DocumentCount);
        Assert.Equal("正常", visibleSibling.BusinessStatus);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("design-lead", "Engineer"));
        var directory = await client.GetFromJsonAsync<OrganizationDirectoryResponse>("/api/organization-directory");
        var visibleDivision = Assert.Single(directory!.Units, item => item.Id == division.Id);
        Assert.True(visibleDivision.CanManufacture);
        var clearDesignersResponse = await client.PutAsJsonAsync($"/api/projects/{child.Id}/designers", new { designers = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, clearDesignersResponse.StatusCode);
        Assert.Empty((await clearDesignersResponse.Content.ReadFromJsonAsync<Project>())!.Designers);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        var clearManagersResponse = await client.PutAsJsonAsync($"/api/organization-units/{division.Id}/managers", new { primaryManager = string.Empty, collaborativeManagers = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, clearManagersResponse.StatusCode);
        var clearedDirectory = await clearManagersResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(clearedDirectory.GetProperty("managers").EnumerateArray(), item => item.GetProperty("unitId").GetGuid() == division.Id);

        async Task<OrganizationUnit> CreateUnitAsync(string code, string name, OrganizationUnitKind kind = OrganizationUnitKind.BusinessDivision, bool canManufacture = true, Guid? parentUnitId = null)
        {
            var response = await client.PostAsJsonAsync("/api/organization-units", new
            {
                organizationId = "70000000-0000-0000-0000-000000000001", parentUnitId,
                code, name, kind, canManufacture, isActive = true, sortOrder = 0
            });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<OrganizationUnit>())!;
        }

        async Task PutMembershipAsync(string username, Guid unitId)
        {
            var response = await client.PutAsJsonAsync($"/api/organization-users/{username}/memberships", new { unitIds = new[] { unitId }, primaryUnitId = unitId });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task ProjectFiles_CompleteBusinessFileLifecycleAndRejectReadOnlyRoleUploads()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var originalSettings = await repository.GetSystemSettingsAsync(CancellationToken.None);
        var testRoot = Path.GetFullPath(Path.Combine(".data", "api-tests", Guid.NewGuid().ToString("N")));
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand($"FILE-{Guid.NewGuid():N}", "项目文件全流程验收", "admin", testRoot, Path.Combine(testRoot, "release")),
            "admin",
            CancellationToken.None);
        await repository.EnsureProjectFolderTreeAsync(project.Id, CancellationToken.None);
        await repository.UpdateSystemSettingsAsync(originalSettings with { VaultRoot = testRoot }, CancellationToken.None);
        Assert.True(Path.IsPathFullyQualified(testRoot), testRoot);
        Assert.Equal(testRoot, (await repository.GetSystemSettingsAsync(CancellationToken.None)).VaultRoot);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        try
        {
            var folders = await repository.ListProjectFoldersAsync(project.Id, "admin", UserRole.Administrator, CancellationToken.None);
            var projectFiles = Assert.Single(folders, item => item.FolderKey == "project-files");
            var presales = Assert.Single(folders, item => item.FolderKey == "presales");

            var createdResponse = await client.PostAsJsonAsync($"/api/projects/{project.Id}/folders/{projectFiles.Id}/children", new { name = "验收资料临时区" });
            Assert.Equal(HttpStatusCode.OK, createdResponse.StatusCode);
            using var createdJson = JsonDocument.Parse(await createdResponse.Content.ReadAsStringAsync());
            var customFolderId = createdJson.RootElement.GetProperty("id").GetGuid();

            var renamedFolder = await client.PatchAsJsonAsync($"/api/projects/{project.Id}/folders/{customFolderId}", new { name = "验收资料归档区" });
            Assert.Equal(HttpStatusCode.OK, renamedFolder.StatusCode);
            var movedFolder = await client.PostAsJsonAsync($"/api/projects/{project.Id}/folders/{customFolderId}/move", new { folderId = presales.Id });
            Assert.Equal(HttpStatusCode.OK, movedFolder.StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken($"readonly-{Guid.NewGuid():N}", "PlanningManager"));
            var deniedUpload = await client.PostAsJsonAsync($"/api/projects/{project.Id}/folders/{customFolderId}/file-uploads", new
            {
                fileName = "只读角色禁止上传.txt",
                totalLength = 1,
                sha256 = new string('0', 64)
            });
            Assert.True(deniedUpload.StatusCode == HttpStatusCode.Forbidden,
                $"Expected 403 but received {(int)deniedUpload.StatusCode}: {await deniedUpload.Content.ReadAsStringAsync()}");

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
            var firstContent = Encoding.UTF8.GetBytes("PLM项目文件全流程模拟数据-v1");
            var firstHash = Convert.ToHexString(SHA256.HashData(firstContent));
            var start = await client.PostAsJsonAsync($"/api/projects/{project.Id}/folders/{customFolderId}/file-uploads", new
            {
                fileName = "验收项目资料.txt",
                totalLength = firstContent.Length,
                sha256 = firstHash
            });
            Assert.True(start.StatusCode == HttpStatusCode.OK,
                $"Expected upload session but received {(int)start.StatusCode}: {await start.Content.ReadAsStringAsync()}");
            using var startJson = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
            var sessionId = startJson.RootElement.GetProperty("id").GetGuid();

            using var chunk = new ByteArrayContent(firstContent);
            chunk.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var chunkResponse = await client.PutAsync($"/api/project-file-uploads/{sessionId}/chunks/0", chunk);
            Assert.Equal(HttpStatusCode.OK, chunkResponse.StatusCode);

            var completionEndpoint = $"/api/project-file-uploads/{sessionId}/complete";
            var completions = await Task.WhenAll(
                client.PostAsJsonAsync(completionEndpoint, new { comment = "首次受控上传" }),
                client.PostAsJsonAsync(completionEndpoint, new { comment = "首次受控上传" }));
            using var complete = completions[0];
            Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
            using var completeJson = JsonDocument.Parse(await complete.Content.ReadAsStringAsync());
            var fileId = completeJson.RootElement.GetProperty("id").GetGuid();
            Assert.Equal(1, completeJson.RootElement.GetProperty("currentVersion").GetProperty("versionNumber").GetInt32());
            using var simultaneous = completions[1];
            Assert.Equal(HttpStatusCode.OK, simultaneous.StatusCode);
            using var simultaneousJson = JsonDocument.Parse(await simultaneous.Content.ReadAsStringAsync());
            Assert.Equal(fileId, simultaneousJson.RootElement.GetProperty("id").GetGuid());
            Assert.Equal(sessionId, simultaneousJson.RootElement.GetProperty("currentVersion").GetProperty("id").GetGuid());

            using var otherClient = factory.CreateClient();
            otherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("engineer", "Engineer"));
            using var otherReceipt = await otherClient.PostAsJsonAsync(completionEndpoint, new { comment = "他人上传回执" });
            Assert.Equal(HttpStatusCode.NotFound, otherReceipt.StatusCode);
            using var cancel = await client.DeleteAsync($"/api/project-file-uploads/{sessionId}");
            Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);

            var versions = await client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{project.Id}/files/{fileId}/versions");
            Assert.Single(versions!);
            var download = await client.GetAsync($"/api/projects/{project.Id}/files/{fileId}/content?download=false");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(firstContent, await download.Content.ReadAsByteArrayAsync());

            var media = Assert.Single(folders, item => item.FolderKey == "media");
            var imageId = await UploadPreviewFixture("现场照片.jpg");
            var videoId = await UploadPreviewFixture("现场视频.mp4");
            var unsupportedId = await UploadPreviewFixture("不支持预览的资料.docx");
            var workbook = SpreadsheetPreviewFixture();
            var workbookId = await UploadPreviewFixture("项目表格.xlsx", workbook);
            var brokenWorkbookId = await UploadPreviewFixture("损坏的资料.xlsx");
            var workbookPath = $"/api/projects/{project.Id}/files/{workbookId}";
            var readerCode = $"preview-reader-{Guid.NewGuid():N}";
            await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), readerCode, "项目文件只读测试", "unused",
                UserRole.ProductionViewer, true, RoleCode: readerCode, CompanyId: project.OrganizationId), default);
            var settings = await repository.GetAuthorizationSettingsAsync(default);
            var reader = new AuthorizationTemplate(readerCode, "只读预览测试", "",
                new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("files"),
                    "project.file.view", AuthorizationActions.FolderView }.Select(code => new AuthorizationGrant(code, ["company"])).ToArray(), readerCode);
            var grant = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [.. settings.Templates, reader] }, settings.Revision, default);
            client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(readerCode, nameof(UserRole.ProductionViewer)));
            foreach (var (fixtureId, mime) in new[] { (imageId, "image/jpeg"), (videoId, "video/mp4") })
            {
                var filePath = $"/api/projects/{project.Id}/files/{fixtureId}";
                using var inline = await client.GetAsync(filePath + "/preview");
                Assert.Equal(HttpStatusCode.OK, inline.StatusCode);
                Assert.Equal(mime, inline.Content.Headers.ContentType!.MediaType);
                Assert.Null(inline.Content.Headers.ContentDisposition);
                Assert.Equal("nosniff", Assert.Single(inline.Headers.GetValues("X-Content-Type-Options")));
                Assert.Equal(firstContent, await inline.Content.ReadAsByteArrayAsync());
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(filePath + "/content")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(filePath + "/content?download=false")).StatusCode);
            }
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/projects/{project.Id}/files/{unsupportedId}/preview")).StatusCode);
            using var preview = await client.GetAsync(workbookPath + "/preview?sheet=0");
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            Assert.Equal("application/json", preview.Content.Headers.ContentType!.MediaType);
            Assert.Null(preview.Content.Headers.ContentDisposition);
            Assert.True(preview.Headers.CacheControl!.NoStore);
            Assert.Equal("nosniff", Assert.Single(preview.Headers.GetValues("X-Content-Type-Options")));
            var sheet = (await preview.Content.ReadFromJsonAsync<ProjectSpreadsheetPreview>())!;
            Assert.Equal(["项目计划", "备注"], sheet.Sheets);
            Assert.DoesNotContain(3, sheet.Columns);
            Assert.DoesNotContain(sheet.Rows, row => row.Number == 3);
            Assert.Equal(new ProjectSpreadsheetCell("排程", 1, 2), sheet.Rows[0].Cells[0]);
            Assert.Equal("6", sheet.Rows[1].Cells[0]?.Text);
            Assert.Equal("12.50%", sheet.Rows[1].Cells[1]?.Text);
            Assert.Equal("2025-01-01", sheet.Rows[1].Cells[2]?.Text);
            Assert.Equal(52, sheet.NextRow);
            Assert.Equal(28, sheet.NextColumn);
            var next = await client.GetFromJsonAsync<ProjectSpreadsheetPreview>(workbookPath + "/preview?sheet=0&firstRow=52&firstColumn=28");
            Assert.Contains(next!.Rows, row => row.Number == 55 && row.Cells.Any(cell => cell?.Text == "分页资料"));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(workbookPath + "/content")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(workbookPath + "/content?download=false")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(workbookPath + "/preview?sheet=2")).StatusCode);
            using var brokenPreview = await client.GetAsync($"/api/projects/{project.Id}/files/{brokenWorkbookId}/preview?sheet=0");
            Assert.Equal(HttpStatusCode.BadRequest, brokenPreview.StatusCode);
            Assert.Contains("加密", (await brokenPreview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
            Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(workbookPath + $"/preview?sheet=0&expectedVersionId={Guid.NewGuid()}")).StatusCode);
            var differentProject = await ApiTestAuthorization.CreateProjectAsync(repository,
                new CreateProjectCommand($"FILE-{Guid.NewGuid():N}", "其他项目预览授权测试", "admin", testRoot, Path.Combine(testRoot, "release")), "admin", default);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/projects/{differentProject.Id}/files/{imageId}/preview")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/projects/{differentProject.Id}/files/{workbookId}/preview?sheet=0")).StatusCode);
            await repository.SaveAuthorizationSettingsAsync(grant with { Templates = settings.Templates }, grant.Revision, default);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{project.Id}/files/{imageId}/preview")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(workbookPath + "/preview?sheet=0")).StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken("admin", "Administrator"));
            Assert.Equal(workbook, await client.GetByteArrayAsync(workbookPath + "/content"));

            async Task<Guid> UploadPreviewFixture(string fileName, byte[]? bytes = null)
            {
                bytes ??= firstContent;
                using var begin = await client.PostAsJsonAsync($"/api/projects/{project.Id}/folders/{media.Id}/file-uploads",
                    new { fileName, totalLength = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
                Assert.Equal(HttpStatusCode.OK, begin.StatusCode);
                var uploadId = (await begin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
                using var payload = new ByteArrayContent(bytes);
                Assert.Equal(HttpStatusCode.OK, (await client.PutAsync($"/api/project-file-uploads/{uploadId}/chunks/0", payload)).StatusCode);
                using var finish = await client.PostAsJsonAsync($"/api/project-file-uploads/{uploadId}/complete", new { comment = "预览接口验证" });
                Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
                return (await finish.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            }

            var rename = await client.PatchAsJsonAsync($"/api/projects/{project.Id}/files/{fileId}", new { name = "验收项目资料-已归档.txt" });
            Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
            var description = await client.PutAsJsonAsync($"/api/projects/{project.Id}/files/{fileId}/description", new { description = "项目验收资料，供调试和交付查阅" });
            Assert.Equal(HttpStatusCode.OK, description.StatusCode);
            using var descriptionJson = JsonDocument.Parse(await description.Content.ReadAsStringAsync());
            Assert.Equal("项目验收资料，供调试和交付查阅", descriptionJson.RootElement.GetProperty("description").GetString());
            var invalidRename = await client.PatchAsJsonAsync($"/api/projects/{project.Id}/files/{fileId}", new { name = "验收项目资料-非法改扩展名.pdf" });
            Assert.Equal(HttpStatusCode.BadRequest, invalidRename.StatusCode);
            var move = await client.PostAsJsonAsync($"/api/projects/{project.Id}/files/{fileId}/move", new { folderId = projectFiles.Id });
            Assert.Equal(HttpStatusCode.OK, move.StatusCode);

            var deleted = await client.DeleteAsync($"/api/projects/{project.Id}/files/{fileId}");
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"/api/projects/{project.Id}/files/{fileId}/content")).StatusCode);
            var restored = await client.PostAsync($"/api/projects/{project.Id}/files/{fileId}/restore", null);
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
            Assert.Equal(firstContent, await (await client.GetAsync($"/api/projects/{project.Id}/files/{fileId}/content?download=false")).Content.ReadAsByteArrayAsync());

            var audit = await repository.ListAuditAsync("admin", UserRole.Administrator, 200, CancellationToken.None);
            Assert.Single(audit, item => item.Action == "project.file.upload" && item.EntityId == fileId.ToString());
            Assert.Contains(audit, item => item.Action == "project.file.description.update" && item.EntityId == fileId.ToString());
            Assert.Contains(audit, item => item.Action == "project.file.restore" && item.EntityId == fileId.ToString());
        }
        finally
        {
            await repository.UpdateSystemSettingsAsync(originalSettings, CancellationToken.None);
            if (Directory.Exists(testRoot))
            {
                foreach (var file in Directory.EnumerateFiles(testRoot, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(testRoot, true);
            }
        }
    }

    [Fact]
    public async Task StandardLibrary_ApiCoversCategoryMembershipRecommendationAndRoleDenial()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var materials = factory.Services.GetRequiredService<IMaterialRepository>();
        var materialCategory = (await materials.FindCategoryAsync("0101", CancellationToken.None))!;
        var code = $"QA{Guid.NewGuid():N}"[..14];
        var now = DateTimeOffset.UtcNow;
        var material = await materials.CreateMaterialAsync(new PdmMaterial(
            Guid.NewGuid(), code, "标准库接口验收传感器", MaterialKind.Electrical, MaterialSupplyMode.Purchase,
            "001", "M18", null, null, "SICK", null, null, null, null,
            MaterialApprovalStatus.Approved, "admin", now, "0101", $"u9-{code}", code,
            MaterialSyncStatus.Succeeded, "admin", now, "admin", now, 1, "0101", U9SyncConfirmed: true),
            materialCategory,
            CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var create = await client.PostAsJsonAsync("/api/standard-library/categories", new
        {
            name = $"接口验收分类-{Guid.NewGuid():N}",
            parentId = (Guid?)null,
            sortOrder = 9000,
            isActive = true,
            expectedRowVersion = (long?)null
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var categoryJson = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var categoryId = categoryJson.RootElement.GetProperty("id").GetGuid();
        var categoryRowVersion = categoryJson.RootElement.GetProperty("rowVersion").GetInt64();

        var membership = await client.PostAsJsonAsync("/api/standard-library/memberships", new
        {
            categoryIds = new[] { categoryId },
            materialIds = new[] { material.Id }
        });
        Assert.Equal(HttpStatusCode.NoContent, membership.StatusCode);

        var page = await client.GetFromJsonAsync<JsonElement>($"/api/standard-library/materials?categoryId={categoryId}&query={Uri.EscapeDataString(material.Name)}");
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal(material.Id, page.GetProperty("items")[0].GetProperty("material").GetProperty("id").GetGuid());

        var recommended = await client.PutAsJsonAsync($"/api/standard-library/materials/{material.Id}/recommended", new
        {
            isRecommended = true,
            expectedRowVersion = material.RowVersion
        });
        Assert.Equal(HttpStatusCode.OK, recommended.StatusCode);
        var recommendedPage = await client.GetFromJsonAsync<JsonElement>($"/api/standard-library/materials?categoryId={categoryId}&recommendedOnly=true");
        Assert.Equal(1, recommendedPage.GetProperty("total").GetInt32());

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken($"library-reader-{Guid.NewGuid():N}", "Engineer"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/standard-library/categories")).StatusCode);
        var denied = await client.PostAsJsonAsync("/api/standard-library/categories", new
        {
            name = "工程师禁止维护分类",
            parentId = (Guid?)null,
            sortOrder = 1,
            isActive = true,
            expectedRowVersion = (long?)null
        });
        Assert.True(denied.StatusCode == HttpStatusCode.Forbidden,
            $"Expected 403 but received {(int)denied.StatusCode}: {await denied.Content.ReadAsStringAsync()}");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/standard-library/categories/{categoryId}/materials/{material.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/standard-library/categories/{categoryId}?expectedRowVersion={categoryRowVersion}")).StatusCode);
        var audit = await repository.ListAuditAsync("admin", UserRole.Administrator, 200, CancellationToken.None);
        Assert.Contains(audit, item => item.Action == "standard-library.membership.add");
        Assert.Contains(audit, item => item.Action == "standard-library.category.delete" && item.EntityId == categoryId.ToString());
    }

    [Fact]
    public async Task ReleaseItemComments_AreAppendedAndReturnedByTheReleaseApi()
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var packageId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var approvalTaskId = Guid.NewGuid();
        await repository.CreateReleasePackageAsync(new ReleasePackage(
            packageId,
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            $"RP-API-COMMENT-{Guid.NewGuid():N}",
            ReleasePackageState.Approval,
            Guid.NewGuid(),
            "W1",
            "W1",
            [new ApprovalTask(approvalTaskId, packageId, ApprovalStage.Approval, "release-comment-tester", null, null, null, null) { StepOrder = 1 }],
            DateTimeOffset.UtcNow,
            null,
            null)
        {
            Scope = ReleaseScope.StandardFormal,
            StandardBomSnapshot = [new BomItem(
                itemId,
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                BomKind.Standard,
                1,
                "STD-API-001",
                "接口测试件",
                1,
                "个",
                null,
                "M8",
                "W1",
                true)]
        }, CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));

        var created = await client.PostAsJsonAsync($"/api/release-packages/{packageId}/item-comments", new
        {
            bomItemId = itemId,
            comment = "逐条批注接口验收"
        });

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var listed = await client.GetFromJsonAsync<List<ReleaseItemComment>>($"/api/release-packages/{packageId}/item-comments");
        Assert.NotNull(listed);
        var item = Assert.Single(listed);
        Assert.Equal("逐条批注接口验收", item.Comment);
        Assert.Equal("material:std-api-001|个", item.MaterialKey);
        await repository.DecideApprovalAsync(approvalTaskId, "release-comment-tester", ApprovalDecision.Approved, "测试清理", false, null, CancellationToken.None);
    }

    [Fact]
    public async Task ValidationPlanOutput_RequiresIndependentProjectGrantForExcelAndPrint()
    {
        await using var isolated = new PdmApiFactory();
        using var outputClient = isolated.CreateClient();
        using var scope = isolated.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var vault = Path.GetTempPath();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new CreateProjectCommand("VP-" + Guid.NewGuid().ToString("N"), "验证计划输出测试", "admin", vault, vault), "admin", default);
        var service = scope.ServiceProvider.GetRequiredService<ValidationPlanService>();
        await service.SavePlanAsync(project.Id, new(null, null, [new(null, "核对测试内容", null, null, null, null, null, null, 1)]),
            "admin", UserRole.Administrator, default);
        outputClient.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken("admin", "Administrator"));
        var path = $"/api/projects/{project.Id}/validation-plan/export";
        using var excel = await outputClient.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, excel.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", excel.Content.Headers.ContentType?.MediaType);
        using var print = await outputClient.GetAsync(path + "?format=print");
        Assert.Equal(HttpStatusCode.OK, print.StatusCode);
        using var printable = JsonDocument.Parse(await print.Content.ReadAsStringAsync());
        Assert.Equal("核对测试内容", printable.RootElement.GetProperty("items")[0].GetProperty("validationContent").GetString());

        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var granted = Assert.Single(settings.Templates, template => template.Grants.Any(grant => grant.Permission == PermissionCodes.ValidationPlanExport));
        Assert.Equal(nameof(UserRole.Administrator), granted.RoleCode);
        var templates = settings.Templates.Select(template => template.Key == granted.Key
            ? template with { Grants = template.Grants.Where(grant => grant.Permission != PermissionCodes.ValidationPlanExport).ToArray() }
            : template).ToArray();
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = templates }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.OK, (await outputClient.GetAsync($"/api/projects/{project.Id}/validation-plan")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outputClient.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outputClient.GetAsync(path + "?format=print")).StatusCode);
    }

    [Theory]
    [InlineData(false, "PlanDocument")]
    [InlineData(false, "Evidence")]
    [InlineData(true, "PlanDocument")]
    [InlineData(true, "Evidence")]
    public async Task ValidationAttachmentUpload_AcceptsBrowserKindsThroughComplete(bool quality, string kind)
    {
        var vault = Path.Combine(Path.GetTempPath(), "pdm-validation-upload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(vault);
        try
        {
            using var scope = factory.Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
            var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand("QA-" + Guid.NewGuid().ToString("N"), "验证计划上传测试", "admin", vault, vault), "admin", default);
            var service = quality ? scope.ServiceProvider.GetRequiredKeyedService<ValidationPlanService>("quality") : scope.ServiceProvider.GetRequiredService<ValidationPlanService>();
            var plans = quality ? scope.ServiceProvider.GetRequiredKeyedService<IValidationPlanRepository>("quality") : scope.ServiceProvider.GetRequiredService<IValidationPlanRepository>();
            var plan = await service.SavePlanAsync(project.Id, new(null, null, [new(null, "验证上传", null, null, null, null, null, null, 1)]), "admin", UserRole.Administrator, default);
            var task = new ValidationPlanApprovalTask(Guid.NewGuid(), plan.Id, 1, ApprovalStage.Approval, "审核", "admin", null, null, null, DateTimeOffset.UtcNow, null);
            await plans.SubmitAsync(plan.Id, plan.RowVersion, "qa", 1, [task], "admin", DateTimeOffset.UtcNow, default);
            await plans.DecideAsync(task.Id, "admin", ApprovalDecision.Approved, "通过", DateTimeOffset.UtcNow, default);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("admin", "Administrator"));
            var prefix = quality ? "/api/quality" : "/api";
            var content = Encoding.UTF8.GetBytes("%PDF-1.4\n%%EOF");
            var start = await client.PostAsJsonAsync(prefix + $"/validation-plans/{plan.Id}/attachment-uploads", new { kind, fileName = "qa-upload.pdf", totalLength = content.Length, sha256 = Convert.ToHexString(SHA256.HashData(content)) });
            Assert.True(start.IsSuccessStatusCode, await start.Content.ReadAsStringAsync());
            using var session = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
            var id = session.RootElement.GetProperty("id").GetGuid();
            var chunk = await client.PutAsync($"/api/uploads/sessions/{id}/chunks/0", new ByteArrayContent(content));
            Assert.True(chunk.IsSuccessStatusCode, await chunk.Content.ReadAsStringAsync());
            var completed = await client.PostAsJsonAsync(prefix + $"/validation-plans/{plan.Id}/attachment-uploads/{id}/complete", new { kind });
            Assert.True(completed.IsSuccessStatusCode, await completed.Content.ReadAsStringAsync());
            using var attachment = JsonDocument.Parse(await completed.Content.ReadAsStringAsync());
            var attachmentId = attachment.RootElement.GetProperty("id").GetGuid();
            Assert.Equal(content, await client.GetByteArrayAsync(prefix + $"/validation-plan-attachments/{attachmentId}/download"));
        }
        finally
        {
            if (!Path.GetFullPath(vault).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid test vault");
            foreach (var file in Directory.EnumerateFiles(vault, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(vault, true);
        }
    }

    private async Task<HttpResponseMessage> SetRolePermissionsThroughCenterAsync(string role, IReadOnlyList<string> permissions)
    {
        var settings = await factory.Services.GetRequiredService<IPdmRepository>().GetAuthorizationSettingsAsync(default);
        return await client.PutAsJsonAsync("/api/authorization-center", AuthorizationPolicy.UpdateRole(settings, role, permissions));
    }

    private async Task<string> CreateRoleThroughCenterAsync(string name)
    {
        var settings = await factory.Services.GetRequiredService<IPdmRepository>().GetAuthorizationSettingsAsync(default);
        var code = "api-role-" + Guid.NewGuid().ToString("N");
        var source = settings.Templates.Single(template => template.RoleCode == "Engineer");
        var response = await client.PutAsJsonAsync("/api/authorization-center", settings with
        {
            Templates = settings.Templates.Append(source with { Key = code, RoleCode = null, Name = name }).ToArray()
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var saved = (await response.Content.ReadFromJsonAsync<AuthorizationSettings>())!;
        return saved.Templates.Single(template => template.Key == code).RoleCode!;
    }

    private string CreateToken(string username, string role) => CreateFixtureToken(factory, username, role);

    internal static string CreateFixtureToken(PdmApiFactory factory, string username, string role)
    {
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        if (repository.FindUserAsync(username, default).GetAwaiter().GetResult() is null)
            repository.CreateUserAsync(new(Guid.NewGuid(), username, "接口验收人员", "unused",
                Enum.TryParse<UserRole>(role, out var parsed) ? parsed : UserRole.Engineer, true,
                CompanyId: Guid.Parse("70000000-0000-0000-0000-000000000001")), default).GetAwaiter().GetResult();
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")),
            SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            "upton-pdm",
            "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role)],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed record HealthResponse(string Status, string Service, string Database, int ApiPort, int MySqlPort);
    private sealed record ProjectResponse(Guid Id, string Code, string Name, string Owner, string VaultLocation, string ReleaseLocation, bool IsActive,
        string? DeviceModel, IReadOnlyList<string> SerialNumbers, IReadOnlyList<string> ResponsibleUsers, bool CanReadContent = false,
        int? DocumentCount = null, int? ModelDocumentCount = null, int? DrawingDocumentCount = null, string? BusinessStatus = null, bool CanAssignExecutionUnit = false, bool CanManageMainStaffing = false, bool CanAssignDesigners = false, string? PrimaryProjectManager = null);
    private sealed record CustomerResponse(Guid Id, string Code, string Name, bool IsActive);
    private sealed record CrmIntegrationSettingsResponse(string BaseUrl, string Username, bool PasswordConfigured, bool AutoSyncEnabled, int AutoSyncIntervalMinutes, DateTimeOffset? LastSyncAt, int LastSyncCount, DateTimeOffset? LastAutoSyncAttemptAt, string? LastAutoSyncError);
    private sealed record CrmConnectionTestResponse(int CustomerCount, int SkippedCount, DateTimeOffset TestedAt);
    private sealed record CrmCustomerSyncResponse(int CustomerCount, int SkippedCount, DateTimeOffset SyncedAt, CrmIntegrationSettingsResponse Settings, IReadOnlyList<CustomerResponse> Customers);
    private sealed record SystemSettingsResponse(string VaultRoot, string ReleaseRoot);
    [Fact]
    public async Task EquipmentTypesBatchUpdatesOnlyStatusAndRequiresStoragePermission()
    {
        using var isolated = new PdmApiFactory();
        using var http = isolated.CreateClient();
        const string route = "/api/system-settings/equipment-types/active-status";
        const string options = "/api/project-numbering/options";
        var codes = new[] { 1, 2 };
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PutAsJsonAsync(route, new { codes, isActive = false })).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken("engineer", "Engineer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PutAsJsonAsync(route, new { codes, isActive = false })).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken("admin", "Administrator"));
        var before = (await http.GetFromJsonAsync<EquipmentTypeResponse[]>("/api/system-settings/equipment-types"))!.ToDictionary(item => item.Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync(route, new { codes = new[] { 1, 100 }, isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync(route, new { codes })).StatusCode);
        var current = (await http.GetFromJsonAsync<NumberingOptionsResponse>(options))!.EquipmentTypes;
        Assert.Contains(current, item => item.Code == 1);

        var disabled = await http.PutAsJsonAsync(route, new { codes = new[] { 1, 1, 2 }, isActive = false });
        disabled.EnsureSuccessStatusCode();
        var changed = (await disabled.Content.ReadFromJsonAsync<EquipmentTypeResponse[]>())!;
        Assert.Equal(codes, changed.Select(item => item.Code));
        Assert.All(changed, item =>
        {
            Assert.False(item.IsActive);
            Assert.Equal(before[item.Code].Name, item.Name);
        });
        current = (await http.GetFromJsonAsync<NumberingOptionsResponse>(options))!.EquipmentTypes;
        Assert.DoesNotContain(current, item => codes.Contains(item.Code));
        Assert.Contains(current, item => item.Code == 3);
        (await http.PutAsJsonAsync(route, new { codes, isActive = true })).EnsureSuccessStatusCode();
        current = (await http.GetFromJsonAsync<NumberingOptionsResponse>(options))!.EquipmentTypes;
        Assert.All(codes, code => Assert.Contains(current, item => item.Code == code && item.Name == before[code].Name));
        var repo = isolated.Services.GetRequiredService<IPdmRepository>();
        var audits = await repo.ListAuditAsync("admin", UserRole.Administrator, 20, default);
        Assert.Equal(2, audits.Count(entry => entry.Action == "equipment-type.status.batch"));
    }

    private static byte[] SpreadsheetPreviewFixture()
    {
        const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string xml)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(xml);
            }
            Add("xl/workbook.xml", $"""
                <workbook xmlns="{ns}" xmlns:r="{relationships}"><sheets>
                  <sheet name="项目计划" sheetId="1" r:id="rId4"/>
                  <sheet name="不可见工作表" sheetId="2" r:id="rId2" state="veryHidden"/>
                  <sheet name="备注" sheetId="3" r:id="rId3"/>
                </sheets></workbook>
                """);
            Add("xl/_rels/workbook.xml.rels", $"""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId4" Type="{relationships}/worksheet" Target="/xl/worksheets/sheet4.xml"/>
                  <Relationship Id="rId2" Type="{relationships}/worksheet" Target="worksheets/sheet2.xml"/>
                  <Relationship Id="rId3" Type="{relationships}/worksheet" Target="worksheets/sheet3.xml"/>
                </Relationships>
                """);
            Add("xl/worksheets/sheet4.xml", $"""
                <worksheet xmlns="{ns}">
                  <cols><col min="3" max="3" hidden="1"/></cols>
                  <sheetData>
                    <row r="1"><c r="A1" t="s"><v>0</v></c></row>
                    <row r="2">
                      <c r="A2"><f>3+3</f><v>6</v></c>
                      <c r="B2" s="1"><v>0.125</v></c>
                      <c r="C2" t="inlineStr"><is><t>隐藏列数据</t></is></c>
                      <c r="D2" s="2"><v>45658</v></c>
                    </row>
                    <row r="3" hidden="1"><c r="A3" t="inlineStr"><is><t>隐藏行数据</t></is></c></row>
                    <row r="55"><c r="AB55" t="inlineStr"><is><t>分页资料</t></is></c></row>
                  </sheetData>
                  <mergeCells><mergeCell ref="A1:B1"/></mergeCells>
                </worksheet>
                """);
            Add("xl/worksheets/sheet3.xml", $"<worksheet xmlns=\"{ns}\"><sheetData/></worksheet>");
            Add("xl/styles.xml", $"<styleSheet xmlns=\"{ns}\"><cellXfs><xf numFmtId=\"0\"/><xf numFmtId=\"10\"/><xf numFmtId=\"14\"/></cellXfs></styleSheet>");
            Add("xl/sharedStrings.xml", $"<sst xmlns=\"{ns}\"><si><t>排程</t></si></sst>");
        }
        return output.ToArray();
    }

    private sealed record EquipmentTypeResponse(int Code, string Name, bool IsActive);
    private sealed record NumberingOptionsResponse(IReadOnlyList<EquipmentTypeResponse> EquipmentTypes);
    private sealed record BomPropertyMappingResponse(string PdmPropertyKey, string SolidWorksProperty);
    private sealed record OrganizationDirectoryResponse(IReadOnlyList<OrganizationUnitResponse> Units);
    private sealed record UserProfileResponse(string Username, string DisplayName, string? Nickname, string Gender, string? Landline, string? MobilePhone, string? Email);
    private sealed record PasswordResetTaskResponse(Guid Id, string Username, string DisplayName, DateTimeOffset RequestedAt);
    private sealed record ManagedUserResponse(string Username, string DisplayName, string Role, bool IsActive);
    private sealed record LoginSessionResponse(string AccessToken, DateTimeOffset ExpiresAt, string ResumeToken, string Username, string DisplayName, string Role, IReadOnlyList<string> Permissions);
    private sealed record OrganizationUnitResponse(Guid Id, Guid OrganizationId, Guid? ParentUnitId, string Code, string Name, string Kind, bool CanManufacture, bool IsActive, int SortOrder);
    private sealed record RolePermissionDirectoryResponse(IReadOnlyList<PermissionDefinitionResponse> Permissions, IReadOnlyList<RolePermissionSettingsResponse> Roles);
    private sealed record PermissionDefinitionResponse(string Code, string Name, string Module, string? Description, bool Sensitive);
    private sealed record RolePermissionSettingsResponse(string Role, string Name, string Description, string BaseRole, bool IsSystem, bool IsSystemAdministrator, IReadOnlyList<string> Permissions, int UserCount);
    private sealed record ProjectVersionResponse(Guid Id, Guid DocumentId, string DrawingNumber, string DocumentName, string FileName, RevisionLabel Revision, DocumentVersionStatus Status, string CreatedBy, DateTimeOffset CreatedAt, string ChangeNote);
    private sealed record AuditResponse(Guid Id, DateTimeOffset OccurredAt, string Actor, string Action, string EntityType, Guid EntityId, string Detail);
}

public class PdmApiFactory : WebApplicationFactory<Program>
{
    // 测试宿主启动时也会预热密钥环。每个宿主独立保存在内存，避免访问当前用户的真实目录。
    private sealed class IsolatedKeys : Microsoft.AspNetCore.DataProtection.Repositories.IXmlRepository
    {
        private readonly System.Collections.Concurrent.ConcurrentBag<System.Xml.Linq.XElement> entries = new();
        public IReadOnlyCollection<System.Xml.Linq.XElement> GetAllElements() => entries.ToArray();
        public void StoreElement(System.Xml.Linq.XElement element, string friendlyName) => entries.Add(element);
    }

    private readonly string storageRoot = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));
    internal string VaultRoot => Path.Combine(storageRoot, "vault");

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = builder.Build();
        using var scope = host.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        if (repository is not Upton.Pdm.Infrastructure.InMemoryPdmRepository)
            throw new InvalidOperationException("接口回归必须使用隔离的内存仓库。");
        var settings = repository.GetSystemSettingsAsync(default).GetAwaiter().GetResult();
        repository.UpdateSystemSettingsAsync(settings with
        {
            VaultRoot = VaultRoot,
            ReleaseRoot = Path.Combine(storageRoot, "release"),
            MaterialAttachmentRoot = Path.Combine(storageRoot, "material-attachments")
        }, default).GetAwaiter().GetResult();
        // 业务接口测试必须使用已注册账号，不能依靠 JWT 中的角色名称取得权限。
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        // 历史内存样例早于多公司功能；测试宿主补齐样例数据公司，正式仓库不受影响。
        var projects = (System.Collections.Concurrent.ConcurrentDictionary<Guid, Project>)typeof(Upton.Pdm.Infrastructure.InMemoryPdmRepository)
            .GetField("projects", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(repository)!;
        var seedProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        projects[seedProjectId] = projects[seedProjectId] with { OrganizationId = company };
        foreach (var (name, role) in new[] { ("admin", UserRole.Administrator), ("engineer", UserRole.Engineer), ("viewer", UserRole.ProductionViewer) })
            if (repository.FindUserAsync(name, default).GetAwaiter().GetResult() is null)
                repository.CreateUserAsync(new(Guid.NewGuid(), name, "接口验收人员", "unused", role, true, CompanyId: company), default).GetAwaiter().GetResult();
        host.Start();
        return host;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(AppContext.BaseDirectory);
        builder.UseEnvironment("Development");
        builder.ConfigureLogging(logging => { logging.ClearProviders(); logging.AddConsole(); });
        builder.ConfigureServices(services =>
        {
            // Endpoint tests drive background work explicitly; polling/recovery workers must not mutate their fixtures.
            // Worker tests instantiate the worker under test themselves. Keep startup initialization enabled.
            foreach (var registration in services.Where(service =>
                service.ServiceType == typeof(IHostedService) && service.ImplementationType?.Namespace == "Upton.Pdm.Api"
                && service.ImplementationType != typeof(Upton.Pdm.Api.PdmBootstrapHostedService)).ToArray())
                services.Remove(registration);
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.Configure<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>(options =>
                options.XmlRepository = new IsolatedKeys());
            // Existing endpoint fixtures use these registered brands, as historical data does after migration.
            services.RemoveAll<IMaterialBrandRepository>();
            var brandCatalog = new Upton.Pdm.Infrastructure.InMemoryMaterialBrandRepository();
            foreach (var name in new[] { "UPTON", "FESTO", "SMC", "OMRON", "CKD", "TEST", "TEST-BRAND", "API-CREATE", "API-READINESS", "API-CHANGE", "API-LOCAL-DELETE", "API-U9-DELETE", "API-SYNC", "API-GLOVE" })
                brandCatalog.SaveAsync(new(Guid.NewGuid(), name, true, 0, []), null, default).GetAwaiter().GetResult();
            services.AddSingleton<IMaterialBrandRepository>(brandCatalog);
            services.RemoveAll<ICrmCustomerClient>();
            services.RemoveAll<ICrmCredentialProtector>();
            services.RemoveAll<IU9OpenApiClient>();
            services.RemoveAll<IU9BomQueryClient>();
            services.RemoveAll<IU9SecretProtector>();
            services.RemoveAll<IPersistentSessionTokenService>();
            services.AddSingleton<TestCrmCustomerClient>();
            services.AddSingleton<ICrmCustomerClient>(provider => provider.GetRequiredService<TestCrmCustomerClient>());
            services.AddSingleton<ICrmCredentialProtector, TestCrmCredentialProtector>();
            services.AddSingleton<TestU9OpenApiClient>();
            services.AddSingleton<IU9OpenApiClient>(provider => provider.GetRequiredService<TestU9OpenApiClient>());
            services.AddSingleton<IU9BomQueryClient>(provider => provider.GetRequiredService<TestU9OpenApiClient>());
            services.AddSingleton<IU9SecretProtector, TestU9SecretProtector>();
            services.AddSingleton<IPersistentSessionTokenService, TestPersistentSessionTokenService>();
        });
    }
}

public sealed class TestPersistentSessionTokenService : IPersistentSessionTokenService
{
    private readonly Dictionary<string, PersistentSessionTicket> tickets = [];

    public string Issue(UserAccount account, string? sessionId = null)
    {
        var token = Guid.NewGuid().ToString("N");
        tickets[token] = new PersistentSessionTicket(account.Username, account.TokenVersion, sessionId);
        return token;
    }

    public bool TryRead(string token, out PersistentSessionTicket ticket) => tickets.TryGetValue(token, out ticket!);
}

public sealed class TestCrmCustomerClient : ICrmCustomerClient
{
    public string LastUsername { get; private set; } = string.Empty;
    public string LastPassword { get; private set; } = string.Empty;

    public Task<CrmCustomerBatch> ListCustomersAsync(string baseUrl, string username, string password, CancellationToken cancellationToken)
    {
        LastUsername = username;
        LastPassword = password;
        return Task.FromResult(new CrmCustomerBatch([
            new("C00465", "中山比亚迪电子有限公司"),
            new("C00999", "CRM接口客户"),
            new("C01000", "CRM范围客户")
        ], 0));
    }
}

public sealed class TestCrmCredentialProtector : ICrmCredentialProtector
{
    public string Protect(string password) => "protected:" + password;

    public string Unprotect(string ciphertext) => ciphertext["protected:".Length..];
}

public sealed class TestU9OpenApiClient : IU9OpenApiClient, IU9BomQueryClient
{
    public Task<IReadOnlyDictionary<string, U9BomItemValidity>> QueryBomItemValidityAsync(
        string baseUrl, string token, string organizationCode, IReadOnlyList<string> itemCodes, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, U9BomItemValidity>>(itemCodes.Distinct()
            .ToDictionary(code => code, _ => new U9BomItemValidity(new(1900, 1, 1), DateOnly.MaxValue)));

    public U9AuthenticationRequest? LastRequest { get; private set; }
    public U9ItemQueryResult QueryResult { get; set; } = new(0, null, []);
    public Queue<U9ItemQueryResult> QueryResults { get; } = new();
    public U9UomQueryResult UomResult { get; set; } = new(0, null, [new("uom-001", "001")]);
    public U9BusinessBatchResult BusinessResult { get; set; } = new(0, null, []);
    public U9CustomerQueryResult CustomerResult { get; set; } = new(0, null, [
        new("C00465", "中山比亚迪电子有限公司"),
        new("C00999", "U9C接口客户"),
        new("C01000", "U9C范围客户")
    ], 3);
    public U9BomQueryResult BomResult { get; set; } = new(0, null, []);
    public Queue<U9BomQueryResult> BomResults { get; } = new();
    public U9BomOperationReference? BomOperationResult { get; set; }
    public string LastBomPayload { get; private set; } = string.Empty;
    public int QueryCallCount { get; private set; }
    public int PostCallCount { get; private set; }
    public string LastPostPath { get; private set; } = string.Empty;
    public string LastPostPayload { get; private set; } = string.Empty;

    public Task<U9AuthenticationResult> AuthenticateAsync(U9AuthenticationRequest request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        return Task.FromResult(new U9AuthenticationResult("test-token"));
    }

    public Task<U9BusinessBatchResult> PostBatchAsync(string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken)
    {
        PostCallCount++;
        LastPostPath = path;
        LastPostPayload = payloadJson;
        return Task.FromResult(BusinessResult);
    }

    public Task<U9ItemQueryResult> QueryItemsAsync(string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken)
    {
        QueryCallCount++;
        return Task.FromResult(QueryResults.Count > 0 ? QueryResults.Dequeue() : QueryResult);
    }

    public Task<U9UomQueryResult> QueryUomsAsync(string baseUrl, string token, string payloadJson, CancellationToken cancellationToken) =>
        Task.FromResult(UomResult);

    public Task<U9CustomerQueryResult> QueryCustomerReferencesAsync(
        string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken) =>
        Task.FromResult(CustomerResult);

    public Task<U9BomQueryResult> QueryBomsAsync(
        string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken)
    {
        LastBomPayload = payloadJson;
        return Task.FromResult(BomResults.Count > 0 ? BomResults.Dequeue() : BomResult);
    }

    public Task<U9BomOperationReference?> QueryBomOperationAsync(
        string baseUrl,
        string path,
        string token,
        string organizationCode,
        string itemCode,
        string bomVersionCode,
        string otherId,
        CancellationToken cancellationToken) => Task.FromResult(BomOperationResult);
}

public sealed class TestU9SecretProtector : IU9SecretProtector
{
    public string Protect(string secret) => "protected:" + secret;
    public string Unprotect(string ciphertext) => ciphertext["protected:".Length..];
}
