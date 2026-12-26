using System.Collections.Concurrent;
using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaterialCopy_ApprovedPartHasIndependentIdentityQuantityAndDelivery(bool missingPdf)
    {
        var clock = TimeProvider.System;
        var repository = BusinessTestRepository.Create(clock);
        await ConfigureApprovalWorkflowsAsync(repository);
        var publisher = new RecordingPublisher();
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, clock);
        var (row, model, modelVersion, drawing) = await PrepareCopySourceAsync(repository, workflow);
        var request = new CreateBomMaterialCopyRequest(row.Id, row.Name, row.Specification!, "铝合金", "氧化", "无", 3, Guid.NewGuid(), ProcessConfirmed: true);
        Task<BomItem> Copy(CreateBomMaterialCopyRequest command, string actor = "admin") =>
            workflow.CopyNonStandardMaterialAsync(ProjectId, command, actor, UserRole.Administrator, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => Copy(request));
        var first = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.NonStandardWithDrawing, [row.Id], "admin", UserRole.Administrator, default);
        first = await PublishThroughAllStepsAsync(workflow, first, repository);
        Assert.Equal(ReleasePackageState.Published, first.State);
        var original = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Copy(request, "no-grant"));
        var unconfirmed = request with
        {
            SurfaceTreatment = original.SurfaceTreatment!,
            HeatTreatment = original.HeatTreatment!,
            ProcessConfirmed = false
        };
        Assert.Contains("请重新确认表面处理和热处理", (await Assert.ThrowsAsync<PdmRuleException>(() => Copy(unconfirmed))).Message);
        Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        Assert.Contains("调整已有物料的数量", (await Assert.ThrowsAsync<PdmRuleException>(() =>
            Copy(request with { Material = "Q235B", SurfaceTreatment = "无" }))).Message);
        await Assert.ThrowsAsync<PdmRuleException>(() => Copy(request with { HeatTreatment = "" }));
        await Assert.ThrowsAsync<PdmRuleException>(() => Copy(request with { Quantity = 0 }));
        var copy = await Copy(request);
        Assert.Equal(copy.Id, (await Copy(request)).Id);
        Assert.Equal(copy.Id, copy.ReleaseTrackingId);
        Assert.Equal(row.Id, copy.CopiedFromBomItemId);
        Assert.Equal(first.Id, copy.CopiedFromReleasePackageId);
        Assert.Equal(model.Id, copy.SourceDocumentId);
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Empty(copy.DrawingNumber);
        await Assert.ThrowsAsync<PdmConflictException>(() => Copy(request with { RequestId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.ApplyMaterialCodeToBomAsync(ProjectId, copy.Id, original.DrawingNumber, "admin", default));
        Assert.Equal(2, BomSummaryProjection.Group(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).Count);
        var rows = await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default);
        var inputs = BomSummaryProjection.Expand(rows, [], []);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
            inputs.Select(item => item.Id == copy.Id ? item with { DrawingNumber = original.DrawingNumber } : item).ToArray(),
            "admin", UserRole.Administrator, default));
        var savedCopy = Assert.Single(await workflow.ReplaceBomAsync(ProjectId, BomKind.NonStandard, inputs,
            "admin", UserRole.Administrator, default), item => item.Id == copy.Id);
        Assert.Equal(copy.CopiedFromReleasePackageId, savedCopy.CopiedFromReleasePackageId);
        var materials = new InMemoryMaterialRepository(clock);
        if (missingPdf) publisher = new RecordingPublisher { PreviewError = "测试缺少生产PDF" };
        var service = new MaterialService(materials, repository, new TestU9SecretProtector(), new ReadOnlyU9OpenApiClient(), clock);
        workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, clock, materialService: service, materialRepository: materials);
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null,
            ReleaseScope.NonStandardSupplement, [copy.Id], "admin", UserRole.Administrator, default);
        Assert.Equal(2, draft.NonStandardBomSnapshot.Count);
        Assert.False(Assert.Single(draft.VersionBindings!, b => b.Publish).RequiresPromotion);
        Assert.Equal(original.Id, Assert.Single(MaterialCopyDelivery.ForModel(draft with
            { SelectedBomItemIds = [copy.Id, original.Id] }, draft.NonStandardBomSnapshot)).Id);
        if (missingPdf)
        {
            await Assert.ThrowsAsync<PdmConflictException>(() => PublishThroughAllStepsAsync(workflow, draft, repository));
            Assert.Equal(ReleasePackageState.PublishFailed, (await repository.FindReleasePackageAsync(draft.Id, default))!.State);
            Assert.Equal(first.Id, Assert.Single(await repository.ListReleasePackagesAsync(ProjectId, default),
                p => p.State == ReleasePackageState.Published).Id);
            return;
        }
        var published = await PublishThroughAllStepsAsync(workflow, draft, repository);
        Assert.Equal(ReleasePackageState.Published, published.State);
        var saved = (await repository.FindBomItemAsync(ProjectId, copy.Id, default))!;
        Assert.False(string.IsNullOrWhiteSpace(saved.DrawingNumber));
        Assert.NotEqual(original.DrawingNumber, saved.DrawingNumber);
        Assert.Equal(original.DrawingNumber, (await repository.FindBomItemAsync(ProjectId, original.Id, default))!.DrawingNumber);
        var snapshot = PdfTitleBlockSnapshotBuilder.FreezeQuantities(published, [first]);
        MaterialCopyDelivery.RequireCoverage(published, snapshot, true);
        var frozen = snapshot.Drawings[drawing.Id];
        Assert.True(frozen.StrictMaterialCopy);
        Assert.Equal([copy.Id], frozen.SourceBomItemIds);
        Assert.Equal("铝合金", frozen.Values["material"]);
        Assert.Equal("氧化", frozen.Values["surfaceTreatment"]);
        Assert.Equal("无", frozen.Values["heatTreatment"]);
        Assert.Equal("3", frozen.Values["quantity"]);
        Assert.Equal(saved.DrawingNumber, frozen.Values["materialCode"]);
        Assert.Equal(1, (await repository.ListDocumentVersionsAsync(drawing.Id, default)).Count(v => v.Status == DocumentVersionStatus.Released));
        Assert.Equal(1, (await repository.ListDocumentVersionsAsync(model.Id, default)).Count(v => v.Id == modelVersion.Id));
        Assert.Null(saved.PropertyWritebackStatus);
        var unchanged = saved with { Material = "钢" };
        Assert.Throws<PdmConflictException>(() => MaterialCopyDelivery.RequireCoverage(published with
        {
            NonStandardBomSnapshot = [original, unchanged]
        }, snapshot, true));
        var updatedCopy = copy with { Name = "新零件", Specification = "新型号" };
        var changed = await PdfTitleBlockSnapshotBuilder.BuildAsync(repository, draft with
        {
            NonStandardBomSnapshot = [original, updatedCopy]
        }, (await repository.FindProjectAsync(ProjectId, default))!, await repository.GetSystemSettingsAsync(default), default);
        Assert.Equal("新零件", changed.Drawings[drawing.Id].Values["name"]);
        Assert.Equal("新型号", changed.Drawings[drawing.Id].Values["specification"]);
    }

    private static async Task<(BomItem Row, PdmDocument Model, DocumentVersion Version, PdmDocument Drawing)>
        PrepareCopySourceAsync(InMemoryPdmRepository repository, PdmWorkflowService workflow)
    {
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow, independentReview: false);
        var documents = (ConcurrentDictionary<Guid, PdmDocument>)typeof(InMemoryPdmRepository)
            .GetField("documents", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;
        var row = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)) with
        {
            Name = "定位板", Specification = "A01-100", Brand = "UPTON", SurfaceTreatment = "无", HeatTreatment = "无", Unit = "001"
        };
        var model = documents[row.SourceDocumentId!.Value];
        documents[model.Id] = model with { Kind = DocumentKind.Part, FileName = "A01-100.SLDPRT" };
        var drawing = documents.Values.Single(d => d.ProjectId == ProjectId && d.DrawingNumber == row.DrawingNumber && d.Kind == DocumentKind.Drawing);
        await CheckInAsync(repository, model.Id, "designer", new Dictionary<string, string?> { ["物料分类"] = "非标件" }, 'C');
        var modelVersion = (await repository.ListDocumentVersionsAsync(model.Id, default)).First();
        await CheckInAsync(repository, drawing.Id, "designer", new Dictionary<string, string?>(), 'D',
            children: [modelVersion.ReferenceSnapshot with { Revision = modelVersion.Revision }]);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [row], default);
        return (row, model, modelVersion, drawing);
    }

    [Theory]
    [InlineData(true, 1, false)]
    [InlineData(true, 2, false)]
    [InlineData(false, 2, false)]
    [InlineData(true, 2, true)]
    [InlineData(false, 2, true)]
    public async Task MaterialCopy_SharedRevisionReleasesOnlySelectedProcessesInOnePackage(
        bool includeOriginal, int copyCount, bool omitLastPdf)
    {
        var clock = TimeProvider.System;
        var repository = BusinessTestRepository.Create(clock);
        await ConfigureApprovalWorkflowsAsync(repository);
        var materials = new InMemoryMaterialRepository(clock);
        var service = new MaterialService(materials, repository, new TestU9SecretProtector(), new ReadOnlyU9OpenApiClient(), clock);
        var publisher = new SharedDrawingPublisher();
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, clock,
            materialService: service, materialRepository: materials);
        var (row, _, _, drawing) = await PrepareCopySourceAsync(repository, workflow);
        var first = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.NonStandardWithDrawing, [row.Id], "admin", UserRole.Administrator, default);
        first = await PublishThroughAllStepsAsync(workflow, first, repository);
        var original = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        var selected = new List<Guid>();
        var request = new CreateBomMaterialCopyRequest(row.Id, row.Name, row.Specification!, "SUS304", "镀硬铬", "HRC 40-44", 1, Guid.NewGuid(), ProcessConfirmed: true);
        Task<BomItem> Copy(CreateBomMaterialCopyRequest command) =>
            workflow.CopyNonStandardMaterialAsync(ProjectId, command, "admin", UserRole.Administrator, default);
        selected.Add((await Copy(request)).Id);
        if (copyCount == 2)
            selected.Add((await Copy(request with { Material = "6061", SurfaceTreatment = "氧化", HeatTreatment = "无",
                Quantity = 3, RequestId = Guid.NewGuid() })).Id);
        var deferred = await Copy(request with { Material = "铜", Quantity = 7, RequestId = Guid.NewGuid() });
        if (includeOriginal)
        {
            var current = await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default);
            await workflow.ReplaceBomAsync(ProjectId, BomKind.NonStandard, BomSummaryProjection.Expand(current, [], [])
                .Select(i => i.Id == original.Id ? i with { Quantity = original.Quantity + 1 } : i).ToArray(),
                "admin", UserRole.Administrator, default);
            selected.Add(original.Id);
        }
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null,
            ReleaseScope.NonStandardSupplement, selected.ToArray(), "admin", UserRole.Administrator, default);
        Assert.False(Assert.Single(draft.VersionBindings!, b => b.Publish).RequiresPromotion);
        Assert.Equal(selected.Order(), draft.SelectedBomItemIds.Order());
        Assert.DoesNotContain(draft.NonStandardBomSnapshot, i => i.Id == deferred.Id);
        var submitted = await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        draft = await workflow.WithdrawReleasePackageAsync(submitted.Id, "admin", UserRole.Administrator, "核对共图数量", default);
        Assert.Equal(ReleasePackageState.Draft, draft.State);
        Assert.Empty((await repository.FindBomItemAsync(ProjectId, selected[0], default))!.DrawingNumber);
        publisher.OmitLastPdf = omitLastPdf;
        if (omitLastPdf)
        {
            await Assert.ThrowsAsync<PdmConflictException>(() => PublishThroughAllStepsAsync(workflow, draft, repository));
            Assert.Equal(ReleasePackageState.PublishFailed, (await repository.FindReleasePackageAsync(draft.Id, default))!.State);
            Assert.Equal(first.Id, Assert.Single(await repository.ListReleasePackagesAsync(ProjectId, default),
                p => p.State == ReleasePackageState.Published).Id);
            return;
        }
        var published = await PublishThroughAllStepsAsync(workflow, draft, repository);
        Assert.Equal(ReleasePackageState.Published, published.State);
        Assert.Equal(draft.Id, published.Id);
        Assert.Equal(2, (await repository.ListReleasePackagesAsync(ProjectId, default)).Count(p => p.State == ReleasePackageState.Published));
        Assert.Equal(original.DrawingNumber, (await repository.FindBomItemAsync(ProjectId, original.Id, default))!.DrawingNumber);
        Assert.Empty((await repository.FindBomItemAsync(ProjectId, deferred.Id, default))!.DrawingNumber);
        var snapshot = PdfTitleBlockSnapshotBuilder.FreezeQuantities(published, [first]);
        MaterialCopyDelivery.RequireCoverage(published, snapshot, true);
        Assert.Equal(includeOriginal, snapshot.Drawings[drawing.Id].LinkedOriginal);
        Assert.Equal(selected.Count, snapshot.Drawings.Count);
        Assert.Equal(selected.Count, snapshot.Drawings.Values.Select(d => d.Values["materialCode"]).Distinct().Count());
        Assert.Equal(selected.Count, published.PdfDeliveryArtifacts.Values.Select(p => p.Sha256).Distinct().Count());
        foreach (var id in selected)
        {
            var saved = (await repository.FindBomItemAsync(ProjectId, id, default))!;
            var (key, frozen) = Assert.Single(snapshot.Drawings, pair => pair.Value.SourceBomItemIds.SequenceEqual([id]));
            Assert.True(published.PdfDeliveryArtifacts.ContainsKey(key));
            Assert.Equal(id != original.Id, frozen.StrictMaterialCopy);
            Assert.False(string.IsNullOrWhiteSpace(saved.DrawingNumber));
            Assert.Equal(saved.DrawingNumber, frozen.Values["materialCode"]);
            Assert.Equal(saved.Material, frozen.Values["material"]);
            Assert.Equal(saved.SurfaceTreatment, frozen.Values["surfaceTreatment"]);
            Assert.Equal(saved.HeatTreatment, frozen.Values["heatTreatment"]);
            Assert.Equal(id == original.Id ? "1" : saved.Quantity.ToString("0"), frozen.Values["quantity"]);
        }
        Assert.Single(await repository.ListDocumentVersionsAsync(drawing.Id, default), v => v.Status == DocumentVersionStatus.Released);
    }

    [Fact]
    public async Task MaterialCopy_DrawingPromotionStillRequiresOriginalAndEveryActiveCopy()
    {
        var clock = TimeProvider.System;
        var repository = BusinessTestRepository.Create(clock);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new SharedDrawingPublisher(), clock);
        var (row, _, modelVersion, drawing) = await PrepareCopySourceAsync(repository, workflow);
        var first = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.NonStandardWithDrawing, [row.Id], "admin", UserRole.Administrator, default);
        await PublishThroughAllStepsAsync(workflow, first, repository);
        var original = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        var request = new CreateBomMaterialCopyRequest(original.Id, original.Name, original.Specification!,
            "SUS304", "镀硬铬", "HRC 40-44", 1, Guid.NewGuid(), ProcessConfirmed: true);
        var one = await workflow.CopyNonStandardMaterialAsync(ProjectId, request, "admin", UserRole.Administrator, default);
        var two = await workflow.CopyNonStandardMaterialAsync(ProjectId, request with { Material = "6061", RequestId = Guid.NewGuid() },
            "admin", UserRole.Administrator, default);
        await CheckInAsync(repository, drawing.Id, "designer", new Dictionary<string, string?>(), 'E',
            children: [modelVersion.ReferenceSnapshot with { Revision = modelVersion.Revision }]);
        Task<ReleasePackage> Draft(params Guid[] ids) => workflow.CreateScopedReleasePackageAsync(ProjectId, null,
            "", "", "设计问题 / 设计变更", "未指定", null, ReleaseScope.NonStandardSupplement, ids, "admin", UserRole.Administrator, default);
        Assert.Contains("升版", (await Assert.ThrowsAsync<PdmRuleException>(() => Draft(one.Id, two.Id))).Message);
        Assert.Contains("升版", (await Assert.ThrowsAsync<PdmRuleException>(() => Draft(original.Id, one.Id))).Message);
        var draft = await Draft(original.Id, one.Id, two.Id);
        Assert.True(Assert.Single(draft.VersionBindings!, b => b.Publish).RequiresPromotion);
        Assert.Equal(3, draft.SelectedBomItemIds.Count);
    }

    private sealed class SharedDrawingPublisher : IReleasePackagePublisher
    {
        private readonly RecordingPublisher inner = new();
        public bool OmitLastPdf { get; set; }
        public Task PrepareAsync(ReleasePackage package, Project project, CancellationToken ct) => inner.PrepareAsync(package, project, ct);
        public Task ValidateAsync(ReleasePackage package, Project project, CancellationToken ct) => inner.ValidateAsync(package, project, ct);
        public async Task<ReleasePublication> PublishAsync(ReleasePackage package, Project project,
            IReadOnlyList<ReleasePreviewSource> sources, CancellationToken ct)
        {
            var result = await inner.PublishAsync(package, project, sources, ct);
            var previews = result.Previews.ToDictionary();
            if (package.PdfTitleBlockSnapshot is not { } snapshot) return result;
            foreach (var (key, item) in snapshot.Drawings)
            {
                if (item.DrawingDocumentId is not Guid sourceId) continue;
                if (OmitLastPdf) break;
                previews[key] = previews[sourceId] with
                {
                    StorageRelativePath = $".release-previews/{key:N}.pdf",
                    Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key.ToByteArray()))
                };
            }
            return result with { Previews = previews };
        }
    }
}
