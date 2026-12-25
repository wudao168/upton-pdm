using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

public sealed partial class ProjectCopyServiceTests
{
    private static async Task ConfigureCopyActorAsync(InMemoryPdmRepository repository)
    {
        if (await repository.FindUserAsync("admin", default) is null)
            await repository.CreateUserAsync(new(Guid.NewGuid(), "admin", "复制验收人员", "unused", UserRole.Administrator, true), default);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var actor = (await repository.FindUserAsync("admin", default))!;
        var codes = new HashSet<string> { PermissionCodes.ProjectCreate, PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            PermissionCodes.DocumentEdit, PermissionCodes.BomEdit, PermissionCodes.ValidationPlanEdit, "release.finalize", "bom.mechanical.row.view", "bom.electrical.row.view",
            AuthorizationActions.FolderView, AuthorizationActions.FolderDownload, AuthorizationActions.FolderUpload };
        var pending = new Queue<string>(codes);
        while (pending.TryDequeue(out var code))
            foreach (var dependency in RolePermissionCatalog.Permissions.Single(item => item.Code == code).Dependencies)
                if (codes.Add(dependency)) pending.Enqueue(dependency);
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Select(template => template.RoleCode == actor.EffectiveRoleCode
            ? template with { Grants = [.. template.Grants.Where(grant => !codes.Contains(grant.Permission)), .. codes.Select(code => new AuthorizationGrant(code, ["company"]))] }
            : template).ToArray() }, settings.Revision, default);
    }

    [Fact]
    public async Task ExecuteAsync_CopiesDesignQuantitiesAndRequiresCurrentExplicitDecisionsForUnclearHistory()
    {
        var clock = TimeProvider.System;
        var repository = new InMemoryPdmRepository(clock);
        await ConfigureCopyActorAsync(repository);
        var root = Path.Combine(Path.GetTempPath(), "pdm-copy-design-quantity", Guid.NewGuid().ToString("N"));
        var source = await repository.CreateProjectAsync(new("COPY-SOURCE", "复制源", "admin",
            Path.Combine(root, "source-vault"), Path.Combine(root, "source-release")), "admin", default);
        var target = await repository.CreateProjectAsync(new("COPY-DESIGN", "复制设计用量", "admin",
            Path.Combine(root, "vault"), Path.Combine(root, "release")), "admin", default);
        var storageOptions = Options.Create(new PdmStorageOptions { UploadTempRoot = Path.Combine(root, "upload") });
        var service = new ProjectCopyService(repository, new LocalFileStorage(storageOptions, repository, clock),
            new InMemoryProjectFileRepository(clock), new LocalProjectFileStorage(storageOptions, clock),
            new InMemoryValidationPlanRepository(), clock);
        var options = new ProjectCopyOptions(false, false, true, false, []);
        var actor = "admin";
        var role = UserRole.Administrator;
        var now = clock.GetUtcNow();
        BomItem Item(int sequence, string materialCode, decimal quantity) =>
            new(Guid.NewGuid(), source.Id, BomKind.Standard, sequence, materialCode, materialCode, quantity, "001", null, null, "", true);
        var normal = Item(1, "NORMAL", 7);
        var mixed = Item(2, "MIXED", 2);
        var plannedOnly = Item(3, "PLANNED", 1);
        var unclear = Item(4, "UNCLEAR", 2);
        var omit = Item(5, "OMIT", 1);
        var formal = new ReleasePackage(Guid.NewGuid(), source.Id, "FORMAL-1", ReleasePackageState.Published,
            null, "", "", [], now.AddDays(-2), now.AddDays(-2), null)
        {
            Scope = ReleaseScope.StandardFormal,
            StandardBomSnapshot = [normal, mixed, unclear, omit],
            WholeSetMultiplier = 2
        };
        var planned = formal with
        {
            Id = Guid.NewGuid(),
            Number = "PLANNED-1",
            Scope = ReleaseScope.StandardSupplement,
            CreatedAt = now.AddDays(-1),
            PublishedAt = now.AddDays(-1),
            StandardBomSnapshot = [normal, mixed with { Quantity = 3 }, plannedOnly, unclear with { Quantity = 3 }, omit with { Quantity = 2 }],
            SelectedBomItemIds = [mixed.Id, plannedOnly.Id, unclear.Id, omit.Id],
            ChangeReasonSelections = [new("Other", "Repair", "计划外", "维修更换")]
        };
        await repository.CreateReleasePackageAsync(formal, default);
        await repository.CreateReleasePackageAsync(planned, default);
        var working = planned.StandardBomSnapshot.Select(item => item.Id == unclear.Id || item.Id == omit.Id
            ? item with { Quantity = 5 } : item).ToArray();
        await repository.ReplaceBomAsync(source.Id, BomKind.Standard, working, default);

        // 计划外增补之后又做了正常变更，设计数量与原计划外记录不一致，应保留人工核对。
        var changed = planned with
        {
            Id = Guid.NewGuid(), Number = "DESIGN-2", ChangeReasonSelections = [], StandardBomSnapshot = working,
            SelectedBomItemIds = [unclear.Id, omit.Id], CreatedAt = now.AddHours(-3), PublishedAt = now.AddHours(-3)
        };
        await repository.CreateReleasePackageAsync(changed, default);
        var preview = await service.PreviewAsync(source.Id, target.Id, options, actor, role, default);
        var mixedPreview = Assert.Single(preview.PlannedOutsideRows, row => row.SourceBomItemId == mixed.Id);
        Assert.Equal(2, mixedPreview.DesignQuantity);
        Assert.Equal(2, Assert.Single(mixedPreview.Releases).PublishedQuantity);
        Assert.Equal(0, Assert.Single(preview.PlannedOutsideRows, row => row.SourceBomItemId == plannedOnly.Id).DesignQuantity);
        Assert.Equal(2, preview.PlannedOutsideRows.Count(row => row.RequiresReview));
        Assert.Equal(4, preview.BomItemCount);
        Assert.NotNull(preview.PlannedOutsideReviewToken);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ExecuteAsync(source.Id, target.Id, options, actor, role, default));
        var confirmed = options with
        {
            DesignReviewToken = preview.DesignReviewToken,
            PlannedOutsideReviewToken = preview.PlannedOutsideReviewToken,
            PlannedOutsideConfirmations = [new(unclear.Id, 4), new(omit.Id, 0)]
        };
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ExecuteAsync(source.Id, target.Id,
            confirmed with { PlannedOutsideConfirmations = [new(unclear.Id, 4)] }, actor, role, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ExecuteAsync(source.Id, target.Id,
            confirmed with { PlannedOutsideConfirmations = [new(unclear.Id, 4.5m), new(omit.Id, 0)] }, actor, role, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ExecuteAsync(source.Id, target.Id,
            confirmed with { PlannedOutsideConfirmations = [new(unclear.Id, null), new(omit.Id, 0)] }, actor, role, default));

        working = working.Select(item => item.Id == unclear.Id ? item with { Quantity = 6 } : item).ToArray();
        await repository.ReplaceBomAsync(source.Id, BomKind.Standard, working, default);
        var afterWork = await service.PreviewAsync(source.Id, target.Id, options, actor, role, default);
        Assert.Equal(preview.PlannedOutsideReviewToken, afterWork.PlannedOutsideReviewToken);
        Assert.Equal(preview.DesignReviewToken, afterWork.DesignReviewToken);
        await repository.CreateReleasePackageAsync(changed with { Id = Guid.NewGuid(), Number = "DESIGN-3", CreatedAt = now,
            PublishedAt = now, StandardBomSnapshot = working }, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ExecuteAsync(source.Id, target.Id, confirmed, actor, role, default));
        Assert.Empty(await repository.GetBomAsync(target.Id, BomKind.Standard, default));
        var refreshed = await service.PreviewAsync(source.Id, target.Id, options, actor, role, default);
        Assert.NotEqual(preview.PlannedOutsideReviewToken, refreshed.PlannedOutsideReviewToken);
        confirmed = confirmed with { PlannedOutsideReviewToken = refreshed.PlannedOutsideReviewToken, DesignReviewToken = refreshed.DesignReviewToken };
        var authorizedSettings = await repository.GetAuthorizationSettingsAsync(default);
        var roleCode = (await repository.FindUserAsync(actor, default))!.EffectiveRoleCode;
        var revokedSettings = await repository.SaveAuthorizationSettingsAsync(authorizedSettings with
        {
            Templates = authorizedSettings.Templates.Select(template => template.RoleCode == roleCode
                ? template with { Grants = template.Grants.Where(grant => grant.Permission != PermissionCodes.BomEdit).ToArray() }
                : template).ToArray()
        }, authorizedSettings.Revision, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ExecuteAsync(source.Id, target.Id, confirmed, actor, role, default));
        Assert.Empty(await repository.GetBomAsync(target.Id, BomKind.Standard, default));
        await repository.SaveAuthorizationSettingsAsync(authorizedSettings, revokedSettings.Revision, default);
        var result = await service.ExecuteAsync(source.Id, target.Id, confirmed, actor, role, default);
        Assert.Equal(3, result.BomItemCount);
        var copied = await repository.GetBomAsync(target.Id, BomKind.Standard, default);
        Assert.Equal(7, Assert.Single(copied, item => item.DrawingNumber == normal.DrawingNumber).Quantity);
        Assert.Equal(2, Assert.Single(copied, item => item.DrawingNumber == mixed.DrawingNumber).Quantity);
        Assert.Equal(4, Assert.Single(copied, item => item.DrawingNumber == unclear.DrawingNumber).Quantity);
        Assert.All(copied, item =>
        {
            Assert.Equal(item.Id, item.ReleaseTrackingId);
            Assert.DoesNotContain(working, sourceItem => sourceItem.Id == item.Id);
        });
        Assert.Empty(await repository.ListReleasePackagesAsync(target.Id, default));
        Assert.Equal(4, (await repository.ListReleasePackagesAsync(source.Id, default)).Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExecuteAsync_PreservesAllModelsOfMultiModelDrawing(bool formalDrawing, bool finalized)
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        await ConfigureCopyActorAsync(repository);
        var root = Path.Combine(Path.GetTempPath(), "pdm-copy-multi-model", Guid.NewGuid().ToString("N"));
        try
        {
            var source = await repository.CreateProjectAsync(new("MULTI-SOURCE", "多模型源", "admin", Path.Combine(root, "source"), Path.Combine(root, "source-release")), "admin", default);
            var target = await repository.CreateProjectAsync(new("MULTI-TARGET", "多模型目标", "admin", Path.Combine(root, "target"), Path.Combine(root, "target-release")), "admin", default);
            var first = await repository.RegisterDocumentAsync(new(source.Id, "P1", "零件一", "P1.SLDPRT", DocumentKind.Part), "admin", default);
            var second = await repository.RegisterDocumentAsync(new(source.Id, "P2", "零件二", "P2.SLDPRT", DocumentKind.Part), "admin", default);
            var drawing = await repository.RegisterDocumentAsync(new(source.Id, "D1", "多模型图", "D1.SLDDRW", DocumentKind.Drawing, RelatedModelDocumentId: first.Id), "admin", default);
            await repository.RegisterDocumentAsync(new(source.Id, "D1", "多模型图", "D1.SLDDRW", DocumentKind.Drawing, RelatedModelDocumentId: second.Id), "admin", default);
            DocumentReferenceNode Node(PdmDocument document) => new(Guid.NewGuid(), document.Id, document.FileName, document.FileName, document.Name, document.Kind, "Default", 1, ReferenceNodeStatus.Normal, RevisionLabel.InitialWork(), null, []);
            foreach (var document in new[] { first, second, drawing })
            {
                var relative = formalDrawing && document.Kind == DocumentKind.Drawing
                    ? Path.Combine(".release-formal", Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") + ".slddrw")
                    : Path.Combine(".versions", document.Id.ToString("N"), "W1", document.FileName);
                var file = Path.Combine(source.VaultLocation, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var bytes = System.Text.Encoding.UTF8.GetBytes(document.FileName);
                await File.WriteAllBytesAsync(file, bytes);
                File.SetAttributes(file, FileAttributes.ReadOnly);
                var node = Node(document) with { Children = document.Kind == DocumentKind.Drawing ? [Node(first), Node(second)] : [] };
                await repository.CheckoutAsync(document.Id, "admin", default);
                await repository.CheckInVersionAsync(document.Id, "admin", new(new(relative, bytes.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), DateTimeOffset.UtcNow),
                    "建立复制源", new Dictionary<string, string?>(), new(Guid.NewGuid(), source.Id, document.Id, DateTimeOffset.UtcNow, "admin", node, new string('A', 64)), [], []), default);
            }
            var options = Options.Create(new PdmStorageOptions { UploadTempRoot = Path.Combine(root, "uploads") });
            var service = new ProjectCopyService(repository, new LocalFileStorage(options, repository, TimeProvider.System), new InMemoryProjectFileRepository(TimeProvider.System),
                new LocalProjectFileStorage(options, TimeProvider.System), new InMemoryValidationPlanRepository(), TimeProvider.System);
            var copyOptions = new ProjectCopyOptions(true, true, finalized, false, []);
            Guid? frozenVersionId = null;
            if (finalized)
            {
                var versions = await repository.ListProjectDocumentVersionsAsync(source.Id, default);
                frozenVersionId = versions.Single(v => v.DocumentId == first.Id).Id;
                var now = DateTimeOffset.UtcNow;
                var package = new ReleasePackage(Guid.NewGuid(), source.Id, "N1", ReleasePackageState.Published, null, "", "", [], now, now, null)
                {
                    Scope = ReleaseScope.NonStandardWithDrawing,
                    NonStandardBomSnapshot = [new BomItem(Guid.NewGuid(), source.Id, BomKind.NonStandard, 1, "P1", "零件一", 2, "001", null, null, "", true)
                        { SourceDocumentId = first.Id }],
                    VersionBindings = versions.Select(v => new ReleaseVersionBinding(v.DocumentId, v.Id, v.Revision.Display, v.Sha256, true,
                        DrawingModelDocumentId: v.DocumentId == drawing.Id ? first.Id : null)).ToArray()
                };
                await repository.CreateReleasePackageAsync(package, default);
                await new BomFinalizationService(repository, TimeProvider.System).SetAsync(source.Id, BomKind.NonStandard,
                    package.Id, null, "admin", UserRole.Administrator, default);
                var relative = Path.Combine(".versions", first.Id.ToString("N"), "W2", first.FileName);
                var file = Path.Combine(source.VaultLocation, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                byte[] bytes = [2, 3, 4, 5];
                await File.WriteAllBytesAsync(file, bytes);
                File.SetAttributes(file, FileAttributes.ReadOnly);
                await repository.CheckoutAsync(first.Id, "admin", default);
                await repository.CheckInVersionAsync(first.Id, "admin", new(new(relative, bytes.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), DateTimeOffset.UtcNow),
                    "定版后的工作稿", new Dictionary<string, string?>(), new(Guid.NewGuid(), source.Id, first.Id, DateTimeOffset.UtcNow, "admin", Node(first), new string('B', 64)), [], []), default);
                Assert.Equal(2, (await repository.ListDocumentVersionsAsync(first.Id, default)).Count);
            }
            var copied = await service.ExecuteAsync(source.Id, target.Id, copyOptions, "admin", UserRole.Administrator, default);
            Assert.Equal(3, copied.DocumentCount);
            var documents = await repository.ListDocumentsAsync(target.Id, default);
            if (finalized)
            {
                var copiedModel = Assert.Single(documents, item => item.DrawingNumber == first.DrawingNumber);
                var savedVersion = Assert.Single(await repository.ListDocumentVersionsAsync(copiedModel.Id, default));
                Assert.Equal(frozenVersionId, savedVersion.SourceVersionId);
                Assert.Equal(copiedModel.Id, Assert.Single(await repository.GetBomAsync(target.Id, BomKind.NonStandard, default)).SourceDocumentId);
            }
            var copiedDrawing = Assert.Single(documents, item => item.Kind == DocumentKind.Drawing);
            var relations = await repository.ListDocumentRelationsAsync(target.Id, default);
            Assert.Equal(2, relations.Count);
            Assert.All(relations, relation => Assert.Equal(copiedDrawing.Id, relation.DrawingDocumentId));
            Assert.Equal(documents.Where(item => item.Kind == DocumentKind.Part).Select(item => item.Id).Order(), relations.Select(item => item.ModelDocumentId).Order());
            var version = Assert.Single(await repository.ListDocumentVersionsAsync(copiedDrawing.Id, default));
            Assert.StartsWith(".versions", version.StorageRelativePath);
            Assert.True(File.GetAttributes(Path.Combine(target.VaultLocation, version.StorageRelativePath)).HasFlag(FileAttributes.ReadOnly));
            Assert.All(version.ReferenceSnapshot.Children, child => Assert.Contains(documents, item => item.Id == child.DocumentId));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task FinalizationIsProjectScopedAndOnlyLatestUnpinnedFormalVersionsRequireConfirmation()
    {
        var clock = TimeProvider.System;
        var repository = new InMemoryPdmRepository(clock);
        await ConfigureCopyActorAsync(repository);
        var root = Path.Combine(Path.GetTempPath(), "pdm-copy-finalized", Guid.NewGuid().ToString("N"));
        const string actor = "admin";
        const UserRole role = UserRole.Administrator;
        var source = await repository.CreateProjectAsync(new("FINAL-SOURCE", "定版来源", actor,
            Path.Combine(root, "source-vault"), Path.Combine(root, "source-release")), actor, default);
        var target = await repository.CreateProjectAsync(new("FINAL-TARGET", "定版目标", actor,
            Path.Combine(root, "vault"), Path.Combine(root, "release")), actor, default);
        var config = Options.Create(new PdmStorageOptions { UploadTempRoot = Path.Combine(root, "upload") });
        var service = new ProjectCopyService(repository, new LocalFileStorage(config, repository, clock),
            new InMemoryProjectFileRepository(clock), new LocalProjectFileStorage(config, clock), new InMemoryValidationPlanRepository(), clock);
        var options = new ProjectCopyOptions(false, false, true, false, []);
        var now = clock.GetUtcNow();
        var item = new BomItem(Guid.NewGuid(), source.Id, BomKind.Standard, 1, "MX-001", "轴承", 2, "001", null, null, "", true);
        await repository.ReplaceBomAsync(source.Id, BomKind.Standard, [item with { Quantity = 88 }], default);
        var work = await service.PreviewAsync(source.Id, target.Id, options, actor, role, default);
        Assert.False(work.CanExecute);
        var first = new ReleasePackage(Guid.NewGuid(), source.Id, "S1", ReleasePackageState.Published, null, "", "", [],
            now.AddDays(-4), now.AddDays(-4), null)
        {
            Scope = ReleaseScope.StandardFormal, StandardBomSnapshot = [item], CreatesManufacturingBaseline = false
        };
        var test = first with { Id = Guid.NewGuid(), Number = "S2", Scope = ReleaseScope.StandardSupplement,
            StandardBomSnapshot = [item with { Quantity = 9 }], CreatedAt = now.AddDays(-3), PublishedAt = now.AddDays(-3) };
        var unplanned = test with { Id = Guid.NewGuid(), Number = "EXTRA", Scope = ReleaseScope.PlannedOutsidePurchase,
            CreatedAt = now.AddDays(-2), PublishedAt = now.AddDays(-2), StandardBomSnapshot = [item with { Quantity = 70 }] };
        var other = test with { Id = Guid.NewGuid(), Number = "OLD-EXTRA", CreatedAt = now, PublishedAt = now,
            ChangeReasonSelections = [new("Other", "Repair", "计划外", "维修更换")] };
        foreach (var package in new[] { first, test, unplanned, other })
            await repository.CreateReleasePackageAsync(package, default);
        var fallback = await service.PreviewAsync(source.Id, target.Id, options, actor, role, default);
        Assert.True(fallback.RequiresDesignConfirmation);
        Assert.Contains("S2", Assert.Single(fallback.DesignSources));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ExecuteAsync(source.Id, target.Id, options, actor, role, default));
        var finals = new BomFinalizationService(repository, clock);
        Task<BomFinalization> Set(ReleasePackage p, Guid? expected = null) =>
            finals.SetAsync(source.Id, BomKind.Standard, p.Id, expected, actor, role, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => Set(unplanned));
        await Assert.ThrowsAsync<PdmRuleException>(() => Set(other));
        await Assert.ThrowsAsync<PdmNotFoundException>(() => finals.SetAsync(target.Id, BomKind.Standard, first.Id, null, actor, role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => finals.SetAsync(source.Id, BomKind.Standard, first.Id, null, "unknown", role, default));
        var pinned = await Set(test);
        Assert.Equal(pinned.Id, (await Set(test)).Id);
        await Assert.ThrowsAsync<PdmConflictException>(() => Set(first));
        var previous = await Set(first, pinned.Id);
        Assert.Equal(previous, Assert.Single(await finals.ReadAsync(source.Id, actor, role, default)));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ExecuteAsync(source.Id, target.Id,
            options with { DesignReviewToken = fallback.DesignReviewToken }, actor, role, default));
        var frozen = await service.PreviewAsync(source.Id, target.Id, options, actor, role, default);
        Assert.False(frozen.RequiresDesignConfirmation);
        Assert.Contains("S1", Assert.Single(frozen.DesignSources));
        await service.ExecuteAsync(source.Id, target.Id, options with { DesignReviewToken = frozen.DesignReviewToken }, actor, role, default);
        Assert.Equal(2, Assert.Single(await repository.GetBomAsync(target.Id, BomKind.Standard, default)).Quantity);
        Assert.Equal(4, (await repository.ListReleasePackagesAsync(source.Id, default)).Count);
        Assert.Empty(await repository.ListReleasePackagesAsync(target.Id, default));
    }

    [Upton.Pdm.Domain.Tests.PrivateBomMySqlFact]
    public async Task DesignHistorySurvivesRepositoryReopenAndAtomicConcurrentSet()
    {
        var connection = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe, UserID = "root",
            PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"), SslMode = MySqlSslMode.Disabled,
            AllowUserVariables = true, GuidFormat = MySqlGuidFormat.Binary16, Pooling = false
        };
        await using var server = new MySqlConnection(connection.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var schema = $"copy_final_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        connection.Database = schema;
        var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connection.ConnectionString });
        var clock = TimeProvider.System;
        await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, clock).RunAsync(default);
        await using var db = new MySqlConnection(connection.ConnectionString);
        await db.OpenAsync();
        var repo = new MySqlPdmRepository(options, clock);
        var projectId = Guid.NewGuid();
        await db.ExecuteAsync("""
            INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at)
            VALUES(@projectId,'COPY-QA','定版验收','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
            """, new { projectId });
        var now = clock.GetUtcNow();
        var item = new BomItem(Guid.NewGuid(), projectId, BomKind.Standard, 1, "TEST", "物料", 2, "001", null, null, "", true);
        var releases = new List<ReleasePackage>();
        for (var n = 0; n < 4; n++)
        {
            var package = new ReleasePackage(Guid.NewGuid(), projectId, $"S{n}", ReleasePackageState.Draft, null, "", "", [], now, null, null)
            {
                Scope = n == 3 ? ReleaseScope.PlannedOutsidePurchase : ReleaseScope.StandardFormal,
                StandardBomSnapshot = [item with { Quantity = 2 + n }], SelectedBomItemIds = [item.Id]
            };
            await repo.CreateReleasePackageAsync(package, default);
            await db.ExecuteAsync("UPDATE release_package SET state='Published',published_at=UTC_TIMESTAMP(6) WHERE id=@Id", new { package.Id });
            releases.Add(package);
        }
        var history = await repo.ReadCopyHistoryAsync(projectId, default);
        Assert.Equal(3, history.Count);
        Assert.Equal(2, Assert.Single(history.Single(p => p.Id == releases[0].Id).StandardBomSnapshot).Quantity);
        BomFinalization Pin(int index) => new(Guid.NewGuid(), projectId, BomKind.Standard, releases[index].Id, releases[index].Number, now);
        var first = await repo.SaveFinalizationAsync(Pin(0), null, "qa", default);
        Assert.Equal(first.Id, (await repo.SaveFinalizationAsync(Pin(0), null, "qa", default)).Id);
        async Task<Guid?> Set(int index)
        {
            try { return (await repo.SaveFinalizationAsync(Pin(index), first.Id, "qa", default)).Id; }
            catch (PdmConflictException) { return null; }
        }
        var winner = Assert.Single(await Task.WhenAll(Set(1), Set(2)), id => id.HasValue);
        var reloaded = Assert.Single(await new MySqlPdmRepository(options, clock).ReadFinalizationsAsync(projectId, default));
        Assert.Equal(winner, reloaded.Id);
        Assert.Equal(BomKind.Standard, reloaded.Kind);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bom_finalization WHERE project_id=@projectId", new { projectId }));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_entry WHERE action_name='release.finalize'"));
    }

    [Fact]
    public async Task ExecuteAsync_CopiesOnlyValidationCheckItems()
    {
        var clock = TimeProvider.System;
        var repository = new InMemoryPdmRepository(clock);
        await ConfigureCopyActorAsync(repository);
        var projectFiles = new InMemoryProjectFileRepository(clock);
        var validationPlans = new InMemoryValidationPlanRepository();
        var root = Path.Combine(Path.GetTempPath(), "pdm-project-copy-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Assert.Single(await repository.ListProjectsAsync(default));
            var target = await repository.CreateProjectAsync(new CreateProjectCommand(
                "COPY-001", "复制目标", "admin", Path.Combine(root, "target-vault"), Path.Combine(root, "target-release")), "admin", default);
            var now = clock.GetUtcNow();
            var sourcePlanId = Guid.NewGuid();
            var sourceItemId = Guid.NewGuid();
            await validationPlans.SavePlanAsync(new ProjectValidationPlan(
                sourcePlanId, source.Id, 3, ProjectValidationPlanState.Effective, "编制人", new DateOnly(2026, 9, 10),
                [new(sourceItemId, null, null, "安全", "检查急停按钮", "技术协议", new DateOnly(2026, 9, 11), "合格", null, "张三", "已确认", 1)],
                [new(Guid.NewGuid(), sourcePlanId, 1, ApprovalStage.Approval, "审核", "manager", ApprovalDecision.Approved, "manager", "同意", now, now)],
                [new(Guid.NewGuid(), sourcePlanId, ValidationPlanAttachmentKind.PlanDocument, "验证计划.pdf", 1, "plan.pdf", 10, new string('A', 64), "admin", now)],
                "admin", now, "admin", now, 1), null, default);

            var storageOptions = Options.Create(new PdmStorageOptions
            {
                UploadTempRoot = Path.Combine(root, "uploads")
            });
            var service = new ProjectCopyService(
                repository,
                new LocalFileStorage(storageOptions, repository, clock),
                projectFiles,
                new LocalProjectFileStorage(storageOptions, clock),
                validationPlans,
                clock);

            var result = await service.ExecuteAsync(source.Id, target.Id,
                new(false, false, false, true, []), "admin", UserRole.Administrator, default);

            Assert.Equal(1, result.ValidationItemCount);
            Assert.Equal(0, result.DocumentCount);
            Assert.Equal(0, result.BomItemCount);
            Assert.Equal(0, result.ProjectFileCount);
            var copied = Assert.IsType<ProjectValidationPlan>(await validationPlans.FindPlanAsync(target.Id, default));
            Assert.Equal(ProjectValidationPlanState.Draft, copied.State);
            Assert.Equal(1, copied.RevisionNumber);
            Assert.Null(copied.PreparedBy);
            Assert.Null(copied.ValidationDate);
            Assert.Empty(copied.ApprovalTasks);
            Assert.Empty(copied.Attachments);
            var item = Assert.Single(copied.Items);
            Assert.NotEqual(sourceItemId, item.Id);
            Assert.Equal("检查急停按钮", item.ValidationContent);
            Assert.Null(item.ValidationDate);
            Assert.Null(item.Result);
            Assert.Null(item.ResponsiblePerson);
            Assert.Null(item.Remark);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
