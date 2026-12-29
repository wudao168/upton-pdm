using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ProductionDrawingAccessTests(PdmApiFactory factory) : IClassFixture<PdmApiFactory>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedDrawingDeliveriesAddressSeparatePdfsWithinOnePackageAndRejectForeignKeys(bool copiesOnly)
    {
        using var f = await CreateFixtureAsync();
        var original = f.Package.NonStandardBomSnapshot.Single();
        var copyId = Guid.NewGuid();
        var variant = MaterialCopyDelivery.VariantId(f.Drawing.Id, copyId);
        var copy = original with { Id = copyId, ReleaseTrackingId = copyId, Sequence = 2, DrawingNumber = "COPY-2",
            Material = "40Cr", CopiedFromBomItemId = original.Id, CopiedFromReleasePackageId = Guid.NewGuid() };
        var mainId = Guid.NewGuid();
        var main = copiesOnly ? copy with { Id = mainId, ReleaseTrackingId = mainId, DrawingNumber = "COPY-1", Material = "SUS304", Sequence = 3 } : original;
        var content = copiesOnly ? "首份副本PDF" : "关联原件PDF";
        var version = f.DrawingVersion;
        var primary = (await ReleasedVersionAsync(f.Drawing, Guid.NewGuid(), f.Root, DocumentPreviewFormat.Pdf, content)).Preview!
            with { SourceSha256 = version.Sha256 };
        var artifact = (await ReleasedVersionAsync(f.Drawing, Guid.NewGuid(), f.Root, DocumentPreviewFormat.Pdf, "副本PDF")).Preview!
            with { SourceSha256 = version.Sha256 };
        var package = f.Package with
        {
            NonStandardBomSnapshot = copiesOnly ? [original, main, copy] : [original, copy], SelectedBomItemIds = [main.Id, copy.Id],
            PdfTitleBlockSnapshot = new([], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
            {
                [f.Drawing.Id] = new(version.Id, version.Sha256, new Dictionary<string, string>
                    { ["materialCode"] = main.DrawingNumber }, [main.Id]) { LinkedOriginal = !copiesOnly, StrictMaterialCopy = copiesOnly },
                [variant] = new(version.Id, version.Sha256, new Dictionary<string, string>
                    { ["materialCode"] = copy.DrawingNumber }, [copy.Id]) { DrawingDocumentId = f.Drawing.Id, StrictMaterialCopy = true }
            }, true),
            PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [f.Drawing.Id] = primary, [variant] = artifact }
        };
        Store<ReleasePackage>(f.Repository, "packages")[package.Id] = package;
        var url = f.PreviewUrl(false) + $"?releasePackageId={package.Id}";
        Assert.Equal(content, await f.Client.GetStringAsync(url));
        Assert.Equal("副本PDF", await f.Client.GetStringAsync(url + $"&deliveryId={variant}"));
        using var foreign = await f.Client.GetAsync(url + $"&deliveryId={Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var noPackage = await f.Client.GetAsync(f.PreviewUrl(false) + $"?deliveryId={variant}");
        Assert.Equal(HttpStatusCode.NotFound, noPackage.StatusCode);
        var detail = await f.Client.GetFromJsonAsync<ProductionDrawingItem>(
            $"/api/production-drawings/{version.Id}?releasePackageId={package.Id}&deliveryId={variant}");
        Assert.Equal(copy.Id, Assert.Single(detail!.BomItems).Id);
        Task<HttpResponseMessage> Download(Guid key) => f.Client.PostAsJsonAsync($"/api/projects/{f.Project.Id}/production-drawings/archive", new
        {
            versionIds = new[] { version.Id }, format = "Pdf", items = new[] { f.Drawing.Id, key }
                .Select(deliveryId => new { releasePackageId = package.Id, documentId = f.Drawing.Id, versionId = version.Id, deliveryId })
        });
        using var invalid = await Download(Guid.NewGuid());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var response = await Download(variant);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync());
        var pdfs = archive.Entries.Where(entry => entry.Name.EndsWith(".pdf")).ToArray();
        Assert.Equal(2, pdfs.Length);
        if (copiesOnly) Assert.Equal(["COPY-1.pdf", "COPY-2.pdf"], pdfs.Select(entry => entry.Name).Order());
        foreach (var entry in pdfs)
        {
            using var reader = new StreamReader(entry.Open());
            Assert.Equal(entry.Name == "COPY-2.pdf" ? "副本PDF" : content, await reader.ReadToEndAsync());
        }
        // Fixture seeds the current rows after final approval has assigned the independent material codes.
        var storedBom = (List<BomItem>)typeof(InMemoryPdmRepository)
            .GetField("bomItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Repository)!;
        storedBom.AddRange(new[] { main, copy }.Select(row => row with { IsWearPart = true }));
        if (!copiesOnly) storedBom.Add(main with { Id = Guid.NewGuid(), Sequence = 4, IsWearPart = true });
        foreach (var mode in new[] { "Summary", "Structure" })
        {
            using var exported = await f.Client.GetAsync(WearExportUrl(f, mode, true));
            Assert.True(exported.IsSuccessStatusCode, await exported.Content.ReadAsStringAsync());
            if (exported.Content.Headers.ContentType!.MediaType != "application/zip")
            {
                using var fallback = new ZipArchive(await exported.Content.ReadAsStreamAsync());
                Assert.Fail(string.Join(" | ", DrawingStatuses(await ReadEntryAsync(fallback, "xl/worksheets/sheet2.xml"))));
            }
            using var wearArchive = new ZipArchive(await exported.Content.ReadAsStreamAsync());
            Assert.Equal(3, wearArchive.Entries.Count);
            var primaryPath = $"2D图纸/{main.DrawingNumber}_{f.Drawing.DrawingNumber}_B.pdf";
            var copyPath = $"2D图纸/{copy.DrawingNumber}_{f.Drawing.DrawingNumber}_B.pdf";
            Assert.Equal(content, await ReadEntryAsync(wearArchive, primaryPath));
            Assert.Equal("副本PDF", await ReadEntryAsync(wearArchive, copyPath));
            using var workbook = new MemoryStream();
            await using (var entry = wearArchive.Entries.Single(entry => entry.Name.EndsWith(".xlsx")).Open())
                await entry.CopyToAsync(workbook);
            workbook.Position = 0;
            var summary = BomWorkbook.Read(workbook);
            Assert.Equal(2, summary.Count);
            Assert.Equal(main.Quantity * (copiesOnly ? 1 : 2), Assert.Single(summary, row => row.DrawingNumber == main.DrawingNumber).Quantity);
            Assert.Equal(copy.Quantity, Assert.Single(summary, row => row.DrawingNumber == copy.DrawingNumber).Quantity);
            workbook.Position = 0;
            using var excel = new ZipArchive(workbook);
            var manifest = await ReadEntryAsync(excel, "xl/worksheets/sheet2.xml");
            Assert.Contains(primaryPath, manifest);
            Assert.Contains(copyPath, manifest);
        }
        Store<ReleasePackage>(f.Repository, "packages")[package.Id] = package with
            { PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [f.Drawing.Id] = version.Preview! } };
        using var missing = await f.Client.GetAsync(url + $"&deliveryId={variant}");
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        using var wearWithoutCopy = await f.Client.GetAsync(WearExportUrl(f, "Structure", true));
        wearWithoutCopy.EnsureSuccessStatusCode();
        using var onlyPrimary = new ZipArchive(await wearWithoutCopy.Content.ReadAsStreamAsync());
        Assert.Single(onlyPrimary.Entries, entry => entry.FullName.EndsWith(".pdf"));
        using var incompleteWorkbook = new ZipArchive(onlyPrimary.Entries.Single(entry => entry.Name.EndsWith(".xlsx")).Open());
        Assert.Contains("PDF 不可用", await ReadEntryAsync(incompleteWorkbook, "xl/worksheets/sheet2.xml"));
        Store<ReleasePackage>(f.Repository, "packages")[package.Id] = package with
            { PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [variant] = artifact } };
        using var missingPrimary = await f.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Conflict, missingPrimary.StatusCode);
    }

    [Fact]
    public async Task WearExportKeepsExcelWhenNoPdfIsAvailableAndExplainsEachMissingDrawing()
    {
        using var f = await CreateFixtureAsync();
        var published = f.Package.NonStandardBomSnapshot.Single() with { IsWearPart = true };
        var unpublished = published with { Id = Guid.NewGuid(), ReleaseTrackingId = Guid.NewGuid(), DrawingNumber = "待发布物料", Sequence = 2 };
        var unrelated = published with { Id = Guid.NewGuid(), ReleaseTrackingId = Guid.NewGuid(), SourceDocumentId = null, DrawingNumber = "无关联物料", Sequence = 3 };
        await f.Repository.ReplaceBomAsync(f.Project.Id, BomKind.NonStandard, [published, unpublished, unrelated], default);

        using var excelOnly = await f.Client.GetAsync(WearExportUrl(f, "Structure", false));
        excelOnly.EnsureSuccessStatusCode();
        using var plainWorkbook = new ZipArchive(await excelOnly.Content.ReadAsStreamAsync());
        Assert.Null(plainWorkbook.GetEntry("xl/worksheets/sheet2.xml"));

        await File.WriteAllTextAsync(Path.Combine(f.Root, f.DrawingVersion.Preview!.StorageRelativePath), "损坏的文件");
        using var fallback = await f.Client.GetAsync(WearExportUrl(f, "Structure", true));
        fallback.EnsureSuccessStatusCode();
        Assert.EndsWith(".xlsx", fallback.Content.Headers.ContentDisposition!.FileNameStar, StringComparison.Ordinal);
        using var workbook = new ZipArchive(await fallback.Content.ReadAsStreamAsync());
        var table = await ReadEntryAsync(workbook, "xl/worksheets/sheet1.xml");
        var list = await ReadEntryAsync(workbook, "xl/worksheets/sheet2.xml");
        Assert.Contains("图纸清单", await ReadEntryAsync(workbook, "xl/workbook.xml"));
        foreach (var material in new[] { published, unpublished, unrelated }) Assert.Contains(material.DrawingNumber, table);
        Assert.Contains("PDF 不可用", DrawingStatuses(list));
        Assert.Contains("尚未发布", DrawingStatuses(list));
        Assert.Contains("无关联图纸", DrawingStatuses(list));
    }

    [Fact]
    public async Task WearExportUsesOnlyStandardDrawingsFrozenInThePublishedBom()
    {
        using var f = await CreateFixtureAsync();
        var item = new BomItem(Guid.NewGuid(), f.Project.Id, BomKind.Standard, 1, "STD-01", "标准易损件", 1, "件", null, null, "W1", true)
            { IsWearPart = true };
        var scope = BomFileService.Scope(f.Project.Id, item.DrawingNumber);
        var pdf = Encoding.UTF8.GetBytes("标准件发布配图");
        var filename = "外形尺寸.pdf";
        await File.WriteAllBytesAsync(Path.Combine(f.Root, filename), pdf);
        var attachment = new MaterialAttachment(Guid.NewGuid(), scope, MaterialAttachmentKind.Document, filename, f.Root, filename,
            pdf.Length, Convert.ToHexString(SHA256.HashData(pdf)), "admin", DateTimeOffset.UtcNow);
        var fresh = attachment with { Id = Guid.NewGuid(), OriginalFileName = "尚未归档的新图.pdf" };
        var manual = attachment with { Id = Guid.NewGuid(), OriginalFileName = "说明书.pdf" };
        var fileStore = factory.Services.GetRequiredService<IBomFileStore>();
        Assert.True(await fileStore.SaveAsync(new BomFileCatalog(scope, 0, true, [],
            [new(attachment, "配图"), new(fresh, "配图"), new(manual, "说明书")]), 0, default));
        var package = f.Package with { Id = Guid.NewGuid(), Number = "RP-STANDARD", Scope = ReleaseScope.StandardFormal,
            NonStandardBomSnapshot = [], StandardBomSnapshot = [item with
                { Files = [BomFileReference.From(attachment, "项目上传", "配图"), BomFileReference.From(manual, "项目上传", "说明书")] }] };
        await f.Repository.CreateReleasePackageAsync(package, default);
        await f.Repository.ReplaceBomAsync(f.Project.Id, BomKind.Standard, [item], default);

        using var response = await f.Client.GetAsync(WearExportUrl(f, "Summary", true));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync());
        var drawing = Assert.Single(archive.Entries, entry => entry.FullName.EndsWith(".pdf"));
        Assert.Contains("STD-01_外形尺寸_", drawing.FullName);
        Assert.Equal("标准件发布配图", await ReadEntryAsync(archive, drawing.FullName));
    }

    [Fact]
    public async Task FrozenWorkingModelStepIsDeliveredOnlyThroughItsPublishedPackage()
    {
        using var fixture = await CreateFixtureAsync();
        var source = fixture.ModelVersion with { Status = DocumentVersionStatus.Work,
            Revision = RevisionLabel.InitialWork(), ReleasePackageId = null, Preview = null };
        Store<DocumentVersion>(fixture.Repository, "versions")[source.Id] = source;
        var package = fixture.Package with { VersionBindings = [
            new(fixture.Drawing.Id, fixture.DrawingVersion.Id, "B", fixture.DrawingVersion.Sha256, true, fixture.Drawing.FileName, false),
            new(fixture.Model.Id, source.Id, "W1", source.Sha256, false, fixture.Model.FileName, false)] };
        Store<ReleasePackage>(fixture.Repository, "packages")[package.Id] = package;
        await fixture.Repository.AttachReleasePreviewArtifactsAsync(package.Id,
            new Dictionary<Guid, DocumentPreviewArtifact> { [fixture.Model.Id] = fixture.ModelVersion.Preview! }, default);
        using var response = await fixture.Client.GetAsync(fixture.PreviewUrl(true));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal("model/step", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("正式STEP", await response.Content.ReadAsStringAsync());
        using var archiveResponse = await fixture.DownloadArchiveAsync(true);
        Assert.True(archiveResponse.IsSuccessStatusCode, await archiveResponse.Content.ReadAsStringAsync());
        using var archive = new ZipArchive(await archiveResponse.Content.ReadAsStreamAsync());
        Assert.Single(archive.Entries, entry => entry.FullName.EndsWith(".step", StringComparison.Ordinal));
        Assert.Equal(source, await fixture.Repository.FindDocumentVersionAsync(fixture.Model.Id, source.Id, default));
        Store<ReleasePackage>(fixture.Repository, "packages")[package.Id] = package;
        using var missing = await fixture.Client.GetAsync(fixture.PreviewUrl(true));
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
    }

    [Fact]
    public async Task ReusedDrawingVersionKeepsBothPublicationPdfsAndArchiveSelectionsSeparate()
    {
        using var fixture = await CreateFixtureAsync();
        var item = fixture.Package.NonStandardBomSnapshot.Single() with { Quantity = 1 };
        PdfTitleBlockSnapshot Snapshot(string quantity) => new(["quantity"], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
            { [fixture.Drawing.Id] = new(fixture.DrawingVersion.Id, fixture.DrawingVersion.Sha256, new Dictionary<string, string> { ["quantity"] = quantity }, [item.Id]) }, true);
        var first = fixture.Package with { WholeSetMultiplier = 1, NonStandardBomSnapshot = [item], PdfTitleBlockSnapshot = Snapshot("1"),
            PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [fixture.Drawing.Id] = fixture.DrawingVersion.Preview! } };
        Store<ReleasePackage>(fixture.Repository, "packages")[first.Id] = first;
        var secondArtifact = (await ReleasedVersionAsync(fixture.Drawing, Guid.NewGuid(), fixture.Root, DocumentPreviewFormat.Pdf, "增补PDF2")).Preview!;
        var second = first with { Id = Guid.NewGuid(), Number = "RP-SECOND", Scope = ReleaseScope.NonStandardSupplement,
            PublishedAt = first.PublishedAt!.Value.AddMinutes(1), NonStandardBomSnapshot = [item with { Quantity = 3 }],
            VersionBindings = [new(fixture.Drawing.Id, fixture.DrawingVersion.Id, "B", fixture.DrawingVersion.Sha256, true, "复用.SLDDRW", false)],
            PdfTitleBlockSnapshot = Snapshot("2"), PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [fixture.Drawing.Id] = secondArtifact } };
        await fixture.Repository.CreateReleasePackageAsync(second, default);
        var list = (await fixture.Client.GetFromJsonAsync<ProductionDrawingItem[]>($"/api/production-drawings?includeHistory=true&projectId={fixture.Project.Id}"))!;
        Assert.Equal(2, list.Length);
        var table = (await fixture.Client.GetFromJsonAsync<System.Text.Json.JsonElement[]>(
            $"/api/production-drawings?includeHistory=true&projectId={fixture.Project.Id}&compact=true"))!;
        Assert.Equal(list.Select(row => (row.ReleasePackageId, row.VersionId, row.IsCurrent)),
            table.Select(row => (row.GetProperty("releasePackageId").GetGuid(), row.GetProperty("versionId").GetGuid(),
                row.GetProperty("isCurrent").GetBoolean())));
        Assert.Single(list, drawing => drawing.ReleasePackageId == first.Id && !drawing.IsCurrent);
        Assert.Single(list, drawing => drawing.ReleasePackageId == second.Id && drawing.IsCurrent);
        using var unconfirmed = await fixture.Client.GetAsync(fixture.PreviewUrl(false) + $"?releasePackageId={first.Id}");
        Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);
        Assert.Contains("历史版本", await unconfirmed.Content.ReadAsStringAsync());
        using var original = await fixture.Client.GetAsync(fixture.PreviewUrl(false) + $"?releasePackageId={first.Id}&historyConfirmed=true");
        using var increment = await fixture.Client.GetAsync(fixture.PreviewUrl(false) + $"?releasePackageId={second.Id}");
        Assert.Equal("正式PDF", await original.Content.ReadAsStringAsync());
        Assert.Equal("增补PDF2", await increment.Content.ReadAsStringAsync());
        using var archiveResponse = await fixture.Client.PostAsJsonAsync($"/api/projects/{fixture.Project.Id}/production-drawings/archive", new {
            versionIds = new[] { fixture.DrawingVersion.Id }, format = "Pdf", items = new[] {
                new { releasePackageId = first.Id, documentId = fixture.Drawing.Id, versionId = fixture.DrawingVersion.Id, historyConfirmed = true },
                new { releasePackageId = second.Id, documentId = fixture.Drawing.Id, versionId = fixture.DrawingVersion.Id, historyConfirmed = false } } });
        Assert.True(archiveResponse.IsSuccessStatusCode, await archiveResponse.Content.ReadAsStringAsync());
        using var archive = new ZipArchive(await archiveResponse.Content.ReadAsStreamAsync());
        Assert.Equal(2, archive.Entries.Count(entry => entry.FullName.EndsWith(".pdf", StringComparison.Ordinal)));
        Assert.Contains(archive.Entries, entry => entry.FullName == $"历史版-{first.Number}/历史版-{first.Number}-BOM.xlsx");
        Assert.Contains(archive.Entries, entry => entry.FullName == $"{second.Number}/{second.Number}-BOM.xlsx");
        using var oldReader = new StreamReader(archive.Entries.Single(entry => entry.FullName.StartsWith("历史版-" + first.Number + "/", StringComparison.Ordinal) && entry.FullName.EndsWith(".pdf", StringComparison.Ordinal)).Open());
        using var newReader = new StreamReader(archive.Entries.Single(entry => entry.FullName.StartsWith(second.Number + "/", StringComparison.Ordinal) && entry.FullName.EndsWith(".pdf", StringComparison.Ordinal)).Open());
        Assert.Equal("正式PDF", await oldReader.ReadToEndAsync());
        Assert.Equal("增补PDF2", await newReader.ReadToEndAsync());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidPublishedPdfAndStepCanBeReadAndArchived(bool step)
    {
        using var fixture = await CreateFixtureAsync();
        using var response = await fixture.Client.GetAsync(fixture.PreviewUrl(step));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(step ? "model/step" : "application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(step ? "正式STEP" : "正式PDF", await response.Content.ReadAsStringAsync());

        using var download = await fixture.DownloadArchiveAsync(step);
        Assert.True(download.IsSuccessStatusCode, await download.Content.ReadAsStringAsync());
        await using var bytes = await download.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(bytes);
        Assert.Contains(archive.Entries, item => item.FullName.EndsWith("-BOM.xlsx", StringComparison.Ordinal));
        var preview = Assert.Single(archive.Entries, item => item.FullName.EndsWith(step ? ".step" : ".pdf", StringComparison.Ordinal));
        using var reader = new StreamReader(preview.Open());
        Assert.Equal(step ? "正式STEP" : "正式PDF", await reader.ReadToEndAsync());
        using var workbookBytes = new MemoryStream();
        await Assert.Single(archive.Entries, item => item.FullName.EndsWith("-BOM.xlsx", StringComparison.Ordinal)).Open().CopyToAsync(workbookBytes);
        workbookBytes.Position = 0;
        using var workbook = new ZipArchive(workbookBytes);
        var sheet = System.Xml.Linq.XDocument.Load(workbook.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var rows = sheet.Descendants(ns + "row").ToArray();
        var header = rows.Single(row => row.Elements(ns + "c").Any(cell => cell.Value == "BOM总量"));
        var data = rows.SkipWhile(row => row != header).Skip(1).First();
        foreach (var expected in new[] { ("BOM总量", "6"), ("前期已发布", "0"), ("本次新增下发", "6"), ("单套数量", "2"), ("整套数量", "3") })
        {
            var column = new string(header.Elements(ns + "c").Single(cell => cell.Value == expected.Item1).Attribute("r")!.Value.TakeWhile(char.IsLetter).ToArray());
            Assert.Equal(expected.Item2, data.Elements(ns + "c").Single(cell => new string(cell.Attribute("r")!.Value.TakeWhile(char.IsLetter).ToArray()) == column).Value);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObsoleteDrawingBlocksCachedProductionSelectionButPreservesEngineeringHistory(bool step)
    {
        using var fixture = await CreateFixtureAsync();
        var list = await fixture.Client.GetFromJsonAsync<ProductionDrawingItem[]>(
            $"/api/production-drawings?includeHistory=true&projectId={fixture.Project.Id}");
        Assert.Single(list!);
        (await fixture.Client.GetAsync(fixture.PreviewUrl(step))).EnsureSuccessStatusCode();

        await fixture.Repository.ObsoleteDocumentAsync(fixture.Drawing.Id, "admin", default);

        using var response = await fixture.Client.GetAsync(fixture.PreviewUrl(step));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("已作废", await response.Content.ReadAsStringAsync());
        using var archive = await fixture.DownloadArchiveAsync(step);
        Assert.Equal(HttpStatusCode.BadRequest, archive.StatusCode);
        Assert.Contains("已作废", await archive.Content.ReadAsStringAsync());
        var after = await fixture.Client.GetFromJsonAsync<ProductionDrawingItem[]>(
            $"/api/production-drawings?includeHistory=true&projectId={fixture.Project.Id}");
        Assert.Empty(after!);
        using var engineering = await fixture.Client.GetAsync(
            $"/api/documents/{fixture.Drawing.Id}/versions/{fixture.DrawingVersion.Id}/preview");
        Assert.Equal(HttpStatusCode.OK, engineering.StatusCode);
        Assert.Equal("正式PDF", await engineering.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ObsoleteModelBlocksStepAndStepArchiveWhileDrawingPdfRemainsAvailable()
    {
        using var fixture = await CreateFixtureAsync();
        await fixture.Repository.ObsoleteDocumentAsync(fixture.Model.Id, "admin", default);

        using var step = await fixture.Client.GetAsync(fixture.PreviewUrl(true));
        Assert.Equal(HttpStatusCode.Conflict, step.StatusCode);
        Assert.Contains("已作废", await step.Content.ReadAsStringAsync());
        using var archive = await fixture.DownloadArchiveAsync(true);
        Assert.Equal(HttpStatusCode.BadRequest, archive.StatusCode);
        using var pdf = await fixture.Client.GetAsync(fixture.PreviewUrl(false));
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
    }

    [Fact]
    public async Task ModelFromAnotherReleasePackageCannotBeSubstitutedIntoDrawingDownload()
    {
        using var fixture = await CreateFixtureAsync();
        var otherPackage = fixture.Package with { Id = Guid.NewGuid(), Number = "OTHER-PACKAGE" };
        await fixture.Repository.CreateReleasePackageAsync(otherPackage, default);
        var otherVersion = fixture.ModelVersion with { Id = Guid.NewGuid(), ReleasePackageId = otherPackage.Id };
        Store<DocumentVersion>(fixture.Repository, "versions")[otherVersion.Id] = otherVersion;

        using var response = await fixture.Client.GetAsync(fixture.PreviewUrl(false)
            + $"?modelDocumentId={fixture.Model.Id}&modelVersionId={otherVersion.Id}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("同一发布包", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ViewPermissionAloneCannotDownloadProductionFiles()
    {
        using var fixture = await CreateFixtureAsync();
        await ApiTestAuthorization.GrantRoleAsync(fixture.Repository, nameof(UserRole.Engineer), ProductionCenterPermissions.DrawingView);
        Authorize(fixture.Client, "engineer", nameof(UserRole.Engineer));
        var drawings = await fixture.Client.GetFromJsonAsync<ProductionDrawingItem[]>(
            $"/api/production-drawings?includeHistory=false&projectId={fixture.Project.Id}");
        Assert.Equal(fixture.DrawingVersion.Id, Assert.Single(drawings!).VersionId);
        Assert.Equal(HttpStatusCode.Forbidden, (await fixture.Client.GetAsync(fixture.PreviewUrl(false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await fixture.Client.GetAsync(fixture.PreviewUrl(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await fixture.DownloadArchiveAsync(false)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await fixture.DownloadArchiveAsync(true)).StatusCode);

        await ApiTestAuthorization.GrantRoleAsync(fixture.Repository, nameof(UserRole.Engineer), ProductionCenterPermissions.DrawingDownload);
        var folders = await fixture.Repository.ListProjectFoldersAsync(fixture.Project.Id, "admin", UserRole.Administrator, default);
        var folder = folders.Single(item => item.Id == fixture.Drawing.FolderId);
        await fixture.Repository.SetProjectFolderPermissionsAsync(fixture.Project.Id, folder.Id,
            [new(FolderPrincipalType.Role, nameof(UserRole.Engineer), FolderAccess.View)], "admin", UserRole.Administrator, default);
        Authorize(fixture.Client, "engineer", "Engineer");

        using var response = await fixture.Client.GetAsync(fixture.PreviewUrl(false));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var archive = await fixture.DownloadArchiveAsync(false);
        Assert.Equal(HttpStatusCode.Forbidden, archive.StatusCode);
        var wearItem = fixture.Package.NonStandardBomSnapshot.Single() with { IsWearPart = true };
        await fixture.Repository.ReplaceBomAsync(fixture.Project.Id, BomKind.NonStandard, [wearItem], default);
        await ApiTestAuthorization.GrantRoleAsync(fixture.Repository, nameof(UserRole.Engineer), ProjectCenterPermissions.Export, "bom.mechanical.row.export");
        using var export = await fixture.Client.GetAsync(WearExportUrl(fixture, "Summary", true));
        export.EnsureSuccessStatusCode();
        using var allowedWorkbook = new ZipArchive(await export.Content.ReadAsStreamAsync());
        var manifest = await ReadEntryAsync(allowedWorkbook, "xl/worksheets/sheet2.xml");
        Assert.Contains("无图纸下载权限", DrawingStatuses(manifest));
        Assert.DoesNotContain(fixture.Drawing.DrawingNumber, manifest);
        using var engineering = await fixture.Client.GetAsync(
            $"/api/documents/{fixture.Drawing.Id}/versions/{fixture.DrawingVersion.Id}/preview");
        Assert.Equal(HttpStatusCode.OK, engineering.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObsoleteDuringArchiveCreationDiscardsThePreparedZip(bool step)
    {
        using var fixture = await CreateFixtureAsync();
        using var scope = factory.Services.CreateScope();
        var storage = DispatchProxy.Create<IFileStorage, RevokeOnReadStorage>();
        var hook = (RevokeOnReadStorage)storage;
        hook.Inner = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        hook.Revoke = () => fixture.Repository.ObsoleteDocumentAsync(
            step ? fixture.Model.Id : fixture.Drawing.Id, "admin", default).GetAwaiter().GetResult();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPdmRepository>();
            services.AddSingleton<IPdmRepository>(fixture.Repository);
            services.RemoveAll<IFileStorage>();
            services.AddSingleton(storage);
        }));
        using var client = app.CreateClient();
        Authorize(client, "admin", "Administrator");

        using var response = await client.PostAsJsonAsync($"/api/projects/{fixture.Project.Id}/production-drawings/archive",
            new { versionIds = new[] { fixture.DrawingVersion.Id }, format = step ? "Step" : "Pdf" });

        Assert.True(hook.Triggered);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("已作废", await response.Content.ReadAsStringAsync());
        Assert.NotEqual("application/zip", response.Content.Headers.ContentType!.MediaType);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseListPreviewReadsOnlyTheSelectedPackageAndRequiresDeliveredFile(bool step)
    {
        using var fixture = await CreateFixtureAsync();
        Store<ReleasePackage>(fixture.Repository, "packages")[fixture.Package.Id] = fixture.Package with {
            LocksDocuments = true,
            VersionBindings = [new(fixture.Drawing.Id, fixture.DrawingVersion.Id, "B", fixture.DrawingVersion.Sha256, true, fixture.Drawing.FileName, false),
                new(fixture.Model.Id, fixture.ModelVersion.Id, "B", fixture.ModelVersion.Sha256, true, fixture.Model.FileName, false)]
        };
        var version = step ? fixture.ModelVersion : fixture.DrawingVersion;
        var document = step ? fixture.Model : fixture.Drawing;
        var delivered = ReleaseDeliveryFiles.PreviewPath(fixture.Root, version.Preview!);
        Directory.CreateDirectory(Path.GetDirectoryName(delivered)!);
        File.Copy(Path.Combine(fixture.Root, version.Preview!.StorageRelativePath), delivered);
        var newer = await ReleasedVersionAsync(document, Guid.NewGuid(), fixture.Root, version.Preview.Format, "其他发布包的文件");
        Store<DocumentVersion>(fixture.Repository, "versions")[newer.Id] = newer;
        var url = $"/api/projects/{fixture.Project.Id}/release-preview-items/{fixture.Package.Id}/{document.Id}/file";
        using var response = await fixture.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(step ? "model/step" : "application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(step ? "正式STEP" : "正式PDF", await response.Content.ReadAsStringAsync());
        using var wrongPackage = await fixture.Client.GetAsync(url.Replace(fixture.Package.Id.ToString(), Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.NotFound, wrongPackage.StatusCode);
        File.Delete(delivered);
        using var missing = await fixture.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        using var forbidden = await fixture.Client.GetAsync(url.Replace(fixture.Project.Id.ToString(), Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        fixture.Client.DefaultRequestHeaders.Authorization = null;
        using var unauthenticated = await fixture.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    private async Task<Fixture> CreateFixtureAsync()
    {
        var client = factory.CreateClient();
        Authorize(client, "admin", "Administrator");
        var repository = (InMemoryPdmRepository)factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        foreach (var (username, role) in new[] { ("admin", UserRole.Administrator), ("engineer", UserRole.Engineer) })
            if (await repository.FindUserAsync(username, default) is null)
                await repository.CreateUserAsync(new(Guid.NewGuid(), username, username == "admin" ? "测试管理员" : "测试工程师", "unused", role, true, CompanyId: company), default);
        var root = Path.Combine(Path.GetTempPath(), "pdm-production-access-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Project project;
        TenantContext.Set(new(Guid.NewGuid(), company, company, "admin", "Administrator", false, new HashSet<string>()));
        try { project = await ApiTestAuthorization.CreateProjectAsync(repository, new("PROD-ACCESS-" + Guid.NewGuid().ToString("N"),
            "生产取用验收", "admin", root, root), "admin", default); }
        finally { TenantContext.Clear(); }
        var model = await repository.RegisterDocumentAsync(new(project.Id, "PART", "模型", "PART.SLDPRT", DocumentKind.Part), "admin", default);
        var drawing = await repository.RegisterDocumentAsync(new(project.Id, "DRAWING", "图纸", "DRAWING.SLDDRW",
            DocumentKind.Drawing, RelatedModelDocumentId: model.Id), "admin", default);
        var package = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-ACCESS", ReleasePackageState.Published,
            null, "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, root)
        {
            Scope = ReleaseScope.NonStandardWithDrawing, PreviewState = ReleasePreviewState.Succeeded, WholeSetMultiplier = 3,
            NonStandardBomSnapshot = [new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1,
                model.DrawingNumber, model.Name, 2, "件", null, null, "B", true) { SourceDocumentId = model.Id }]
        };
        await repository.CreateReleasePackageAsync(package, default);
        var drawingVersion = await ReleasedVersionAsync(drawing, package.Id, root, DocumentPreviewFormat.Pdf, "正式PDF");
        var modelVersion = await ReleasedVersionAsync(model, package.Id, root, DocumentPreviewFormat.Step, "正式STEP");
        drawingVersion = drawingVersion with
        {
            ReferenceSnapshot = drawingVersion.ReferenceSnapshot with { Children = [modelVersion.ReferenceSnapshot] }
        };
        var versions = Store<DocumentVersion>(repository, "versions");
        versions[drawingVersion.Id] = drawingVersion;
        versions[modelVersion.Id] = modelVersion;
        return new(repository, client, project, drawing, model, drawingVersion, modelVersion, package, root);
    }

    private static async Task<DocumentVersion> ReleasedVersionAsync(
        PdmDocument document, Guid packageId, string root, DocumentPreviewFormat format, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var relative = Path.Combine(".release-previews", packageId.ToString("N"),
            document.Id.ToString("N") + (format == DocumentPreviewFormat.Pdf ? ".pdf" : ".step"));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, relative))!);
        await File.WriteAllBytesAsync(Path.Combine(root, relative), bytes);
        return new(Guid.NewGuid(), document.Id, RevisionLabel.Released('B'), DocumentVersionStatus.Released,
            document.FileName, 12, hash, "admin", DateTimeOffset.UtcNow, "正式发布", new Dictionary<string, string?>(),
            new(Guid.NewGuid(), document.Id, document.FileName, document.FileName, document.Name, document.Kind,
                "默认", 1, ReferenceNodeStatus.Normal, RevisionLabel.Released('B'), null, []),
            [], [], null, null, null, packageId, new(format, relative, bytes.Length, hash, hash));
    }

    private static ConcurrentDictionary<Guid, T> Store<T>(InMemoryPdmRepository repository, string field)
        => (ConcurrentDictionary<Guid, T>)typeof(InMemoryPdmRepository)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;

    private static string WearExportUrl(Fixture fixture, string mode, bool includeDrawings) =>
        $"/api/projects/{fixture.Project.Id}/boms/wear-parts/export?mode={mode}&includeDrawings={includeDrawings.ToString().ToLowerInvariant()}";

    private static async Task<string> ReadEntryAsync(ZipArchive archive, string path)
    {
        using var reader = new StreamReader(archive.GetEntry(path)!.Open());
        return await reader.ReadToEndAsync();
    }

    private static string[] DrawingStatuses(string sheet)
    {
        var xml = XDocument.Parse(sheet);
        var ns = xml.Root!.Name.Namespace;
        return xml.Descendants(ns + "row").Where(row => (int?)row.Attribute("r") > 7).Elements(ns + "c")
            .Where(cell => cell.Attribute("r")?.Value.StartsWith('F') == true)
            .Select(cell => cell.Value).ToArray();
    }

    private static void Authorize(HttpClient client, string username, string role)
    {
        var jwt = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
    }

    private sealed record Fixture(InMemoryPdmRepository Repository, HttpClient Client, Project Project, PdmDocument Drawing,
        PdmDocument Model, DocumentVersion DrawingVersion, DocumentVersion ModelVersion, ReleasePackage Package, string Root) : IDisposable
    {
        public string PreviewUrl(bool step) => $"/api/production-drawings/{Drawing.Id}/versions/{DrawingVersion.Id}/preview"
            + (step ? $"?modelDocumentId={Model.Id}&modelVersionId={ModelVersion.Id}" : "");

        public Task<HttpResponseMessage> DownloadArchiveAsync(bool step) => Client.PostAsJsonAsync(
            $"/api/projects/{Project.Id}/production-drawings/archive", new { versionIds = new[] { DrawingVersion.Id }, format = step ? "Step" : "Pdf" });

        public void Dispose()
        {
            Client.Dispose();
            Directory.Delete(Root, true);
        }
    }

    public class RevokeOnReadStorage : DispatchProxy
    {
        public IFileStorage Inner { get; set; } = null!;
        public Action Revoke { get; set; } = null!;
        public bool Triggered { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IFileStorage.OpenReadAsync) && !Triggered)
            {
                Triggered = true;
                Revoke();
            }
            return targetMethod.Invoke(Inner, args);
        }
    }
}
