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
        var request = new CreateBomMaterialCopyRequest(row.Id, row.Name, row.Specification!, "铝合金", "氧化", "无", 3, Guid.NewGuid());
        Task<BomItem> Copy(CreateBomMaterialCopyRequest command, string actor = "admin") =>
            workflow.CopyNonStandardMaterialAsync(ProjectId, command, actor, UserRole.Administrator, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => Copy(request));
        var first = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.NonStandardWithDrawing, [row.Id], "admin", UserRole.Administrator, default);
        first = await PublishThroughAllStepsAsync(workflow, first, repository);
        Assert.Equal(ReleasePackageState.Published, first.State);
        var original = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Copy(request, "no-grant"));
        await Assert.ThrowsAsync<PdmRuleException>(() => Copy(request with { Material = "Q235B", SurfaceTreatment = "无" }));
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
        Assert.Throws<PdmRuleException>(() => MaterialCopyDelivery.ForModel(draft with { SelectedBomItemIds = [copy.Id, original.Id] }, draft.NonStandardBomSnapshot));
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
}
