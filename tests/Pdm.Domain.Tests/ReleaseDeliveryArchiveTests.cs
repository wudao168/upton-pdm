using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

/// <summary>发布成品归档：机械发布汇总到"机械发布"，电气发布汇总到"电气发布"，重复执行不产生重复版本。</summary>
public sealed class ReleaseDeliveryArchiveTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task PublishedDeliverablesAreArchivedIntoReleaseFolders()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-release-archive-test", Guid.NewGuid().ToString("N"));
        try
        {
            var clock = TimeProvider.System;
            var repository = new InMemoryPdmRepository(clock);
            var files = new InMemoryProjectFileRepository(clock);
            var service = new ReleaseDeliveryArchiveService(repository, files, clock);
            var project = await repository.FindProjectAsync(ProjectId, default) ?? throw new InvalidOperationException("测试项目不存在。");
            var publishedPath = Path.Combine(root, "RP-ARCHIVE-1");
            Directory.CreateDirectory(publishedPath);
            await File.WriteAllTextAsync(Path.Combine(publishedPath, "nonstandard-parts-bom.xlsx"), "bom");
            await File.WriteAllTextAsync(Path.Combine(publishedPath, "7080113.00-01.step"), "step");
            await File.WriteAllTextAsync(Path.Combine(publishedPath, "manifest.json"), "{}");
            var package = await CreatePublishedPackageAsync(repository, project.Id, publishedPath, "RP-ARCHIVE-1", ReleaseScope.NonStandardWithDrawing);

            Assert.Equal(2, await service.ArchiveAsync(package.Id, "admin", default));

            var mechanical = await repository.FindProjectFolderByKeyAsync(project.Id, "mechanical.release", default);
            Assert.NotNull(mechanical);
            var archived = await files.ListAsync(mechanical!.RootProjectId, mechanical.Id, false, default);
            Assert.Equal(["7080113.00-01.step", "nonstandard-parts-bom.xlsx"], archived.Select(item => item.FileName).OrderBy(name => name).ToArray());
            // 登记的是发布目录里已有的文件，不复制内容；相对路径带发布包号，避免后续发布重名撞唯一索引。
            Assert.All(archived, item => Assert.Equal(Path.GetDirectoryName(publishedPath), item.CurrentVersion!.StorageRoot));
            Assert.All(archived, item => Assert.Equal(Path.Combine(Path.GetFileName(publishedPath), item.FileName), item.CurrentVersion!.StorageRelativePath));
            Assert.All(archived, item => Assert.Equal("发布成品 · RP-ARCHIVE-1", item.CurrentVersion!.Comment));

            // 重复执行（例如重启补登记、转图补齐后再次归档）不生成重复版本。
            Assert.Equal(0, await service.ArchiveAsync(package.Id, "admin", default));
            foreach (var item in archived) Assert.Single(await files.ListVersionsAsync(item.Id, default));

            // 电气发布汇总到"电气发布"。
            var electricalPath = Path.Combine(root, "RP-ARCHIVE-2");
            Directory.CreateDirectory(electricalPath);
            await File.WriteAllTextAsync(Path.Combine(electricalPath, "electrical-bom.xlsx"), "bom");
            var electricalPackage = await CreatePublishedPackageAsync(repository, project.Id, electricalPath, "RP-ARCHIVE-2", ReleaseScope.ElectricalFormal);

            Assert.Equal(1, await service.ArchiveAsync(electricalPackage.Id, "admin", default));

            var electrical = await repository.FindProjectFolderByKeyAsync(project.Id, "electrical.release", default);
            Assert.NotNull(electrical);
            var electricalFiles = await files.ListAsync(electrical!.RootProjectId, electrical.Id, false, default);
            Assert.Equal("electrical-bom.xlsx", Assert.Single(electricalFiles).FileName);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task NestedPreviewsAndSameNamedNewPackagesAreArchivedAndBackfillKeepsNewestCurrent()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-release-archive-test", Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new InMemoryPdmRepository(TimeProvider.System);
            var files = new InMemoryProjectFileRepository(TimeProvider.System);
            var service = new ReleaseDeliveryArchiveService(repository, files, TimeProvider.System);
            var oldPath = Path.Combine(root, "RP-OLD");
            var newPath = Path.Combine(root, "RP-NEW");
            Directory.CreateDirectory(Path.Combine(oldPath, "previews"));
            Directory.CreateDirectory(Path.Combine(newPath, "previews"));
            await File.WriteAllTextAsync(Path.Combine(oldPath, "nonstandard-parts-bom.xlsx"), "old-bom");
            await File.WriteAllTextAsync(Path.Combine(newPath, "nonstandard-parts-bom.xlsx"), "new-bom");
            await File.WriteAllTextAsync(Path.Combine(oldPath, "previews", "drawing.pdf"), "same-pdf");
            await File.WriteAllTextAsync(Path.Combine(newPath, "previews", "drawing.pdf"), "same-pdf");
            var oldPackage = await CreatePublishedPackageAsync(repository, ProjectId, oldPath, "RP-OLD", ReleaseScope.NonStandardWithDrawing);
            var newPackage = await CreatePublishedPackageAsync(repository, ProjectId, newPath, "RP-NEW", ReleaseScope.NonStandardWithDrawing);
            await repository.MarkPublishedAsync(oldPackage.Id, oldPath, DateTimeOffset.UtcNow.AddDays(-1), default);
            Assert.Equal(2, await service.ArchiveAsync(newPackage.Id, "admin", default));
            Assert.Equal(2, await service.ArchiveAsync(oldPackage.Id, "admin", default));
            Assert.Equal(0, await service.ArchiveAsync(newPackage.Id, "admin", default));
            var folder = (await repository.FindProjectFolderByKeyAsync(ProjectId, "mechanical.release", default))!;
            var archived = await files.ListAsync(folder.RootProjectId, folder.Id, false, default);
            Assert.Equal(2, archived.Count);
            foreach (var file in archived)
            {
                Assert.StartsWith("RP-NEW", file.CurrentVersion!.StorageRelativePath);
                Assert.Equal(2, (await files.ListVersionsAsync(file.Id, default)).Count);
            }
            Assert.Contains(archived, item => item.CurrentVersion!.StorageRelativePath == Path.Combine("RP-NEW", "previews", "drawing.pdf"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task MissingPublishedDirectoryCannotBeReportedAsArchived()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var package = await CreatePublishedPackageAsync(repository, ProjectId,
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), "RP-MISSING", ReleaseScope.NonStandardWithDrawing);
        var service = new ReleaseDeliveryArchiveService(repository, new InMemoryProjectFileRepository(TimeProvider.System), TimeProvider.System);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ArchiveAsync(package.Id, "admin", default));
    }

    [Fact]
    public async Task UnpublishedOrMissingDirectoryArchivesNothing()
    {
        var clock = TimeProvider.System;
        var repository = new InMemoryPdmRepository(clock);
        var files = new InMemoryProjectFileRepository(clock);
        var service = new ReleaseDeliveryArchiveService(repository, files, clock);
        var project = await repository.FindProjectAsync(ProjectId, default) ?? throw new InvalidOperationException("测试项目不存在。");
        var draft = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-ARCHIVE-DRAFT", ReleasePackageState.Draft,
            null, string.Empty, string.Empty, [], clock.GetUtcNow(), null, null) { Scope = ReleaseScope.NonStandardWithDrawing };
        await repository.CreateReleasePackageAsync(draft, default);

        Assert.Equal(0, await service.ArchiveAsync(draft.Id, "admin", default));
        Assert.Equal(0, await service.ArchiveAsync(Guid.NewGuid(), "admin", default));
    }

    [Theory]
    [InlineData(ReleaseScope.StandardLongLead, BomKind.Standard, "long-lead-standard-parts-bom", "mechanical.release")]
    [InlineData(ReleaseScope.StandardFormal, BomKind.Standard, "standard-parts-bom", "mechanical.release")]
    [InlineData(ReleaseScope.StandardSupplement, BomKind.Standard, "standard-parts-bom", "mechanical.release")]
    [InlineData(ReleaseScope.NonStandardLongLead, BomKind.NonStandard, "long-lead-nonstandard-parts-bom", "mechanical.release")]
    [InlineData(ReleaseScope.NonStandardWithDrawing, BomKind.NonStandard, "nonstandard-parts-bom", "mechanical.release")]
    [InlineData(ReleaseScope.NonStandardSupplement, BomKind.NonStandard, "nonstandard-parts-bom", "mechanical.release")]
    [InlineData(ReleaseScope.ElectricalLongLead, BomKind.Electrical, "long-lead-electrical-bom", "electrical.release")]
    [InlineData(ReleaseScope.ElectricalFormal, BomKind.Electrical, "electrical-bom", "electrical.release")]
    [InlineData(ReleaseScope.ElectricalSupplement, BomKind.Electrical, "electrical-bom", "electrical.release")]
    [InlineData(ReleaseScope.PlannedOutsidePurchase, BomKind.Standard, "outside-purchase", "mechanical.release")]
    public async Task FrozenPurchasePdfSurvivesPublicationRestoreAndPreviewRefresh(
        ReleaseScope scope, BomKind kind, string stem, string folderKey)
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-purchase-publish-test", Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new InMemoryPdmRepository(TimeProvider.System);
            var files = new InMemoryProjectFileRepository(TimeProvider.System);
            var archive = new ReleaseDeliveryArchiveService(repository, files, TimeProvider.System);
            var project = (await repository.FindProjectAsync(ProjectId, default))! with
                { VaultLocation = Path.Combine(root, "vault"), ReleaseLocation = Path.Combine(root, "release") };
            var item = new BomItem(Guid.NewGuid(), project.Id, kind, 1, "TEST-01", "采购件", 1, "个", null, "M3", "W1", true);
            var package = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-QA-1", ReleasePackageState.Publishing,
                Guid.NewGuid(), "M1", "E1", [], DateTimeOffset.UtcNow, null, null)
            {
                Scope = scope,
                MechanicalBomSnapshot = kind == BomKind.Electrical ? [] : [item],
                StandardBomSnapshot = kind == BomKind.Standard ? [item] : [],
                NonStandardBomSnapshot = kind == BomKind.NonStandard ? [item] : [],
                ElectricalBomSnapshot = kind == BomKind.Electrical ? [item] : []
            };
            var publisher = new AtomicReleasePackagePublisher(TimeProvider.System);
            await publisher.PrepareAsync(package, project, default);
            var staging = Path.Combine(project.VaultLocation, ".release-staging", package.Number);
            var pdf = $"{package.Number}-{stem}-采购清单.pdf";
            Assert.True(File.Exists(Path.Combine(staging, pdf)));
            Directory.CreateDirectory(Path.Combine(staging, "previews"));
            foreach (var stale in new[] { "unbound.pdf", "old.step", "old.stp", "RP-OTHER-" + stem + "-采购清单.pdf",
                Path.Combine("previews", pdf) })
                await File.WriteAllTextAsync(Path.Combine(staging, stale), "stale");

            var published = (await publisher.PublishAsync(package, project, [], default)).PublishedPath;
            var pdfPath = Path.Combine(published, pdf);
            Assert.True(File.Exists(pdfPath), "采购清单在暂存目录已生成，正式发布目录缺失。");
            var frozen = await File.ReadAllBytesAsync(pdfPath);
            Assert.Equal(published, (await publisher.PublishAsync(package, project, [], default)).PublishedPath);
            package = await repository.CreateReleasePackageAsync(package with
                { PublishedPath = published, State = ReleasePackageState.Published, PublishedAt = DateTimeOffset.UtcNow }, default);
            for (var pass = 0; pass < 2; pass++)
            {
                if (pass == 1) await ReleaseDeliveryFiles.RefreshManifestAsync(package, new Dictionary<Guid, DocumentPreviewArtifact>(), default);
                await ReleaseDeliveryFiles.VerifyChecksumsAsync(published, default);
                Assert.Equal(new[] { pdf, stem + ".xlsx" }.Order(), (await ReleaseDeliveryFiles.ManifestFilesAsync(published, default))
                    .Select(path => Path.GetRelativePath(published, path)).Order());
                Assert.Equal(frozen, await File.ReadAllBytesAsync(pdfPath));
                Assert.Equal(pass == 0 ? 2 : 0, await archive.ArchiveAsync(package.Id, "system", default));
            }
            foreach (var (key, name) in new[] { ("purchase", pdf), (folderKey, stem + ".xlsx") })
            {
                var folder = (await repository.FindProjectFolderByKeyAsync(project.Id, key, default))!;
                var file = Assert.Single(await files.ListAsync(folder.RootProjectId, folder.Id, false, default));
                Assert.Equal(name, file.FileName);
                Assert.Single(await files.ListVersionsAsync(file.Id, default));
            }
            await File.WriteAllTextAsync(pdfPath, "tampered");
            await Assert.ThrowsAsync<PdmConflictException>(() => ReleaseDeliveryFiles.RefreshManifestAsync(
                package, new Dictionary<Guid, DocumentPreviewArtifact>(), default));
            await Assert.ThrowsAsync<PdmConflictException>(() => publisher.PublishAsync(package, project, [], default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CombinedReleaseKeepsEachPurchaseListAndSeparatesSameSuffixAttachments()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-combined-purchase", Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new InMemoryPdmRepository(TimeProvider.System);
            var files = new InMemoryProjectFileRepository(TimeProvider.System);
            var archive = new ReleaseDeliveryArchiveService(repository, files, TimeProvider.System);
            var project = (await repository.FindProjectAsync(ProjectId, default))! with
                { VaultLocation = Path.Combine(root, "vault"), ReleaseLocation = Path.Combine(root, "release") };
            var batch = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-COMBINED", ReleasePackageState.Publishing,
                null, "M1", "E1", [], DateTimeOffset.UtcNow, null, null) { Scope = ReleaseScope.LegacyCombined };
            var publisher = new AtomicReleasePackagePublisher(TimeProvider.System);
            var attachments = Path.Combine(project.VaultLocation, ".release-staging", batch.Number, "standard-files");
            Directory.CreateDirectory(attachments);
            const string attachment = "附件-采购清单.pdf";
            await File.WriteAllTextAsync(Path.Combine(attachments, attachment), "attachment");
            var published = (await publisher.PublishAsync(batch, project, [], default)).PublishedPath;
            var package = await repository.CreateReleasePackageAsync(batch with
                { PublishedPath = published, State = ReleasePackageState.Published, PublishedAt = DateTimeOffset.UtcNow }, default);
            await ReleaseDeliveryFiles.RefreshManifestAsync(package, new Dictionary<Guid, DocumentPreviewArtifact>(), default);
            Assert.Equal(7, await archive.ArchiveAsync(package.Id, "system", default));
            var purchase = (await repository.FindProjectFolderByKeyAsync(project.Id, "purchase", default))!;
            var mechanical = (await repository.FindProjectFolderByKeyAsync(project.Id, "mechanical.release", default))!;
            var pdfs = await files.ListAsync(purchase.RootProjectId, purchase.Id, false, default);
            var other = await files.ListAsync(mechanical.RootProjectId, mechanical.Id, false, default);
            Assert.Contains(other, file => file.FileName == attachment);
            Assert.Equal(3, pdfs.Count);
            foreach (var stem in new[] { "standard-parts-bom", "nonstandard-parts-bom", "electrical-bom" })
            {
                Assert.Contains(other, file => file.FileName == stem + ".xlsx");
                Assert.Contains(pdfs, file => file.FileName == $"{batch.Number}-{stem}-采购清单.pdf");
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PurchasePdfPreservesEveryReleaseAndIsIdempotent()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-purchase-pdf", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repository = new InMemoryPdmRepository(TimeProvider.System);
            var files = new InMemoryProjectFileRepository(TimeProvider.System);
            var service = new ReleaseDeliveryArchiveService(repository, files, TimeProvider.System);
            var project = (await repository.FindProjectAsync(ProjectId, default))!;
            for (var release = 1; release <= 2; release++)
            {
                var number = $"RP-PURCHASE-{release}";
                var path = Path.Combine(root, number); Directory.CreateDirectory(path);
                var package = await CreatePublishedPackageAsync(repository, project.Id, path, number, ReleaseScope.StandardFormal);
                var items = Enumerable.Range(1,120).Select(i => new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, i, $"M-{i:D4}", "采购清单中文物料名称", i, "个", "Q235B", "规格及备注分页验证", "W1", true)).ToArray();
                var bytes = BomPurchaseListPdf.Write(BomWorkbook.WriteStandardRelease(items, new Dictionary<string,decimal>()), project, package, "标准件BOM");
                using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(bytes), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                Assert.True(pdf.PageCount >= 3); Assert.Equal(number, pdf.Info.Subject);
                await File.WriteAllBytesAsync(Path.Combine(path, number + BomPurchaseListPdf.Suffix), bytes);
                Assert.Equal(1, await service.ArchiveAsync(package.Id, "admin", default));
                Assert.Equal(0, await service.ArchiveAsync(package.Id, "admin", default));
            }
            var folder = (await repository.FindProjectFolderByKeyAsync(project.Id, "purchase", default))!;
            var archived = await files.ListAsync(folder.RootProjectId, folder.Id, false, default);
            Assert.Equal(2, archived.Count);
            foreach (var file in archived) Assert.Single(await files.ListVersionsAsync(file.Id, default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static async Task<ReleasePackage> CreatePublishedPackageAsync(
        InMemoryPdmRepository repository,
        Guid projectId,
        string publishedPath,
        string number,
        ReleaseScope scope)
    {
        var now = TimeProvider.System.GetUtcNow();
        var package = new ReleasePackage(Guid.NewGuid(), projectId, number, ReleasePackageState.Published,
            null, string.Empty, string.Empty, [], now, now, publishedPath) { Scope = scope };
        return await repository.CreateReleasePackageAsync(package, default);
    }
}
