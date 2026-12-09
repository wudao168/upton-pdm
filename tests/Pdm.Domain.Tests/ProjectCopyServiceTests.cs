using Microsoft.Extensions.Options;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

public sealed class ProjectCopyServiceTests
{
    private static async Task ConfigureCopyActorAsync(InMemoryPdmRepository repository)
    {
        if (await repository.FindUserAsync("admin", default) is null)
            await repository.CreateUserAsync(new(Guid.NewGuid(), "admin", "复制验收人员", "unused", UserRole.Administrator, true), default);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var actor = (await repository.FindUserAsync("admin", default))!;
        var codes = new HashSet<string> { PermissionCodes.ProjectCreate, PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            PermissionCodes.DocumentEdit, PermissionCodes.BomEdit, PermissionCodes.ValidationPlanEdit,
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
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ExecuteAsync(source.Id, target.Id, confirmed, actor, role, default));
        Assert.Empty(await repository.GetBomAsync(target.Id, BomKind.Standard, default));
        var refreshed = await service.PreviewAsync(source.Id, target.Id, options, actor, role, default);
        Assert.NotEqual(preview.PlannedOutsideReviewToken, refreshed.PlannedOutsideReviewToken);
        confirmed = confirmed with { PlannedOutsideReviewToken = refreshed.PlannedOutsideReviewToken };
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
        Assert.Equal(2, (await repository.ListReleasePackagesAsync(source.Id, default)).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_PreservesAllModelsOfMultiModelDrawing(bool formalDrawing)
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
            var copied = await service.ExecuteAsync(source.Id, target.Id, new(true, true, false, false, []), "admin", UserRole.Administrator, default);
            Assert.Equal(3, copied.DocumentCount);
            var documents = await repository.ListDocumentsAsync(target.Id, default);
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
