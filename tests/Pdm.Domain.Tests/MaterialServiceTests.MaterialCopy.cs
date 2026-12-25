using System.Collections.Concurrent;
using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class MaterialServiceTests
{
    private static BomItem OriginalForCopy() =>
        new(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "DRAW-1", "安装板", 2, "001", "6061", "200x100", "B", true)
        { SourceDocumentId = Guid.NewGuid(), SourceConfiguration = "默认", Source = "SolidWorks", SurfaceTreatment = "氧化" };

    private static BomItem NewMaterialCopy(BomItem original)
    {
        var id = Guid.NewGuid();
        return original with
        {
            Id = id, ReleaseTrackingId = id, Source = "MaterialCopy", SourceInstancePath = $"material-copy/{id:N}",
            DrawingNumber = "", HeatTreatment = "时效", CopiedFromBomItemId = original.Id, CopiedFromReleasePackageId = Guid.NewGuid()
        };
    }

    [Fact]
    public async Task MaterialCopy_AtomicAppendRejectsStaleReplacementAndDuplicatedProcess()
    {
        _ = CreateService(out _, out var repository, out _);
        var original = OriginalForCopy();
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [original], default);
        var copy = NewMaterialCopy(original);
        Task<BomItem> Append(BomItem item) => repository.AppendMaterialCopyAsync(item, original, "admin", default);
        await Assert.ThrowsAsync<PdmRuleException>(() => Append(copy with { HeatTreatment = " 无 " }));
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Append(copy))));
        Assert.All(results, row => Assert.Equal(2, row.Sequence));
        Assert.Equal(2, (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).Count);
        await Assert.ThrowsAsync<PdmConflictException>(() => Append(NewMaterialCopy(original) with { HeatTreatment = " 时效 " }));
        await Assert.ThrowsAsync<PdmConflictException>(() => Append(copy with { Quantity = 3 }));
        Task Replace(params BomItem[] rows) => repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, rows, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => Replace(original));
        await Assert.ThrowsAsync<PdmConflictException>(() => Replace(original, copy with { DrawingNumber = original.DrawingNumber }));
        await Assert.ThrowsAsync<PdmConflictException>(() => Replace(original, copy with { HeatTreatment = "-" }));
        await Assert.ThrowsAsync<PdmConflictException>(() => Replace(original, copy with { CopiedFromReleasePackageId = Guid.NewGuid() }));
        var edited = results[0] with { HeatTreatment = "淬火" };
        await Replace(original, edited);
        var saved = await repository.UpdateBomMaterialCodeAsync(ProjectId, edited.Id, "NEW", default);
        Assert.NotEqual(CadPropertyWritebackStatus.Pending, saved.PropertyWritebackStatus);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.UpdateBomMaterialCodeAsync(ProjectId, edited.Id, "OTHER", default));
        await Assert.ThrowsAsync<PdmConflictException>(() => Replace(original, saved with { HeatTreatment = "时效" }));
        await Replace(original, saved with { IsManuallyExcluded = true });
        await Append(NewMaterialCopy(original) with { HeatTreatment = "淬火" });
        var all = await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => Replace(all.Select(row => row with { IsManuallyExcluded = false }).ToArray()));
    }

    [Fact]
    public async Task MaterialCopy_OnlyReleaseApprovalAllocatesAnIndependentCodeAndResumesWithoutDuplicates()
    {
        var service = CreateService(out var materials, out var repository, out _);
        var original = OriginalForCopy();
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [original], default);
        var parent = Assert.Single(await service.EnsureNonStandardMaterialsAsync(ProjectId, [original.Id], "admin", UserRole.Administrator, default));
        original = await repository.UpdateBomMaterialCodeAsync(ProjectId, original.Id, parent.MaterialCode, default);
        var copy = await repository.AppendMaterialCopyAsync(NewMaterialCopy(original), original, "admin", default);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureNonStandardMaterialsAsync(ProjectId, [copy.Id], "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.LinkBomMaterialsAsync(ProjectId, [copy.Id], parent.Id, "admin", UserRole.Administrator, default));
        Assert.Null(await materials.FindMaterialBySourceBomItemAsync(copy.Id, default));
        var publisher = new MaterialPreparationPublisher();
        var workflow = new PdmWorkflowService(repository, null!, publisher, TimeProvider.System, materialRepository: materials, materialService: service);
        var project = (await repository.FindProjectAsync(ProjectId, default))!;
        var session = Guid.NewGuid();
        var drawing = await repository.RegisterDocumentAsync(new(ProjectId, "QA-COPY", "安装板工程图", "QA-COPY.SLDDRW", DocumentKind.Drawing), "admin", default);
        drawing = await repository.CheckoutAsync(drawing.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
        var frozen = Assert.IsType<DocumentVersion>((await repository.CheckInVersionAsync(drawing.Id, "admin", session,
            ArchiveBatchTests.Commit(project, drawing, ArchiveBatchTests.Node(drawing), 'A'), default)).Version);
        var id = Guid.NewGuid();
        var package = new ReleasePackage(id, ProjectId, "RP-COPY", ReleasePackageState.Publishing,
            null, "B", "B", [], DateTimeOffset.UtcNow, null, null)
        {
            Scope = ReleaseScope.NonStandardSupplement,
            VersionBindings = [new(drawing.Id, frozen.Id, frozen.Revision.Display, frozen.Sha256, true,
                RequiresPromotion: true, DrawingModelDocumentId: copy.SourceDocumentId)],
            NonStandardBomSnapshot = [original, copy], MechanicalBomSnapshot = [original, copy], SelectedBomItemIds = [copy.Id],
            PdfTitleBlockSnapshot = new([], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
            {
                [drawing.Id] = new(frozen.Id, frozen.Sha256, new Dictionary<string, string>(), [copy.Id]) { StrictMaterialCopy = true }
            }),
            ApprovalTasks = [new(Guid.NewGuid(), id, ApprovalStage.Approval, "admin", "admin", ApprovalDecision.Approved, "批准", DateTimeOffset.UtcNow)]
        };
        var packages = (ConcurrentDictionary<Guid, ReleasePackage>)typeof(InMemoryPdmRepository)
            .GetField("packages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;
        packages[id] = package;
        // The original belongs to the last published baseline, only the selected copy is in this review.
        var nextCopy = await repository.AppendMaterialCopyAsync(
            NewMaterialCopy(original) with { HeatTreatment = "淬火" }, original, "admin", default);
        Assert.DoesNotContain(nextCopy.Id, package.SelectedBomItemIds);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.UpdateBomMaterialCodeAsync(
            ProjectId, copy.Id, parent.MaterialCode, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.ResumePublishAsync(id, default));
        var child = Assert.IsType<PdmMaterial>(await materials.FindMaterialBySourceBomItemAsync(copy.Id, default));
        Assert.Equal(MaterialApprovalStatus.Approved, child.ApprovalStatus);
        Assert.NotEqual(parent.MaterialCode, child.MaterialCode);
        Assert.Equal(copy.Id, child.SourceBomItemId);
        Assert.Equal(parent.MaterialCode, publisher.Package!.NonStandardBomSnapshot[0].DrawingNumber);
        Assert.Equal(child.MaterialCode, publisher.Package.NonStandardBomSnapshot[1].DrawingNumber);
        // Simulate a restart when the BOM code was saved but the package snapshot had not been updated.
        packages[id] = package;
        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.ResumePublishAsync(id, default));
        Assert.Equal(child.MaterialCode, publisher.Package.NonStandardBomSnapshot[1].DrawingNumber);
        Assert.Single(await materials.ListSyncTasksAsync(default), task => task.MaterialId == child.Id);
    }
}
