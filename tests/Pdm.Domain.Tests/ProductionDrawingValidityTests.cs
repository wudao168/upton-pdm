using System.Collections.Concurrent;
using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProductionDrawingValidityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaterialCopy_LinkedRevisionKeepsPhysicalVersionButSeparatesPdfsHistoryAndScans(bool withSource)
    {
        var f = await CreateFixtureAsync();
        var main = f.Package.NonStandardBomSnapshot.Single() with { Specification = "MODEL", Material = "钢" };
        var id = Guid.NewGuid();
        var copy = main with
        {
            Id = id, ReleaseTrackingId = id, DrawingNumber = "COPY-2", Quantity = 5, Material = "40Cr", Sequence = 2,
            Source = "MaterialCopy", SourceInstancePath = $"material-copy/{id:N}", CopiedFromBomItemId = main.Id,
            CopiedFromReleasePackageId = Guid.NewGuid()
        };
        var key = MaterialCopyDelivery.VariantId(f.Drawing.Id, id);
        var version = f.DrawingVersion;
        var source = version;
        var versions = Store<DocumentVersion>(f.Repository, "versions");
        if (withSource)
        {
            source = version with { Id = Guid.NewGuid(), Status = DocumentVersionStatus.Work, ReleasePackageId = null, Preview = null };
            versions[source.Id] = source;
            versions[version.Id] = version = version with { SourceVersionId = source.Id };
        }
        var variantPdf = version.Preview! with { StorageRelativePath = "COPY-2.pdf", Sha256 = new string('B', 64) };
        var package = f.Package with
        {
            NonStandardBomSnapshot = [main, copy], SelectedBomItemIds = [main.Id, id],
            VersionBindings = [new(f.Drawing.Id, source.Id, "B", source.Sha256, true, f.Drawing.FileName, withSource,
                DrawingModelDocumentId: f.Model.Id)],
            PdfTitleBlockSnapshot = new([], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
            {
                [f.Drawing.Id] = new(source.Id, source.Sha256, new Dictionary<string, string> { ["materialCode"] = main.DrawingNumber },
                    [main.Id]) { LinkedOriginal = true },
                [key] = new(source.Id, source.Sha256, new Dictionary<string, string> { ["materialCode"] = copy.DrawingNumber },
                    [copy.Id]) { DrawingDocumentId = f.Drawing.Id, StrictMaterialCopy = true }
            }, true),
            PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [f.Drawing.Id] = version.Preview!, [key] = variantPdf }
        };
        var packages = Store<ReleasePackage>(f.Repository, "packages");
        packages[package.Id] = package;
        var current = await f.Service.ListAsync("admin", UserRole.Administrator, false, f.Drawing.ProjectId, default);
        Assert.Equal(2, current.Count);
        var original = current.Single(row => row.MatchesDelivery(package.Id, null));
        var variant = current.Single(row => row.MatchesDelivery(package.Id, key));
        Assert.Equal(original.VersionId, variant.VersionId);
        Assert.Equal(original.DocumentId, variant.DocumentId);
        Assert.Equal(main.Id, Assert.Single(original.BomItems).Id);
        Assert.Equal(id, Assert.Single(variant.BomItems).Id);
        Assert.Equal(version.Preview, ProductionDrawingService.DeliveryVersion(package, original, version).Preview);
        Assert.Equal(variantPdf, ProductionDrawingService.DeliveryVersion(package, variant, version).Preview);
        Assert.Throws<PdmConflictException>(() => ProductionDrawingService.DeliveryVersion(package, variant with { DeliveryId = f.Drawing.Id }, version));
        Assert.Equal(PdfReleaseIdentity.Display("MODEL", "B", package.Id), original.QrContent);
        Assert.Equal(PdfReleaseIdentity.Display("MODEL", "B", package.Id, key), variant.QrContent);
        var tracking = new ProductionTrackingService(f.Repository, new InMemoryProductionTrackingStore(DateTimeOffset.MinValue),
            TimeProvider.System, f.Service);
        var first = Assert.Single(await tracking.ResolveScanAsync(original.QrContent, "admin", UserRole.Administrator, default));
        var second = Assert.Single(await tracking.ResolveScanAsync(variant.QrContent, "admin", UserRole.Administrator, default));
        Assert.NotEqual(first.LineId, second.LineId);
        Assert.Equal(2, first.RequiredQuantity);
        Assert.Equal(5, second.RequiredQuantity);
        Assert.Empty(await tracking.ResolveScanAsync(original.QrContent + "|" + Guid.NewGuid().ToString("N"), "admin", UserRole.Administrator, default));
        Assert.Empty(await tracking.ResolveScanAsync(original.QrContent + "|" + f.Drawing.Id.ToString("N"), "admin", UserRole.Administrator, default));
        var former = package with { Id = Guid.NewGuid(), Number = "RP-A", PublishedAt = package.PublishedAt!.Value.AddDays(-1) };
        var oldVersion = version with { Id = Guid.NewGuid(), Revision = RevisionLabel.Released('A'), ReleasePackageId = former.Id };
        versions[oldVersion.Id] = oldVersion;
        packages[former.Id] = former;
        var history = await f.Service.ListIndexAsync("admin", UserRole.Administrator, true, default);
        Assert.Equal(4, history.Count);
        Assert.All(history, row => Assert.Equal(row.Revision == "B", row.IsCurrent));
        var superseded = history.First(row => !row.IsCurrent);
        ProductionDrawingService.RequireHistoryAcknowledgement(original, false);
        Assert.Throws<PdmConflictException>(() => ProductionDrawingService.RequireHistoryAcknowledgement(superseded, false));
        ProductionDrawingService.RequireHistoryAcknowledgement(superseded, true);
        await Assert.ThrowsAsync<PdmConflictException>(() => f.Service.RecheckDeliveryAsync(
            [superseded with { IsCurrent = true }], "admin", UserRole.Administrator, f.Drawing.ProjectId, default));
        packages[package.Id] = package with { PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [f.Drawing.Id] = version.Preview! } };
        var missing = await f.Service.ListAsync("admin", UserRole.Administrator, false, f.Drawing.ProjectId, default);
        Assert.True(missing.Single(row => row.DeliveryId == f.Drawing.Id).PdfReady);
        Assert.False(missing.Single(row => row.DeliveryId == key).PdfReady);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaterialCopy_PreservesOriginalAndSeparatesIssuedQuantityPdfAndScanByPackage(bool moreCopies)
    {
        var f = await CreateFixtureAsync();
        var original = f.Package.NonStandardBomSnapshot.Single() with { Specification = "MODEL-A", Material = "钢" };
        Store<ReleasePackage>(f.Repository, "packages")[f.Package.Id] = f.Package with { NonStandardBomSnapshot = [original] };
        var id = Guid.NewGuid();
        var copy = original with
        {
            Id = id, ReleaseTrackingId = id, DrawingNumber = "COPY-1", Quantity = 4, HeatTreatment = "淬火",
            Source = "MaterialCopy", SourceInstancePath = $"material-copy/{id:N}",
            CopiedFromBomItemId = original.Id, CopiedFromReleasePackageId = f.Package.Id
        };
        var pdf = f.DrawingVersion.Preview! with { StorageRelativePath = "independent.pdf" };
        var version = f.DrawingVersion;
        var secondId = Guid.NewGuid();
        var second = copy with { Id = secondId, ReleaseTrackingId = secondId, DrawingNumber = "COPY-2", Quantity = 8,
            SourceInstancePath = $"material-copy/{secondId:N}", HeatTreatment = "调质", Specification = "MODEL-B" };
        var key = MaterialCopyDelivery.VariantId(f.Drawing.Id, secondId);
        var secondPdf = pdf with { StorageRelativePath = "another.pdf", Sha256 = new string('C', 64) };
        var package = f.Package with
        {
            Id = Guid.NewGuid(), Number = "RP-COPY", Scope = ReleaseScope.NonStandardSupplement,
            PublishedAt = f.Package.PublishedAt!.Value.AddMinutes(1), SelectedBomItemIds = [id],
            VersionBindings = [new(f.Drawing.Id, version.Id, "B", version.Sha256, true, f.Drawing.FileName, false,
                DrawingModelDocumentId: f.Model.Id)],
            NonStandardBomSnapshot = [original, copy],
            PdfTitleBlockSnapshot = new([], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
            {
                [f.Drawing.Id] = new(version.Id, version.Sha256, new Dictionary<string, string>
                {
                    ["materialCode"] = copy.DrawingNumber, ["material"] = "钢", ["heatTreatment"] = "淬火",
                    ["surfaceTreatment"] = "无", ["quantity"] = "4"
                }, [id]) { StrictMaterialCopy = true }
            }, true),
            PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [f.Drawing.Id] = pdf }
        };
        if (moreCopies)
        {
            var snapshot = package.PdfTitleBlockSnapshot!;
            package = package with
            {
                NonStandardBomSnapshot = [original, copy, second], SelectedBomItemIds = [secondId, id],
                PdfTitleBlockSnapshot = snapshot with { Drawings = new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>(snapshot.Drawings)
                {
                    [key] = new(version.Id, version.Sha256, new Dictionary<string, string>
                        { ["materialCode"] = second.DrawingNumber, ["quantity"] = "8", ["heatTreatment"] = "调质" },
                        [secondId]) { DrawingDocumentId = f.Drawing.Id, StrictMaterialCopy = true }
                }},
                PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [f.Drawing.Id] = pdf, [key] = secondPdf }
            };
        }
        Store<ReleasePackage>(f.Repository, "packages")[package.Id] = package;
        var current = await f.Service.ListAsync("admin", UserRole.Administrator, false, f.Drawing.ProjectId, default);
        Assert.Equal(moreCopies ? 3 : 2, current.Count);
        var parent = current.Single(row => row.ReleasePackageId == f.Package.Id);
        var variant = current.Single(row => row.MatchesDelivery(package.Id, null));
        Assert.Null(parent.MaterialCopyBomItemId);
        Assert.Equal(copy.Id, variant.MaterialCopyBomItemId);
        Assert.Equal(copy.DrawingNumber, variant.DrawingNumber);
        Assert.Equal(2, Assert.Single(parent.BomQuantities).NetIssueQuantity);
        Assert.Equal(4, Assert.Single(variant.BomQuantities).NetIssueQuantity);
        Assert.Equal("淬火", Assert.Single(variant.BomItems).HeatTreatment);
        Assert.True(variant.PdfReady);
        Assert.Equal(pdf, PdfTitleBlockSnapshotBuilder.DeliveryVersion(package, version).Preview);
        Assert.Equal(version.Preview, (await f.Repository.FindDocumentVersionAsync(f.Drawing.Id, version.Id, default))!.Preview);
        var tracking = new ProductionTrackingService(f.Repository, new InMemoryProductionTrackingStore(DateTimeOffset.MinValue),
            TimeProvider.System, f.Service);
        var scan = Assert.Single(await tracking.ResolveScanAsync(variant.QrContent, "admin", UserRole.Administrator, default));
        Assert.Equal(package.Id, scan.ReleasePackageId);
        Assert.Equal(4, scan.RequiredQuantity);
        if (moreCopies)
        {
            var other = current.Single(row => row.MatchesDelivery(package.Id, key));
            Assert.Equal(second.Id, Assert.Single(other.BomItems).Id);
            Assert.Equal(8, Assert.Single(other.BomQuantities).NetIssueQuantity);
            Assert.Equal(secondPdf, ProductionDrawingService.DeliveryVersion(package, other, version).Preview);
            Assert.Equal(pdf, ProductionDrawingService.DeliveryVersion(package, variant, version).Preview);
            Assert.Equal(PdfReleaseIdentity.Display("MODEL-B", "B", package.Id, key), other.QrContent);
            var secondScan = Assert.Single(await tracking.ResolveScanAsync(other.QrContent, "admin", UserRole.Administrator, default));
            Assert.NotEqual(scan.LineId, secondScan.LineId);
            Assert.Equal(8, secondScan.RequiredQuantity);
            var mismatched = PdfReleaseIdentity.Display("MODEL-A", "B", package.Id, key);
            Assert.Empty(await tracking.ResolveScanAsync(mismatched, "admin", UserRole.Administrator, default));
        }
        Store<ReleasePackage>(f.Repository, "packages")[package.Id] = package with { PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact>() };
        var after = await f.Service.ListAsync("admin", UserRole.Administrator, false, f.Drawing.ProjectId, default);
        Assert.All(after.Where(row => row.ReleasePackageId == package.Id), row => Assert.False(row.PdfReady));
        Assert.True(after.Single(row => row.ReleasePackageId == f.Package.Id).PdfReady);
    }

    [Theory]
    [InlineData(DocumentKind.Part)]
    [InlineData(DocumentKind.Assembly)]
    public async Task FrozenReferenceModelDeliversPackageStepWithoutPromotingOrChangingTheSource(DocumentKind kind)
    {
        var f = await CreateFixtureAsync();
        Store<PdmDocument>(f.Repository, "documents")[f.Model.Id] = f.Model with { Kind = kind };
        var source = f.ModelVersion with { Status = DocumentVersionStatus.Work, Revision = RevisionLabel.InitialWork(), ReleasePackageId = null, Preview = null };
        Store<DocumentVersion>(f.Repository, "versions")[source.Id] = source;
        var package = f.Package with { VersionBindings = [
            new(f.Drawing.Id, f.DrawingVersion.Id, "B", f.DrawingVersion.Sha256, true, f.Drawing.FileName, false),
            new(f.Model.Id, source.Id, "W1", source.Sha256, false, f.Model.FileName, false)] };
        Store<ReleasePackage>(f.Repository, "packages")[package.Id] = package;
        var sources = await f.Repository.ListReleasePreviewSourcesAsync(package.Id, default);
        Assert.Contains(sources, s => s.DocumentId == f.Model.Id && s.SourceVersionId == source.Id);
        var pending = Assert.Single(await f.Service.ListAsync("admin", UserRole.Administrator, false, f.Model.ProjectId, default));
        Assert.False(Assert.Single(pending.ModelFiles).StepReady);
        var step = f.ModelVersion.Preview!;
        await f.Repository.AttachReleasePreviewArtifactsAsync(package.Id, new Dictionary<Guid, DocumentPreviewArtifact> { [f.Model.Id] = step }, default);
        var ready = Assert.Single(await f.Service.ListAsync("admin", UserRole.Administrator, false, f.Model.ProjectId, default));
        var model = Assert.Single(ready.ModelFiles);
        Assert.True(model.StepReady);
        Assert.Equal(source.Id, model.VersionId);
        var delivered = await f.Service.EnsureProductionModelAllowedAsync(package.Id, model.DocumentId, model.VersionId!.Value, default);
        Assert.Equal(step, delivered.Preview);
        Assert.Equal(source, await f.Repository.FindDocumentVersionAsync(f.Model.Id, source.Id, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => f.Service.EnsureProductionUseAllowedAsync(f.Model.Id, source.Id, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => f.Repository.AttachReleasePreviewArtifactsAsync(package.Id,
            new Dictionary<Guid, DocumentPreviewArtifact> { [f.Model.Id] = step with { SourceSha256 = new string('F', 64) } }, default));
        await f.Repository.ObsoleteDocumentAsync(f.Model.Id, "admin", default);
        await Assert.ThrowsAsync<PdmConflictException>(() => f.Service.EnsureProductionModelAllowedAsync(package.Id, f.Model.Id, source.Id, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrawingQrUsesPdfRuleAndFrozenModelWithoutRequiringPdf(bool pdfReady)
    {
        var fixture = await CreateFixtureAsync();
        Store<ReleasePackage>(fixture.Repository, "packages")[fixture.Package.Id] = fixture.Package with
        { NonStandardBomSnapshot = fixture.Package.NonStandardBomSnapshot!.Select(item => item with { Specification = "PLM-FROZEN-MODEL" }).ToArray() };
        Store<DocumentVersion>(fixture.Repository, "versions")[fixture.DrawingVersion.Id] = fixture.DrawingVersion with
        { Preview = pdfReady ? fixture.DrawingVersion.Preview : null, PropertySnapshot = new Dictionary<string, string?> { ["型号"] = "OLD-CAD-MODEL" } };

        var drawing = Assert.Single(await fixture.Service.ListAsync("admin", UserRole.Administrator, true, fixture.Drawing.ProjectId, default));

        Assert.Equal(PdfReleaseIdentity.Display("PLM-FROZEN-MODEL", "B", fixture.Package.Id), drawing.QrContent);
        Assert.Equal(pdfReady, drawing.PdfReady);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObsoleteDrawingDisappearsFromProductionWithoutFallingBackToOlderRevision(bool includeHistory)
    {
        var fixture = await CreateFixtureAsync();
        var oldVersion = fixture.DrawingVersion with { Id = Guid.NewGuid(), Revision = RevisionLabel.Released('A') };
        Store<DocumentVersion>(fixture.Repository, "versions")[oldVersion.Id] = oldVersion;
        Assert.Single(await fixture.Service.ListAsync("admin", UserRole.Administrator, false, fixture.Drawing.ProjectId, default));

        await fixture.Repository.ObsoleteDocumentAsync(fixture.Drawing.Id, "admin", default);

        Assert.Empty(await fixture.Service.ListAsync("admin", UserRole.Administrator, includeHistory, fixture.Drawing.ProjectId, default));
        Assert.Empty(await fixture.Service.ListIndexAsync("admin", UserRole.Administrator, includeHistory, default));
        Assert.NotNull(await fixture.Repository.FindDocumentVersionAsync(fixture.Drawing.Id, oldVersion.Id, default));
        var error = await Assert.ThrowsAsync<PdmConflictException>(() => fixture.Service.EnsureProductionUseAllowedAsync(
            fixture.Drawing.Id, oldVersion.Id, default));
        Assert.Contains("已作废", error.Message);
    }

    [Fact]
    public async Task ProductionUseRechecksObsoleteStateAfterTheListWasLoaded()
    {
        var fixture = await CreateFixtureAsync();
        var cached = Assert.Single(await fixture.Service.ListAsync("admin", UserRole.Administrator, false, fixture.Drawing.ProjectId, default));
        await fixture.Service.EnsureProductionUseAllowedAsync(cached.DocumentId, cached.VersionId, default);

        await fixture.Repository.ObsoleteDocumentAsync(fixture.Drawing.Id, "admin", default);

        await Assert.ThrowsAsync<PdmConflictException>(() => fixture.Service.EnsureProductionUseAllowedAsync(
            cached.DocumentId, cached.VersionId, default));
    }

    [Fact]
    public async Task DeletedDrawingCannotBeDownloadedUsingCachedVersionIds()
    {
        var fixture = await CreateFixtureAsync();
        Store<PdmDocument>(fixture.Repository, "documents")[fixture.Drawing.Id] = fixture.Drawing with { DeletedAt = DateTimeOffset.UtcNow };

        await Assert.ThrowsAsync<PdmNotFoundException>(() => fixture.Service.EnsureProductionUseAllowedAsync(
            fixture.Drawing.Id, fixture.DrawingVersion.Id, default));
    }

    [Fact]
    public async Task ObsoleteModelDisablesItsProductionStepEvenWhenThePdfRemainsValid()
    {
        var fixture = await CreateFixtureAsync();
        var before = Assert.Single(await fixture.Service.ListAsync("admin", UserRole.Administrator, false, fixture.Drawing.ProjectId, default));
        Assert.True(Assert.Single(before.ModelFiles).StepReady);

        await fixture.Repository.ObsoleteDocumentAsync(fixture.Model.Id, "admin", default);

        var after = Assert.Single(await fixture.Service.ListAsync("admin", UserRole.Administrator, false, fixture.Drawing.ProjectId, default));
        Assert.True(after.PdfReady);
        Assert.False(Assert.Single(after.ModelFiles).StepReady);
        await fixture.Service.EnsureProductionUseAllowedAsync(fixture.Drawing.Id, fixture.DrawingVersion.Id, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => fixture.Service.EnsureProductionUseAllowedAsync(
            fixture.Model.Id, fixture.ModelVersion.Id, default));
    }

    [Theory]
    [InlineData(DocumentLifecycleState.Work)]
    [InlineData(DocumentLifecycleState.InReview)]
    public async Task NewWorkingRevisionDoesNotInvalidateTheExistingFormalVersion(DocumentLifecycleState state)
    {
        var fixture = await CreateFixtureAsync();
        Store<PdmDocument>(fixture.Repository, "documents")[fixture.Drawing.Id] = fixture.Drawing with
        { State = state, Revision = RevisionLabel.Parse("B-W1") };

        var version = await fixture.Service.EnsureProductionUseAllowedAsync(fixture.Drawing.Id, fixture.DrawingVersion.Id, default);

        Assert.Equal(fixture.DrawingVersion.Id, version.Id);
        Assert.True(Assert.Single(await fixture.Service.ListAsync("admin", UserRole.Administrator, false,
            fixture.Drawing.ProjectId, default)).IsCurrent);
    }

    [Theory]
    [InlineData("unpublished")]
    [InlineData("wrong-project")]
    [InlineData("wrong-scope")]
    [InlineData("missing")]
    public async Task InvalidReleasePackagePreventsProductionUse(string invalidity)
    {
        var fixture = await CreateFixtureAsync();
        var packages = Store<ReleasePackage>(fixture.Repository, "packages");
        packages[fixture.Package.Id] = invalidity switch
        {
            "unpublished" => fixture.Package with { State = ReleasePackageState.PublishFailed },
            "wrong-project" => fixture.Package with { ProjectId = Guid.NewGuid() },
            "wrong-scope" => fixture.Package with { Scope = ReleaseScope.StandardFormal },
            _ => fixture.Package
        };
        if (invalidity == "missing") packages.TryRemove(fixture.Package.Id, out _);

        var error = await Assert.ThrowsAsync<PdmConflictException>(() => fixture.Service.EnsureProductionUseAllowedAsync(
            fixture.Drawing.Id, fixture.DrawingVersion.Id, default));

        Assert.Contains("发布包", error.Message);
    }

    [Fact]
    public async Task WorkingOrForeignVersionCannotBeUsedThroughProductionEntryPoint()
    {
        var fixture = await CreateFixtureAsync();
        Store<DocumentVersion>(fixture.Repository, "versions")[fixture.DrawingVersion.Id] = fixture.DrawingVersion with
        { Status = DocumentVersionStatus.Work, ReleasePackageId = null };

        await Assert.ThrowsAsync<PdmConflictException>(() => fixture.Service.EnsureProductionUseAllowedAsync(
            fixture.Drawing.Id, fixture.DrawingVersion.Id, default));
        await Assert.ThrowsAsync<PdmNotFoundException>(() => fixture.Service.EnsureProductionUseAllowedAsync(
            fixture.Drawing.Id, fixture.ModelVersion.Id, default));
    }

    [Fact]
    public async Task ProductionDrawingRemovedAfterListingIsHistoricalEvenWithoutReplacementPdf()
    {
        var f = await CreateFixtureAsync();
        var old = Assert.Single(await f.Service.ListAsync("admin", UserRole.Administrator, false, f.Package.ProjectId, default));
        var change = f.Package with
        {
            Id = Guid.NewGuid(), Number = "RP-DELETED", Scope = ReleaseScope.NonStandardSupplement,
            PublishedAt = f.Package.PublishedAt!.Value.AddDays(1), NonStandardBomSnapshot = [],
            SelectedBomItemIds = [], ConfirmedRemovedBomItemIds = [f.Package.NonStandardBomSnapshot[0].Id]
        };
        await f.Repository.CreateReleasePackageAsync(change, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => f.Service.RecheckDeliveryAsync([old], "admin",
            UserRole.Administrator, f.Package.ProjectId, default));
        Assert.Empty(await f.Service.ListAsync("admin", UserRole.Administrator, false, f.Package.ProjectId, default));
        var history = Assert.Single(await f.Service.ListAsync("admin", UserRole.Administrator, true, f.Package.ProjectId, default));
        Assert.False(history.IsCurrent);
        Assert.Throws<PdmConflictException>(() => ProductionDrawingService.RequireHistoryAcknowledgement(history, false));
        ProductionDrawingService.RequireHistoryAcknowledgement(history, true);
    }

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        await ProductionTestAuthorization.EnableAsync(repository);
        var project = await repository.CreateProjectAsync(new("VALIDITY-" + Guid.NewGuid().ToString("N"),
            "生产图纸有效性", "admin", "vault", "release"), "admin", default);
        var model = await repository.RegisterDocumentAsync(new(project.Id, "PART", "模型", "PART.SLDPRT", DocumentKind.Part), "admin", default);
        var drawing = await repository.RegisterDocumentAsync(new(project.Id, "DRAWING", "图纸", "DRAWING.SLDDRW",
            DocumentKind.Drawing, RelatedModelDocumentId: model.Id), "admin", default);
        var package = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-VALIDITY", ReleasePackageState.Published,
            null, "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release")
        {
            Scope = ReleaseScope.NonStandardWithDrawing,
            NonStandardBomSnapshot = [new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1,
                model.DrawingNumber, model.Name, 2, "件", null, null, "B", true) { SourceDocumentId = model.Id }]
        };
        await repository.CreateReleasePackageAsync(package, default);
        var drawingVersion = ReleasedVersion(drawing, package.Id, DocumentPreviewFormat.Pdf);
        var modelVersion = ReleasedVersion(model, package.Id, DocumentPreviewFormat.Step);
        var versions = Store<DocumentVersion>(repository, "versions");
        versions[drawingVersion.Id] = drawingVersion;
        versions[modelVersion.Id] = modelVersion;
        return new(repository, new ProductionDrawingService(repository), drawing, model, drawingVersion, modelVersion, package);
    }

    private static DocumentVersion ReleasedVersion(PdmDocument document, Guid packageId, DocumentPreviewFormat format)
    {
        var hash = new string('A', 64);
        return new(Guid.NewGuid(), document.Id, RevisionLabel.Released('B'), DocumentVersionStatus.Released,
            document.FileName, 12, hash, "admin", DateTimeOffset.UtcNow, "正式发布", new Dictionary<string, string?>(),
            new(Guid.NewGuid(), document.Id, document.FileName, document.FileName, document.Name, document.Kind,
                "默认", 1, ReferenceNodeStatus.Normal, RevisionLabel.Released('B'), null, []),
            [], [], null, null, null, packageId, new(format, document.Id.ToString("N"), 12, hash, hash));
    }

    private static ConcurrentDictionary<Guid, T> Store<T>(InMemoryPdmRepository repository, string field)
        => (ConcurrentDictionary<Guid, T>)typeof(InMemoryPdmRepository)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;

    private sealed record Fixture(InMemoryPdmRepository Repository, ProductionDrawingService Service,
        PdmDocument Drawing, PdmDocument Model, DocumentVersion DrawingVersion, DocumentVersion ModelVersion, ReleasePackage Package);
}
