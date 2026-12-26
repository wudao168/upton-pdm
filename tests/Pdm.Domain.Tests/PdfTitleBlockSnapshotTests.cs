using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class PdfTitleBlockSnapshotTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameRevisionCopies_KeepCoverageAndFrozenVersionPerDrawing(bool includeOriginal)
    {
        var f = new Fixture();
        var original = f.Item;
        var origin = f.Package with { State = ReleasePackageState.Published };
        var first = f.State.Versions[f.DrawingVersionId] with
        {
            Status = DocumentVersionStatus.Released, ReleasePackageId = origin.Id, Revision = RevisionLabel.Released('B')
        };
        var second = first with
        {
            Id = Guid.NewGuid(), DocumentId = Guid.NewGuid(), Revision = RevisionLabel.Released('C'),
            Sha256 = new string('C', 64), StorageRelativePath = "D2.SLDDRW"
        };
        f.State.Versions[first.Id] = first;
        f.State.Versions[second.Id] = second;
        var versions = new[] { first, second };
        var bindings = versions.Select(v => new ReleaseVersionBinding(v.DocumentId, v.Id, v.Revision.Display,
            v.Sha256, true, v.StorageRelativePath, false, DrawingModelDocumentId: original.SourceDocumentId)).ToArray();
        origin = origin with { VersionBindings = bindings };
        f.State.History = [origin];
        var copies = Enumerable.Range(1, 3).Select(i => original with
        {
            Id = Guid.NewGuid(), Sequence = 5 - i, DrawingNumber = $"COPY-{i}", Quantity = i, Material = $"材料{i}",
            CopiedFromBomItemId = original.Id, CopiedFromReleasePackageId = origin.Id
        }).ToArray();
        var items = new[] { original }.Concat(copies).ToArray();
        var batch = origin with
        {
            Id = Guid.NewGuid(), Number = "RP-SHARED", Scope = ReleaseScope.NonStandardSupplement,
            State = ReleasePackageState.Approval, PublishedAt = null, NonStandardBomSnapshot = items,
            SelectedBomItemIds = items.Where(row => includeOriginal || row.Id != original.Id).Select(row => row.Id).ToArray()
        };
        var cache = new Dictionary<Guid, DocumentVersion>();
        foreach (var row in copies)
            Assert.Equal(origin, await MaterialCopyDelivery.EffectiveOriginAsync(f.Repository, batch, row, origin, default, cache));
        Assert.Equal(2, cache.Count);
        await Assert.ThrowsAsync<PdmConflictException>(() => MaterialCopyDelivery.EffectiveOriginAsync(f.Repository, batch with
        {
            VersionBindings = [bindings[0], bindings[1] with { Sha256 = first.Sha256 }]
        }, copies[0], origin, default, cache));
        var snapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, batch, f.Project,
            f.Settings with { PdfTitleBlockFill = new() }, default);
        batch = batch with { PdfTitleBlockSnapshot = snapshot };
        snapshot = PdfTitleBlockSnapshotBuilder.FreezeQuantities(batch, []);
        batch = batch with { PdfTitleBlockSnapshot = snapshot };
        Assert.Equal(batch.SelectedBomItemIds.Count * 2, snapshot.Drawings.Count);
        var sources = await ReleaseBoundSourceReader.ReadAsync(f.Repository, batch, true, default);
        ReleasePreviewService.RequireMaterialCopySources(batch, sources);
        foreach (var version in versions)
        {
            var keys = MaterialCopyDelivery.DeliveryIds(batch, version.DocumentId).ToArray();
            Assert.Equal(batch.SelectedBomItemIds.Order(), keys.Select(key => snapshot.Drawings[key].SourceBomItemIds.Single()).Order());
            foreach (var key in keys)
            {
                var frozen = snapshot.Drawings[key];
                Assert.Equal(version.Id, frozen.SourceVersionId);
                Assert.Equal(version.Sha256, frozen.SourceSha256);
                Assert.Equal(version.Revision.Display, frozen.Values["revision"]);
                var projected = MaterialCopyDelivery.ForDelivery(batch, key);
                Assert.Equal(frozen.SourceBomItemIds.Single(), Assert.Single(projected.SelectedBomItemIds));
            }
        }
        var bad = new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>(snapshot.Drawings)
        {
            [MaterialCopyDelivery.VariantId(second.DocumentId, copies[2].Id)] =
                snapshot.Drawings[MaterialCopyDelivery.VariantId(first.DocumentId, copies[2].Id)]
        };
        Assert.Throws<PdmConflictException>(() => MaterialCopyDelivery.RequireCoverage(batch, snapshot with { Drawings = bad }, true));
        if (!includeOriginal)
        {
            // 升版后最近一批只增补了若干副本。再增补时应从联合升版包取原件，不能以首份副本为原件。
            var old = origin with { VersionBindings = bindings.Select(b => b with { VersionId = Guid.NewGuid() }).ToArray() };
            var linked = batch with
            {
                Id = Guid.NewGuid(), SelectedBomItemIds = items.Select(i => i.Id).ToArray(),
                State = ReleasePackageState.Published, PublishedAt = origin.PublishedAt!.Value.AddDays(1),
                PdfTitleBlockSnapshot = null, PdfDeliveryArtifacts = versions.ToDictionary(v => v.DocumentId,
                    v => new DocumentPreviewArtifact(DocumentPreviewFormat.Pdf, v.StorageRelativePath + ".pdf", 10, v.Sha256, v.Sha256))
            };
            linked = linked with { PdfTitleBlockSnapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, linked, f.Project,
                f.Settings with { PdfTitleBlockFill = new() }, default) };
            var newer = batch with
            {
                Id = Guid.NewGuid(), State = ReleasePackageState.Published, PublishedAt = origin.PublishedAt.Value.AddDays(2),
                PdfDeliveryArtifacts = linked.PdfDeliveryArtifacts
            };
            f.State.History = [newer, linked, old];
            Assert.Equal(linked.Id, (await MaterialCopyDelivery.EffectiveOriginAsync(f.Repository, batch, copies[2], old, default)).Id);
            f.State.History = [newer, old];
            await Assert.ThrowsAsync<PdmConflictException>(() => MaterialCopyDelivery.EffectiveOriginAsync(f.Repository, batch, copies[2], old, default));
        }
    }

    [Fact]
    public async Task CapturesAll19FieldsFromPlmArchiveBomAndActualReview()
    {
        var f = new Fixture();
        var snapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package, f.Project, f.Settings, default);
        var values = Assert.Single(snapshot.Drawings).Value.Values;
        Assert.Equal("存档工程师", values["designer"]);
        Assert.Equal(values["designer"], values["drafter"]);
        Assert.Equal("2026-10-01", values["designedOn"]);
        Assert.Equal("实际审核员", values["reviewer"]);
        Assert.Equal("2026-10-20", values["reviewedOn"]);
        Assert.Equal("实际批准主管", values["approver"]);
        Assert.Equal("2026-10-21", values["approvedOn"]);
        Assert.Equal("是", values["wearPart"]);
        Assert.Equal("0204-001", values["materialCode"]);
        Assert.Equal("2.5 kg", values["weight"]);
        Assert.Equal("B", values["revision"]);
        Assert.Equal(18, values.Count);
        var prior = f.Package with { Id = Guid.NewGuid(), State = ReleasePackageState.Published,
            Scope = ReleaseScope.NonStandardLongLead, WholeSetMultiplier = 1,
            NonStandardBomSnapshot = [f.Item with { Quantity = 2 }], PublishedAt = f.Package.PublishedAt!.Value.AddDays(-1) };
        var frozen = PdfTitleBlockSnapshotBuilder.FreezeQuantities(f.Package with { PdfTitleBlockSnapshot = snapshot }, [prior]);
        Assert.Equal("4", frozen.Drawings[f.DrawingId].Values["quantity"]);
        Assert.True(frozen.QuantitiesFrozen);
        Assert.Same(frozen, PdfTitleBlockSnapshotBuilder.FreezeQuantities(f.Package with { PdfTitleBlockSnapshot = frozen }, []));
        f.Project = f.Project with { Name = "后来改名" };
        Assert.Equal("冻结项目", frozen.Drawings[f.DrawingId].Values["projectName"]);
    }

    [Fact]
    public async Task DisabledFieldsDoNotRequireDesignMetadataOrReadCurrentData()
    {
        var f = new Fixture();
        f.State.Versions[f.DrawingVersionId] = f.State.Versions[f.DrawingVersionId] with { PropertySnapshot = new Dictionary<string, string?>() };
        var settings = f.Settings with { PdfTitleBlockFill = new() { EnabledFields = ["projectNumber", "projectName"] } };
        var snapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package, f.Project, settings, default);
        Assert.Equal(2, snapshot.Drawings[f.DrawingId].Values.Count);
        var empty = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package, f.Project,
            settings with { PdfTitleBlockFill = new() }, default);
        Assert.False(empty.Enabled);
        Assert.Empty(empty.Drawings);
    }

    [Fact]
    public async Task EmptyCadPropertiesUseOriginalArchiveEngineerAndDateInsteadOfWritebackOrSubmitter()
    {
        var f = new Fixture();
        f.State.Versions[f.DrawingVersionId] = f.State.Versions[f.DrawingVersionId] with { PropertySnapshot = new Dictionary<string, string?>() };
        var snapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package,
            f.Project, f.Settings, default);
        Assert.Equal("存档工程师", snapshot.Drawings[f.DrawingId].Values["designer"]);
        Assert.Equal("2026-10-01", snapshot.Drawings[f.DrawingId].Values["designedOn"]);
    }

    [Fact]
    public async Task CadMaterialConflictDoesNotOverrideOrBlockPlmBomValues()
    {
        var f = new Fixture();
        f.State.Versions[f.ModelVersionId] = f.State.Versions[f.ModelVersionId] with
        { PropertySnapshot = new Dictionary<string, string?> { ["材质"] = "铝" } };
        var settings = f.Settings with { PdfTitleBlockFill = new() { EnabledFields = ["material"] } };
        f.State.Versions[f.DrawingVersionId] = f.State.Versions[f.DrawingVersionId] with
        { PropertySnapshot = new Dictionary<string, string?> { ["材质"] = "铜", ["设计"] = "CAD设计者", ["设计日期"] = "无效日期" } };
        var material = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package, f.Project, settings, default);
        Assert.Equal("钢", material.Drawings[f.DrawingId].Values["material"]);
        var result = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package, f.Project,
            settings with { PdfTitleBlockFill = new() { EnabledFields = ["name"] } }, default);
        Assert.Equal("零件名称", result.Drawings[f.DrawingId].Values["name"]);
    }

    [Fact]
    public async Task MissingPlmMaterialIsNotFilledFromCadAndNamesNeverExposeAccounts()
    {
        var f = new Fixture();
        f.Package = f.Package with { NonStandardBomSnapshot = [f.Item with { Material = "" }] };
        f.State.Versions[f.DrawingVersionId] = f.State.Versions[f.DrawingVersionId] with
        { PropertySnapshot = new Dictionary<string, string?> { ["材质"] = "CAD材质" } };
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package,
            f.Project, f.Settings with { PdfTitleBlockFill = new() { EnabledFields = ["material"] } }, default));
        Assert.Contains("PLM中的发布BOM物料信息", error.Message);
        f.State.EngineerName = "original";
        var snapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package, f.Project,
            f.Settings with { PdfTitleBlockFill = new() { EnabledFields = ["designer"] } }, default);
        Assert.Equal("姓名待补充", snapshot.Drawings[f.DrawingId].Values["designer"]);
    }

    [Fact]
    public async Task OtherDrawingVersionsReviewsAreNotUsedAndDisabledFieldsRemainOptional()
    {
        var f = new Fixture();
        f.State.Reviews = f.State.Reviews.Select(r => r with { Items = r.Items.Select(i => i with
            { DrawingResultVersionId = Guid.NewGuid() }).ToArray() }).ToArray();
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package,
            f.Project, f.Settings with { PdfTitleBlockFill = new() { EnabledFields = ["reviewer"] } }, default));
        Assert.Contains("PLM中的图纸实际审核记录", error.Message);
        var result = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package, f.Project,
            f.Settings with { PdfTitleBlockFill = new() { EnabledFields = ["name"] } }, default);
        Assert.Equal("零件名称", result.Drawings[f.DrawingId].Values["name"]);
    }

    [Fact]
    public async Task MultipleDifferentPlmBomValuesStillRequireCorrection()
    {
        var f = new Fixture();
        f.Package = f.Package with { NonStandardBomSnapshot = [f.Item, f.Item with { Id = Guid.NewGuid(), Material = "铝" }] };
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package,
            f.Project, f.Settings with { PdfTitleBlockFill = new() { EnabledFields = ["material"] } }, default));
        Assert.Contains("不唯一", error.Message);
    }

    [Fact]
    public void MissingPackageArtifactNeverFallsBackToAnotherBatchPdf()
    {
        var f = new Fixture();
        var old = new DocumentPreviewArtifact(DocumentPreviewFormat.Pdf, "old.pdf", 100, "old", f.Sha);
        var version = f.State.Versions[f.DrawingVersionId] with { Preview = old };
        var snapshot = new PdfTitleBlockSnapshot(["quantity"], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
        { [f.DrawingId] = new(f.DrawingVersionId, f.Sha, new Dictionary<string, string> { ["quantity"] = "4" }, [f.Item.Id]) }, true);
        Assert.Null(PdfTitleBlockSnapshotBuilder.DeliveryVersion(f.Package with { PdfTitleBlockSnapshot = snapshot }, version).Preview);
        var current = old with { StorageRelativePath = "batch2.pdf" };
        var package = f.Package with { PdfTitleBlockSnapshot = snapshot, PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [f.DrawingId] = current } };
        Assert.Same(current, PdfTitleBlockSnapshotBuilder.DeliveryVersion(package, version).Preview);
        // 混包中未启用填写的普通图也必须使用本包已生成的生产文件。
        var mixed = package with { PdfTitleBlockSnapshot = snapshot with { Drawings = new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>() } };
        Assert.Same(current, PdfTitleBlockSnapshotBuilder.DeliveryVersion(mixed, version).Preview);
        Assert.Same(old, version.Preview);
    }

    [Fact]
    public async Task ReissuingLinkedOriginalRefreshesQuantityWhenTitleBlockSettingsAreOff()
    {
        var f = new Fixture();
        var previous = f.Package with
        {
            State = ReleasePackageState.Published, WholeSetMultiplier = 1,
            NonStandardBomVersionId = Guid.NewGuid(),
            PdfTitleBlockSnapshot = new([], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
            {
                [f.DrawingId] = new(f.DrawingVersionId, f.Sha, new Dictionary<string, string> { ["quantity"] = "0" }, [f.Item.Id])
                    { LinkedOriginal = true }
            }, true)
        };
        f.State.History = [previous];
        f.State.Versions[f.DrawingVersionId] = f.State.Versions[f.DrawingVersionId] with
        {
            Status = DocumentVersionStatus.Released, Revision = RevisionLabel.Released('B'), ReleasePackageId = previous.Id
        };
        var next = previous with
        {
            Id = Guid.NewGuid(), Number = "RP-2", State = ReleasePackageState.Draft, PublishedAt = null,
            Scope = ReleaseScope.NonStandardSupplement, NonStandardBomSnapshot = [f.Item with { Quantity = 4 }],
            SelectedBomItemIds = [f.Item.Id], PdfTitleBlockSnapshot = null, NonStandardBomVersionId = Guid.NewGuid(),
            VersionBindings = [previous.VersionBindings![0] with
                { RequiresPromotion = false, DrawingModelDocumentId = f.Item.SourceDocumentId, Revision = "B" }]
        };
        var snapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, next, f.Project,
            f.Settings with { PdfTitleBlockFill = new() }, default);
        Assert.True(snapshot.Enabled);
        Assert.False(snapshot.QuantitiesFrozen);
        var frozen = PdfTitleBlockSnapshotBuilder.FreezeQuantities(next with { PdfTitleBlockSnapshot = snapshot }, [previous]);
        var title = frozen.Drawings[f.DrawingId];
        Assert.True(title.LinkedOriginal);
        Assert.Equal("B", title.Values["revision"]);
        Assert.Equal("2", title.Values["quantity"]);
        Assert.Equal("0", previous.PdfTitleBlockSnapshot!.Drawings[f.DrawingId].Values["quantity"]);
    }

    [Fact]
    public void RejectsUnknownSettingsAndNormalizesOrder()
    {
        Assert.Throws<PdmRuleException>(() => PdfTitleBlockSnapshotBuilder.Normalize(["unknown"]));
        Assert.Equal(new[] { "designer", "weight" }, PdfTitleBlockSnapshotBuilder.Normalize(["weight", "designer", "weight"]));
    }

    [Fact]
    public async Task PublicationValuesArePersistedOnceAndCannotBeReplacedAfterFreezing()
    {
        var f = new Fixture();
        var snapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(f.Repository, f.Package, f.Project, f.Settings, default);
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        await repository.CreateReleasePackageAsync(f.Package with { State = ReleasePackageState.Publishing, PdfTitleBlockSnapshot = snapshot }, default);
        var frozen = PdfTitleBlockSnapshotBuilder.FreezeQuantities(f.Package with { PdfTitleBlockSnapshot = snapshot,
            NonStandardBomSnapshot = [f.Item with { DrawingNumber = "正式料号" }] }, []);
        var saved = await repository.SaveReleasePdfTitleBlockAsync(f.Package.Id, frozen, default);
        Assert.Equal("正式料号", saved.PdfTitleBlockSnapshot!.Drawings[f.DrawingId].Values["materialCode"]);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.SaveReleasePdfTitleBlockAsync(f.Package.Id, snapshot, default));
        Assert.Equal("正式料号", (await repository.FindReleasePackageAsync(f.Package.Id, default))!.PdfTitleBlockSnapshot!.Drawings[f.DrawingId].Values["materialCode"]);
    }

    [Fact]
    public async Task PendingEarlyReleaseIsCheckedBeforeFreezingFinalIssueQuantity()
    {
        var f = new Fixture();
        var root = Path.Combine(Path.GetTempPath(), "pdm-pdf-freeze-order", Guid.NewGuid().ToString("N"));
        try
        {
            var project = f.Project with { VaultLocation = Path.Combine(root, "vault"), ReleaseLocation = Path.Combine(root, "release") };
            var package = f.Package with { State = ReleasePackageState.Publishing, PdfTitleBlockSnapshot = new(["quantity"], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>()) };
            f.State.History = [package with { Id = Guid.NewGuid(), State = ReleasePackageState.Draft, Scope = ReleaseScope.NonStandardLongLead }];
            Directory.CreateDirectory(Path.Combine(project.VaultLocation, ".release-staging", package.Number));
            var publisher = new AtomicReleasePackagePublisher(TimeProvider.System, new UnusedConverter(), f.Repository);
            var error = await Assert.ThrowsAsync<PdmRuleException>(() => publisher.PublishAsync(package, project, [], default));
            Assert.Contains("长交期", error.Message);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class UnusedConverter : IServerPreviewConverter
    {
        public Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(ReleasePackage package, Project project,
            IReadOnlyList<ReleasePreviewSource> sources, string stagingDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Fixture
    {
        public Guid DrawingId = Guid.NewGuid(), DrawingVersionId = Guid.NewGuid(), ModelVersionId = Guid.NewGuid();
        public string Sha = new('A', 64);
        public Project Project;
        public BomItem Item;
        public ReleasePackage Package;
        public PdmSystemSettings Settings;
        public IPdmRepository Repository = DispatchProxy.Create<IPdmRepository, FrozenRepository>();
        public FrozenRepository State => (FrozenRepository)(object)Repository;
        public Fixture()
        {
            Project = new(Guid.NewGuid(), "P700001-1", "冻结项目", "owner", "D:/Vault", "D:/Release", true);
            var modelId = Guid.NewGuid();
            var model = new DocumentReferenceNode(Guid.NewGuid(), modelId, "M", "M.SLDPRT", "零件", DocumentKind.Part, "默认", 1,
                ReferenceNodeStatus.Normal, RevisionLabel.InitialWork(), null, []);
            var drawing = model with { DocumentId = DrawingId, Kind = DocumentKind.Drawing, Children = [model] };
            var now = DateTimeOffset.Parse("2026-10-22T10:00:00+08:00");
            State.Versions[DrawingVersionId] = new(DrawingVersionId, DrawingId, new('A', 1, false), DocumentVersionStatus.Work,
                "D.SLDDRW", 10, Sha, "writeback-user", now, "", new Dictionary<string, string?> { ["设计"] = "原设计者", ["设计日期"] = "2026/10/01" }, drawing, [], [], null, null, null, null);
            State.Versions[ModelVersionId] = State.Versions[DrawingVersionId] with { Id = ModelVersionId, DocumentId = modelId,
                PropertySnapshot = new Dictionary<string, string?>(), ReferenceSnapshot = model };
            var originalDrawingVersionId = Guid.NewGuid();
            State.Versions[originalDrawingVersionId] = State.Versions[DrawingVersionId] with
            { Id = originalDrawingVersionId, CreatedBy = "original", CreatedAt = DateTimeOffset.Parse("2026-09-30T20:00:00Z"),
                PropertySnapshot = new Dictionary<string, string?>() };
            Item = new(Guid.NewGuid(), Project.Id, BomKind.NonStandard, 1, "0204-001", "零件名称", 2, "001", "钢", "X-123", "B", true)
            { SourceDocumentId = modelId, SourceConfiguration = "默认", SurfaceTreatment = "喷漆", HeatTreatment = "无", Weight = "2.5 kg", IsWearPart = true };
            Package = new(Guid.NewGuid(), Project.Id, "RP-1", ReleasePackageState.Draft, null, "", "", [], now, now, null)
            { Scope = ReleaseScope.NonStandardWithDrawing, WholeSetMultiplier = 3, NonStandardBomSnapshot = [Item],
                VersionBindings = [new(DrawingId, DrawingVersionId, "A-W1", Sha, true, "D.SLDDRW"), new(modelId, ModelVersionId, "A-W1", Sha, true, "M.SLDPRT")] };
            var reviewId = Guid.NewGuid();
            State.Reviews = [new() { Id = reviewId, ProjectId = Project.Id, Number = "DR-1", CreatedBy = "submitter", CreatedAt = now,
                State = DrawingReviewPackageState.Approved, SupervisorName = "指定主管", SupervisorReviewedByName = "实际批准主管",
                SupervisorReviewedAt = DateTimeOffset.Parse("2026-10-20T20:00:00Z"), ApprovedAt = now,
                Items = [new() { Id = Guid.NewGuid(), PackageId = reviewId, BomItemId = Item.Id, DrawingNumber = Item.DrawingNumber, Name = Item.Name,
                    ModelDocumentId = modelId, ModelVersionId = ModelVersionId, ModelRevision = "A-W1", ModelSha256 = Sha, ModelCreatedBy = "original",
                    DrawingDocumentId = DrawingId, DrawingVersionId = originalDrawingVersionId, DrawingResultVersionId = DrawingVersionId, DrawingRevision = "A-W1", DrawingSha256 = Sha, DrawingCreatedBy = "original",
                    DrawingReviewerName = "实际审核员", DrawingReviewedAt = DateTimeOffset.Parse("2026-10-20T10:00:00+08:00") }] }];
            Settings = new(Project.VaultLocation, Project.ReleaseLocation) { PdfTitleBlockFill = new() { EnabledFields = PdfTitleBlockFields.All.Select(f => f.Key).ToArray() } };
        }
    }

    public class FrozenRepository : DispatchProxy
    {
        public Dictionary<Guid, DocumentVersion> Versions = new();
        public IReadOnlyList<DrawingReviewPackage> Reviews = [];
        public IReadOnlyList<ReleasePackage> History = [];
        public string EngineerName = "存档工程师";
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IPdmRepository.FindDocumentAsync) => Task.FromResult<PdmDocument?>(new((Guid)args![0]!, Guid.Empty, "D", "图纸", "D.SLDDRW",
                Versions.Values.First(v => v.DocumentId == (Guid)args[0]!).ReferenceSnapshot.Kind, DocumentLifecycleState.Work, RevisionLabel.InitialWork(), null, DateTimeOffset.UtcNow)),
            nameof(IPdmRepository.ListDocumentVersionsAsync) => Task.FromResult<IReadOnlyList<DocumentVersion>>(Versions.Values.Where(v => v.DocumentId == (Guid)args![0]!).ToArray()),
            nameof(IPdmRepository.FindDocumentVersionAsync) => Task.FromResult(Versions.GetValueOrDefault((Guid)args![1]!)),
            nameof(IPdmRepository.ListNativeReferenceIndexesAsync) => Task.FromResult<IReadOnlyList<DocumentReferenceNode>>([]),
            nameof(IPdmRepository.ListDrawingReviewPackagesAsync) => Task.FromResult(Reviews),
            nameof(IPdmRepository.FindUserAsync) => Task.FromResult<UserAccount?>(new(Guid.NewGuid(), (string)args![0]!,
                (string)args[0]! == "original" ? EngineerName : "其他人员", "", UserRole.Engineer, true)),
            nameof(IPdmRepository.FindReleasePackageAsync) => Task.FromResult(History.FirstOrDefault(p => p.Id == (Guid)args![0]!)),
            nameof(IPdmRepository.ListReleasePackagesAsync) => Task.FromResult(History),
            nameof(IPdmRepository.ListProductionDrawingPackagesAsync) => Task.FromResult(History),
            _ => throw new InvalidOperationException("不应读取非冻结数据：" + method.Name)
        };
    }
}
