using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    private static async Task ConfirmMergedDrawingsAsync(InMemoryPdmRepository repository, ReleasePackage package, string? actor = null)
    {
        package=(await repository.FindReleasePackageAsync(package.Id,default))!;
        if (package.DrawingReview is null) return;
        var current = package.ApprovalTasks.OrderBy(t=>t.StepOrder).First(t=>t.Decision is null);
        foreach (var item in package.DrawingReview.Items.Where(i=>i.Required && ReleaseDrawingReviewService.StatusFor(package.DrawingReview,i,current.Id,actor ?? current.Assignee) != "Confirmed"))
        {
            await repository.AttachWorkVersionPreviewAsync(item.DocumentId,item.VersionId,
                new(DocumentPreviewFormat.Pdf,"review.pdf",10,"preview",item.Sha256),default);
            await new ReleaseDrawingReviewService(repository,TimeProvider.System).DecideAsync(package.Id,
                new(item.DocumentId,item.Token,"Confirmed","测试人员核对冻结BOM与图纸") { ApprovalTaskId=current.Id, RoundId=package.DrawingReview.RoundId },actor ?? current.Assignee,UserRole.Approver,default);
        }
    }
    [Theory]
    [InlineData(ReleaseScope.NonStandardWithDrawing)]
    [InlineData(ReleaseScope.NonStandardLongLead)]
    public async Task MergedRelease_SubmitsUnreviewedDrawingsAndCompletesOneApprovalFlow(ReleaseScope scope)
    {
        var repository=BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow=new PdmWorkflowService(repository,new UnusedFileStorage(),new RecordingPublisher(),TimeProvider.System);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository,workflow,independentReview:false);
        Assert.Empty(await repository.ListDrawingReviewPackagesAsync(ProjectId,default));
        var package=await workflow.CreateScopedReleasePackageAsync(ProjectId,null,"","","","未指定",null,
            scope,CurrentIds(repository,BomKind.NonStandard),"admin",UserRole.Administrator,default);
        await repository.UpdateDraftReleasePackageAsync(package with { EmergencyRoleCodes = ["Administrator"] }, default);
        package=await workflow.SubmitReleasePackageAsync(package.Id,"admin",UserRole.Administrator,default);
        var item=Assert.Single(package.DrawingReview!.Items);
        var current=package.ApprovalTasks.OrderBy(t=>t.StepOrder).First(t=>t.Decision is null);
        await Assert.ThrowsAsync<PdmRuleException>(()=>workflow.DecideAsync(current.Id,current.Assignee,UserRole.Administrator,
            ApprovalDecision.Approved,"还未查看图纸",default,false));
        await repository.AttachWorkVersionPreviewAsync(item.DocumentId,item.VersionId,
            new(DocumentPreviewFormat.Pdf,"review.pdf",10,"preview",item.Sha256),default);
        var reviewService=new ReleaseDrawingReviewService(repository,TimeProvider.System);
        foreach(var task in package.ApprovalTasks.Where(t=>t.Decision is null).OrderBy(t=>t.StepOrder))
        {
            var before=package;
            var emergency = task.Assignee != "admin" && scope == ReleaseScope.NonStandardLongLead;
            var input = new ReleaseDrawingReviewDecision(item.DocumentId, item.Token, "Confirmed", "")
            { ApprovalTaskId = task.Id, RoundId = package.DrawingReview!.RoundId };
            const string reason = "主设请假，由主管代审";
            if (emergency)
            {
                var error = await Assert.ThrowsAsync<PdmRuleException>(() => reviewService.DecideAndAdvanceAsync(
                    package.Id, input, "admin", UserRole.Administrator, workflow, default, emergencySubstitute: true));
                Assert.Contains("紧急代批原因", error.Message);
                var unchanged = (await repository.FindReleasePackageAsync(package.Id, default))!;
                Assert.Null(unchanged.ApprovalTasks.Single(node => node.Id == task.Id).Decision);
                Assert.DoesNotContain(unchanged.DrawingReview!.Items[0].Notes, note => note.ApprovalTaskId == task.Id);
                await Assert.ThrowsAsync<PdmRuleException>(() => workflow.EmergencyDecideAsync(task.Id, "admin",
                    UserRole.Administrator, ApprovalDecision.Approved, " ", default, publishImmediately: false));
            }
            package=await reviewService.DecideAndAdvanceAsync(package.Id,
                input with { EmergencyReason = emergency ? reason : null },
                emergency ? "admin" : task.Assignee, UserRole.Administrator, workflow, default, emergencySubstitute: emergency);
            var completed = package.ApprovalTasks.Single(t=>t.Id==task.Id);
            Assert.Equal(ApprovalDecision.Approved, completed.Decision);
            Assert.Equal(emergency, completed.IsEmergencySubstitute);
            Assert.Equal(emergency ? reason : null, completed.EmergencyReason);
            await Assert.ThrowsAsync<PdmConflictException>(()=>reviewService.DecideAndAdvanceAsync(before.Id,
                new(item.DocumentId,item.Token,"Confirmed","重复提交") { ApprovalTaskId=task.Id },task.Assignee,UserRole.Administrator,workflow,default));
        }
        Assert.Equal(ReleasePackageState.Publishing,package.State);
        Assert.Empty(await repository.ListDrawingReviewPackagesAsync(ProjectId,default));
    }

    [Fact]
    public async Task DocumentNodeReview_GroupSignaturesStaySeparateAndResubmissionRejectsOldRound()
    {
        var repository=BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow=new PdmWorkflowService(repository,new UnusedFileStorage(),new RecordingPublisher(),TimeProvider.System);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository,workflow,independentReview:false);
        var package=await workflow.CreateScopedReleasePackageAsync(ProjectId,null,"","","","未指定",null,
            ReleaseScope.NonStandardWithDrawing,CurrentIds(repository,BomKind.NonStandard),"admin",UserRole.Administrator,default);
        var members=new[]{"mechanical-supervisor","standardization-supervisor"};
        var group=new ApprovalGroup(members,true,[]) { Policy=new ApprovalNodePolicy(RequireOpinion:true,EditBusinessNote:true) };
        var first=package.ApprovalTasks[1] with { Participants=group, Assignee=members[0] };
        await repository.UpdateDraftReleasePackageAsync(package with { ApprovalTasks=[package.ApprovalTasks[0],first,..package.ApprovalTasks.Skip(2)] },default);
        package=await workflow.SubmitReleasePackageAsync(package.Id,"admin",UserRole.Administrator,default);
        var item=Assert.Single(package.DrawingReview!.Items);
        var round=package.DrawingReview.RoundId;
        await repository.AttachWorkVersionPreviewAsync(item.DocumentId,item.VersionId,new(DocumentPreviewFormat.Pdf,"review.pdf",10,"preview",item.Sha256),default);
        var service=new ReleaseDrawingReviewService(repository,TimeProvider.System);
        ReleaseDrawingReviewDecision Input(string comment) => new(item.DocumentId,item.Token,"Confirmed",comment) { ApprovalTaskId=first.Id,RoundId=round,BusinessNote="会签核对" };
        package=await service.DecideAndAdvanceAsync(package.Id,Input(""),members[0],UserRole.Approver,workflow,default);
        Assert.Null(package.ApprovalTasks.Single(t=>t.Id==first.Id).Decision);
        Assert.Equal("同意", Assert.Single(package.ApprovalTasks.Single(t=>t.Id==first.Id).Participants!.Signatures).Comment);
        Assert.Equal("", Assert.Single(package.DrawingReview!.Items[0].Notes).Comment);
        await Assert.ThrowsAsync<PdmRuleException>(()=>workflow.DecideAsync(first.Id,members[1],UserRole.Approver,ApprovalDecision.Approved,"未审图直接通过",default,false));
        package=await service.DecideAndAdvanceAsync(package.Id,Input("主设二复核"),members[1],UserRole.Approver,workflow,default);
        Assert.Equal(ApprovalDecision.Approved,package.ApprovalTasks.Single(t=>t.Id==first.Id).Decision);
        Assert.Equal(2,package.ApprovalTasks.Single(t=>t.Id==first.Id).Participants!.Signatures.Count);
        var next=package.ApprovalTasks.OrderBy(t=>t.StepOrder).First(t=>t.Decision is null);
        await Assert.ThrowsAsync<PdmRuleException>(()=>service.CompleteNodeAsync(package.Id,
            new(next.Id, ApprovalDecision.Rejected, "") { RoundId=round }, next.Assignee, UserRole.Approver, workflow, default));
        package=await service.CompleteNodeAsync(package.Id,new(next.Id,ApprovalDecision.Rejected,"修改后重审") {RoundId=round},next.Assignee,UserRole.Approver,workflow,default);
        package=await workflow.SubmitReleasePackageAsync(package.Id,"admin",UserRole.Administrator,default);
        Assert.NotEqual(round,package.DrawingReview!.RoundId);
        await Assert.ThrowsAsync<PdmConflictException>(()=>service.DecideAndAdvanceAsync(package.Id,Input("旧页面重复确认"),members[0],UserRole.Approver,workflow,default));
        await Assert.ThrowsAsync<PdmRuleException>(()=>workflow.DecideAsync(first.Id,members[0],UserRole.Approver,ApprovalDecision.Approved,"旧记录不能代替本轮",default,false));
        Assert.Equal(2,package.DrawingReview.Items[0].Notes.Count);
    }

    [Theory]
    [InlineData(ReleaseScope.NonStandardLongLead)]
    [InlineData(ReleaseScope.NonStandardWithDrawing)]
    public async Task MultiDrawingReleaseKeepsAllFilesAndOneQuantity(ReleaseScope scope)
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var publisher = new RecordingPublisher();
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow, independentReview: false);
        var part = await repository.RegisterDocumentAsync(new(ProjectId, "QA001", "零件", "QA001.SLDPRT",
            DocumentKind.Part), "designer", default);
        await CheckInAsync(repository, part.Id, "designer", new Dictionary<string, string?> { ["物料分类"] = "非标件" }, 'A');
        var source = (await repository.ListDocumentVersionsAsync(part.Id, default)).First();
        var root = (await repository.GetLatestReferenceSnapshotAsync(ProjectId, default))!;
        await CheckInAsync(repository, root.RootDocumentId, "designer", new Dictionary<string, string?> { ["物料分类"] = "部件图" }, 'E',
            isProjectRoot: true, children: [source.ReferenceSnapshot with { Revision = source.Revision }]);
        var row = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "QA001", "零件", 2, "件", "Q235B", null, "W1", true)
            { SourceDocumentId = part.Id, SourceConfiguration = "默认", Source = "Auto" };
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [row], default);
        var model = (await repository.ListDocumentVersionsAsync(row.SourceDocumentId!.Value, default)).First();
        async Task AddSheet(string name, char hash)
        {
            var sheet = await repository.RegisterDocumentAsync(new(ProjectId, name, name, name + ".SLDDRW",
                DocumentKind.Drawing, RelatedModelDocumentId: row.SourceDocumentId), "designer", default);
            await CheckInAsync(repository, sheet.Id, "designer", new Dictionary<string, string?>(), hash,
                children: [model.ReferenceSnapshot with { Revision = model.Revision }]);
        }
        async Task Publish(ReleaseScope kind, int count)
        {
            var candidates = await workflow.ListDrawingReviewCandidatesAsync(ProjectId, "admin", UserRole.Administrator, default);
            Assert.Equal(count, candidates.Select(c => c.CandidateId).Distinct().Count());
            if (kind == ReleaseScope.NonStandardSupplement) Assert.Contains(candidates, c => c.HasUnreleasedDrawingChanges);
            var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", kind == ReleaseScope.NonStandardSupplement ? "设计问题 / 设计变更" : "", "未指定", null,
                kind, CurrentIds(repository, BomKind.NonStandard), "admin", UserRole.Administrator, default);
            Assert.Equal(count, draft.DrawingDocumentCount);
            var incomplete = draft with { VersionBindings = draft.VersionBindings!.Where(b =>
                b.DocumentId != candidates.Last().DrawingDocumentId).ToArray() };
            await Assert.ThrowsAsync<PdmConflictException>(() => ReleaseDrawingReviewService.CaptureAsync(repository, incomplete, default));
            var result = await PublishThroughAllStepsAsync(workflow, draft, repository);
            if (result.State == ReleasePackageState.Publishing) result = await workflow.ResumePublishAsync(result.Id, default);
            Assert.Equal(ReleasePackageState.Published, result.State);
            Assert.Equal(count, result.DrawingReview!.Items.Select(i => i.DocumentId).Distinct().Count());
            Assert.Equal(row.Quantity, Assert.Single(result.NonStandardBomSnapshot).Quantity);
            Assert.Equal(count, publisher.PreviewSources.Where(s => s.Kind == DocumentKind.Drawing).Select(s => s.DocumentId).Distinct().Count());
            Assert.Single(publisher.PreviewSources, s => s.Kind != DocumentKind.Drawing);
            if (kind == ReleaseScope.NonStandardLongLead) return;
            var rows = await new ProductionDrawingService(repository).ListAsync("admin", UserRole.Administrator, false, ProjectId, default);
            Assert.Equal(count, rows.Select(r => r.DocumentId).Distinct().Count());
            Assert.All(rows, r => Assert.True(Assert.Single(r.ModelFiles).StepReady));
            Assert.All(rows, r => Assert.Equal(row.Quantity, Assert.Single(r.BomQuantities).TotalQuantity));
            var archive = new ProductionArchiveEntries();
            var names = rows.Select(r => archive.Add(r.ReleasePackageId, r.DocumentId, r.VersionId, "包/同图号", ".pdf")).ToArray();
            Assert.Equal(count, names.Distinct().Count());
            Assert.Contains("包/同图号 (2).pdf", names);
            Assert.Single(rows.SelectMany(r => r.ModelFiles).Select(m =>
                archive.Add(result.Id, m.DocumentId, m.VersionId!.Value, "包/零件", ".step")).OfType<string>());
        }
        await AddSheet("QA001-1", 'B');
        await AddSheet("QA001-2", 'C');
        await Publish(scope, 2);
        if (scope == ReleaseScope.NonStandardWithDrawing)
        {
            await AddSheet("QA001-3", 'D');
            await Publish(ReleaseScope.NonStandardSupplement, 3);
        }
    }
}
